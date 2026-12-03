using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Applications.Interfaces;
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

    // GET api-pos/analytics/sales-report?dateFrom=&dateTo=&locationId=
    [HttpGet("sales-report")]
    [ProducesResponseType(typeof(SalesReportDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSalesReport([FromQuery] AnalyticsFilterDto filter)
    {
        var report = await _analyticsService.GetSalesReportAsync(filter);
        return Ok(report);
    }
}
