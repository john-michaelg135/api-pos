using Api.Contracts.Hrms;
using Api.Contracts.Scms;
using Infrastructures.Externals;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Applications.Services;

/// <summary>
/// Keeps the other systems' copies of POS's branches current.
/// <list type="bullet">
/// <item><b>SCMS</b> gets every location (stores, bazaars and the Commissary), switched-off ones
/// included with isActive = false, after each branch change and from the Sync branches button.</item>
/// <item><b>HRMS</b> gets only stores and bazaars (it manages the main kitchen and offices itself),
/// and only when one is added, renamed, retyped, closed or reopened, plus a "resync" from the button.
/// It is also told when a staff member is reassigned to a store or bazaar. See HRMS-BRANCH-SYNC.md.</item>
/// </list>
/// Neither call throws, so a branch save never fails because another system is down.
/// </summary>
public class LocationSyncService
{
    private readonly PosDbContext _db;
    private readonly ScmsApiClient _scms;
    private readonly HrmsApiClient _hrms;
    private readonly HrmsBranchListService _hrmsBranches;
    private readonly ILogger<LocationSyncService> _logger;

    public LocationSyncService(PosDbContext db, ScmsApiClient scms, HrmsApiClient hrms,
        HrmsBranchListService hrmsBranches, ILogger<LocationSyncService> logger)
    {
        _db = db;
        _scms = scms;
        _hrms = hrms;
        _hrmsBranches = hrmsBranches;
        _logger = logger;
    }

    /// <summary>A location's name, type and active flag as saved now; null when it doesn't exist.</summary>
    public Task<BranchState?> SnapshotAsync(int locationId, CancellationToken cancellationToken = default) =>
        _db.Locations
            .AsNoTracking()
            .Where(l => l.LocationId == locationId)
            .Select(l => new BranchState(l.LocationId, l.LocationName, l.LocationType, l.IsActive))
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>Sends every location to SCMS (unchanged contract: POST /api/pos/locations/sync).</summary>
    public async Task<ScmsLocationSyncResult> PushAllAsync(CancellationToken cancellationToken = default) =>
        await SendToScmsAsync(await LoadScmsListAsync(cancellationToken), cancellationToken);

    /// <summary>
    /// Tells HRMS about a change, with the full store and bazaar list. A null change means the
    /// save changed nothing HRMS cares about: nothing is sent and the result is "skipped".
    /// </summary>
    public async Task<HrmsSyncResult> NotifyHrmsAsync(HrmsBranchChangeDto? change, CancellationToken cancellationToken = default)
    {
        if (Unsent(change) is { } early) return early;
        return await SendToHrmsAsync(change!, await _hrmsBranches.GetAsync(cancellationToken), cancellationToken);
    }

    /// <summary>
    /// After a branch save or from the Sync branches button: SCMS gets its push and HRMS the change.
    /// Both lists are read first (one DbContext can't run two queries at once), then the two calls
    /// go out together, so a slow or down system never delays or blocks the other.
    /// </summary>
    public async Task<LocationSyncReport> SyncAllAsync(HrmsBranchChangeDto? hrmsChange, CancellationToken cancellationToken = default)
    {
        var scmsList = await LoadScmsListAsync(cancellationToken);
        var hrmsEarly = Unsent(hrmsChange);
        var hrmsList = hrmsEarly is null ? await _hrmsBranches.GetAsync(cancellationToken) : null;

        var scmsTask = SendToScmsAsync(scmsList, cancellationToken);
        var hrmsTask = hrmsEarly is null
            ? SendToHrmsAsync(hrmsChange!, hrmsList!, cancellationToken)
            : Task.FromResult(hrmsEarly);
        await Task.WhenAll(scmsTask, hrmsTask);

        return new LocationSyncReport { Scms = scmsTask.Result, Hrms = hrmsTask.Result };
    }

