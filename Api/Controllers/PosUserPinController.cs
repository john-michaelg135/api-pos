using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Infrastructures.Persistence;
using Domains.Entities;
using Api.Middlewares;
using Applications.Interfaces;
using Applications.Services;

namespace Api.Controllers;

/// <summary>
/// Ticket #29: <c>Replace</c> = false issues a first PIN; true is the explicit, password-confirmed
/// "Generate replacement PIN", which invalidates the previous one.
/// </summary>
public sealed record RevealPinRequest(string? Password, bool Replace = false);

[ApiController]
[Route("api-pos/user-pin")]
public class PosUserPinController : ControllerBase
{
    // Failed password checks allowed per manager before a short lockout.
    public const int MaxFailedAttempts = 5;
    public static readonly TimeSpan LockoutWindow = TimeSpan.FromMinutes(15);
    private const int MaxPasswordLength = 256;

    private readonly PosDbContext _db;
    private readonly IAccountPasswordVerifier _passwordVerifier;
    private readonly IMemoryCache _cache;

    public PosUserPinController(PosDbContext db, IAccountPasswordVerifier passwordVerifier, IMemoryCache cache)
    {
        _db = db;
        _passwordVerifier = passwordVerifier;
        _cache = cache;
    }

    /// <summary>
    /// Whether the signed-in manager already has a PIN. Reveals nothing else, and changes nothing,
    /// so opening the PIN screen leaves the current PIN usable.
    /// </summary>
    [HttpGet("status")]
    public async Task<IActionResult> PinStatus(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";

        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;
        var authUserId = ManagerPins.AuthUserIdOf(HttpContext.GetCurrentUser());
        if (string.IsNullOrWhiteSpace(authUserId)) return Unauthorized(new { message = "A valid POS session is required." });

        var hasPin = await _db.PosUserPins.AnyAsync(p => p.AuthUserId == authUserId, cancellationToken);
        return Ok(new { hasPin });
    }

    /// <summary>
    /// Issues the signed-in manager's PIN, or a replacement when <see cref="RevealPinRequest.Replace"/>
    /// is set, only after their Portal account password is confirmed. Only a hash is stored, so the
    /// new PIN is returned this once and can never be read back. The session identifies the manager;
    /// the body carries nothing but the password and the replace flag, so another manager's
    /// credentials can never touch this PIN. Nothing changes unless the password is verified.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> RevealUserPin([FromBody] RevealPinRequest? request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";

        if (PosRoleAuthorization.RequireManager(HttpContext) is { } denied) return denied;

        var currentUser = HttpContext.GetCurrentUser();
        if (currentUser == null) return Unauthorized(new { message = "A valid POS session is required." });

        var authUserId = ManagerPins.AuthUserIdOf(currentUser);
        if (string.IsNullOrWhiteSpace(authUserId)) return Unauthorized(new { message = "A valid POS session is required." });

        var password = request?.Password;
        if (string.IsNullOrEmpty(password) || password.Length > MaxPasswordLength)
            return BadRequest(new { code = "password_required", message = "Enter your account password." });

        var attemptsKey = $"user-pin:failed:{authUserId}";
        if (_cache.TryGetValue(attemptsKey, out int failures) && failures >= MaxFailedAttempts)
            return StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                code = "too_many_attempts",
                message = "Too many incorrect attempts. Wait a few minutes and try again.",
            });

        var replace = request?.Replace == true;
        var userPin = await _db.PosUserPins.FirstOrDefaultAsync(p => p.AuthUserId == authUserId, cancellationToken);
        if (userPin != null && !replace)
            return Conflict(new
            {
                code = "pin_exists",
                message = "You already have a manager PIN. It can't be shown again; generate a replacement PIN if you no longer have it.",
            });

        if (string.IsNullOrWhiteSpace(currentUser.Email))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                code = "verification_unavailable",
                message = "Unable to verify your password. Please try again.",
            });

        var result = await _passwordVerifier.VerifyAsync(currentUser.Email, password, cancellationToken);
        if (result == PasswordCheckResult.Incorrect)
        {
            _cache.Set(attemptsKey, failures + 1, LockoutWindow);
            return UnprocessableEntity(new { code = "incorrect_password", message = "Incorrect password. Try again." });
        }
        if (result != PasswordCheckResult.Verified)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                code = "verification_unavailable",
                message = "Unable to verify your password. Please try again.",
            });

        _cache.Remove(attemptsKey);

        // Demo accounts always get the shared demo PIN, still stored only as a hash.
        var isDemo = !string.IsNullOrEmpty(currentUser.Username)
            && currentUser.Username.Contains("demo", StringComparison.OrdinalIgnoreCase);
        var pinCode = isDemo ? ManagerPins.DemoPin : ManagerPins.Generate();
        var now = DateTime.UtcNow;
        var replaced = userPin != null;

        if (userPin == null)
        {
            userPin = new PosUserPin { AuthUserId = authUserId, CreatedAt = now };
            _db.PosUserPins.Add(userPin);
        }
        userPin.PinHash = ManagerPins.Hash(pinCode);
        userPin.LegacyPinCode = null;
        userPin.UpdatedAt = now;

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Another tab or the backfill changed this PIN first; whatever it stored stays valid.
            return Conflict(new
            {
                code = "pin_changed",
                message = "Your PIN changed while this was open. Close this window and try again.",
            });
        }

        // The only time this PIN is ever readable. The stored hash is never returned.
        return Ok(new { pinCode, replaced });
    }
}
