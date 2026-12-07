using System.Collections.Concurrent;
using System.Globalization;
using Npgsql;

namespace Api.Middlewares;

/// <summary>The answer to one request for a short-window allowance.</summary>
public readonly record struct RateLimitDecision(bool Allowed, int RetryAfterSeconds)
{
    public static RateLimitDecision Allow => new(true, 0);
    public static RateLimitDecision Deny(TimeSpan wait) => new(false, Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)));
}

/// <summary>
/// Where short-window throttles keep their counts (issue #66). <paramref name="holder"/> only matters when
/// <paramref name="maxRequests"/> is 1 (a cooldown): the same holder asking again inside its own cooldown is
/// let through, so a retry of one operation (same Idempotency-Key, same Sales Report confirmation) is not
/// mistaken for a new one. Pass null for a cooldown nobody may re-enter.
/// </summary>
public interface IRateLimitStore
{
    Task<RateLimitDecision> TryAcquireAsync(string key, string? holder, int maxRequests, TimeSpan window, CancellationToken ct = default);
}

/// <summary>
/// Settings for short-window throttles, from the deployment's environment (render.yaml):
/// <list type="bullet">
/// <item>RATE_LIMIT_ENABLED: false turns the [RateLimit] middleware off (default on). Financial replay
/// protection does not depend on it: that is the row locks and the operation records.</item>
/// <item>RATE_LIMIT_STORE: shared (default; the API database, so every replica sees one allowance and a
/// restart keeps a running cooldown) or memory (this process only).</item>
/// <item>RATE_LIMIT_POLICY_{NAME}_WINDOW_SECONDS / _MAX_REQUESTS: override a named policy's window, e.g.
/// RATE_LIMIT_POLICY_TRANSACTION_WINDOW_SECONDS=5.</item>
/// </list>
/// When the shared store can't be reached each replica falls back to its own memory for
/// <see cref="OutageRetry"/> and logs a warning: duplicate clicks on one terminal are still caught, and the
/// order and refund decisions stay exactly-once through their database guards.
/// </summary>
public sealed class RateLimitOptions
{
    public const string Shared = "shared";
    public const string Memory = "memory";

    public bool Enabled { get; init; } = true;
    public string Store { get; init; } = Shared;
    public TimeSpan OutageRetry { get; init; } = TimeSpan.FromSeconds(30);
    public IReadOnlyDictionary<string, (int? WindowSeconds, int? MaxRequests)> Policies { get; init; } =
        new Dictionary<string, (int?, int?)>(StringComparer.OrdinalIgnoreCase);

    public static RateLimitOptions From(IConfiguration configuration)
    {
        var flag = configuration["RATE_LIMIT_ENABLED"];
        var store = configuration["RATE_LIMIT_STORE"]?.Trim().ToLowerInvariant();
        var policies = new Dictionary<string, (int?, int?)>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in RateLimitPolicies.All)
        {
            var prefix = $"RATE_LIMIT_POLICY_{name.ToUpperInvariant().Replace('-', '_')}";
            var window = Positive(configuration[$"{prefix}_WINDOW_SECONDS"]);
            var max = Positive(configuration[$"{prefix}_MAX_REQUESTS"]);
            if (window is not null || max is not null) policies[name] = (window, max);
        }
        return new RateLimitOptions
        {
            Enabled = string.IsNullOrWhiteSpace(flag) || string.Equals(flag.Trim(), "true", StringComparison.OrdinalIgnoreCase),
            Store = store == Memory ? Memory : Shared,
            Policies = policies,
        };
    }

    /// <summary>The window and allowance for an attribute, after any deployment override of its policy.</summary>
    public (int WindowSeconds, int MaxRequests) Resolve(RateLimitAttribute attribute)
    {
        var window = attribute.WindowSeconds;
        var max = attribute.MaxRequests;
        if (attribute.Policy is { } name && Policies.TryGetValue(name, out var o))
        {
            window = o.WindowSeconds ?? window;
            max = o.MaxRequests ?? max;
        }
        return (Math.Max(1, window), Math.Max(1, max));
    }

    public static int? Positive(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
}

/// <summary>Named policies a deployment can retune without a code change.</summary>
public static class RateLimitPolicies
{
    /// <summary>Financial and order decisions: one per user, action and target every five seconds.</summary>
    public const string Transaction = "transaction";
    /// <summary>A new manual Sales Report send, per user.</summary>
    public const string ReportSend = "report-send";

