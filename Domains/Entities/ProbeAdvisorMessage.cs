namespace Domains.Entities;

/// <summary>
/// One question asked of Copilot on the Probe page (issue #46), kept for review and for the daily cap
/// (40 a person a Philippine day, fixed in code). A question is reserved as <c>pending</c> before the model is
/// asked, so parallel requests can't pass the cap; a failed answer's row is deleted, which gives it back.
/// Nothing here changes the shop.
/// </summary>
public class ProbeAdvisorMessage
{
    public long Id { get; set; }

    public string StaffId { get; set; } = string.Empty;
    public string StaffName { get; set; } = string.Empty;

    /// <summary>The branch asked about, or null for all branches.</summary>
    public int? LocationId { get; set; }

    /// <summary>The question, masked (emails and phone-like numbers hidden) and cut to 2,000 characters.</summary>
    public string Question { get; set; } = string.Empty;

    /// <summary>Null for a typed question, or "restock" for the Predictive restocking pick.</summary>
    public string? Intent { get; set; }

    /// <summary>The read-only look-ups the model asked for: [{ name, input }].</summary>
    public string Tools { get; set; } = "[]";

    /// <summary>The restock items shown with the answer, for review: [] when none.</summary>
    public string Restock { get; set; } = "[]";

    /// <summary>Null while pending.</summary>
    public string? Answer { get; set; }
    public string? Model { get; set; }

    /// <summary>pending (being answered, counts toward the cap) or answered.</summary>
    public string Status { get; set; } = ProbeAdvisorStatuses.Pending;

    public string OperationId { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }
}

public static class ProbeAdvisorStatuses
{
    public const string Pending = "pending";
    public const string Answered = "answered";
}
