using Api.Contracts.Shared;
using Api.Contracts.OrderEntry;

namespace Api.Contracts.OrderManagement;

public class OrderManagementResponseDto
{
    public int OrderId { get; set; }
    public string? ShipmentCourierReference { get; set; }
    public string OrderNumber { get; set; } = string.Empty;
    public string OrderType { get; set; } = string.Empty;
    public string OrderSource { get; set; } = string.Empty;
    public string OrderStatus { get; set; } = string.Empty;
    public string PaymentMethod { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal TotalAmount { get; set; }
    public decimal? AmountTendered { get; set; }
    public decimal? ChangeAmount { get; set; }
    public decimal? KeptChange { get; set; }
    public int? CustomerId { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? DeliveryAddress { get; set; }

    // Institutional address fields (US-POS-008)
    public string? InstitutionalStreet { get; set; }
    public string? InstitutionalCity { get; set; }
    public string? InstitutionalProvince { get; set; }
    public string? InstitutionalZipCode { get; set; }

    public string? ContactPerson { get; set; }
    public bool IsPreorder { get; set; }
    public string? CustomVariationNotes { get; set; }

    // Dedicated Senior/PWD Fields
    public string? SeniorPwdId { get; set; }
    public string? SeniorPwdName { get; set; }
    public string? SeniorPwdStreet { get; set; }
    public string? SeniorPwdBarangay { get; set; }
    public string? SeniorPwdCity { get; set; }
    public string? SeniorPwdProvince { get; set; }
    public string? SeniorPwdZipCode { get; set; }
    /// <summary>
    /// web-pos#168: the link read from the ID's QR code, kept so the ID can be checked against its issuer's
    /// registry later. Optional; never opened or fetched by the POS.
    /// </summary>
    public string? SeniorPwdVerificationUrl { get; set; }
    // Issue #17: the discount saved with the sale; null when none or on older (20%) orders.
    public string? SeniorPwdType { get; set; }
    public string? SeniorPwdIdMasked { get; set; }
    public Api.Contracts.SeniorPwd.SeniorPwdOrderDiscountDto? SeniorPwdDiscount { get; set; }

    public int? SubmittedBy { get; set; }
    public int? ApprovedBy { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public string? RejectionRemarks { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public List<PaymentResponseDto> Payments { get; set; } = new();
    // Issue #28: reference and receipt for each GCash transfer. Empty on orders from before evidence was collected.
    public List<GcashPaymentEvidenceDto> GcashPayments { get; set; } = new();
    public List<OrderItemResponseDto> Items { get; set; } = new();
    public List<OrderStatusHistoryResponseDto> StatusHistory { get; set; } = new();
    public DeliveryConfirmationResponseDto? DeliveryConfirmation { get; set; }
    // Issue #31: linked Lalamove booking and its last known courier status. Kept (and returned)
    // when LALAMOVE_INTEGRATION is off, so switching it off loses nothing.
    public OrderCourierTrackingDto? CourierTracking { get; set; }
    // Photo itself is at GET orders/{orderId}/refund-proof.
    public bool HasRefundProof { get; set; }
    // Saved, but file storage hasn't finished attaching the refund photo yet (retried automatically).
    public bool RefundProofPending { get; set; }

    // Value of the items already refunded, and of the items in a refund request awaiting approval.
    public decimal RefundedAmount { get; set; }
    public decimal PendingRefundAmount { get; set; }

    // The signed-in user filed the waiting refund or void request, so they can't approve it.
    public bool RequestedByCurrentUser { get; set; }

    // How a refund of this order is paid out: "Cash" (from the drawer) or "GCash", the way it was paid.
    public string RefundMethod { get; set; } = "Cash";

    // When the refund window closes (UTC, exclusive), from RefundPolicy. Null before delivery.
    public DateTime? RefundDeadline { get; set; }

    // Rejected void / refund requests so far. At MaxRequestAttempts the order can't be requested again.
    public int VoidRejections { get; set; }
    public int RefundRejections { get; set; }
    public int MaxRequestAttempts { get; set; } = Applications.Services.RequestRejectionLimit.MaxRequests;
}
