using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Applications.Probe;

/// <summary>
/// Issue #66: how many PROBE generations (Copilot answers and insight runs) may run at once across every API
/// replica, from the deployment's environment:
/// <list type="bullet">
/// <item>PROBE_GENERATION_CAPACITY: slots shared by all replicas (default 4; see render.yaml for why).</item>
/// <item>PROBE_GENERATION_LEASE_SECONDS: how long a slot outlives a worker that stopped without releasing it
/// (default 120). A running generation renews its slot every third of this.</item>
/// <item>PROBE_BUSY_RETRY_SECONDS: the Retry-After given when every slot is taken (default 15).</item>
/// </list>
/// </summary>
public sealed class ProbeCapacityOptions
{
    public const int DefaultCapacity = 4;

    public int Capacity { get; init; } = DefaultCapacity;
    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(120);
    public int RetryAfterSeconds { get; init; } = 15;

    public static ProbeCapacityOptions From(IConfiguration configuration) => new()
    {
        Capacity = Positive(configuration["PROBE_GENERATION_CAPACITY"]) ?? DefaultCapacity,
        Lease = TimeSpan.FromSeconds(Math.Max(15, Positive(configuration["PROBE_GENERATION_LEASE_SECONDS"]) ?? 120)),
        RetryAfterSeconds = Positive(configuration["PROBE_BUSY_RETRY_SECONDS"]) ?? 15,
    };

    private static int? Positive(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
}

public static class ProbeGenerationPurposes
{
    public const string Advisor = "advisor";
    public const string Insights = "insights";
}

/// <summary>A taken slot. Dispose it when the generation ends, however it ends.</summary>
public interface IProbeGenerationSlot : IAsyncDisposable;

public interface IProbeGenerationCapacity
{
    /// <summary>A slot, or null when every slot is taken (answer busy, with <see cref="ProbeCapacityOptions.RetryAfterSeconds"/>).</summary>
    Task<IProbeGenerationSlot?> TryAcquireAsync(string purpose, string? holder, CancellationToken ct = default);
}

/// <summary>
/// Slots in the API database (table ProbeGenerationLeases), so the cap holds across replicas. Taking a slot is
/// one transaction under a transaction-scoped advisory lock (safe behind a transaction-mode pooler): expired
/// leases are cleared, the rest counted, and a new lease written if there is room. While a generation runs its
/// lease is renewed; a worker that dies stops renewing and its slot frees itself after the lease time.
/// If the database can't be reached, each replica falls back to its own in-memory cap and logs a warning.
/// </summary>
public sealed class ProbeGenerationCapacity : IProbeGenerationCapacity
{
    private const long LockKey = 0x50524F4245_66; // "PROBE", issue #66

    private readonly NpgsqlDataSource? _dataSource;
    private readonly ProbeCapacityOptions _options;
    private readonly ILogger<ProbeGenerationCapacity> _logger;
    private readonly TimeProvider _clock;
    private readonly LocalCapacity _local;

    public ProbeGenerationCapacity(NpgsqlDataSource? dataSource, ProbeCapacityOptions options, ILogger<ProbeGenerationCapacity> logger, TimeProvider? clock = null)
    {
        _dataSource = dataSource;
        _options = options;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _local = new LocalCapacity(options.Capacity);
    }

