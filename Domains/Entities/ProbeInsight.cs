namespace Domains.Entities;

/// <summary>
/// One stored Probe morning run (issue #39): the insight cards and stat row for one period and one
/// scope, worked out by code and worded by a model. The page only ever reads these rows.
/// </summary>
public class ProbeInsightRun
{
    public long Id { get; set; }

    /// <summary>The Philippine calendar day the run belongs to.</summary>
    public DateOnly RunDay { get; set; }

    /// <summary>7 or 30.</summary>
    public int PeriodDays { get; set; }

    /// <summary>The branch, or 0 for all branches together (kept non-null so the unique key holds).</summary>
    public int ScopeLocationId { get; set; }

    public DateTime PeriodStart { get; set; }
    public DateTime PeriodEnd { get; set; }
    public bool EnoughData { get; set; }
    public int Orders { get; set; }

    /// <summary>Stat row, JSON. Aggregates only: no customer, cashier or Senior/PWD detail.</summary>
    public string Figures { get; set; } = "{}";

    /// <summary>The insight cards, JSON, with the IDs of the records behind each.</summary>
    public string Insights { get; set; } = "[]";

    public string? Summary { get; set; }
    public string? SummaryConfidence { get; set; }

    /// <summary>What was sent and which model answered, kept for review. Null when no model was asked.</summary>
    public string? Model { get; set; }
    public string? SentText { get; set; }
    public string? SystemPrompt { get; set; }

    public DateTime CreatedAt { get; set; }
}

/// <summary>"Dismiss for me" on an insight card: hidden for this person until one of its numbers grows.</summary>
public class ProbeInsightDismissal
{
    public string StaffId { get; set; } = string.Empty;
    public string StaffName { get; set; } = string.Empty;
    public string InsightKey { get; set; } = string.Empty;

    /// <summary>The card's numbers when dismissed, JSON object of whole numbers.</summary>
    public string Numbers { get; set; } = "{}";

    public DateTime DismissedAt { get; set; }
}

/// <summary>"Was this useful?": one answer per person, card and run.</summary>
public class ProbeInsightFeedback
{
    public string StaffId { get; set; } = string.Empty;
    public string StaffName { get; set; } = string.Empty;
    public long RunId { get; set; }
    public string InsightKey { get; set; } = string.Empty;
    public bool Helpful { get; set; }
    public DateTime AnsweredAt { get; set; }
}

/// <summary>A person's dismissal of an Unusual activity card, with the highest numbers they dismissed.</summary>
public class ProbeUnusualDismissal
{
    public string StaffId { get; set; } = string.Empty;
    public string AlertKey { get; set; } = string.Empty;
    public string Numbers { get; set; } = "{}";
    public DateTime DismissedAt { get; set; }
}

/// <summary>The AI "Why" and "What to do" for one alert, kept with the numbers it was written from.</summary>
public class ProbeUnusualExplanation
{
    public string AlertKey { get; set; } = string.Empty;
    public string Numbers { get; set; } = "{}";
    public string? Why { get; set; }
    public string? WhatToDo { get; set; }
    public string Model { get; set; } = string.Empty;
    public string SentText { get; set; } = string.Empty;
    public string SystemPrompt { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}
