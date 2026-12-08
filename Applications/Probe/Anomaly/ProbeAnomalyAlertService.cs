using System.Text.Json;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Applications.Probe.Anomaly;

public sealed record ProbeAnomalyLink(string Label, string Href);

public sealed class ProbeAnomalyAlertDto
{
    public string AlertId { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string KindLabel { get; init; } = string.Empty;
    public string Risk { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public DateTime OccurredAt { get; init; }
    public DateTime DetectedAt { get; init; }
    public decimal Amount { get; init; }
    public string? OrderNumber { get; init; }
    public bool Aggregate { get; init; }
    public string? Segment { get; init; }
    public string? SegmentLabel { get; init; }
    public string? CashierName { get; init; }
    public int? LocationId { get; init; }
    public string? Branch { get; init; }
    public DateTime? StatusChangedAt { get; init; }
    public string? StatusChangedByName { get; init; }
}

public sealed class ProbeAnomalyAlertDetailDto
{
    public required ProbeAnomalyAlertDto Alert { get; init; }
    public List<string> Explanation { get; init; } = [];
    public List<AnomalyFinding> Findings { get; init; } = [];
    public AnomalyContext Figures { get; init; } = new();
    public double? ModelScore { get; init; }
    /// <summary>Only when the record exists and is in the viewer's scope.</summary>
    public ProbeAnomalyLink? Link { get; init; }
}

public sealed class ProbeAnomalyScanInfo
{
    public DateTime? LastSuccessAt { get; init; }
    /// <summary>True when the latest scan failed; the list is then as of <see cref="LastSuccessAt"/>.</summary>
    public bool Failing { get; init; }
    public bool HistoryReplayed { get; init; }
    public string? ModelArtifactId { get; init; }
}

public sealed class ProbeAnomalyAlertPage
{
    public List<ProbeAnomalyAlertDto> Alerts { get; init; } = [];
    public int Total { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
    public int TotalPages { get; init; }
    public Dictionary<string, int> StatusCounts { get; init; } = new();
    public ProbeAnomalyScanInfo Scan { get; init; } = new();
}

public sealed record ProbeModelChannel(string Segment, string Label, bool Trained, int TrainingOrders);

/// <summary>How reviewers handled the deployed model's alerts in the viewer's branches.</summary>
public sealed record ProbeModelReviews(int New, int Reviewed, int Dismissed);

/// <summary>
/// The accuracy report for the deployed Isolation Forest model: what it was trained on, how it agreed with proxy labels
/// when it was trained, and how its alerts were reviewed since. Deployed is false when no artifact is loaded.
/// </summary>
public sealed class ProbeModelReport
{
    public bool Deployed { get; init; }
    /// <summary>Why no model is in use (missing or unreadable artifact); null when one is.</summary>
    public string? Problem { get; init; }
    public string? ArtifactId { get; init; }
    public DateTime? TrainedAt { get; init; }
    public DateTime? TrainedUntil { get; init; }
    public int? TrainingDays { get; init; }
    public double? Contamination { get; init; }
    public int MinTrainingOrders { get; init; } = ProbeAnomalyAlertService.MinTrainingOrders;
    public List<ProbeModelChannel> Channels { get; init; } = [];
    public ProbeModelMetrics? Metrics { get; init; }
    public ProbeModelReviews Reviews { get; init; } = new(0, 0, 0);
    /// <summary>Whether the scanner has put this model to work yet (issue #53): a new model replays history first.</summary>
    public ProbeModelScan Scan { get; init; } = new();
}

/// <summary>
/// The scanner's progress with the loaded model. <see cref="ScannedWithArtifactId"/> is the model the latest scan used;
/// <see cref="HistoryReplayed"/> is true once the history replay with this model finished, so its alerts are complete.
/// </summary>
public sealed class ProbeModelScan
{
    public DateTime? LastSuccessAt { get; init; }
    public bool Failing { get; init; }
    public string? ScannedWithArtifactId { get; init; }
    public bool HistoryReplayed { get; init; }
}

/// <summary>A short list of the newest alerts still marked New, for the Copilot's "right now".</summary>
public sealed record ProbeAnomalyFeed(int NewCount, List<ProbeAnomalyAlertDto> Newest);

/// <summary>
/// Reads and reviews stored anomaly alerts (issue #49). Never scans. The viewer's resolved Probe scope is applied to
/// every read and every change, including requests by alert ID: an alert outside the scope is answered exactly as an
/// unknown ID.
/// </summary>
public class ProbeAnomalyAlertService
{
    public static readonly string[] Statuses = ["New", "Reviewed", "Dismissed"];
    public const int MaxPageSize = 50;
    /// <summary>Orders a channel needs before the trainer fits it a model (ml/probe_anomaly/train_iforest.py).</summary>
    public const int MinTrainingOrders = 40;

    private readonly PosDbContext _db;

    public ProbeAnomalyAlertService(PosDbContext db) => _db = db;

    public static string KindLabel(string kind) => kind switch
    {
        "sale" => "Sale",
        "refund" => "Refund",
        "refund-burst" => "Refund burst",
        "void-burst" => "Void burst",
        "discount-share" => "Senior/PWD discounts",
        "void-rate" => "Cashier void rate",
        "refund-rate" => "Cashier refund rate",
        _ => kind,
    };

    private static IQueryable<ProbeAnomalyAlert> InScope(IQueryable<ProbeAnomalyAlert> alerts, ProbeScope scope)
    {
        if (scope.IsAll) return alerts;
        var ids = scope.LocationIds;
        return alerts.Where(a => a.LocationId != null && ids.Contains(a.LocationId.Value));
    }

    private static bool Allows(ProbeScope scope, int? locationId) =>
        scope.IsAll || (locationId is { } id && scope.LocationIds.Contains(id));

    public async Task<ProbeAnomalyAlertPage> ListAsync(ProbeScope scope, int page, int pageSize, string? status, CancellationToken ct = default)
    {
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);
        page = Math.Max(1, page);
        var scoped = InScope(_db.ProbeAnomalyAlerts.AsNoTracking(), scope);
        var counts = (await scoped.GroupBy(a => a.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct))
            .ToDictionary(x => x.Key, x => x.Count, StringComparer.Ordinal);
        foreach (var s in Statuses) counts.TryAdd(s, 0);

        var filtered = Statuses.Contains(status) ? scoped.Where(a => a.Status == status) : scoped;
        // Issue #78: the status counts already hold the total, so it isn't counted a second time.
        var total = Statuses.Contains(status) ? counts[status!] : counts.Values.Sum();
        var totalPages = (total + pageSize - 1) / pageSize;
        // Past the last page (its last alert was just reviewed): answer with the last page instead of an empty one,
        // so the browser doesn't have to ask again.
        if (totalPages > 0 && page > totalPages) page = totalPages;
        var rows = await filtered.OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.DetectedAt).ThenBy(a => a.AlertId)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var state = await _db.ProbeAnomalyScanStates.AsNoTracking().FirstOrDefaultAsync(s => s.Id == ProbeAnomalyScanner.StateId, ct);

        return new ProbeAnomalyAlertPage
        {
            Alerts = rows.Select(a => ToDto(a)).ToList(),
            Total = total,
            Page = page,
            PageSize = pageSize,
            TotalPages = totalPages,
            StatusCounts = counts,
            Scan = new ProbeAnomalyScanInfo
            {
                LastSuccessAt = state?.LastSuccessAt,
                Failing = state is { ConsecutiveFailures: > 0 },
                HistoryReplayed = state?.HistoryScannedAt is not null,
                ModelArtifactId = state?.ModelArtifactId,
            },
        };
    }

    /// <summary>One alert with its stored explanation and evidence; null when unknown or outside the scope.</summary>
    public async Task<ProbeAnomalyAlertDetailDto?> GetAsync(ProbeScope scope, string alertId, CancellationToken ct = default)
    {
        var alert = await InScope(_db.ProbeAnomalyAlerts.AsNoTracking(), scope).FirstOrDefaultAsync(a => a.AlertId == alertId, ct);
        return alert is null ? null : await DetailAsync(alert, scope, ct);
    }

    /// <summary>
    /// For the Copilot (issue #55): the alerts raised on one order number, whatever their status, newest first, with their
    /// stored evidence. Only alerts in the scope are read, so an order at another branch is answered exactly as one with
    /// no alert. <paramref name="total"/> counts every match when more than <paramref name="take"/> do.
    /// </summary>
    public virtual async Task<(List<ProbeAnomalyAlertDetailDto> Alerts, int Total)> FindByOrderAsync(ProbeScope scope, string orderNumber, int take, CancellationToken ct = default)
    {
        var number = orderNumber.Trim().ToUpperInvariant();
        var matches = InScope(_db.ProbeAnomalyAlerts.AsNoTracking(), scope).Where(a => a.OrderNumber == number);
        var total = await matches.CountAsync(ct);
        if (total == 0) return ([], 0);
        var rows = await matches.OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.DetectedAt).ThenBy(a => a.AlertId).Take(take).ToListAsync(ct);
        var details = new List<ProbeAnomalyAlertDetailDto>(rows.Count);
        foreach (var row in rows) details.Add(await DetailAsync(row, scope, ct));
        return (details, total);
    }

