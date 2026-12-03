namespace Api.Contracts.Analytics;

/// <summary>
/// Company sales report for a period: a sales summary (gross → discounts → returns → net),
/// the same figures for the previous period of equal length, and breakdowns by branch,
/// channel, payment method, product and day.
/// Accrual basis: sales are recognised on the day the order was placed; returns on the day the
/// refund was requested (owed back as a refund payable until a manager decides); a request
/// rejected later is added back on the day it was rejected. Reported periods never change.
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

    /// <summary>Money owed back to customers: start of period + requests filed − paid out − rejected = end of period.</summary>
    public SalesReportRefundsPayableDto RefundsPayable { get; set; } = new();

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
    /// <summary>Sales returns: refund requests filed in the period (approved, pending or later rejected).</summary>
    public decimal Returns { get; set; }
    /// <summary>Refund requests rejected in the period, added back to sales.</summary>
    public decimal ReturnsReversed { get; set; }
    /// <summary>Misc. sales: forfeited (non-refundable) downpayments on cancelled orders.</summary>
    public decimal MiscSales { get; set; }
    /// <summary>Gross sales − returns + rejected refunds added back − discounts + misc. sales.</summary>
    public decimal NetSales { get; set; }
    public int Transactions { get; set; }
    public int UnitsSold { get; set; }
    /// <summary>Refund requests filed in the period (one per request, however many items it covers).</summary>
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
    public decimal ReturnsReversed { get; set; }
    public decimal NetSales { get; set; }
    public int UnitsLost { get; set; }
    /// <summary>Sales value of this item's units written off as system losses.</summary>
    public decimal SystemLosses { get; set; }
    /// <summary>Average price actually charged per unit sold.</summary>
    public decimal AverageUnitPrice { get; set; }
    /// <summary>Share of the report's gross sales (sales mix), in percent.</summary>
    public decimal Share { get; set; }
}

/// <summary>Refunds payable (money owed back to customers) rolled forward over the report period.</summary>
public class SalesReportRefundsPayableDto
{
    /// <summary>The moment the closing balance is taken at (the end of the period).</summary>
    public DateTime AsOf { get; set; }
    public decimal Opening { get; set; }
    public decimal NewRequests { get; set; }
    public decimal PaidOut { get; set; }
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

/// <summary>Net sales and refunds still owed for the owner's dashboard, on the Sales Report's rules.</summary>
public class NetSalesSummaryDto
{
    public decimal NetSales { get; set; }
    public decimal RefundsOwed { get; set; }
    public int RefundsOwedCount { get; set; }
    public Dictionary<int, decimal> NetSalesByLocation { get; set; } = new();
    public Dictionary<int, decimal> RefundsOwedByLocation { get; set; } = new();
}
