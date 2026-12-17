namespace Domains.Entities;

public class Order
{
    public int OrderId { get; set; }
    [System.ComponentModel.DataAnnotations.MaxLength(500)]
    public string? ShipmentCourierReference { get; set; }
    public string OrderNumber { get; set; } = string.Empty;
    public int? CustomerId { get; set; }     // FK to customers (nullable for walk-in)
    public string? CustomerAuthId { get; set; } // Auth GUID from ms-authentication
    public int? LocationId { get; set; }     // FK to locations
    public string OrderType { get; set; } = "Store";       // Store, Bazaar, Online, Institutional
    public string OrderSource { get; set; } = "POS";       // POS or Ecommerce
    public string? DeliveryAddress { get; set; }
    
    // Normalized Institutional Address Fields (Sprint 2 Panel Requirement)
    public string? InstitutionalStreet { get; set; }
    public string? InstitutionalCity { get; set; }
    public string? InstitutionalProvince { get; set; }
    public string? InstitutionalZipCode { get; set; }

    public string? ContactPerson { get; set; }
    public bool IsPreorder { get; set; } = false;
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

    // Senior/PWD discount applied at checkout (issue #17). Saved with the sale so receipts,
    // reprints and refunds keep the rule the order was placed under. Null on older orders
    // (which used the fixed 20% VAT-exempt formula) and on orders without the discount.
    public string? SeniorPwdType { get; set; }              // Senior | PWD
    public string? SeniorPwdIdKey { get; set; }             // ID number, upper-case, letters and digits only: the allowance key
    public string? SeniorPwdDiscountKind { get; set; }      // percent | pesos
    public long? SeniorPwdDiscountHundredths { get; set; }
    public long? SeniorPwdLimitInCentavos { get; set; }
    public string? SeniorPwdLimitPer { get; set; }          // day | week | month
    public decimal? SeniorPwdDiscountAmount { get; set; }   // what this sale took off
    public DateTime? SeniorPwdPeriodStart { get; set; }     // UTC start of the allowance period it counts toward
    public decimal? SeniorPwdAllowanceUsed { get; set; }    // period total for this ID, including this sale
    public string? SeniorPwdReductionReason { get; set; }   // allowance | price | exhausted, when the full discount wasn't given

    /// <summary>Sent by the register so a retried submit returns the first sale instead of making a second.</summary>
    public string? ClientRequestId { get; set; }
    
    // Legacy payment fields preserved for API backwards compatibility during gateway transitions
    public string PaymentMethod { get; set; } = "Cash";    // Cash, GCash, BankTransfer, COD
    public string PaymentStatus { get; set; } = "Pending"; // Pending, Paid, Refunded
    
    public string OrderStatus { get; set; } = "Pending";   // Pending, Processing, etc.
    public decimal TotalAmount { get; set; }
    public decimal? AmountTendered { get; set; }
    public decimal? ChangeAmount { get; set; }
    /// <summary>Change the customer let the store keep (cash only). Not given back, so ChangeAmount is 0; other income.</summary>
    public decimal? KeptChange { get; set; }

    public int? SubmittedBy { get; set; }    // FK to users (in auth_db, stored as plain int)
    public int? ApprovedBy { get; set; }     // FK to users (in auth_db, stored as plain int)
    public DateTime? ApprovedAt { get; set; }
    public string? RejectionRemarks { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    // Navigation
    public Location? Location { get; set; }
    public ICollection<OrderItem> OrderItems { get; set; } = new List<OrderItem>();
    public ICollection<Payment> Payments { get; set; } = new List<Payment>();
    public ICollection<OrderStatusHistory> StatusHistory { get; set; } = new List<OrderStatusHistory>();
}