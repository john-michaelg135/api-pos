namespace Applications.StockLosses;

/// <summary>
/// The signer's name or signature is missing or unusable. <see cref="Field"/> names the request
/// field, keyed like automatic model validation (the DTO property name), so the form can point at it.
/// </summary>
public sealed class StockLossEvidenceException : InvalidOperationException
{
    public const string SignerNameField = nameof(Api.Contracts.StockAdjustment.RecordStockLossDto.SignerName);
    public const string SignatureField = nameof(Api.Contracts.StockAdjustment.RecordStockLossDto.Signature);

    public string Field { get; }

    public StockLossEvidenceException(string field, string message) : base(message) => Field = field;
}
