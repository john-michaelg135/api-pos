using System.Net;
using System.Text.Json;
using Applications.CourierTracking;
using Applications.StaffAlerts;
using Domains.Entities;
using Infrastructures.Externals;
using Microsoft.EntityFrameworkCore;

namespace ApiPos.Tests;

/// <summary>Lalamove courier tracking for institutional shipments (issue #31).</summary>
public class CourierTrackingTests
{
    private const string Key = "pk_test_0123456789abcdef";
    private const string Secret = "sk_test_secret_for_tests_only_0123456789";

    private static LalamoveOptions On() => LalamoveOptions.FromEnvironment(name => name switch
    {
        LalamoveOptions.FlagVariable => "true",
        LalamoveOptions.ApiKeyVariable => Key,
        LalamoveOptions.ApiSecretVariable => Secret,
        _ => null,
    });

    private static readonly LalamoveOptions Off = LalamoveOptions.FromEnvironment(_ => null);

    private sealed class FakeLalamove : ILalamoveClient
    {
        public Dictionary<string, LalamoveLookup> Bookings { get; } = new();
        public LalamoveLookup? Fail { get; set; }
        public int Calls { get; private set; }

        public void Set(string id, string status, bool driver = false) =>
            Bookings[id] = new LalamoveLookup(LalamoveLookupOutcome.Found,
                new LalamoveOrder(id, status, $"https://share.lalamove.com/?{id}", driver, [new LalamoveStop("Head Office", "1 Ayala Ave")]));

