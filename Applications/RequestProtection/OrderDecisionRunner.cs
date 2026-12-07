using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Api.Middlewares;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Applications.RequestProtection;

/// <summary>
/// The order is no longer in the state the decision expects: another terminal (or an earlier attempt)
/// already moved it. Answered with HTTP 409, the order's current state and this message. Derives from
/// <see cref="InvalidOperationException"/> so callers that don't know it keep answering 400.
/// </summary>
public sealed class OrderStateConflictException(string message) : InvalidOperationException(message);

public enum DecisionOutcome
{
    /// <summary>Taken now.</summary>
    Done,
    /// <summary>A retry of a decision already taken under the same operation key: the recorded result.</summary>
    Replayed,
    NotFound,
    /// <summary>The order was not in the expected state; <see cref="DecisionResult{T}.Value"/> is its current state.</summary>
    Conflict,
    /// <summary>The operation key was already used for a different action, target or inputs.</summary>
    KeyReused,
}

public sealed record DecisionResult<T>(DecisionOutcome Outcome, T? Value, string? Message = null) where T : class;

/// <summary>Which order a decision is taken on, and the label its operation record carries (e.g. refund:7).</summary>
public readonly record struct DecisionTarget(int OrderId, string Label)
{
    public static DecisionTarget Order(int orderId) => new(orderId, $"order:{orderId}");
    public static DecisionTarget Refund(int orderId, int refundRequestId) => new(orderId, $"refund:{refundRequestId}");
}

