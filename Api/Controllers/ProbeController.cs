using System.Security.Cryptography;
using System.Text;
using Api.Middlewares;
using Applications.Probe;
using Applications.Probe.Anomaly;
using Infrastructures.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Api.Controllers;

public sealed record ProbeInsightActionDto(string? Action, int Days, int? LocationId, string? Key, bool? Helpful);
public sealed record ProbeAlertStatusDto(int? LocationId, string? Status);

/// <summary>
/// Probe (issue #39): AI insights and anomaly alerts (issue #49) for Managers, General Managers and the Owner. Opened by
/// Role, not by an Enterprise Portal Module grant (PortalSessionMiddleware still checks the session). Suggestions
/// only: nothing here changes an order, a refund, stock or a price.
/// </summary>
[ApiController]
[Route("api-pos/probe")]
public class ProbeController : ControllerBase
{
    private const string InsightHeader = "x-pos-probe-insight";
    private const string AlertHeader = "x-pos-probe-alert";

    private readonly ProbeInsightService _insights;
    private readonly ProbeAnomalyAlertService _alerts;
    private readonly PosDbContext _db;

    public ProbeController(ProbeInsightService insights, ProbeAnomalyAlertService alerts, PosDbContext db)
    {
        _insights = insights;
        _alerts = alerts;
        _db = db;
    }

    private void NoStore() => Response.Headers.CacheControl = "private, no-store";

    private ProbeViewer? Viewer()
    {
        var user = HttpContext.GetCurrentUser();
        if (user is null) return null;
        var id = !string.IsNullOrWhiteSpace(user.PortalUserId) ? user.PortalUserId! : user.Username;
        var name = !string.IsNullOrWhiteSpace(user.DisplayName) ? user.DisplayName! : user.Username;
        return new ProbeViewer(id, name, user.Role ?? string.Empty, user.LocationIds);
    }

    private static ObjectResult Status(int code, string message) => new(new { message }) { StatusCode = code };

    /// <summary>The viewer and the branches they may pick, or the response that refuses them.</summary>
    private async Task<(ProbeViewer? Viewer, ProbeScope? Scope, IActionResult? Refused)> ScopeAsync(int? locationId)
    {
        NoStore();
        var viewer = Viewer();
        if (viewer is null) return (null, null, Status(StatusCodes.Status401Unauthorized, "A valid POS session is required."));
        if (!ProbeAccess.MayOpen(viewer.Role)) return (viewer, null, Status(StatusCodes.Status403Forbidden, "Your Role cannot open Probe."));

        var result = await _insights.ResolveScopeAsync(viewer, locationId, HttpContext.RequestAborted);
        return result.Outcome switch
        {
            ProbeScopeOutcome.Allowed => (viewer, result.Scope, null),
            ProbeScopeOutcome.Unassigned => (viewer, null, Status(StatusCodes.Status409Conflict, "You aren't assigned to a branch yet.")),
            _ => (viewer, null, Status(StatusCodes.Status403Forbidden, "You do not have access to this branch.")),
        };
    }

    private bool Marked(string header) => Request.Headers.TryGetValue(header, out var value) && value.ToString() == "1";

    // GET api-pos/probe/scope — who is looking and which branches the selector offers.
    [HttpGet("scope")]
    public async Task<IActionResult> GetScope()
    {
        NoStore();
        var viewer = Viewer();
        if (viewer is null) return Status(StatusCodes.Status401Unauthorized, "A valid POS session is required.");
        if (!ProbeAccess.MayOpen(viewer.Role)) return Status(StatusCodes.Status403Forbidden, "Your Role cannot open Probe.");

        var allBranches = ProbeAccess.SeesAllBranches(viewer.Role);
        var ids = viewer.LocationIds;
        var locations = await _db.Locations.AsNoTracking()
            .Where(l => allBranches ? l.IsActive : ids.Contains(l.LocationId))
            .Select(l => new { id = l.LocationId, name = l.LocationName })
            .ToListAsync(HttpContext.RequestAborted);
        // A Manager's primary branch first, as /locations/mine lists them.
        if (!allBranches) locations = locations.OrderBy(l => Array.IndexOf(ids, l.id)).ToList();
        else locations = locations.OrderBy(l => l.name, StringComparer.Ordinal).ToList();

        return Ok(new
        {
            role = viewer.Role,
            seesAllBranches = allBranches,
            mayAskModel = ProbeAccess.MayAskModel(viewer.Role),
            locations,
        });
    }

    // GET api-pos/probe/insights?days=7&locationId=
    // The newest stored morning run for the scope. Never works anything out and never asks a model.
    [HttpGet("insights")]
    public async Task<IActionResult> GetInsights([FromQuery] int days = 7, [FromQuery] int? locationId = null)
    {
        if (!ProbeInsightService.ValidDays(days)) return BadRequest(new { message = "days must be 7 or 30." });
        var (viewer, scope, refused) = await ScopeAsync(locationId);
        if (refused is not null) return refused;
        return Ok(await _insights.LatestAsync(viewer!, scope!, days, HttpContext.RequestAborted));
    }

