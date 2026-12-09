using System.Net;
using System.Text.Json;
using Api.Contracts.Hrms;
using Api.Contracts.Location;
using Api.Controllers;
using Api.Middlewares;
using Applications.Interfaces;
using Applications.Services;
using Domains.Entities;
using Infrastructures.Externals;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace ApiPos.Tests;

/// <summary>POS → HRMS branch sync (HRMS-BRANCH-SYNC.md): the list, the change rule, the client and the calls.</summary>
public class HrmsBranchSyncTests
{
    private const string HrmsKey = "hrms-api-key-0123456789abcdef0123456789";
    private const string ServiceKey = "hrms-test-key-0123456789abcdef0123456789";

    private static PosHarness Seeded()
    {
        var pos = new PosHarness();
        pos.Db.Locations.AddRange(
            new Location { LocationId = 1, LocationName = "Commissary", LocationType = "Commissary" },
            new Location { LocationId = 2, LocationName = "Cainta Branch", LocationType = "Store" },
            new Location { LocationId = 7, LocationName = "SM Bazaar 2026", LocationType = "Bazaar", IsActive = false },
            new Location { LocationId = 5, LocationName = "Antipolo Branch", LocationType = "Store" });
        pos.Db.SaveChanges();
        return pos;
    }

    // ── The list ──

    [Fact]
    public async Task The_list_has_every_store_and_bazaar_closed_ones_included_but_not_the_Commissary()
    {
        using var pos = Seeded();
        var list = await new HrmsBranchListService(pos.Db).GetAsync();

        Assert.Equal([2, 5, 7], list.Select(b => b.BranchId));
        var bazaar = list.Single(b => b.BranchId == 7);
        Assert.Equal(("SM Bazaar 2026", "Bazaar", false), (bazaar.BranchName, bazaar.BranchType, bazaar.IsActive));
    }

    // ── What counts as a change ──

    private static BranchState S(string name = "Cainta", string type = "Store", bool active = true) => new(2, name, type, active);

