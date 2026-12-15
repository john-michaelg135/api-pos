namespace Api.Contracts.Analytics;

/// <summary>
/// A signed Sales Report to email to the configured owner. The recipient and the attachment are
/// never taken from the client: the server rebuilds the report for this period and branch, checks it
/// still matches <see cref="Fingerprint"/>, and renders the PDF itself.
/// </summary>
public class SubmitSalesReportDto
{
    /// <summary>Created by the signing dialog once per confirmation; repeats of it never send twice.</summary>
    public Guid ConfirmationKey { get; set; }

    /// <summary>
    /// Which report was signed: sales-summary (default), daily-sales, product-performance, inventory,
    /// employee-performance or exceptions. Daily Sales takes the business day from DateFrom and needs a branch.
    /// </summary>
    public string? Report { get; set; }

    /// <summary>Discounts, Voids &amp; Refunds only: the event type and status filters the signer reviewed.</summary>
    public string? EventType { get; set; }
    public string? EventStatus { get; set; }

    public DateTime? DateFrom { get; set; }
    public DateTime? DateTo { get; set; }

    /// <summary>The branch picked; null for all the branches the signer may see.</summary>
    public int? LocationId { get; set; }

    /// <summary>SalesReportDto.Fingerprint of the report the signer reviewed.</summary>
    public string? Fingerprint { get; set; }

    /// <summary>The drawn or saved signature as a PNG data URL.</summary>
    public string? Signature { get; set; }

    /// <summary>
    /// Only after an uncertain delivery, and only when the signer has chosen to send another copy
    /// knowing the owner may already have one.
    /// </summary>
    public bool ResendUncertain { get; set; }
}

public class SalesReportSubmissionDto
{
    public Guid ConfirmationKey { get; set; }
    public string Reference { get; set; } = string.Empty;

    /// <summary>Sending, Sent, Failed or Uncertain.</summary>
    public string Status { get; set; } = string.Empty;
    public string Recipient { get; set; } = string.Empty;
    public string PeriodLabel { get; set; } = string.Empty;
    public string ScopeLabel { get; set; } = string.Empty;
    public string ReportType { get; set; } = "sales-summary";
    public string SignerName { get; set; } = string.Empty;
    public DateTime SignedAt { get; set; }
    public DateTime? SentAt { get; set; }
    public int Attempts { get; set; }

    /// <summary>not_configured, sender_authorization, rate_limited, rejected, gmail_unavailable or timeout.</summary>
    public string? ErrorCode { get; set; }
    public string? Error { get; set; }
}

/// <summary>What the signing dialog shows before anything is sent.</summary>
public class SalesReportSubmissionSettingsDto
{
    /// <summary>Both the owner's address and the mailer are configured.</summary>
    public bool Ready { get; set; }

    /// <summary>The configured owner's address (read-only in the dialog).</summary>
    public string? Recipient { get; set; }

    /// <summary>What to do when <see cref="Ready"/> is false.</summary>
    public string? Message { get; set; }
}

/// <summary>One daily 10 PM Sales Summary the POS submitted (or is submitting) to the owner (issue #64).</summary>
public class ScheduledSalesSummaryDto
{
    /// <summary>The Manila report date, yyyy-MM-dd.</summary>
    public string ReportDate { get; set; } = string.Empty;

    /// <summary>"December 7, 2026".</summary>
    public string DateLabel { get; set; } = string.Empty;

    /// <summary>The exclusive cutoff (10:00 PM Manila), as UTC.</summary>
    public DateTime CutoffAt { get; set; }

    public string Reference { get; set; } = string.Empty;

    /// <summary>Pending, Sending, Sent, Failed or Uncertain.</summary>
    public string Status { get; set; } = string.Empty;
    public int Attempts { get; set; }
    public DateTime? LastAttemptAt { get; set; }
    public DateTime? GeneratedAt { get; set; }
    public DateTime? SentAt { get; set; }

    /// <summary>Set once the PDF has been generated.</summary>
    public int? Transactions { get; set; }
    public decimal? NetSales { get; set; }

    /// <summary>report_failed, render_failed, or a mailer code (see SalesReportSubmissionDto).</summary>
    public string? ErrorCode { get; set; }
    public string? Error { get; set; }
}

/// <summary>The daily auto-submission's setup and its latest runs, newest first.</summary>
public class ScheduledSalesSummaryStatusDto
{
    public bool Enabled { get; set; }

    /// <summary>Why it is not running, when <see cref="Enabled"/> is false.</summary>
    public string? Message { get; set; }
    public string? Recipient { get; set; }
    public string CutoffTime { get; set; } = "10:00 PM";
    public string TimeZone { get; set; } = "Asia/Manila";
    public string Scope { get; set; } = "All Locations";

    /// <summary>The next cutoff on a selected weekday (web-pos#164), as UTC; null when no day is selected.</summary>
    public DateTime? NextRunAt { get; set; }

    /// <summary>The Manila weekdays it is submitted on, Monday first.</summary>
    public List<string> Days { get; set; } = [];

    public List<ScheduledSalesSummaryDto> Runs { get; set; } = [];
}
