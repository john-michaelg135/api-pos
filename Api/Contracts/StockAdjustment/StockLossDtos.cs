using System.ComponentModel.DataAnnotations;

namespace Api.Contracts.StockAdjustment;

/// <summary>Why units became unsellable. Recorded on the loss so it can be reported by cause.</summary>
public static class StockLossReasons
{
    public const string Expired = "Expired";
    public const string Damaged = "Damaged";
    public const string Mishandled = "Mishandled";
    public const string Spoiled = "Spoiled";
    public const string Other = "Other";

    public static readonly string[] All = [Expired, Damaged, Mishandled, Spoiled];
}

/// <summary>
/// Who signs for a loss depends on why it happened: the person responsible for damage or
/// mishandling, or the person who verified that stock expired or spoiled.
/// </summary>
public static class StockLossSigners
{
    public const string PersonResponsible = "PersonResponsible";
    public const string VerifiedBy = "VerifiedBy";

    public const string PersonResponsibleLabel = "Person responsible";
    public const string VerifiedByLabel = "Verified by";

    /// <summary>The signer role for a reason, or null for a reason that has none (Other, legacy rows).</summary>
    public static string? RoleFor(string? lossReason) => lossReason switch
    {
        StockLossReasons.Damaged or StockLossReasons.Mishandled => PersonResponsible,
        StockLossReasons.Expired or StockLossReasons.Spoiled => VerifiedBy,
        _ => null,
    };

    public static string? LabelFor(string? role) => role switch
    {
        PersonResponsible => PersonResponsibleLabel,
        VerifiedBy => VerifiedByLabel,
        _ => null,
    };
}

/// <summary>A manager writes off units that can no longer be sold. Stock goes down straight away.</summary>
public class RecordStockLossDto
{
    public int VariationId { get; set; }
    public int LocationId { get; set; }

    /// <summary>Units lost; always positive.</summary>
    [Range(1, 10000)]
    public int Quantity { get; set; }

    /// <summary>One of <see cref="StockLossReasons.All"/>.</summary>
    [Required(AllowEmptyStrings = false)]
    public string LossReason { get; set; } = string.Empty;

    [StringLength(500)]
    [RegularExpression(@"^[^<>]*$", ErrorMessage = "HTML tags are not allowed.")]
    public string? Notes { get; set; }

    /// <summary>
    /// The person who signs: "Person responsible" for Damaged/Mishandled, "Verified by" for
    /// Expired/Spoiled. Not the manager recording it (that is the signed-in user).
    /// </summary>
    [Required(AllowEmptyStrings = false, ErrorMessage = "Enter the signer's name.")]
    [StringLength(100, ErrorMessage = "The signer's name must not exceed 100 characters.")]
    [RegularExpression(@"^[^<>]*$", ErrorMessage = "HTML tags are not allowed.")]
    public string SignerName { get; set; } = string.Empty;

    /// <summary>The signer's drawing as a PNG data URL (<c>data:image/png;base64,...</c>). Must not be blank.</summary>
    [Required(AllowEmptyStrings = false, ErrorMessage = "A signature is required.")]
    public string Signature { get; set; } = string.Empty;
}

public class StockLossResponseDto
{
    public int LossId { get; set; }
    public int VariationId { get; set; }
    public string VariationName { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public int LocationId { get; set; }
    public string LocationName { get; set; } = string.Empty;
    /// <summary>Units lost (positive).</summary>
    public int Quantity { get; set; }
    public string LossReason { get; set; } = string.Empty;
    public string? Notes { get; set; }
    /// <summary>Selling price per unit when the loss was recorded.</summary>
    public decimal? UnitPrice { get; set; }
    /// <summary>Quantity × unit price: the sales value written off.</summary>
    public decimal? LossValue { get; set; }
    public string? RecordedByName { get; set; }
    public DateTime RecordedAt { get; set; }

    /// <summary>"PersonResponsible" or "VerifiedBy", from the reason; null when the reason has no signer.</summary>
    public string? SignerRole { get; set; }
    /// <summary>"Person responsible" or "Verified by": the label to show beside <see cref="SignerName"/>.</summary>
    public string? SignerRoleLabel { get; set; }
    /// <summary>Null on losses recorded before signatures were required: show "Not recorded".</summary>
    public string? SignerName { get; set; }
}

/// <summary>One loss for the read-only View dialog.</summary>
public class StockLossDetailDto : StockLossResponseDto
{
    /// <summary>False on older losses: show "Not recorded" in place of the signature.</summary>
    public bool HasSignature { get; set; }
    /// <summary>Relative API path of the signature PNG (same auth as this record), or null.</summary>
    public string? SignatureUrl { get; set; }
}
