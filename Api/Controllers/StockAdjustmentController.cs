using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Applications.Interfaces;
using Applications.StockLosses;
using Api.Contracts.StockAdjustment;
using Api.Middlewares;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Api.Controllers;

[ApiController]
[Route("api-pos/inventory/adjustments")]
public class StockAdjustmentController : ControllerBase
{
    private readonly IStockAdjustmentService _adjustmentService;
    private readonly PosDbContext _db;

    public StockAdjustmentController(IStockAdjustmentService adjustmentService, PosDbContext db)
    {
        _adjustmentService = adjustmentService;
        _db = db;
    }

    // ── US-POS-019: Submit damage/loss report — status is "PendingApproval", stock unchanged ──

    // POST api-pos/inventory/adjustments
    [HttpPost]
    [RateLimit(WindowSeconds = 5, MaxRequests = 1, Message = "Adjustment is already being submitted. Please wait a moment.")]
    [ProducesResponseType(typeof(StockAdjustmentResponseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SubmitAdjustment([FromBody] CreateStockAdjustmentDto dto)
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        if (dto == null) return BadRequest("Adjustment data is required.");
        if (PosRoleAuthorization.RequireLocationAccess(HttpContext, dto.LocationId) is { } locationDenied)
            return locationDenied;

        try
        {
            var adjustment = await _adjustmentService.SubmitAdjustmentAsync(dto);
            return CreatedAtAction(nameof(GetAllAdjustments), new { }, adjustment);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // ── US-POS-020: Approve adjustment — executes stock deduction, logs manager ──

    // PUT api-pos/inventory/adjustments/{id}/approve
    [HttpPut("{id:int}/approve")]
    [RateLimit(WindowSeconds = 5, MaxRequests = 1, Message = "This adjustment is already being approved. Please wait a moment.")]
    [ProducesResponseType(typeof(StockAdjustmentResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ApproveAdjustment(int id, [FromBody] ApproveStockAdjustmentDto dto)
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        if (dto == null) return BadRequest("Approval data is required.");
        var locationId = await _db.StockAdjustments
            .Where(adjustment => adjustment.AdjustmentId == id)
            .Select(adjustment => (int?)adjustment.LocationId)
            .FirstOrDefaultAsync();
        if (PosRoleAuthorization.RequireLocationAccess(HttpContext, locationId) is { } locationDenied)
            return locationDenied;

        try
        {
            var adjustment = await _adjustmentService.ApproveAdjustmentAsync(id, dto);
            if (adjustment == null) return NotFound($"Stock adjustment with ID {id} not found.");
            return Ok(adjustment);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // ── System loss: managers write off unsellable stock (expired, damaged, mishandled) ──

    // POST api-pos/inventory/adjustments/losses
    [HttpPost("losses")]
    [RateLimit(WindowSeconds = 5, MaxRequests = 1, Message = "This loss is already being recorded. Please wait a moment.")]
    [ProducesResponseType(typeof(StockLossResponseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> RecordStockLoss([FromBody] RecordStockLossDto dto)
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        if (dto == null) return BadRequest("Stock loss data is required.");
        if (PosRoleAuthorization.RequireLocationAccess(HttpContext, dto.LocationId) is { } locationDenied)
            return locationDenied;

        try
        {
            var loss = await _adjustmentService.RecordStockLossAsync(dto);
            return CreatedAtAction(nameof(GetStockLoss), new { id = loss.LossId }, loss);
        }
        catch (StockLossEvidenceException ex)
        {
            // Same shape as the automatic model validation, so the form can mark the field.
            ModelState.AddModelError(ex.Field, ex.Message);
            return BadRequest(new ValidationProblemDetails(ModelState) { Status = StatusCodes.Status400BadRequest });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // GET api-pos/inventory/adjustments/losses?locationId=&from=&to=
    [HttpGet("losses")]
    [ProducesResponseType(typeof(List<StockLossResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetStockLosses(
        [FromQuery] int? locationId,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to)
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        if (locationId.HasValue
            && PosRoleAuthorization.RequireLocationAccess(HttpContext, locationId) is { } locationDenied)
            return locationDenied;

        var losses = await _adjustmentService.GetStockLossesAsync(locationId, from, to);
        var user = HttpContext.GetCurrentUser();
        if (user != null && !PosRoleAuthorization.IsAdministrator(user))
            losses = losses.Where(item => user.LocationIds.Contains(item.LocationId)).ToList();
        return Ok(losses);
    }

    // GET api-pos/inventory/adjustments/losses/{id}
    [HttpGet("losses/{id:int}")]
    [ProducesResponseType(typeof(StockLossDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetStockLoss(int id)
    {
        if (await AuthorizeLossAsync(id) is { } denied) return denied;

        var loss = await _adjustmentService.GetStockLossAsync(id);
        return loss is null ? NotFound($"Stock loss with ID {id} not found.") : Ok(loss);
    }

    // GET api-pos/inventory/adjustments/losses/{id}/signature   → image/png
    [HttpGet("losses/{id:int}/signature")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK, "image/png")]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetStockLossSignature(int id)
    {
        if (await AuthorizeLossAsync(id) is { } denied) return denied;

        var signature = await _adjustmentService.GetStockLossSignatureAsync(id);
        if (signature is null) return NotFound("No signature was recorded for this loss.");

        // Signed evidence: never cache it in shared caches.
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(signature.ImageData, SignatureImage.ContentType);
    }

    /// <summary>Stock-loss access (manager) and the loss's branch, as for listing losses. Unknown ids are 404.</summary>
    private async Task<IActionResult?> AuthorizeLossAsync(int id)
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;

        var locationId = await _db.StockAdjustments
            .Where(a => a.AdjustmentId == id && a.AdjustmentType == Applications.Services.InventoryService.StockLossType)
            .Select(a => (int?)a.LocationId)
            .FirstOrDefaultAsync();
        if (locationId is null) return NotFound($"Stock loss with ID {id} not found.");

        return PosRoleAuthorization.RequireLocationAccess(HttpContext, locationId);
    }

    // ── Supporting: List all adjustments for manager review ──

    // GET api-pos/inventory/adjustments
    [HttpGet]
    [ProducesResponseType(typeof(List<StockAdjustmentResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAllAdjustments()
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        var adjustments = await _adjustmentService.GetAllAdjustmentsAsync();
        var user = HttpContext.GetCurrentUser();
        if (user != null && !PosRoleAuthorization.IsAdministrator(user))
            adjustments = adjustments.Where(item => user.LocationIds.Contains(item.LocationId)).ToList();
        return Ok(adjustments);
    }
}
