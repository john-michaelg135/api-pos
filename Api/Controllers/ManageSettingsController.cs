using Api.Contracts.SeniorPwd;
using Api.Middlewares;
using Applications.Manage;
using Applications.Services;
using Applications.SeniorPwd;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Api.Controllers;

/// <summary>
/// Manage → Settings (web-pos#164). Belongs to no Portal Module: PortalSessionMiddleware lets the General Manager, Admins,
/// Managers and POS Managers through, and each action here checks the subtab against the caller's grant, so a
/// direct request for a subtab the General Manager hasn't granted is refused with 403.
/// </summary>
[ApiController]
[Route("api-pos/manage")]
public class ManageSettingsController : ControllerBase
{
    private readonly ManageSettingsService _settings;
    private readonly SeniorPwdDiscountService _seniorPwd;

    public ManageSettingsController(ManageSettingsService settings, SeniorPwdDiscountService seniorPwd)
    {
        _settings = settings;
        _seniorPwd = seniorPwd;
    }

    private CancellationToken Aborted => HttpContext.RequestAborted;

    private async Task<IActionResult?> RefusedAsync(string subtab) =>
        await _settings.RefuseAsync(subtab, Aborted) is { } refused
            ? StatusCode(refused.Status, new { code = refused.Status == 401 ? "unauthorized" : "forbidden", message = refused.Message })
            : null;

    private IActionResult Answer<T>(ManageResult<T> result) where T : class =>
        result.Value is { } value ? Ok(value) : StatusCode(result.Status, new { message = result.Reason });

    // GET api-pos/manage/access/me: the subtabs this person may open (none means no Manage at all).
    [HttpGet("access/me")]
    public async Task<IActionResult> Me()
    {
        if (HttpContext.GetCurrentUser() is null) return Unauthorized(new { message = "A valid POS session is required." });
        return Ok(await _settings.AccessAsync(Aborted));
    }

    // ── Orders ──

    [HttpGet("settings/orders")]
    public async Task<IActionResult> GetOrders() =>
        await RefusedAsync(ManageSubtabs.Orders) ?? Ok(await _settings.GetOrdersAsync(Aborted));

    [HttpPut("settings/orders")]
    public async Task<IActionResult> SaveOrders([FromBody] SaveOrdersSettingDto? dto) =>
        Answer(await _settings.SaveOrdersAsync(dto ?? new(), Aborted));

    // ── Stocks ──

    [HttpGet("settings/stocks")]
    public async Task<IActionResult> GetStocks() =>
        await RefusedAsync(ManageSubtabs.Stocks) ?? Ok(await _settings.GetStocksAsync(Aborted));

    [HttpPut("settings/stocks")]
    public async Task<IActionResult> SaveStocks([FromBody] SaveStocksSettingDto? dto) =>
        Answer(await _settings.SaveStocksAsync(dto ?? new(), Aborted));

    // ── Reports ──

    [HttpGet("settings/reports")]
    public async Task<IActionResult> GetReports() =>
        await RefusedAsync(ManageSubtabs.Reports) ?? Ok(await _settings.GetReportsAsync(Aborted));

    [HttpPut("settings/reports")]
    public async Task<IActionResult> SaveReports([FromBody] SaveReportsSettingDto? dto) =>
        Answer(await _settings.SaveReportsAsync(dto ?? new(), Aborted));

    [HttpGet("settings/reports/history")]
    public async Task<IActionResult> ReportHistory() =>
        await RefusedAsync(ManageSubtabs.Reports) ?? Ok(new { changes = await _settings.ReportHistoryAsync(Aborted) });

    // ── Pricing: the same Senior/PWD rule and service as Product Management → Pricing Configuration ──

    [HttpGet("settings/pricing/senior-pwd-discount")]
    public async Task<IActionResult> GetSeniorPwd()
    {
        if (await RefusedAsync(ManageSubtabs.Pricing) is { } refused) return refused;
        var saved = await _seniorPwd.LoadAsync();
        return saved is null
            ? StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "The Senior/PWD discount rule could not be read." })
            : Ok(SeniorPwdDiscountService.ToDto(saved));
    }

    [HttpPut("settings/pricing/senior-pwd-discount")]
    public async Task<IActionResult> SaveSeniorPwd([FromBody] SaveSeniorPwdDiscountDto? dto)
    {
        if (await RefusedAsync(ManageSubtabs.Pricing) is { } refused) return refused;
        var result = await _seniorPwd.SaveAsync(dto ?? new SaveSeniorPwdDiscountDto());
        return result.Saved is { } saved ? Ok(saved) : StatusCode(result.Status, new { message = result.Reason });
    }

    // ── Access: General Manager and Admin only ──

    [HttpGet("access/grants")]
    public async Task<IActionResult> Grants()
    {
        if (await RefusedAsync(ManageSubtabs.Access) is { } refused) return refused;
        try
        {
            return Ok(await _settings.ListGrantsAsync(Aborted));
        }
        catch (PortalDirectoryNotConfiguredException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "The Enterprise Portal staff directory is not configured for api-pos." });
        }
    }

    [HttpPut("access/grants/{portalUserId}")]
    public async Task<IActionResult> SaveGrant(string portalUserId, [FromBody] SaveManagerGrantDto? dto)
    {
        try
        {
            return Answer(await _settings.SaveGrantAsync(portalUserId, dto ?? new(), Aborted));
        }
        catch (PortalDirectoryNotConfiguredException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "The Enterprise Portal staff directory is not configured for api-pos." });
        }
    }
}
