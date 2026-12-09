namespace Api.Contracts.Inventory;

public class StockResponseDto
{
    public int StockId { get; set; }
    public int VariationId { get; set; }
    public string VariationName { get; set; } = string.Empty;
    /// <summary>The variation's SKU (or, for older variations, the SKU segment of its name).</summary>
    public string? Sku { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public int LocationId { get; set; }
    public string LocationName { get; set; } = string.Empty;
    public int Quantity { get; set; }
    /// <summary>The level under which this item counts as low stock (NEXT_PUBLIC_LOW_STOCK_THRESHOLD unless the row sets its own); 0 = never low.</summary>
    public int LowStockThreshold { get; set; }
    public DateTime UpdatedAt { get; set; }
}
