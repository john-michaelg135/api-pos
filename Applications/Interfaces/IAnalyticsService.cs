using Api.Contracts.Analytics;

namespace Applications.Interfaces;

public interface IAnalyticsService
{
    // POS-021: Aggregated revenue by period (Day/Week/Month)
    Task<List<RevenueSummaryDto>> GetRevenueSummaryAsync(AnalyticsFilterDto filter);

    // POS-022: Sales breakdowns for dynamic filtering
    Task<List<SalesBreakdownDto>> GetSalesByLocationAsync(AnalyticsFilterDto filter);
    Task<List<SalesBreakdownDto>> GetSalesByVariationAsync(AnalyticsFilterDto filter);
    Task<List<SalesBreakdownDto>> GetSalesByChannelAsync(AnalyticsFilterDto filter);

    // Company sales report: summary vs previous period plus breakdowns
    Task<SalesReportDto> GetSalesReportAsync(AnalyticsFilterDto filter);

    // Net sales (accrual) and refunds still owed at `to`, overall and per branch (both ends inclusive).
    Task<NetSalesSummaryDto> GetNetSalesSummaryAsync(DateTime from, DateTime to, int? locationId);
}
