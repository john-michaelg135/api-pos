namespace Domains.Entities;

public class StockReceiving
{
    public int ReceivingId { get; set; }
    public int VariationId { get; set; }        // FK to ProductVariation
    public int LocationId { get; set; }         // FK to Location
    public int QuantityReceived { get; set; }
    public string? Notes { get; set; }
    public int? ReceivedBy { get; set; }        // PosStaffUsers.Id of who took delivery (no FK)
    public string? ReceivedByName { get; set; } // Their name as it read at receipt time
    public DateTime ReceivedAt { get; set; }

    // Reconciliation: links this receipt to the originating SCM transfer manifest
    // (null = manual receipt with no transfer). Lets us reconcile receipts against expected transfers.
    public string? TransferId { get; set; }

    // Navigation
    public ProductVariation? Variation { get; set; }
    public Location? Location { get; set; }
}
