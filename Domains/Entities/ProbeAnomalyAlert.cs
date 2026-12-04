namespace Domains.Entities;

/// <summary>
/// One stored Probe anomaly alert (issue #49), raised by the POS scan from ProbeAnomalyEngine. Never recomputed when
/// read: the page lists these rows. A replay or retry finds the same DedupKey and leaves the row, and its review
/// status, as it is.
/// </summary>
public class ProbeAnomalyAlert
{
    /// <summary>"ALT-" and 12 hex digits, as ms-pos-probe named them.</summary>
    public string AlertId { get; set; } = string.Empty;

    /// <summary>What the alert is about and why, e.g. "sale:123:amount-high" or "void-rate:1001:1:2026-W48".</summary>
    public string DedupKey { get; set; } = string.Empty;

    /// <summary>sale, refund, refund-burst, void-burst, discount-share, void-rate or refund-rate.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Low, Medium or High: the highest of its findings.</summary>
    public string Risk { get; set; } = "Medium";

    /// <summary>Every finding in plain words, joined with "; ".</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>Store, Bazaar, Institutional or Online; null for alerts about a person rather than one sale.</summary>
    public string? Segment { get; set; }

    /// <summary>The order number shown (for an alert about several records, the latest one).</summary>
    public string? OrderNumber { get; set; }
    public int? OrderId { get; set; }
    public int? RefundRequestId { get; set; }

    /// <summary>True for a burst, rate or discount pattern: several records, no single order.</summary>
    public bool Aggregate { get; set; }

    public decimal Amount { get; set; }

    /// <summary>The Isolation Forest decision score (0 when no model scored it).</summary>
    public double Score { get; set; }

    public string? CashierId { get; set; }
    public string? CashierName { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }

    /// <summary>When it happened (UTC). History replays date alerts by the event, not the scan.</summary>
    public DateTime OccurredAt { get; set; }

    /// <summary>When the scan stored it (UTC).</summary>
    public DateTime DetectedAt { get; set; }

    /// <summary>New, Reviewed or Dismissed. Shared by everyone who can see the branch.</summary>
    public string Status { get; set; } = "New";
    public string? StatusChangedBy { get; set; }
    public string? StatusChangedByName { get; set; }
    public DateTime? StatusChangedAt { get; set; }

    /// <summary>JSON: explanation paragraphs, finding codes and texts, and the figures behind them.</summary>
    public string Details { get; set; } = "{}";

    /// <summary>history or live: which scan raised it.</summary>
    public string Source { get; set; } = "live";

    /// <summary>The model artifact in use when it was raised, if any.</summary>
    public string? ModelArtifactId { get; set; }
}

/// <summary>Where the anomaly scan has got to: one row, Id "anomaly".</summary>
public class ProbeAnomalyScanState
{
    public string Id { get; set; } = "anomaly";

    /// <summary>Orders and refunds changed after this (UTC) are checked next. Moved only after the alerts are saved.</summary>
    public DateTime? Watermark { get; set; }

    /// <summary>The last full history replay: when it finished, which model it used, and which engine version.</summary>
    public DateTime? HistoryScannedAt { get; set; }
    public string? HistoryModelArtifactId { get; set; }
    public int HistoryEngineVersion { get; set; }

    public DateTime? LastAttemptAt { get; set; }
    public DateTime? LastSuccessAt { get; set; }
    public string? LastError { get; set; }
    public int ConsecutiveFailures { get; set; }
    public string? ModelArtifactId { get; set; }
    public string? ModelProblem { get; set; }
}
