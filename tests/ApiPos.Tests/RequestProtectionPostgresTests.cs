using Api.Contracts.OrderManagement;
using Api.Contracts.Refund;
using Api.Middlewares;
using Applications.Audit;
using Applications.Interfaces;
using Applications.Probe;
using Applications.RequestProtection;
using Applications.Services;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ApiPos.Tests;

/// <summary>
/// Issue #66 against real Postgres: two API replicas share one allowance and one PROBE capacity, a restart
/// keeps a running cooldown, and two terminals deciding the same order or refund at once produce one
/// decision and one set of effects. The decision tests don't use the middleware at all, so they show the
/// guarantee holds with RATE_LIMIT_ENABLED=false. Set POS_TEST_POSTGRES as for the other Postgres tests;
/// without it these return immediately.
/// </summary>
public class RequestProtectionPostgresTests
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("POS_TEST_POSTGRES");
    private static readonly CurrentUserContext ManagerA = PosHarness.Staff("portal-mgr-a", "Ana Reyes", "Manager", 8);
    private static readonly CurrentUserContext ManagerB = PosHarness.Staff("portal-mgr-b", "Ben Sy", "Manager", 8);

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Scratch : IAsyncDisposable
    {
        private readonly string _admin;
        private readonly string _name = $"pos_protect_test_{Guid.NewGuid():N}";
        private readonly List<NpgsqlDataSource> _sources = [];
        public string ConnectionString { get; }

        public Scratch(string server)
        {
            _admin = new NpgsqlConnectionStringBuilder(server) { Database = "postgres", Pooling = false }.ConnectionString;
            ConnectionString = new NpgsqlConnectionStringBuilder(server) { Database = _name, Pooling = false }.ConnectionString;
        }

        public PosDbContext Context() => new(new DbContextOptionsBuilder<PosDbContext>().UseNpgsql(ConnectionString).Options);

        /// <summary>One API replica's connection pool.</summary>
        public NpgsqlDataSource Replica()
        {
            var source = NpgsqlDataSource.Create(ConnectionString);
            _sources.Add(source);
            return source;
        }

        public async Task MigrateAsync()
        {
            await using var db = Context();
            await db.Database.MigrateAsync();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var source in _sources) await source.DisposeAsync();
            await using var connection = new NpgsqlConnection(_admin);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_name}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    // ── Shared throttles ──

    [Fact]
    public async Task Alternating_replicas_enforce_one_allowance_and_a_restart_keeps_the_cooldown()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await scratch.MigrateAsync();
        var clock = new Clock(DateTimeOffset.UtcNow);
        var a = new PostgresRateLimitStore(scratch.Replica(), clock);
        var b = new PostgresRateLimitStore(scratch.Replica(), clock);
        var window = TimeSpan.FromSeconds(5);

        Assert.True((await a.TryAcquireAsync("user:1::PUT:approve::orderId=1", null, 1, window)).Allowed);
        clock.Now += TimeSpan.FromSeconds(1);
        var onB = await b.TryAcquireAsync("user:1::PUT:approve::orderId=1", null, 1, window);
        Assert.False(onB.Allowed);
        Assert.Equal(4, onB.RetryAfterSeconds);

        // Replica A restarts: a new process, nothing in memory.
        var restarted = new PostgresRateLimitStore(scratch.Replica(), clock);
        clock.Now += TimeSpan.FromSeconds(1);
        var afterRestart = await restarted.TryAcquireAsync("user:1::PUT:approve::orderId=1", null, 1, window);
        Assert.False(afterRestart.Allowed);
        Assert.Equal(3, afterRestart.RetryAfterSeconds);

        clock.Now += TimeSpan.FromSeconds(3);
        Assert.True((await b.TryAcquireAsync("user:1::PUT:approve::orderId=1", null, 1, window)).Allowed);
    }

    [Fact]
    public async Task Concurrent_requests_on_two_replicas_admit_exactly_one()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await scratch.MigrateAsync();
        var a = new PostgresRateLimitStore(scratch.Replica());
        var b = new PostgresRateLimitStore(scratch.Replica());

        var decisions = await Task.WhenAll(Enumerable.Range(0, 10).Select(i =>
            (i % 2 == 0 ? a : b).TryAcquireAsync("user:1::PUT:complete-payment::orderId=7", null, 1, TimeSpan.FromSeconds(5))));

        Assert.Single(decisions, d => d.Allowed);
    }

    [Fact]
    public async Task A_holder_and_a_burst_policy_behave_the_same_across_replicas()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await scratch.MigrateAsync();
        var clock = new Clock(new DateTimeOffset(2026, 12, 7, 10, 0, 1, TimeSpan.Zero));
        var a = new PostgresRateLimitStore(scratch.Replica(), clock);
        var b = new PostgresRateLimitStore(scratch.Replica(), clock);

        Assert.True((await a.TryAcquireAsync("send", "confirmation-1", 1, TimeSpan.FromSeconds(30))).Allowed);
        Assert.True((await b.TryAcquireAsync("send", "confirmation-1", 1, TimeSpan.FromSeconds(30))).Allowed);
        Assert.False((await b.TryAcquireAsync("send", "confirmation-2", 1, TimeSpan.FromSeconds(30))).Allowed);

        for (var i = 0; i < 5; i++)
            Assert.True((await (i % 2 == 0 ? a : b).TryAcquireAsync("uploads", null, 5, TimeSpan.FromSeconds(10))).Allowed);
        Assert.False((await a.TryAcquireAsync("uploads", null, 5, TimeSpan.FromSeconds(10))).Allowed);
    }

    // ── Shared PROBE capacity ──

    [Fact]
    public async Task Replicas_share_the_PROBE_capacity_and_a_dead_workers_slot_expires()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await scratch.MigrateAsync();
        var clock = new Clock(DateTimeOffset.UtcNow);
        var options = new ProbeCapacityOptions { Capacity = 2, Lease = TimeSpan.FromSeconds(60) };
        var a = new ProbeGenerationCapacity(scratch.Replica(), options, NullLogger.For<ProbeGenerationCapacity>(), clock);
        var b = new ProbeGenerationCapacity(scratch.Replica(), options, NullLogger.For<ProbeGenerationCapacity>(), clock);

        var first = await a.TryAcquireAsync(ProbeGenerationPurposes.Advisor, "mgr-1");
        var second = await b.TryAcquireAsync(ProbeGenerationPurposes.Insights, "morning-run");
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(await a.TryAcquireAsync(ProbeGenerationPurposes.Advisor, "mgr-2"));

        await second!.DisposeAsync();
        var third = await a.TryAcquireAsync(ProbeGenerationPurposes.Advisor, "mgr-2");
        Assert.NotNull(third);

        // Replica A dies holding two slots: once the lease runs out, replica B can generate again.
        Assert.Null(await b.TryAcquireAsync(ProbeGenerationPurposes.Advisor, "mgr-3"));
        clock.Now += TimeSpan.FromSeconds(61);
        await using var afterExpiry = await b.TryAcquireAsync(ProbeGenerationPurposes.Advisor, "mgr-3");
        Assert.NotNull(afterExpiry);

        await first!.DisposeAsync();
        await third!.DisposeAsync();
    }

    // ── Exactly-once decisions across terminals ──

    private sealed class CountingInventory : IInventoryService
    {
        private int _restores;
        public int Restores => _restores;
        public Task<Api.Contracts.Inventory.StockResponseDto> ReceiveStockAsync(Api.Contracts.Inventory.StockReceivingDto dto) => throw new NotSupportedException();
        public Task<List<Api.Contracts.Inventory.StockReceivingResponseDto>> GetStockReceivingHistoryAsync(IReadOnlyCollection<int>? allowedLocationIds = null) => throw new NotSupportedException();
        public Task<Api.Contracts.Inventory.StockReceivingPageDto> GetStockReceivingPageAsync(Api.Contracts.Inventory.StockReceivingPageQueryDto query, IReadOnlyCollection<int>? allowedLocationIds) => throw new NotSupportedException();
        public Task<List<Api.Contracts.Inventory.StockResponseDto>> GetStockLevelsAsync(int? locationId, IReadOnlyCollection<int>? allowedLocationIds) => throw new NotSupportedException();
        public Task<List<Api.Contracts.Inventory.StockResponseDto>> GetStockByLocationAsync(int locationId) => throw new NotSupportedException();
        public Task<List<Api.Contracts.Inventory.StockResponseDto>> GetAllStockAsync() => throw new NotSupportedException();
        public Task<List<Api.Contracts.Inventory.StockMovementResponseDto>> GetStockMovementsAsync(int? locationId, DateTime? from, DateTime? to, int? variationId = null) => throw new NotSupportedException();
        public Task<List<Api.Contracts.Inventory.LowStockAlertDto>> GetLowStockAlertsAsync() => throw new NotSupportedException();
        public Task DeductStockAsync(int variationId, int locationId, int quantity, int? orderId = null, string movementType = "Sale", string? reference = null, string? notes = null) => Task.CompletedTask;
        public Task RestoreStockAsync(int variationId, int locationId, int quantity, int? orderId = null, string movementType = "Refund", string? reference = null)
        {
            Interlocked.Increment(ref _restores);
            return Task.CompletedTask;
        }
        public Task RecordStockLossAsync(int variationId, int locationId, int quantity, int? orderId = null, string? reference = null, string? notes = null)
        {
            Interlocked.Increment(ref _restores);
            return Task.CompletedTask;
        }
        public Task<Api.Contracts.Inventory.StockAdjustmentResponseDto> SubmitStockAdjustmentAsync(Api.Contracts.Inventory.StockAdjustmentRequestDto dto) => throw new NotSupportedException();
        public Task<Api.Contracts.Inventory.StockAdjustmentResponseDto> ApproveStockAdjustmentAsync(int adjustmentId, int approvedBy) => throw new NotSupportedException();
    }

    private sealed class NoNotifications : IRefundNotificationService
    {
        public Task NotifyRefundApprovedAsync(int locationId, RefundResponseDto refund) => Task.CompletedTask;
    }

    /// <summary>
    /// HttpContextAccessor keeps its request in a static AsyncLocal, so two in one test flow would share the last
    /// request set. Each terminal keeps its own.
    /// </summary>
    private sealed class OwnAccessor : Microsoft.AspNetCore.Http.IHttpContextAccessor
    {
        public Microsoft.AspNetCore.Http.HttpContext? HttpContext { get; set; }
    }

    /// <summary>One terminal: its own connection, manager session, services and request.</summary>
    private sealed class Terminal : IAsyncDisposable
    {
        public PosDbContext Db { get; }
        public OrderManagementService Orders { get; }
        public RefundService Refunds { get; }
        public OrderDecisionRunner Runner { get; }

        public Terminal(Scratch scratch, CurrentUserContext manager, CountingInventory inventory, string? key = null)
        {
            Db = scratch.Context();
            var accessor = new OwnAccessor();
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, Db);
            var http = new Microsoft.AspNetCore.Http.DefaultHttpContext
            {
                RequestServices = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services),
            };
            http.Items["CurrentUser"] = manager;
            if (key is not null) http.Request.Headers[RateLimitingMiddleware.IdempotencyHeader] = key;
            accessor.HttpContext = http;
            var audit = new AuditLogService(new FakeAuditWriter(), accessor, new AuditDeliveryOptions { Requested = false }, new ListLogger<AuditLogService>());
            Orders = new OrderManagementService(Db, inventory, accessor, audit, new FakeStaffIdentity(accessor));
            Refunds = new RefundService(Db, inventory, accessor, new NoNotifications(), audit);
            Runner = new OrderDecisionRunner(Db, accessor);
        }

        public Task<DecisionResult<OrderManagementResponseDto>> RejectOrderAsync() =>
            Runner.RunAsync(DecisionTarget.Order(1), "reject-order", new RejectOrderDto { RejectedBy = 2, RejectionRemarks = "Out of stock" },
                () => Orders.RejectOrderAsync(1, new RejectOrderDto { RejectedBy = 2, RejectionRemarks = "Out of stock" }),
                () => Orders.GetOrderAsync(1));

        public Task<DecisionResult<OrderManagementResponseDto>> ApproveOrderAsync() =>
            Runner.RunAsync(DecisionTarget.Order(1), "approve-order", new ApproveOrderDto { ApprovedBy = 2 },
                () => Orders.ApproveOrderAsync(1, new ApproveOrderDto { ApprovedBy = 2 }),
                () => Orders.GetOrderAsync(1));

        public Task<DecisionResult<RefundResponseDto>> DecideRefundAsync(bool approve) =>
            Runner.RunAsync(DecisionTarget.Refund(2, 5), approve ? "approve-refund" : "reject-refund", new ApproveRefundDto { ApprovedBy = 2 },
                () => approve ? Refunds.ApproveRefundAsync(5, new ApproveRefundDto { ApprovedBy = 2 }) : Refunds.RejectRefundAsync(5, new ApproveRefundDto { ApprovedBy = 2 }),
                () => Refunds.GetRefundAsync(5));

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private static async Task SeedAsync(Scratch scratch)
    {
        await scratch.MigrateAsync();
        await using var db = scratch.Context();
        var now = DateTime.UtcNow;
        db.Locations.Add(new Location { LocationId = 8, LocationName = "Makati Branch", CreatedAt = now });
        db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya", ProductCategory = "Spreads" });
        db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "UH-300|Jar|300g" });
        foreach (var who in new[] { ManagerA, ManagerB })
            db.PosUserLocations.Add(new PosUserLocation { AuthUserId = who.PortalUserId!, LocationId = 8, IsPrimary = true });
        // Order 1: an online order waiting for approval. Order 2: a completed sale with one pending refund.
        db.Orders.Add(new Order
        {
            OrderId = 1, OrderNumber = "ORD-1", OrderType = "Online", OrderSource = "Ecommerce", LocationId = 8,
            PaymentMethod = "GCash", PaymentStatus = "Paid", OrderStatus = "Pending", TotalAmount = 1000m, CreatedAt = now, UpdatedAt = now,
        });
        db.OrderItems.Add(new OrderItem { OrderId = 1, VariationId = 11, Quantity = 2, UnitPrice = 500m, Subtotal = 1000m });
        db.Orders.Add(new Order
        {
            OrderId = 2, OrderNumber = "ORD-2", OrderType = "Store", OrderSource = "POS", LocationId = 8,
            PaymentMethod = "Cash", PaymentStatus = "Paid", OrderStatus = "Completed", TotalAmount = 500m, CreatedAt = now, UpdatedAt = now,
        });
        db.OrderItems.Add(new OrderItem { OrderId = 2, VariationId = 11, Quantity = 1, UnitPrice = 500m, Subtotal = 500m });
        db.RefundRequests.Add(new RefundRequest
        {
            RefundRequestId = 5, OrderId = 2, VariationId = 11, LocationId = 8, QuantityToReturn = 1, RefundAmount = 500m,
            Reason = "Wrong flavor", Status = "Pending", RequestedBy = 1, CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Two_terminals_rejecting_one_order_at_once_restore_its_stock_once()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await SeedAsync(scratch);
        var inventory = new CountingInventory();
        await using var a = new Terminal(scratch, ManagerA, inventory, key: "terminal-a");
        await using var b = new Terminal(scratch, ManagerB, inventory, key: "terminal-b");

        var results = await Task.WhenAll(a.RejectOrderAsync(), b.RejectOrderAsync());

        Assert.Single(results, r => r.Outcome == DecisionOutcome.Done);
        var loser = Assert.Single(results, r => r.Outcome == DecisionOutcome.Conflict);
        Assert.Equal("Cancelled", loser.Value!.OrderStatus);
        Assert.Equal(1, inventory.Restores);
        await using var check = scratch.Context();
        Assert.Equal(1, await check.OrderStatusHistories.CountAsync(h => h.OrderId == 1 && h.NewStatus == "Cancelled"));
        Assert.Equal(1, await check.OperationRecords.CountAsync());
    }

    [Fact]
    public async Task Conflicting_approve_and_reject_produce_one_decision_and_the_other_terminal_sees_it()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await SeedAsync(scratch);
        var inventory = new CountingInventory();
        await using var a = new Terminal(scratch, ManagerA, inventory);
        await using var b = new Terminal(scratch, ManagerB, inventory);

        var results = await Task.WhenAll(a.ApproveOrderAsync(), b.RejectOrderAsync());

        var winner = Assert.Single(results, r => r.Outcome == DecisionOutcome.Done);
        var loser = Assert.Single(results, r => r.Outcome == DecisionOutcome.Conflict);
        Assert.Equal(winner.Value!.OrderStatus, loser.Value!.OrderStatus);
        await using var check = scratch.Context();
        Assert.Equal(1, await check.OrderStatusHistories.CountAsync(h => h.OrderId == 1 && h.OldStatus == "Pending"));
        Assert.Equal(winner.Value.OrderStatus == "Cancelled" ? 1 : 0, inventory.Restores);
    }

    [Fact]
    public async Task Two_managers_approving_one_refund_at_once_return_the_stock_once()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await SeedAsync(scratch);
        var inventory = new CountingInventory();
        await using var a = new Terminal(scratch, ManagerA, inventory, key: "approve-a");
        await using var b = new Terminal(scratch, ManagerB, inventory, key: "approve-b");

        var results = await Task.WhenAll(a.DecideRefundAsync(approve: true), b.DecideRefundAsync(approve: true));

        Assert.Single(results, r => r.Outcome == DecisionOutcome.Done);
        Assert.Equal("Approved", Assert.Single(results, r => r.Outcome == DecisionOutcome.Conflict).Value!.Status);
        Assert.Equal(1, inventory.Restores);
    }

    [Fact]
    public async Task Approve_and_reject_on_one_refund_at_once_leave_one_decision()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await SeedAsync(scratch);
        var inventory = new CountingInventory();
        await using var a = new Terminal(scratch, ManagerA, inventory);
        await using var b = new Terminal(scratch, ManagerB, inventory);

        var results = await Task.WhenAll(a.DecideRefundAsync(approve: true), b.DecideRefundAsync(approve: false));

        var winner = Assert.Single(results, r => r.Outcome == DecisionOutcome.Done);
        Assert.Equal(winner.Value!.Status, Assert.Single(results, r => r.Outcome == DecisionOutcome.Conflict).Value!.Status);
        Assert.Equal(winner.Value.Status == "Approved" ? 1 : 0, inventory.Restores);
    }

    [Fact]
    public async Task A_retry_on_another_connection_after_the_commit_gets_the_recorded_result()
    {
        if (string.IsNullOrWhiteSpace(Server)) return;
        await using var scratch = new Scratch(Server);
        await SeedAsync(scratch);
        var inventory = new CountingInventory();
        await using (var first = new Terminal(scratch, ManagerA, inventory, key: "approve-1"))
            Assert.Equal(DecisionOutcome.Done, (await first.DecideRefundAsync(approve: true)).Outcome);

        // The response was lost; the terminal sends the same operation again (another replica, a new connection).
        await using var retry = new Terminal(scratch, ManagerA, inventory, key: "approve-1");
        var replay = await retry.DecideRefundAsync(approve: true);

        Assert.Equal(DecisionOutcome.Replayed, replay.Outcome);
        Assert.Equal("Approved", replay.Value!.Status);
        Assert.Equal(1, inventory.Restores);
    }
}