    // GET api-pos/probe/insights/evidence?days=&locationId=&key=
    [HttpGet("insights/evidence")]
    public async Task<IActionResult> GetEvidence([FromQuery] int days, [FromQuery] string? key, [FromQuery] int? locationId = null)
    {
        if (!ProbeInsightService.ValidDays(days) || string.IsNullOrWhiteSpace(key)) return BadRequest(new { message = "days and key are required." });
        var (_, scope, refused) = await ScopeAsync(locationId);
        if (refused is not null) return refused;
        var (result, records) = await _insights.EvidenceAsync(scope!, days, key, HttpContext.RequestAborted);
        return result.Ok ? Ok(new { ok = true, records }) : Ok(new { ok = false, reason = result.Reason });
    }

    // POST api-pos/probe/insights — "Dismiss for me" or "Was this useful?". Personal; identity from the session.
    [HttpPost("insights")]
    public async Task<IActionResult> ActOnInsight([FromBody] ProbeInsightActionDto body)
    {
        if (!Marked(InsightHeader)) return Status(StatusCodes.Status403Forbidden, "Missing request header.");
        if (body is null || !ProbeInsightService.ValidDays(body.Days) || string.IsNullOrWhiteSpace(body.Key) || body.Key.Length > 200)
            return BadRequest(new { message = "days and key are required." });
        var (viewer, scope, refused) = await ScopeAsync(body.LocationId);
        if (refused is not null) return refused;

        var now = DateTime.UtcNow;
        var result = body.Action switch
        {
            "dismiss" => await _insights.DismissAsync(viewer!, scope!, body.Days, body.Key, now, HttpContext.RequestAborted),
            "feedback" when body.Helpful.HasValue => await _insights.AnswerAsync(viewer!, scope!, body.Days, body.Key, body.Helpful.Value, now, HttpContext.RequestAborted),
            _ => null,
        };
        if (result is null) return BadRequest(new { message = "action must be dismiss, or feedback with helpful." });
        return Ok(new { ok = result.Ok, reason = result.Reason });
    }

    private static ObjectResult AlertNotFound => new(new { message = "Alert not found." }) { StatusCode = StatusCodes.Status404NotFound };

    // GET api-pos/probe/anomaly-alerts?locationId=&page=1&pageSize=10&status=
    // Stored alerts, newest first. Reading never starts a scan; the scheduler raises them.
    [HttpGet("anomaly-alerts")]
    public async Task<IActionResult> GetAnomalyAlerts([FromQuery] int? locationId = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 10, [FromQuery] string? status = null)
    {
        if (status is not null && status != "All" && !ProbeAnomalyAlertService.Statuses.Contains(status))
            return BadRequest(new { message = "status must be All, New, Reviewed or Dismissed." });
        var (_, scope, refused) = await ScopeAsync(locationId);
        if (refused is not null) return refused;
        return Ok(await _alerts.ListAsync(scope!, page, pageSize, status, HttpContext.RequestAborted));
    }

    // GET api-pos/probe/anomaly-model?locationId= — the deployed Isolation Forest model's accuracy report.
    // Training figures are the model's own; review counts follow the viewer's branches.
    [HttpGet("anomaly-model")]
    public async Task<IActionResult> GetAnomalyModel([FromServices] ProbeAnomalyModelStore models, [FromQuery] int? locationId = null)
    {
        var (_, scope, refused) = await ScopeAsync(locationId);
        if (refused is not null) return refused;
        var model = models.Current();
        return Ok(await _alerts.ModelReportAsync(scope!, model, models.Problem, HttpContext.RequestAborted));
    }

    // GET api-pos/probe/anomaly-alerts/{alertId}?locationId= — the stored explanation and evidence for one alert.
    [HttpGet("anomaly-alerts/{alertId}")]
    public async Task<IActionResult> GetAnomalyAlert(string alertId, [FromQuery] int? locationId = null)
    {
        var (_, scope, refused) = await ScopeAsync(locationId);
        if (refused is not null) return refused;
        if (string.IsNullOrWhiteSpace(alertId) || alertId.Length > 20) return AlertNotFound;
        var detail = await _alerts.GetAsync(scope!, alertId, HttpContext.RequestAborted);
        return detail is null ? AlertNotFound : Ok(detail);
    }

