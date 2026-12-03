namespace Api.Contracts.OrderEntry;

public class CreateInstitutionalOrderDto
{
    public int? LocationId { get; set; }
    public string? DeliveryAddress { get; set; }
    public string? ContactPerson { get; set; }
    public string? CustomVariationNotes { get; set; }
    public string PaymentMethod { get; set; } = string.Empty; // "Cash" or "GCash" (paid in full, or GCash 50% downpayment)
    // GCash only: customer pays a 50% downpayment now and the balance later.
    public bool IsPartialPayment { get; set; }
    public decimal? AmountTendered { get; set; }
    public decimal? ChangeAmount { get; set; }
    public int? SubmittedBy { get; set; }
    public List<CartItemDto> Items { get; set; } = new();
    /// <summary>Unique per checkout attempt; a retry with the same id returns the first sale. Required for GCash.</summary>
    public string? ClientRequestId { get; set; }

    // Issue #28, GCash only: the transfer's reference number and the ready receipt upload
    // (from order-entry/gcash-receipt-uploads, bound to this ClientRequestId).
    public string? GcashReference { get; set; }
    public string? GcashReceiptReference { get; set; }
}
