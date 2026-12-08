using Api.Contracts.Hrms;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Applications.Services;

/// <summary>
/// The branch list HRMS gets, both from GET api-pos/integrations/hrms/branches and with every
/// change call, so the two can never disagree: every Store and Bazaar, closed ones included,
/// ordered by id. The Commissary is left out because HRMS manages the main kitchen itself.
/// </summary>
public class HrmsBranchListService
{
    private static readonly string[] BranchTypes = ["Store", "Bazaar"];

    private readonly PosDbContext _db;

    public HrmsBranchListService(PosDbContext db) => _db = db;

    public Task<List<HrmsBranchItem>> GetAsync(CancellationToken cancellationToken = default) =>
        _db.Locations
            .AsNoTracking()
            .Where(l => BranchTypes.Contains(l.LocationType))
            .OrderBy(l => l.LocationId)
            .Select(l => new HrmsBranchItem
            {
                BranchId = l.LocationId,
                BranchName = l.LocationName,
                BranchType = l.LocationType,
                IsActive = l.IsActive,
            })
            .ToListAsync(cancellationToken);
}
