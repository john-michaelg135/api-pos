using System;

namespace Domains.Entities;

/// <summary>
/// Evidence for one GCash transfer the cashier checked in the company wallet (issue #28): the
/// transaction reference and a photo of its receipt. One row per confirmed transfer, written in the
/// same commit as its <see cref="Payment"/>.
///
/// The reference is unique across every POS order, branch, register and stage, so a deposit's
/// reference can't be reused for its balance, another order, or after a cancellation or refund.
/// Older orders have no rows; they stay readable, and an old balance still needs new evidence.
/// </summary>
public class GcashPaymentEvidence
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public int PaymentId { get; set; }
    /// <summary>Full, Downpayment or Final (see <see cref="GcashPaymentStages"/>).</summary>
    public string Stage { get; set; } = GcashPaymentStages.Full;
    public decimal Amount { get; set; }
    /// <summary>Canonical GCash reference: text (leading zeroes kept), no spaces, upper-case.</summary>
    public string ReferenceNumber { get; set; } = string.Empty;
    /// <summary>Private File in the shared file-storage service.</summary>
    public Guid ReceiptFileId { get; set; }
    /// <summary>The checkout attempt or balance-settlement attempt that recorded it; a retry returns this result.</summary>
    public string? AttemptId { get; set; }
    public int? ConfirmedBy { get; set; }
    public string? ConfirmedByStaffId { get; set; }
    public string? ConfirmedByName { get; set; }
    public DateTime ConfirmedAt { get; set; } = DateTime.UtcNow;

    // Navigation
    public Order Order { get; set; } = null!;
    public Payment Payment { get; set; } = null!;
}

public static class GcashPaymentStages
{
    public const string Full = "Full";
    public const string Downpayment = "Downpayment";
    public const string Final = "Final";

    public static string Label(string stage) => stage switch
    {
        Downpayment => "Downpayment",
        Final => "Final payment",
        _ => "Full payment",
    };
}
