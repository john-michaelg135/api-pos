using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Applications.Interfaces;
using Api.Contracts.Refund;
using Api.Middlewares;
using Applications.RequestProtection;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Api.Controllers;

[ApiController]
[Route("api-pos/refunds")]
public class RefundController : ControllerBase
{
    private readonly IRefundService _refundService;
    private readonly PosDbContext _db;
    private readonly OrderDecisionRunner _decisions;

    public RefundController(IRefundService refundService, PosDbContext db, OrderDecisionRunner decisions)
    {
        _refundService = refundService;
        _db = db;
        _decisions = decisions;
    }

    /// <summary>Issue #66: as OrderManagementController.Decided, for one refund request.</summary>
    private IActionResult Decided(DecisionResult<RefundResponseDto> result, int id)
    {
        switch (result.Outcome)
        {
            case DecisionOutcome.Done:
                return Ok(result.Value);
            case DecisionOutcome.Replayed:
                Response.Headers["Idempotent-Replayed"] = "true";
                return Ok(result.Value);
            case DecisionOutcome.Conflict:
                return Conflict(new { message = result.Message, conflict = true, currentStatus = result.Value?.Status, refund = result.Value });
            case DecisionOutcome.KeyReused:
                return UnprocessableEntity(new { message = result.Message, field = "operation" });
            default:
                return NotFound($"Refund request with ID {id} not found.");
        }
    }

    // ── US-POS-016: Submit refund request — cashier/customer files a return ──

    // POST api-pos/refunds
    [HttpPost]
    [RateLimit(Policy = RateLimitPolicies.Transaction, WindowSeconds = 5, MaxRequests = 1, HonorsOperationKey = true,
        Message = "Refund request is already being submitted. Please wait a moment.")]
    [ProducesResponseType(typeof(RefundResponseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SubmitRefund([FromBody] CreateRefundRequestDto dto)
    {
        // Filing a refund request is a cashier capability → Order Management write.
        if (PosRoleAuthorization.RequireCashierOrManager(HttpContext) is { } denied) return denied;

        if (dto == null) return BadRequest("Refund data is required.");
        if (PosRoleAuthorization.RequireLocationAccess(HttpContext, dto.LocationId) is { } locationDenied)
            return locationDenied;

        try
        {
            // Locks the order like every other refund entry point; a retry with the same key gets the same request.
            var result = await _decisions.RunAsync<RefundResponseDto>(DecisionTarget.Order(dto.OrderId), "submit-refund", dto,
                async () => await _refundService.SubmitRefundAsync(dto),
                async recorded => int.TryParse(recorded, out var id) ? await _refundService.GetRefundAsync(id) : null,
                refund => refund.RefundRequestId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (result.Outcome == DecisionOutcome.Replayed) Response.Headers["Idempotent-Replayed"] = "true";
            return result.Outcome switch
            {
                DecisionOutcome.Done or DecisionOutcome.Replayed => CreatedAtAction(nameof(GetAllRefunds), new { }, result.Value),
                DecisionOutcome.KeyReused => UnprocessableEntity(new { message = result.Message, field = "operation" }),
                DecisionOutcome.Conflict => Conflict(new { message = result.Message, conflict = true }),
                _ => BadRequest($"Order with ID {dto.OrderId} not found."),
            };
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // ── US-POS-017: Approve refund — manager reviews and restores stock ──

    // PUT api-pos/refunds/{id}/approve
    [HttpPut("{id:int}/approve")]
    [RateLimit(Policy = RateLimitPolicies.Transaction, WindowSeconds = 5, MaxRequests = 1, Target = "id", HonorsOperationKey = true,
        Message = "This refund is already being approved. Please wait a moment.")]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(RefundResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ApproveRefund(int id, [FromBody] ApproveRefundDto dto)
    {
        // Approving a refund is a manager capability → Order Management approve.
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;

        if (dto == null) return BadRequest("Approval data is required.");
        var owner = await _db.RefundRequests
            .Where(refund => refund.RefundRequestId == id)
            .Select(refund => new { refund.LocationId, refund.OrderId })
            .FirstOrDefaultAsync();
        if (PosRoleAuthorization.RequireLocationAccess(HttpContext, owner?.LocationId) is { } locationDenied)
            return locationDenied;
        if (owner == null) return NotFound($"Refund request with ID {id} not found.");

        try
        {
            // The parent order is locked, as on the Order Management refund routes, so the two can't both decide it.
            return Decided(await _decisions.RunAsync(DecisionTarget.Refund(owner.OrderId, id), "approve-refund", dto,
                () => _refundService.ApproveRefundAsync(id, dto),
                () => _refundService.GetRefundAsync(id)), id);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // PUT api-pos/refunds/{id}/reject
    [HttpPut("{id:int}/reject")]
    [RateLimit(Policy = RateLimitPolicies.Transaction, WindowSeconds = 5, MaxRequests = 1, Target = "id", HonorsOperationKey = true,
        Message = "This refund is already being rejected. Please wait a moment.")]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(RefundResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> RejectRefund(int id, [FromBody] ApproveRefundDto dto)
    {
        // Rejecting a refund is a manager capability → Order Management approve.
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;

        if (dto == null) return BadRequest("Rejection data is required.");
        var owner = await _db.RefundRequests
            .Where(refund => refund.RefundRequestId == id)
            .Select(refund => new { refund.LocationId, refund.OrderId })
            .FirstOrDefaultAsync();
        if (PosRoleAuthorization.RequireLocationAccess(HttpContext, owner?.LocationId) is { } locationDenied)
            return locationDenied;
        if (owner == null) return NotFound($"Refund request with ID {id} not found.");

        try
        {
            // The parent order is locked, as on the Order Management refund routes, so the two can't both decide it.
            return Decided(await _decisions.RunAsync(DecisionTarget.Refund(owner.OrderId, id), "reject-refund", dto,
                () => _refundService.RejectRefundAsync(id, dto),
                () => _refundService.GetRefundAsync(id)), id);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }


    // ── Supporting: List all refund requests for manager review ──

    // GET api-pos/refunds
    [HttpGet]
    [ProducesResponseType(typeof(List<RefundResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAllRefunds()
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        var refunds = await _refundService.GetAllRefundsAsync();
        var user = HttpContext.GetCurrentUser();
        if (user != null && !PosRoleAuthorization.IsAdministrator(user))
            refunds = refunds.Where(refund => user.LocationIds.Contains(refund.LocationId)).ToList();
        return Ok(refunds);
    }
}
