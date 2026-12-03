using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Applications.Interfaces;
using Api.Contracts.OrderEntry;
using Api.Contracts.SeniorPwd;
using Applications.SeniorPwd;
using Api.Middlewares;

namespace Api.Controllers;

[ApiController]
[Route("api-pos/order-entry")]
public class OrderEntryController : ControllerBase
{
    private readonly IOrderEntryService _orderEntryService;

    public OrderEntryController(IOrderEntryService orderEntryService)
    {
        _orderEntryService = orderEntryService;
    }

    // ── POS-005 / EC-004: Product grid with optional stock availability ──

    // GET api-pos/order-entry/product-grid?locationId=X&includeUnpriced=true
    [HttpGet("product-grid")]
    [ProducesResponseType(typeof(List<ProductGridItemDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetProductGrid([FromQuery] int? locationId = null, [FromQuery] bool includeUnpriced = false)
    {
        var user = HttpContext.GetCurrentUser();
        locationId ??= user?.LocationId;
        if (PosRoleAuthorization.RequireLocationAccess(HttpContext, locationId) is { } denied) return denied;
        var gridItems = await _orderEntryService.GetProductGridAsync(locationId, includeUnpriced);
        return Ok(gridItems);
    }

    // ── POS-006: Order creation (walk-in) ──

    // POST api-pos/order-entry/orders
    [HttpPost("orders")]
    [RateLimit(WindowSeconds = 5, MaxRequests = 1, Message = "Order is already being processed. Please wait a few seconds before submitting again.")]
    [ProducesResponseType(typeof(OrderResponseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateOrder([FromBody] CreateOrderDto dto)
    {
        if (dto == null) return BadRequest("Order data is required.");
        if (dto.Items == null || dto.Items.Count == 0) return BadRequest("Order must have at least one item.");
        var user = HttpContext.GetCurrentUser();
        dto.LocationId ??= user?.LocationId;
        if (PosRoleAuthorization.RequireLocationAccess(HttpContext, dto.LocationId) is { } denied) return denied;

        try
        {
            var order = await _orderEntryService.CreateOrderAsync(dto);
            return CreatedAtAction(nameof(GetOrderById), new { orderId = order.OrderId }, order);
        }
        catch (SeniorPwdQuoteChangedException ex)
        {
            return Conflict(new SeniorPwdQuoteChangedDto { Message = ex.Message, Quote = ex.Quote });
        }
        catch (SeniorPwdRuleUnavailableException ex)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // ── Issue #17: Senior/PWD preview at checkout ──

    // POST api-pos/order-entry/senior-pwd-quote
    // One unit of the chosen line, the configured rule, and what is left of this ID's allowance.
    [HttpPost("senior-pwd-quote")]
    [ProducesResponseType(typeof(SeniorPwdQuoteDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> QuoteSeniorPwd([FromBody] SeniorPwdQuoteRequestDto dto)
    {
        if (dto == null) return BadRequest("Quote data is required.");
        var user = HttpContext.GetCurrentUser();
        dto.LocationId ??= user?.LocationId;
        if (PosRoleAuthorization.RequireLocationAccess(HttpContext, dto.LocationId) is { } denied) return denied;
        try
        {
            return Ok(await _orderEntryService.QuoteSeniorPwdAsync(dto));
        }
        catch (SeniorPwdRuleUnavailableException ex)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // ── POS-007: Walk-in order confirm ──

    // PUT api-pos/order-entry/orders/{orderId}/confirm
    [HttpPut("orders/{orderId:int}/confirm")]
    [RateLimit(WindowSeconds = 5, MaxRequests = 1, Message = "This order is already being confirmed. Please wait a moment.")]
    [ProducesResponseType(typeof(OrderResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ConfirmOrder(int orderId, [FromBody] ConfirmOrderDto dto)
    {
        if (dto == null) return BadRequest("Confirmation data is required.");
        try
        {
            var order = await _orderEntryService.ConfirmOrderAsync(orderId, dto);
            if (order == null) return NotFound($"Order with ID {orderId} not found.");
            return Ok(order);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // ── POS-008: Institutional orders ──

    // POST api-pos/order-entry/orders/institutional
    [HttpPost("orders/institutional")]
    [RateLimit(WindowSeconds = 5, MaxRequests = 1, Message = "Order is already being processed. Please wait a few seconds before submitting again.")]
    [ProducesResponseType(typeof(OrderResponseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateInstitutionalOrder([FromBody] CreateInstitutionalOrderDto dto)
    {
        if (dto == null) return BadRequest("Order data is required.");
        if (dto.Items == null || dto.Items.Count == 0) return BadRequest("Order must have at least one item.");
        if (string.IsNullOrWhiteSpace(dto.DeliveryAddress)) return BadRequest("Delivery address is required for institutional orders.");
        if (string.IsNullOrWhiteSpace(dto.CustomVariationNotes)) return BadRequest("Notes / customization is required for institutional orders.");
        var user = HttpContext.GetCurrentUser();
        dto.LocationId ??= user?.LocationId;
        if (PosRoleAuthorization.RequireLocationAccess(HttpContext, dto.LocationId) is { } denied) return denied;

        try
        {
            var order = await _orderEntryService.CreateInstitutionalOrderAsync(dto);
            return CreatedAtAction(nameof(GetOrderById), new { orderId = order.OrderId }, order);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // ── EC-008: Ecommerce order submission ──

    // POST api-pos/order-entry/orders/ecommerce
    [HttpPost("orders/ecommerce")]
    [RateLimit(WindowSeconds = 8, MaxRequests = 1, Message = "Your order is already being placed. Please wait a moment — avoid clicking Place Order twice.")]
    [ProducesResponseType(typeof(OrderResponseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateEcommerceOrder([FromBody] CreateEcommerceOrderDto dto)
    {
        if (dto == null) return BadRequest("Order data is required.");
        if (dto.Items == null || dto.Items.Count == 0) return BadRequest("Order must have at least one item.");

        try
        {
            var order = await _orderEntryService.CreateEcommerceOrderAsync(dto);
            return CreatedAtAction(nameof(GetOrderById), new { orderId = order.OrderId }, order);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }


    // GET api-pos/order-entry/orders
    [HttpGet("orders")]
    [ProducesResponseType(typeof(List<OrderResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAllOrders()
    {
        var orders = await _orderEntryService.GetAllOrdersAsync();
        return Ok(orders);
    }

    // GET api-pos/order-entry/orders/{orderId}
    [HttpGet("orders/{orderId:int}")]
    [ProducesResponseType(typeof(OrderResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOrderById(int orderId)
    {
        var order = await _orderEntryService.GetOrderByIdAsync(orderId);
        if (order == null) return NotFound("Order not found.");
        return Ok(order);
    }
}
