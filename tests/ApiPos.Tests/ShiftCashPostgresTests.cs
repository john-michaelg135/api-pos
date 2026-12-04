using Api.Contracts.OrderEntry;
using Api.Controllers;
using Api.Middlewares;
using Applications.Interfaces;
using Applications.SeniorPwd;
using Applications.Services;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace ApiPos.Tests;

/// <summary>
/// The Money Audit's drawer totals run as SQL, so they are checked against real Postgres.
/// Set POS_TEST_POSTGRES (e.g. <c>Host=localhost;Port=5432;Username=postgres;Password=...</c>);
/// without it these tests return immediately.
/// </summary>
public class ShiftCashPostgresTests
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("POS_TEST_POSTGRES");

    private sealed class Scratch : IAsyncDisposable
    {
        private readonly string _admin;
        private readonly string _name = $"pos_cash_test_{Guid.NewGuid():N}";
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

    private static int _orderId = 100;

    private static void Sale(PosDbContext db, DateTime at, string method, decimal total, decimal? tendered, string status = "Completed")
    {
        var id = ++_orderId;
        db.Orders.Add(new Order
        {
            OrderId = id, OrderNumber = $"ORD-T-{id}", OrderType = "Walk-in", OrderSource = "POS", LocationId = 8,
            PaymentMethod = method, PaymentStatus = "Paid", OrderStatus = status, TotalAmount = total,
            AmountTendered = tendered, ChangeAmount = tendered - total, CreatedAt = at, UpdatedAt = at,
        });
        db.Payments.Add(new Payment { OrderId = id, AmountPaid = total, PaymentChannel = method, PaymentStatus = "Success", PaidAt = at });
    }

    [Fact]
    public async Task Totals_track_tendered_cash_and_change_for_open_and_closed_shifts()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await using (var setup = scratch.Context()) await setup.Database.MigrateAsync();

        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8));
        var dayStart = today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddHours(-8);
        var opened = dayStart.AddMinutes(5);

        await using (var db = scratch.Context())
        {
            db.Locations.Add(new Location { LocationId = 8, LocationName = "Makati Branch", CreatedAt = DateTime.UtcNow });
            db.StartingCashEntries.Add(new StartingCash
            {
                Id = 1, AuthUserId = "portal-cashier-7", CashierName = "Ana Cruz", LocationId = 8,
                BusinessDate = today, Amount = 500m, CreatedAt = opened,
            });
            Sale(db, opened.AddMinutes(1), "Cash", 450m, 500m);     // ₱50 change
            Sale(db, opened.AddMinutes(2), "Cash", 120m, 1000m);    // ₱880 change
            Sale(db, opened.AddMinutes(3), "Cash", 75m, null);      // exact, no tender recorded
            Sale(db, opened.AddMinutes(4), "GCash", 300m, null);    // wallet, not drawer
            Sale(db, opened.AddMinutes(5), "Cash", 999m, 1000m, status: "Voided"); // never counted
            await db.SaveChangesAsync();
        }

        await using (var db = scratch.Context())
        {
            var open = (await ShiftCashCalculator.CalculateAsync(db, [1], DateTime.UtcNow))[1];
            Assert.Equal(645m, open.CashSales);
            Assert.Equal(930m, open.ChangeGiven);
            Assert.Equal(1575m, open.CashTendered);
            Assert.Equal(300m, open.NonCashSales);
            Assert.Equal(0m, open.CashRefunds);
            Assert.Equal(500m + 1575m - 930m, open.ExpectedCash(500m));
        }

        // Closing the shift before the third sale leaves it (and later ones) out.
        await using (var db = scratch.Context())
        {
            await db.StartingCashEntries.Where(e => e.Id == 1)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.EndShiftAt, opened.AddMinutes(2).AddSeconds(30)));
            var closed = (await ShiftCashCalculator.CalculateAsync(db, [1], DateTime.UtcNow))[1];
            Assert.Equal(570m, closed.CashSales);
            Assert.Equal(930m, closed.ChangeGiven);
            Assert.Equal(1500m, closed.CashTendered);
            Assert.Equal(0m, closed.NonCashSales);
        }
    }

    [Fact]
    public async Task Change_a_customer_lets_the_store_keep_stays_in_the_expected_cash()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await using (var setup = scratch.Context()) await setup.Database.MigrateAsync();

        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8));
        var opened = today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddHours(-8).AddMinutes(5);

        await using (var db = scratch.Context())
        {
            db.Locations.Add(new Location { LocationId = 8, LocationName = "Makati Branch", CreatedAt = DateTime.UtcNow });
            db.StartingCashEntries.Add(new StartingCash
            {
                Id = 1, AuthUserId = "portal-cashier-7", CashierName = "Ana Cruz", LocationId = 8,
                BusinessDate = today, Amount = 500m, CreatedAt = opened,
            });
            Sale(db, opened.AddMinutes(1), "Cash", 450m, 500m);     // ₱50 change, given back
            Sale(db, opened.AddMinutes(2), "Cash", 120m, 200m);     // ₱80 change, kept
            var kept = db.ChangeTracker.Entries<Order>().Select(e => e.Entity).Single(o => o.TotalAmount == 120m);
            kept.ChangeAmount = 0m;
            kept.KeptChange = 80m;
            await db.SaveChangesAsync();
        }

        await using (var db = scratch.Context())
        {
            var open = (await ShiftCashCalculator.CalculateAsync(db, [1], DateTime.UtcNow))[1];
            Assert.Equal(570m, open.CashSales);
            Assert.Equal(50m, open.ChangeGiven);
            Assert.Equal(80m, open.KeptChange);
            Assert.Equal(700m, open.CashTendered);
            Assert.Equal(500m + 570m + 80m, open.ExpectedCash(500m)); // the kept ₱80 is not an overage
        }
    }

    // ── Issue #42: a manager and a cashier ringing up sales on the same shift ──────────────────────

    /// <summary>The cashier works only at Makati (8).</summary>
    private static readonly CurrentUserContext Ana = PosHarness.Staff("portal-cashier-7", "Ana Cruz", "Cashier", 8);

    /// <summary>The manager's default branch is Ortigas (9); they also cover Makati (8).</summary>
    private static readonly CurrentUserContext Ben = PosHarness.Staff("portal-manager-3", "Ben Reyes", "Manager", 9, 8);

    private static readonly Dictionary<string, int> StaffNumbers = new() { ["portal-cashier-7"] = 7, ["portal-manager-3"] = 3 };

    private sealed class StaffNumbersFor(CurrentUserContext user) : IPosStaffIdentity
    {
        public Task<int?> CurrentStaffIdAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<int?>(StaffNumbers[user.PortalUserId!]);
        public Task<Dictionary<int, string>> NamesAsync(IEnumerable<int> staffIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Dictionary<int, string>());
    }

    private sealed class NoXendit : IXenditService
    {
        public Task<string> CreateInvoiceAsync(string orderNumber, decimal amount, string description, string? successRedirectUrl = null, string? failureRedirectUrl = null) =>
            throw new NotSupportedException();
        public Task<string?> GetInvoiceStatusByOrderNumberAsync(string orderNumber) => Task.FromResult<string?>(null);
    }

    private sealed class Directory : IPortalUserDirectory
    {
        private static readonly PortalPosUser[] Users =
        [
            new("portal-cashier-7", "ana", "Ana", "Cruz", "ana@example.test", "Cashier"),
            new("portal-manager-3", "ben", "Ben", "Reyes", "ben@example.test", "Manager"),
        ];
        public Task<IReadOnlyList<PortalPosUser>> ListEligiblePosUsersAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PortalPosUser>>(Users);
        public Task<PortalPosUser?> FindEligiblePosUserAsync(string userId, CancellationToken cancellationToken) =>
            Task.FromResult(Users.FirstOrDefault(u => u.Id == userId));
    }

    private sealed class NoAutoClose : IShiftAutoCloseService
    {
        public Task<int> CloseOverdueShiftsAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    /// <summary>One signed-in register: its own connection, session, checkout and starting-cash endpoints.</summary>
    private sealed class Login : IAsyncDisposable
    {
        public PosDbContext Db { get; }
        public OrderEntryService Checkout { get; }
        public StartingCashController Cash { get; }

        public Login(Scratch scratch, CurrentUserContext user)
        {
            Db = scratch.Context();
            var accessor = new HttpContextAccessor();
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, Db);
            var http = new DefaultHttpContext
            {
                RequestServices = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services),
            };
            http.Items["CurrentUser"] = user;
            accessor.HttpContext = http;
            var audit = new AuditLogService(new FakeAuditWriter(), accessor,
                new Applications.Audit.AuditDeliveryOptions { Requested = false }, new ListLogger<AuditLogService>());
            Checkout = new OrderEntryService(Db, new NoopInventory(), accessor, new NoXendit(), audit,
                new StaffNumbersFor(user), new SeniorPwdDiscountService(Db, accessor, audit));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AUTH_MIDDLEWARE_ENABLED"] = "true",
            }).Build();
            Cash = new StartingCashController(Db, configuration, new Directory(), new NoAutoClose(), audit)
            {
                ControllerContext = new ControllerContext { HttpContext = http },
            };
        }

        /// <summary>A cash sale of one item at Makati, rung up through normal checkout.</summary>
        public Task<OrderResponseDto> CashSaleAsync(int variationId, decimal? tendered) => Checkout.CreateOrderAsync(new CreateOrderDto
        {
            OrderType = "Store", LocationId = 8, PaymentMethod = "Cash", AmountTendered = tendered,
            ClientRequestId = Guid.NewGuid().ToString("N"),
            Items = [new CartItemDto { VariationId = variationId, Quantity = 1 }],
        });

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private static async Task SeedBranchesAsync(Scratch scratch)
    {
        await using var db = scratch.Context();
        await db.Database.MigrateAsync();
        db.Locations.Add(new Location { LocationId = 8, LocationName = "Makati Branch", CreatedAt = DateTime.UtcNow });
        db.Locations.Add(new Location { LocationId = 9, LocationName = "Ortigas Branch", CreatedAt = DateTime.UtcNow });
        db.PosUserLocations.Add(new PosUserLocation { AuthUserId = "portal-cashier-7", LocationId = 8, IsPrimary = true });
        db.PosUserLocations.Add(new PosUserLocation { AuthUserId = "portal-manager-3", LocationId = 9, IsPrimary = true });
        db.PosUserLocations.Add(new PosUserLocation { AuthUserId = "portal-manager-3", LocationId = 8, IsPrimary = false });
        db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya", ProductCategory = "Spreads" });
        foreach (var (id, price) in new[] { (11, 180m), (12, 350m), (13, 70m) })
        {
            db.ProductVariations.Add(new ProductVariation { VariationId = id, ProductId = 1, VariationName = $"UH-{id}|Jar|{id}0g" });
            db.ProductPrices.Add(new ProductPrice { VariationId = id, Price = price, IsActive = true, EffectiveFrom = DateTime.UtcNow.AddDays(-1), CreatedAt = DateTime.UtcNow });
        }
        await db.SaveChangesAsync();
    }

    /// <summary>A verified in-store GCash sale (the receipt check itself is covered by the GCash tests).</summary>
    private static async Task GcashSaleAsync(Scratch scratch, int locationId, decimal total, int submittedBy, DateTime at)
    {
        await using var db = scratch.Context();
        var id = ++_orderId;
        db.Orders.Add(new Order
        {
            OrderId = id, OrderNumber = $"ORD-G-{id}", OrderType = "Store", OrderSource = "POS", LocationId = locationId,
            SubmittedBy = submittedBy, PaymentMethod = "GCash", PaymentStatus = "Paid", OrderStatus = "Completed",
            TotalAmount = total, CreatedAt = at, UpdatedAt = at,
        });
        db.Payments.Add(new Payment { OrderId = id, AmountPaid = total, PaymentChannel = "GCash", PaymentStatus = "Success", PaidAt = at });
        await db.SaveChangesAsync();
    }

    private static int ShiftIdOf(IActionResult result) => result switch
    {
        OkObjectResult { Value: StartingCashDto dto } => dto.Id,
        ConflictObjectResult conflict => ((StartingCashDto)conflict.Value!.GetType().GetProperty("entry")!.GetValue(conflict.Value)!).Id,
        _ => throw new Xunit.Sdk.XunitException($"Unexpected starting-cash result {result.GetType().Name}"),
    };

    private static async Task<int> TodaysShiftIdAsync(Login login)
    {
        var today = (OkObjectResult)await login.Cash.GetToday(8, null);
        var entry = (StartingCashDto?)today.Value!.GetType().GetProperty("entry")!.GetValue(today.Value);
        return entry!.Id;
    }

    [Theory]
    [InlineData(true, 1600, 0, 0)]       // the issue's worked example
    [InlineData(false, 1600, 0, 0)]      // the manager opens, the cashier closes
    [InlineData(true, 1590, -10, 10)]    // ₱10 short
    public async Task A_cashier_and_a_manager_selling_on_one_drawer_reconcile_in_one_shift(
        bool cashierOpens, decimal counted, decimal variance, decimal shortage)
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await SeedBranchesAsync(scratch);

        await using var ana = new Login(scratch, Ana);
        await using var ben = new Login(scratch, Ben);
        var opener = cashierOpens ? ana : ben;
        var other = cashierOpens ? ben : ana;

        // 1. The drawer opens with ₱1,000. The other login joins it: no second float.
        var shiftId = ShiftIdOf(await opener.Cash.Set(new SetStartingCashDto { LocationId = 8, Amount = 1000m }));
        var joined = await other.Cash.Set(new SetStartingCashDto { LocationId = 8, Amount = 500m });
        Assert.IsType<ConflictObjectResult>(joined);
        Assert.Equal(shiftId, ShiftIdOf(joined));

        // 2. Cashier: ₱180, takes ₱200. 3. Manager covers: ₱350, takes ₱500. 4. Manager: ₱240 GCash.
        // 5. Cashier is back: ₱70 exact.
        var first = await ana.CashSaleAsync(11, 200m);
        Assert.Equal(shiftId, await TodaysShiftIdAsync(ben));
        var second = await ben.CashSaleAsync(12, 500m);
        await GcashSaleAsync(scratch, 8, 240m, StaffNumbers["portal-manager-3"], DateTime.UtcNow);
        Assert.Equal(shiftId, await TodaysShiftIdAsync(ana));
        var third = await ana.CashSaleAsync(13, null);

        // 6. The cashier counts the drawer and closes the shift.
        var close = Assert.IsType<OkObjectResult>(await ana.Cash.EndShift(new EndShiftCashDto { LocationId = 8, Amount = counted }, default));
        var closed = Assert.IsType<StartingCashDto>(close.Value);
        Assert.Equal(shiftId, closed.Id);
        AssertWorkedExample(closed, counted, variance, shortage);

        // Reopening the Money Audit shows the same single row, with the same figures.
        var audit = Assert.IsType<OkObjectResult>(await ben.Cash.GetAll(8, null, null, default));
        var row = Assert.Single(Assert.IsAssignableFrom<IEnumerable<StartingCashDto>>(audit.Value));
        Assert.Equal(shiftId, row.Id);
        AssertWorkedExample(row, counted, variance, shortage);
        Assert.Equal(cashierOpens ? "Ana Cruz" : "Ben Reyes", row.CashierName);
        Assert.Equal("Ana Cruz", row.EndShiftCashierName);

        // Each sale still names who rang it up.
        await using var check = scratch.Context();
        var submitted = await check.Orders.AsNoTracking().Where(o => o.LocationId == 8)
            .ToDictionaryAsync(o => o.OrderNumber, o => o.SubmittedBy);
        Assert.Equal(7, submitted[first.OrderNumber]);
        Assert.Equal(3, submitted[second.OrderNumber]);
        Assert.Equal(7, submitted[third.OrderNumber]);
        Assert.Equal(1, await check.StartingCashEntries.CountAsync());
    }

    private static void AssertWorkedExample(StartingCashDto shift, decimal counted, decimal variance, decimal shortage)
    {
        Assert.Equal(1000m, shift.Amount);
        Assert.Equal(770m, shift.CashTenderedAmount);
        Assert.Equal(170m, shift.ChangeGivenAmount);
        Assert.Equal(600m, shift.SuccessfulSalesAmount);
        Assert.Equal(240m, shift.NonCashSalesAmount);
        Assert.Equal(0m, shift.ApprovedRefundAmount);
        Assert.Equal(0m, shift.KeptChangeAmount);
        Assert.Equal(1600m, shift.ExpectedCash);
        Assert.Equal(counted, shift.EndShiftAmount);
        Assert.Equal(variance, shift.CashVariance);
        Assert.Equal(shortage, shift.CashShortage);
    }

    [Fact]
    public async Task Staff_opening_the_same_branch_at_the_same_time_get_one_float_and_one_shift()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await SeedBranchesAsync(scratch);

        for (var round = 0; round < 5; round++)
        {
            await using (var reset = scratch.Context())
                await reset.StartingCashEntries.ExecuteDeleteAsync();

            var logins = Enumerable.Range(0, 4).Select(i => new Login(scratch, i % 2 == 0 ? Ana : Ben)).ToArray();
            try
            {
                using var go = new SemaphoreSlim(0);
                var opens = logins.Select(async (login, i) =>
                {
                    await go.WaitAsync();
                    return await login.Cash.Set(new SetStartingCashDto { LocationId = 8, Amount = 1000m + i });
                }).ToArray();
                go.Release(logins.Length);
                var results = await Task.WhenAll(opens);

                Assert.Single(results.OfType<OkObjectResult>());
                Assert.Equal(logins.Length - 1, results.OfType<ConflictObjectResult>().Count());
                Assert.Single(results.Select(ShiftIdOf).Distinct());
            }
            finally
            {
                foreach (var login in logins) await login.DisposeAsync();
            }

            await using var check = scratch.Context();
            Assert.Equal(1, await check.StartingCashEntries.CountAsync());
        }
    }

    [Fact]
    public async Task A_sale_at_another_branch_or_on_the_next_business_day_stays_out_of_this_shift()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await SeedBranchesAsync(scratch);

        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8));
        var todayStart = today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddHours(-8);
        await using (var db = scratch.Context())
        {
            // Yesterday's Makati shift was never closed (the end-of-day sweep hasn't run yet).
            db.StartingCashEntries.Add(new StartingCash
            {
                Id = 1, AuthUserId = "portal-cashier-7", CashierName = "Ana Cruz", LocationId = 8,
                BusinessDate = today.AddDays(-1), Amount = 1000m, CreatedAt = todayStart.AddHours(-15),
            });
            db.StartingCashEntries.Add(new StartingCash
            {
                Id = 2, AuthUserId = "portal-cashier-7", CashierName = "Ana Cruz", LocationId = 8,
                BusinessDate = today, Amount = 1000m, CreatedAt = todayStart.AddMinutes(1),
            });
            db.StartingCashEntries.Add(new StartingCash
            {
                Id = 3, AuthUserId = "portal-manager-3", CashierName = "Ben Reyes", LocationId = 9,
                BusinessDate = today, Amount = 800m, CreatedAt = todayStart.AddMinutes(1),
            });
            await db.SaveChangesAsync();
        }

        await using (var ben = new Login(scratch, Ben))
        {
            await ben.CashSaleAsync(12, 500m); // Makati, today
            await ben.Checkout.CreateOrderAsync(new CreateOrderDto
            {
                OrderType = "Store", LocationId = 9, PaymentMethod = "Cash", AmountTendered = 200m,
                ClientRequestId = Guid.NewGuid().ToString("N"),
                Items = [new CartItemDto { VariationId = 11, Quantity = 1 }],
            }); // Ortigas, today
        }

        await using var calc = scratch.Context();
        var totals = await ShiftCashCalculator.CalculateAsync(calc, [1, 2, 3], DateTime.UtcNow);
        Assert.Equal(0m, totals[1].CashSales);      // today's sale is not yesterday's
        Assert.Equal(350m, totals[2].CashSales);    // Makati, today
        Assert.Equal(150m, totals[2].ChangeGiven);
        Assert.Equal(180m, totals[3].CashSales);    // Ortigas, today
        Assert.Equal(20m, totals[3].ChangeGiven);
    }

    [Fact]
    public async Task Refunds_kept_change_and_older_orders_each_count_once_across_both_staff()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await SeedBranchesAsync(scratch);

        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8));
        var opened = today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddHours(-8).AddMinutes(5);
        await using (var db = scratch.Context())
        {
            db.StartingCashEntries.Add(new StartingCash
            {
                Id = 1, AuthUserId = "portal-cashier-7", CashierName = "Ana Cruz", LocationId = 8,
                BusinessDate = today, Amount = 1000m, CreatedAt = opened,
            });
            // An older paid order whose payment row was backfilled: counted once, through the payment.
            Sale(db, opened.AddMinutes(1), "Cash", 100m, 100m);
            // An older paid order with no payment row at all: counted once, from the order.
            db.Orders.Add(new Order
            {
                OrderId = 9001, OrderNumber = "ORD-LEGACY-1", OrderType = "Walk-in", OrderSource = "POS", LocationId = 8,
                SubmittedBy = 3, PaymentMethod = "Cash", PaymentStatus = "Paid", OrderStatus = "Completed",
                TotalAmount = 50m, CreatedAt = opened.AddMinutes(2), UpdatedAt = opened.AddMinutes(2),
            });
            await db.SaveChangesAsync();
        }

        int refundedOrderId;
        await using (var ana = new Login(scratch, Ana))
        await using (var ben = new Login(scratch, Ben))
        {
            await ana.Checkout.CreateOrderAsync(new CreateOrderDto
            {
                OrderType = "Store", LocationId = 8, PaymentMethod = "Cash", AmountTendered = 200m, KeepChange = true,
                ClientRequestId = Guid.NewGuid().ToString("N"),
                Items = [new CartItemDto { VariationId = 11, Quantity = 1 }],
            }); // ₱180, customer lets the store keep ₱20
            refundedOrderId = (await ben.CashSaleAsync(12, 400m)).OrderId; // ₱350, ₱50 change
            await GcashSaleAsync(scratch, 8, 240m, 3, DateTime.UtcNow);
        }

        await using (var db = scratch.Context())
        {
            db.RefundRequests.Add(new RefundRequest
            {
                OrderId = refundedOrderId, VariationId = 12, LocationId = 8, QuantityToReturn = 1, Reason = "Damaged",
                RefundMethod = "Cash", Status = "Approved", RequestedBy = 7, ApprovedBy = 3, RefundAmount = 350m,
                ApprovedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        await using var calc = scratch.Context();
        var shift = (await ShiftCashCalculator.CalculateAsync(calc, [1], DateTime.UtcNow.AddSeconds(1)))[1];
        Assert.Equal(100m + 50m + 180m + 350m, shift.CashSales);
        Assert.Equal(20m, shift.KeptChange);
        Assert.Equal(50m, shift.ChangeGiven);
        Assert.Equal(350m, shift.CashRefunds);
        Assert.Equal(240m, shift.NonCashSales);
        // ₱1,000 + ₱680 sales + ₱20 kept − ₱350 refunded.
        Assert.Equal(1350m, shift.ExpectedCash(1000m));
    }

    [Fact]
    public async Task The_migration_names_two_shifts_for_one_branch_day_instead_of_merging_them()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await using (var db = scratch.Context())
        {
            await db.GetService<IMigrator>().MigrateAsync("20261204121033_AddProbeInsights");
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO public."Locations" ("LocationId", "LocationName", "LocationType", "CreatedAt") VALUES (8, 'Makati Branch', 'Store', now());
                INSERT INTO public."StartingCashEntries" ("Id", "AuthUserId", "CashierName", "LocationId", "BusinessDate", "Amount", "CreatedAt", "AutoClosed")
                VALUES (41, 'portal-cashier-7', 'Ana Cruz', 8, DATE '2026-11-20', 1000, now(), false),
                       (42, 'portal-manager-3', 'Ben Reyes', 8, DATE '2026-11-20', 1000, now(), false);
                """);
        }

        await using (var db = scratch.Context())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync());
            Assert.Contains("branch 8 on 2026-11-20: entries 41, 42", error.MessageText);
        }

        // Once a person settles the duplicate (see MONEY-AUDIT-SHARED-SHIFT.md), the migration goes through.
        await using (var db = scratch.Context())
        {
            await db.Database.ExecuteSqlRawAsync("""DELETE FROM public."StartingCashEntries" WHERE "Id" = 42""");
            await db.Database.MigrateAsync();
        }
    }
}
