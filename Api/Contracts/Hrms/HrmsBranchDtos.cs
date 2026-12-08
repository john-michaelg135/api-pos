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
}
