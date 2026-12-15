namespace Domains.Entities;

/// <summary>
/// web-pos#164: the one row of POS-wide settings a General Manager (or a Manager they granted) changes on
/// Manage → Settings. Null means "not set here": the deployment's environment value still applies, so the
/// first deploy changes nothing until someone saves.
/// </summary>
public class PosSetting
{
    /// <summary>Always 1: the table holds a single row.</summary>
    public int Id { get; set; } = 1;

    /// <summary>The least an institutional order may weigh, in whole kilograms (null: NEXT_PUBLIC_INSTITUTIONAL_MIN_WEIGHT_KG, else 20).</summary>
    public int? InstitutionalMinWeightKg { get; set; }

    /// <summary>The store-wide low-stock level in units (null: NEXT_PUBLIC_LOW_STOCK_THRESHOLD, else 50; 0 turns it off).</summary>
    public int? LowStockThreshold { get; set; }

    /// <summary>
    /// The Manila weekdays the 10 PM Sales Summary is submitted on, as bits: Monday = 1, Tuesday = 2 … Sunday = 64.
    /// 127 (every day) is the behaviour before this setting existed; 0 turns automatic submission off.
    /// </summary>
    public int ReportDays { get; set; } = ReportWeekdays.All;

    /// <summary>The last Manila date the scheduler has decided on, so a day turned on later is never caught up.</summary>
    public DateOnly? ReportScheduleEvaluatedThrough { get; set; }

    public string? ChangedById { get; set; }
    public string? ChangedByName { get; set; }
    public DateTime? ChangedAt { get; set; }
}

/// <summary>One successful change to the automatic Sales Summary days (web-pos#164), kept for the Reports history.</summary>
public class ReportScheduleChange
{
    public long Id { get; set; }
    public string ActorId { get; set; } = string.Empty;
    public string ActorName { get; set; } = string.Empty;
    public string? ActorRole { get; set; }
    public DateTime ChangedAt { get; set; }
    public int PreviousDays { get; set; }
    public int NewDays { get; set; }
}

/// <summary>
/// The Manage → Settings subtabs a General Manager granted one Manager (web-pos#164). One row per Manager;
/// no row means no access. Grants are per person and company-wide, never per branch.
/// </summary>
public class ManageAccessGrant
{
    /// <summary>The Manager's Enterprise Portal user id.</summary>
    public string PortalUserId { get; set; } = string.Empty;
    public string StaffName { get; set; } = string.Empty;

    /// <summary>Comma-separated subtab keys, such as "orders,pricing".</summary>
    public string Subtabs { get; set; } = string.Empty;

    public string GrantedById { get; set; } = string.Empty;
    public string GrantedByName { get; set; } = string.Empty;
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Monday-first weekday bits for <see cref="PosSetting.ReportDays"/>.</summary>
public static class ReportWeekdays
{
    public const int All = 127;

    /// <summary>Monday first, as the page shows them.</summary>
    public static readonly DayOfWeek[] Order =
    [
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
        DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday,
    ];

    public static int Bit(DayOfWeek day) => 1 << Array.IndexOf(Order, day);

    public static bool Includes(int days, DayOfWeek day) => (days & Bit(day)) != 0;

    public static bool Includes(int days, DateOnly date) => Includes(days, date.DayOfWeek);

    public static int From(IEnumerable<DayOfWeek> days) => days.Aggregate(0, (bits, day) => bits | Bit(day));

    public static DayOfWeek[] ToDays(int days) => Order.Where(day => Includes(days, day)).ToArray();

    /// <summary>"Monday, Wednesday and Friday", "Every day" or "No days".</summary>
    public static string Describe(int days)
    {
        if ((days & All) == All) return "Every day";
        var names = ToDays(days).Select(day => day.ToString()).ToArray();
        return names.Length switch
        {
            0 => "No days",
            1 => names[0],
            _ => $"{string.Join(", ", names[..^1])} and {names[^1]}",
        };
    }
}
