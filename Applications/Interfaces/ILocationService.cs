using Api.Contracts.Location;

namespace Applications.Interfaces;

public interface ILocationService
{
    Task<LocationResponseDto> CreateLocationAsync(CreateLocationDto dto);
    Task<List<LocationResponseDto>> GetAllLocationsAsync();
    Task<LocationResponseDto?> UpdateLocationAsync(int locationId, UpdateLocationDto dto,
        IReadOnlyDictionary<string, PortalPosUser>? staff = null);

    // ── User → location assignments ──
    Task<List<UserLocationResponseDto>> GetAllUserLocationsAsync();
    Task<List<UserLocationResponseDto>> GetUserLocationsAsync(string authUserId);
    Task<LocationResponseDto?> GetLocationForAssignmentAsync(int locationId);
    Task<UserLocationResponseDto> AssignUserLocationAsync(AssignUserLocationDto dto, string? staffDisplayName = null,
        IReadOnlyDictionary<string, PortalPosUser>? staff = null);
    Task<bool> UnassignUserLocationAsync(int id);
}

/// <summary>
/// The branch takes one employee per role and the change would leave two in the same role.
/// Nothing was saved.
/// </summary>
public sealed class RosterLimitException(string locationName, IReadOnlyList<RosterConflictDto> conflicts, bool disabling)
    : InvalidOperationException(disabling
        ? $"{locationName} has more than one employee in the same role. Remove or reassign them before turning off \"Allow multiple employees\"."
        : $"{locationName} already has a {conflicts.FirstOrDefault()?.Role ?? "staff member"} assigned. Turn on \"Allow multiple employees\" for this branch, or move that employee first.")
{
    public IReadOnlyList<RosterConflictDto> Conflicts { get; } = conflicts;
}
