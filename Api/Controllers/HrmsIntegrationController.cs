using System.Globalization;
using Api.Contracts.Hrms;
using Api.Middlewares;
using Applications.Services;
using Microsoft.AspNetCore.Mvc;

namespace Api.Controllers;

/// <summary>
/// Read-only data for HRMS: cashier sales and the store/bazaar list (HRMS-BRANCH-SYNC.md).
/// Only the HRMS service key gets in (see <see cref="HrmsServiceAuth"/>).
/// </summary>
[ApiController]
[Route("api-pos/integrations/hrms")]
public class HrmsIntegrationController : ControllerBase
{
    private readonly HrmsCashierSalesService _sales;
    private readonly HrmsBranchListService _branches;

    public HrmsIntegrationController(HrmsCashierSalesService sales, HrmsBranchListService branches)
    {
        _sales = sales;
        _branches = branches;
    }

    // The middleware already checked the key; this guards against a pipeline change.
    // Read the identity as set: HRMS has no branch assignments to reload.
    private bool IsHrms() =>
        (HttpContext.Items["CurrentUser"] as CurrentUserContext)?.Role == HrmsServiceAuth.ServiceRole;

    // GET api-pos/integrations/hrms/branches
    // Every store and bazaar, closed ones included (isActive = false), ordered by id. The Commissary
    // is left out: HRMS manages the main kitchen and offices itself.
    [HttpGet("branches")]
    [ProducesResponseType(typeof(HrmsBranchListResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetBranches(CancellationToken ct)
    {
        if (!IsHrms()) return Unauthorized(new { message = "A valid HRMS service key is required." });
        return Ok(new HrmsBranchListResponse { GeneratedAt = DateTime.UtcNow, Branches = await _branches.GetAsync(ct) });
    }

    // GET api-pos/integrations/hrms/cashier-sales?from=2026-11-01&to=2026-11-30
    [HttpGet("cashier-sales")]
    [ProducesResponseType(typeof(CashierSalesResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetCashierSales([FromQuery] string? from, [FromQuery] string? to, CancellationToken ct)
    {
        if (!IsHrms())
            return Unauthorized(new { message = "A valid HRMS service key is required." });

        if (!TryParseDay(from, out var fromDay) || !TryParseDay(to, out var toDay))
            return BadRequest(new { message = "from and to are required, as yyyy-MM-dd Manila business days." });
        if (toDay < fromDay)
            return BadRequest(new { message = "to must be on or after from." });
        if (toDay.DayNumber - fromDay.DayNumber + 1 > HrmsCashierSalesService.MaxDays)
            return BadRequest(new { message = $"Ask for at most {HrmsCashierSalesService.MaxDays} days per call." });

        return Ok(await _sales.GetAsync(fromDay, toDay, ct));
    }

    private static bool TryParseDay(string? value, out DateOnly day) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
}
