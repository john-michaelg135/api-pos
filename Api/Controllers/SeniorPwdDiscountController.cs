using Api.Contracts.SeniorPwd;
using Api.Middlewares;
using Applications.SeniorPwd;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Api.Controllers;

/// <summary>
/// Issue #17: the Senior/PWD discount rule. Anyone signed in to POS can read it (checkout shows it). Since web-pos#164
/// it is changed on Manage → Settings → Pricing; a save here follows the same rule (the General Manager or a Manager
/// granted Pricing), checked in SeniorPwdDiscountService.
/// </summary>
[ApiController]
[Route("api-pos/pricing/senior-pwd-discount")]
public class SeniorPwdDiscountController : ControllerBase
{
    private readonly SeniorPwdDiscountService _service;

    public SeniorPwdDiscountController(SeniorPwdDiscountService service) => _service = service;

    // GET api-pos/pricing/senior-pwd-discount
    [HttpGet]
    [ProducesResponseType(typeof(SeniorPwdDiscountSettingsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Get()
    {
        if (HttpContext.GetCurrentUser() is null)
            return Unauthorized(new { message = "A valid POS session is required." });
        var saved = await _service.LoadAsync();
        // No row is a read failure, not the default: the page says so instead of showing 5%.
        return saved is null
            ? StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "The Senior/PWD discount rule could not be read." })
            : Ok(SeniorPwdDiscountService.ToDto(saved));
    }

    // PUT api-pos/pricing/senior-pwd-discount
    [HttpPut]
    [ProducesResponseType(typeof(SeniorPwdDiscountSettingsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Save([FromBody] SaveSeniorPwdDiscountDto dto)
    {
        if (HttpContext.GetCurrentUser() is null)
            return Unauthorized(new { message = "A valid POS session is required." });
        var result = await _service.SaveAsync(dto ?? new SaveSeniorPwdDiscountDto());
        return result.Saved is { } saved
            ? Ok(saved)
            : StatusCode(result.Status, new { message = result.Reason });
    }
}