    private async Task<ProbeAnomalyAlertDetailDto> DetailAsync(ProbeAnomalyAlert alert, ProbeScope scope, CancellationToken ct)
    {
        ProbeAnomalyDetails? details = null;
        try
        {
            details = JsonSerializer.Deserialize<ProbeAnomalyDetails>(alert.Details, ProbeAnomalyDetails.Json);
        }
        catch (JsonException)
        {
            // Shown without its explanation rather than not at all.
        }

        return new ProbeAnomalyAlertDetailDto
        {
            Alert = ToDto(alert),
            Explanation = details?.Explanation ?? [],
            Findings = details?.Findings ?? [],
            Figures = details?.Figures ?? new AnomalyContext(),
            ModelScore = details?.ModelScore,
            Link = await LinkAsync(alert, scope, ct),
        };
    }

    /// <summary>Sets the shared review status. Null when the alert is unknown or outside the scope.</summary>
    public async Task<ProbeAnomalyAlertDto?> SetStatusAsync(ProbeViewer viewer, ProbeScope scope, string alertId, string status, DateTime nowUtc, CancellationToken ct = default)
    {
        if (!Statuses.Contains(status)) throw new ArgumentException("Status must be New, Reviewed or Dismissed.", nameof(status));
        var alert = await InScope(_db.ProbeAnomalyAlerts, scope).FirstOrDefaultAsync(a => a.AlertId == alertId, ct);
        if (alert is null) return null;
        alert.Status = status;
        alert.StatusChangedAt = nowUtc;
        alert.StatusChangedBy = viewer.StaffId;
        alert.StatusChangedByName = viewer.Name;
        await _db.SaveChangesAsync(ct);
        return ToDto(alert);
    }

