namespace Api.Contracts.Hrms;

/// <summary>
/// One POS branch as HRMS sees it: a Store or Bazaar (never the Commissary, which HRMS manages
/// itself). The field names match the cashier-sales rows so HRMS can join the two on branchId.
/// </summary>
public class HrmsBranchItem
{
    public int BranchId { get; set; }
    public string BranchName { get; set; } = string.Empty;
    /// <summary>Store or Bazaar.</summary>
    public string BranchType { get; set; } = string.Empty;
    /// <summary>False once the branch is closed. Branches are never deleted.</summary>
    public bool IsActive { get; set; }
}

/// <summary>Body of GET api-pos/integrations/hrms/branches: every store and bazaar, closed ones included.</summary>
public class HrmsBranchListResponse
{
    public DateTime GeneratedAt { get; set; }
    public List<HrmsBranchItem> Branches { get; set; } = new();
}

/// <summary>What changed, sent with the full list on HRMS's POST /api/pos/branches/changed.</summary>
public class HrmsBranchChangeDto
{
    /// <summary>Null for a "resync" from the Sync branches button.</summary>
    public int? BranchId { get; set; }
    /// <summary>added, renamed, retyped, closed, reopened or resync.</summary>
    public string Kind { get; set; } = string.Empty;
}

/// <summary>Body POS sends to HRMS when a store or bazaar changes: the change plus the full list.</summary>
public class HrmsBranchesChangedRequest
{
    public DateTime SentAt { get; set; }
    public HrmsBranchChangeDto Change { get; set; } = new();
    public List<HrmsBranchItem> Branches { get; set; } = new();
}

/// <summary>
/// How a call to HRMS went: ok, failed, off (HRMS_API_BASE_URL or HRMS_API_KEY not set) or
/// skipped (the save changed nothing HRMS cares about). Also the value of the X-Hrms-Sync header.
/// </summary>
public class HrmsSyncResult
{
    public const string Ok = "ok";
    public const string Failed = "failed";
    public const string Off = "off";
    public const string Skipped = "skipped";

    public string Status { get; set; } = Skipped;
    public string Message { get; set; } = string.Empty;
    public int BranchCount { get; set; }
    /// <summary>For a staff reassignment: what HRMS did (see <see cref="HrmsStaffOutcome"/>); null otherwise.</summary>
    public string? Outcome { get; set; }
}

/// <summary>
/// Body POS sends to HRMS's POST /api/pos/staff/reassigned when a staff member's branch changes in POS.
/// Only sent when the new branch is a Store or Bazaar (HRMS has a workplace for it).
/// </summary>
public class HrmsStaffReassignedRequest
{
    public DateTime SentAt { get; set; }
    /// <summary>The staff member's Enterprise Portal user id, the same id HRMS links to an Employee.</summary>
    public string PortalUserId { get; set; } = string.Empty;
    /// <summary>The branch they work at now.</summary>
    public int BranchId { get; set; }
    /// <summary>The branch they were assigned to before, or null when they had none.</summary>
    public int? PreviousBranchId { get; set; }
    /// <summary>When the new assignment was saved (UTC). HRMS dates the employment change from it.</summary>
    public DateTime AssignedAt { get; set; }
}

/// <summary>HRMS's answer to a staff reassignment. Any 2xx counts as delivered; the outcome says what HRMS did.</summary>
public static class HrmsStaffOutcome
{
    /// <summary>The linked Employee's workplace was changed.</summary>
    public const string Moved = "moved";
    /// <summary>The Employee was already at that workplace.</summary>
    public const string Unchanged = "unchanged";
    /// <summary>No Employee is linked to this POS account in HRMS.</summary>
    public const string NotLinked = "not-linked";
    /// <summary>HRMS has no workplace for the branch yet (Sync branches fixes it).</summary>
    public const string UnknownWorkplace = "unknown-workplace";
    /// <summary>The workplace is closed in HRMS.</summary>
    public const string ClosedWorkplace = "closed-workplace";
    /// <summary>The linked Employee has left (resigned, terminated or AWOL).</summary>
    public const string NotWorking = "not-working";
}
