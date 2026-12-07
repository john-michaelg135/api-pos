namespace Api.Contracts.OrderManagement;

/// <summary>PUT orders/{orderId}/complete-payment: evidence for the transfer that settles the balance (issue #28).</summary>
public class CompletePaymentDto
{
    /// <summary>The GCash reference of the balance transfer. Must not have been used anywhere in POS.</summary>
    public string? GcashReference { get; set; }
    /// <summary>Ready receipt upload from orders/{orderId}/proof-uploads/gcash-receipt for this attempt.</summary>
    public string? GcashReceiptReference { get; set; }
    /// <summary>Unique per settlement attempt; a retry after a lost response returns the recorded result.</summary>
    public string? AttemptId { get; set; }
}

/// <summary>
/// GET order-management/orders/{orderId}/complete-payment/{attemptId} (issue #66): what became of one attempt
/// whose response was lost. Settled: this attempt recorded the payment. Not settled and PaymentStatus still
/// Partial: nothing was recorded, so the same attempt may be sent again.
/// </summary>
public class PaymentAttemptStatusDto
{
    public string AttemptId { get; set; } = string.Empty;
    public bool Settled { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string OrderStatus { get; set; } = string.Empty;
    public OrderManagementResponseDto? Order { get; set; }
}

/// <summary>GET order-entry/gcash-references/availability.</summary>
public class GcashReferenceAvailabilityDto
{
    /// <summary>The canonical form that was checked (and that the save will store).</summary>
    public string Reference { get; set; } = string.Empty;
    public bool Available { get; set; }
}

/// <summary>One GCash transfer on an order, for authorized order details. The receipt is at GET orders/{orderId}/gcash-receipts/{id}.</summary>
public class GcashPaymentEvidenceDto
{
    public int Id { get; set; }
    public int PaymentId { get; set; }
    /// <summary>Full, Downpayment or Final.</summary>
    public string Stage { get; set; } = string.Empty;
    /// <summary>Full payment, Downpayment or Final payment.</summary>
    public string Label { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Reference { get; set; } = string.Empty;
    public DateTime ConfirmedAt { get; set; }
    public string? ConfirmedByName { get; set; }
    /// <summary>Saved, but file storage hasn't finished keeping the receipt yet (retried automatically).</summary>
    public bool ReceiptPending { get; set; }
}