    public static readonly string[] All = [Transaction, ReportSend];
}

/// <summary>This process only: the pre-#66 behaviour, and the fallback while the shared store is out.</summary>
public sealed class InMemoryRateLimitStore : IRateLimitStore
{
    private readonly ConcurrentDictionary<string, Window> _windows = new();
    private readonly TimeProvider _clock;
    private DateTime _lastSweep;
    private readonly object _sweepLock = new();

    public InMemoryRateLimitStore(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _lastSweep = _clock.GetUtcNow().UtcDateTime;
    }

    public Task<RateLimitDecision> TryAcquireAsync(string key, string? holder, int maxRequests, TimeSpan window, CancellationToken ct = default)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var w = _windows.GetOrAdd(key, _ => new Window());
        RateLimitDecision decision;
        lock (w)
        {
            w.Hits.RemoveAll(ts => now - ts >= window);
            if (w.Hits.Count == 0) w.Holder = null;
            if (maxRequests <= 1 && holder is not null && w.Holder == holder && w.Hits.Count > 0)
            {
                decision = RateLimitDecision.Allow;
            }
            else if (w.Hits.Count < Math.Max(1, maxRequests))
            {
                if (w.Hits.Count == 0) w.Holder = holder;
                w.Hits.Add(now);
                decision = RateLimitDecision.Allow;
            }
            else
            {
                decision = RateLimitDecision.Deny(window - (now - w.Hits[0]));
            }
        }
        Sweep(now);
        return Task.FromResult(decision);
    }

    private void Sweep(DateTime now)
    {
        if (now - _lastSweep < TimeSpan.FromMinutes(5) || !Monitor.TryEnter(_sweepLock)) return;
        try
        {
            _lastSweep = now;
            foreach (var (key, w) in _windows)
                lock (w)
                    if (w.Hits.Count == 0 || now - w.Hits[^1] > TimeSpan.FromMinutes(10))
                        _windows.TryRemove(key, out _);
        }
        finally
        {
            Monitor.Exit(_sweepLock);
        }
    }

    private sealed class Window
    {
        public List<DateTime> Hits { get; } = new();
        public string? Holder { get; set; }
    }
}

