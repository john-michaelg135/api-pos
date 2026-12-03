using Api.Contracts.Shared;

namespace Api.Contracts.OrderEntry;

public class OrderResponseDto
{
    public int OrderId { get; set; }
    public string OrderNumber { get; set; } = string.Empty;
    public string OrderType { get; set; } = string.Empty;
    public string OrderSource { get; set; } = string.Empty;
    public string? LocationName { get; set; }
    public int? LocationId { get; set; }
    public decimal TotalAmount { get; set; }
    public decimal? AmountTendered { get; set; }
    public decimal? ChangeAmount { get; set; }
    public decimal? KeptChange { get; set; }

    public string OrderStatus { get; set; } = string.Empty;
    public string PaymentMethod { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string? PaymentUrl { get; set; }
    public DateTime CreatedAt { get; set; }
    public List<OrderItemResponseDto> Items { get; set; } = new();
    public List<PaymentResponseDto> Payments { get; set; } = new();

    // Issue #17: the Senior/PWD discount saved with the sale (null when none, or on older orders).
    public string? SeniorPwdType { get; set; }
    /// <summary>Last four characters only: receipts never show the full ID number.</summary>
    public string? SeniorPwdIdMasked { get; set; }
    public Api.Contracts.SeniorPwd.SeniorPwdOrderDiscountDto? SeniorPwdDiscount { get; set; }
}
