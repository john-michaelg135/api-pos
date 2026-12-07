namespace Api.Contracts.Scms;

/// <summary>An SCMS delivery waiting at a branch, as shown on POS Receive Stock.</summary>
public class PendingTransferDto
{
    public string TransferId { get; set; } = string.Empty;
    public string SourceLocationName { get; set; } = string.Empty;
    public int DestinationLocationId { get; set; }
    public string DestinationLocationName { get; set; } = string.Empty;
    public DateTime TransferDate { get; set; }
    public string Status { get; set; } = string.Empty;
    public List<PendingTransferLineDto> Lines { get; set; } = new();
}

public class PendingTransferLineDto
{
    public int LineId { get; set; }
    public string? Sku { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public int ExpectedQuantity { get; set; }

    // The POS variation this SKU matched; null when the SKU isn't in the POS catalog yet.
    public int? VariationId { get; set; }
    public string? VariationName { get; set; }
    public string? PosProductName { get; set; }
}

/// <summary>What the branch counted for each line of a delivery.</summary>
public class ReceiveTransferRequest
{
    public string? Notes { get; set; }
    /// <summary>Portal user id of the employee who physically took delivery (required).</summary>
    public string? ReceivedByUserId { get; set; }
    public List<ReceiveTransferLineRequest> Lines { get; set; } = new();
}

public class ReceiveTransferLineRequest
{
    public int LineId { get; set; }
    public int ReceivedQuantity { get; set; }
    public int DamagedQuantity { get; set; }
    public string? DiscrepancyReason { get; set; }
}

/// <summary>Who can be named as having taken a delivery: active POS employees of its destination branch.</summary>
public class TransferReceiversDto
{
    public string TransferId { get; set; } = string.Empty;
    public int LocationId { get; set; }
    public string LocationName { get; set; } = string.Empty;
    /// <summary>The signed-in manager when they are on this branch's roster; otherwise null (choose one).</summary>
    public string? DefaultUserId { get; set; }
    public List<TransferReceiverDto> Employees { get; set; } = new();
}

public class TransferReceiverDto
{
    public string UserId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
}

/// <summary>A received IMS delivery as Stock History shows it.</summary>
public class TransferReceiptDto
{
    public string TransferId { get; set; } = string.Empty;
    public int LocationId { get; set; }
    public string LocationName { get; set; } = string.Empty;
    public string SourceLocationName { get; set; } = string.Empty;
    public string? StockRequestId { get; set; }
    /// <summary>Null for receipts logged before the receiver was recorded.</summary>
    public string? ReceivedByUserId { get; set; }
    public string? ReceivedByName { get; set; }
    public string? LoggedByName { get; set; }
    /// <summary>UTC.</summary>
    public DateTime? ReceivedAt { get; set; }
    public string? Notes { get; set; }
    public string ReconciliationState { get; set; } = string.Empty;
    public List<TransferReceiptLineDto> Lines { get; set; } = new();
}

public class TransferReceiptLineDto
{
    public int LineId { get; set; }
    public string? Sku { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public int? VariationId { get; set; }
    public string? VariationName { get; set; }
    public int ExpectedQuantity { get; set; }
    /// <summary>Units added to stock.</summary>
    public int ReceivedQuantity { get; set; }
    public int DamagedQuantity { get; set; }
    public string? DiscrepancyReason { get; set; }
}