/// <summary>
/// Issue #66: takes one decision on an order (approve, reject, status change, delivery, refund, void) so that
/// repeats and concurrent terminals produce exactly one decision and one set of effects:
/// <list type="number">
/// <item>The order row is locked (SELECT … FOR UPDATE) for the whole decision, so two terminals acting on the
/// same order run one after the other and the second sees the first one's result. Every refund entry point
/// locks the order too, so the Order Management and Refunds routes can't both decide one refund.</item>
/// <item>An Idempotency-Key already recorded returns the recorded result (permissions are checked again
/// first); the same key with another action, target or inputs is refused.</item>
/// <item>The service applies the decision and its effects (stock, refund rows, history). A state that no longer
/// allows it (<see cref="OrderStateConflictException"/>) rolls everything back and answers with the current
/// state.</item>
/// <item>The operation record is written in the same transaction, then everything commits together.</item>
/// </list>
/// None of this depends on the rate-limit middleware, so it holds with RATE_LIMIT_ENABLED=false.
/// </summary>
public sealed class OrderDecisionRunner
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly PosDbContext _db;
    private readonly IHttpContextAccessor _accessor;

    public OrderDecisionRunner(PosDbContext db, IHttpContextAccessor accessor)
    {
        _db = db;
        _accessor = accessor;
    }

    /// <summary>The request's Idempotency-Key, or null.</summary>
    public string? OperationKey()
    {
        var context = _accessor.HttpContext;
        return context is null ? null : RateLimitingMiddleware.OperationKey(context);
    }

    /// <param name="inputs">The business inputs the key is bound to. Leave secrets (PINs) out: this is hashed and stored.</param>
    /// <param name="run">The service call; null means the order or refund was not found.</param>
    /// <param name="current">The current state, read with the caller's permissions (used for replays and conflicts).</param>
    /// <param name="authorizeReplay">Extra checks a replay must pass (e.g. the manager PIN), beyond <paramref name="current"/>'s.</param>
    public Task<DecisionResult<T>> RunAsync<T>(
        DecisionTarget target,
        string action,
        object? inputs,
        Func<Task<T?>> run,
        Func<Task<T?>> current,
        Func<Task>? authorizeReplay = null) where T : class =>
        RunAsync(target, action, inputs, run, _ => current(), null, authorizeReplay);

    /// <param name="current">The current state; given the recorded <paramref name="resultRef"/> on a replay, null otherwise.</param>
    /// <param name="resultRef">What to record so a replay can find the result (e.g. a new refund's id).</param>
    public async Task<DecisionResult<T>> RunAsync<T>(
        DecisionTarget target,
        string action,
        object? inputs,
        Func<Task<T?>> run,
        Func<string?, Task<T?>> current,
        Func<T, string?>? resultRef,
        Func<Task>? authorizeReplay = null) where T : class
    {
        var key = OperationKey();
        var hash = Hash(action, target.Label, inputs);
        var relational = _db.Database.IsRelational();
        IDbContextTransaction? tx = relational && _db.Database.CurrentTransaction is null
            ? await _db.Database.BeginTransactionAsync()
            : null;
        try
        {
            if (relational) await LockOrderAsync(target.OrderId);

            if (key is not null &&
                await _db.OperationRecords.AsNoTracking().FirstOrDefaultAsync(r => r.OperationKey == key) is { } recorded)
            {
                await EndAsync(tx);
                return await ReplayAsync(recorded, action, target, hash, current, authorizeReplay);
            }

            T? value;
            try
            {
                value = await run();
            }
            catch (OrderStateConflictException ex)
            {
                await EndAsync(tx);
                return new DecisionResult<T>(DecisionOutcome.Conflict, await current(null), ex.Message);
            }

            if (value is null)
            {
                await EndAsync(tx);
                return new DecisionResult<T>(DecisionOutcome.NotFound, null);
            }

            if (key is not null)
            {
                _db.OperationRecords.Add(new OperationRecord
                {
                    OperationKey = key,
                    Action = action,
                    Target = target.Label,
                    InputHash = hash,
                    ActorId = ActorId(),
                    ResultRef = resultRef?.Invoke(value),
                    CreatedAt = DateTime.UtcNow,
                });
                await _db.SaveChangesAsync();
            }

            if (tx is not null) await tx.CommitAsync();
            return new DecisionResult<T>(DecisionOutcome.Done, value);
        }
        catch (DbUpdateException ex) when (key is not null && IsKeyClash(ex))
        {
            // The same key, used at the same moment on another order: whichever committed first keeps it.
            await EndAsync(tx);
            var winner = await _db.OperationRecords.AsNoTracking().FirstAsync(r => r.OperationKey == key);
            return await ReplayAsync(winner, action, target, hash, current, authorizeReplay);
        }
        catch
        {
            await EndAsync(tx);
            throw;
        }
        finally
        {
            if (tx is not null) await tx.DisposeAsync();
        }
    }

    private async Task<DecisionResult<T>> ReplayAsync<T>(OperationRecord recorded, string action, DecisionTarget target, string hash,
        Func<string?, Task<T?>> current, Func<Task>? authorizeReplay) where T : class
    {
        if (recorded.Action != action || recorded.Target != target.Label || recorded.InputHash != hash)
            return new DecisionResult<T>(DecisionOutcome.KeyReused, null,
                "This request reuses an operation key from a different action. Close the dialog and try again.");
        if (authorizeReplay is not null) await authorizeReplay();
        var value = await current(recorded.ResultRef);
        return value is null
            ? new DecisionResult<T>(DecisionOutcome.NotFound, null)
            : new DecisionResult<T>(DecisionOutcome.Replayed, value);
    }

    /// <summary>Rolls back whatever the attempt did and forgets its tracked changes.</summary>
    private async Task EndAsync(IDbContextTransaction? tx)
    {
        if (tx is not null && _db.Database.CurrentTransaction is not null) await tx.RollbackAsync(CancellationToken.None);
        _db.ChangeTracker.Clear();
    }

    private async Task LockOrderAsync(int orderId)
    {
        var entity = _db.Model.FindEntityType(typeof(Order))!;
        var table = entity.GetTableName()!;
        var column = entity.FindProperty(nameof(Order.OrderId))!.GetColumnName();
        // Identifiers come from the model, the id is a parameter.
        var sql = "SELECT 1 FROM \"" + table + "\" WHERE \"" + column + "\" = {0} FOR UPDATE";
        await _db.Database.ExecuteSqlRawAsync(sql, orderId);
    }

    private string? ActorId()
    {
        var user = _accessor.HttpContext?.GetCurrentUser();
        if (user is null) return null;
        var id = !string.IsNullOrWhiteSpace(user.PortalUserId) ? user.PortalUserId : user.Username;
        return id is { Length: > 100 } ? id[..100] : id;
    }

    /// <summary>SHA-256 of the action, target and inputs. PINs and passwords are left out: the hash is stored.</summary>
    public static string Hash(string action, string target, object? inputs)
    {
        var node = inputs is null ? null : JsonSerializer.SerializeToNode(inputs, inputs.GetType(), Json);
        if (node is JsonObject fields)
            foreach (var name in fields.Select(f => f.Key).Where(IsSecret).ToList())
                fields.Remove(name);
        var text = string.Join('|', action, target, node?.ToJsonString() ?? "");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private static bool IsSecret(string name) =>
        name.Contains("pin", StringComparison.OrdinalIgnoreCase) || name.Contains("password", StringComparison.OrdinalIgnoreCase);

    private static bool IsKeyClash(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } clash &&
        clash.ConstraintName == RequestProtectionIndexes.OperationKey;
}