    // PUT api-pos/probe/anomaly-alerts/{alertId}/status — Mark reviewed, Dismiss alert, or back to New. Shared by everyone in the branch.
    [HttpPut("anomaly-alerts/{alertId}/status")]
    public async Task<IActionResult> SetAnomalyAlertStatus(string alertId, [FromBody] ProbeAlertStatusDto body)
    {
        if (!Marked(AlertHeader)) return Status(StatusCodes.Status403Forbidden, "Missing request header.");
        if (body is null || body.Status is null || !ProbeAnomalyAlertService.Statuses.Contains(body.Status))
            return BadRequest(new { message = "status must be New, Reviewed or Dismissed." });
        var (viewer, scope, refused) = await ScopeAsync(body.LocationId);
        if (refused is not null) return refused;
        if (string.IsNullOrWhiteSpace(alertId) || alertId.Length > 20) return AlertNotFound;
        var updated = await _alerts.SetStatusAsync(viewer!, scope!, alertId, body.Status, DateTime.UtcNow, HttpContext.RequestAborted);
        return updated is null ? AlertNotFound : Ok(updated);
    }
}

/// <summary>
/// The model check for the weekly retraining workflow (issue #53, .github/workflows/probe-model-training.yml):
/// the same report as GET api-pos/probe/anomaly-model, for every branch, with
/// <c>Authorization: Bearer $PROBE_CRON_SECRET</c>. A workflow has no Portal session, so it is outside it, like the
/// morning run. Counts only: no order, alert or person is in the answer.
/// </summary>
[ApiController]
[Route("api-pos/probe/model-check")]
public class ProbeModelCheckController : ControllerBase
{
    private readonly ProbeAnomalyAlertService _alerts;
    private readonly ProbeAnomalyModelStore _models;
    private readonly ProbeOptions _options;

    public ProbeModelCheckController(ProbeAnomalyAlertService alerts, ProbeAnomalyModelStore models, ProbeOptions options)
    {
        _alerts = alerts;
        _models = models;
        _options = options;
    }

    [HttpGet]
    public async Task<IActionResult> Get()
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!ProbeRunController.Authorised(Request.Headers.Authorization.ToString(), _options.CronSecret)) return Unauthorized();
        var model = _models.Current();
        var everyBranch = new ProbeScope(null, "All branches", []);
        return Ok(await _alerts.ModelReportAsync(everyBranch, model, _models.Problem, HttpContext.RequestAborted));
    }
}

/// <summary>
/// The Probe morning run, called at 6:00 am Philippine time by .github/workflows/probe-insights.yml with
/// <c>Authorization: Bearer $PROBE_CRON_SECRET</c>. A scheduler, not a browser, so it is outside the Portal session.
/// The only caller that makes Probe insights ask a model.
/// </summary>
[ApiController]
[Route("api-pos/probe/insights/run")]
public class ProbeRunController : ControllerBase
{
    private readonly ProbeInsightService _insights;
    private readonly ProbeOptions _options;
    private readonly ILogger<ProbeRunController> _logger;
    private readonly IProbeGenerationCapacity _capacity;
    private readonly ProbeCapacityOptions _capacityOptions;

    public ProbeRunController(ProbeInsightService insights, ProbeOptions options, ILogger<ProbeRunController> logger,
        IProbeGenerationCapacity capacity, ProbeCapacityOptions capacityOptions)
    {
        _insights = insights;
        _options = options;
        _logger = logger;
        _capacity = capacity;
        _capacityOptions = capacityOptions;
    }

    public static bool Authorised(string? header, string? secret)
    {
        if (string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(header) || !header.StartsWith("Bearer ", StringComparison.Ordinal)) return false;
        var given = Encoding.UTF8.GetBytes(header["Bearer ".Length..].Trim());
        var expected = Encoding.UTF8.GetBytes(secret);
        return CryptographicOperations.FixedTimeEquals(given, expected);
    }

    [HttpPost]
    public async Task<IActionResult> Run()
    {
        if (!Authorised(Request.Headers.Authorization.ToString(), _options.CronSecret)) return Unauthorized();
        // Issue #66: the run takes one shared generation slot. When all are busy it answers 503 with Retry-After;
        // the workflow's curl retries. Stored insights stay readable meanwhile.
        await using var slot = await _capacity.TryAcquireAsync(ProbeGenerationPurposes.Insights, "morning-run", HttpContext.RequestAborted);
        if (slot is null)
        {
            Response.Headers.RetryAfter = _capacityOptions.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { error = "busy", message = "PROBE generation is at capacity. Try again shortly.", retryAfterSeconds = _capacityOptions.RetryAfterSeconds });
        }
        try
        {
            var runs = await _insights.RunAsync(DateTime.UtcNow, HttpContext.RequestAborted);
            _logger.LogInformation("Probe morning run stored {Count} results.", runs.Count);
            return Ok(new { runs });
        }
        catch (Exception ex) when (!HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogError("Probe morning run failed ({ExceptionType}).", ex.GetType().Name);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = "run failed" });
        }
    }
}
