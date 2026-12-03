namespace Domains.Entities;

/// <summary>
/// The one Senior/PWD discount rule, set by a manager in Product Management → Pricing Configuration.
/// Same contract as CRMS's <c>crms.senior_pwd_discount_settings</c>: <see cref="DiscountHundredths"/> is a
/// percentage times 100 (500 = 5%) or centavos, by <see cref="DiscountKind"/>; the limit is centavos per period.
/// </summary>
public class SeniorPwdDiscountSetting
{
    /// <summary>Always 1: the table holds a single row.</summary>
    public int Id { get; set; } = 1;
    public string DiscountKind { get; set; } = "percent"; // percent | pesos
    public long DiscountHundredths { get; set; } = 500;
    public long LimitInCentavos { get; set; } = 12500;
    public string LimitPer { get; set; } = "week";        // day | week | month
    public string? ChangedById { get; set; }
    public string? ChangedByName { get; set; }
    public DateTime? ChangedAt { get; set; }
}
