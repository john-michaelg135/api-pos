using System.ComponentModel.DataAnnotations;

namespace Api.Contracts.OrderEntry;

public class CreateOrderDto
{
    public string OrderType { get; set; } = "Store";       // Store or Bazaar
    public int? LocationId { get; set; }
    public int? SubmittedBy { get; set; }                   // User ID (from auth)
    public string PaymentMethod { get; set; } = "Cash";
    
    // Sprint 2 Pricing Controls
    public bool ApplyPwdDiscount { get; set; } = false;
    public decimal? AmountTendered { get; set; }
    public decimal? ChangeAmount { get; set; }
    /// <summary>Cash only: the customer lets the store keep the change. No change is recorded as given; it is other income.</summary>
    public bool KeepChange { get; set; }
    public List<CartItemDto> Items { get; set; } = new();

    // Customer / PWD Details
    public string? ContactPerson { get; set; }
    public string? DeliveryAddress { get; set; }
    public string? InstitutionalStreet { get; set; }
    public string? InstitutionalCity { get; set; }
    public string? InstitutionalProvince { get; set; }
    public string? InstitutionalZipCode { get; set; }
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

    // Issue #17: the configured Senior/PWD rule. The register never sends a discount amount;
    // the server prices it from the saved rule and this customer's allowance.
    public string? SeniorPwdType { get; set; }          // Senior | PWD
    /// <summary>The line whose one unit gets the discount; omitted means the highest-priced line.</summary>
    public int? SeniorPwdVariationId { get; set; }
    /// <summary>The total the cashier confirmed. If the server's differs, the sale is refused (409) with the new quote.</summary>
    public decimal? ExpectedTotal { get; set; }
    /// <summary>Unique per checkout attempt; a retry with the same id returns the first sale.</summary>
    public string? ClientRequestId { get; set; }

    // Issue #28, GCash only: the transfer's reference number and the ready receipt upload
    // (from order-entry/gcash-receipt-uploads, bound to this ClientRequestId).
    public string? GcashReference { get; set; }
    public string? GcashReceiptReference { get; set; }
}