/// <summary>
/// One allowance for every replica, in the API database (table RateLimitBuckets). Each decision is a
/// single INSERT … ON CONFLICT statement, so concurrent requests on different replicas serialise on the
/// row. A cooldown is exact; a burst policy (more than one request) counts in fixed windows.
/// </summary>
public sealed class PostgresRateLimitStore : IRateLimitStore
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _clock;
    private long _lastPurgeTicks;

    public PostgresRateLimitStore(NpgsqlDataSource dataSource, TimeProvider? clock = null)
    {
        _dataSource = dataSource;
        _clock = clock ?? TimeProvider.System;
        _lastPurgeTicks = _clock.GetUtcNow().UtcTicks;
    }

    private const string Cooldown = """
        INSERT INTO "RateLimitBuckets" ("Key", "Holder", "Count", "WindowStart", "ResetAt")
        VALUES (@key, @holder, 1, @now, @reset)
        ON CONFLICT ("Key") DO UPDATE
            SET "Holder" = EXCLUDED."Holder", "Count" = 1, "WindowStart" = EXCLUDED."WindowStart", "ResetAt" = EXCLUDED."ResetAt"
            WHERE "RateLimitBuckets"."ResetAt" <= @now
        RETURNING "Holder";
        """;

    private const string Current = """SELECT "Holder", "ResetAt" FROM "RateLimitBuckets" WHERE "Key" = @key;""";

    private const string Burst = """
        INSERT INTO "RateLimitBuckets" ("Key", "Holder", "Count", "WindowStart", "ResetAt")
        VALUES (@key, NULL, 1, @start, @reset)
        ON CONFLICT ("Key") DO UPDATE
            SET "Count" = CASE WHEN "RateLimitBuckets"."WindowStart" = EXCLUDED."WindowStart" THEN "RateLimitBuckets"."Count" + 1 ELSE 1 END,
                "Holder" = NULL, "WindowStart" = EXCLUDED."WindowStart", "ResetAt" = EXCLUDED."ResetAt"
        RETURNING "Count", "ResetAt";
        """;

    public async Task<RateLimitDecision> TryAcquireAsync(string key, string? holder, int maxRequests, TimeSpan window, CancellationToken ct = default)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        await PurgeAsync(now, ct);
        await using var connection = await _dataSource.OpenConnectionAsync(ct);

        if (maxRequests <= 1)
        {
            await using (var claim = new NpgsqlCommand(Cooldown, connection))
            {
                claim.Parameters.AddWithValue("key", key);
                claim.Parameters.AddWithValue("holder", (object?)holder ?? DBNull.Value);
                claim.Parameters.AddWithValue("now", now);
                claim.Parameters.AddWithValue("reset", now + window);
                await using var reader = await claim.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct)) return RateLimitDecision.Allow;
            }
            await using var read = new NpgsqlCommand(Current, connection);
            read.Parameters.AddWithValue("key", key);
            await using var current = await read.ExecuteReaderAsync(ct);
            if (!await current.ReadAsync(ct)) return RateLimitDecision.Allow;
            var currentHolder = current.IsDBNull(0) ? null : current.GetString(0);
            var resetAt = DateTime.SpecifyKind(current.GetDateTime(1), DateTimeKind.Utc);
            if (holder is not null && currentHolder == holder) return RateLimitDecision.Allow;
            return RateLimitDecision.Deny(resetAt - now);
        }

        var start = new DateTime(now.Ticks - now.Ticks % window.Ticks, DateTimeKind.Utc);
        await using var count = new NpgsqlCommand(Burst, connection);
        count.Parameters.AddWithValue("key", key);
        count.Parameters.AddWithValue("start", start);
        count.Parameters.AddWithValue("reset", start + window);
        await using var counted = await count.ExecuteReaderAsync(ct);
        await counted.ReadAsync(ct);
        var hits = counted.GetInt32(0);
        var reset = DateTime.SpecifyKind(counted.GetDateTime(1), DateTimeKind.Utc);
        return hits <= maxRequests ? RateLimitDecision.Allow : RateLimitDecision.Deny(reset - now);
    }

    /// <summary>Every ten minutes one caller clears buckets that ended over an hour ago.</summary>
    private async Task PurgeAsync(DateTime now, CancellationToken ct)
    {
        var last = Interlocked.Read(ref _lastPurgeTicks);
        if (now.Ticks - last < TimeSpan.FromMinutes(10).Ticks) return;
        if (Interlocked.CompareExchange(ref _lastPurgeTicks, now.Ticks, last) != last) return;
        await using var connection = await _dataSource.OpenConnectionAsync(ct);
        await using var purge = new NpgsqlCommand("""DELETE FROM "RateLimitBuckets" WHERE "ResetAt" < @cutoff;""", connection);
        purge.Parameters.AddWithValue("cutoff", now - TimeSpan.FromHours(1));
        await purge.ExecuteNonQueryAsync(ct);
    }
}

/// <summary>
/// The shared store, falling back to this process's memory while the shared store fails (see
/// <see cref="RateLimitOptions"/>). After a failure the shared store is tried again once
/// <see cref="RateLimitOptions.OutageRetry"/> has passed.
/// </summary>
public sealed class ResilientRateLimitStore : IRateLimitStore
{
    private readonly IRateLimitStore _shared;
    private readonly IRateLimitStore _local;
    private readonly ILogger<ResilientRateLimitStore> _logger;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _retry;
    private long _sharedDownUntilTicks;

    public ResilientRateLimitStore(IRateLimitStore shared, IRateLimitStore local, RateLimitOptions options,
        ILogger<ResilientRateLimitStore> logger, TimeProvider? clock = null)
    {
        _shared = shared;
        _local = local;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _retry = options.OutageRetry;
    }

    public async Task<RateLimitDecision> TryAcquireAsync(string key, string? holder, int maxRequests, TimeSpan window, CancellationToken ct = default)
    {
        var now = _clock.GetUtcNow().UtcTicks;
        if (now >= Interlocked.Read(ref _sharedDownUntilTicks))
        {
            try
            {
                return await _shared.TryAcquireAsync(key, holder, maxRequests, window, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Interlocked.Exchange(ref _sharedDownUntilTicks, now + _retry.Ticks);
                _logger.LogWarning("Shared rate-limit store unavailable ({ExceptionType}); using this replica's memory for {Seconds}s.",
                    ex.GetType().Name, (int)_retry.TotalSeconds);
            }
        }
        return await _local.TryAcquireAsync(key, holder, maxRequests, window, ct);
    }
}
