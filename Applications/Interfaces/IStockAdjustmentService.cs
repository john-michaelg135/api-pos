using Api.Contracts.StockAdjustment;
using Domains.Entities;

namespace Applications.Interfaces;

public interface IStockAdjustmentService
{
    // US-POS-019: Submit a damage/loss report — saved as "PendingApproval", stock NOT touched
    Task<StockAdjustmentResponseDto> SubmitAdjustmentAsync(CreateStockAdjustmentDto dto);

    // US-POS-020: Approve adjustment — executes the stock deduction and logs the manager
    Task<StockAdjustmentResponseDto?> ApproveAdjustmentAsync(int adjustmentId, ApproveStockAdjustmentDto dto);

    // Supporting: get all pending/processed adjustments for manager review
    Task<List<StockAdjustmentResponseDto>> GetAllAdjustmentsAsync();

    // System loss: a manager writes off unsellable units (expired, damaged...). Applied immediately.
    Task<StockLossResponseDto> RecordStockLossAsync(RecordStockLossDto dto);
    Task<List<StockLossResponseDto>> GetStockLossesAsync(int? locationId, DateTime? from, DateTime? to);

    // One loss for the read-only View dialog (null when the id isn't a system loss).
    Task<StockLossDetailDto?> GetStockLossAsync(int lossId);

    // The signer's drawing for a loss (null for older losses recorded without one).
    Task<StockLossSignature?> GetStockLossSignatureAsync(int lossId);
}
