namespace Domains.Entities;

/// <summary>
/// One decision taken on an order or refund under a client operation key (the Idempotency-Key header,
/// issue #66). Written in the same transaction as the decision, so a retry after a lost response finds it
/// and gets the recorded result instead of a second decision. The key is unique.
/// </summary>
public class OperationRecord
{
    public long Id { get; set; }
    /// <summary>The client's operation key (a UUID the terminal keeps for one decision attempt).</summary>
    public string OperationKey { get; set; } = string.Empty;
    /// <summary>The action, e.g. approve-refund.</summary>
    public string Action { get; set; } = string.Empty;
    /// <summary>What the action was taken on, e.g. order:42 or refund:7.</summary>
    public string Target { get; set; } = string.Empty;
    /// <summary>SHA-256 of the business inputs. A key reused with other inputs is refused.</summary>
    public string InputHash { get; set; } = string.Empty;
    public string? ActorId { get; set; }
    /// <summary>What the decision produced, when a replay needs it to find the result (e.g. the new refund's id).</summary>
    public string? ResultRef { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// A short-window rate-limit bucket shared by every API replica (issue #66). One row per identity, route
/// and (for per-target policies) resource. A cooldown (one request per window) keeps the holder that
/// started it; a burst policy counts requests in a fixed window.
/// </summary>
public class RateLimitBucket
{
    public string Key { get; set; } = string.Empty;
    /// <summary>For a cooldown: who holds it. A retry by the same holder is let through.</summary>
    public string? Holder { get; set; }
    public int Count { get; set; }
    public DateTime WindowStart { get; set; }
    /// <summary>When the cooldown or window ends.</summary>
    public DateTime ResetAt { get; set; }
}

/// <summary>
/// One slot of the shared PROBE generation capacity (issue #66), held while an insight run or a Copilot
/// answer is being generated. Released when it ends; a lease left by a stopped worker expires on its own.
/// </summary>
public class ProbeGenerationLease
{
    public Guid LeaseId { get; set; }
    /// <summary>advisor or insights.</summary>
    public string Purpose { get; set; } = string.Empty;
    public string? Holder { get; set; }
    public DateTime AcquiredAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}
