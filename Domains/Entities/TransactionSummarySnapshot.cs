namespace Domains.Entities;

/// <summary>
/// One issued version of a sale's provisional Transaction Summary (issue #98). Not a BIR sales invoice.
/// The first version is kept as issued; a later payment, refund or void adds a new version instead of
/// rewriting it. Reprints read a stored version and never touch the sale or its payments.
/// </summary>
public class TransactionSummarySnapshot
{
    public int SnapshotId { get; set; }
    public int OrderId { get; set; }

    /// <summary>1 for the first issue, then 2, 3… when the sale's payment, refund or void state changes.</summary>
    public int Version { get; set; }

    /// <summary>Hash of the sale state this version shows; an unchanged state reuses the latest version.</summary>
    public string StateFingerprint { get; set; } = string.Empty;

    /// <summary>The whole document as JSON, so later product, branch or branding edits don't alter it.</summary>
    public string Document { get; set; } = string.Empty;

    /// <summary>Copied from the order for branch-scoped reads without loading the sale.</summary>
    public int? LocationId { get; set; }

    public DateTime GeneratedAt { get; set; }
    public string? GeneratedByPortalUserId { get; set; }
    public string? GeneratedByName { get; set; }

    public Order? Order { get; set; }
}
