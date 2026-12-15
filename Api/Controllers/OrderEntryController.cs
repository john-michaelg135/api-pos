using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Applications.Interfaces;
using Api.Contracts.OrderEntry;
using Api.Contracts.SeniorPwd;
using Applications.SeniorPwd;
using Api.Middlewares;
using Api.Contracts.OrderManagement;
using Applications.GcashPayments;
using Applications.ProofFiles;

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
    // GET api-pos/order-entry/institutional-minimum: the minimum the server checks institutional orders against
    // (web-pos#164: set on Manage → Settings → Orders), so the cart shows the same boundary.
    [HttpGet("institutional-minimum")]
    public IActionResult InstitutionalMinimum() =>
        Ok(new { minimumKg = Applications.Services.InstitutionalMinimumWeight.Kg, unit = "kg" });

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
        catch (GcashEvidenceException ex)
        {
            return StatusCode(ex.Status, new { message = ex.Message, field = ex.Field });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // ── Issue #28: GCash wallet check — reference availability and receipt upload ──

    // GET api-pos/order-entry/gcash-references/availability?reference=0012345678901
    // Early feedback only: the save checks again, and the unique index decides concurrent saves.
    [HttpGet("gcash-references/availability")]
    [RateLimit(WindowSeconds = 10, MaxRequests = 20, Message = "Too many reference checks. Wait a moment and try again.")]
    [ProducesResponseType(typeof(GcashReferenceAvailabilityDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CheckGcashReference([FromQuery] string? reference, [FromServices] IGcashEvidenceService gcash)
    {
        if (PosRoleAuthorization.RequireCashierOrManager(HttpContext) is { } denied) return denied;
        Response.Headers.CacheControl = "no-store";
        var canonical = GcashReference.Normalize(reference);
        if (GcashReference.Problem(canonical) is { } problem)
            return BadRequest(new { message = problem, field = "reference" });
        return Ok(new GcashReferenceAvailabilityDto
        {
            Reference = canonical!,
            Available = await gcash.IsReferenceAvailableAsync(canonical!, HttpContext.RequestAborted),
        });
    }

    // Checkout receipt, before the sale exists: bound to the register's clientRequestId (attemptId).
    // 1. POST .../gcash-receipt-uploads          → signed upload address + pending reference
    // 2. Browser PUTs the JPEG straight to the signed address
    // 3. POST .../gcash-receipt-uploads/confirm  → ready reference, sent as gcashReceiptReference with the sale
    [HttpPost("gcash-receipt-uploads")]
    [RateLimit(WindowSeconds = 10, MaxRequests = 5, Message = "Too many photo uploads. Wait a moment and try again.")]
    [ProducesResponseType(typeof(ProofUploadStartedDto), StatusCodes.Status201Created)]
    public Task<IActionResult> StartGcashReceiptUpload([FromBody] ProofUploadRequestDto dto, [FromServices] IProofUploadService uploads) =>
        ReceiptUploadAsync(async () => StatusCode(StatusCodes.Status201Created,
            await uploads.StartAsync(0, ProofKinds.GcashReceipt, dto ?? new ProofUploadRequestDto(), HttpContext.RequestAborted, dto?.AttemptId)));

    [HttpPost("gcash-receipt-uploads/confirm")]
    [RateLimit(WindowSeconds = 10, MaxRequests = 5, Message = "Too many photo confirmations. Wait a moment and try again.")]
    [ProducesResponseType(typeof(ProofUploadReadyDto), StatusCodes.Status200OK)]
    public Task<IActionResult> ConfirmGcashReceiptUpload([FromBody] ProofUploadConfirmDto dto, [FromServices] IProofUploadService uploads) =>
        ReceiptUploadAsync(async () => Ok(await uploads.ConfirmAsync(0, ProofKinds.GcashReceipt, dto?.PendingReference, HttpContext.RequestAborted, dto?.AttemptId)));

    private async Task<IActionResult> ReceiptUploadAsync(Func<Task<IActionResult>> run)
    {
        Response.Headers.CacheControl = "no-store";
        try
        {
            return await run();
        }
        catch (ProofUploadException ex)
        {
            return StatusCode(ex.Status, new { message = ex.Message, cleanupFailed = ex.CleanupFailed });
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
        catch (GcashEvidenceException ex)
        {
            return StatusCode(ex.Status, new { message = ex.Message, field = ex.Field });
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
