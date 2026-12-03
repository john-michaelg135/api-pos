using Api.Contracts.OrderEntry;
using Api.Middlewares;
using Applications.Interfaces;
using Applications.SeniorPwd;
using Applications.Services;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ApiPos.Tests;

/// <summary>
/// Issue #17: two registers redeeming the last of one ID's allowance at the same time, against real Postgres
/// (the in-memory store has no locks). Set POS_TEST_POSTGRES as for <see cref="ShiftCashPostgresTests"/>;
/// without it these tests return immediately.
/// </summary>
public class SeniorPwdPostgresTests
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("POS_TEST_POSTGRES");
    private static readonly CurrentUserContext Cashier = PosHarness.Staff("portal-cashier-7", "Dina Cruz", "Cashier", 8);
    private const string IdNumber = "12-3456-789-0123456";

    private sealed class NoXendit : IXenditService
    {
        public Task<string> CreateInvoiceAsync(string orderNumber, decimal amount, string description, string? successRedirectUrl = null, string? failureRedirectUrl = null) =>
            throw new NotSupportedException();
        public Task<string?> GetInvoiceStatusByOrderNumberAsync(string orderNumber) => Task.FromResult<string?>(null);
    }

    private sealed class Scratch : IAsyncDisposable
    {
        private readonly string _admin;
        private readonly string _name = $"pos_spwd_test_{Guid.NewGuid():N}";
        public string ConnectionString { get; }

        public Scratch(string server)
        {
            _admin = new NpgsqlConnectionStringBuilder(server) { Database = "postgres", Pooling = false }.ConnectionString;
            ConnectionString = new NpgsqlConnectionStringBuilder(server) { Database = _name, Pooling = false }.ConnectionString;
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

    /// <summary>One register: its own connection, session and services.</summary>
    private static (PosDbContext Db, OrderEntryService Orders) Register(Scratch scratch)
    {
        var db = scratch.Context();
        var accessor = new Microsoft.AspNetCore.Http.HttpContextAccessor();
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, db);
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext
        {
            RequestServices = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services),
        };
        http.Items["CurrentUser"] = Cashier;
        accessor.HttpContext = http;
        var audit = new AuditLogService(new FakeAuditWriter(), accessor,
            new Applications.Audit.AuditDeliveryOptions { Requested = false }, new ListLogger<AuditLogService>());
        var rules = new SeniorPwdDiscountService(db, accessor, audit);
        return (db, new OrderEntryService(db, new NoopInventory(), accessor, new NoXendit(), audit, new FakeStaffIdentity(accessor), rules));
    }

    private static CreateOrderDto Sale(string requestId) => new()
    {
        OrderType = "Store", LocationId = 8, PaymentMethod = "Cash", ClientRequestId = requestId,
        ApplyPwdDiscount = true, SeniorPwdType = "Senior", SeniorPwdId = IdNumber, SeniorPwdName = "Lola Basyang",
        Items = [new CartItemDto { VariationId = 11, Quantity = 1 }],
    };

    private static async Task SeedAsync(Scratch scratch)
    {
        await using var db = scratch.Context();
        await db.Database.MigrateAsync(); // includes the seeded rule: 5% off, up to ₱125 per week
        db.Locations.Add(new Location { LocationId = 8, LocationName = "Makati Branch", CreatedAt = DateTime.UtcNow });
        db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya", ProductCategory = "Spreads" });
        db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "UH-11|Jar|300g" });
        db.ProductPrices.Add(new ProductPrice { VariationId = 11, Price = 200m, IsActive = true, EffectiveFrom = DateTime.UtcNow, CreatedAt = DateTime.UtcNow });
        db.PosUserLocations.Add(new PosUserLocation { AuthUserId = Cashier.PortalUserId!, LocationId = 8, IsPrimary = true });
        var weekStart = SeniorPwdPeriods.Containing("week", DateTime.UtcNow).Start;
        db.Orders.Add(new Order
        {
            OrderNumber = "ORD-PRIOR-1", OrderType = "Store", OrderSource = "POS", LocationId = 8, PaymentMethod = "Cash",
            PaymentStatus = "Paid", OrderStatus = "Completed", TotalAmount = 100m, CreatedAt = weekStart, UpdatedAt = weekStart,
            SeniorPwdId = IdNumber, SeniorPwdIdKey = SeniorPwdIds.Key(IdNumber), SeniorPwdDiscountKind = "percent",
            SeniorPwdDiscountHundredths = 500, SeniorPwdLimitInCentavos = 12500, SeniorPwdLimitPer = "week", SeniorPwdDiscountAmount = 120m,
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Two_registers_racing_for_the_last_5_pesos_use_at_most_5_and_a_retry_uses_nothing_more()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await SeedAsync(scratch);

        var (dbA, a) = Register(scratch);
        var (dbB, b) = Register(scratch);
        await using (dbA)
        await using (dbB)
        {
            var sales = await Task.WhenAll(a.CreateOrderAsync(Sale("reg-a-1")), b.CreateOrderAsync(Sale("reg-b-1")));
            Assert.Equal(5m, sales.Sum(s => s.SeniorPwdDiscount!.DiscountAmount));
            Assert.Contains(sales, s => s.SeniorPwdDiscount!.DiscountAmount == 0m && s.TotalAmount == 200m);

            // Register A retries its request (lost response): same sale back, nothing more used.
            var retried = await a.CreateOrderAsync(Sale("reg-a-1"));
            Assert.Equal(sales[0].OrderId, retried.OrderId);
        }

        await using var check = scratch.Context();
        var key = SeniorPwdIds.Key(IdNumber);
        Assert.Equal(125m, await check.Orders.Where(o => o.SeniorPwdIdKey == key).SumAsync(o => o.SeniorPwdDiscountAmount ?? 0m));
        Assert.Equal(3, await check.Orders.CountAsync());
    }

    [Fact]
    public async Task The_migration_seeds_the_CRMS_default_and_the_table_refuses_an_out_of_range_rule()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await using var db = scratch.Context();
        await db.Database.MigrateAsync();

        var rule = await db.SeniorPwdDiscountSettings.SingleAsync();
        Assert.Equal(("percent", 500L, 12500L, "week"), (rule.DiscountKind, rule.DiscountHundredths, rule.LimitInCentavos, rule.LimitPer));

        rule.DiscountHundredths = 10_001; // 100.01%
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }
}
