using System.Globalization;
using Api.Contracts.Analytics;
using Api.Middlewares;
using Applications.SalesReportSubmissions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Api.Controllers;

/// <summary>
/// The daily 10 PM all-locations Sales Summary (issue #64), as General Managers see it on the Sales
/// Report page: the latest runs and their delivery states, and "Try again" for a failed or uncertain
/// one. Under /analytics, so the Portal validates the Sales Reports module; all locations, so only
/// General Managers.
/// </summary>
[ApiController]
[Route("api-pos/analytics/sales-report/scheduled-submissions")]
public class ScheduledSalesSummaryController : ControllerBase
{
    private const string GeneralManagerRole = "General Manager";
    private readonly ScheduledSalesSummaryService _scheduler;

    public ScheduledSalesSummaryController(ScheduledSalesSummaryService scheduler)
    {
        _scheduler = scheduler;
    }

    // GET api-pos/analytics/sales-report/scheduled-submissions
    [HttpGet]
    [ProducesResponseType(typeof(ScheduledSalesSummaryStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Get()
    {
        if (Refused() is { } refused) return refused;
        return Ok(await _scheduler.StatusAsync(cancellationToken: HttpContext.RequestAborted));
    }

    // POST api-pos/analytics/sales-report/scheduled-submissions/2026-12-07/retry
    [HttpPost("{date}/retry")]
    [ProducesResponseType(typeof(ScheduledSalesSummaryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Retry(string date)
    {
        if (Refused() is { } refused) return refused;
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var reportDate))
            return NotFound(new { code = "not_found", message = "No scheduled Sales Summary was found for that date." });
        // The send runs to an answer even if the page goes away, so the stored state is what Gmail said.
        var run = await _scheduler.RetryAsync(reportDate, CancellationToken.None);
        return run is null
            ? NotFound(new { code = "not_found", message = "No scheduled Sales Summary was found for that date." })
            : Ok(run);
    }

    private IActionResult? Refused()
    {
        var user = HttpContext.GetCurrentUser();
        if (user is null)
            return StatusCode(StatusCodes.Status401Unauthorized, new { code = "unauthorized", message = "A valid POS session is required." });
        if (user.Role != GeneralManagerRole)
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "forbidden", message = "Only General Managers can see the all-locations daily submission." });
        return null;
    }
}

/// <summary>
/// The 10 PM wake-up from .github/workflows/sales-summary-schedule.yml, with
/// <c>Authorization: Bearer $SALES_REPORT_CRON_SECRET</c>. The free Render instance sleeps, so the
/// in-process scheduler can't be relied on alone; this call wakes it and runs whatever is due. Late
/// calls still use each date's own 10 PM cutoff. A scheduler, not a browser: outside the Portal session.
/// </summary>
[ApiController]
[Route(Path)]
public class SalesSummaryScheduleRunController : ControllerBase
{
    public const string Path = "api-pos/sales-summary-schedule/run";

    private readonly ScheduledSalesSummaryService _scheduler;
    private readonly SalesReportSubmissionOptions _options;
    private readonly ILogger<SalesSummaryScheduleRunController> _logger;

    public SalesSummaryScheduleRunController(
        ScheduledSalesSummaryService scheduler, SalesReportSubmissionOptions options, ILogger<SalesSummaryScheduleRunController> logger)
    {
        _scheduler = scheduler;
        _options = options;
        _logger = logger;
    }

    [HttpPost]
    public async Task<IActionResult> Run()
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!ProbeRunController.Authorised(Request.Headers.Authorization.ToString(), _options.CronSecret)) return Unauthorized();
        try
        {
            // Not tied to the request: a send that started finishes even if the workflow gives up.
            var summary = await _scheduler.RunDueAsync(CancellationToken.None);
            // Dates, references and states only: no figures, recipient or email content.
            return Ok(new
            {
                summary.Enabled,
                summary.LatestDue,
                runs = summary.Runs.Select(r => new { r.ReportDate, r.Reference, r.Status, r.Attempts, r.ErrorCode }),
            });
        }
        catch (Exception ex)
        {
            _logger.LogError("Scheduled Sales Summary wake-up failed ({ExceptionType}).", ex.GetType().Name);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = "run failed" });
        }
    }
}
