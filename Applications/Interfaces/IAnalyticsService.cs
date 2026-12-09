using Api.Contracts.Analytics;

namespace Applications.Interfaces;

public interface IAnalyticsService
{
    // Company sales report: summary vs previous period plus breakdowns
    Task<SalesReportDto> GetSalesReportAsync(AnalyticsFilterDto filter, CancellationToken cancellationToken = default);

    // The Sales Report's figures for the owner's dashboard: totals, per branch and channel,
    // top products, and refund requests still pending at `to` (both ends inclusive).
    Task<NetSalesSummaryDto> GetNetSalesSummaryAsync(DateTime from, DateTime to, int? locationId, int topProducts = 5);

    // Specialized reports (issue #57). Each checks the viewer's access and throws ReportAccessException.
    Task<DailySalesReportDto> GetDailySalesAsync(DateOnly? date, int? locationId, CancellationToken cancellationToken = default);
    Task<ProductPerformanceReportDto> GetProductPerformanceAsync(AnalyticsFilterDto filter, CancellationToken cancellationToken = default);
    Task<InventoryReportDto> GetInventoryAsync(AnalyticsFilterDto filter, CancellationToken cancellationToken = default);
    Task<EmployeePerformanceReportDto> GetEmployeePerformanceAsync(AnalyticsFilterDto filter, CancellationToken cancellationToken = default);
    Task<ExceptionsReportDto> GetExceptionsAsync(AnalyticsFilterDto filter, string? eventType, string? status, CancellationToken cancellationToken = default);
    Task<RetailOverviewReportDto> GetRetailOverviewAsync(AnalyticsFilterDto filter, CancellationToken cancellationToken = default);
    Task<ReportFilterOptionsDto> GetReportFilterOptionsAsync(int? locationId, CancellationToken cancellationToken = default);
}
