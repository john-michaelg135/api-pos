using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Applications.Interfaces;
using Api.Contracts.Inventory;
using Api.Contracts.StockAdjustment;
using Api.Middlewares;

namespace Api.Controllers;

[ApiController]
[Route("api-pos/inventory")]
public class InventoryController : ControllerBase
{
    private readonly IInventoryService _inventoryService;

    public InventoryController(IInventoryService inventoryService)
    {
        _inventoryService = inventoryService;
    }

    // ── POS-010: Stock receiving from SCMS ──

    // POST api-pos/inventory/stock-receiving
    [HttpPost("stock-receiving")]
    [RateLimit(WindowSeconds = 5, MaxRequests = 1, Message = "Stock receiving is already being recorded. Please wait a moment.")]
    [ProducesResponseType(typeof(StockResponseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ReceiveStock([FromBody] StockReceivingDto dto)
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        if (dto == null) return BadRequest("Stock receiving data is required.");
        if (dto.QuantityReceived <= 0) return BadRequest("Quantity received must be greater than zero.");
        if (PosRoleAuthorization.RequireLocationAccess(HttpContext, dto.LocationId) is { } locationDenied)
            return locationDenied;

        try
        {
            var stock = await _inventoryService.ReceiveStockAsync(dto);
            return CreatedAtAction(nameof(GetStockByLocation), new { locationId = dto.LocationId }, stock);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // GET api-pos/inventory/stock-receiving
    [HttpGet("stock-receiving")]
    [ProducesResponseType(typeof(List<StockReceivingResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetStockReceivingHistory()
    {
        var history = await _inventoryService.GetStockReceivingHistoryAsync();
        var user = HttpContext.GetCurrentUser();
        if (user != null && !PosRoleAuthorization.IsAdministrator(user))
            history = history.Where(item => user.LocationIds.Contains(item.LocationId)).ToList();
        return Ok(history);
    }

    // ── POS-012: View stock per location ──

    [HttpGet("stock/{locationId:int}/signers")]
    public async Task<IActionResult> GetStockLossSigners(
        int locationId,
        [FromQuery] string? reason,
        [FromServices] ILocationService locations,
        [FromServices] IPortalUserDirectory directory,
        CancellationToken cancellationToken)
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        if (PosRoleAuthorization.RequireLocationAccess(HttpContext, locationId) is { } locationDenied)
            return locationDenied;

        var assignments = await locations.GetAllUserLocationsAsync();
        var assignedIds = assignments.Where(row => row.LocationId == locationId)
            .Select(row => row.AuthUserId).ToHashSet(StringComparer.Ordinal);
        if (assignedIds.Count == 0) return Ok(Array.Empty<string>());

        try
        {
            var users = await directory.ListEligiblePosUsersAsync(cancellationToken);
            // Expired and spoiled losses are verified by someone else, so the recording manager isn't offered.
            var selfId = StockLossSigners.RoleFor(reason) == StockLossSigners.VerifiedBy
                ? HttpContext.GetCurrentUser()?.PortalUserId
                : null;
            return Ok(users.Where(user => assignedIds.Contains(user.Id) && (selfId is null || user.Id != selfId))
                .Select(user => $"{user.FirstName} {user.LastName}".Trim())
                .Where(name => name.Length > 0).Distinct().OrderBy(name => name).ToArray());
        }
        catch (Applications.Services.PortalDirectoryNotConfiguredException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Staff directory unavailable.");
        }
    }

    // GET api-pos/inventory/stock?locationId=X
    [HttpGet("stock")]
    [ProducesResponseType(typeof(List<StockResponseDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetStockByLocation([FromQuery] int locationId)
    {
        if (locationId <= 0) return BadRequest("A valid locationId is required.");
        if (PosRoleAuthorization.RequireLocationAccess(HttpContext, locationId) is { } denied)
            return denied;
        var stock = await _inventoryService.GetStockByLocationAsync(locationId);
        return Ok(stock);
    }

    // ── POS-012 (extended): View all stock across all locations ──

    // GET api-pos/inventory/stock/all
    [HttpGet("stock/all")]
    [ProducesResponseType(typeof(List<StockResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAllStock()
    {
        var stock = await _inventoryService.GetAllStockAsync();
        var user = HttpContext.GetCurrentUser();
        if (user != null && !PosRoleAuthorization.IsAdministrator(user))
            stock = stock.Where(item => user.LocationIds.Contains(item.LocationId)).ToList();
        return Ok(stock);
    }

    [HttpGet("stock/movements")]
    [ProducesResponseType(typeof(List<StockMovementResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetStockMovements(
        [FromQuery] int? locationId,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to)
    {
        var user = HttpContext.GetCurrentUser();
        if (user != null && !PosRoleAuthorization.IsAdministrator(user) && !locationId.HasValue)
            return BadRequest("A branch is required when viewing stock inventory.");
        if (locationId.HasValue
            && PosRoleAuthorization.RequireLocationAccess(HttpContext, locationId) is { } denied)
            return denied;

        var movements = await _inventoryService.GetStockMovementsAsync(locationId, from, to);
        return Ok(movements);
    }

    // ── POS-018: Low-stock threshold alerts ──

    // GET api-pos/inventory/low-stock
    [HttpGet("low-stock")]
    [ProducesResponseType(typeof(List<LowStockAlertDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetLowStockAlerts()
    {
        var alerts = await _inventoryService.GetLowStockAlertsAsync();
        var user = HttpContext.GetCurrentUser();
        if (user != null && !PosRoleAuthorization.IsAdministrator(user))
            alerts = alerts.Where(item => user.LocationIds.Contains(item.LocationId)).ToList();
        return Ok(alerts);
    }

}