    /// <summary>For the Copilot: how many alerts are still New in the scope, and the newest few.</summary>
    public virtual async Task<ProbeAnomalyFeed> FeedAsync(ProbeScope scope, int take, CancellationToken ct = default)
    {
        var open = InScope(_db.ProbeAnomalyAlerts.AsNoTracking(), scope).Where(a => a.Status == "New");
        var count = await open.CountAsync(ct);
        var newest = await open.OrderByDescending(a => a.OccurredAt).ThenBy(a => a.AlertId).Take(take).ToListAsync(ct);
        return new ProbeAnomalyFeed(count, newest.Select(a => ToDto(a)).ToList());
    }

    /// <summary>
    /// The deployed model's accuracy report. Training figures come from the artifact; review counts are the model's own
    /// alerts (model-outlier, raised while this artifact was in use) in the viewer's scope.
    /// </summary>
    public virtual async Task<ProbeModelReport> ModelReportAsync(ProbeScope scope, ProbeIsolationForest? model, string? problem, CancellationToken ct = default)
    {
        if (model is null) return new ProbeModelReport { Deployed = false, Problem = problem ?? "No model artifact is deployed." };

        var artifactId = model.ArtifactId;
        var byStatus = await InScope(_db.ProbeAnomalyAlerts.AsNoTracking(), scope)
            .Where(a => a.Kind == "sale" && a.ModelArtifactId == artifactId && a.DedupKey.Contains("model-outlier"))
            .GroupBy(a => a.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        int Count(string status) => byStatus.FirstOrDefault(x => x.Status == status)?.Count ?? 0;
        var state = await _db.ProbeAnomalyScanStates.AsNoTracking().FirstOrDefaultAsync(s => s.Id == ProbeAnomalyScanner.StateId, ct);

        return new ProbeModelReport
        {
            Deployed = true,
            ArtifactId = artifactId,
            TrainedAt = model.TrainedAt,
            TrainedUntil = model.TrainedUntil,
            TrainingDays = model.TrainingDays,
            Contamination = model.Contamination,
            Channels = ProbeAnomalyEngine.Segments.Select(segment => model.Channels.TryGetValue(segment, out var channel)
                    ? new ProbeModelChannel(segment, ProbeAnomalyEngine.SegmentLabel[segment], true, channel.TrainingOrders)
                    : new ProbeModelChannel(segment, ProbeAnomalyEngine.SegmentLabel[segment], false, 0))
                .ToList(),
            Metrics = model.Metrics,
            Reviews = new ProbeModelReviews(Count("New"), Count("Reviewed"), Count("Dismissed")),
            Scan = new ProbeModelScan
            {
                LastSuccessAt = state?.LastSuccessAt,
                Failing = state is { ConsecutiveFailures: > 0 },
                ScannedWithArtifactId = state?.ModelArtifactId,
                HistoryReplayed = state?.HistoryScannedAt is not null
                    && string.Equals(state.HistoryModelArtifactId, artifactId, StringComparison.Ordinal),
            },
        };
    }

    private async Task<ProbeAnomalyLink?> LinkAsync(ProbeAnomalyAlert alert, ProbeScope scope, CancellationToken ct)
    {
        if (alert.OrderId is not { } orderId) return null;
        var order = await _db.Orders.AsNoTracking().Where(o => o.OrderId == orderId).Select(o => new { o.OrderNumber, o.LocationId }).FirstOrDefaultAsync(ct);
        if (order is null || !Allows(scope, order.LocationId)) return null;
        var label = alert.Aggregate ? $"Latest order {order.OrderNumber}" : $"Order {order.OrderNumber}";
        return new ProbeAnomalyLink(label, $"/order-management?orderId={orderId}");
    }

    private static ProbeAnomalyAlertDto ToDto(ProbeAnomalyAlert a) => new()
    {
        AlertId = a.AlertId,
        Kind = a.Kind,
        KindLabel = KindLabel(a.Kind),
        Risk = a.Risk,
        Reason = a.Reason,
        Status = a.Status,
        OccurredAt = DateTime.SpecifyKind(a.OccurredAt, DateTimeKind.Utc),
        DetectedAt = DateTime.SpecifyKind(a.DetectedAt, DateTimeKind.Utc),
        Amount = a.Amount,
        OrderNumber = a.OrderNumber,
        Aggregate = a.Aggregate,
        Segment = a.Segment,
        SegmentLabel = a.Segment is not null && ProbeAnomalyEngine.SegmentLabel.TryGetValue(a.Segment, out var label) ? label : null,
        CashierName = a.CashierName,
        LocationId = a.LocationId,
        Branch = a.LocationName,
        StatusChangedAt = a.StatusChangedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
        StatusChangedByName = a.StatusChangedByName,
    };
}