    /// <summary>
    /// Tells HRMS a staff member was reassigned (HRMS-BRANCH-SYNC.md, section 5). A null move means the
    /// assignment is nothing HRMS uses (same branch, or the Commissary): "skipped". Never throws.
    /// </summary>
    public async Task<HrmsSyncResult> NotifyHrmsStaffAsync(HrmsStaffReassignedRequest? move, CancellationToken cancellationToken = default)
    {
        if (move is null)
            return new HrmsSyncResult { Status = HrmsSyncResult.Skipped, Message = "Nothing HRMS uses changed." };
        if (!_hrms.IsConfigured)
            return new HrmsSyncResult { Status = HrmsSyncResult.Off, Message = "HRMS sync is not configured." };

        var (failure, outcome) = await _hrms.NotifyStaffReassignedAsync(move, cancellationToken);
        if (failure is not null)
        {
            _logger.LogWarning("Staff reassignment to branch {BranchId} not sent to HRMS: {Reason}", move.BranchId, failure);
            return new HrmsSyncResult { Status = HrmsSyncResult.Failed, Message = failure };
        }

        return new HrmsSyncResult
        {
            Status = HrmsSyncResult.Ok,
            Outcome = outcome,
            Message = outcome switch
            {
                HrmsStaffOutcome.Moved => "HRMS moved the employee to this branch.",
                HrmsStaffOutcome.Unchanged => "HRMS already had the employee at this branch.",
                HrmsStaffOutcome.NotLinked => "HRMS has no employee linked to this POS account.",
                HrmsStaffOutcome.UnknownWorkplace => "HRMS doesn't have this branch yet. Use Sync branches, then assign again.",
                HrmsStaffOutcome.ClosedWorkplace => "This branch is closed in HRMS.",
                HrmsStaffOutcome.NotWorking => "The linked employee has left, so HRMS kept their record as it was.",
                _ => "Sent to HRMS.",
            },
        };
    }

    private Task<List<ScmsLocationItem>> LoadScmsListAsync(CancellationToken cancellationToken) =>
        _db.Locations
            .AsNoTracking()
            .OrderBy(l => l.LocationId)
            .Select(l => new ScmsLocationItem
            {
                LocationId = l.LocationId,
                LocationName = l.LocationName,
                Address = string.Empty,
                IsActive = l.IsActive,
            })
            .ToListAsync(cancellationToken);

    private async Task<ScmsLocationSyncResult> SendToScmsAsync(List<ScmsLocationItem> locations, CancellationToken cancellationToken)
    {
        var failure = await _scms.SyncLocationsAsync(new ScmsLocationSyncRequest { Locations = locations }, cancellationToken);
        if (failure is not null)
        {
            _logger.LogWarning("Branch sync to SCMS failed: {Reason}", failure);
            return new ScmsLocationSyncResult { Success = false, LocationCount = locations.Count, Message = failure };
        }

        return new ScmsLocationSyncResult
        {
            Success = true,
            LocationCount = locations.Count,
            Message = $"Sent {locations.Count} locations to SCMS.",
        };
    }

    // The result when nothing should go to HRMS, or null when the call should be made.
    private HrmsSyncResult? Unsent(HrmsBranchChangeDto? change)
    {
        if (change is null)
            return new HrmsSyncResult { Status = HrmsSyncResult.Skipped, Message = "Nothing HRMS uses changed." };
        if (!_hrms.IsConfigured)
            return new HrmsSyncResult { Status = HrmsSyncResult.Off, Message = "HRMS sync is not configured." };
        return null;
    }

    private async Task<HrmsSyncResult> SendToHrmsAsync(HrmsBranchChangeDto change, List<HrmsBranchItem> branches, CancellationToken cancellationToken)
    {
        var failure = await _hrms.NotifyBranchesChangedAsync(new HrmsBranchesChangedRequest
        {
            SentAt = DateTime.UtcNow,
            Change = change,
            Branches = branches,
        }, cancellationToken);

        if (failure is not null)
        {
            _logger.LogWarning("Branch change ({Kind}) to HRMS failed: {Reason}", change.Kind, failure);
            return new HrmsSyncResult { Status = HrmsSyncResult.Failed, Message = failure, BranchCount = branches.Count };
        }

        return new HrmsSyncResult
        {
            Status = HrmsSyncResult.Ok,
            Message = $"Sent {branches.Count} branches to HRMS.",
            BranchCount = branches.Count,
        };
    }
}

/// <summary>What happened on each side of a branch sync.</summary>
public class LocationSyncReport
{
    public ScmsLocationSyncResult Scms { get; set; } = new();
    public HrmsSyncResult Hrms { get; set; } = new();
}
