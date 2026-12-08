namespace Api.Contracts.Location;

/// <summary>
/// Employees who share a role at a branch that takes one employee per role. Returned with a 409 when an
/// assignment would add a second one, or when turning off "Allow multiple employees" while they are assigned.
/// </summary>
public class RosterConflictDto
{
    public string Role { get; set; } = string.Empty;
    public List<RosterEmployeeDto> Employees { get; set; } = [];
}

public class RosterEmployeeDto
{
    public int AssignmentId { get; set; }
    public string AuthUserId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}
