namespace Domains.Entities;

/// <summary>
/// One signed Sales Report a manager confirmed for emailing to the owner. The confirmation key is
/// created by the signing dialog: repeated clicks and retried requests for the same confirmation
/// find this row instead of sending another copy.
/// </summary>
public class SalesReportSubmission
{
    public Guid SubmissionId { get; set; }

    /// <summary>Unique per signed confirmation (the dialog's idempotency key).</summary>
    public Guid ConfirmationKey { get; set; }

    /// <summary>Shown to the manager and in the email, e.g. SR-20261204-3F9A1C.</summary>
    public string Reference { get; set; } = string.Empty;

    public string SignerPortalUserId { get; set; } = string.Empty;
    public string SignerName { get; set; } = string.Empty;
    public string SignerRole { get; set; } = string.Empty;
    public DateTime SignedAt { get; set; }

    public DateTime PeriodFrom { get; set; }
    public DateTime PeriodTo { get; set; }

    /// <summary>The branch picked; null for all the branches the signer may see.</summary>
    public int? LocationId { get; set; }
    public string ScopeLabel { get; set; } = string.Empty;

    /// <summary>Which report was signed: sales-summary (the original Sales Report), daily-sales, product-performance, ...</summary>
    public string ReportType { get; set; } = "sales-summary";

    /// <summary>The fingerprint of the figures that were signed (see SalesReportFingerprint).</summary>
    public string Fingerprint { get; set; } = string.Empty;
    public int Transactions { get; set; }
    public decimal GrossSales { get; set; }
    public decimal NetSales { get; set; }

    public string Recipient { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;

    /// <summary>The PDF and body as signed, kept until Gmail accepts them so a retry sends the same report.</summary>
    public byte[]? Pdf { get; set; }
    public string? Body { get; set; }

    /// <summary>Pending (scheduled only), Sending, Sent, Failed or Uncertain (see SalesReportSubmissionStatus).</summary>
    public string Status { get; set; } = string.Empty;
    public int Attempts { get; set; }
    public string? GmailMessageId { get; set; }
    public string? ErrorCode { get; set; }
    public string? Error { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? SentAt { get; set; }

    /// <summary>Changes on every update, so two requests can't both start a send.</summary>
    public Guid Version { get; set; }

    /// <summary>Manual (a manager signed it) or Scheduled (the POS submitted it at 10 PM; issue #64).</summary>
    public string Source { get; set; } = SalesReportSubmissionSource.Manual;

    /// <summary>Scheduled only: the Manila report date. One scheduled submission per date.</summary>
    public DateOnly? ScheduledFor { get; set; }

    /// <summary>Scheduled only: the exclusive cutoff (10 PM Manila, as UTC) the report runs up to.</summary>
    public DateTime? CutoffAt { get; set; }

    /// <summary>Scheduled only: when the PDF was generated (kept apart from the send times).</summary>
    public DateTime? GeneratedAt { get; set; }

    /// <summary>When the last generation or send attempt started.</summary>
    public DateTime? LastAttemptAt { get; set; }
}

public static class SalesReportSubmissionSource
{
    /// <summary>A Manager or General Manager reviewed, signed and submitted it.</summary>
    public const string Manual = "Manual";

    /// <summary>The POS scheduler submitted it, unsigned, at the daily cutoff.</summary>
    public const string Scheduled = "Scheduled";
}

public static class SalesReportSubmissionStatus
{
    /// <summary>Scheduled only: due (or waiting for its cutoff); the PDF hasn't been generated yet.</summary>
    public const string Pending = "Pending";

    /// <summary>A send is in progress.</summary>
    public const string Sending = "Sending";

    /// <summary>Gmail accepted the message (GmailMessageId is set).</summary>
    public const string Sent = "Sent";

    /// <summary>Gmail certainly did not send it; the same signed report may be sent again.</summary>
    public const string Failed = "Failed";

    /// <summary>No definite answer from Gmail; the owner may already have it.</summary>
    public const string Uncertain = "Uncertain";
}
