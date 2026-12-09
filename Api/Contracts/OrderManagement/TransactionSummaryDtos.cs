namespace Api.Contracts.OrderManagement;

/// <summary>
/// A provisional Transaction Summary (issue #98): one issued version of a finalized sale, for reference only.
/// It is NOT a BIR sales invoice. Amounts come from the recorded sale and payments, never the register's cart.
/// Missing values stay null and are named in <see cref="Unavailable"/>; nothing is filled in with a guess.
/// </summary>
public sealed class TransactionSummaryDto
{
    public const string Title = "TRANSACTION SUMMARY";
    public const string NotInvoiceNotice = "NOT A BIR SALES INVOICE";
    public const string ReferenceOnlyNotice = "For transaction reference only. Please ask the cashier for your sales invoice.";
    public const string NoInputTaxNotice = "THIS DOCUMENT IS NOT VALID FOR CLAIM OF INPUT TAX";

    public string DocumentTitle { get; set; } = Title;
    public List<string> Notices { get; set; } = new();

    public int OrderId { get; set; }
    /// <summary>The POS transaction reference (the order number). Not an invoice number.</summary>
    public string TransactionReference { get; set; } = string.Empty;
    public string OrderType { get; set; } = string.Empty;
    public string OrderSource { get; set; } = string.Empty;
    public DateTime SaleDateUtc { get; set; }
    public string TimeZone { get; set; } = "Asia/Manila";
    public string TimeZoneLabel { get; set; } = "PHT (UTC+08:00)";

    public int Version { get; set; }
    public DateTime GeneratedAtUtc { get; set; }
    public string? GeneratedByName { get; set; }
    /// <summary>When item names and business/branch details were first written down for this sale.</summary>
    public DateTime DetailsCapturedAtUtc { get; set; }
    /// <summary>True when that capture came well after the sale: names are as of capture, not as of the sale.</summary>
    public bool DetailsCapturedAfterSale { get; set; }

    public TransactionSummaryBusinessDto Business { get; set; } = new();
    public TransactionSummaryBranchDto Branch { get; set; } = new();
    public TransactionSummaryCustomerDto Customer { get; set; } = new();
    public TransactionSummaryBeneficiaryDto? DiscountBeneficiary { get; set; }

    public List<TransactionSummaryLineDto> Items { get; set; } = new();
    public TransactionSummaryTotalsDto Totals { get; set; } = new();
    public List<TransactionSummaryPaymentDto> Payments { get; set; } = new();
    public TransactionSummaryCashDto? Cash { get; set; }
    public TransactionSummaryStatusDto Status { get; set; } = new();

    /// <summary>Plain-language names of details this sale did not record.</summary>
    public List<string> Unavailable { get; set; } = new();

    /// <summary>Filled per request, not stored: the other versions of this summary.</summary>
    public List<TransactionSummaryVersionDto> Versions { get; set; } = new();
    public bool IsLatest { get; set; } = true;
}

public sealed class TransactionSummaryBusinessDto
{
    public string TradeName { get; set; } = string.Empty;
    public string? RegisteredName { get; set; }
    public string? Tin { get; set; }
    public string? Address { get; set; }
    /// <summary>"NON-VAT" only when the business configuration says it was verified; otherwise null.</summary>
    public string? TaxStatus { get; set; }
}

public sealed class TransactionSummaryBranchDto
{
    public int? LocationId { get; set; }
    public string? Name { get; set; }
    public string? Type { get; set; }
    public string? Address { get; set; }
}

public sealed class TransactionSummaryCustomerDto
{
    /// <summary>walk-in, institutional or online.</summary>
    public string Kind { get; set; } = "walk-in";
    public string? Name { get; set; }
    public string? Address { get; set; }
}

public sealed class TransactionSummaryBeneficiaryDto
{
    public string? Type { get; set; }
    public string? IdMasked { get; set; }
}

public sealed class TransactionSummaryLineDto
{
    public string Description { get; set; } = string.Empty;
    public string? Variation { get; set; }
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal Discount { get; set; }
    /// <summary>The recorded line amount (OrderItem.Subtotal).</summary>
    public decimal Amount { get; set; }
}

public sealed class TransactionSummaryTotalsDto
{
    public decimal ItemsGross { get; set; }
    public List<TransactionSummaryAmountDto> Discounts { get; set; } = new();
    /// <summary>Recorded total minus the line amounts, when they differ: charges or adjustments not itemized.</summary>
    public TransactionSummaryAmountDto? Adjustment { get; set; }
    /// <summary>The recorded order total.</summary>
    public decimal TotalDue { get; set; }
    /// <summary>Sum of successful payments; null when the sale is marked paid but no payment was recorded.</summary>
    public decimal? AmountPaid { get; set; }
    public decimal? Balance { get; set; }
    public decimal Refunded { get; set; }
    public string Currency { get; set; } = "PHP";
}

public sealed class TransactionSummaryAmountDto
{
    public string Label { get; set; } = string.Empty;
    public decimal Amount { get; set; }
}

public sealed class TransactionSummaryPaymentDto
{
    public string Channel { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTime PaidAtUtc { get; set; }
    /// <summary>Last four characters of the payment reference only.</summary>
    public string? ReferenceMasked { get; set; }
}

public sealed class TransactionSummaryCashDto
{
    public decimal? Tendered { get; set; }
    public decimal? Change { get; set; }
    public decimal? KeptChange { get; set; }
}

public sealed class TransactionSummaryStatusDto
{
    public string OrderStatus { get; set; } = string.Empty;
    /// <summary>Paid, Partially paid, Unpaid, Payment pending, Partially refunded, Refunded, Voided or Cancelled.</summary>
    public string PaymentState { get; set; } = string.Empty;
    public List<string> Notes { get; set; } = new();
}

public sealed class TransactionSummaryVersionDto
{
    public int Version { get; set; }
    public DateTime GeneratedAtUtc { get; set; }
    public string PaymentState { get; set; } = string.Empty;
}
