namespace Api.Contracts.Analytics;

// The specialized reports beside the Sales Summary (issue #57). Every figure follows the Sales Summary's
// rules: a sale counts when it was completed, a return when its refund was approved, pending refunds and
// stock losses are disclosed and never deducted. A measure the POS doesn't record is null with a reason in
// Scope.Limitations, never a zero: zero is kept for a measured zero.

/// <summary>What a report covers: its branch scope, period (or stock snapshot time) and units.</summary>
public class ReportScopeDto
{
    public string Report { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public DateTime? PeriodFrom { get; set; }
    public DateTime? PeriodTo { get; set; }
    /// <summary>Daily Sales: the Philippine business day (yyyy-MM-dd).</summary>
    public string? BusinessDate { get; set; }
    /// <summary>When live balances (stock on hand) were read.</summary>
    public DateTime? SnapshotAt { get; set; }
    public DateTime GeneratedAt { get; set; }
    /// <summary>Null when the report covers every branch the viewer may see.</summary>
    public int? LocationId { get; set; }
    public string BranchLabel { get; set; } = "All branches";
    public string Units { get; set; } = "Amounts in Philippine pesos (₱), quantities in units.";
    /// <summary>The date each figure is filtered by, when it isn't obvious.</summary>
    public string? DateBasis { get; set; }
    /// <summary>Measures the POS doesn't record (or can't reconstruct), and why they show as unavailable.</summary>
    public List<string> Limitations { get; set; } = new();

    /// <summary>
    /// Identifies these figures for this scope (not when they were read). A signed submission quotes the
    /// fingerprint of the report the signer reviewed; if the figures have changed since, it is refused.
    /// </summary>
    public string Fingerprint { get; set; } = string.Empty;
}

// ── Daily Sales ─────────────────────────────────────────────

public class DailySalesReportDto
{
    public ReportScopeDto Scope { get; set; } = new();
    public SalesReportTotalsDto Totals { get; set; } = new();
    public List<SalesReportLineDto> ByCategory { get; set; } = new();
    /// <summary>The five best-selling products by units.</summary>
    public List<SalesReportProductDto> TopProducts { get; set; } = new();
    /// <summary>Sales by the payment method the POS recorded on each order.</summary>
    public List<SalesReportLineDto> ByTender { get; set; } = new();
    /// <summary>Null when the viewer has no drawer (Money Audit) access.</summary>
    public DrawerSectionDto? Drawer { get; set; }
    public StaffActivityDto Staff { get; set; } = new();
}

public class DrawerSectionDto
{
    public List<DrawerShiftDto> Shifts { get; set; } = new();
    /// <summary>Sum of counted shifts' variances (counted − expected); null when no shift has been counted.</summary>
    public decimal? TotalVariance { get; set; }
    public int AwaitingCount { get; set; }
}

public class DrawerShiftDto
{
    public int EntryId { get; set; }
    public int LocationId { get; set; }
    public string Branch { get; set; } = string.Empty;
    public string BusinessDate { get; set; } = string.Empty;
    public string OpenedBy { get; set; } = string.Empty;
    public DateTime OpenedAt { get; set; }
    public decimal OpeningCash { get; set; }
    /// <summary>Cash customers handed over for cash sales.</summary>
    public decimal CashTendered { get; set; }
    public decimal ChangeGiven { get; set; }
    /// <summary>Change customers let the store keep: stays in the drawer.</summary>
    public decimal KeptChange { get; set; }
    public decimal CashSales { get; set; }
    /// <summary>Refunds of cash-paid orders, handed back from the drawer.</summary>
    public decimal CashRefunds { get; set; }
    /// <summary>GCash and other wallet receipts: not drawer cash, shown so the two don't get mixed up.</summary>
    public decimal NonCashReceipts { get; set; }
    /// <summary>Opening cash + cash tendered − change given − cash refunds.</summary>
    public decimal ExpectedCash { get; set; }
    /// <summary>Null until a cashier counts the drawer.</summary>
    public decimal? CountedCash { get; set; }
    /// <summary>Counted − expected: negative is short, positive is over. Null while awaiting a count.</summary>
    public decimal? Variance { get; set; }
    /// <summary>"Counted", "Awaiting count" (shift open) or "Awaiting count" with AutoClosed (closed by the system, never counted).</summary>
    public string Status { get; set; } = string.Empty;
    public bool AutoClosed { get; set; }
    public string? CountedBy { get; set; }
    public DateTime? CountedAt { get; set; }
    /// <summary>Close notes, when recorded. The POS doesn't record notes on a drawer count yet.</summary>
    public string? CloseNotes { get; set; }
}

/// <summary>
/// Staff activity at the viewer's level of detail: Managers get the summary only; the General Manager
/// and the Owner also get each employee's figures.
/// </summary>
public class StaffActivityDto
{
    /// <summary>"summary" or "employee".</summary>
    public string Detail { get; set; } = "summary";
    public int StaffWithSales { get; set; }
    public int Transactions { get; set; }
    /// <summary>Only at "employee" detail.</summary>
    public List<EmployeePerformanceRowDto>? Employees { get; set; }
    public UnattributedSalesDto? Unattributed { get; set; }
}

// ── Product Performance ─────────────────────────────────────

public class ProductPerformanceReportDto
{
    public ReportScopeDto Scope { get; set; } = new();
    public List<ProductPerformanceRowDto> Rows { get; set; } = new();
    /// <summary>Best sellers by units (top 10).</summary>
    public List<ProductPerformanceRowDto> TopSellers { get; set; } = new();
    /// <summary>Slowest movers by units, stocked products with no sales first (bottom 10).</summary>
    public List<ProductPerformanceRowDto> SlowMovers { get; set; } = new();
    /// <summary>Highest and lowest gross margins, among products whose margin is available.</summary>
    public List<ProductPerformanceRowDto> HighMargin { get; set; } = new();
    public List<ProductPerformanceRowDto> LowMargin { get; set; } = new();
    public ProductPerformanceTotalsDto Totals { get; set; } = new();
}

public class ProductPerformanceRowDto
{
    public int VariationId { get; set; }
    public string Sku { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public string VariationName { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public int UnitsSold { get; set; }
    public int UnitsReturned { get; set; }
    public decimal GrossSales { get; set; }
    public decimal Discounts { get; set; }
    public decimal Returns { get; set; }
    public decimal NetSales { get; set; }
    /// <summary>Null when historical cost is missing for any unit sold or returned.</summary>
    public decimal? Cogs { get; set; }
    /// <summary>Net sales − COGS (returns reverse their cost); null when COGS is unavailable.</summary>
    public decimal? GrossProfit { get; set; }
    /// <summary>Gross profit ÷ net sales, in percent; null when net sales are zero or cost is missing.</summary>
    public decimal? GrossMarginPercent { get; set; }
    /// <summary>Why the margin is unavailable, when it is.</summary>
    public string? MarginNote { get; set; }
    /// <summary>On hand now in the report's branches; null when the product isn't stocked there.</summary>
    public int? OnHand { get; set; }
    /// <summary>Stocked in the report's branches with no sales in the period.</summary>
    public bool StockedNoSales { get; set; }
}

public class ProductPerformanceTotalsDto
{
    public int Products { get; set; }
    public int UnitsSold { get; set; }
    public int UnitsReturned { get; set; }
    public decimal NetSales { get; set; }
    /// <summary>COGS of the products whose cost is known; null when none is.</summary>
    public decimal? Cogs { get; set; }
    public decimal? GrossProfit { get; set; }
    public decimal? GrossMarginPercent { get; set; }
    /// <summary>Share of net sales whose cost is known, in percent.</summary>
    public decimal CostCoveragePercent { get; set; }
    public int ProductsMissingCost { get; set; }
    public int StockedNoSales { get; set; }
}

// ── Inventory ───────────────────────────────────────────────

public class InventoryReportDto
{
    public ReportScopeDto Scope { get; set; } = new();
    public List<InventoryRowDto> Rows { get; set; } = new();
    /// <summary>Recorded shrinkage by reason (at selling price, as in the Sales Summary's system losses).</summary>
    public List<SalesReportLossLineDto> LossesByReason { get; set; } = new();
    public InventoryTotalsDto Totals { get; set; } = new();
}

public class InventoryRowDto
{
    public int LocationId { get; set; }
    public string Branch { get; set; } = string.Empty;
    public int VariationId { get; set; }
    public string Sku { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public string VariationName { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    /// <summary>Live balance at Scope.SnapshotAt.</summary>
    public int OnHand { get; set; }
    public int MinThreshold { get; set; }
    /// <summary>"Out of stock", "Low stock" or "In stock".</summary>
    public string StockStatus { get; set; } = string.Empty;
    public int UnitsSold { get; set; }
    /// <summary>Units received on a delivery or transfer (SCM transfer receipts).</summary>
    public int TransfersIn { get; set; }
    /// <summary>Units received without a transfer (manual receipts).</summary>
    public int DeliveriesIn { get; set; }
    /// <summary>Units put back on the shelf by an approved return.</summary>
    public int ReturnsToStock { get; set; }
    /// <summary>Other stock corrections (not losses).</summary>
    public int Adjustments { get; set; }
    /// <summary>Recorded shrinkage: written off, refunded as unsellable, or damaged on delivery.</summary>
    public int UnitsLost { get; set; }
    public decimal LossValue { get; set; }
    public List<SalesReportLossLineDto> LossesByReason { get; set; } = new();
}

public class InventoryTotalsDto
{
    public int Skus { get; set; }
    public int OnHand { get; set; }
    public int OutOfStock { get; set; }
    public int LowStock { get; set; }
    public int UnitsSold { get; set; }
    public int TransfersIn { get; set; }
    public int DeliveriesIn { get; set; }
    public int ReturnsToStock { get; set; }
    public int UnitsLost { get; set; }
    public decimal LossValue { get; set; }
    /// <summary>Cost of goods sold in the period on Product Performance's cost basis; null while cost is unavailable.</summary>
    public decimal? PeriodCogs { get; set; }
}

// ── Employee Performance ────────────────────────────────────

public class EmployeePerformanceReportDto
{
    public ReportScopeDto Scope { get; set; } = new();
    /// <summary>Ranked by net sales.</summary>
    public List<EmployeePerformanceRowDto> Rows { get; set; } = new();
    public UnattributedSalesDto Unattributed { get; set; } = new();
    /// <summary>Attributed + unattributed: agrees with the Sales Summary's net sales for the same scope.</summary>
    public decimal TotalNetSales { get; set; }
    public int TotalTransactions { get; set; }
}

public class EmployeePerformanceRowDto
{
    public int StaffId { get; set; }
    public string Employee { get; set; } = string.Empty;
    public string Branch { get; set; } = string.Empty;
    /// <summary>Gross sales − discounts on the sales this employee rang up.</summary>
    public decimal Sales { get; set; }
    /// <summary>Approved returns of those sales (on the approval date).</summary>
    public decimal Returns { get; set; }
    public decimal NetSales { get; set; }
    public int Transactions { get; set; }
    /// <summary>Null when the employee completed no transaction.</summary>
    public decimal? AverageTransaction { get; set; }
    /// <summary>Hours from drawer shifts the employee both opened and counted; null when no such shift exists.</summary>
    public decimal? HoursWorked { get; set; }
    /// <summary>Null: the POS doesn't record upsells.</summary>
    public int? Upsells { get; set; }
    public int Rank { get; set; }
}

public class UnattributedSalesDto
{
    public decimal Sales { get; set; }
    public decimal Returns { get; set; }
    public decimal NetSales { get; set; }
    public int Transactions { get; set; }
}

// ── Discounts, Voids & Refunds ──────────────────────────────

public class ExceptionsReportDto
{
    public ReportScopeDto Scope { get; set; } = new();
    public List<ExceptionSummaryDto> Summary { get; set; } = new();
    public List<ExceptionEventDto> Events { get; set; } = new();
    /// <summary>Approved refunds in the period, each request once: agrees with the Sales Summary's returns.</summary>
    public decimal ApprovedReturns { get; set; }
    /// <summary>The filters applied (null for all), so a signed submission can quote them.</summary>
    public string? EventType { get; set; }
    public string? Status { get; set; }
}

public class ExceptionSummaryDto
{
    public string EventType { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public int Count { get; set; }
    public decimal Amount { get; set; }
}

public class ExceptionEventDto
{
    /// <summary>Stable key: one per request or event, however many lines or history rows it has.</summary>
    public string Key { get; set; } = string.Empty;
    /// <summary>Discount, Void, Cancellation or Refund.</summary>
    public string EventType { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public string OrderNumber { get; set; } = string.Empty;
    public string Branch { get; set; } = string.Empty;
    public int? LocationId { get; set; }
    /// <summary>The date the event is filtered by (see Scope.DateBasis).</summary>
    public DateTime OccurredAt { get; set; }
    public DateTime? RequestedAt { get; set; }
    public DateTime? DecidedAt { get; set; }
    public decimal Amount { get; set; }
    public string Reason { get; set; } = string.Empty;
    /// <summary>Applied (discounts), Pending, Approved, Rejected, Voided, Cancelled.</summary>
    public string Status { get; set; } = string.Empty;
    public string InitiatedBy { get; set; } = string.Empty;
    public string? ApprovedBy { get; set; }
    /// <summary>Refunds: true when the request covers part of the order.</summary>
    public bool? Partial { get; set; }
    public string? Detail { get; set; }
}

// ── Retail Overview ─────────────────────────────────────────

public class RetailOverviewReportDto
{
    public ReportScopeDto Scope { get; set; } = new();
    public SalesReportTotalsDto Current { get; set; } = new();
    public SalesReportTotalsDto? Previous { get; set; }
    public List<SalesReportLineDto> ByChannel { get; set; } = new();
    public List<SalesReportLineDto> ByPaymentMethod { get; set; } = new();
    public List<SalesReportLineDto> ByCategory { get; set; } = new();
    public decimal PendingRefunds { get; set; }
    public ProductPerformanceTotalsDto Profit { get; set; } = new();
    public InventoryTotalsDto Inventory { get; set; } = new();
    public List<ExceptionSummaryDto> Exceptions { get; set; } = new();
    /// <summary>Null when the viewer has no drawer access.</summary>
    public DrawerSectionDto? Drawer { get; set; }
    /// <summary>Employee figures only for the General Manager and the Owner; summary otherwise.</summary>
    public StaffActivityDto Staff { get; set; } = new();
    public List<OverviewActionDto> Actions { get; set; } = new();
}

/// <summary>A finding the manager should act on, with the evidence to verify it.</summary>
public class OverviewActionDto
{
    public string Kind { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Branch { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public decimal? Value { get; set; }
    public string? ValueLabel { get; set; }
    /// <summary>The detail report that shows it (daily-sales, inventory, product-performance, exceptions).</summary>
    public string Report { get; set; } = string.Empty;
    /// <summary>Daily Sales links: the business day of the shift.</summary>
    public string? BusinessDate { get; set; }
    public int? LocationId { get; set; }
}

// ── Filter choices ──────────────────────────────────────────

public class ReportFilterOptionsDto
{
    public List<string> Categories { get; set; } = new();
    public List<string> PaymentMethods { get; set; } = new();
    /// <summary>Only for the General Manager and the Owner.</summary>
    public List<ReportStaffOptionDto>? Cashiers { get; set; }
    /// <summary>The reports this viewer may open, in menu order.</summary>
    public List<string> Reports { get; set; } = new();
}

public class ReportStaffOptionDto
{
    public int StaffId { get; set; }
    public string Name { get; set; } = string.Empty;
}
