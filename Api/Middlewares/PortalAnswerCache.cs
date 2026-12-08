using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Api.Middlewares;

/// <summary>What the cache may do with one Portal answer.</summary>
public enum PortalAnswerKind
{
    /// <summary>An ended session, an outage, a credential problem or a malformed answer: never kept.</summary>
    Forget,
    /// <summary>A confirmed grant: kept for the grant window.</summary>
    Grant,
    /// <summary>A refusal: kept for the (longer) denial window.</summary>
    Denial,
}

/// <summary>
/// Remembers the Enterprise Portal's answer for one session and Module (issue #68), the same rule web-pos
/// applies to page loads (web-pos/lib/portal/access.ts). Every API call used to wait on one to six Portal
/// round trips before it reached the database.
/// <list type="bullet">
/// <item>A grant is kept for a short window, so a revoked grant or a Role change takes effect within it.</item>
/// <item>A refusal is kept longer (issue #70). The Portal logs every refusal as "Denied a System request", so
/// asking again every 30 s flooded System Logs. Keeping a "no" longer can only keep access closed longer.</item>
/// <item>An ended session, a Portal outage, a credential problem or a malformed answer is never remembered.</item>
/// <item>Requests that ask the same question at the same moment (a page firing several calls at once) share
/// one Portal call.</item>
/// <item>The Role last confirmed for a session is kept for the grant window, so routes can stop asking about
/// Modules that Role can never use (issue #70).</item>
/// <item>The session handle is kept only as a SHA-256 hash.</item>
/// </list>
/// </summary>
public sealed class PortalAnswerCache<TAnswer>
{
    /// <summary>Above this many entries, expired ones are dropped; above twice this, everything is.</summary>
    private const int PruneAbove = 2_000;

    private readonly TimeSpan _grantWindow;
    private readonly TimeSpan _denialWindow;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, Remembered> _remembered = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<TAnswer>>> _inFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, string Role)> _roles = new(StringComparer.Ordinal);

    private sealed record Remembered(DateTimeOffset At, TAnswer Answer, PortalAnswerKind Kind, TimeSpan Window);

    public PortalAnswerCache(TimeSpan grantWindow, TimeSpan denialWindow, TimeProvider? clock = null)
    {
        _grantWindow = grantWindow < TimeSpan.Zero ? TimeSpan.Zero : grantWindow;
        _denialWindow = denialWindow < TimeSpan.Zero ? TimeSpan.Zero : denialWindow;
        _clock = clock ?? TimeProvider.System;
    }

    public TimeSpan Window => _grantWindow;
    public TimeSpan DenialWindow => _denialWindow;

    /// <summary>
    /// The remembered answer when one is fresh, otherwise the Portal's (asked once however many callers wait).
    /// <paramref name="kindOf"/> decides how long a new answer may be kept. <paramref name="ask"/> must not
    /// depend on one caller's cancellation, since other callers may be waiting on the same call.
    /// <paramref name="trustDenialFor"/>, when given, is how old a remembered refusal may be for this caller;
    /// an older one is asked again (and the new answer remembered as usual).
    /// </summary>
    public async Task<(TAnswer Answer, bool FromCache)> GetAsync(
        string sessionHandle,
        string module,
        Func<Task<TAnswer>> ask,
        Func<TAnswer, PortalAnswerKind> kindOf,
        CancellationToken cancellationToken,
        TimeSpan? trustDenialFor = null)
    {
        var key = KeyFor(sessionHandle, module);

        if (TryFresh(key, out var hit, trustDenialFor)) return (hit.Answer, true);

        var call = _inFlight.GetOrAdd(key, _ => new Lazy<Task<TAnswer>>(() => AskAndRemember(key, ask, kindOf)));
        var answer = await call.Value.WaitAsync(cancellationToken);
        return (answer, false);
    }

    /// <summary>
    /// True while a refusal for this session and Module is remembered (no older than <paramref name="trustDenialFor"/>
    /// when given): asking again would only be refused.
    /// </summary>
    public bool IsRememberedDenial(string sessionHandle, string module, TimeSpan? trustDenialFor = null) =>
        TryFresh(KeyFor(sessionHandle, module), out var hit, trustDenialFor) && hit.Kind == PortalAnswerKind.Denial;

    /// <summary>Keeps the Role the Portal just confirmed for this session, for the grant window.</summary>
    public void RememberRole(string sessionHandle, string role)
    {
        if (_grantWindow <= TimeSpan.Zero || string.IsNullOrWhiteSpace(role)) return;
        _roles[HashOf(sessionHandle)] = (_clock.GetUtcNow(), role);
    }

    /// <summary>The Role confirmed for this session within the grant window, or null when it is not known.</summary>
    public string? RememberedRole(string sessionHandle)
    {
        if (_grantWindow <= TimeSpan.Zero) return null;
        return _roles.TryGetValue(HashOf(sessionHandle), out var known) && _clock.GetUtcNow() - known.At < _grantWindow
            ? known.Role
            : null;
    }

    private bool TryFresh(string key, out Remembered hit, TimeSpan? trustDenialFor = null)
    {
        if (_remembered.TryGetValue(key, out hit!))
        {
            var window = hit.Kind == PortalAnswerKind.Denial && trustDenialFor is { } limit && limit < hit.Window
                ? limit
                : hit.Window;
            if (_clock.GetUtcNow() - hit.At < window) return true;
        }

        hit = null!;
        return false;
    }

    private async Task<TAnswer> AskAndRemember(string key, Func<Task<TAnswer>> ask, Func<TAnswer, PortalAnswerKind> kindOf)
    {
        try
        {
            var answer = await ask();
            var kind = kindOf(answer);
            var window = kind switch
            {
                PortalAnswerKind.Grant => _grantWindow,
                PortalAnswerKind.Denial => _denialWindow,
                _ => TimeSpan.Zero,
            };

            if (window > TimeSpan.Zero)
            {
                _remembered[key] = new Remembered(_clock.GetUtcNow(), answer, kind, window);
                Prune();
            }
            else
            {
                _remembered.TryRemove(key, out _);
            }

            return answer;
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    private void Prune()
    {
        var now = _clock.GetUtcNow();

        if (_remembered.Count > PruneAbove)
        {
            foreach (var (key, entry) in _remembered)
            {
                if (now - entry.At >= entry.Window) _remembered.TryRemove(key, out _);
            }

            if (_remembered.Count > PruneAbove * 2) _remembered.Clear();
        }

        if (_roles.Count > PruneAbove)
        {
            foreach (var (key, entry) in _roles)
            {
                if (now - entry.At >= _grantWindow) _roles.TryRemove(key, out _);
            }

            if (_roles.Count > PruneAbove * 2) _roles.Clear();
        }
    }

    private static string HashOf(string sessionHandle) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionHandle)));

    private static string KeyFor(string sessionHandle, string module) => $"{HashOf(sessionHandle)}|{module}";
}
