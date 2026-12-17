using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Applications.SeniorPwd;

/// <summary>
/// The Senior/PWD discount rule. A port of CRMS <c>features/management/senior-pwd-discount-format.ts</c>:
/// same contract, same checks and the same wording, so a manager sees the same thing on either screen.
/// <see cref="Hundredths"/> is a percentage times 100 (500 = 5%) or centavos, by <see cref="Kind"/>.
/// </summary>
public sealed record SeniorPwdDiscountRule(string Kind, long Hundredths, long LimitInCentavos, string Per)
{
    public const string Percent = "percent";
    public const string Pesos = "pesos";
    public static readonly IReadOnlyList<string> Kinds = [Percent, Pesos];
    public static readonly IReadOnlyList<string> Periods = ["day", "week", "month"];

    /// <summary>₱1,000,000, CRMS's MAX_THRESHOLD_IN_CENTAVOS.</summary>
    public const long MaxInCentavos = 100_000_000;

    /// <summary>CRMS's seeded rule: 5% off one item, up to ₱125 per week.</summary>
    public static readonly SeniorPwdDiscountRule Default = new(Percent, 500, 12_500, "week");

    /// <summary>"5% off, up to ₱125 per week".</summary>
    public string Describe()
    {
        var off = Kind == Percent
            ? $"{(Hundredths / 100m).ToString("0.##", CultureInfo.InvariantCulture)}%"
            : PesosText(Hundredths);
        return $"{off} off, up to {PesosText(LimitInCentavos)} per {Per}";
    }

    /// <summary>"₱1,500" or "₱125.50", as CRMS's pesos().</summary>
    public static string PesosText(long centavos) =>
        "₱" + (centavos / 100m).ToString(centavos % 100 != 0 ? "#,##0.00" : "#,##0", CultureInfo.InvariantCulture);

    private static readonly Regex Amount = new(@"^(\d{1,3}(,\d{3})+|\d+)(\.\d{1,2})?$", RegexOptions.CultureInvariant);

