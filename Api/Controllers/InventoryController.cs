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
        // Issue #82: the branch scope is applied in SQL, not after every receipt is read.
        return Ok(await _inventoryService.GetStockReceivingHistoryAsync(AllowedLocationIds()));
    }

    // GET api-pos/inventory/stock-receiving/page?locationId=&search=&page=&pageSize= — issue #82: the Stock History Log.
    [HttpGet("stock-receiving/page")]
    [ProducesResponseType(typeof(StockReceivingPageDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetStockReceivingPage([FromQuery] StockReceivingPageQueryDto query)
    {
        if (query.Page < 1) return BadRequest("page must be 1 or more.");
        if (query.PageSize < 1 || query.PageSize > StockReceivingPageDto.MaxPageSize)
            return BadRequest($"pageSize must be from 1 to {StockReceivingPageDto.MaxPageSize}.");
        if (query.Search?.Length > 100) return BadRequest("search must not exceed 100 characters.");
        if (query.LocationId.HasValue
            && PosRoleAuthorization.RequireLocationAccess(HttpContext, query.LocationId) is { } denied)
            return denied;

        return Ok(await _inventoryService.GetStockReceivingPageAsync(query, AllowedLocationIds()));
    }

    /// <summary>The branches the caller may read, or null for administrators (and unauthenticated internal calls).</summary>
    private IReadOnlyCollection<int>? AllowedLocationIds()
    {
        var user = HttpContext.GetCurrentUser();
        return user != null && !PosRoleAuthorization.IsAdministrator(user) ? user.LocationIds : null;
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

    // GET api-pos/inventory/stock/all?locationId=
    [HttpGet("stock/all")]
    [ProducesResponseType(typeof(List<StockResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAllStock([FromQuery] int? locationId)
    {
        // Issue #82: one branch when locationId is given, else every branch the caller may see; both in SQL.
        if (locationId.HasValue
            && PosRoleAuthorization.RequireLocationAccess(HttpContext, locationId) is { } denied)
            return denied;
        return Ok(await _inventoryService.GetStockLevelsAsync(locationId, AllowedLocationIds()));
    }

    [HttpGet("stock/movements")]
    [ProducesResponseType(typeof(List<StockMovementResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetStockMovements(
        [FromQuery] int? locationId,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        [FromQuery] int? variationId)
    {
        var user = HttpContext.GetCurrentUser();
        if (user != null && !PosRoleAuthorization.IsAdministrator(user) && !locationId.HasValue)
            return BadRequest("A branch is required when viewing stock inventory.");
        if (locationId.HasValue
            && PosRoleAuthorization.RequireLocationAccess(HttpContext, locationId) is { } denied)
            return denied;

        var movements = await _inventoryService.GetStockMovementsAsync(locationId, from, to, variationId);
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
