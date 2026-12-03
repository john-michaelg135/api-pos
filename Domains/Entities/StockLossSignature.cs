namespace Domains.Entities;

/// <summary>The drawn signature of the person who signed for a system loss (one per loss).</summary>
public class StockLossSignature
{
    /// <summary>The loss this signature belongs to (StockAdjustments.AdjustmentId).</summary>
    public int AdjustmentId { get; set; }

    public string ContentType { get; set; } = "image/png";

    /// <summary>The validated PNG, as drawn.</summary>
    public byte[] ImageData { get; set; } = [];

    public DateTime CreatedAt { get; set; }

    public StockAdjustment? Adjustment { get; set; }
}
