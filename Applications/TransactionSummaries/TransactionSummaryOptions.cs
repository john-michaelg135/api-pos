using System.Text.Json;

namespace Applications.TransactionSummaries;

/// <summary>
/// Business details printed on the provisional Transaction Summary (issue #98). Server-side only, set
/// through environment variables. Anything not set is left off the document: registration details are
/// never guessed, and the non-VAT status appears only once someone has confirmed it with the accountant.
/// See TRANSACTION-SUMMARY.md.
/// </summary>
public sealed class TransactionSummaryOptions
{
    public const string TradeNameVariable = "TXN_SUMMARY_TRADE_NAME";
    public const string RegisteredNameVariable = "TXN_SUMMARY_REGISTERED_NAME";
    public const string TinVariable = "TXN_SUMMARY_TIN";
    public const string BusinessAddressVariable = "TXN_SUMMARY_BUSINESS_ADDRESS";
    public const string BranchAddressesVariable = "TXN_SUMMARY_BRANCH_ADDRESSES";
    public const string NonVatVerifiedVariable = "TXN_SUMMARY_NON_VAT_VERIFIED";

    public const string DefaultTradeName = "Bren Raphael's";

    public string TradeName { get; init; } = DefaultTradeName;

    /// <summary>Registered name; shown only when set.</summary>
    public string? RegisteredName { get; init; }

    /// <summary>Seller TIN; shown only when set.</summary>
    public string? Tin { get; init; }

    public string? BusinessAddress { get; init; }

    /// <summary>Branch address by POS location id.</summary>
    public IReadOnlyDictionary<int, string> BranchAddresses { get; init; } = new Dictionary<int, string>();

    /// <summary>
    /// True only once the accountant has confirmed the business is non-VAT. Turns on the NON-VAT status and
    /// the input-tax notice. Off by default.
    /// </summary>
    public bool NonVatVerified { get; init; }

    public static TransactionSummaryOptions FromEnvironment(Func<string, string?> read)
    {
        static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        return new TransactionSummaryOptions
        {
            TradeName = Clean(read(TradeNameVariable)) ?? DefaultTradeName,
            RegisteredName = Clean(read(RegisteredNameVariable)),
            Tin = Clean(read(TinVariable)),
            BusinessAddress = Clean(read(BusinessAddressVariable)),
            BranchAddresses = ParseBranchAddresses(read(BranchAddressesVariable)),
            NonVatVerified = bool.TryParse(Clean(read(NonVatVerifiedVariable)), out var verified) && verified,
        };
    }

    /// <summary>JSON object keyed by location id: {"8":"123 Main St, Makati City"}. Bad entries are skipped.</summary>
    public static IReadOnlyDictionary<int, string> ParseBranchAddresses(string? json)
    {
        var result = new Dictionary<int, string>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (int.TryParse(property.Name, out var id) && property.Value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(property.Value.GetString()))
                {
                    result[id] = property.Value.GetString()!.Trim();
                }
            }
        }
        catch (JsonException)
        {
            // A malformed value leaves every branch address unset rather than stopping the server.
        }
        return result;
    }
}