        public Task<LalamoveLookup> GetOrderAsync(string providerOrderId, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Fail is not null) return Task.FromResult(Fail);
            return Task.FromResult(Bookings.TryGetValue(providerOrderId, out var found)
                ? found
                : LalamoveLookup.Fail(LalamoveLookupOutcome.NotFound, "not_found"));
        }
    }

    private sealed class World : IDisposable
    {
        public PosHarness Pos { get; } = new();
        public FakeLalamove Lalamove { get; } = new();

        public World()
        {
            Pos.Db.Locations.Add(new Location { LocationId = 8, LocationName = "Makati Branch", CreatedAt = DateTime.UtcNow });
            Pos.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = "mgr-1", LocationId = 8, IsPrimary = true });
            Pos.Db.SaveChanges();
            Pos.SignIn(PosHarness.Staff("mgr-1", "Mara Manager", "POS Manager", 8));
            AddOrder(700, "ORD-20261201-0001");
            AddOrder(701, "ORD-20261201-0002");
        }

        public void AddOrder(int id, string number, string status = "Shipped", string type = "Institutional")
        {
            Pos.Db.Orders.Add(new Order
            {
                OrderId = id, OrderNumber = number, OrderType = type, OrderSource = "POS", LocationId = 8,
                PaymentMethod = "GCash", PaymentStatus = "Paid", OrderStatus = status, TotalAmount = 800m,
                ShipmentCourierReference = "https://share.lalamove.com/?manual",
                CreatedAt = DateTime.UtcNow.AddDays(-1), UpdatedAt = DateTime.UtcNow.AddDays(-1),
            });
            Pos.Db.SaveChanges();
        }

        public CourierTrackingService Service(LalamoveOptions? options = null) =>
            new(Pos.Db, Lalamove, options ?? On(), Pos.Accessor, new FakeStaffIdentity(Pos.Accessor), NullLogger.For<CourierTrackingService>());

        public void Dispose() => Pos.Dispose();
    }

    private static LalamoveWebhookEvent Status(string eventId, string bookingId, string status, DateTime at) =>
        new(eventId, LalamoveWebhook.StatusChanged, bookingId, status, null, at);

    private static readonly DateTime T0 = new(2026, 12, 4, 2, 0, 0, DateTimeKind.Utc);

    // ── Delivered by courier: staff alert ──

    [Fact]
    public async Task Courier_delivery_alerts_the_branch_once_to_confirm_delivery()
    {
        using var w = new World();
        w.Lalamove.Set("1000", LalamoveStatuses.PickedUp);
        var service = w.Service();
        await service.LinkAsync(700, "1000");
        Assert.Empty(w.Pos.Db.StaffAlerts);

        Assert.Equal(CourierTrackingService.WebhookResult.Applied,
            await service.HandleWebhookAsync(Status("evt-done", "1000", LalamoveStatuses.Completed, T0)));
        // A redelivery, a second event and linking the same booking again add nothing.
        await service.HandleWebhookAsync(Status("evt-done", "1000", LalamoveStatuses.Completed, T0));
        await service.HandleWebhookAsync(Status("evt-done-2", "1000", LalamoveStatuses.Completed, T0.AddMinutes(1)));
        w.Lalamove.Set("1000", LalamoveStatuses.Completed);
        await service.LinkAsync(700, "1000");

        var alert = Assert.Single(w.Pos.Db.StaffAlerts);
        Assert.Equal(StaffAlertKinds.CourierDelivered, alert.Kind);
        Assert.Equal(StaffAlertAccess.OrderManagementModule, alert.Module);
        Assert.Equal(StaffAlertAudiences.Branch, alert.Audience);
        Assert.Equal(8, alert.LocationId);
        Assert.Equal(700, alert.OrderId);
        Assert.Equal("/order-management?orderId=700&action=confirm-delivery", alert.LinkPath);
        Assert.Contains("awaiting delivery confirmation", alert.Body);
        Assert.Contains("ORD-20261201-0001", alert.Body);
        Assert.Equal("Shipped", (await w.Pos.Db.Orders.AsNoTracking().SingleAsync(o => o.OrderId == 700)).OrderStatus);
    }

    [Fact]
    public async Task Linking_a_booking_that_is_already_delivered_alerts_too()
    {
        using var w = new World();
        w.Lalamove.Set("1000", LalamoveStatuses.Completed);
        await w.Service().LinkAsync(700, "1000");
        Assert.Equal(StaffAlertKinds.CourierDelivered, Assert.Single(w.Pos.Db.StaffAlerts).Kind);
    }

    [Fact]
    public async Task No_alert_once_the_order_is_already_completed_in_POS()
    {
        using var w = new World();
        w.Lalamove.Set("1000", LalamoveStatuses.PickedUp);
        var service = w.Service();
        await service.LinkAsync(700, "1000");
        var order = await w.Pos.Db.Orders.SingleAsync(o => o.OrderId == 700);
        order.OrderStatus = "Completed";
        await w.Pos.Db.SaveChangesAsync();

        await service.HandleWebhookAsync(Status("evt-done", "1000", LalamoveStatuses.Completed, T0));
        Assert.Empty(w.Pos.Db.StaffAlerts);
    }

    // ── Flag ──

    [Theory]
    [InlineData(null, "manual")]
    [InlineData("false", "manual")]
    [InlineData("yes", "manual")]
    [InlineData("1", "manual")]
    [InlineData("TRUE", "unavailable")] // on, but no credentials
    public void Only_an_explicit_true_turns_tracking_on(string? flag, string mode)
    {
        var options = LalamoveOptions.FromEnvironment(name => name == LalamoveOptions.FlagVariable ? flag : null);
        Assert.Equal(mode, options.Mode);
        Assert.False(options.Enabled);
    }

    [Fact]
    public void Enabled_needs_keys_for_the_configured_environment()
    {
        Assert.Equal(CourierTrackingModes.Enabled, On().Mode);
        var production = LalamoveOptions.FromEnvironment(name => name switch
        {
            LalamoveOptions.FlagVariable => "true",
            LalamoveOptions.EnvironmentVariable => "production",
            LalamoveOptions.ApiKeyVariable => Key, // a sandbox key
            LalamoveOptions.ApiSecretVariable => Secret,
            _ => null,
        });
        Assert.Equal(CourierTrackingModes.Unavailable, production.Mode);
        Assert.Contains(LalamoveOptions.ApiKeyVariable, production.Missing());
        Assert.Equal(LalamoveOptions.ProductionBaseUrl, production.BaseUrl);
    }

    // ── Demo rehearsal: flag off ──

    [Fact]
    public async Task With_the_flag_off_nothing_calls_Lalamove_and_webhooks_change_nothing()
    {
        using var w = new World();
        // A booking linked earlier, while it was on.
        w.Lalamove.Set("1000", LalamoveStatuses.OnGoing);
        await w.Service().LinkAsync(700, "1000");
        var callsBefore = w.Lalamove.Calls;

        var off = w.Service(Off);
        Assert.Equal("manual", off.Capability().Mode);
        var link = await Assert.ThrowsAsync<CourierTrackingException>(() => off.LinkAsync(701, "2000"));
        Assert.Equal(503, link.Status);
        await Assert.ThrowsAsync<CourierTrackingException>(() => off.PreviewAsync(701, "2000"));
        await Assert.ThrowsAsync<CourierTrackingException>(() => off.RefreshAsync(700));
        Assert.Equal(CourierTrackingService.WebhookResult.Disabled,
            await off.HandleWebhookAsync(Status("evt-1", "1000", LalamoveStatuses.PickedUp, DateTime.UtcNow)));
        Assert.Equal(0, await off.ReconcileAsync());
        Assert.Equal(callsBefore, w.Lalamove.Calls);

        // Kept: the link, the booking and its history are still there and shown.
        var tracking = await off.TrackingForAsync(700);
        Assert.NotNull(tracking);
        Assert.Equal(LalamoveStatuses.OnGoing, tracking!.Status);
        Assert.Equal("https://share.lalamove.com/?manual", (await w.Pos.Db.Orders.FindAsync(700))!.ShipmentCourierReference);
    }

    [Fact]
    public async Task The_client_sends_nothing_while_tracking_is_off()
    {
        var handler = StubHandler.Status(HttpStatusCode.OK, "{}");
        var client = new LalamoveClient(new StubHttpClientFactory(handler), Off, NullLogger.For<LalamoveClient>());
        var lookup = await client.GetOrderAsync("1000");
        Assert.Equal(LalamoveLookupOutcome.Unavailable, lookup.Outcome);
        Assert.Null(handler.Request);
    }

    // ── Client ──

    [Fact]
    public async Task Lookups_are_signed_and_read_the_order()
    {
        var handler = StubHandler.Status(HttpStatusCode.OK,
            """{"data":{"orderId":"107900701184","status":"PICKED_UP","driverId":"33522","shareLink":"https://share.lalamove.com/x","stops":[{"name":"A","address":"Makati","phone":"+63"}]}}""");
        var clock = new FixedClock(DateTimeOffset.FromUnixTimeMilliseconds(1545880607433));
        var client = new LalamoveClient(new StubHttpClientFactory(handler), On(), NullLogger.For<LalamoveClient>(), clock);

        var lookup = await client.GetOrderAsync("107900701184");

        Assert.Equal(LalamoveLookupOutcome.Found, lookup.Outcome);
        Assert.Equal(LalamoveStatuses.PickedUp, lookup.Order!.Status);
        Assert.True(lookup.Order.DriverAssigned);
        Assert.Equal("https://rest.sandbox.lalamove.com/v3/orders/107900701184", handler.Request!.RequestUri!.ToString());
        var expected = LalamoveClient.Sign(Secret, "1545880607433", "GET", "/v3/orders/107900701184", "");
        Assert.Equal($"hmac {Key}:1545880607433:{expected}", handler.Request.Headers.GetValues("Authorization").Single());
        Assert.Equal("PH", handler.Request.Headers.GetValues("Market").Single());
        Assert.True(handler.Request.Headers.Contains("Request-ID"));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, LalamoveLookupOutcome.NotFound)]
    [InlineData(HttpStatusCode.Forbidden, LalamoveLookupOutcome.Inaccessible)]
    [InlineData(HttpStatusCode.TooManyRequests, LalamoveLookupOutcome.RateLimited)]
    [InlineData(HttpStatusCode.Unauthorized, LalamoveLookupOutcome.Unavailable)]
    [InlineData(HttpStatusCode.BadGateway, LalamoveLookupOutcome.Unavailable)]
    public async Task Provider_errors_map_to_outcomes(HttpStatusCode status, LalamoveLookupOutcome outcome)
    {
        var client = new LalamoveClient(new StubHttpClientFactory(StubHandler.Status(status)), On(), NullLogger.For<LalamoveClient>());
        Assert.Equal(outcome, (await client.GetOrderAsync("1000")).Outcome);
    }

    [Fact]
    public async Task A_provider_timeout_is_unavailable()
    {
        var handler = new StubHandler(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return new HttpResponseMessage(); });
        var options = On();
        var quick = new LalamoveOptions { Requested = true, ApiKey = options.ApiKey, ApiSecret = options.ApiSecret, Timeout = TimeSpan.FromMilliseconds(50) };
        var client = new LalamoveClient(new StubHttpClientFactory(handler), quick, NullLogger.For<LalamoveClient>());
        var lookup = await client.GetOrderAsync("1000");
        Assert.Equal(LalamoveLookupOutcome.Unavailable, lookup.Outcome);
        Assert.Equal("timeout", lookup.Category);
    }

    // ── Webhook signature ──

    private static string SignedBody(string eventType, object data, string? secret = null, bool pretty = false, string? apiKey = null)
    {
        // As JavaScript's JSON.stringify writes it (Lalamove signs that): '&' and non-ASCII unescaped.
        var dataJson = JsonSerializer.Serialize(data, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        const string timestamp = "1775027436";
        var signature = LalamoveClient.Sign(secret ?? Secret, timestamp, "POST", LalamoveOptions.DefaultWebhookPath, dataJson);
        var body = $$"""{"apiKey":"{{apiKey ?? Key}}","timestamp":{{timestamp}},"signature":"{{signature}}","eventId":"EVT-{{Guid.NewGuid():N}}","eventType":"{{eventType}}","eventVersion":"v3","data":{{dataJson}}}""";
        return pretty ? JsonSerializer.Serialize(JsonDocument.Parse(body).RootElement, new JsonSerializerOptions { WriteIndented = true }) : body;
    }

    private static object StatusData(string id, string status, string updatedAt = "2026-04-01T15:10.00Z") => new
    {
        order = new { orderId = id, scheduleAt = "2026-04-01T15:10.00Z", shareLink = "https://share.sandbox.lalamove.com?HK1&sign=e3", market = "PH", createdAt = "2026-04-01T15:10.00Z", driverId = "", previousStatus = "", status },
        updatedAt,
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // pretty-printed: verified against the JSON.stringify form of data
    public void A_correctly_signed_webhook_is_read(bool pretty)
    {
        var (check, ev, _) = LalamoveWebhook.Read(SignedBody(LalamoveWebhook.StatusChanged, StatusData("3463513590991397204", "PICKED_UP"), pretty: pretty), On());
        Assert.Equal(LalamoveWebhookCheck.Valid, check);
        Assert.Equal("3463513590991397204", ev!.ProviderOrderId);
        Assert.Equal(LalamoveStatuses.PickedUp, ev.Status);
        // Lalamove's "15:10Z" is Philippine time; the signed timestamp is 07:10:36Z.
        Assert.Equal(new DateTime(2026, 4, 1, 7, 10, 0, DateTimeKind.Utc), ev.OccurredAt);
    }

    [Fact]
    public void Event_time_is_read_as_utc_never_after_the_signed_send_time()
    {
        var sent = new DateTime(2026, 12, 10, 5, 4, 30, DateTimeKind.Utc);
        // True UTC (or slightly ahead from clock drift) is kept.
        Assert.Equal(sent.AddSeconds(-30), LalamoveWebhook.ProviderEventTime(sent.AddSeconds(-30), sent));
        Assert.Equal(sent.AddMinutes(1), LalamoveWebhook.ProviderEventTime(sent.AddMinutes(1), sent));
        // Philippine time marked "Z" (the sandbox's 9:04 PM for a 1:04 PM event) is moved back 8 hours.
        Assert.Equal(sent.AddSeconds(-30), LalamoveWebhook.ProviderEventTime(sent.AddHours(8).AddSeconds(-30), sent));
        // Missing or impossible: the send time.
        Assert.Equal(sent, LalamoveWebhook.ProviderEventTime(null, sent));
        Assert.Equal(sent, LalamoveWebhook.ProviderEventTime(sent.AddDays(2), sent));
    }

    [Fact]
    public void Bad_signatures_and_other_accounts_are_rejected()
    {
        Assert.Equal(LalamoveWebhookCheck.Rejected,
            LalamoveWebhook.Read(SignedBody(LalamoveWebhook.StatusChanged, StatusData("1", "PICKED_UP"), secret: "sk_test_wrong"), On()).Check);
        Assert.Equal(LalamoveWebhookCheck.Rejected,
            LalamoveWebhook.Read(SignedBody(LalamoveWebhook.StatusChanged, StatusData("1", "PICKED_UP"), apiKey: "pk_test_other"), On()).Check);
        var tampered = SignedBody(LalamoveWebhook.StatusChanged, StatusData("1", "PICKED_UP")).Replace("PICKED_UP", "COMPLETED");
        Assert.Equal(LalamoveWebhookCheck.Rejected, LalamoveWebhook.Read(tampered, On()).Check);
        Assert.Equal(LalamoveWebhookCheck.Rejected, LalamoveWebhook.Read("not json", On()).Check);
        Assert.Equal(LalamoveWebhookCheck.Ping, LalamoveWebhook.Read("", On()).Check);
    }

    [Fact]
    public void Replacement_events_carry_both_ids()
    {
        var (check, ev, _) = LalamoveWebhook.Read(SignedBody(LalamoveWebhook.OrderReplaced,
            new { order = new { orderId = "3463513590991397328" }, prevOrderId = "3463513590991397305", updatedAt = "2026-04-01T15:39.00Z" }), On());
        Assert.Equal(LalamoveWebhookCheck.Valid, check);
        Assert.Equal("3463513590991397328", ev!.ProviderOrderId);
        Assert.Equal("3463513590991397305", ev.PreviousOrderId);
    }

    // ── Linking ──

    [Fact]
    public async Task Staff_preview_then_link_a_booking_and_its_current_status_is_shown()
    {
        using var w = new World();
        w.Lalamove.Set("1000", LalamoveStatuses.PickedUp, driver: true);
        var service = w.Service();

        var preview = await service.PreviewAsync(700, " 1000 ");
        Assert.Equal(LalamoveStatuses.PickedUp, preview!.Status);
        Assert.Single(preview.Stops);
        Assert.Empty(w.Pos.Db.CourierBookings);

        var tracking = await service.LinkAsync(700, "1000");
        Assert.Equal("1000", tracking!.BookingId);
        Assert.Equal(LalamoveStatuses.PickedUp, tracking.Status); // a pickup before linking still shows
        Assert.NotNull(tracking.DriverAssignedAt);
        Assert.Equal("Mara Manager", tracking.LinkedByName);
        Assert.Equal("Shipped", (await w.Pos.Db.Orders.AsNoTracking().SingleAsync(o => o.OrderId == 700)).OrderStatus);
    }

    [Fact]
    public async Task One_booking_cant_be_attached_to_two_orders()
    {
        using var w = new World();
        w.Lalamove.Set("1000", LalamoveStatuses.OnGoing);
        var service = w.Service();
        await service.LinkAsync(700, "1000");
        var clash = await Assert.ThrowsAsync<CourierTrackingException>(() => service.LinkAsync(701, "1000"));
        Assert.Equal(409, clash.Status);
        Assert.Contains("ORD-20261201-0001", clash.Message);
    }

    [Theory]
    [InlineData("Processing", "Institutional")]
    [InlineData("Shipped", "Online")]
    public async Task Only_shipped_institutional_orders_can_be_linked(string status, string type)
    {
        using var w = new World();
        w.AddOrder(702, "ORD-20261201-0003", status, type);
        w.Lalamove.Set("1000", LalamoveStatuses.OnGoing);
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service().LinkAsync(702, "1000"));
        Assert.Equal(0, w.Lalamove.Calls);
    }

    [Fact]
    public async Task Unknown_inaccessible_or_unreachable_bookings_are_not_linked()
    {
        using var w = new World();
        var service = w.Service();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.LinkAsync(700, "9999"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.LinkAsync(700, "https://share.lalamove.com/?x"));
        w.Lalamove.Fail = LalamoveLookup.Fail(LalamoveLookupOutcome.Inaccessible, "forbidden");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.LinkAsync(700, "1000"));
        w.Lalamove.Fail = LalamoveLookup.Fail(LalamoveLookupOutcome.Unavailable, "timeout");
        Assert.Equal(503, (await Assert.ThrowsAsync<CourierTrackingException>(() => service.LinkAsync(700, "1000"))).Status);
        Assert.Empty(w.Pos.Db.CourierBookings);
    }

    // ── Enabled workflow and failure cases ──

    [Fact]
    public async Task Pickup_and_completion_events_show_progress_and_leave_the_order_for_staff_to_confirm()
    {
        using var w = new World();
        w.Lalamove.Set("1000", LalamoveStatuses.AssigningDriver);
        var service = w.Service();
        await service.LinkAsync(700, "1000");

        Assert.Equal(CourierTrackingService.WebhookResult.Applied,
            await service.HandleWebhookAsync(Status("e1", "1000", LalamoveStatuses.PickedUp, T0)));
        Assert.Equal(CourierTrackingService.WebhookResult.Applied,
            await service.HandleWebhookAsync(Status("e2", "1000", LalamoveStatuses.Completed, T0.AddMinutes(30))));

        var tracking = await service.TrackingForAsync(700);
        Assert.Equal(LalamoveStatuses.Completed, tracking!.Status);
        Assert.Equal(T0.AddMinutes(30), tracking.StatusAt);
        Assert.True(tracking.AwaitingPosConfirmation);
        var order = await w.Pos.Db.Orders.AsNoTracking().SingleAsync(o => o.OrderId == 700);
        Assert.Equal("Shipped", order.OrderStatus);
        Assert.Equal("Paid", order.PaymentStatus);
    }

    [Fact]
    public async Task Duplicate_and_out_of_order_events_apply_once_and_never_rewind()
    {
        using var w = new World();
        w.Lalamove.Set("1000", LalamoveStatuses.AssigningDriver);
        var service = w.Service();
        await service.LinkAsync(700, "1000");

        await service.HandleWebhookAsync(Status("e1", "1000", LalamoveStatuses.PickedUp, T0.AddMinutes(10)));
        Assert.Equal(CourierTrackingService.WebhookResult.Duplicate,
            await service.HandleWebhookAsync(Status("e1", "1000", LalamoveStatuses.PickedUp, T0.AddMinutes(10))));
        // A delayed "driver on the way" from before the pickup.
        Assert.Equal(CourierTrackingService.WebhookResult.NotApplied,
            await service.HandleWebhookAsync(Status("e0", "1000", LalamoveStatuses.OnGoing, T0.AddMinutes(5))));

        var tracking = await service.TrackingForAsync(700);
        Assert.Equal(LalamoveStatuses.PickedUp, tracking!.Status);
        Assert.Equal(1, await w.Pos.Db.CourierBookingEvents.CountAsync(e => e.EventId == "e1"));
        Assert.Contains(tracking.History, h => h.EventType == LalamoveWebhook.StatusChanged && !h.Applied);
    }

    [Fact]
    public async Task A_delivered_booking_isnt_overwritten_and_a_completed_order_isnt_reopened()
    {
        using var w = new World();
        w.Lalamove.Set("1000", LalamoveStatuses.PickedUp);
        var service = w.Service();
        await service.LinkAsync(700, "1000");
        await service.HandleWebhookAsync(Status("e1", "1000", LalamoveStatuses.Completed, T0));
        var order = await w.Pos.Db.Orders.SingleAsync(o => o.OrderId == 700);
        order.OrderStatus = "Completed"; // staff confirmed delivery
        await w.Pos.Db.SaveChangesAsync();

        Assert.Equal(CourierTrackingService.WebhookResult.NotApplied,
            await service.HandleWebhookAsync(Status("e2", "1000", LalamoveStatuses.Canceled, T0.AddMinutes(1))));

        var tracking = await service.TrackingForAsync(700);
        Assert.Equal(LalamoveStatuses.Completed, tracking!.Status);
        Assert.False(tracking.AwaitingPosConfirmation);
        Assert.Equal("Completed", (await w.Pos.Db.Orders.AsNoTracking().SingleAsync(o => o.OrderId == 700)).OrderStatus);
    }

    [Theory]
    [InlineData(LalamoveStatuses.Canceled)]
    [InlineData(LalamoveStatuses.Rejected)]
    [InlineData(LalamoveStatuses.Expired)]
    public async Task A_failed_booking_flags_review_and_touches_nothing_else(string status)
    {
        using var w = new World();
        w.Lalamove.Set("1000", LalamoveStatuses.OnGoing);
        var service = w.Service();
        await service.LinkAsync(700, "1000");

        await service.HandleWebhookAsync(Status("e1", "1000", status, T0));

        var tracking = await service.TrackingForAsync(700);
        Assert.True(tracking!.NeedsReview);
        var order = await w.Pos.Db.Orders.AsNoTracking().SingleAsync(o => o.OrderId == 700);
        Assert.Equal("Shipped", order.OrderStatus);
        Assert.Equal("Paid", order.PaymentStatus);
        Assert.Empty(w.Pos.Db.RefundRequests);
    }

    [Fact]
    public async Task Unknown_bookings_leave_POS_untouched()
    {
        using var w = new World();
        Assert.Equal(CourierTrackingService.WebhookResult.UnknownBooking,
            await w.Service().HandleWebhookAsync(Status("e1", "5555", LalamoveStatuses.Completed, T0)));
        Assert.Empty(w.Pos.Db.CourierBookingEvents);
        Assert.Empty(w.Pos.Db.CourierBookings);
    }

    [Fact]
    public async Task A_replacement_keeps_the_shipment_and_ignores_late_events_for_the_old_booking()
    {
        using var w = new World();
        w.Lalamove.Set("1000", LalamoveStatuses.OnGoing);
        var service = w.Service();
        await service.LinkAsync(700, "1000");

        Assert.Equal(CourierTrackingService.WebhookResult.Applied, await service.HandleWebhookAsync(
            new LalamoveWebhookEvent("r1", LalamoveWebhook.OrderReplaced, "1001", null, "1000", T0)));
        await service.HandleWebhookAsync(Status("e2", "1001", LalamoveStatuses.PickedUp, T0.AddMinutes(5)));
        Assert.Equal(CourierTrackingService.WebhookResult.NotApplied,
            await service.HandleWebhookAsync(Status("e3", "1000", LalamoveStatuses.Canceled, T0.AddMinutes(6))));

        var tracking = await service.TrackingForAsync(700);
        Assert.Equal("1001", tracking!.BookingId);
        Assert.Equal(["1000"], tracking.PreviousBookingIds);
        Assert.Equal(LalamoveStatuses.PickedUp, tracking.Status);
        Assert.False(tracking.NeedsReview);
        // The old ID still can't be attached elsewhere.
        await Assert.ThrowsAsync<CourierTrackingException>(() => service.LinkAsync(701, "1000"));
    }

    [Fact]
    public async Task A_failed_lookup_keeps_the_last_status_and_says_tracking_is_unavailable()
    {
        using var w = new World();
        w.Lalamove.Set("1000", LalamoveStatuses.PickedUp);
        var service = w.Service();
        await service.LinkAsync(700, "1000");
        var booking = await w.Pos.Db.CourierBookings.SingleAsync();
        booking.LastCheckedAt = DateTime.UtcNow.AddHours(-1);
        await w.Pos.Db.SaveChangesAsync();

        w.Lalamove.Fail = LalamoveLookup.Fail(LalamoveLookupOutcome.Unavailable, "timeout");
        var tracking = await service.RefreshAsync(700);

        Assert.Equal(LalamoveStatuses.PickedUp, tracking!.Status);
        Assert.True(tracking.TrackingUnavailable);
    }

    // ── Reading the saved status (Order Management polls this) ──

    [Fact]
    public async Task Reading_the_current_status_shows_webhook_updates_without_calling_Lalamove()
    {
        using var w = new World();
        w.Lalamove.Set("1000", LalamoveStatuses.OnGoing);
        var service = w.Service();
        await service.LinkAsync(700, "1000");
        await service.HandleWebhookAsync(Status("e1", "1000", LalamoveStatuses.PickedUp, T0));
        var calls = w.Lalamove.Calls;

        var (found, tracking) = await service.CurrentAsync(700);

        Assert.True(found);
        Assert.Equal(LalamoveStatuses.PickedUp, tracking!.Status);
        Assert.Equal(calls, w.Lalamove.Calls);
        // Also with tracking off: the saved status is still readable, and still no provider call.
        Assert.Equal(LalamoveStatuses.PickedUp, (await w.Service(Off).CurrentAsync(700)).Tracking!.Status);
        Assert.Equal(calls, w.Lalamove.Calls);
    }

    [Fact]
    public async Task Reading_an_order_without_a_booking_or_an_unknown_order()
    {
        using var w = new World();
        Assert.Equal((true, null), await w.Service().CurrentAsync(701));
        Assert.False((await w.Service().CurrentAsync(999)).Found);
    }

    [Fact]
    public async Task Reading_another_branchs_order_is_refused()
    {
        using var w = new World();
        w.Pos.Db.Orders.Add(new Order
        {
            OrderId = 800, OrderNumber = "ORD-20261201-0009", OrderType = "Institutional", OrderSource = "POS", LocationId = 9,
            PaymentStatus = "Paid", OrderStatus = "Shipped", TotalAmount = 1m, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        await w.Pos.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service().CurrentAsync(800));
    }

    // ── Reconciliation and rollback ──

    [Fact]
    public async Task Reconciliation_catches_missed_updates_and_is_bounded()
    {
        using var w = new World();
        w.Lalamove.Set("1000", LalamoveStatuses.OnGoing);
        var service = w.Service();
        await service.LinkAsync(700, "1000");
        var booking = await w.Pos.Db.CourierBookings.SingleAsync();
        booking.LastCheckedAt = DateTime.UtcNow.AddHours(-1);
        await w.Pos.Db.SaveChangesAsync();
        w.Lalamove.Set("1000", LalamoveStatuses.Completed);

        Assert.Equal(1, await service.ReconcileAsync());
        Assert.Equal(LalamoveStatuses.Completed, (await service.TrackingForAsync(700))!.Status);
        // Just checked: nothing due.
        Assert.Equal(0, await service.ReconcileAsync());
    }

    [Fact]
    public async Task Rate_limits_stop_a_reconciliation_run()
    {
        using var w = new World();
        w.Lalamove.Set("1000", LalamoveStatuses.OnGoing);
        w.Lalamove.Set("2000", LalamoveStatuses.OnGoing);
        var service = w.Service();
        await service.LinkAsync(700, "1000");
        await service.LinkAsync(701, "2000");
        foreach (var b in w.Pos.Db.CourierBookings) b.LastCheckedAt = DateTime.UtcNow.AddHours(-1);
        await w.Pos.Db.SaveChangesAsync();
        var before = w.Lalamove.Calls;

        w.Lalamove.Fail = LalamoveLookup.Fail(LalamoveLookupOutcome.RateLimited, "rate_limited");
        Assert.Equal(1, await service.ReconcileAsync());
        Assert.Equal(before + 1, w.Lalamove.Calls);
    }

    [Fact]
    public async Task Turning_tracking_off_mid_delivery_then_on_again_never_reopens_the_order()
    {
        using var w = new World();
        w.Lalamove.Set("1000", LalamoveStatuses.PickedUp);
        await w.Service().LinkAsync(700, "1000");

        // Off: staff complete the delivery by hand (the order moves on without the provider).
        var off = w.Service(Off);
        await off.HandleWebhookAsync(Status("e1", "1000", LalamoveStatuses.Completed, T0));
        var order = await w.Pos.Db.Orders.SingleAsync(o => o.OrderId == 700);
        order.OrderStatus = "Completed";
        await w.Pos.Db.SaveChangesAsync();

        // On again: reconciliation skips orders staff already finished; late events don't reopen them.
        var on = w.Service();
        var booking = await w.Pos.Db.CourierBookings.SingleAsync();
        booking.LastCheckedAt = DateTime.UtcNow.AddHours(-1);
        await w.Pos.Db.SaveChangesAsync();
        var before = w.Lalamove.Calls;
        Assert.Equal(0, await on.ReconcileAsync());
        Assert.Equal(before, w.Lalamove.Calls);
        await on.HandleWebhookAsync(Status("e2", "1000", LalamoveStatuses.Completed, T0.AddMinutes(1)));
        Assert.Equal("Completed", (await w.Pos.Db.Orders.AsNoTracking().SingleAsync(o => o.OrderId == 700)).OrderStatus);
        Assert.Equal("1000", (await on.TrackingForAsync(700))!.BookingId);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
