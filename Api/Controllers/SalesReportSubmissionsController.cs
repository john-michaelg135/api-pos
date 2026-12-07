using Api.Contracts.Analytics;
using Applications.SalesReportSubmissions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Api.Controllers;

/// <summary>
/// Emails the signed Sales Report to the configured owner (issue #30). Under /analytics, so the
/// Enterprise Portal validates the Sales Reports module; the service then allows only Managers and
/// General Managers, within their branch scope.
/// </summary>
[ApiController]
[Route("api-pos/analytics/sales-report")]
public class SalesReportSubmissionsController : ControllerBase
{
    private readonly SalesReportSubmissionService _submissions;

    public SalesReportSubmissionsController(SalesReportSubmissionService submissions)
    {
        _submissions = submissions;
    }

    // GET api-pos/analytics/sales-report/submission-settings
    [HttpGet("submission-settings")]
    [ProducesResponseType(typeof(SalesReportSubmissionSettingsDto), StatusCodes.Status200OK)]
    public IActionResult GetSettings() => Answer(_submissions.Settings());

    // POST api-pos/analytics/sales-report/submissions
    [HttpPost("submissions")]
    [ProducesResponseType(typeof(SalesReportSubmissionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(SalesReportSubmissionDto), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Submit([FromBody] SubmitSalesReportDto request) =>
        Answer(await _submissions.SubmitAsync(request ?? new SubmitSalesReportDto(), HttpContext.RequestAborted));

    // GET api-pos/analytics/sales-report/submissions/{confirmationKey}
    [HttpGet("submissions/{confirmationKey:guid}")]
    [ProducesResponseType(typeof(SalesReportSubmissionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetStatus(Guid confirmationKey) =>
        Answer(await _submissions.StatusAsync(confirmationKey, HttpContext.RequestAborted));

    private ObjectResult Answer(SubmissionResponse response)
    {
        if (response.RetryAfterSeconds is { } wait)
            Response.Headers.RetryAfter = wait.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new(response.Body) { StatusCode = response.StatusCode };
    }
}
