using Api.Contracts.OrderEntry;
using Api.Contracts.OrderManagement;
using Api.Middlewares;
using Applications.GcashPayments;
using Applications.Interfaces;
using Applications.ProofFiles;
using Applications.SeniorPwd;
using Applications.Services;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ApiPos.Tests;

/// <summary>
/// Issue #28 against real Postgres: two registers submitting the same GCash reference at once, and
/// two settling the same balance. The unique indexes decide; the loser's sale or settlement leaves
/// nothing behind. Set POS_TEST_POSTGRES as for <see cref="ShiftCashPostgresTests"/>; without it these
/// tests return immediately.
/// </summary>
public class GcashPaymentPostgresTests
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("POS_TEST_POSTGRES");
    private const string Secret = "test-signing-secret-that-is-long-enough-123456";
    private static readonly CurrentUserContext CashierA = PosHarness.Staff("portal-cashier-7", "Ana Cruz", "Cashier", 8);
    private static readonly CurrentUserContext CashierB = PosHarness.Staff("portal-cashier-9", "Ben Sy", "Cashier", 8);

    private sealed class NoXendit : IXenditService
    {
        public Task<string> CreateInvoiceAsync(string orderNumber, decimal amount, string description, string? successRedirectUrl = null, string? failureRedirectUrl = null) =>
            throw new NotSupportedException();
        public Task<string?> GetInvoiceStatusByOrderNumberAsync(string orderNumber) => Task.FromResult<string?>(null);
    }

    private sealed class Scratch : IAsyncDisposable
    {
        private readonly string _admin;
        private readonly string _name = $"pos_gcash_test_{Guid.NewGuid():N}";
        public string ConnectionString { get; }
        public ManualClock Clock { get; } = new(DateTimeOffset.UtcNow);
        public FakeFileStorage Storage { get; }

        public Scratch(string server)
        {
            _admin = new NpgsqlConnectionStringBuilder(server) { Database = "postgres", Pooling = false }.ConnectionString;
            ConnectionString = new NpgsqlConnectionStringBuilder(server) { Database = _name, Pooling = false }.ConnectionString;
            Storage = new FakeFileStorage(Clock);
        }

        public PosDbContext Context() => new(new DbContextOptionsBuilder<PosDbContext>().UseNpgsql(ConnectionString).Options);

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(_admin);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_name}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    /// <summary>One register: its own connection, cashier session and services.</summary>
    private sealed class Register : IAsyncDisposable
    {
        public PosDbContext Db { get; }
        public OrderEntryService Orders { get; }
        public OrderManagementService Management { get; }
        public ProofUploadService Uploads { get; }
        private readonly FakeFileStorage _storage;

        public Register(Scratch scratch, CurrentUserContext cashier)
        {
            Db = scratch.Context();
            _storage = scratch.Storage;
            var accessor = new Microsoft.AspNetCore.Http.HttpContextAccessor();
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, Db);
            var http = new Microsoft.AspNetCore.Http.DefaultHttpContext
            {
                RequestServices = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services),
            };
            http.Items["CurrentUser"] = cashier;
            accessor.HttpContext = http;
            var audit = new AuditLogService(new FakeAuditWriter(), accessor,
                new Applications.Audit.AuditDeliveryOptions { Requested = false }, new ListLogger<AuditLogService>());
            var staff = new FakeStaffIdentity(accessor);
            var options = new ProofStorageOptions { GatewayUrl = "https://gateway.test", CallerKey = "caller-key", SigningSecret = Secret };
            Uploads = new ProofUploadService(Db, _storage, options, accessor, NullLogger.For<ProofUploadService>(), scratch.Clock);
            var finalizer = new ProofFileFinalizer(Db, _storage, NullLogger.For<ProofFileFinalizer>(), scratch.Clock);
            var gcash = new GcashEvidenceService(Db, Uploads, staff, accessor, NullLogger.For<GcashEvidenceService>(), finalizer);
            Orders = new OrderEntryService(Db, new NoopInventory(), accessor, new NoXendit(), audit, staff,
                new SeniorPwdDiscountService(Db, accessor, audit), gcash);
            Management = new OrderManagementService(Db, new NoopInventory(), accessor, audit, staff, Uploads, finalizer, scratch.Storage, gcash: gcash);
        }

        public async Task<string> ReceiptAsync(string attemptId, int orderId = 0)
        {
            const int size = 64_000;
            var started = await Uploads.StartAsync(orderId, ProofKinds.GcashReceipt,
                new ProofUploadRequestDto { Filename = "gcash-receipt.jpg", ContentType = "image/jpeg", Size = size }, default, attemptId);
            var id = Guid.Parse(new Uri(started.UploadUrl).Segments[^1]);
            var bytes = new byte[size];
            bytes[0] = 0xFF; bytes[1] = 0xD8; bytes[2] = 0xFF; bytes[3] = 0xE0;
            _storage.Put(id, bytes);
            return (await Uploads.ConfirmAsync(orderId, ProofKinds.GcashReceipt, started.PendingReference, default, attemptId)).ProofReference;
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private static CreateOrderDto Sale(string attemptId, string reference, string receipt) => new()
    {
        OrderType = "Store", LocationId = 8, PaymentMethod = "GCash", ClientRequestId = attemptId,
        GcashReference = reference, GcashReceiptReference = receipt,
        Items = [new CartItemDto { VariationId = 11, Quantity = 2 }],
    };

    private static async Task SeedAsync(Scratch scratch)
    {
        await using var db = scratch.Context();
        await db.Database.MigrateAsync();
        db.Locations.Add(new Location { LocationId = 8, LocationName = "Makati Branch", CreatedAt = DateTime.UtcNow });
        db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya", ProductCategory = "Spreads" });
        db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "UH-300|Jar|300g" });
        db.ProductPrices.Add(new ProductPrice { VariationId = 11, Price = 500m, IsActive = true, EffectiveFrom = DateTime.UtcNow, CreatedAt = DateTime.UtcNow });
        foreach (var who in new[] { CashierA, CashierB })
            db.PosUserLocations.Add(new PosUserLocation { AuthUserId = who.PortalUserId!, LocationId = 8, IsPrimary = true });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Two_registers_sending_the_same_reference_at_once_record_exactly_one_sale()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await SeedAsync(scratch);

        await using var a = new Register(scratch, CashierA);
        await using var b = new Register(scratch, CashierB);
        var receiptA = await a.ReceiptAsync("reg-a-1");
        var receiptB = await b.ReceiptAsync("reg-b-1");

        var results = await Task.WhenAll(
            Outcome(() => a.Orders.CreateOrderAsync(Sale("reg-a-1", "0012345678901", receiptA))),
            Outcome(() => b.Orders.CreateOrderAsync(Sale("reg-b-1", " 0012 345 678901 ", receiptB))));

        Assert.Single(results, r => r.Sale != null);
        var loser = Assert.Single(results, r => r.Refusal != null).Refusal!;
        Assert.Equal((409, "reference"), (loser.Status, loser.Field));

        await using (var check = scratch.Context())
        {
            Assert.Equal(1, await check.Orders.CountAsync());
            Assert.Equal(1, await check.Payments.CountAsync());
            Assert.Equal("0012345678901", (await check.GcashPaymentEvidence.SingleAsync()).ReferenceNumber);
        }

        // The losing register corrects the reference and retries its same attempt.
        var loserRegister = results[0].Refusal != null ? a : b;
        var loserReceipt = results[0].Refusal != null ? receiptA : receiptB;
        var loserAttempt = results[0].Refusal != null ? "reg-a-1" : "reg-b-1";
        loserRegister.Db.ChangeTracker.Clear();
        var corrected = await loserRegister.Orders.CreateOrderAsync(Sale(loserAttempt, "0012345678902", loserReceipt));
        var again = await loserRegister.Orders.CreateOrderAsync(Sale(loserAttempt, "0012345678902", loserReceipt));
        Assert.Equal(corrected.OrderId, again.OrderId);

        await using var final = scratch.Context();
        Assert.Equal(2, await final.Orders.CountAsync());
        Assert.Equal(2, await final.GcashPaymentEvidence.CountAsync());
    }

    [Fact]
    public async Task Two_registers_settling_one_balance_at_once_collect_it_once()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await SeedAsync(scratch);
        int orderId;
        await using (var db = scratch.Context())
        {
            var order = new Order
            {
                OrderNumber = "ORD-20261201-0001", OrderType = "Institutional", OrderSource = "POS", LocationId = 8,
                PaymentMethod = "GCash", PaymentStatus = "Partial", OrderStatus = "Processing", TotalAmount = 1000m,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            db.Orders.Add(order);
            await db.SaveChangesAsync();
            db.Payments.Add(new Payment { OrderId = order.OrderId, AmountPaid = 500m, PaymentChannel = "GCash", PaymentStatus = "Success" });
            await db.SaveChangesAsync();
            orderId = order.OrderId;
        }

        await using var a = new Register(scratch, CashierA);
        await using var b = new Register(scratch, CashierB);
        var receiptA = await a.ReceiptAsync("settle-a", orderId);
        var receiptB = await b.ReceiptAsync("settle-b", orderId);

        var results = await Task.WhenAll(
            Outcome(() => a.Management.CompletePaymentAsync(orderId, 1, new CompletePaymentDto { AttemptId = "settle-a", GcashReference = "9000000000001", GcashReceiptReference = receiptA })),
            Outcome(() => b.Management.CompletePaymentAsync(orderId, 1, new CompletePaymentDto { AttemptId = "settle-b", GcashReference = "9000000000002", GcashReceiptReference = receiptB })));

        Assert.Single(results, r => r.Sale != null);
        Assert.Single(results, r => r.Refusal != null);

        await using var check = scratch.Context();
        Assert.Equal(1000m, await check.Payments.Where(p => p.OrderId == orderId).SumAsync(p => p.AmountPaid));
        Assert.Equal(1, await check.GcashPaymentEvidence.CountAsync());
        Assert.Equal("Paid", (await check.Orders.SingleAsync(o => o.OrderId == orderId)).PaymentStatus);
    }

    private sealed record Result(object? Sale, GcashEvidenceException? Refusal);

    private static async Task<Result> Outcome<T>(Func<Task<T>> run)
    {
        try
        {
            return new Result(await run(), null);
        }
        catch (GcashEvidenceException ex)
        {
            return new Result(null, ex);
        }
        catch (InvalidOperationException ex)
        {
            // The other register settled first and this one saw it before writing.
            return new Result(null, new GcashEvidenceException(409, "payment", ex.Message));
        }
    }
}
