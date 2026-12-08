using Api.Contracts.Hrms;

namespace Applications.Services;

/// <summary>The parts of a location HRMS cares about, before or after a save.</summary>
public sealed record BranchState(int LocationId, string Name, string Type, bool IsActive);

/// <summary>
/// Decides whether a location save is news for HRMS. HRMS only sees stores and bazaars, and only
/// their name, type and active flag, so a Commissary edit or an "Allow multiple employees" toggle
/// is not sent. A location that stops being a store or bazaar is "closed" as far as HRMS knows.
/// </summary>
public static class HrmsBranchChange
{
    public const string Added = "added";
    public const string Renamed = "renamed";
    public const string Retyped = "retyped";
    public const string Closed = "closed";
    public const string Reopened = "reopened";
    public const string Resync = "resync";

    public static bool IsHrmsBranch(string? locationType) =>
        string.Equals(locationType, "Store", StringComparison.OrdinalIgnoreCase)
        || string.Equals(locationType, "Bazaar", StringComparison.OrdinalIgnoreCase);

    /// <summary>The change to tell HRMS about, or null when there is nothing to tell. <paramref name="before"/> is null for a new location.</summary>
    public static HrmsBranchChangeDto? From(BranchState? before, BranchState after)
    {
        var isBranch = IsHrmsBranch(after.Type);
        var wasBranch = before is not null && IsHrmsBranch(before.Type);

        if (!wasBranch && !isBranch) return null;
        if (!wasBranch) return Change(after, Added);
        if (!isBranch) return Change(after, Closed);

        // Both before and after are stores or bazaars; the most significant change wins.
        if (before!.IsActive != after.IsActive) return Change(after, after.IsActive ? Reopened : Closed);
        if (!string.Equals(before.Name, after.Name, StringComparison.Ordinal)) return Change(after, Renamed);
        if (!string.Equals(before.Type, after.Type, StringComparison.OrdinalIgnoreCase)) return Change(after, Retyped);
        return null;
    }

    private static HrmsBranchChangeDto Change(BranchState state, string kind) =>
        new() { BranchId = state.LocationId, Kind = kind };
}