    public static TheoryData<BranchState?, BranchState, string?> Changes => new()
    {
        { null, S(), HrmsBranchChange.Added },
        { null, S(type: "Bazaar"), HrmsBranchChange.Added },
        { null, S(type: "Commissary"), null },
        { S(), S(name: "Cainta Branch"), HrmsBranchChange.Renamed },
        { S(), S(type: "Bazaar"), HrmsBranchChange.Retyped },
        { S(), S(active: false), HrmsBranchChange.Closed },
        { S(active: false), S(), HrmsBranchChange.Reopened },
        { S(), S(name: "New", active: false), HrmsBranchChange.Closed },   // closing beats renaming
        { S(), S(), null },                                                 // e.g. only "Allow multiple employees" changed
        { S(type: "Commissary"), S(name: "Kitchen", type: "Commissary"), null },
        { S(type: "Commissary"), S(), HrmsBranchChange.Added },
        { S(), S(type: "Commissary"), HrmsBranchChange.Closed },
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public void Only_store_and_bazaar_name_type_and_active_changes_are_news(BranchState? before, BranchState after, string? expected)
    {
        var change = HrmsBranchChange.From(before, after);
        Assert.Equal(expected, change?.Kind);
        if (change is not null) Assert.Equal(2, change.BranchId);
    }

    // ── The HTTP client ──

    private static IConfiguration Settings(string? url = "https://hrms.test/", string? key = HrmsKey) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [HrmsApiClient.BaseUrlSetting] = url,
            [HrmsApiClient.KeySetting] = key,
        }).Build();

    private static HrmsBranchesChangedRequest Body() => new()
    {
        SentAt = DateTime.UtcNow,
        Change = new HrmsBranchChangeDto { BranchId = 2, Kind = HrmsBranchChange.Renamed },
        Branches = [new HrmsBranchItem { BranchId = 2, BranchName = "Cainta Branch", BranchType = "Store", IsActive = true }],
    };

    [Theory]
    [InlineData(null, HrmsKey)]
    [InlineData("https://hrms.test", null)]
    [InlineData("not a url", HrmsKey)]
    public async Task Without_an_address_and_a_key_nothing_is_sent(string? url, string? key)
    {
        var handler = new Recorder(_ => HttpStatusCode.OK);
        var client = new HrmsApiClient(new HttpClient(handler), Settings(url, key));

        Assert.False(client.IsConfigured);
        Assert.NotNull(await client.NotifyBranchesChangedAsync(Body()));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task A_2xx_is_success_and_the_call_carries_the_key_and_the_POS_headers()
    {
        var handler = new Recorder(_ => HttpStatusCode.Accepted);
        var client = new HrmsApiClient(new HttpClient(handler), Settings());

        Assert.Null(await client.NotifyBranchesChangedAsync(Body()));

        var sent = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("https://hrms.test/api/pos/branches/changed", sent.Uri);
        Assert.Equal($"Bearer {HrmsKey}", sent.Authorization);
        Assert.Equal("POS", sent.SourceSystem);
        Assert.True(Guid.TryParse(sent.CorrelationId, out _));

        using var json = JsonDocument.Parse(sent.Body!);
        Assert.Equal("renamed", json.RootElement.GetProperty("change").GetProperty("kind").GetString());
        Assert.Equal("Cainta Branch", json.RootElement.GetProperty("branches")[0].GetProperty("branchName").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task A_refusal_is_a_reason_and_never_shows_the_key(HttpStatusCode status)
    {
        var client = new HrmsApiClient(new HttpClient(new Recorder(_ => status, body: $"echo {HrmsKey}?")), Settings());
        var reason = await client.NotifyBranchesChangedAsync(Body());

        Assert.NotNull(reason);
        Assert.Contains(((int)status).ToString(), reason);
        if (status == HttpStatusCode.Unauthorized) Assert.DoesNotContain(HrmsKey, reason);
    }

    [Fact]
    public async Task An_unreachable_HRMS_is_a_reason_not_an_exception()
    {
        var client = new HrmsApiClient(new HttpClient(new Recorder(_ => throw new HttpRequestException("down"))), Settings());
        Assert.Contains("could not be reached", await client.NotifyBranchesChangedAsync(Body()));
    }

    // ── Both systems together ──

    private static LocationSyncService Sync(PosHarness pos, Recorder handler, IConfiguration? hrmsSettings = null) => new(
        pos.Db,
        new ScmsApiClient(new HttpClient(handler) { BaseAddress = new Uri("https://scms.test") }),
        new HrmsApiClient(new HttpClient(handler), hrmsSettings ?? Settings()),
        new HrmsBranchListService(pos.Db),
        NullLogger.For<LocationSyncService>());

    [Fact]
    public async Task SCMS_failing_does_not_stop_HRMS_and_each_gets_its_own_list()
    {
        using var pos = Seeded();
        var handler = new Recorder(r => r.RequestUri!.Host == "scms.test" ? HttpStatusCode.BadGateway : HttpStatusCode.OK);

        var report = await Sync(pos, handler).SyncAllAsync(new HrmsBranchChangeDto { BranchId = 5, Kind = HrmsBranchChange.Added });

        Assert.False(report.Scms.Success);
        Assert.Equal(HrmsSyncResult.Ok, report.Hrms.Status);
        Assert.Equal(3, report.Hrms.BranchCount);

        var scms = handler.Requests.Single(r => r.Uri.StartsWith("https://scms.test"));
        Assert.Contains("Commissary", scms.Body);                       // SCMS still gets every location
        var hrms = handler.Requests.Single(r => r.Uri.StartsWith("https://hrms.test"));
        Assert.DoesNotContain("Commissary", hrms.Body);
    }

    [Fact]
    public async Task HRMS_failing_does_not_stop_SCMS()
    {
        using var pos = Seeded();
        var handler = new Recorder(r => r.RequestUri!.Host == "hrms.test" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);

        var report = await Sync(pos, handler).SyncAllAsync(new HrmsBranchChangeDto { BranchId = 2, Kind = HrmsBranchChange.Closed });

        Assert.True(report.Scms.Success);
        Assert.Equal(HrmsSyncResult.Failed, report.Hrms.Status);
    }

    [Fact]
    public async Task No_change_or_no_settings_sends_nothing_to_HRMS()
    {
        using var pos = Seeded();
        var handler = new Recorder(_ => HttpStatusCode.OK);

        var skipped = await Sync(pos, handler).SyncAllAsync(null);
        var off = await Sync(pos, handler, Settings(url: null)).SyncAllAsync(new HrmsBranchChangeDto { Kind = HrmsBranchChange.Resync });

        Assert.Equal(HrmsSyncResult.Skipped, skipped.Hrms.Status);
        Assert.Equal(HrmsSyncResult.Off, off.Hrms.Status);
        Assert.All(handler.Requests, r => Assert.StartsWith("https://scms.test", r.Uri));
    }

    // ── Location saves ──

    private static (LocationController Controller, Recorder Handler) Controller(PosHarness pos, Func<HttpRequestMessage, HttpStatusCode> respond,
        IPortalUserDirectory? directory = null, string answer = "")
    {
        var handler = new Recorder(respond, answer);
        var owner = PosHarness.Staff("portal-admin", "Owner", "Owner", 2, 5, 7);
        owner.IsSuperUser = true;
        pos.SignIn(owner);
        var controller = new LocationController(new LocationService(pos.Db, pos.Audit), directory ?? new FakeStaffDirectory(), Sync(pos, handler))
        {
            ControllerContext = new ControllerContext { HttpContext = pos.Accessor.HttpContext! },
        };
        return (controller, handler);
    }

    private static string Header(ControllerBase controller, string name) => controller.Response.Headers[name].ToString();

    [Fact]
    public async Task Closing_a_store_tells_HRMS_and_the_save_stands_even_when_HRMS_is_down()
    {
        using var pos = Seeded();
        var (controller, handler) = Controller(pos, r => r.RequestUri!.Host == "hrms.test" ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);

        var result = await controller.UpdateLocation(2, new UpdateLocationDto { IsActive = false });

        Assert.IsType<OkObjectResult>(result);
        Assert.False(pos.Db.Locations.Single(l => l.LocationId == 2).IsActive);
        Assert.Equal("failed", Header(controller, "X-Hrms-Sync"));
        Assert.Equal("ok", Header(controller, "X-Scms-Sync"));
        using var json = JsonDocument.Parse(handler.Requests.Single(r => r.Uri.StartsWith("https://hrms.test")).Body!);
        Assert.Equal("closed", json.RootElement.GetProperty("change").GetProperty("kind").GetString());
        Assert.Equal(2, json.RootElement.GetProperty("change").GetProperty("branchId").GetInt32());
    }

    [Fact]
    public async Task Changing_only_the_employee_limit_skips_HRMS_but_still_updates_SCMS()
    {
        using var pos = Seeded();
        var (controller, handler) = Controller(pos, _ => HttpStatusCode.OK);

        await controller.UpdateLocation(2, new UpdateLocationDto { AllowMultipleEmployees = true });

        Assert.Equal("skipped", Header(controller, "X-Hrms-Sync"));
        Assert.Equal("ok", Header(controller, "X-Scms-Sync"));
        Assert.DoesNotContain(handler.Requests, r => r.Uri.StartsWith("https://hrms.test"));
    }

    [Fact]
    public async Task Adding_a_store_is_sent_as_added()
    {
        using var pos = Seeded();
        var (controller, handler) = Controller(pos, _ => HttpStatusCode.OK);

        var result = await controller.CreateLocation(new CreateLocationDto { LocationName = "Taytay Branch", LocationType = "Store" });

        Assert.IsType<CreatedAtActionResult>(result);
        Assert.Equal("ok", Header(controller, "X-Hrms-Sync"));
        using var json = JsonDocument.Parse(handler.Requests.Single(r => r.Uri.StartsWith("https://hrms.test")).Body!);
        Assert.Equal("added", json.RootElement.GetProperty("change").GetProperty("kind").GetString());
        Assert.Contains(json.RootElement.GetProperty("branches").EnumerateArray(), b => b.GetProperty("branchName").GetString() == "Taytay Branch");
    }

    [Fact]
    public async Task The_Sync_branches_button_resyncs_both_and_is_for_the_owner_only()
    {
        using var pos = Seeded();
        var (controller, handler) = Controller(pos, _ => HttpStatusCode.OK);

        var report = Assert.IsType<LocationSyncReport>(Assert.IsType<OkObjectResult>(await controller.SyncBranches()).Value);
        Assert.True(report.Scms.Success);
        Assert.Equal(HrmsSyncResult.Ok, report.Hrms.Status);
        using var json = JsonDocument.Parse(handler.Requests.Single(r => r.Uri.StartsWith("https://hrms.test")).Body!);
        Assert.Equal("resync", json.RootElement.GetProperty("change").GetProperty("kind").GetString());

        pos.SignIn(PosHarness.Staff("portal-mgr", "Manager", "Manager", 2));
        controller.ControllerContext = new ControllerContext { HttpContext = pos.Accessor.HttpContext! };
        Assert.Equal(403, Assert.IsAssignableFrom<ObjectResult>(await controller.SyncBranches()).StatusCode);
    }

    // ── The read endpoint ──

    [Fact]
    public async Task HRMS_reads_the_branch_list_and_nobody_else_can()
    {
        using var pos = Seeded();
        var http = new DefaultHttpContext();
        http.Items["CurrentUser"] = new CurrentUserContext { Username = "hrms-service", Role = HrmsServiceAuth.ServiceRole, IsSuperUser = true };
        var controller = new HrmsIntegrationController(new HrmsCashierSalesService(pos.Db), new HrmsBranchListService(pos.Db))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };

        var body = Assert.IsType<HrmsBranchListResponse>(Assert.IsType<OkObjectResult>(await controller.GetBranches(default)).Value);
        Assert.Equal([2, 5, 7], body.Branches.Select(b => b.BranchId));

        http.Items["CurrentUser"] = PosHarness.Staff("portal-user-42", "Mira Reyes", "Manager", 2);
        Assert.IsType<UnauthorizedObjectResult>(await controller.GetBranches(default));
    }

    [Theory]
    [InlineData($"Bearer {ServiceKey}", true)]
    [InlineData("Bearer wrong-key-0123456789abcdef0123456789", false)]
    [InlineData(null, false)]
    public async Task Only_the_HRMS_service_key_opens_the_branch_list(string? authorization, bool allowed)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [HrmsServiceAuth.KeySetting] = ServiceKey }).Build();
        var reached = false;
        var middleware = new PortalSessionMiddleware(_ => { reached = true; return Task.CompletedTask; },
            new StubHttpClientFactory(new Recorder(_ => throw new InvalidOperationException("HRMS routes must not call the Portal."))),
            configuration, NullLogger.For<PortalSessionMiddleware>());
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = HrmsServiceAuth.BranchesPath;
        context.Response.Body = new MemoryStream();
        if (authorization is not null) context.Request.Headers.Authorization = authorization;

        await middleware.InvokeAsync(context);

        Assert.Equal(allowed, reached);
        Assert.Equal(allowed ? 200 : 401, context.Response.StatusCode);
    }

    // ── Staff reassignments ──

    private static readonly PortalPosUser Ben = new("portal-ben", "ben.cruz", "Ben", "Cruz", "ben@example.test", "Cashier");

    private static LocationResponseDto At(int id, string type = "Store") => new() { LocationId = id, LocationName = $"Branch {id}", LocationType = type, IsActive = true };

    [Fact]
    public void Only_a_move_to_another_store_or_bazaar_is_news()
    {
        var at = DateTime.UtcNow;
        var moved = HrmsStaffMove.From("portal-ben", [2], At(5), at)!;
        Assert.Equal(("portal-ben", 5, (int?)2, at), (moved.PortalUserId, moved.BranchId, moved.PreviousBranchId, moved.AssignedAt));

        Assert.Null(HrmsStaffMove.From("portal-ben", [5], At(5), at));                       // same branch again
        Assert.Null(HrmsStaffMove.From("portal-ben", [2], At(1, "Commissary"), at));      // HRMS keeps kitchen staff on its own site
        Assert.Null(HrmsStaffMove.From(" ", [2], At(5), at));
        Assert.Null(HrmsStaffMove.From("portal-ben", [], At(7, "Bazaar"), at)!.PreviousBranchId);  // first assignment: no previous branch
        Assert.Equal(2, HrmsStaffMove.From("portal-ben", [2, 5], At(5), at)!.PreviousBranchId); // two branches narrowed to one is a move
    }

    [Fact]
    public async Task Reassigning_a_cashier_tells_HRMS_and_passes_on_what_HRMS_did()
    {
        using var pos = Seeded();
        pos.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = "portal-ben", LocationId = 2, IsPrimary = true, AssignedBy = "portal-admin", AssignedAt = DateTime.UtcNow });
        pos.Db.SaveChanges();
        var (controller, handler) = Controller(pos, _ => HttpStatusCode.OK, new FakeStaffDirectory(Ben), "{\"outcome\":\"moved\"}");

        var result = await controller.AssignUserLocation(new AssignUserLocationDto { AuthUserId = "portal-ben", LocationId = 5 });

        Assert.IsType<CreatedAtActionResult>(result);
        Assert.Equal("ok", Header(controller, "X-Hrms-Sync"));
        Assert.Equal("moved", Header(controller, "X-Hrms-Outcome"));
        var sent = Assert.Single(handler.Requests);
        Assert.Equal("https://hrms.test/api/pos/staff/reassigned", sent.Uri);
        Assert.Equal($"Bearer {HrmsKey}", sent.Authorization);
        using var json = JsonDocument.Parse(sent.Body!);
        Assert.Equal("portal-ben", json.RootElement.GetProperty("portalUserId").GetString());
        Assert.Equal(5, json.RootElement.GetProperty("branchId").GetInt32());
        Assert.Equal(2, json.RootElement.GetProperty("previousBranchId").GetInt32());
    }

    [Fact]
    public async Task The_assignment_stands_when_HRMS_is_down()
    {
        using var pos = Seeded();
        var (controller, _) = Controller(pos, _ => HttpStatusCode.ServiceUnavailable, new FakeStaffDirectory(Ben));

        var result = await controller.AssignUserLocation(new AssignUserLocationDto { AuthUserId = "portal-ben", LocationId = 5 });

        Assert.IsType<CreatedAtActionResult>(result);
        Assert.Equal(5, pos.Db.PosUserLocations.Single(a => a.AuthUserId == "portal-ben").LocationId);
        Assert.Equal("failed", Header(controller, "X-Hrms-Sync"));
        Assert.Equal("", Header(controller, "X-Hrms-Outcome"));
    }

    [Fact]
    public async Task Re_saving_the_same_branch_or_assigning_the_Commissary_sends_nothing()
    {
        using var pos = Seeded();
        pos.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = "portal-ben", LocationId = 2, IsPrimary = true, AssignedBy = "portal-admin", AssignedAt = DateTime.UtcNow });
        pos.Db.SaveChanges();
        var (controller, handler) = Controller(pos, _ => HttpStatusCode.OK, new FakeStaffDirectory(Ben));

        await controller.AssignUserLocation(new AssignUserLocationDto { AuthUserId = "portal-ben", LocationId = 2 });
        Assert.Equal("skipped", Header(controller, "X-Hrms-Sync"));

        await controller.AssignUserLocation(new AssignUserLocationDto { AuthUserId = "portal-ben", LocationId = 1 });
        Assert.Equal("skipped", Header(controller, "X-Hrms-Sync"));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task The_HRMS_outcome_is_read_safely()
    {
        foreach (var (answer, expected) in new[] { ("{\"outcome\":\"not-linked\"}", "not-linked"), ("", null), ("not json", null), ("[1]", null), ("{\"outcome\":3}", null) })
        {
            var client = new HrmsApiClient(new HttpClient(new Recorder(_ => HttpStatusCode.OK, answer)), Settings());
            var (failure, outcome) = await client.NotifyStaffReassignedAsync(new HrmsStaffReassignedRequest { PortalUserId = "portal-ben", BranchId = 5 });
            Assert.Null(failure);
            Assert.Equal(expected, outcome);
        }
    }

    /// <summary>Answers every request with the status the test picks, and keeps what was sent.</summary>
    private sealed class Recorder(Func<HttpRequestMessage, HttpStatusCode> respond, string body = "") : HttpMessageHandler
    {
        public sealed record Sent(HttpMethod Method, string Uri, string? Authorization, string? SourceSystem, string? CorrelationId, string? Body);

        private readonly object _gate = new();
        private readonly List<Sent> _requests = [];

        public IReadOnlyList<Sent> Requests { get { lock (_gate) return _requests.ToList(); } }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var status = respond(request);
            lock (_gate)
            {
                _requests.Add(new Sent(request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(),
                    request.Headers.TryGetValues("X-Source-System", out var source) ? source.First() : null,
                    request.Headers.TryGetValues("X-Correlation-ID", out var id) ? id.First() : null,
                    content));
            }
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }
}