    public async Task<IProbeGenerationSlot?> TryAcquireAsync(string purpose, string? holder, CancellationToken ct = default)
    {
        if (_dataSource is null) return _local.TryAcquire();
        try
        {
            return await TryAcquireSharedAsync(purpose, holder, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Shared PROBE capacity unavailable ({ExceptionType}); using this replica's cap.", ex.GetType().Name);
            return _local.TryAcquire();
        }
    }

    private async Task<IProbeGenerationSlot?> TryAcquireSharedAsync(string purpose, string? holder, CancellationToken ct)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        await using var connection = await _dataSource!.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        await using (var serialise = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key);", connection, tx))
        {
            serialise.Parameters.AddWithValue("key", LockKey);
            await serialise.ExecuteNonQueryAsync(ct);
        }
        await using (var expire = new NpgsqlCommand("""DELETE FROM "ProbeGenerationLeases" WHERE "ExpiresAt" <= @now;""", connection, tx))
        {
            expire.Parameters.AddWithValue("now", now);
            await expire.ExecuteNonQueryAsync(ct);
        }
        long held;
        await using (var count = new NpgsqlCommand("""SELECT count(*) FROM "ProbeGenerationLeases";""", connection, tx))
            held = (long)(await count.ExecuteScalarAsync(ct))!;
        if (held >= _options.Capacity)
        {
            await tx.RollbackAsync(ct);
            return null;
        }

        var lease = Guid.NewGuid();
        await using (var take = new NpgsqlCommand("""
            INSERT INTO "ProbeGenerationLeases" ("LeaseId", "Purpose", "Holder", "AcquiredAt", "ExpiresAt")
            VALUES (@id, @purpose, @holder, @now, @expires);
            """, connection, tx))
        {
            take.Parameters.AddWithValue("id", lease);
            take.Parameters.AddWithValue("purpose", purpose);
            take.Parameters.AddWithValue("holder", (object?)Truncate(holder) ?? DBNull.Value);
            take.Parameters.AddWithValue("now", now);
            take.Parameters.AddWithValue("expires", now + _options.Lease);
            await take.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new SharedSlot(this, lease);
    }

    private async Task RenewAsync(Guid lease)
    {
        await using var connection = await _dataSource!.OpenConnectionAsync();
        await using var renew = new NpgsqlCommand("""UPDATE "ProbeGenerationLeases" SET "ExpiresAt" = @expires WHERE "LeaseId" = @id;""", connection);
        renew.Parameters.AddWithValue("id", lease);
        renew.Parameters.AddWithValue("expires", _clock.GetUtcNow().UtcDateTime + _options.Lease);
        await renew.ExecuteNonQueryAsync();
    }

    private async Task ReleaseAsync(Guid lease)
    {
        await using var connection = await _dataSource!.OpenConnectionAsync();
        await using var release = new NpgsqlCommand("""DELETE FROM "ProbeGenerationLeases" WHERE "LeaseId" = @id;""", connection);
        release.Parameters.AddWithValue("id", lease);
        await release.ExecuteNonQueryAsync();
    }

    private static string? Truncate(string? value) => value is { Length: > 100 } ? value[..100] : value;

    private sealed class SharedSlot : IProbeGenerationSlot
    {
        private readonly ProbeGenerationCapacity _owner;
        private readonly Guid _lease;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _renewal;
        private int _released;

        public SharedSlot(ProbeGenerationCapacity owner, Guid lease)
        {
            _owner = owner;
            _lease = lease;
            _renewal = RenewLoopAsync();
        }

        private async Task RenewLoopAsync()
        {
            var every = _owner._options.Lease / 3;
            try
            {
                while (true)
                {
                    await Task.Delay(every, _owner._clock, _stop.Token);
                    try { await _owner.RenewAsync(_lease); }
                    catch (Exception ex) when (!_stop.IsCancellationRequested)
                    {
                        _owner._logger.LogWarning("Could not renew a PROBE generation slot ({ExceptionType}).", ex.GetType().Name);
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 1) return;
            _stop.Cancel();
            await _renewal;
            _stop.Dispose();
            try { await _owner.ReleaseAsync(_lease); }
            catch (Exception ex)
            {
                // The lease expires on its own.
                _owner._logger.LogWarning("Could not release a PROBE generation slot ({ExceptionType}); it will expire.", ex.GetType().Name);
            }
        }
    }

    /// <summary>One replica's own cap: for tests, and while the database is out.</summary>
    public sealed class LocalCapacity(int capacity)
    {
        private int _held;

        public IProbeGenerationSlot? TryAcquire()
        {
            while (true)
            {
                var held = Volatile.Read(ref _held);
                if (held >= capacity) return null;
                if (Interlocked.CompareExchange(ref _held, held + 1, held) == held) return new Slot(this);
            }
        }

        public int Held => Volatile.Read(ref _held);

        private sealed class Slot(LocalCapacity owner) : IProbeGenerationSlot
        {
            private int _released;

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0) Interlocked.Decrement(ref owner._held);
                return ValueTask.CompletedTask;
            }
        }
    }
}
