using System.Security.Cryptography;
using System.Text;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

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

    /// <summary>
    /// Checks a submitted PIN against this manager's stored credential. A row the backfill has not
    /// reached yet still verifies against its legacy value, so approvals keep working mid-rollout.
    /// </summary>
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

        if (!string.IsNullOrEmpty(stored.LegacyPinCode))
        {
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(stored.LegacyPinCode),
                Encoding.UTF8.GetBytes(submitted));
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

public sealed record ManagerPinBackfillResult(int Converted, int Skipped, int RemainingWithoutHash, int RemainingPlaintext)
{
    /// <summary>True once every stored PIN has a hash and no readable PIN is left.</summary>
    public bool Complete => RemainingWithoutHash == 0 && RemainingPlaintext == 0;
}

/// <summary>
/// Converts every legacy plaintext PIN into a hash, whether or not its manager ever signs in again.
/// Each row is converted on its own, so an interrupted run simply resumes with the rows still left.
/// The hash is computed only from the legacy column, which is cleared in the same update, so a hash
/// is never hashed again. <see cref="PosUserPin.PinHash"/> is a concurrency token: if a new PIN was
/// issued for the row in the meantime, the update matches nothing and the newer PIN is kept.
/// Logs carry counts only, never PINs or hashes.
/// </summary>
public static class ManagerPinBackfill
{
    private const int BatchSize = 100;

    public static async Task<ManagerPinBackfillResult> RunAsync(PosDbContext db, ILogger logger, CancellationToken cancellationToken = default)
    {
        var converted = 0;
        var skipped = 0;
        var lastId = 0;

        while (true)
        {
            var batch = await db.PosUserPins
                .Where(p => p.Id > lastId && p.PinHash == null && p.LegacyPinCode != null)
                .OrderBy(p => p.Id)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);
            if (batch.Count == 0) break;

            foreach (var row in batch)
            {
                row.PinHash = ManagerPins.Hash(row.LegacyPinCode!);
                row.LegacyPinCode = null;
                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                    converted++;
                }
                catch (DbUpdateConcurrencyException)
                {
                    // A replacement PIN was issued for this manager while we worked: keep that one.
                    skipped++;
                }
                finally
                {
                    db.Entry(row).State = EntityState.Detached;
                }
            }

            lastId = batch[^1].Id;
        }

        var remainingWithoutHash = await db.PosUserPins.CountAsync(p => p.PinHash == null, cancellationToken);
        var remainingPlaintext = await db.PosUserPins.CountAsync(p => p.LegacyPinCode != null, cancellationToken);
        var result = new ManagerPinBackfillResult(converted, skipped, remainingWithoutHash, remainingPlaintext);

        if (result.Complete)
            logger.LogInformation("Manager PIN backfill: {Converted} converted, {Skipped} already replaced; every PIN is hashed.", converted, skipped);
        else
            logger.LogWarning(
                "Manager PIN backfill incomplete: {Converted} converted, {Skipped} skipped, {WithoutHash} without a hash, {Plaintext} still readable. It resumes on the next start.",
                converted, skipped, remainingWithoutHash, remainingPlaintext);

        return result;
    }
}
