using Api.Contracts.Analytics;

namespace Applications.Interfaces;

public interface IAnalyticsService
{
    // Company sales report: summary vs previous period plus breakdowns
    Task<SalesReportDto> GetSalesReportAsync(AnalyticsFilterDto filter);

    // The Sales Report's figures for the owner's dashboard: totals, per branch and channel,
    // top products, and refund requests still pending at `to` (both ends inclusive).
    Task<NetSalesSummaryDto> GetNetSalesSummaryAsync(DateTime from, DateTime to, int? locationId, int topProducts = 5);
}
