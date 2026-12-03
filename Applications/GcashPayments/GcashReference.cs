using System.Text;

namespace Applications.GcashPayments;

/// <summary>
/// The one canonical form of a GCash transaction reference, used for the availability check, the
/// save and the unique index alike. It stays text so leading zeroes survive. Surrounding whitespace
/// and the spaces the GCash app shows between digit groups are dropped; letters are upper-cased.
/// web-pos applies the same rule (components/module-pos/gcashReference.ts).
/// </summary>
public static class GcashReference
{
    public const int MinLength = 6;
    public const int MaxLength = 40;

    /// <summary>The canonical reference, or null when blank.</summary>
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw.Trim())
            if (!char.IsWhiteSpace(c)) sb.Append(char.ToUpperInvariant(c));
        return sb.ToString();
    }

    /// <summary>Why a canonical reference can't be used, or null when it can.</summary>
    public static string? Problem(string? canonical)
    {
        if (string.IsNullOrEmpty(canonical)) return "Enter the GCash reference number.";
        if (canonical.Length < MinLength || canonical.Length > MaxLength)
            return $"The GCash reference number must be {MinLength} to {MaxLength} characters.";
        foreach (var c in canonical)
            if (!(c is >= '0' and <= '9' || c is >= 'A' and <= 'Z' || c == '-'))
                return "Enter only the letters, digits and hyphens of the GCash reference number.";
        return null;
    }
}

/// <summary>
/// A refusal tied to one input of the wallet-check prompt, so the dialog can point at it.
/// Field is "reference", "receipt" or "payment".
/// </summary>
public sealed class GcashEvidenceException : InvalidOperationException
{
    public int Status { get; }
    public string Field { get; }

    public GcashEvidenceException(int status, string field, string message) : base(message)
    {
        Status = status;
        Field = field;
    }

    public const string ReferenceUsed = "Reference already used. Check the number in the GCash receipt.";

    public static GcashEvidenceException Used() => new(409, "reference", ReferenceUsed);
    public static GcashEvidenceException ReceiptUsed() =>
        new(409, "receipt", "That receipt was already used for another payment. Upload the receipt for this transfer.");
}