    /// <summary>A positive amount with up to two decimals ("1,500", "₱125.50", "5") in hundredths, or null.</summary>
    private static long? ToHundredths(JsonElement? value)
    {
        string text = value?.ValueKind switch
        {
            JsonValueKind.String => value.Value.GetString()!.Trim(),
            JsonValueKind.Number => value.Value.GetRawText(),
            _ => "",
        };
        if (text.StartsWith('₱')) text = text[1..].TrimStart();
        if (!Amount.IsMatch(text)) return null;
        var number = decimal.Parse(text.Replace(",", ""), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        return number > MaxInCentavos ? long.MaxValue / 2 : (long)Math.Round(number * 100m, MidpointRounding.AwayFromZero);
    }

    private static string? Text(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    /// <summary>Parses a form submission (<c>kind</c>, <c>amount</c>, <c>limit</c>, <c>per</c>), refusing anything out of range in plain words.</summary>
    public static SeniorPwdRuleResult Parse(JsonElement? kindValue, JsonElement? amountValue, JsonElement? limitValue, JsonElement? perValue)
    {
        var kind = Kinds.FirstOrDefault(k => k == Text(kindValue));
        if (kind is null) return SeniorPwdRuleResult.Fail("Choose whether the discount is a percentage or an amount in pesos.");
        var per = Periods.FirstOrDefault(p => p == Text(perValue));
        if (per is null) return SeniorPwdRuleResult.Fail("Choose whether the limit is per day, week or month.");

        var amount = ToHundredths(amountValue);
        if (amount is null)
            return SeniorPwdRuleResult.Fail(kind == Percent
                ? "Enter the discount as a percentage such as 5 or 7.5."
                : "Enter the discount in whole pesos such as 30.");
        // POS only: discounts are given in whole pesos so the drawer never runs centavos short or over.
        if (kind == Pesos && amount % 100 != 0) return SeniorPwdRuleResult.Fail("Enter the discount in whole pesos such as 30.");
        if (amount <= 0) return SeniorPwdRuleResult.Fail("The discount must be more than zero.");
        if (kind == Percent && amount > 10_000) return SeniorPwdRuleResult.Fail("A percentage discount can be at most 100%.");
        if (kind == Pesos && amount > MaxInCentavos) return SeniorPwdRuleResult.Fail($"The discount can be at most {PesosText(MaxInCentavos)}.");

        var limit = ToHundredths(limitValue);
        if (limit is null || limit % 100 != 0) return SeniorPwdRuleResult.Fail("Enter the limit in whole pesos such as 1500.");
        if (limit <= 0) return SeniorPwdRuleResult.Fail("The limit must be more than ₱0.");
        if (limit > MaxInCentavos) return SeniorPwdRuleResult.Fail($"The limit can be at most {PesosText(MaxInCentavos)}.");
        if (kind == Pesos && amount > limit)
            return SeniorPwdRuleResult.Fail($"A discount of {PesosText(amount.Value)} is over the limit of {PesosText(limit.Value)} per {per}.");

        return SeniorPwdRuleResult.Ok(new SeniorPwdDiscountRule(kind, amount.Value, limit.Value, per));
    }

    /// <summary>The full benefit on one unit before any cap, rounded to the centavo (half away from zero).</summary>
    public decimal NominalDiscount(decimal unitPrice) => Kind == Percent
        ? Math.Round(unitPrice * Hundredths / 10_000m, 2, MidpointRounding.AwayFromZero)
        : Hundredths / 100m;

    public decimal Limit => LimitInCentavos / 100m;

    /// <summary>
    /// What one unit actually gets, set so the unit's price after the discount is a whole peso: the cashier
    /// collects exactly what the sale records, with no centavo short or over in the money audit.
    /// The nominal benefit is rounded to the nearest peso (₱9.95 → ₱10, ₱4.45 → ₱4; ₱7.50 → ₱8 in the customer's
    /// favour), then capped at the unit price and at what is left of the allowance. The allowance cap rounds down,
    /// so a customer never goes over the limit. The reason says which cap cut it, or null when none did.
    /// </summary>
    public (decimal Discount, decimal Nominal, string? Reason) Apply(decimal unitPrice, decimal remainingAllowance)
    {
        var nominal = NominalDiscount(unitPrice);
        var remaining = Math.Max(0m, remainingAllowance);
        if (remaining == 0m) return (0m, nominal, SeniorPwdReductionReasons.Exhausted);
        // A price with centavos (₱99.50) takes its centavos off with the discount, so what is paid is still whole.
        var cents = unitPrice - Math.Floor(unitPrice);
        var discount = Math.Max(0m, Math.Round(nominal - cents, 0, MidpointRounding.AwayFromZero) + cents);
        string? reason = null;
        if (discount > unitPrice) { discount = unitPrice; reason = SeniorPwdReductionReasons.Price; }
        if (discount > remaining)
        {
            discount = Math.Max(0m, Math.Floor(remaining - cents) + cents);
            reason = SeniorPwdReductionReasons.Allowance;
        }
        return (discount, nominal, reason);
    }
}

public static class SeniorPwdReductionReasons
{
    /// <summary>Cut to what was left of the allowance this period.</summary>
    public const string Allowance = "allowance";
    /// <summary>A fixed discount above the item's price: the item becomes free, no more.</summary>
    public const string Price = "price";
    /// <summary>Nothing left of the allowance this period.</summary>
    public const string Exhausted = "exhausted";

    public static string? Explain(string? reason, SeniorPwdDiscountRule rule) => reason switch
    {
        Allowance => $"Reduced to what is left of this customer's {SeniorPwdDiscountRule.PesosText(rule.LimitInCentavos)} {rule.Per}ly allowance.",
        Price => "Capped at the item's price.",
        Exhausted => $"This customer has used the full {SeniorPwdDiscountRule.PesosText(rule.LimitInCentavos)} allowance for this {rule.Per}.",
        _ => null,
    };
}

public sealed record SeniorPwdRuleResult(SeniorPwdDiscountRule? Rule, string? Reason)
{
    public bool IsOk => Rule is not null;
    public static SeniorPwdRuleResult Ok(SeniorPwdDiscountRule rule) => new(rule, null);
    public static SeniorPwdRuleResult Fail(string reason) => new(null, reason);
}

/// <summary>Allowance periods in business time (Philippines, UTC+8, no DST). Weeks start on Monday.</summary>
public static class SeniorPwdPeriods
{
    private static readonly TimeSpan Manila = TimeSpan.FromHours(8);

    /// <summary>The UTC start and end of the period containing <paramref name="utcNow"/>.</summary>
    public static (DateTime Start, DateTime End) Containing(string per, DateTime utcNow)
    {
        var local = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc) + Manila;
        DateTime startLocal, endLocal;
        switch (per)
        {
            case "day":
                startLocal = local.Date;
                endLocal = startLocal.AddDays(1);
                break;
            case "month":
                startLocal = new DateTime(local.Year, local.Month, 1);
                endLocal = startLocal.AddMonths(1);
                break;
            default: // week, Monday to Sunday
                var sinceMonday = ((int)local.DayOfWeek + 6) % 7;
                startLocal = local.Date.AddDays(-sinceMonday);
                endLocal = startLocal.AddDays(7);
                break;
        }
        return (DateTime.SpecifyKind(startLocal - Manila, DateTimeKind.Utc), DateTime.SpecifyKind(endLocal - Manila, DateTimeKind.Utc));
    }
}

public static class SeniorPwdIds
{
    public const string Senior = "Senior";
    public const string Pwd = "PWD";

    /// <summary>"Senior" or "PWD" from what the register sent, or null.</summary>
    public static string? NormalizeType(string? type) => type?.Trim().ToUpperInvariant() switch
    {
        "SENIOR" or "SENIOR CITIZEN" or "SC" => Senior,
        "PWD" => Pwd,
        _ => null,
    };

    private static readonly Regex Number = new(@"^[A-Za-z0-9][A-Za-z0-9 -]*$", RegexOptions.CultureInvariant);

    /// <summary>Letters, digits, hyphens and spaces, starting with a letter or digit: the storefront's ID rule.</summary>
    public static bool IsValidNumber(string idNumber) => Number.IsMatch(idNumber.Trim());

    /// <summary>The allowance key: the ID number upper-cased with only letters and digits, so "12-3456" and "123456" match.</summary>
    public static string Key(string idNumber) =>
        new(idNumber.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    public const int MaxVerificationUrlLength = 2048;

    /// <summary>
    /// web-pos#168: the optional link from the ID's QR code, trimmed, or null when none was given. Only an absolute
    /// http(s) address without a user name or password is kept; anything else is refused in plain words. The POS
    /// never opens or fetches it.
    /// </summary>
    public static string? NormalizeVerificationUrl(string? url)
    {
        var text = url?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (text.Length > MaxVerificationUrlLength)
            throw new InvalidOperationException($"The verification link can be at most {MaxVerificationUrlLength} characters.");
        if (text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            || !Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidOperationException("The verification link must be a web address starting with https:// or http://.");
        return text;
    }

    /// <summary>"••••4567": what receipts and screens other than checkout show of an ID number.</summary>
    public static string? Masked(string? idNumber)
    {
        if (string.IsNullOrWhiteSpace(idNumber)) return null;
        var key = Key(idNumber);
        return key.Length <= 4 ? "••••" : "••••" + key[^4..];
    }
}
