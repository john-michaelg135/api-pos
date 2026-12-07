namespace Api.Contracts.Analytics;

public class AnalyticsFilterDto
{
    public DateTime? DateFrom { get; set; }
    public DateTime? DateTo { get; set; }
    public int? LocationId { get; set; }

    /// <summary>
    /// Sales Summary only: keep the order lines of this product category. Transactions count the distinct
    /// orders with at least one such line; amounts add up only those lines.
    /// </summary>
    public string? Category { get; set; }

    /// <summary>
    /// Sales Summary only: keep sales recorded with this payment method (as labelled in ByPaymentMethod).
    /// An order is allocated wholly to the one payment method the POS records on it; the tender ledger
    /// itself (cash in the drawer, wallet receipts) is the Money Audit.
    /// </summary>
    public string? PaymentMethod { get; set; }

    /// <summary>Sales Summary only, General Manager and Owner: sales rung up by this staff number.</summary>
    public int? CashierId { get; set; }
}
