using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Api.Middlewares;

/// <summary>
/// Where one request's time went (issue #68): the Portal session check, the Portal staff directory (issue #84),
/// the database and the whole request.
/// Sent as a <c>Server-Timing</c> header, so browser DevTools (Network → Timing) shows it per request.
/// </summary>
public sealed class RequestTimings
{
    private const string ItemKey = "RequestTimings";
    private readonly object _gate = new();
    private double _dbMs;
    private int _dbCommands;
    private double _directoryMs;
    private int _directoryReads;

    public double? PortalMs { get; private set; }
    /// <summary>True when every Portal answer the request needed was already remembered.</summary>
    public bool PortalFromCache { get; private set; }

    public void RecordPortal(TimeSpan elapsed, bool fromCache)
    {
        PortalMs = elapsed.TotalMilliseconds;
        PortalFromCache = fromCache;
    }

    /// <summary>One read of the Portal staff directory (issue #84), which <c>portal</c> (session check only) leaves out.</summary>
    public void RecordDirectory(TimeSpan elapsed)
    {
        lock (_gate)
        {
            _directoryMs += elapsed.TotalMilliseconds;
            _directoryReads++;
        }
    }

    public void RecordDbCommand(TimeSpan elapsed)
    {
        lock (_gate)
        {
            _dbMs += elapsed.TotalMilliseconds;
            _dbCommands++;
        }
    }

    public static RequestTimings? For(HttpContext? context) =>
        context?.Items.TryGetValue(ItemKey, out var value) == true ? value as RequestTimings : null;

    public static RequestTimings Start(HttpContext context)
    {
        var timings = new RequestTimings();
        context.Items[ItemKey] = timings;
        return timings;
    }

    public string Header(TimeSpan total)
    {
        var parts = new List<string>(4);
        if (PortalMs is { } portal)
            parts.Add($"portal;dur={Ms(portal)};desc=\"{(PortalFromCache ? "cached" : "asked")}\"");
        lock (_gate)
        {
            if (_directoryReads > 0)
                parts.Add($"directory;dur={Ms(_directoryMs)};desc=\"{_directoryReads} {(_directoryReads == 1 ? "read" : "reads")}\"");
            if (_dbCommands > 0)
                parts.Add($"db;dur={Ms(_dbMs)};desc=\"{_dbCommands} {(_dbCommands == 1 ? "query" : "queries")}\"");
        }
        parts.Add($"app;dur={Ms(total.TotalMilliseconds)}");
        return string.Join(", ", parts);
    }

    private static string Ms(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
}

/// <summary>Adds <c>Server-Timing</c> to every response. SERVER_TIMING_ENABLED=false turns it off.</summary>
public sealed class ServerTimingMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        var timings = RequestTimings.Start(context);
        var started = Stopwatch.GetTimestamp();

        context.Response.OnStarting(() =>
        {
            context.Response.Headers.Append("Server-Timing", timings.Header(Stopwatch.GetElapsedTime(started)));
            return Task.CompletedTask;
        });

        return next(context);
    }

    public static bool Enabled(IConfiguration configuration) =>
        !string.Equals(configuration["SERVER_TIMING_ENABLED"], "false", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Adds each EF Core command's duration to the current request's <see cref="RequestTimings"/>.</summary>
public sealed class DbTimingInterceptor(IHttpContextAccessor httpContextAccessor) : DbCommandInterceptor
{
    private void Record(CommandExecutedEventData eventData) =>
        RequestTimings.For(httpContextAccessor.HttpContext)?.RecordDbCommand(eventData.Duration);

    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    {
        Record(eventData);
        return result;
    }

    public override ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        Record(eventData);
        return ValueTask.FromResult(result);
    }

    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        Record(eventData);
        return result;
    }

    public override ValueTask<int> NonQueryExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Record(eventData);
        return ValueTask.FromResult(result);
    }

    public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        Record(eventData);
        return result;
    }

    public override ValueTask<object?> ScalarExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
    {
        Record(eventData);
        return ValueTask.FromResult(result);
    }
}
