using Api.Contracts.Inventory;

namespace Applications.Interfaces;

public interface IInventoryService
{
    // POS-010: Stock receiving from SCMS
    Task<StockResponseDto> ReceiveStockAsync(StockReceivingDto dto);
    /// <summary>Every receipt, newest first; <paramref name="allowedLocationIds"/> (null for everyone) is applied in SQL.</summary>
    Task<List<StockReceivingResponseDto>> GetStockReceivingHistoryAsync(IReadOnlyCollection<int>? allowedLocationIds = null);
    /// <summary>Issue #82: one page of receipts for the Stock History Log.</summary>
    Task<StockReceivingPageDto> GetStockReceivingPageAsync(StockReceivingPageQueryDto query, IReadOnlyCollection<int>? allowedLocationIds);

    // POS-012: View current stock — per location or all
    Task<List<StockResponseDto>> GetStockByLocationAsync(int locationId);
    Task<List<StockResponseDto>> GetAllStockAsync();
    /// <summary>Issue #82: current levels for one branch, or every branch the caller may see (null for everyone).</summary>
    Task<List<StockResponseDto>> GetStockLevelsAsync(int? locationId, IReadOnlyCollection<int>? allowedLocationIds);
    Task<List<StockMovementResponseDto>> GetStockMovementsAsync(int? locationId, DateTime? from, DateTime? to, int? variationId = null);

    // POS-018: Low-stock alert query (qty < minThreshold, threshold > 0)
    Task<List<LowStockAlertDto>> GetLowStockAlertsAsync();

    // POS-011: Auto deduct stock on order confirm (called internally)
    Task DeductStockAsync(int variationId, int locationId, int quantity, int? orderId = null, string movementType = "Sale", string? reference = null, string? notes = null);

    // POS-017: Restore stock when a refund is approved (inverse of deduct)
    Task RestoreStockAsync(int variationId, int locationId, int quantity, int? orderId = null, string movementType = "Refund", string? reference = null);
    Task RecordStockLossAsync(int variationId, int locationId, int quantity, int? orderId = null, string? reference = null, string? notes = null);

    // POS-019 & 020: Stock adjustments
    Task<StockAdjustmentResponseDto> SubmitStockAdjustmentAsync(StockAdjustmentRequestDto dto);
    Task<StockAdjustmentResponseDto> ApproveStockAdjustmentAsync(int adjustmentId, int approvedBy);
}
