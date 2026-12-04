using System.Security.Cryptography;
using Domains.Entities;
using Microsoft.AspNetCore.Identity;

namespace Applications.Services;

/// <summary>
/// Ticket #29: manager PINs are stored only as salted one-way hashes. Hashing uses ASP.NET Core
/// Identity's PasswordHasher (PBKDF2-HMAC-SHA512 with a fresh random salt per credential), whose
/// encoded output carries its own salt, iteration count and format version.
/// </summary>
public static class ManagerPins
{
    public const int PinLength = 6;
    public const string DemoPin = "000000";

    /// <summary>Room for the encoded hash (today about 84 characters) and any future format.</summary>
    public const int HashMaxLength = 256;

    private static readonly PasswordHasher<PosUserPin> Hasher = new();

    /// <summary>A uniformly random six-digit PIN from a cryptographically secure source; may begin with zero.</summary>
    public static string Generate() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    /// <summary>Hashes the exact PIN string (leading zeros included) with a fresh salt.</summary>
    public static string Hash(string pin) => Hasher.HashPassword(null!, pin);

    /// <summary>Checks a submitted PIN against this manager's stored hash.</summary>
    public static bool Verify(PosUserPin? stored, string? submitted)
    {
        if (stored is null || string.IsNullOrEmpty(submitted)) return false;

        if (!string.IsNullOrEmpty(stored.PinHash))
        {
            try
            {
                return Hasher.VerifyHashedPassword(null!, stored.PinHash, submitted) != PasswordVerificationResult.Failed;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>The manager key every PIN flow uses: Portal user id, else the session's user GUID.</summary>
    public static string? AuthUserIdOf(Api.Middlewares.CurrentUserContext? user)
    {
        if (user is null) return null;
        if (!string.IsNullOrWhiteSpace(user.PortalUserId)) return user.PortalUserId;
        return user.Id != Guid.Empty ? user.Id.ToString() : null;
    }
}
