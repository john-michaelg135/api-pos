using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Api.Middlewares;

/// <summary>
/// Remembers the Enterprise Portal's answer for one session and Module for a short while (issue #68), the
/// same rule web-pos already applies to page loads (web-pos/lib/portal/access.ts, 30 s). Every API call used
/// to wait on one to six Portal round trips before it reached the database.
/// <list type="bullet">
/// <item>Only a confirmed grant or a refusal is remembered. An ended session, a Portal outage, a credential
/// problem or a malformed answer is never remembered, so those are always asked again.</item>
/// <item>Requests that ask the same question at the same moment (a page firing several calls at once) share
/// one Portal call.</item>
/// <item>A revoked grant or a Role change takes effect within the window, never later.</item>
/// <item>The session handle is kept only as a SHA-256 hash.</item>
/// </list>
/// </summary>
public sealed class PortalAnswerCache<TAnswer>
{
    /// <summary>Above this many entries, expired ones are dropped; above twice this, everything is.</summary>
    private const int PruneAbove = 2_000;

    private readonly TimeSpan _window;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, TAnswer Answer)> _remembered = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<TAnswer>>> _inFlight = new(StringComparer.Ordinal);

    public PortalAnswerCache(TimeSpan window, TimeProvider? clock = null)
    {
        _window = window < TimeSpan.Zero ? TimeSpan.Zero : window;
        _clock = clock ?? TimeProvider.System;
    }

    public TimeSpan Window => _window;

    /// <summary>
    /// The remembered answer when one is fresh, otherwise the Portal's (asked once however many callers wait).
    /// <paramref name="remember"/> decides whether a new answer may be kept. <paramref name="ask"/> must not
    /// depend on one caller's cancellation, since other callers may be waiting on the same call.
    /// </summary>
    public async Task<(TAnswer Answer, bool FromCache)> GetAsync(
        string sessionHandle,
        string module,
        Func<Task<TAnswer>> ask,
        Func<TAnswer, bool> remember,
        CancellationToken cancellationToken)
    {
        var key = KeyFor(sessionHandle, module);

        if (_window > TimeSpan.Zero &&
            _remembered.TryGetValue(key, out var hit) &&
            _clock.GetUtcNow() - hit.At < _window)
        {
            return (hit.Answer, true);
        }

        var call = _inFlight.GetOrAdd(key, _ => new Lazy<Task<TAnswer>>(() => AskAndRemember(key, ask, remember)));
        var answer = await call.Value.WaitAsync(cancellationToken);
        return (answer, false);
    }

    private async Task<TAnswer> AskAndRemember(string key, Func<Task<TAnswer>> ask, Func<TAnswer, bool> remember)
    {
        try
        {
            var answer = await ask();
            if (_window > TimeSpan.Zero && remember(answer))
            {
                _remembered[key] = (_clock.GetUtcNow(), answer);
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
        if (_remembered.Count <= PruneAbove) return;

        var now = _clock.GetUtcNow();
        foreach (var (key, entry) in _remembered)
        {
            if (now - entry.At >= _window) _remembered.TryRemove(key, out _);
        }

        if (_remembered.Count > PruneAbove * 2) _remembered.Clear();
    }

    private static string KeyFor(string sessionHandle, string module) =>
        $"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionHandle)))}|{module}";
}
