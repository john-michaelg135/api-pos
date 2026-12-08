namespace Domains.Entities;

public class Location
{
    public int LocationId { get; set; }
    public string LocationName { get; set; } = string.Empty;
    public string LocationType { get; set; } = "Store";  // Store or Bazaar
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// More than one employee of the same role may be assigned here (issue #72). When off, the branch
    /// takes at most one employee per role. Bazaars default to on, other branches to off.
    /// </summary>
    public bool AllowMultipleEmployees { get; set; }
    public DateTime CreatedAt { get; set; }

    // Navigation
    public ICollection<Order> Orders { get; set; } = new List<Order>();
}
