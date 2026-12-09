using Api.Contracts.Hrms;
using Api.Contracts.Location;

namespace Applications.Services;

/// <summary>
/// Decides whether a staff assignment is news for HRMS. HRMS only knows stores and bazaars as
/// workplaces, so an assignment to the Commissary is not sent (HRMS records kitchen staff under its
/// own site). Re-saving the branch someone already has is not sent either. Removing an assignment
/// is never sent: being unassigned in POS doesn't mean the person stopped working at that place.
/// </summary>
public static class HrmsStaffMove
{
    /// <summary>
    /// The reassignment to tell HRMS about, or null when there is nothing to tell.
    /// <paramref name="beforeLocationIds"/> are the branches the person was assigned to before the save.
    /// </summary>
    public static HrmsStaffReassignedRequest? From(string portalUserId, IReadOnlyCollection<int> beforeLocationIds,
        LocationResponseDto now, DateTime assignedAt)
    {
        if (string.IsNullOrWhiteSpace(portalUserId)) return null;
        if (!HrmsBranchChange.IsHrmsBranch(now.LocationType)) return null;
        if (beforeLocationIds.Count == 1 && beforeLocationIds.Contains(now.LocationId)) return null;

        int? previous = beforeLocationIds.Where(id => id != now.LocationId).Select(id => (int?)id).FirstOrDefault();
        return new HrmsStaffReassignedRequest
        {
            SentAt = DateTime.UtcNow,
            PortalUserId = portalUserId,
            BranchId = now.LocationId,
            PreviousBranchId = previous,
            AssignedAt = assignedAt,
        };
    }
}
