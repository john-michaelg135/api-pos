namespace Applications.Services;

/// <summary>
/// The period a report or the owner's dashboard is compared with, in Philippine calendar dates.
/// <list type="bullet">
/// <item>A period that starts on the 1st of a month and runs more than one day is compared with
/// the same stretch of the months before it: month-to-date Dec 1–4 with Nov 1–4, last month
/// Nov 1–30 with Oct 1–31, quarter-to-date Oct 1–Dec 4 with Jul 1–Sep 4, year-to-date with the
/// same dates a year earlier. A period ending on a month's last day is compared up to the last
/// day of the matching month.</item>
/// <item>Any other period (a single day, or a range not starting on the 1st) is compared with
/// the days of equal length just before it.</item>
/// </list>
/// </summary>
public static class ComparisonPeriod
{
    public static (DateOnly From, DateOnly To) Of(DateOnly from, DateOnly to)
    {
        var months = WholeMonths(from, to);
        if (months > 0) return (from.AddMonths(-months), Shift(to, months));
        var previousTo = from.AddDays(-1);
        return (previousTo.AddDays(-(Length(from, to) - 1)), previousTo);
    }

    /// <summary>The date in the comparison period that matches <paramref name="date"/> in the period.</summary>
    public static DateOnly Match(DateOnly date, DateOnly from, DateOnly to)
    {
        var months = WholeMonths(from, to);
        return months > 0 ? Shift(date, months) : date.AddDays(-Length(from, to));
    }

    private static int Length(DateOnly from, DateOnly to) => to.DayNumber - from.DayNumber + 1;

    // Calendar months to step back, or 0 for a plain run of days.
    private static int WholeMonths(DateOnly from, DateOnly to) =>
        from.Day == 1 && to > from ? (to.Year - from.Year) * 12 + to.Month - from.Month + 1 : 0;

    // The same day `months` earlier; a month's last day maps to the earlier month's last day.
    private static DateOnly Shift(DateOnly date, int months)
    {
        var shifted = date.AddMonths(-months);
        return date.Day == DateTime.DaysInMonth(date.Year, date.Month)
            ? new DateOnly(shifted.Year, shifted.Month, DateTime.DaysInMonth(shifted.Year, shifted.Month))
            : shifted;
    }
}
