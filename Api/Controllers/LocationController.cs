using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Applications.Interfaces;
using Applications.Services;
using Api.Middlewares;
using Api.Contracts.Location;

namespace Api.Controllers;

[ApiController]
[Route("api-pos/locations")]
public class LocationController : ControllerBase
{
    // Tell the browser how the automatic branch sync went. SCMS: "ok" or "failed".
    // HRMS: "ok", "failed", "off" (not configured) or "skipped" (nothing HRMS uses changed).
    private const string ScmsSyncHeader = "X-Scms-Sync";
    private const string HrmsSyncHeader = "X-Hrms-Sync";
    // After a staff assignment: what HRMS did with the reassignment (moved, unchanged, not-linked, ...).
    private const string HrmsOutcomeHeader = "X-Hrms-Outcome";

    private readonly ILocationService _locationService;
    private readonly IPortalUserDirectory _portalUserDirectory;
    private readonly LocationSyncService _locationSync;

    public LocationController(
        ILocationService locationService,
        IPortalUserDirectory portalUserDirectory,
        LocationSyncService locationSync)
    {
        _locationService = locationService;
        _portalUserDirectory = portalUserDirectory;
        _locationSync = locationSync;
    }

    // After a branch is added or changed, send SCMS the updated list and tell HRMS if a store or
    // bazaar was added, renamed, retyped, closed or reopened. The save has already happened, so a
    // failure here only sets the headers; the "Sync branches" button retries.
    private async Task SyncBranchesAsync(BranchState? before, LocationResponseDto after)
    {
        var change = HrmsBranchChange.From(before,
            new BranchState(after.LocationId, after.LocationName, after.LocationType, after.IsActive));
        var report = await _locationSync.SyncAllAsync(change, HttpContext.RequestAborted);
        Response.Headers[ScmsSyncHeader] = report.Scms.Success ? "ok" : "failed";
        Response.Headers[HrmsSyncHeader] = report.Hrms.Status;
    }

