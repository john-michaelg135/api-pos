using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Applications.Interfaces;
using Applications.Services;
using Api.Contracts.Analytics;

namespace Api.Controllers;

[ApiController]
[Route("api-pos/analytics")]
public class AnalyticsController : ControllerBase
{
    private readonly IAnalyticsService _analyticsService;

    public AnalyticsController(IAnalyticsService analyticsService)
    {
        _analyticsService = analyticsService;
    }

    // GET api-pos/analytics/sales-report?dateFrom=&dateTo=&locationId=&category=&paymentMethod=&cashierId=
    // The Sales Summary. The cashier filter is for the General Manager and the Owner only.
    [HttpGet("sales-report")]
    [ProducesResponseType(typeof(SalesReportDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public Task<IActionResult> GetSalesReport([FromQuery] AnalyticsFilterDto filter) =>
        Answer(() => _analyticsService.GetSalesReportAsync(filter, HttpContext.RequestAborted));

    // ── Specialized reports (issue #57). Access is enforced in the service for every figure. ──

    // GET api-pos/analytics/reports/options?locationId=
    [HttpGet("reports/options")]
    [ProducesResponseType(typeof(ReportFilterOptionsDto), StatusCodes.Status200OK)]
    public Task<IActionResult> GetReportOptions([FromQuery] int? locationId) =>
        Answer(() => _analyticsService.GetReportFilterOptionsAsync(locationId, HttpContext.RequestAborted));

    // GET api-pos/analytics/reports/daily-sales?date=2026-12-07&locationId=
    [HttpGet("reports/daily-sales")]
    [ProducesResponseType(typeof(DailySalesReportDto), StatusCodes.Status200OK)]
    public Task<IActionResult> GetDailySales([FromQuery] DateOnly? date, [FromQuery] int? locationId) =>
        Answer(() => _analyticsService.GetDailySalesAsync(date, locationId, HttpContext.RequestAborted));

    // GET api-pos/analytics/reports/product-performance?dateFrom=&dateTo=&locationId=
    [HttpGet("reports/product-performance")]
    [ProducesResponseType(typeof(ProductPerformanceReportDto), StatusCodes.Status200OK)]
    public Task<IActionResult> GetProductPerformance([FromQuery] AnalyticsFilterDto filter) =>
        Answer(() => _analyticsService.GetProductPerformanceAsync(Scope(filter), HttpContext.RequestAborted));

    // GET api-pos/analytics/reports/inventory?dateFrom=&dateTo=&locationId=
    [HttpGet("reports/inventory")]
    [ProducesResponseType(typeof(InventoryReportDto), StatusCodes.Status200OK)]
    public Task<IActionResult> GetInventory([FromQuery] AnalyticsFilterDto filter) =>
        Answer(() => _analyticsService.GetInventoryAsync(Scope(filter), HttpContext.RequestAborted));

    // GET api-pos/analytics/reports/employee-performance?dateFrom=&dateTo=&locationId=
    [HttpGet("reports/employee-performance")]
    [ProducesResponseType(typeof(EmployeePerformanceReportDto), StatusCodes.Status200OK)]
    public Task<IActionResult> GetEmployeePerformance([FromQuery] AnalyticsFilterDto filter) =>
        Answer(() => _analyticsService.GetEmployeePerformanceAsync(Scope(filter), HttpContext.RequestAborted));

    // GET api-pos/analytics/reports/exceptions?dateFrom=&dateTo=&locationId=&eventType=Refund&status=Approved
    [HttpGet("reports/exceptions")]
    [ProducesResponseType(typeof(ExceptionsReportDto), StatusCodes.Status200OK)]
    public Task<IActionResult> GetExceptions([FromQuery] AnalyticsFilterDto filter, [FromQuery] string? eventType, [FromQuery] string? status) =>
        Answer(() => _analyticsService.GetExceptionsAsync(Scope(filter), eventType, status, HttpContext.RequestAborted));

    // GET api-pos/analytics/reports/overview?dateFrom=&dateTo=&locationId=
    [HttpGet("reports/overview")]
    [ProducesResponseType(typeof(RetailOverviewReportDto), StatusCodes.Status200OK)]
    public Task<IActionResult> GetOverview([FromQuery] AnalyticsFilterDto filter) =>
        Answer(() => _analyticsService.GetRetailOverviewAsync(Scope(filter), HttpContext.RequestAborted));

    // The specialized reports take the period and branch only.
    private static AnalyticsFilterDto Scope(AnalyticsFilterDto filter) =>
        new() { DateFrom = filter.DateFrom, DateTo = filter.DateTo, LocationId = filter.LocationId };

    private async Task<IActionResult> Answer<T>(Func<Task<T>> load)
    {
        try
        {
            return Ok(await load());
        }
        catch (ReportAccessException ex)
        {
            return StatusCode(ex.StatusCode, new { message = ex.Message });
        }
    }
}
