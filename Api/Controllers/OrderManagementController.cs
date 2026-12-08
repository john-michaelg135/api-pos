using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Applications.Interfaces;
using Api.Contracts.OrderManagement;
using Api.Middlewares;
using Applications.RequestProtection;

namespace Api.Controllers;

[ApiController]
[Route("api-pos/order-management")]
public class OrderManagementController : ControllerBase
{
    private readonly IOrderManagementService _orderManagementService;
    private readonly OrderDecisionRunner _decisions;

    public OrderManagementController(IOrderManagementService orderManagementService, OrderDecisionRunner decisions)
    {
        _orderManagementService = orderManagementService;
        _decisions = decisions;
    }

    /// <summary>
    /// Issue #66: the answer to one order decision. A replay (same Idempotency-Key) answers like the first
    /// time, marked Idempotent-Replayed. A decision the order no longer allows answers 409 with the order's
    /// current state, so the other terminal sees what was decided.
    /// </summary>
    private IActionResult Decided(DecisionResult<OrderManagementResponseDto> result, int orderId)
    {
        switch (result.Outcome)
        {
            case DecisionOutcome.Done:
                return Ok(result.Value);
            case DecisionOutcome.Replayed:
                Response.Headers["Idempotent-Replayed"] = "true";
                return Ok(result.Value);
            case DecisionOutcome.Conflict:
                return OrderConflict(result.Message!, result.Value);
            case DecisionOutcome.KeyReused:
                return UnprocessableEntity(new { message = result.Message, field = "operation" });
            default:
                return NotFound($"Order with ID {orderId} not found.");
        }
    }

    private ObjectResult OrderConflict(string message, OrderManagementResponseDto? current) =>
        Conflict(new
        {
            message,
            conflict = true,
            currentStatus = current?.OrderStatus,
            paymentStatus = current?.PaymentStatus,
            order = current,
        });

    // ── POS-013: Online order approval queue ──

