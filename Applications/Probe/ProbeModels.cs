namespace Applications.Probe;

/// <summary>Which branches a Probe view covers: one branch, or every branch together (LocationId null).</summary>
public sealed record ProbeScope(int? LocationId, string Name, int[] LocationIds)
{
    public bool IsAll => LocationId is null;

    /// <summary>The scope in card keys and stored runs: the branch ID, or 0 for all branches.</summary>
    public int StoredId => LocationId ?? 0;

    public string Key => LocationId?.ToString() ?? "all";
}

/// <summary>
/// Everything the rules read for one scope and period, worked out in SQL and code. No customer, cashier or
/// Senior/PWD detail is in here: IDs, and the names of branches and products only.
/// </summary>
public sealed class ProbeFacts
{
    public required ProbeScope Scope { get; init; }
    public int Days { get; init; }

    /// <summary>Completed sales in the period and the one before (same definition as the Sales Report).</summary>
    public int Orders { get; init; }
    public int PreviousOrders { get; init; }
    public decimal Sales { get; init; }
    public decimal PreviousSales { get; init; }

    /// <summary>Shelf price × quantity, and the Senior/PWD discounts taken off it.</summary>
    public decimal GrossSales { get; init; }
    public decimal PreviousGrossSales { get; init; }
    public decimal SeniorPwdDiscount { get; init; }
    public decimal PreviousSeniorPwdDiscount { get; init; }
    public List<int> DiscountOrderIds { get; init; } = [];

    public List<ProbeVariationSales> Variations { get; init; } = [];
    public List<ProbeBranchSales> Branches { get; init; } = [];
    public ProbeRefundFacts Refunds { get; init; } = new();
    public List<ProbeStockFacts> Stock { get; init; } = [];
    public ProbeUnpaidFacts Unpaid { get; init; } = new();
    public ProbeLossFacts Losses { get; init; } = new();
}

public sealed record ProbeVariationSales(int VariationId, string Name, int Units, int PreviousUnits, List<int> OrderIds);

public sealed record ProbeBranchSales(int LocationId, string Name, int Orders, int PreviousOrders, decimal Sales, decimal PreviousSales);

public sealed class ProbeRefundFacts
{
    public int Sold { get; init; }
    public int Refunded { get; init; }
    /// <summary>Refund requests filed in the period (not rejected).</summary>
    public int Requests { get; init; }
    public List<ProbeRefundVariation> Variations { get; init; } = [];
}

public sealed record ProbeRefundVariation(int VariationId, string Name, int Sold, int Refunded, List<int> RefundIds);

public sealed record ProbeStockFacts(
    int LocationId, string Branch, int VariationId, string Name, int Available, int UnitsSold, decimal SoldPerDay, int DaysLeft, List<int> OrderIds)
{
    public string Key => $"{LocationId}:{VariationId}";
}

public sealed class ProbeUnpaidFacts
{
    public int Orders { get; init; }
    public decimal Value { get; init; }
    public List<int> OrderIds { get; init; } = [];
}

public sealed class ProbeLossFacts
{
    public decimal Value { get; init; }
    public decimal PreviousValue { get; init; }
    public int Count { get; init; }
    public string TopReason { get; init; } = "Damaged";
    public List<int> AdjustmentIds { get; init; } = [];
}

public sealed record ProbeRecordRef(string Type, int Id);

public sealed record ProbeAction(string Label, string Href);

/// <summary>One "Insights to look at" card.</summary>
public sealed class ProbeInsight
{
    /// <summary>Stable while the same thing is true, so "Dismiss for me" sticks until it gets worse.</summary>
    public string Key { get; set; } = string.Empty;
    /// <summary>stock, sales, refunds, payments, losses or discounts.</summary>
    public string Category { get; set; } = string.Empty;
    /// <summary>high, watch or info.</summary>
    public string Priority { get; set; } = "watch";
    /// <summary>high, medium or low.</summary>
    public string Confidence { get; set; } = "low";
    public string ConfidenceReason { get; set; } = string.Empty;
    public string Headline { get; set; } = string.Empty;
    public string BasedOn { get; set; } = string.Empty;
    /// <summary>"How Probe got here": the steps the rule took, written in code.</summary>
    public List<string> Steps { get; set; } = [];
    /// <summary>Whole numbers that grow when things get worse; what a dismissal is compared with.</summary>
    public Dictionary<string, int> Numbers { get; set; } = new();
    public List<ProbeRecordRef> Records { get; set; } = [];
    public ProbeAction Action { get; set; } = new("", "");
    /// <summary>The rule's own suggested next step, shown when the AI wrote nothing.</summary>
    public string NextStep { get; set; } = string.Empty;
    /// <summary>"Why and what to do", AI-written and checked to quote only this card's numbers.</summary>
    public string? Ai { get; set; }
    public int? LocationId { get; set; }
}

public sealed record ProbeStat(decimal? Value, string Note, string? Tone);

public sealed class ProbeStats
{
    public ProbeStat Sales { get; set; } = Empty();
    public ProbeStat Orders { get; set; } = Empty();
    public ProbeStat Refunds { get; set; } = Empty();
    public ProbeStat Losses { get; set; } = Empty();
    public ProbeStat StockWatch { get; set; } = Empty();

    public static ProbeStat Empty() => new(null, "No data yet", null);
}
