namespace Api.Contracts.Dashboard;

/// <summary>
/// Everything the owner's dashboard shows, in one response, in Philippine time.
/// Sales figures (net sales, other income, transactions, average sale value, units sold, stock
/// losses, best sellers, per branch and channel) come from the Sales Report's rules, so the two agree.
/// Collections is money received: successful payments minus approved refunds, never "sales".
/// </summary>
public class OwnerDashboardDto
{
    public DateOnly DateFrom { get; set; }
    public DateOnly DateTo { get; set; }
    /// <summary>The matching earlier period (see ComparisonPeriod); null for "all dates", which has nothing to compare to.</summary>
    public DateOnly? PreviousDateFrom { get; set; }
    /// <summary>The last date the figures are compared through: for a period still in progress, the
    /// matching day of the earlier period (Dec 1–31 on Dec 4 compares with Nov 1–4), else its end.</summary>
    public DateOnly? PreviousDateTo { get; set; }
    /// <summary>The whole earlier period, which the trend chart draws (Nov 30 for Dec 1–31).</summary>
    public DateOnly? PreviousPeriodTo { get; set; }
    /// <summary>The period runs past now: its figures are so far, compared with the same moment earlier.</summary>
    public bool IsInProgress { get; set; }
    public string Granularity { get; set; } = "day";      // trend points: hour | day | month
    public int? LocationId { get; set; }
    public DateTime GeneratedAt { get; set; }

    /// <summary>Gross sales − discounts − returns, as in the Sales Report.</summary>
    public DashboardKpiDto NetSales { get; set; } = new();
    public decimal GrossSales { get; set; }
    public decimal Discounts { get; set; }
    public decimal Returns { get; set; }
    /// <summary>Other income, not sales: forfeited downpayments on cancelled orders plus change customers let the store keep.</summary>
    public DashboardKpiDto OtherIncome { get; set; } = new();
    public decimal ForfeitedDeposits { get; set; }
    public decimal KeptChange { get; set; }
    /// <summary>Successful payments (including downpayments) and kept change, minus approved refunds, on payment and approval dates.</summary>
    public DashboardKpiDto Collections { get; set; } = new();
    /// <summary>The parts of this period's collections: payments + kept change − refunds = collections.</summary>
    public DashboardCollectionsBreakdownDto CollectionsBreakdown { get; set; } = new();
    /// <summary>Refund requests still waiting for a manager at the end of the period. Never deducted from sales.</summary>
    public DashboardRefundsPendingDto RefundsPending { get; set; } = new();
    public DashboardKpiDto Transactions { get; set; } = new();
    /// <summary>Gross sales less discounts, over transactions.</summary>
    public DashboardKpiDto AverageSaleValue { get; set; } = new();
    public DashboardKpiDto UnitsSold { get; set; } = new();
    /// <summary>Stock losses at selling price: a disclosure, never deducted from net sales.</summary>
    public DashboardKpiDto StockLosses { get; set; } = new();
    public int UnitsLost { get; set; }

    /// <summary>Collections over the period.</summary>
    public List<DashboardTrendPointDto> Trend { get; set; } = new();
    public List<DashboardBranchSalesDto> SalesByBranch { get; set; } = new();
    public List<DashboardTopProductDto> TopProducts { get; set; } = new();
    public List<DashboardChannelSalesDto> SalesByChannel { get; set; } = new();
    public List<DashboardBranchTodayDto> BranchesToday { get; set; } = new();
}

public class DashboardKpiDto
{
    public decimal Current { get; set; }
    public decimal Previous { get; set; }
}

public class DashboardCollectionsBreakdownDto
{
    public decimal Payments { get; set; }
    public decimal KeptChange { get; set; }
    /// <summary>Approved refunds, as a positive amount taken off.</summary>
    public decimal Refunds { get; set; }
}

public class DashboardRefundsPendingDto
{
    public decimal Amount { get; set; }
    public int Count { get; set; }
    public DateTime AsOf { get; set; }
}

public class DashboardTrendPointDto
{
    public string Label { get; set; } = string.Empty;    // "9 AM", "Oct 26" or "Oct", by granularity
    /// <summary>The matching slot of the comparison period ("Nov 26"); null with nothing to compare.</summary>
    public string? PreviousLabel { get; set; }
    public decimal Collections { get; set; }
    public decimal PreviousCollections { get; set; }
    public bool IsFuture { get; set; }                   // later today / later this period — not yet happened
}

public class DashboardBranchSalesDto
{
    public int LocationId { get; set; }
    public string Name { get; set; } = string.Empty;
    /// <summary>Net sales, as in the Sales Report.</summary>
    public decimal NetSales { get; set; }
    public decimal OtherIncome { get; set; }
    /// <summary>Money collected (payments minus approved refunds).</summary>
    public decimal Collections { get; set; }
    /// <summary>Refunds requested but not yet approved or rejected (not deducted from net sales).</summary>
    public decimal RefundsPending { get; set; }
    public int Transactions { get; set; }
}

public class DashboardTopProductDto
{
    public string ProductName { get; set; } = string.Empty;
    public string VariationName { get; set; } = string.Empty;
    public int UnitsSold { get; set; }
    public decimal NetSales { get; set; }
}

public class DashboardChannelSalesDto
{
    public string Channel { get; set; } = string.Empty;  // Store/Walk-in | Bazaar | Institutional | Online
    public decimal NetSales { get; set; }
    public decimal OtherIncome { get; set; }
    public decimal Collections { get; set; }
    public int Transactions { get; set; }
}

public class DashboardBranchTodayDto
{
    public int LocationId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string ShiftStatus { get; set; } = "Not opened"; // Not opened | Open | Closed
    /// <summary>Money collected today so far.</summary>
    public decimal CollectionsToday { get; set; }
    /// <summary>Counted minus expected cash across today's closed shifts; null until a shift is closed.</summary>
    public decimal? CashOverShort { get; set; }
}
