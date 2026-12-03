namespace Api.Contracts.OrderManagement;

public class UpdateOrderStatusDto
{
    public string? ShipmentCourierReference { get; set; }
    public string Status { get; set; } = string.Empty;
    public int UpdatedBy { get; set; }
}
