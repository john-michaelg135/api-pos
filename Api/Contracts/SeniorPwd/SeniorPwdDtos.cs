using System.Text.Json;
using Api.Contracts.OrderEntry;

namespace Api.Contracts.SeniorPwd;

/// <summary>The saved Senior/PWD rule, as the Pricing Configuration card and checkout read it.</summary>
public class SeniorPwdDiscountSettingsDto
{
    public string Kind { get; set; } = "percent";      // percent | pesos
    /// <summary>A percentage times 100 (500 = 5%) or centavos, by Kind (CRMS contract).</summary>
    public long Hundredths { get; set; }
    public long LimitInCentavos { get; set; }
    public string Per { get; set; } = "week";          // day | week | month
    /// <summary>"5% off, up to ₱125 per week".</summary>
    public string Summary { get; set; } = string.Empty;
    public string? ChangedByName { get; set; }
    public DateTime? ChangedAt { get; set; }
}

/// <summary>
/// What the form sends. Values are taken as typed (strings such as "7.5" or "₱1,500", or numbers) and
/// checked on the server with the same rules as CRMS.
/// </summary>
public class SaveSeniorPwdDiscountDto
{
    public JsonElement? Kind { get; set; }
    public JsonElement? Amount { get; set; }
    public JsonElement? Limit { get; set; }
    public JsonElement? Per { get; set; }
}

public class SeniorPwdQuoteRequestDto
{
    public int? LocationId { get; set; }
    public string? SeniorPwdId { get; set; }
    public string? SeniorPwdType { get; set; }          // Senior | PWD
    /// <summary>The line whose one unit gets the discount; omitted means the highest-priced line.</summary>
    public int? SeniorPwdVariationId { get; set; }
    public List<CartItemDto> Items { get; set; } = new();
}

/// <summary>Checkout's Senior/PWD preview, priced by the same code that finalizes the sale.</summary>
public class SeniorPwdQuoteDto
{
    public SeniorPwdDiscountSettingsDto Rule { get; set; } = new();
    public int VariationId { get; set; }
    public decimal UnitPrice { get; set; }
    /// <summary>The benefit before the allowance and price caps.</summary>
    public decimal NominalDiscount { get; set; }
    public decimal Discount { get; set; }
    public string? ReductionReason { get; set; }        // allowance | price | exhausted
    public string? ReductionMessage { get; set; }
    public decimal AllowanceLimit { get; set; }
    public decimal AllowanceUsedBefore { get; set; }
    public decimal AllowanceRemainingAfter { get; set; }
    public DateTime PeriodStart { get; set; }
    public DateTime PeriodEnd { get; set; }
    public decimal Subtotal { get; set; }
    public decimal Total { get; set; }
}

/// <summary>The discount saved with a sale: what receipts, reprints and refunds use.</summary>
public class SeniorPwdOrderDiscountDto
{
    public string? Type { get; set; }                   // Senior | PWD
    public string Kind { get; set; } = "percent";
    public long Hundredths { get; set; }
    public long LimitInCentavos { get; set; }
    public string Per { get; set; } = "week";
    public string RuleSummary { get; set; } = string.Empty;
    public int? VariationId { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal AllowanceUsed { get; set; }
    public decimal AllowanceRemaining { get; set; }
    public DateTime? PeriodStart { get; set; }
    public string? ReductionReason { get; set; }
    public string? ReductionMessage { get; set; }
}

/// <summary>409 body when the server's total differs from the one the cashier confirmed.</summary>
public class SeniorPwdQuoteChangedDto
{
    public string Code { get; set; } = "senior_pwd_quote_changed";
    public string Message { get; set; } = string.Empty;
    public SeniorPwdQuoteDto Quote { get; set; } = new();
}
