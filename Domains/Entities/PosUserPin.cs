namespace Domains.Entities;

public class PosUserPin
{
    public int Id { get; set; }

    /// <summary>br-auth user id (OIDC "sub" GUID).</summary>
    public string AuthUserId { get; set; } = string.Empty;

    /// <summary>
    /// Salted one-way hash of the manager's PIN (ticket #29), in PasswordHasher's encoded format.
    /// Never returned by the API, logged, or written to audit events.
    /// </summary>
    public string PinHash { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
