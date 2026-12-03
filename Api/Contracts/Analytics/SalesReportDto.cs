namespace Api.Contracts.Analytics;

/// <summary>
/// Company sales report for a period: a sales summary (gross → discounts → returns → net),
/// the same figures for the previous period of equal length, and breakdowns by branch,
/// channel, payment method, product and day.
/// Sales are recognised on the day the order was placed; returns on the day the refund was approved.
/// Refund requests still waiting for a decision are disclosed (PendingRefunds), not deducted.
/// Reported periods never change.
/// </summary>
public class SalesReportDto
{
    public DateTime? PeriodFrom { get; set; }
    public DateTime? PeriodTo { get; set; }
    public DateTime? PreviousFrom { get; set; }
    public DateTime? PreviousTo { get; set; }
    public DateTime GeneratedAt { get; set; }

    public SalesReportTotalsDto Current { get; set; } = new();
    /// <summary>Null when the report has no start date, so there is no equal-length period to compare.</summary>
    public SalesReportTotalsDto? Previous { get; set; }

    public List<SalesReportLineDto> ByBranch { get; set; } = new();
    public List<SalesReportLineDto> ByChannel { get; set; } = new();
    public List<SalesReportLineDto> ByPaymentMethod { get; set; } = new();
    public List<SalesReportProductDto> ByProduct { get; set; } = new();

    /// <summary>Refund requests waiting for a decision: pending at the start + filed − approved − rejected = pending at the end.</summary>
    public SalesReportPendingRefundsDto PendingRefunds { get; set; } = new();

    /// <summary>System losses by source (recorded, refunded as unsellable, damaged on delivery), then reason.</summary>
    public List<SalesReportLossLineDto> ByLossReason { get; set; } = new();

    /// <summary>"day" when the period spans up to 62 days, otherwise "month".</summary>
    public string TrendGranularity { get; set; } = "day";
    public List<SalesReportLineDto> Trend { get; set; } = new();
}

public class SalesReportTotalsDto
{
    /// <summary>Sales at list price, before discounts.</summary>
    public decimal GrossSales { get; set; }
    /// <summary>Senior Citizen / PWD discounts (20% plus the 12% VAT exemption).</summary>
    public decimal Discounts { get; set; }
    /// <summary>Sales returns: refunds approved in the period.</summary>
    public decimal Returns { get; set; }
    /// <summary>Part of Returns that refunds sales made before the period started (summary totals only).</summary>
    public decimal ReturnsOfEarlierSales { get; set; }
    /// <summary>Misc. sales: forfeited (non-refundable) downpayments on cancelled orders.</summary>
    public decimal MiscSales { get; set; }
    /// <summary>Gross sales − returns − discounts + misc. sales.</summary>
    public decimal NetSales { get; set; }
    public int Transactions { get; set; }
    public int UnitsSold { get; set; }
    /// <summary>Refunds approved in the period (one per request, however many items it covers).</summary>
    public int RefundCount { get; set; }
    /// <summary>Amount charged per transaction (gross less discounts, over transactions).</summary>
    public decimal AverageTransaction { get; set; }

    /// <summary>
    /// Sales value of stock written off as unsellable (system losses recorded by managers), at the
    /// selling price when it was written off. Not a sale or a return, so net sales are unchanged.
    /// </summary>
    public decimal SystemLosses { get; set; }
    public int UnitsLost { get; set; }
    public int LossCount { get; set; }
    /// <summary>Net sales less system losses.</summary>
    public decimal NetAfterLosses { get; set; }
}

public class SalesReportLossLineDto
{
    /// <summary>Recorded by a manager, Refunded as unsellable, or Damaged on delivery.</summary>
    public string Source { get; set; } = string.Empty;
    /// <summary>The reason within the source (Expired, Damaged/Expired (Unsellable), Delivery TR-001...).</summary>
    public string Label { get; set; } = string.Empty;
    public int LossCount { get; set; }
    public int UnitsLost { get; set; }
    public decimal SystemLosses { get; set; }
    /// <summary>Share of the report's system losses, in percent.</summary>
    public decimal Share { get; set; }
}

public class SalesReportLineDto : SalesReportTotalsDto
{
    public string Label { get; set; } = string.Empty;
    /// <summary>Share of the report's net sales, in percent.</summary>
    public decimal Share { get; set; }
}

public class SalesReportProductDto
{
    public string Sku { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public string VariationName { get; set; } = string.Empty;
    public int UnitsSold { get; set; }
    public int UnitsReturned { get; set; }
    public decimal GrossSales { get; set; }
    public decimal Discounts { get; set; }
    public decimal Returns { get; set; }
    public decimal NetSales { get; set; }
    public int UnitsLost { get; set; }
    /// <summary>Sales value of this item's units written off as system losses.</summary>
    public decimal SystemLosses { get; set; }
    /// <summary>Average price actually charged per unit sold.</summary>
    public decimal AverageUnitPrice { get; set; }
    /// <summary>Share of the report's gross sales (sales mix), in percent.</summary>
    public decimal Share { get; set; }
}

/// <summary>
/// Refund requests waiting for a manager's decision, rolled forward over the report period.
/// Disclosed only: a pending request is not deducted from sales until it is approved.
/// </summary>
public class SalesReportPendingRefundsDto
{
    /// <summary>The moment the closing balance is taken at (the end of the period).</summary>
    public DateTime AsOf { get; set; }
    public decimal Opening { get; set; }
    public decimal NewRequests { get; set; }
    public decimal Approved { get; set; }
    public decimal Rejected { get; set; }
    public decimal Closing { get; set; }
    /// <summary>Requests still waiting for a manager at the end of the period, oldest first.</summary>
    public List<SalesReportOpenRefundDto> OpenRequests { get; set; } = new();
}

public class SalesReportOpenRefundDto
{
    public int OrderId { get; set; }
    public string OrderNumber { get; set; } = string.Empty;
    public string Branch { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public DateTime RequestedAt { get; set; }
    public int DaysOpen { get; set; }
    public decimal Amount { get; set; }
}

/// <summary>Net sales and refund requests still pending for the owner's dashboard, on the Sales Report's rules.</summary>
public class NetSalesSummaryDto
{
    public decimal NetSales { get; set; }
    public decimal RefundsPending { get; set; }
    public int RefundsPendingCount { get; set; }
    public Dictionary<int, decimal> NetSalesByLocation { get; set; } = new();
    public Dictionary<int, decimal> RefundsPendingByLocation { get; set; } = new();
}
