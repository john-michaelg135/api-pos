namespace Api.Contracts.Analytics;

public class AnalyticsFilterDto
{
    public DateTime? DateFrom { get; set; }
    public DateTime? DateTo { get; set; }
    public int? LocationId { get; set; }
}
