using System.Text.Json;
using Api.Contracts.OrderManagement;
using Api.Middlewares;
using Applications.RequestProtection;
using Applications.Services;
using Domains.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;

namespace ApiPos.Tests;

/// <summary>
/// Issue #66: short-window throttles (per target, shared store, outage fallback) and exactly-once order
/// decisions (operation keys, replays, conflicts). The decision tests never touch the middleware, so they
/// hold with RATE_LIMIT_ENABLED=false.
/// </summary>
public class RequestProtectionTests
{
    private static readonly CurrentUserContext Manager = PosHarness.Staff("portal-mgr-8", "Ana Reyes", "Manager", 8);

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class BrokenStore : IRateLimitStore
    {
        public int Calls { get; private set; }
        public Task<RateLimitDecision> TryAcquireAsync(string key, string? holder, int maxRequests, TimeSpan window, CancellationToken ct = default)
        {
            Calls++;
            throw new TimeoutException("database unreachable");
        }
    }

    // ── Stores ──

    [Fact]
    public async Task A_cooldown_admits_one_request_and_says_how_long_to_wait()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var store = new InMemoryRateLimitStore(clock);

        Assert.True((await store.TryAcquireAsync("k", null, 1, TimeSpan.FromSeconds(5))).Allowed);
        clock.Now += TimeSpan.FromSeconds(2);
        var denied = await store.TryAcquireAsync("k", null, 1, TimeSpan.FromSeconds(5));
        Assert.False(denied.Allowed);
        Assert.Equal(3, denied.RetryAfterSeconds);

