using Api.Contracts.OrderManagement;
using Api.Middlewares;
using Applications.Services;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace ApiPos.Tests;

/// <summary>
/// Issue #80: the Order Management screen reads one page at a time. Tabs, status filters, channel, search
/// and branch scope are applied before the page is cut; counts cover the whole scope; ties on the
/// creation time keep a stable order. The same cases run against PostgreSQL when POS_TEST_POSTGRES is set.
/// </summary>
public class OrderPageTests
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("POS_TEST_POSTGRES");
    private static readonly CurrentUserContext Owner = Super();
    private static readonly CurrentUserContext BranchManager = PosHarness.Staff("portal-mgr-8", "Mira Reyes", "Manager", 8);
    private static readonly DateTime T0 = new(2026, 6, 1, 2, 0, 0, DateTimeKind.Utc);

    private static CurrentUserContext Super()
    {
        var user = PosHarness.Staff("portal-owner", "Owner", "Super Admin");
        user.IsSuperUser = true;
        return user;
    }

    /// <summary>
    /// Branch 8: 30 Processing walk-in orders (ids 1–30, every pair created at the same moment), plus one
    /// order per special case. Branch 9: one Processing order. Hidden: a Pending order and an Online order.
    /// </summary>
    private static void Seed(PosDbContext db)
    {
        db.Locations.Add(new Location { LocationId = 8, LocationName = "Makati Branch", CreatedAt = T0 });
        db.Locations.Add(new Location { LocationId = 9, LocationName = "Pasig Branch", CreatedAt = T0 });
        db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya", ProductCategory = "Spreads" });
        db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "UH-1|Jar|250g" });
        db.PosUserLocations.Add(new PosUserLocation { AuthUserId = BranchManager.PortalUserId!, LocationId = 8, IsPrimary = true });

        Order Add(int id, string status, DateTime created, string type = "Walk-in", int location = 8, string source = "POS",
            string? remarks = null, string? contact = null)
        {
            var order = new Order
            {
                OrderId = id, OrderNumber = $"ORD-{id:0000}", OrderType = type, OrderSource = source, LocationId = location,
                PaymentMethod = "Cash", PaymentStatus = "Paid", OrderStatus = status, TotalAmount = 100m,
                RejectionRemarks = remarks, ContactPerson = contact, CreatedAt = created, UpdatedAt = created,
            };
            db.Orders.Add(order);
            db.OrderItems.Add(new OrderItem { OrderId = id, VariationId = 11, Quantity = 2, UnitPrice = 50m, Subtotal = 100m });
            return order;
        }
        void History(int orderId, string from, string to, string? remarks, int minutes) =>
            db.OrderStatusHistories.Add(new OrderStatusHistory
            {
                OrderId = orderId, OldStatus = from, NewStatus = to, Remarks = remarks, CreatedAt = T0.AddDays(40).AddMinutes(minutes),
            });

        // Pairs share a creation time: 1 & 2 at T0, 3 & 4 at T0+1h, ... The newest pair is 29 & 30.
        for (var id = 1; id <= 30; id++) Add(id, "Processing", T0.AddHours((id - 1) / 2));

        Add(101, "Shipped", T0.AddDays(-300), type: "Institutional", contact: "Juana Dela Cruz"); // old, still actionable
        Add(102, "Paid", T0.AddDays(1));
        Add(103, "Completed", T0.AddDays(2));
        Add(104, "Refund Requested", T0.AddDays(3));
        Add(105, "Refunded", T0.AddDays(4));
        // Refund rejected after an earlier rejection then a new request: the latest decision counts.
        Add(106, "Completed", T0.AddDays(5));
        History(106, "Refund Requested", "Completed", "Refund rejected: no receipt", 1);
        // Refund rejected first, then a later request was approved in part: latest decision is not a rejection.
        Add(107, "Completed", T0.AddDays(6));
        History(107, "Refund Requested", "Completed", "Refund rejected: wrong item", 1);
        History(107, "Refund Requested", "Completed", "Partial refund approved", 2);
        db.RefundRequests.Add(new RefundRequest
        {
            OrderId = 107, VariationId = 11, LocationId = 8, QuantityToReturn = 1, Reason = "Damaged", Status = "Approved",
            RefundAmount = 50m, CreatedAt = T0.AddDays(40), UpdatedAt = T0.AddDays(40),
        });
        Add(108, "Void Requested", T0.AddDays(7));
        Add(109, "Voided", T0.AddDays(8));
        Add(110, "Completed", T0.AddDays(9));
        History(110, "Void Requested", "Completed", "Void rejected: sale is valid", 1);
        Add(111, "Cancelled", T0.AddDays(10));
        Add(112, "Delivered", T0.AddDays(11), type: "Institutional");

        Add(201, "Processing", T0.AddDays(12), location: 9);
        Add(301, "Pending", T0.AddDays(13));
        Add(302, "Processing", T0.AddDays(14), type: "Online", source: "Ecommerce");
        db.SaveChanges();
    }

    private static IHttpContextAccessor SignedIn(PosDbContext db, CurrentUserContext user)
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, db);
        var http = new DefaultHttpContext
        {
            RequestServices = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services),
        };
        http.Items["CurrentUser"] = user;
        return new HttpContextAccessor { HttpContext = http };
    }

    private static OrderManagementService Service(PosDbContext db, CurrentUserContext user)
    {
        var accessor = SignedIn(db, user);
        var audit = new AuditLogService(new FakeAuditWriter(), accessor,
            new Applications.Audit.AuditDeliveryOptions { Requested = false }, new ListLogger<AuditLogService>());
        return new OrderManagementService(db, new NoopInventory(), accessor, audit, new FakeStaffIdentity(accessor));
    }

    private sealed class Database : IAsyncDisposable
    {
        private readonly string? _admin;
        private readonly string? _name;
        private readonly string? _connection;
        private readonly string _memory = Guid.NewGuid().ToString();

        private Database(string? server)
        {
            if (server is null) return;
            _name = $"pos_order_page_test_{Guid.NewGuid():N}";
            _admin = new NpgsqlConnectionStringBuilder(server) { Database = "postgres", Pooling = false }.ConnectionString;
            _connection = new NpgsqlConnectionStringBuilder(server) { Database = _name, Pooling = false }.ConnectionString;
        }

        public PosDbContext Context() => new(_connection is null
            ? new DbContextOptionsBuilder<PosDbContext>().UseInMemoryDatabase(_memory).Options
            : new DbContextOptionsBuilder<PosDbContext>().UseNpgsql(_connection).Options);

        public static async Task<Database> SeededAsync(string? server)
        {
            var database = new Database(server);
            await using var db = database.Context();
            if (server is not null) await db.GetService<IMigrator>().MigrateAsync();
            Seed(db);
            return database;
        }

        public async ValueTask DisposeAsync()
        {
            if (_admin is null) return;
            await using var connection = new NpgsqlConnection(_admin);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_name}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    public static TheoryData<bool> Providers => new() { false, true };

    private static async Task Run(bool postgres, Func<PosDbContext, Task> test)
    {
        if (postgres && string.IsNullOrWhiteSpace(Server)) return; // opt-in, like the other Postgres tests
        await using var database = await Database.SeededAsync(postgres ? Server : null);
        await using var db = database.Context();
        await test(db);
    }

    private static Task<OrderPageResponseDto> Page(PosDbContext db, CurrentUserContext user, string? tab = null, string? status = null,
        int page = 1, int size = 20, string? channel = null, string? search = null, int? location = null) =>
        Service(db, user).GetOrderPageAsync(new OrderPageQueryDto
        {
            Tab = tab, Status = status, Page = page, PageSize = size, Channel = channel, Search = search, LocationId = location,
        });

    private static List<int> Ids(OrderPageResponseDto page) => page.Items.Select(o => o.OrderId).ToList();

    [Theory, MemberData(nameof(Providers))]
    public Task Counts_cover_every_tab_and_status_filter(bool postgres) => Run(postgres, async db =>
    {
        var counts = (await Page(db, Owner)).Counts;

        Assert.Equal(32, counts.Active);           // 30 + 101 + branch 9's 201 (Pending and Online hidden)
        Assert.Equal(31, counts.Processing);
        Assert.Equal(1, counts.Shipped);
        Assert.Equal(1, counts.Paid);
        Assert.Equal(4, counts.Completed);         // 103, 107 (partial refund), 110 (void rejected), 112 Delivered; not 106
        Assert.Equal(1, counts.RefundRequested);
        Assert.Equal(2, counts.Refunded);          // 105, and 107's partial refund
        Assert.Equal(1, counts.RefundRejected);    // 106 only: 107's latest decision approved
        Assert.Equal(4, counts.Refunds);
        Assert.Equal(1, counts.VoidRequested);
        Assert.Equal(1, counts.Voided);
        Assert.Equal(1, counts.VoidRejected);
        Assert.Equal(3, counts.Voids);
        Assert.Equal(1, counts.Cancelled);
    });

    [Theory, MemberData(nameof(Providers))]
    public Task Each_tab_and_filter_lists_its_orders(bool postgres) => Run(postgres, async db =>
    {
        Assert.Equal([112, 110, 107, 103], Ids(await Page(db, Owner, "completed")));
        Assert.Equal([107, 106, 105, 104], Ids(await Page(db, Owner, "refunds")));
        Assert.Equal([106], Ids(await Page(db, Owner, "refunds", "rejected")));
        Assert.Equal([107, 105], Ids(await Page(db, Owner, "refunds", "refunded")));
        Assert.Equal([110, 109, 108], Ids(await Page(db, Owner, "voids")));
        Assert.Equal([110], Ids(await Page(db, Owner, "voids", "rejected")));
        Assert.Equal([101], Ids(await Page(db, Owner, "active", "shipped")));
        Assert.Equal([111], Ids(await Page(db, Owner, "cancelled")));
        Assert.Equal([102], Ids(await Page(db, Owner, "paid")));
    });

    [Theory, MemberData(nameof(Providers))]
    public Task Pages_are_capped_and_stable_across_tied_times(bool postgres) => Run(postgres, async db =>
    {
        var seen = new List<int>();
        for (var number = 1; number <= 5; number++)
        {
            var page = await Page(db, Owner, "active", "processing", number, size: 6, location: 8);
            Assert.True(page.Items.Count <= 6);
            Assert.Equal(30, page.Total);
            seen.AddRange(Ids(page));
        }

        // Newest first; within a tie the higher ID first. Every order exactly once.
        Assert.Equal(Enumerable.Range(1, 30).Reverse(), seen);
    });

    [Theory, MemberData(nameof(Providers))]
    public Task A_page_past_the_end_answers_with_the_last_page(bool postgres) => Run(postgres, async db =>
    {
        var page = await Page(db, Owner, "active", "processing", page: 99, size: 7, location: 8);

        Assert.Equal(5, page.Page);
        Assert.Equal([2, 1], Ids(page));
    });

    [Theory, MemberData(nameof(Providers))]
    public Task Search_and_channel_reach_orders_past_page_one(bool postgres) => Run(postgres, async db =>
    {
        // 101 is the oldest active order: last on the unfiltered Active tab.
        var byCustomer = await Page(db, Owner, "active", search: "dela cruz", size: 1);
        Assert.Equal([101], Ids(byCustomer));
        Assert.Equal(1, byCustomer.Counts.Active);

        Assert.Equal([101], Ids(await Page(db, Owner, "active", search: "ORD-0101", size: 1)));
        var institutional = await Page(db, Owner, "active", channel: "institutional");
        Assert.Equal([101], Ids(institutional));
        Assert.Equal(1, institutional.Counts.Completed); // 112 Delivered

        var walkIn = await Page(db, Owner, "active", channel: "walk-in", location: 8);
        Assert.Equal(30, walkIn.Total);
        Assert.DoesNotContain(101, Ids(walkIn));
    });

    [Theory, MemberData(nameof(Providers))]
    public Task A_branch_user_sees_only_their_branch(bool postgres) => Run(postgres, async db =>
    {
        var mine = await Page(db, BranchManager, "active", size: 100);
        Assert.Equal(31, mine.Counts.Active);
        Assert.DoesNotContain(201, Ids(mine));

        var other = await Page(db, BranchManager, "active", location: 9);
        Assert.Equal(0, other.Total);
        Assert.Empty(other.Items);

        // The full detail arrives with each row on the page.
        var row = (await Page(db, BranchManager, "refunds", "refunded")).Items.Single(o => o.OrderId == 107);
        Assert.Equal(1, row.Items.Single().RefundedQuantity);
        Assert.Equal(2, row.StatusHistory.Count);
        Assert.Equal("Makati Branch", row.LocationName);
    });
}
