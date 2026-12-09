using Api.Contracts.OrderManagement;
using Api.Middlewares;
using Applications.TransactionSummaries;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Api.Controllers;

/// <summary>
/// Provisional Transaction Summaries (issue #98): NOT BIR sales invoices. The same endpoints are reachable
/// from checkout (Sales Processing) and from Order Management, so each page keeps its own Portal Module.
/// Both check the caller's branches; an order elsewhere answers 404 like one that doesn't exist. Nothing
/// here changes a sale or a payment, and every answer is no-store.
/// </summary>
[ApiController]
public class TransactionSummaryController : ControllerBase
{
    private readonly ITransactionSummaryService _summaries;

    public TransactionSummaryController(ITransactionSummaryService summaries) => _summaries = summaries;

    // POST api-pos/order-entry/orders/{orderId}/transaction-summary
    // POST api-pos/order-management/orders/{orderId}/transaction-summary
    // The summary for the sale as recorded now: the latest version if nothing changed, else a new version.
    [HttpPost("api-pos/order-entry/orders/{orderId:int}/transaction-summary")]
    [HttpPost("api-pos/order-management/orders/{orderId:int}/transaction-summary")]
    [ProducesResponseType(typeof(TransactionSummaryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Issue(int orderId)
    {
        if (PosRoleAuthorization.RequireCashierOrManager(HttpContext) is { } denied) return denied;
        Response.Headers.CacheControl = "no-store";
        return Answer(await _summaries.IssueAsync(orderId, HttpContext.RequestAborted));
    }

    // GET api-pos/order-entry/orders/{orderId}/transaction-summary/versions/{version}
    // GET api-pos/order-management/orders/{orderId}/transaction-summary/versions/{version}
    // One earlier version exactly as issued.
    [HttpGet("api-pos/order-entry/orders/{orderId:int}/transaction-summary/versions/{version:int}")]
    [HttpGet("api-pos/order-management/orders/{orderId:int}/transaction-summary/versions/{version:int}")]
    [ProducesResponseType(typeof(TransactionSummaryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetVersion(int orderId, int version)
    {
        if (PosRoleAuthorization.RequireCashierOrManager(HttpContext) is { } denied) return denied;
        Response.Headers.CacheControl = "no-store";
        return Answer(await _summaries.GetVersionAsync(orderId, version, HttpContext.RequestAborted));
    }

    private IActionResult Answer(TransactionSummaryResult result) => result.Outcome switch
    {
        TransactionSummaryOutcome.Ok => Ok(result.Summary),
        TransactionSummaryOutcome.NotFinalized => Conflict(new { message = result.Message }),
        _ => NotFound(new { message = "Transaction summary not found." }),
    };
}