        clock.Now += TimeSpan.FromSeconds(3);
        Assert.True((await store.TryAcquireAsync("k", null, 1, TimeSpan.FromSeconds(5))).Allowed);
    }

    [Fact]
    public async Task The_holder_of_a_cooldown_may_retry_inside_it_and_nobody_else_may()
    {
        var store = new InMemoryRateLimitStore(new Clock(DateTimeOffset.UtcNow));

        Assert.True((await store.TryAcquireAsync("k", "op-1", 1, TimeSpan.FromSeconds(5))).Allowed);
        Assert.True((await store.TryAcquireAsync("k", "op-1", 1, TimeSpan.FromSeconds(5))).Allowed);
        Assert.False((await store.TryAcquireAsync("k", "op-2", 1, TimeSpan.FromSeconds(5))).Allowed);
        Assert.False((await store.TryAcquireAsync("k", null, 1, TimeSpan.FromSeconds(5))).Allowed);
    }

    [Fact]
    public async Task A_burst_policy_counts_requests_in_its_window()
    {
        var store = new InMemoryRateLimitStore(new Clock(DateTimeOffset.UtcNow));
        for (var i = 0; i < 3; i++)
            Assert.True((await store.TryAcquireAsync("k", null, 3, TimeSpan.FromSeconds(10))).Allowed);
        Assert.False((await store.TryAcquireAsync("k", null, 3, TimeSpan.FromSeconds(10))).Allowed);
    }

    [Fact]
    public async Task While_the_shared_store_is_down_each_replica_still_throttles_in_memory()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var shared = new BrokenStore();
        var store = new ResilientRateLimitStore(shared, new InMemoryRateLimitStore(clock), new RateLimitOptions(),
            NullLogger.For<ResilientRateLimitStore>(), clock);

        Assert.True((await store.TryAcquireAsync("k", null, 1, TimeSpan.FromSeconds(5))).Allowed);
        Assert.False((await store.TryAcquireAsync("k", null, 1, TimeSpan.FromSeconds(5))).Allowed);
        Assert.Equal(1, shared.Calls); // not retried on every request while it's down

        clock.Now += TimeSpan.FromSeconds(31);
        await store.TryAcquireAsync("other", null, 1, TimeSpan.FromSeconds(5));
        Assert.Equal(2, shared.Calls);
    }

    [Fact]
    public void Deployment_settings_retune_a_named_policy_and_pick_the_store()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RATE_LIMIT_POLICY_TRANSACTION_WINDOW_SECONDS"] = "12",
            ["RATE_LIMIT_POLICY_REPORT_SEND_WINDOW_SECONDS"] = "90",
            ["RATE_LIMIT_STORE"] = "memory",
        }).Build();

        var options = RateLimitOptions.From(configuration);

        Assert.True(options.Enabled);
        Assert.Equal(RateLimitOptions.Memory, options.Store);
        Assert.Equal((12, 1), options.Resolve(new RateLimitAttribute { Policy = RateLimitPolicies.Transaction, WindowSeconds = 5 }));
        Assert.Equal((90, 1), options.Resolve(new RateLimitAttribute { Policy = RateLimitPolicies.ReportSend, WindowSeconds = 30 }));
        Assert.Equal((5, 1), options.Resolve(new RateLimitAttribute { WindowSeconds = 5 }));
        Assert.Equal(RateLimitOptions.Shared, RateLimitOptions.From(new ConfigurationBuilder().Build()).Store);
    }

    // ── Middleware ──

    private sealed class Pipeline
    {
        public int Reached { get; private set; }
        public RateLimitingMiddleware Middleware { get; }

        public Pipeline(RateLimitOptions? options = null)
        {
            Middleware = new RateLimitingMiddleware(_ => { Reached++; return Task.CompletedTask; },
                NullLogger.For<RateLimitingMiddleware>(), options ?? new RateLimitOptions(), new InMemoryRateLimitStore());
        }

        public async Task<HttpContext> SendAsync(PosHarness pos, RateLimitAttribute attribute, int orderId, string? key = null)
        {
            pos.SignIn(Manager);
            var http = (DefaultHttpContext)pos.Accessor.HttpContext!;
            http.Request.Method = "PUT";
            http.Request.Path = $"/api-pos/order-management/orders/{orderId}/approve";
            http.Request.RouteValues["orderId"] = orderId.ToString();
            if (key is not null) http.Request.Headers[RateLimitingMiddleware.IdempotencyHeader] = key;
            http.Response.Body = new MemoryStream();
            http.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask,
                Microsoft.AspNetCore.Routing.Patterns.RoutePatternFactory.Parse("api-pos/order-management/orders/{orderId:int}/approve"),
                0, new EndpointMetadataCollection(attribute), "approve"));
            await Middleware.InvokeAsync(http);
            return http;
        }
    }

    private static RateLimitAttribute PerOrder(bool honorsKey = true) => new()
    {
        Policy = RateLimitPolicies.Transaction, WindowSeconds = 5, MaxRequests = 1, Target = "orderId",
        HonorsOperationKey = honorsKey, Message = "This order is already being approved.",
    };

    [Fact]
    public async Task A_manager_can_approve_order_A_then_order_B_straight_away_but_not_A_twice()
    {
        using var pos = new PosHarness();
        var pipeline = new Pipeline();

        await pipeline.SendAsync(pos, PerOrder(), 1);
        await pipeline.SendAsync(pos, PerOrder(), 2);
        var repeat = await pipeline.SendAsync(pos, PerOrder(), 1);

        Assert.Equal(2, pipeline.Reached);
        Assert.Equal(StatusCodes.Status429TooManyRequests, repeat.Response.StatusCode);
        var wait = int.Parse(repeat.Response.Headers.RetryAfter.ToString());
        Assert.InRange(wait, 1, 5);
        repeat.Response.Body.Position = 0;
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(repeat.Response.Body);
        Assert.Equal("This order is already being approved.", body.GetProperty("message").GetString());
        Assert.Equal(wait, body.GetProperty("retryAfterSeconds").GetInt32());
    }

    [Fact]
    public async Task A_retry_with_the_same_operation_key_reaches_its_recorded_result_only_where_keys_are_honoured()
    {
        using var pos = new PosHarness();
        var honoured = new Pipeline();
        await honoured.SendAsync(pos, PerOrder(), 1, key: "op-1");
        await honoured.SendAsync(pos, PerOrder(), 1, key: "op-1");
        var other = await honoured.SendAsync(pos, PerOrder(), 1, key: "op-2");
        Assert.Equal(2, honoured.Reached);
        Assert.Equal(StatusCodes.Status429TooManyRequests, other.Response.StatusCode);

        var ignored = new Pipeline();
        await ignored.SendAsync(pos, PerOrder(honorsKey: false), 1, key: "op-1");
        await ignored.SendAsync(pos, PerOrder(honorsKey: false), 1, key: "op-1");
        Assert.Equal(1, ignored.Reached);
    }

    [Fact]
    public async Task With_the_middleware_off_nothing_is_throttled()
    {
        using var pos = new PosHarness();
        var pipeline = new Pipeline(new RateLimitOptions { Enabled = false });
        await pipeline.SendAsync(pos, PerOrder(), 1);
        await pipeline.SendAsync(pos, PerOrder(), 1);
        Assert.Equal(2, pipeline.Reached);
    }

    // ── Exactly-once decisions ──

    private sealed class Shop : IDisposable
    {
        public PosHarness Pos { get; } = new();
        public OrderManagementService Orders { get; }
        public OrderDecisionRunner Runner { get; }

        public Shop()
        {
            var db = Pos.Db;
            db.Locations.Add(new Location { LocationId = 8, LocationName = "Antipolo Store Branch", CreatedAt = DateTime.UtcNow });
            db.PosUserLocations.Add(new PosUserLocation { AuthUserId = Manager.PortalUserId!, LocationId = 8, IsPrimary = true });
            db.Orders.Add(new Order
            {
                OrderId = 1, OrderNumber = "ORD-1", OrderType = "Online", OrderSource = "Ecommerce", LocationId = 8,
                PaymentMethod = "GCash", PaymentStatus = "Paid", OrderStatus = "Pending", TotalAmount = 500m,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
            Orders = new OrderManagementService(db, new NoopInventory(), Pos.Accessor, Pos.Audit, new FakeStaffIdentity(Pos.Accessor));
            Runner = new OrderDecisionRunner(db, Pos.Accessor);
        }

        public void Request(string? key)
        {
            Pos.SignIn(Manager);
            if (key is not null) Pos.Accessor.HttpContext!.Request.Headers[RateLimitingMiddleware.IdempotencyHeader] = key;
        }

        public Task<DecisionResult<OrderManagementResponseDto>> ApproveAsync(string? key, int approvedBy = 5, Func<Task>? replayCheck = null)
        {
            Request(key);
            var dto = new ApproveOrderDto { ApprovedBy = approvedBy };
            return Runner.RunAsync(DecisionTarget.Order(1), "approve-order", dto,
                () => Orders.ApproveOrderAsync(1, dto), () => Orders.GetOrderAsync(1), replayCheck);
        }

        public Task<DecisionResult<OrderManagementResponseDto>> RejectAsync(string? key)
        {
            Request(key);
            var dto = new RejectOrderDto { RejectedBy = 6, RejectionRemarks = "Out of stock" };
            return Runner.RunAsync(DecisionTarget.Order(1), "reject-order", dto,
                () => Orders.RejectOrderAsync(1, dto), () => Orders.GetOrderAsync(1));
        }

        public int Decisions() => Pos.Db.OrderStatusHistories.Count(h => h.OrderId == 1 && h.OldStatus == "Pending");

        public void Dispose() => Pos.Dispose();
    }

    [Fact]
    public async Task A_retry_after_a_lost_response_gets_the_recorded_decision_not_a_second_one()
    {
        using var shop = new Shop();

        var first = await shop.ApproveAsync("op-1");
        var retry = await shop.ApproveAsync("op-1");

        Assert.Equal(DecisionOutcome.Done, first.Outcome);
        Assert.Equal(DecisionOutcome.Replayed, retry.Outcome);
        Assert.Equal("Processing", retry.Value!.OrderStatus);
        Assert.Equal(1, shop.Decisions());
        var record = Assert.Single(shop.Pos.Db.OperationRecords);
        Assert.Equal(("approve-order", "order:1", Manager.PortalUserId), (record.Action, record.Target, record.ActorId));
    }

    [Fact]
    public async Task An_operation_key_reused_with_other_inputs_is_refused()
    {
        using var shop = new Shop();
        await shop.ApproveAsync("op-1", approvedBy: 5);

        var reused = await shop.ApproveAsync("op-1", approvedBy: 9);
        var otherAction = await shop.RejectAsync("op-1");

        Assert.Equal(DecisionOutcome.KeyReused, reused.Outcome);
        Assert.Equal(DecisionOutcome.KeyReused, otherAction.Outcome);
        Assert.Equal(1, shop.Decisions());
    }

    [Fact]
    public async Task A_conflicting_decision_gets_the_committed_state_and_changes_nothing()
    {
        using var shop = new Shop();
        await shop.ApproveAsync("terminal-a");

        var reject = await shop.RejectAsync("terminal-b");

        Assert.Equal(DecisionOutcome.Conflict, reject.Outcome);
        Assert.Equal("Processing", reject.Value!.OrderStatus);
        Assert.Contains("already Processing", reject.Message);
        Assert.Equal(1, shop.Decisions());
        Assert.Single(shop.Pos.Db.OperationRecords); // the refused decision recorded nothing
    }

    [Fact]
    public async Task Without_a_key_a_repeat_is_still_answered_with_the_current_state()
    {
        using var shop = new Shop();
        await shop.ApproveAsync(null);

        var repeat = await shop.ApproveAsync(null);

        Assert.Equal(DecisionOutcome.Conflict, repeat.Outcome);
        Assert.Equal("Processing", repeat.Value!.OrderStatus);
        Assert.Equal(1, shop.Decisions());
    }

    [Fact]
    public async Task A_replay_checks_permissions_again()
    {
        using var shop = new Shop();
        await shop.ApproveAsync("op-1");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            shop.ApproveAsync("op-1", replayCheck: () => throw new InvalidOperationException("Invalid Manager PIN.")));
    }

    [Fact]
    public void Pins_are_left_out_of_the_stored_input_hash()
    {
        var a = OrderDecisionRunner.Hash("approve-refund", "order:1", new ApproveOrderDto { ApprovedBy = 5, PinCode = "1111" });
        var b = OrderDecisionRunner.Hash("approve-refund", "order:1", new ApproveOrderDto { ApprovedBy = 5, PinCode = "2222" });
        var c = OrderDecisionRunner.Hash("approve-refund", "order:1", new ApproveOrderDto { ApprovedBy = 6, PinCode = "1111" });
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }
}
