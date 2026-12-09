using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Api.Middlewares;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace ApiPos.Tests;

/// <summary>
/// Issue #68: api-pos remembers the Portal's answer per session and Module for a short while, asks the Modules
/// of an "any of" route at once, and still decides exactly as the old one-by-one loop did.
/// </summary>
public class PortalValidationCacheTests
{
    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>A Portal that counts its questions. Grants can change between requests, as a revoke would.</summary>
    private sealed class CountingPortal : HttpMessageHandler, IHttpClientFactory
    {
        public string Role { get; set; } = "Manager";
        public HashSet<string> Granted { get; set; } = [];
        /// <summary>When set, every answer is this status instead (401 carries invalid_handle).</summary>
        public HttpStatusCode? Fail { get; set; }
        public TimeSpan Delay { get; set; }
        public ConcurrentQueue<(string Handle, string Module)> Asked { get; } = new();

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            var handle = body.GetProperty("handle").GetString()!;
            var module = body.GetProperty("module").GetString()!;
            Asked.Enqueue((handle, module));
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, cancellationToken);

            if (Fail == HttpStatusCode.Unauthorized)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = JsonContent.Create(new { error = "invalid_handle" }) };
            if (Fail is { } status) return new HttpResponseMessage(status);
            if (!Granted.Contains(module)) return new HttpResponseMessage(HttpStatusCode.Forbidden);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    active = true, user_id = "portal-1", system = "POS", module,
                    staff = new { name = "Mara Manager", username = "mara", email = "mara@example.test", role = Role },
                }),
            };
        }
    }

    private sealed record Outcome(bool Reached, int Status, CurrentUserContext? User, string? ServerTiming);

    private static PortalSessionMiddleware Middleware(CountingPortal portal, ManualClock? clock = null, string? cacheSeconds = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["PORTAL_URL"] = "https://portal.test",
            ["PORTAL_SYSTEM_SECRET"] = "secret",
        };
        if (cacheSeconds is not null) settings[PortalSessionMiddleware.CacheSecondsSetting] = cacheSeconds;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new PortalSessionMiddleware(_ => Task.CompletedTask, portal, configuration,
            NullLogger.For<PortalSessionMiddleware>(), clock ?? new ManualClock());
    }

    private static async Task<Outcome> Send(PortalSessionMiddleware middleware, string path, string handle = "handle-1", string method = "GET")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Headers.Cookie = $"pos_session={handle}";
        context.Response.Body = new MemoryStream();
        // Same as the pipeline: Server-Timing runs first and wraps the session check.
        var reached = false;
        var timing = new ServerTimingMiddleware(async ctx =>
        {
            await middleware.InvokeAsync(ctx);
            reached = ctx.Items.ContainsKey("CurrentUser");
        });
        await timing.InvokeAsync(context);
        var timings = RequestTimings.For(context);
        context.Items.TryGetValue("CurrentUser", out var user);
        return new Outcome(reached, context.Response.StatusCode, user as CurrentUserContext,
            timings is null ? null : HeaderOf(timings));
    }

    private static string HeaderOf(RequestTimings timings) =>
        timings.PortalMs is null ? "" : timings.PortalFromCache ? "cached" : "asked";

    [Fact]
    public async Task A_granted_Module_is_asked_once_then_reused_within_the_window()
    {
        var portal = new CountingPortal { Granted = ["Product Management"] };
        var middleware = Middleware(portal);

        var first = await Send(middleware, "/api-pos/product-catalog/products");
        var second = await Send(middleware, "/api-pos/product-catalog/products");

        Assert.True(first.Reached);
        Assert.True(second.Reached);
        Assert.Single(portal.Asked);
        Assert.Equal("asked", first.ServerTiming);
        Assert.Equal("cached", second.ServerTiming);
        Assert.Equal("mara", second.User!.Username);
    }

    [Fact]
    public async Task A_refusal_is_reused_too()
    {
        var portal = new CountingPortal { Granted = [] };
        var middleware = Middleware(portal);

        Assert.Equal(403, (await Send(middleware, "/api-pos/analytics/sales-report")).Status);
        Assert.Equal(403, (await Send(middleware, "/api-pos/analytics/sales-report")).Status);
        Assert.Single(portal.Asked);
    }

    [Fact]
    public async Task A_revoked_grant_takes_effect_once_the_window_passes()
    {
        var clock = new ManualClock();
        var portal = new CountingPortal { Granted = ["Stock Management"] };
        var middleware = Middleware(portal, clock);

        Assert.True((await Send(middleware, "/api-pos/inventory/stock/1")).Reached);
        portal.Granted = []; // revoked at the Portal

        clock.Now += TimeSpan.FromSeconds(29);
        Assert.True((await Send(middleware, "/api-pos/inventory/stock/1")).Reached); // still inside 30 s

        clock.Now += TimeSpan.FromSeconds(2);
        var after = await Send(middleware, "/api-pos/inventory/stock/1");
        Assert.False(after.Reached);
        Assert.Equal(403, after.Status);
        Assert.Equal(2, portal.Asked.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, 401)]        // session ended: never remembered
    [InlineData(HttpStatusCode.BadGateway, 503)]          // Portal down: never remembered
    public async Task An_ended_session_or_an_outage_is_asked_again_every_time(HttpStatusCode portalStatus, int expected)
    {
        var portal = new CountingPortal { Granted = ["Sales Processing"], Fail = portalStatus };
        var middleware = Middleware(portal);

        Assert.Equal(expected, (await Send(middleware, "/api-pos/order-entry/product-grid")).Status);
        Assert.Equal(expected, (await Send(middleware, "/api-pos/order-entry/product-grid")).Status);
        Assert.Equal(2, portal.Asked.Count);

        portal.Fail = null; // the Portal is back: the next request gets through at once
        Assert.True((await Send(middleware, "/api-pos/order-entry/product-grid")).Reached);
    }

    [Fact]
    public async Task Sessions_never_share_an_answer()
    {
        var portal = new CountingPortal { Granted = ["Sales Processing"] };
        var middleware = Middleware(portal);

        await Send(middleware, "/api-pos/order-entry/product-grid", handle: "handle-1");
        await Send(middleware, "/api-pos/order-entry/product-grid", handle: "handle-2");

        Assert.Equal(["handle-1", "handle-2"], portal.Asked.Select(a => a.Handle));
    }

    [Fact]
    public async Task Requests_asking_the_same_question_at_once_share_one_Portal_call()
    {
        var portal = new CountingPortal { Granted = ["Sales Processing"], Delay = TimeSpan.FromMilliseconds(150) };
        var middleware = Middleware(portal);

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Send(middleware, "/api-pos/order-entry/product-grid")));

        Assert.All(results, r => Assert.True(r.Reached));
        Assert.Single(portal.Asked);
    }

    [Fact]
    public async Task Zero_seconds_turns_the_cache_off()
    {
        var portal = new CountingPortal { Granted = ["Sales Processing"] };
        var middleware = Middleware(portal, cacheSeconds: "0");

        await Send(middleware, "/api-pos/order-entry/product-grid");
        await Send(middleware, "/api-pos/order-entry/product-grid");

        Assert.Equal(2, portal.Asked.Count);
    }

    [Fact]
    public void The_window_cannot_be_set_above_a_minute()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [PortalSessionMiddleware.CacheSecondsSetting] = "3600",
        }).Build();

        Assert.Equal(60, PortalSessionMiddleware.CacheSeconds(configuration));
        Assert.Equal(30, PortalSessionMiddleware.CacheSeconds(new ConfigurationBuilder().Build()));
    }

    [Theory]
    // /locations/mine reads the first granted Module in the listed order, as the old loop did.
    [InlineData("Manager", new[] { "Sales Reports", "Stock Management" }, "Stock Management")]
    [InlineData("General Manager", new[] { "Location Management" }, "Location Management")]
    [InlineData("Cashier", new[] { "Order Management", "Sales Processing" }, "Sales Processing")]
    public async Task Asking_at_once_picks_the_same_Module_as_one_by_one(string role, string[] granted, string expected)
    {
        var portal = new CountingPortal { Role = role, Granted = [.. granted] };
        var middleware = Middleware(portal);

        var outcome = await Send(middleware, "/api-pos/locations/mine");

        Assert.True(outcome.Reached);
        Assert.Equal([expected], outcome.User!.PortalModules);

        // Issue #70: once the Role is known and refusals are remembered, the smaller batch still picks the same Module.
        var again = await Send(middleware, "/api-pos/locations/mine");
        Assert.True(again.Reached);
        Assert.Equal([expected], again.User!.PortalModules);
    }

    [Fact]
    public async Task An_outage_before_the_first_grant_still_stops_an_any_of_route()
    {
        // The old loop met the outage on the first Module and stopped with 503; it never reached the grant.
        var portal = new CountingPortal { Granted = ["Sales Processing"] };
        var middleware = Middleware(portal);
        portal.Fail = HttpStatusCode.InternalServerError;

        Assert.Equal(503, (await Send(middleware, "/api-pos/locations/mine")).Status);
    }

    [Fact]
    public async Task The_bell_still_collects_every_Module_the_Portal_grants()
    {
        var portal = new CountingPortal { Role = "Manager", Granted = ["Order Management", "Stock Management"] };
        var middleware = Middleware(portal);

        var first = await Send(middleware, "/api-pos/notifications/unread-count");
        var second = await Send(middleware, "/api-pos/notifications/unread-count");

        Assert.Equal(["Order Management", "Stock Management"], first.User!.PortalModules);
        Assert.Equal(["Order Management", "Stock Management"], second.User!.PortalModules);
        Assert.Equal(2, portal.Asked.Count); // both Modules once, then from the cache
    }

    [Fact]
    public async Task Role_rules_still_apply_to_a_remembered_answer()
    {
        var portal = new CountingPortal { Role = "Cashier", Granted = ["Sales Processing", "Dashboard"] };
        var middleware = Middleware(portal);

        Assert.True((await Send(middleware, "/api-pos/order-entry/product-grid")).Reached);
        var dashboard = await Send(middleware, "/api-pos/dashboard/owner");

        Assert.False(dashboard.Reached);
        Assert.Equal(403, dashboard.Status);
    }

    [Fact]
    public void Server_timing_names_the_Portal_the_database_and_the_whole_request()
    {
        var timings = RequestTimings.Start(new DefaultHttpContext());
        timings.RecordPortal(TimeSpan.FromMilliseconds(12.34), fromCache: true);
        timings.RecordDbCommand(TimeSpan.FromMilliseconds(4));
        timings.RecordDbCommand(TimeSpan.FromMilliseconds(6));

        Assert.Equal(
            "portal;dur=12.3;desc=\"cached\", db;dur=10.0;desc=\"2 queries\", app;dur=30.0",
            timings.Header(TimeSpan.FromMilliseconds(30)));
        Assert.Equal("app;dur=5.0", RequestTimings.Start(new DefaultHttpContext()).Header(TimeSpan.FromMilliseconds(5)));
    }

    [Fact]
    public void Server_timing_names_the_staff_directory_apart_from_the_session_check()
    {
        // Issue #84: the staff endpoint's external directory wait gets its own entry instead of hiding in "app".
        var timings = RequestTimings.Start(new DefaultHttpContext());
        timings.RecordPortal(TimeSpan.FromMilliseconds(1), fromCache: true);
        timings.RecordDirectory(TimeSpan.FromMilliseconds(480.04));
        timings.RecordDbCommand(TimeSpan.FromMilliseconds(140));

        Assert.Equal(
            "portal;dur=1.0;desc=\"cached\", directory;dur=480.0;desc=\"1 read\", db;dur=140.0;desc=\"1 query\", app;dur=700.0",
            timings.Header(TimeSpan.FromMilliseconds(700)));
    }

    // ---- Issue #70: stop flooding System Logs with "Denied a System request" ----

    [Fact]
    public async Task A_refusal_is_remembered_for_ten_minutes_and_a_grant_for_thirty_seconds()
    {
        var clock = new ManualClock();
        var portal = new CountingPortal { Granted = ["Sales Processing"] };
        var middleware = Middleware(portal, clock);

        Assert.Equal(403, (await Send(middleware, "/api-pos/analytics/sales-report")).Status);
        Assert.True((await Send(middleware, "/api-pos/order-entry/product-grid")).Reached);

        clock.Now += TimeSpan.FromSeconds(31);
        Assert.True((await Send(middleware, "/api-pos/locations/mine")).Reached);            // refusals still remembered
        Assert.True((await Send(middleware, "/api-pos/order-entry/product-grid")).Reached);  // grant asked again
        Assert.Equal(1, portal.Asked.Count(a => a.Module == "Sales Reports"));

        portal.Granted = ["Sales Processing", "Sales Reports"]; // newly granted by an Administrator
        clock.Now += TimeSpan.FromSeconds(570);
        portal.Asked.Clear();
        var mine = await Send(middleware, "/api-pos/locations/mine");                       // asked again after 10 min
        Assert.Contains(portal.Asked, a => a.Module == "Sales Reports");
        Assert.True(mine.Reached);
    }

    [Fact]
    public async Task Opening_a_Module_trusts_a_refusal_for_thirty_seconds_only()
    {
        var clock = new ManualClock();
        var portal = new CountingPortal { Role = "Manager", Granted = ["Sales Processing"] };
        var middleware = Middleware(portal, clock);

        Assert.True((await Send(middleware, "/api-pos/locations/mine")).Reached); // Sales Reports refused here
        Assert.Equal(403, (await Send(middleware, "/api-pos/analytics/sales-report")).Status);
        Assert.Equal(1, portal.Asked.Count(a => a.Module == "Sales Reports"));      // within 30 s: not asked again

        portal.Granted = ["Sales Processing", "Sales Reports"]; // granted; the person refreshes and opens it
        clock.Now += TimeSpan.FromSeconds(31);
        Assert.True((await Send(middleware, "/api-pos/analytics/sales-report")).Reached);
        Assert.Equal(2, portal.Asked.Count(a => a.Module == "Sales Reports"));
    }

    [Fact]
    public async Task The_location_selector_and_bell_keep_the_ten_minute_refusal()
    {
        var clock = new ManualClock();
        var portal = new CountingPortal { Role = "Manager", Granted = ["Order Management"] };
        var middleware = Middleware(portal, clock);

        for (var i = 0; i < 5; i++)
        {
            Assert.True((await Send(middleware, "/api-pos/notifications/unread-count")).Reached);
            Assert.True((await Send(middleware, "/api-pos/locations/mine")).Reached);
            clock.Now += TimeSpan.FromSeconds(60);
        }

        Assert.Equal(1, portal.Asked.Count(a => a.Module == "Stock Management"));
        Assert.Equal(1, portal.Asked.Count(a => a.Module == "Sales Processing"));
    }

    [Fact]
    public async Task A_new_sign_in_sees_a_new_grant_at_once()
    {
        var portal = new CountingPortal { Granted = [] };
        var middleware = Middleware(portal);

        Assert.Equal(403, (await Send(middleware, "/api-pos/analytics/sales-report", handle: "old")).Status);
        portal.Granted = ["Sales Reports"];
        Assert.True((await Send(middleware, "/api-pos/analytics/sales-report", handle: "new")).Reached);
    }

    [Fact]
    public void The_denial_window_defaults_to_ten_minutes_and_cannot_exceed_fifteen()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [PortalSessionMiddleware.DenialCacheSecondsSetting] = "3600",
        }).Build();

        Assert.Equal(900, PortalSessionMiddleware.DenialCacheSeconds(configuration));
        Assert.Equal(600, PortalSessionMiddleware.DenialCacheSeconds(new ConfigurationBuilder().Build()));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Failures_are_still_never_remembered_with_the_longer_window(HttpStatusCode failure)
    {
        var clock = new ManualClock();
        var portal = new CountingPortal { Granted = ["Sales Processing"], Fail = failure };
        var middleware = Middleware(portal, clock);

        await Send(middleware, "/api-pos/locations/mine");
        var firstBatch = portal.Asked.Count;
        await Send(middleware, "/api-pos/locations/mine");

        Assert.Equal(6, firstBatch);
        Assert.Equal(12, portal.Asked.Count);
    }

    [Fact]
    public async Task An_any_of_route_skips_a_Module_remembered_as_refused()
    {
        var clock = new ManualClock();
        var portal = new CountingPortal { Role = "General Manager", Granted = ["Stock Management"] };
        var middleware = Middleware(portal, clock);

        Assert.True((await Send(middleware, "/api-pos/locations/mine")).Reached);
        Assert.Equal(6, portal.Asked.Count); // first request after sign-in: one parallel batch, as before

        clock.Now += TimeSpan.FromSeconds(31); // grant and Role expired, refusals still remembered
        portal.Asked.Clear();
        var again = await Send(middleware, "/api-pos/locations/mine");

        Assert.True(again.Reached);
        Assert.Equal(["Stock Management"], again.User!.PortalModules);
        Assert.Equal(["Stock Management"], portal.Asked.Select(a => a.Module));
    }

    [Fact]
    public async Task A_Cashier_is_never_asked_about_Modules_their_Role_cannot_use()
    {
        var portal = new CountingPortal { Role = "Cashier", Granted = ["Sales Processing", "Order Management"] };
        var middleware = Middleware(portal);

        Assert.True((await Send(middleware, "/api-pos/order-entry/product-grid")).Reached); // Role learned here
        Assert.True((await Send(middleware, "/api-pos/locations/mine")).Reached);
        Assert.True((await Send(middleware, "/api-pos/notifications/unread-count")).Reached);
        Assert.Equal(403, (await Send(middleware, "/api-pos/dashboard/owner")).Status);
        Assert.Equal(403, (await Send(middleware, "/api-pos/inventory/stock/1")).Status);

        Assert.Equal(["Sales Processing", "Order Management"], portal.Asked.Select(a => a.Module));
    }

    [Fact]
    public async Task A_General_Manager_on_Probe_is_never_asked_about_the_Dashboard_once_the_Role_is_known()
    {
        var portal = new CountingPortal { Role = "General Manager", Granted = ["Sales Reports"] };
        var middleware = Middleware(portal);

        Assert.True((await Send(middleware, "/api-pos/analytics/sales-report")).Reached);
        var probe = await Send(middleware, "/api-pos/probe/insights");

        Assert.True(probe.Reached);
        Assert.Equal(["Sales Reports"], probe.User!.PortalModules);
        Assert.DoesNotContain(portal.Asked, a => a.Module == "Dashboard");
    }

    [Fact]
    public async Task An_Admin_holding_everything_is_never_refused()
    {
        var portal = new CountingPortal
        {
            Role = "Admin",
            Granted = ["Dashboard", "Sales Processing", "Order Management", "Product Management", "Stock Management", "Sales Reports", "Location Management"],
        };
        var middleware = Middleware(portal);

        foreach (var path in new[] { "/api-pos/locations/mine", "/api-pos/dashboard/owner", "/api-pos/probe/insights", "/api-pos/notifications/unread-count" })
            Assert.True((await Send(middleware, path)).Reached, path);
    }

    [Fact]
    public async Task A_Role_change_is_picked_up_within_the_grant_window()
    {
        var clock = new ManualClock();
        var portal = new CountingPortal { Role = "Cashier", Granted = ["Sales Processing"] };
        var middleware = Middleware(portal, clock);

        Assert.True((await Send(middleware, "/api-pos/order-entry/product-grid")).Reached);
        portal.Role = "Manager"; // promoted at the Portal
        portal.Granted = ["Sales Processing", "Sales Reports"];

        Assert.Equal(403, (await Send(middleware, "/api-pos/analytics/sales-report")).Status); // still a Cashier here
        Assert.DoesNotContain(portal.Asked, a => a.Module == "Sales Reports");                // and not asked, so not logged

        clock.Now += TimeSpan.FromSeconds(31);
        Assert.True((await Send(middleware, "/api-pos/analytics/sales-report")).Reached);
    }
}