    // Reads the Portal staff directory, timed as Server-Timing "directory" (issue #84): the session check's
    // "portal" entry doesn't include it, so without this the wait only shows inside "app".
    private async Task<IReadOnlyList<PortalPosUser>> ListStaffAsync(CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            return await _portalUserDirectory.ListEligiblePosUsersAsync(cancellationToken);
        }
        finally
        {
            RequestTimings.For(HttpContext)?.RecordDirectory(System.Diagnostics.Stopwatch.GetElapsedTime(started));
        }
    }

    // Everyone with POS access, by Portal user id; their roles decide the one-per-role limit.
    private async Task<IReadOnlyDictionary<string, PortalPosUser>> StaffByIdAsync()
    {
        var staff = await ListStaffAsync(HttpContext.RequestAborted);
        return staff.GroupBy(user => user.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
    }

    private ObjectResult DirectoryUnavailable() =>
        StatusCode(StatusCodes.Status503ServiceUnavailable, new
        {
            message = "The read-only Enterprise Portal staff directory is not configured for api-pos.",
        });

    // GET api-pos/locations
    [HttpGet]
    [ProducesResponseType(typeof(List<LocationResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAllLocations()
    {
        var locations = await _locationService.GetAllLocationsAsync();
        var user = HttpContext.GetCurrentUser();
        if (user is { IsSuperUser: false })
        {
            locations = locations
                .Where(location => user.LocationIds.Contains(location.LocationId))
                .ToList();
        }

        return Ok(locations);
    }

    // POST api-pos/locations
    [HttpPost]
    [ProducesResponseType(typeof(LocationResponseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateLocation([FromBody] CreateLocationDto dto)
    {
        if (dto == null) return BadRequest("Location data is required.");
        if (string.IsNullOrWhiteSpace(dto.LocationName)) return BadRequest("Location name is required.");

        var location = await _locationService.CreateLocationAsync(dto);
        await SyncBranchesAsync(before: null, location);
        return CreatedAtAction(nameof(GetAllLocations), null, location);
    }

    // PUT api-pos/locations/{locationId}
    [HttpPut("{locationId:int}")]
    [ProducesResponseType(typeof(LocationResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> UpdateLocation(int locationId, [FromBody] UpdateLocationDto dto)
    {
        if (dto == null) return BadRequest("Update data is required.");

        try
        {
            // Turning "Allow multiple employees" off checks the roster's roles, which the Portal owns.
            var staff = dto.AllowMultipleEmployees == false ? await StaffByIdAsync() : null;
            var before = await _locationSync.SnapshotAsync(locationId, HttpContext.RequestAborted);
            var location = await _locationService.UpdateLocationAsync(locationId, dto, staff);
            if (location == null) return NotFound("Location not found.");
            await SyncBranchesAsync(before, location);
            return Ok(location);
        }
        catch (PortalDirectoryNotConfiguredException)
        {
            return DirectoryUnavailable();
        }
        catch (RosterLimitException ex)
        {
            return Conflict(new { message = ex.Message, conflicts = ex.Conflicts });
        }
    }

    // POST api-pos/locations/sync-to-scms
    // Sends every location to SCMS now (first sync, or a retry after a failed automatic push).
    [HttpPost("sync-to-scms")]
    [ProducesResponseType(typeof(Api.Contracts.Scms.ScmsLocationSyncResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(Api.Contracts.Scms.ScmsLocationSyncResult), StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> SyncToScms()
    {
        if (PosRoleAuthorization.RequireAdministrator(HttpContext) is { } denied) return denied;

        var result = await _locationSync.PushAllAsync(HttpContext.RequestAborted);
        return result.Success ? Ok(result) : StatusCode(StatusCodes.Status502BadGateway, result);
    }

    // POST api-pos/locations/sync
    // The "Sync branches" button: every location to SCMS and a full "resync" to HRMS, together.
    // 200 unless every system that is configured failed (502). An unconfigured HRMS is "off", not a failure.
    [HttpPost("sync")]
    [ProducesResponseType(typeof(LocationSyncReport), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(LocationSyncReport), StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> SyncBranches()
    {
        if (PosRoleAuthorization.RequireAdministrator(HttpContext) is { } denied) return denied;

        var report = await _locationSync.SyncAllAsync(
            new Api.Contracts.Hrms.HrmsBranchChangeDto { Kind = HrmsBranchChange.Resync },
            HttpContext.RequestAborted);
        var hrmsFailed = report.Hrms.Status == Api.Contracts.Hrms.HrmsSyncResult.Failed;
        var hrmsOff = report.Hrms.Status == Api.Contracts.Hrms.HrmsSyncResult.Off;
        var allFailed = !report.Scms.Success && (hrmsFailed || hrmsOff);
        return allFailed ? StatusCode(StatusCodes.Status502BadGateway, report) : Ok(report);
    }

    // ── User → location assignments ──

    // GET api-pos/locations/user-locations
    [HttpGet("user-locations")]
    [ProducesResponseType(typeof(List<UserLocationResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAllUserLocations()
    {
        var assignments = await _locationService.GetAllUserLocationsAsync();
        return Ok(assignments);
    }

    // GET api-pos/locations/staff
    [HttpGet("staff")]
    public async Task<IActionResult> GetStaff(CancellationToken cancellationToken)
    {
        IReadOnlyList<PortalPosUser> staff;
        try
        {
            staff = await ListStaffAsync(cancellationToken);
        }
        catch (PortalDirectoryNotConfiguredException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                message = "The read-only Enterprise Portal staff directory is not configured for api-pos.",
            });
        }

        var assignments = await _locationService.GetAllUserLocationsAsync();
        var assignmentsByUser = assignments
            .GroupBy(assignment => assignment.AuthUserId)
            .ToDictionary(group => group.Key, group => group.ToArray());

        return Ok(new
        {
            users = staff.Select(user => new
            {
                authUserId = user.Id,
                user.Username,
                fullName = $"{user.FirstName} {user.LastName}".Trim(),
                user.Email,
                user.Role,
                locations = assignmentsByUser.GetValueOrDefault(user.Id) ?? [],
            }),
        });
    }

    // GET api-pos/locations/mine
    [HttpGet("mine")]
    public async Task<IActionResult> GetMyLocations()
    {
        var user = HttpContext.GetCurrentUser();
        if (user?.PortalUserId is not { Length: > 0 } userId)
        {
            return Unauthorized(new { message = "A valid Enterprise Portal user is required." });
        }

        if (user.IsSuperUser)
        {
            return Ok(new { scope = "all", locations = Array.Empty<UserLocationResponseDto>() });
        }

        var locations = await _locationService.GetUserLocationsAsync(userId);
        return Ok(new
        {
            scope = "assigned",
            locations = locations.Select(location => new
            {
                location.LocationId,
                location.LocationName,
                location.LocationType,
                location.IsPrimary,
            }),
        });
    }

    // GET api-pos/locations/user-locations/{authUserId}
    [HttpGet("user-locations/{authUserId}")]
    [ProducesResponseType(typeof(List<UserLocationResponseDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetUserLocations(string authUserId)
    {
        if (string.IsNullOrWhiteSpace(authUserId)) return BadRequest("A user id is required.");
        var assignments = await _locationService.GetUserLocationsAsync(authUserId);
        return Ok(assignments);
    }

    // POST api-pos/locations/user-locations
    [HttpPost("user-locations")]
    [ProducesResponseType(typeof(UserLocationResponseDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> AssignUserLocation([FromBody] AssignUserLocationDto dto)
    {
        if (dto == null) return BadRequest("Assignment data is required.");
        if (string.IsNullOrWhiteSpace(dto.AuthUserId)) return BadRequest("A user id is required.");
        if (dto.LocationId <= 0) return BadRequest("A valid locationId is required.");

        var assignedBy = HttpContext.GetCurrentUser()?.PortalUserId;
        if (string.IsNullOrWhiteSpace(assignedBy))
        {
            return Unauthorized(new { message = "A valid Enterprise Portal user is required." });
        }

        try
        {
            var targetUser = await _portalUserDirectory.FindEligiblePosUserAsync(
                dto.AuthUserId,
                HttpContext.RequestAborted);
            if (targetUser is null)
            {
                return BadRequest(new { message = "Select an active user with POS access." });
            }

            var location = await _locationService.GetLocationForAssignmentAsync(dto.LocationId);
            if (location is null)
            {
                return BadRequest(new { message = "Select an active location." });
            }

            dto.AssignedBy = assignedBy;
            dto.IsPrimary = true;
            var staffName = $"{targetUser.FirstName} {targetUser.LastName}".Trim();
            var before = (await _locationService.GetUserLocationsAsync(dto.AuthUserId)).Select(a => a.LocationId).ToList();
            var assignment = await _locationService.AssignUserLocationAsync(
                dto, string.IsNullOrWhiteSpace(staffName) ? targetUser.Username : staffName, await StaffByIdAsync());

            // The assignment is saved. Tell HRMS the person works somewhere else now; a failure only
            // sets the headers (HRMS also flags "Sales at a different branch" as a fallback).
            var hrms = await _locationSync.NotifyHrmsStaffAsync(
                HrmsStaffMove.From(dto.AuthUserId, before, location, DateTime.UtcNow), HttpContext.RequestAborted);
            Response.Headers[HrmsSyncHeader] = hrms.Status;
            if (hrms.Outcome is { Length: > 0 } outcome) Response.Headers[HrmsOutcomeHeader] = outcome;
            return CreatedAtAction(nameof(GetUserLocations), new { authUserId = dto.AuthUserId }, assignment);
        }
        catch (PortalDirectoryNotConfiguredException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                message = "The read-only Enterprise Portal staff directory is not configured for api-pos.",
            });
        }

        catch (RosterLimitException ex)
        {
            return Conflict(new { message = ex.Message, conflicts = ex.Conflicts });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    // DELETE api-pos/locations/user-locations/{id}
    [HttpDelete("user-locations/{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UnassignUserLocation(int id)
    {
        var removed = await _locationService.UnassignUserLocationAsync(id);
        if (!removed) return NotFound("Assignment not found.");
        return NoContent();
    }
}
