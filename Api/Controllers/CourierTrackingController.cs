using System.Text;
using Api.Contracts.OrderManagement;
using Api.Middlewares;
using Applications.CourierTracking;
using Microsoft.AspNetCore.Mvc;

namespace Api.Controllers;

/// <summary>Lalamove courier tracking for institutional shipments in Order Management (issue #31).</summary>
[ApiController]
[Route("api-pos/order-management")]
public class CourierTrackingController : ControllerBase
{
    private readonly CourierTrackingService _service;

    public CourierTrackingController(CourierTrackingService service) => _service = service;

    // GET api-pos/order-management/courier-tracking/capability
    // Whether this deployment tracks Lalamove bookings. web-pos shows the manual controls unless "enabled".
    [HttpGet("courier-tracking/capability")]
    [ProducesResponseType(typeof(CourierCapabilityDto), StatusCodes.Status200OK)]
    public IActionResult Capability() => Ok(_service.Capability());

    // GET api-pos/order-management/orders/{orderId}/courier-booking
    // The saved courier status (kept current by webhooks and the reconciler). No Lalamove call, so
    // an open order can poll it. 204 when no booking is linked.
    [HttpGet("orders/{orderId:int}/courier-booking")]
    [ProducesResponseType(typeof(OrderCourierTrackingDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Current(int orderId)
    {
        if (PosRoleAuthorization.RequireCashierOrManager(HttpContext) is { } denied) return denied;
        try
        {
            var (found, tracking) = await _service.CurrentAsync(orderId, HttpContext.RequestAborted);
            if (!found) return NotFound($"Order with ID {orderId} not found.");
            return tracking is null ? NoContent() : Ok(tracking);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // POST api-pos/order-management/orders/{orderId}/courier-booking/preview
    // Looks the booking up in Lalamove so staff can check it before linking. Changes nothing.
    [HttpPost("orders/{orderId:int}/courier-booking/preview")]
    [ProducesResponseType(typeof(CourierBookingPreviewDto), StatusCodes.Status200OK)]
    public Task<IActionResult> Preview(int orderId, [FromBody] LinkCourierBookingDto dto) =>
        Run(() => _service.PreviewAsync(orderId, dto?.BookingId, HttpContext.RequestAborted), orderId);

    // PUT api-pos/order-management/orders/{orderId}/courier-booking
    // Links (or relinks) a verified Lalamove booking to a shipped institutional order.
    [HttpPut("orders/{orderId:int}/courier-booking")]
    [ProducesResponseType(typeof(OrderCourierTrackingDto), StatusCodes.Status200OK)]
    public Task<IActionResult> Link(int orderId, [FromBody] LinkCourierBookingDto dto) =>
        Run(() => _service.LinkAsync(orderId, dto?.BookingId, HttpContext.RequestAborted), orderId);

    // POST api-pos/order-management/orders/{orderId}/courier-booking/refresh
    [HttpPost("orders/{orderId:int}/courier-booking/refresh")]
    [ProducesResponseType(typeof(OrderCourierTrackingDto), StatusCodes.Status200OK)]
    public Task<IActionResult> Refresh(int orderId) =>
        Run(() => _service.RefreshAsync(orderId, HttpContext.RequestAborted), orderId);

    private async Task<IActionResult> Run<T>(Func<Task<T?>> action, int orderId) where T : class
    {
        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        try
        {
            var result = await action();
            return result is null ? NotFound($"Order with ID {orderId} not found.") : Ok(result);
        }
        catch (CourierTrackingException ex)
        {
            return StatusCode(ex.Status, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }
}

/// <summary>
/// Lalamove webhook receiver. Public (Lalamove has no POS session); each body is authenticated by
/// its HMAC signature. While LALAMOVE_INTEGRATION is off it answers 200 and changes nothing.
/// </summary>
[ApiController]
[Route("api-pos/webhooks/lalamove")]
public class LalamoveWebhookController : ControllerBase
{
    private const int MaxBodyBytes = 64 * 1024;

    private readonly CourierTrackingService _service;
    private readonly LalamoveOptions _options;
    private readonly ILogger<LalamoveWebhookController> _logger;

    public LalamoveWebhookController(CourierTrackingService service, LalamoveOptions options, ILogger<LalamoveWebhookController> logger)
    {
        _service = service;
        _options = options;
        _logger = logger;
    }

    [HttpPost]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<IActionResult> Receive()
    {
        // Off or not set up: acknowledge so Lalamove stops retrying, and do nothing.
        if (!_options.Enabled) return Ok(new { received = true, applied = false });

        string body;
        using (var reader = new StreamReader(Request.Body, Encoding.UTF8))
            body = await reader.ReadToEndAsync(HttpContext.RequestAborted);
        if (body.Length > MaxBodyBytes) return StatusCode(StatusCodes.Status413PayloadTooLarge);

        var (check, ev, reason) = LalamoveWebhook.Read(body, _options);
        switch (check)
        {
            case LalamoveWebhookCheck.Ping:
                return Ok(new { received = true });
            case LalamoveWebhookCheck.Rejected:
                // Only the category: never the body, signature or share link.
                _logger.LogWarning("Rejected a Lalamove webhook ({Reason}).", reason);
                return Unauthorized();
        }

        var result = await _service.HandleWebhookAsync(ev!, HttpContext.RequestAborted);
        _logger.LogInformation("Lalamove event {EventId} ({EventType}) for booking {BookingId}: {Result}.",
            ev!.EventId, ev.EventType, ev.ProviderOrderId, result);
        return Ok(new { received = true, applied = result == CourierTrackingService.WebhookResult.Applied });
    }
}