    // GET api-pos/order-management/pending-approval
    [HttpGet("pending-approval")]
    [ProducesResponseType(typeof(List<OrderManagementResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPendingApproval()
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        var orders = await _orderManagementService.GetPendingApprovalAsync();
        return Ok(orders);
    }

    // PUT api-pos/order-management/orders/{orderId}/approve
    [HttpPut("orders/{orderId:int}/approve")]
    [RateLimit(Policy = RateLimitPolicies.Transaction, WindowSeconds = 5, MaxRequests = 1, Target = "orderId", HonorsOperationKey = true,
        Message = "This order is already being approved. Please wait a moment.")]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(OrderManagementResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ApproveOrder(int orderId, [FromBody] ApproveOrderDto dto)
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        if (dto == null) return BadRequest("Approval data is required.");
        try
        {
            return Decided(await _decisions.RunAsync(DecisionTarget.Order(orderId), "approve-order", dto,
                () => _orderManagementService.ApproveOrderAsync(orderId, dto),
                () => _orderManagementService.GetOrderAsync(orderId)), orderId);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // PUT api-pos/order-management/orders/{orderId}/reject
    [HttpPut("orders/{orderId:int}/reject")]
    [RateLimit(Policy = RateLimitPolicies.Transaction, WindowSeconds = 5, MaxRequests = 1, Target = "orderId", HonorsOperationKey = true,
        Message = "This order is already being rejected. Please wait a moment.")]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(OrderManagementResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> RejectOrder(int orderId, [FromBody] RejectOrderDto dto)
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        if (dto == null) return BadRequest("Rejection data is required.");
        if (string.IsNullOrWhiteSpace(dto.RejectionRemarks)) return BadRequest("Rejection remarks are required.");
        try
        {
            return Decided(await _decisions.RunAsync(DecisionTarget.Order(orderId), "reject-order", dto,
                () => _orderManagementService.RejectOrderAsync(orderId, dto),
                () => _orderManagementService.GetOrderAsync(orderId)), orderId);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // ── POS-014: Unified order list with filters ──

    // GET api-pos/order-management/orders
    [HttpGet("orders")]
    [ProducesResponseType(typeof(List<OrderManagementResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAllOrders([FromQuery] OrderFilterDto filter)
    {
        var orders = await _orderManagementService.GetAllOrdersAsync(filter);
        return Ok(orders);
    }

    // GET api-pos/order-management/orders/page?Tab=refunds&Status=requested&Channel=walk-in&Search=...&Page=2&PageSize=12
    // Issue #80: one page of the screen and every tab's count. Branch scope, tab, filters and search
    // are applied in the database before the page is cut.
    [HttpGet("orders/page")]
    [ProducesResponseType(typeof(OrderPageResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetOrderPage([FromQuery] OrderPageQueryDto query)
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(await _orderManagementService.GetOrderPageAsync(query ?? new OrderPageQueryDto()));
    }

    // GET api-pos/order-management/orders/{orderId}
    // Issue #80: one order in full, for a notification link to an order on any page. An order outside
    // the caller's branches answers 404, the same as one that doesn't exist.
    [HttpGet("orders/{orderId:int}")]
    [ProducesResponseType(typeof(OrderManagementResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOrder(int orderId)
    {
        Response.Headers.CacheControl = "no-store";
        try
        {
            var order = await _orderManagementService.GetOrderAsync(orderId);
            return order == null ? NotFound($"Order with ID {orderId} not found.") : Ok(order);
        }
        catch (InvalidOperationException)
        {
            return NotFound($"Order with ID {orderId} not found.");
        }
    }

    // ── POS-015: COD delivery confirmation ──

    // PUT api-pos/order-management/orders/{orderId}/confirm-delivery
    [HttpPut("orders/{orderId:int}/confirm-delivery")]
    [RateLimit(Policy = RateLimitPolicies.Transaction, WindowSeconds = 5, MaxRequests = 1, Target = "orderId", HonorsOperationKey = true,
        Message = "This delivery is already being confirmed. Please wait a moment.")]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(OrderManagementResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ConfirmDelivery(int orderId, [FromQuery] int confirmedBy)
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        try
        {
            return Decided(await _decisions.RunAsync(DecisionTarget.Order(orderId), "confirm-delivery", new { confirmedBy },
                () => _orderManagementService.ConfirmDeliveryAsync(orderId, confirmedBy),
                () => _orderManagementService.GetOrderAsync(orderId)), orderId);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // ── Institutional delivery confirmation with proof ──

    // PUT api-pos/order-management/orders/{orderId}/confirm-institutional-delivery
    [HttpPut("orders/{orderId:int}/confirm-institutional-delivery")]
    [RateLimit(Policy = RateLimitPolicies.Transaction, WindowSeconds = 5, MaxRequests = 1, Target = "orderId", HonorsOperationKey = true,
        Message = "This delivery is already being confirmed. Please wait a moment.")]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(OrderManagementResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ConfirmInstitutionalDelivery(int orderId, [FromBody] ConfirmInstitutionalDeliveryDto dto)
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        if (dto == null) return BadRequest("Delivery details are required.");
        if (string.IsNullOrWhiteSpace(dto.ReceivedBy)) return BadRequest("Received by is required.");
        try
        {
            return Decided(await _decisions.RunAsync(DecisionTarget.Order(orderId), "confirm-institutional-delivery", dto,
                () => _orderManagementService.ConfirmInstitutionalDeliveryAsync(orderId, dto),
                () => _orderManagementService.GetOrderAsync(orderId)), orderId);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // GET api-pos/order-management/orders/{orderId}/delivery-proof
    // A stored File answers with a fresh five-minute signed address; call again when it expires.
    [HttpGet("orders/{orderId:int}/delivery-proof")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> GetDeliveryProof(int orderId) =>
        ProofImageAsync(() => _orderManagementService.GetDeliveryProofImageAsync(orderId), "No proof photo for this order.");

    // ── Proof photo uploads (shared file-storage service) ──
    // 1. POST .../proof-uploads/{kind}         → signed upload address + pending reference
    // 2. Browser PUTs the JPEG straight to the signed address (no credentials)
    // 3. POST .../proof-uploads/{kind}/confirm → ready reference, sent as proofReference with the save

    // POST api-pos/order-management/orders/{orderId}/proof-uploads/{kind}   (kind: delivery | refund | gcash-receipt)
    [HttpPost("orders/{orderId:int}/proof-uploads/{kind}")]
    [RateLimit(WindowSeconds = 10, MaxRequests = 5, Message = "Too many photo uploads. Wait a moment and try again.")]
    [ProducesResponseType(typeof(ProofUploadStartedDto), StatusCodes.Status201Created)]
    public Task<IActionResult> StartProofUpload(int orderId, string kind, [FromBody] ProofUploadRequestDto dto,
        [FromServices] Applications.ProofFiles.IProofUploadService uploads) =>
        ProofUploadAsync(async () => StatusCode(StatusCodes.Status201Created,
            await uploads.StartAsync(orderId, kind, dto ?? new ProofUploadRequestDto(), HttpContext.RequestAborted, dto?.AttemptId)));

    // POST api-pos/order-management/orders/{orderId}/proof-uploads/{kind}/confirm
    [HttpPost("orders/{orderId:int}/proof-uploads/{kind}/confirm")]
    [RateLimit(WindowSeconds = 10, MaxRequests = 5, Message = "Too many photo confirmations. Wait a moment and try again.")]
    [ProducesResponseType(typeof(ProofUploadReadyDto), StatusCodes.Status200OK)]
    public Task<IActionResult> ConfirmProofUpload(int orderId, string kind, [FromBody] ProofUploadConfirmDto dto,
        [FromServices] Applications.ProofFiles.IProofUploadService uploads) =>
        ProofUploadAsync(async () => Ok(await uploads.ConfirmAsync(orderId, kind, dto?.PendingReference, HttpContext.RequestAborted, dto?.AttemptId)));

    private async Task<IActionResult> ProofUploadAsync(Func<Task<IActionResult>> run)
    {
        Response.Headers.CacheControl = "no-store";
        try
        {
            return await run();
        }
        catch (Applications.ProofFiles.ProofUploadException ex)
        {
            return StatusCode(ex.Status, new { message = ex.Message, cleanupFailed = ex.CleanupFailed });
        }
    }

    private async Task<IActionResult> ProofImageAsync(Func<Task<ProofImageResult?>> load, string missing)
    {
        // Signed addresses and photos must not be cached by the browser or a proxy.
        Response.Headers.CacheControl = "no-store";
        try
        {
            var image = await load();
            if (image == null) return NotFound(missing);
            return Ok(new { proofImage = image.ProofImage, source = image.Source, pending = image.Pending });
        }
        catch (ProofImageUnavailableException ex)
        {
            return StatusCode(ex.Status, new { message = ex.Message, temporary = ex.Status == StatusCodes.Status503ServiceUnavailable });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // PUT api-pos/order-management/orders/{orderId}/status
    [HttpPut("orders/{orderId:int}/status")]
    [RateLimit(Policy = RateLimitPolicies.Transaction, WindowSeconds = 5, MaxRequests = 1, Target = "orderId", HonorsOperationKey = true,
        Message = "This order is already being updated. Please wait a moment.")]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(OrderManagementResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> UpdateOrderStatus(int orderId, [FromBody] UpdateOrderStatusDto dto)
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        if (dto == null) return BadRequest("Status data is required.");
        try
        {
            return Decided(await _decisions.RunAsync(DecisionTarget.Order(orderId), "update-status", dto,
                () => _orderManagementService.UpdateOrderStatusAsync(orderId, dto),
                () => _orderManagementService.GetOrderAsync(orderId)), orderId);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // ── Institutional GCash downpayment: confirm remaining balance ──

    // PUT api-pos/order-management/orders/{orderId}/complete-payment
    // Body: { gcashReference, gcashReceiptReference, attemptId } (issue #28). A conflict names the input
    // to fix ({ message, field }); the order and its balance are left untouched.
    [HttpPut("orders/{orderId:int}/complete-payment")]
    [RateLimit(Policy = RateLimitPolicies.Transaction, WindowSeconds = 5, MaxRequests = 1, Target = "orderId", HonorsOperationKey = true,
        Message = "This payment is already being recorded. Please wait a moment.")]
    [ProducesResponseType(typeof(OrderManagementResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CompletePayment(int orderId, [FromBody] CompletePaymentDto? dto, [FromQuery] int confirmedBy = 1)
    {
        if (PosRoleAuthorization.RequireCashierOrManager(HttpContext) is { } denied) return denied;
        try
        {
            var order = await _orderManagementService.CompletePaymentAsync(orderId, confirmedBy, dto);
            if (order == null) return NotFound($"Order with ID {orderId} not found.");
            return Ok(order);
        }
        catch (Applications.GcashPayments.GcashEvidenceException ex)
        {
            return StatusCode(ex.Status, new { message = ex.Message, field = ex.Field });
        }
        catch (OrderStateConflictException ex)
        {
            return OrderConflict(ex.Message, await _orderManagementService.GetOrderAsync(orderId));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // GET api-pos/order-management/orders/{orderId}/complete-payment/{attemptId}
    // Issue #66: after a lost Complete Payment response, what that attempt did. Not throttled, so a terminal
    // can check during the cooldown.
    [HttpGet("orders/{orderId:int}/complete-payment/{attemptId}")]
    [ProducesResponseType(typeof(PaymentAttemptStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPaymentAttempt(int orderId, string attemptId)
    {
        if (PosRoleAuthorization.RequireCashierOrManager(HttpContext) is { } denied) return denied;
        if (string.IsNullOrWhiteSpace(attemptId) || attemptId.Length > 100) return BadRequest("Attempt id is required.");
        Response.Headers.CacheControl = "no-store";
        try
        {
            var status = await _orderManagementService.GetPaymentAttemptAsync(orderId, attemptId);
            if (status == null) return NotFound($"Order with ID {orderId} not found.");
            return Ok(status);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // GET api-pos/order-management/orders/{orderId}/gcash-receipts/{evidenceId}
    // Private receipt of one GCash transfer: a fresh five-minute signed address each call.
    [HttpGet("orders/{orderId:int}/gcash-receipts/{evidenceId:int}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> GetGcashReceipt(int orderId, int evidenceId) =>
        ProofImageAsync(() => _orderManagementService.GetGcashReceiptImageAsync(orderId, evidenceId), "No GCash receipt for this payment.");

    // ── EC-012: Order tracking for progress bar ──

    // GET api-pos/order-management/orders/{orderId}/tracking
    [HttpGet("orders/{orderId:int}/tracking")]
    [ProducesResponseType(typeof(OrderTrackingDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOrderTracking(int orderId)
    {
        var tracking = await _orderManagementService.GetOrderTrackingAsync(orderId);
        if (tracking == null) return NotFound($"Order with ID {orderId} not found.");
        return Ok(tracking);
    }

    // ── POS-016 & 017: Refunds ──

    // PUT api-pos/order-management/orders/{orderId}/request-refund
    [HttpPut("orders/{orderId:int}/request-refund")]
    [RateLimit(Policy = RateLimitPolicies.Transaction, WindowSeconds = 5, MaxRequests = 1, Target = "orderId", HonorsOperationKey = true,
        Message = "This refund request is already being sent. Please wait a moment.")]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(OrderManagementResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> RequestRefund(int orderId, [FromBody] RequestRefundDto dto)
    {
        if (PosRoleAuthorization.RequireCashierOrManager(HttpContext) is { } denied) return denied;
        if (dto == null || string.IsNullOrWhiteSpace(dto.Reason)) return BadRequest("Refund reason is required.");
        try
        {
            return Decided(await _decisions.RunAsync(DecisionTarget.Order(orderId), "request-refund", dto,
                () => _orderManagementService.RequestRefundAsync(orderId, dto.Reason, dto.ProofImage, dto.Items, dto.ProofReference),
                () => _orderManagementService.GetOrderAsync(orderId)), orderId);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // GET api-pos/order-management/orders/{orderId}/refund-proof
    [HttpGet("orders/{orderId:int}/refund-proof")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> GetRefundProof(int orderId) =>
        ProofImageAsync(() => _orderManagementService.GetRefundProofImageAsync(orderId), "No refund photo for this order.");

    // PUT api-pos/order-management/orders/{orderId}/approve-refund
    [HttpPut("orders/{orderId:int}/approve-refund")]
    [RateLimit(Policy = RateLimitPolicies.Transaction, WindowSeconds = 5, MaxRequests = 1, Target = "orderId", HonorsOperationKey = true,
        Message = "This refund is already being approved. Please wait a moment.")]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(OrderManagementResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ApproveRefund(int orderId, [FromBody] ApproveOrderDto dto)
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        if (dto == null) return BadRequest("Approval data is required.");
        if (string.IsNullOrWhiteSpace(dto.PinCode)) return BadRequest("Manager PIN is required.");
        try
        {
            return Decided(await _decisions.RunAsync(DecisionTarget.Order(orderId), "approve-refund", dto,
                () => _orderManagementService.ApproveRefundAsync(orderId, dto.ApprovedBy, dto.PinCode),
                () => _orderManagementService.GetOrderAsync(orderId),
                () => _orderManagementService.VerifyManagerPinAsync(dto.PinCode)), orderId);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // PUT api-pos/order-management/orders/{orderId}/reject-refund
    [HttpPut("orders/{orderId:int}/reject-refund")]
    [RateLimit(Policy = RateLimitPolicies.Transaction, WindowSeconds = 5, MaxRequests = 1, Target = "orderId", HonorsOperationKey = true,
        Message = "This refund is already being rejected. Please wait a moment.")]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(OrderManagementResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> RejectRefund(int orderId, [FromBody] RejectOrderDto dto)
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        if (dto == null) return BadRequest("Rejection data is required.");
        if (string.IsNullOrWhiteSpace(dto.RejectionRemarks)) return BadRequest("Rejection remarks are required.");
        if (string.IsNullOrWhiteSpace(dto.PinCode)) return BadRequest("Manager PIN is required.");
        try
        {
            return Decided(await _decisions.RunAsync(DecisionTarget.Order(orderId), "reject-refund", dto,
                () => _orderManagementService.RejectRefundAsync(orderId, dto.RejectedBy, dto.RejectionRemarks, dto.PinCode),
                () => _orderManagementService.GetOrderAsync(orderId),
                () => _orderManagementService.VerifyManagerPinAsync(dto.PinCode)), orderId);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // ── POS-xxx: Voids ──

    // PUT api-pos/order-management/orders/{orderId}/request-void
    [HttpPut("orders/{orderId:int}/request-void")]
    [RateLimit(Policy = RateLimitPolicies.Transaction, WindowSeconds = 5, MaxRequests = 1, Target = "orderId", HonorsOperationKey = true,
        Message = "This void request is already being sent. Please wait a moment.")]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(OrderManagementResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> RequestVoid(int orderId, [FromBody] RequestRefundDto dto)
    {
        if (PosRoleAuthorization.RequireCashierOrManager(HttpContext) is { } denied) return denied;
        if (dto == null || string.IsNullOrWhiteSpace(dto.Reason)) return BadRequest("Void reason is required.");
        try
        {
            return Decided(await _decisions.RunAsync(DecisionTarget.Order(orderId), "request-void", dto,
                () => _orderManagementService.RequestVoidAsync(orderId, dto.Reason),
                () => _orderManagementService.GetOrderAsync(orderId)), orderId);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // PUT api-pos/order-management/orders/{orderId}/approve-void
    [HttpPut("orders/{orderId:int}/approve-void")]
    [RateLimit(Policy = RateLimitPolicies.Transaction, WindowSeconds = 5, MaxRequests = 1, Target = "orderId", HonorsOperationKey = true,
        Message = "This void is already being approved. Please wait a moment.")]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(OrderManagementResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ApproveVoid(int orderId, [FromBody] ApproveOrderDto dto)
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        if (dto == null) return BadRequest("Approval data is required.");
        try
        {
            return Decided(await _decisions.RunAsync(DecisionTarget.Order(orderId), "approve-void", dto,
                () => _orderManagementService.ApproveVoidAsync(orderId, dto.ApprovedBy, dto.PinCode),
                () => _orderManagementService.GetOrderAsync(orderId),
                () => _orderManagementService.VerifyManagerPinAsync(dto.PinCode)), orderId);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // PUT api-pos/order-management/orders/{orderId}/reject-void
    [HttpPut("orders/{orderId:int}/reject-void")]
    [RateLimit(Policy = RateLimitPolicies.Transaction, WindowSeconds = 5, MaxRequests = 1, Target = "orderId", HonorsOperationKey = true,
        Message = "This void is already being rejected. Please wait a moment.")]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(OrderManagementResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> RejectVoid(int orderId, [FromBody] RejectOrderDto dto)
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        if (dto == null) return BadRequest("Rejection data is required.");
        if (string.IsNullOrWhiteSpace(dto.RejectionRemarks)) return BadRequest("Rejection remarks are required.");
        if (string.IsNullOrWhiteSpace(dto.PinCode)) return BadRequest("Manager PIN is required.");
        try
        {
            return Decided(await _decisions.RunAsync(DecisionTarget.Order(orderId), "reject-void", dto,
                () => _orderManagementService.RejectVoidAsync(orderId, dto.RejectedBy, dto.RejectionRemarks, dto.PinCode),
                () => _orderManagementService.GetOrderAsync(orderId),
                () => _orderManagementService.VerifyManagerPinAsync(dto.PinCode)), orderId);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }
}
