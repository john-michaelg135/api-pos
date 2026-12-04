using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Applications.Probe.Anomaly;

public sealed record ProbeAnomalyScanResult(string Mode, int OrdersChecked, int AlertsFound, int AlertsSaved, string? ModelArtifactId);

/// <summary>
/// Runs the anomaly checks over POS records and stores the alerts (issue #49). Ported from the scan lifecycle in
/// ms-pos-probe (scan_history, scan_for_anomalies, save_alerts), with the alert store and watermark in the POS
/// database instead of DuckDB and Redis.
///
/// Three distinct jobs:
/// - History replay: every day of the last year judged against the 90 days before it, as a live scan would have
///   judged it then. Runs when nothing has been replayed yet, or the model or the checks changed.
/// - Incremental scan: orders and refunds changed since the watermark, against the last 90 days.
/// - Reading (ProbeAnomalyAlertService): the page only ever reads stored rows; it never starts a scan.
/// Alerts are inserted only when their dedup key is new, so replays and retries keep review decisions. The
/// watermark moves only in the same save as the alerts it covers.
/// </summary>
public sealed class ProbeAnomalyScanner
{
    public const string StateId = "anomaly";

    private readonly PosDbContext _db;
    private readonly ProbeAnomalyModelStore _models;
    private readonly ILogger<ProbeAnomalyScanner> _logger;

    public ProbeAnomalyScanner(PosDbContext db, ProbeAnomalyModelStore models, ILogger<ProbeAnomalyScanner> logger)
    {
        _db = db;
        _models = models;
        _logger = logger;
    }

    /// <summary>One scheduler tick: a history replay when one is due, then the incremental scan.</summary>
    public async Task<List<ProbeAnomalyScanResult>> RunAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        var results = new List<ProbeAnomalyScanResult>();
        var state = await StateAsync(ct);
        var model = _models.Current();
        state.LastAttemptAt = nowUtc;
        state.ModelArtifactId = model?.ArtifactId;
        state.ModelProblem = _models.Problem;
        try
        {
            if (HistoryDue(state, model))
                results.Add(await ScanHistoryAsync(nowUtc, ProbeAnomalyEngine.HistoryScanDays, model, state, ct));
            results.Add(await ScanIncrementalAsync(nowUtc, model, state, ct));
            state.LastSuccessAt = nowUtc;
            state.LastError = null;
            state.ConsecutiveFailures = 0;
            await _db.SaveChangesAsync(ct);
            return results;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Nothing from the failed part was saved, so the watermark has not moved: the next tick retries it.
            _db.ChangeTracker.Clear();
            state = await StateAsync(ct);
            state.LastAttemptAt = nowUtc;
            state.ConsecutiveFailures += 1;
            var error = $"{ex.GetType().Name}: {ex.Message}";
            state.LastError = error.Length <= 500 ? error : error[..500];
            await _db.SaveChangesAsync(ct);
            _logger.LogError("Probe anomaly scan failed ({Type}); attempt {Count} in a row.", ex.GetType().Name, state.ConsecutiveFailures);
            throw;
        }
    }

    public static bool HistoryDue(ProbeAnomalyScanState state, ProbeIsolationForest? model) =>
        state.HistoryScannedAt is null
        || state.HistoryEngineVersion != ProbeAnomalyEngine.EngineVersion
        || !string.Equals(state.HistoryModelArtifactId, model?.ArtifactId, StringComparison.Ordinal);

    private async Task<ProbeAnomalyScanState> StateAsync(CancellationToken ct)
    {
        var state = await _db.ProbeAnomalyScanStates.FirstOrDefaultAsync(s => s.Id == StateId, ct);
        if (state is not null) return state;
        state = new ProbeAnomalyScanState { Id = StateId };
        _db.ProbeAnomalyScanStates.Add(state);
        return state;
    }

    // ── History replay ──

    /// <summary>
    /// Checks every order and refund from <paramref name="days"/> ago up to <paramref name="untilUtc"/>, each day against the
    /// 90 days before it. Saves new alerts, then sets the watermark to <paramref name="untilUtc"/> in the same save.
    /// </summary>
    public async Task<ProbeAnomalyScanResult> ScanHistoryAsync(DateTime untilUtc, int days, ProbeIsolationForest? model,
        ProbeAnomalyScanState? state = null, CancellationToken ct = default)
    {
        state ??= await StateAsync(ct);
        var untilLocal = ProbeAnomalyEngine.ToLocal(untilUtc);
        var startLocal = untilLocal.Date.AddDays(-days);
        var startUtc = ProbeAnomalyEngine.ToUtc(startLocal);
        var lastDay = DateOnly.FromDateTime(untilLocal);

        var orders = await LoadOrdersAsync(o => o.CreatedAt >= startUtc.AddDays(-ProbeAnomalyEngine.HistoryDays) && o.CreatedAt < untilUtc, ct);
        var refunds = await LoadRefundsAsync(r => r.CreatedAt >= startUtc && r.CreatedAt < untilUtc, ct);
        var voids = (await LoadVoidsAsync(startUtc, untilUtc, ct)).Where(v => v.LocalDate <= lastDay).ToList();
        var rateSince = startUtc.AddDays(-ProbeAnomalyEngine.RateWindowDays);
        var voidRequests = await LoadVoidRequestsAsync(rateSince, untilUtc, ct);
        var rateRefunds = (await LoadRefundsAsync(r => r.CreatedAt >= rateSince && r.CreatedAt < untilUtc, ct)).Select(RequestOf).ToList();
        var staff = await StaffNamesAsync(ct);

        var sales = orders.Where(o => o.IsSale).ToList();
        var ordersByDay = orders.ToLookup(o => o.LocalDate);
        var refundsByDay = refunds.ToLookup(r => r.LocalDate);
        var voidsByDay = voids.ToLookup(v => v.LocalDate);

        var alerts = new List<AnomalyAlertDraft>();
        for (var day = DateOnly.FromDateTime(startLocal); day <= lastDay; day = day.AddDays(1))
        {
            var dayStart = day.ToDateTime(TimeOnly.MinValue);
            var dayEndUtc = Min(ProbeAnomalyEngine.ToUtc(dayStart.AddDays(1)), untilUtc);
            var todays = ordersByDay[day].ToList();
            var todaysRefunds = refundsByDay[day].ToList();
            var todaysVoids = voidsByDay[day].ToList();
            var weekEnd = day.DayOfWeek == DayOfWeek.Sunday || day == lastDay;
            if (todays.Count == 0 && todaysRefunds.Count == 0 && todaysVoids.Count == 0 && !weekEnd) continue;

            var past = sales.Where(o => o.CreatedLocal >= dayStart.AddDays(-ProbeAnomalyEngine.HistoryDays) && o.CreatedLocal < dayStart).ToList();
            var baselines = ProbeAnomalyEngine.BuildBaselines(past, ProbeAnomalyEngine.ToLocal(dayEndUtc));
            var when = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            foreach (var o in todays) when[o.Reference] = o.CreatedUtc;
            foreach (var r in todaysRefunds) when[r.Reference] = r.CreatedUtc;

            var found = ProbeAnomalyEngine.EvaluateOrders(todays, baselines, model);
            found.AddRange(ProbeAnomalyEngine.EvaluateDiscountShare(todays, baselines, day));
            found.AddRange(ProbeAnomalyEngine.EvaluateRefunds(todaysRefunds, baselines));
            found.AddRange(ProbeAnomalyEngine.EvaluateBursts(todaysRefunds.Select(BurstOf).ToList(), "refund-burst", "refund requests"));
            found.AddRange(ProbeAnomalyEngine.EvaluateBursts(todaysVoids, "void-burst", "voided sales"));
            if (weekEnd)
            {
                var windowEnd = Min(dayStart.AddDays(1), untilLocal);
                found.AddRange(ProbeAnomalyEngine.EvaluateCashierRates(
                    ProbeAnomalyEngine.ActivityWindow(orders, voidRequests, rateRefunds, windowEnd.AddDays(-ProbeAnomalyEngine.RateWindowDays), windowEnd), day));
            }
            foreach (var alert in found)
            {
                alert.OccurredAt ??= when.TryGetValue(alert.OrderNumber, out var at) ? at : dayEndUtc.AddSeconds(-1);
                if (ProbeAnomalyEngine.IsPerson(alert.CashierId)) alert.CashierName = staff.GetValueOrDefault(alert.CashierId!);
            }
            alerts.AddRange(found);
        }

        var saved = await AddNewAsync(alerts, untilUtc, "history", model, ct);
        state.Watermark = untilUtc;
        state.HistoryScannedAt = untilUtc;
        state.HistoryModelArtifactId = model?.ArtifactId;
        state.HistoryEngineVersion = ProbeAnomalyEngine.EngineVersion;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Probe anomaly history replay: {Days} days, {Orders} orders, {Found} alerts found, {Saved} new.", days, orders.Count, alerts.Count, saved);
        return new ProbeAnomalyScanResult("history", orders.Count, alerts.Count, saved, model?.ArtifactId);
    }

    // ── Incremental scan ──

    /// <summary>Orders and refunds changed after the watermark (and up to now), against the last 90 days.</summary>
    public async Task<ProbeAnomalyScanResult> ScanIncrementalAsync(DateTime nowUtc, ProbeIsolationForest? model,
        ProbeAnomalyScanState? state = null, CancellationToken ct = default)
    {
        state ??= await StateAsync(ct);
        var since = state.Watermark ?? nowUtc.AddDays(-ProbeAnomalyEngine.FirstScanDays);
        var nowLocal = ProbeAnomalyEngine.ToLocal(nowUtc);
        var today = DateOnly.FromDateTime(nowLocal);

        var window = await LoadOrdersAsync(o => o.CreatedAt >= nowUtc.AddDays(-ProbeAnomalyEngine.HistoryDays) && o.CreatedAt <= nowUtc, ct);
        var history = window.Where(o => o.IsSale).ToList();
        var changed = await LoadOrdersAsync(o => o.UpdatedAt > since && o.UpdatedAt <= nowUtc, ct);
        var refunds = await LoadRefundsAsync(r => r.UpdatedAt > since && r.UpdatedAt <= nowUtc, ct);
        var twoDays = nowUtc.AddDays(-2);
        var recentRefunds = await LoadRefundsAsync(r => r.CreatedAt >= twoDays && r.CreatedAt <= nowUtc, ct);
        var recentVoids = await LoadVoidsAsync(twoDays, nowUtc.AddTicks(1), ct);
        var rateSince = nowUtc.AddDays(-ProbeAnomalyEngine.RateWindowDays);
        var voidRequests = await LoadVoidRequestsAsync(rateSince, nowUtc.AddTicks(1), ct);
        var rateRefunds = (await LoadRefundsAsync(r => r.CreatedAt >= rateSince && r.CreatedAt <= nowUtc, ct)).Select(RequestOf).ToList();
        var staff = await StaffNamesAsync(ct);

        var baselines = ProbeAnomalyEngine.BuildBaselines(history, nowLocal);
        var alerts = ProbeAnomalyEngine.EvaluateOrders(changed, baselines, model);
        alerts.AddRange(ProbeAnomalyEngine.EvaluateDiscountShare(changed, baselines, today));
        alerts.AddRange(ProbeAnomalyEngine.EvaluateRefunds(refunds, baselines));
        alerts.AddRange(ProbeAnomalyEngine.EvaluateBursts(recentRefunds.Select(BurstOf).ToList(), "refund-burst", "refund requests"));
        alerts.AddRange(ProbeAnomalyEngine.EvaluateBursts(recentVoids, "void-burst", "voided sales"));
        alerts.AddRange(ProbeAnomalyEngine.EvaluateCashierRates(
            ProbeAnomalyEngine.ActivityWindow(window, voidRequests, rateRefunds, nowLocal.AddDays(-ProbeAnomalyEngine.RateWindowDays), nowLocal.AddTicks(1)), today));
        foreach (var alert in alerts)
        {
            alert.OccurredAt ??= nowUtc;
            if (ProbeAnomalyEngine.IsPerson(alert.CashierId)) alert.CashierName = staff.GetValueOrDefault(alert.CashierId!);
        }

        var saved = await AddNewAsync(alerts, nowUtc, "live", model, ct);
        state.Watermark = nowUtc;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Probe anomaly scan: {Orders} orders and {Refunds} refunds checked, {Found} alerts found, {Saved} new, model {Model}.",
            changed.Count, refunds.Count, alerts.Count, saved, model?.ArtifactId ?? "none");
        return new ProbeAnomalyScanResult("live", changed.Count, alerts.Count, saved, model?.ArtifactId);
    }

    // ── Saving ──

    /// <summary>Adds alerts whose dedup key is new (to this batch and to the store). Not saved until the caller saves.</summary>
    private async Task<int> AddNewAsync(List<AnomalyAlertDraft> alerts, DateTime nowUtc, string source, ProbeIsolationForest? model, CancellationToken ct)
    {
        var keys = alerts.Select(a => a.DedupKey).Distinct(StringComparer.Ordinal).ToList();
        var existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in keys.Chunk(500))
            existing.UnionWith(await _db.ProbeAnomalyAlerts.AsNoTracking().Where(a => chunk.Contains(a.DedupKey)).Select(a => a.DedupKey).ToListAsync(ct));

        var added = 0;
        foreach (var alert in alerts)
        {
            if (!existing.Add(alert.DedupKey)) continue;
            _db.ProbeAnomalyAlerts.Add(ToEntity(alert, nowUtc, source, model));
            added++;
        }
        return added;
    }

    /// <summary>
    /// "ALT-" and the first 12 hex digits of the dedup key's SHA-256: the same alert gets the same ID in every replay,
    /// retry and environment, so a fixture's alert can be named in advance.
    /// </summary>
    public static string AlertIdFor(string dedupKey) =>
        "ALT-" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(dedupKey)))[..12].ToLowerInvariant();

    public static ProbeAnomalyAlert ToEntity(AnomalyAlertDraft alert, DateTime nowUtc, string source, ProbeIsolationForest? model) => new()
    {
        AlertId = AlertIdFor(alert.DedupKey),
        DedupKey = alert.DedupKey,
        Kind = alert.Kind,
        Risk = alert.Risk,
        Reason = alert.Reason.Length <= 2000 ? alert.Reason : alert.Reason[..2000],
        Segment = alert.Segment,
        OrderNumber = alert.OrderNumber,
        OrderId = alert.OrderId,
        RefundRequestId = alert.RefundRequestId,
        Aggregate = alert.Aggregate,
        Amount = Math.Round((decimal)alert.Amount, 2, MidpointRounding.ToEven),
        Score = Math.Round(alert.Score, 4, MidpointRounding.ToEven),
        CashierId = alert.CashierId,
        CashierName = alert.CashierName,
        LocationId = alert.LocationId,
        LocationName = alert.LocationName,
        OccurredAt = alert.OccurredAt ?? nowUtc,
        DetectedAt = nowUtc,
        Status = "New",
        Details = JsonSerializer.Serialize(new ProbeAnomalyDetails
        {
            Explanation = ProbeAnomalyEngine.Explanation(alert),
            Findings = alert.Findings,
            Codes = alert.Findings.Select(f => f.Code).ToList(),
            Figures = alert.Context,
            ModelScore = alert.Findings.Any(f => f.Code == "model-outlier") ? alert.Score : null,
        }, ProbeAnomalyDetails.Json),
        Source = source,
        ModelArtifactId = model?.ArtifactId,
    };

    // ── Reads (LINQ, so they run on PostgreSQL and in tests alike) ──

    private async Task<List<AnomalyOrder>> LoadOrdersAsync(System.Linq.Expressions.Expression<Func<Order, bool>> where, CancellationToken ct)
    {
        var rows = await _db.Orders.AsNoTracking().Where(where).OrderBy(o => o.CreatedAt).ThenBy(o => o.OrderId)
            .Select(o => new
            {
                o.OrderId, o.OrderNumber, o.OrderType, o.OrderSource, o.LocationId,
                LocationName = o.Location != null ? o.Location.LocationName : null,
                o.SubmittedBy, o.CreatedAt, o.UpdatedAt, o.TotalAmount, o.PaymentStatus, o.OrderStatus, o.SeniorPwdId,
                Items = o.OrderItems.Where(i => i.ProductVariation != null).Select(i => new { i.ProductVariation.VariationName, i.Quantity }).ToList(),
                Paid = o.Payments.Where(p => p.PaymentStatus == "Success" || p.PaymentStatus == "Paid").Sum(p => (decimal?)p.AmountPaid) ?? 0m,
            })
            .ToListAsync(ct);
        return rows.Select(o => new AnomalyOrder
        {
            OrderId = o.OrderId,
            OrderNumber = o.OrderNumber,
            OrderType = o.OrderType,
            OrderSource = o.OrderSource,
            LocationId = o.LocationId,
            LocationName = o.LocationName,
            CashierId = o.SubmittedBy?.ToString(CultureInfo.InvariantCulture),
            CreatedUtc = Utc(o.CreatedAt),
            UpdatedUtc = Utc(o.UpdatedAt),
            Total = (double)o.TotalAmount,
            PaymentStatus = o.PaymentStatus,
            OrderStatus = o.OrderStatus,
            HasDiscount = !string.IsNullOrEmpty(o.SeniorPwdId),
            Items = o.Items.Select(i => new AnomalyItem(i.VariationName, i.Quantity)).ToList(),
            Paid = (double)o.Paid,
        }).ToList();
    }

    private async Task<List<AnomalyRefund>> LoadRefundsAsync(System.Linq.Expressions.Expression<Func<RefundRequest, bool>> where, CancellationToken ct)
    {
        var rows = await _db.RefundRequests.AsNoTracking().Where(where)
            .Join(_db.Orders.AsNoTracking(), r => r.OrderId, o => o.OrderId, (r, o) => new
            {
                r.RefundRequestId, r.OrderId, o.OrderNumber, o.OrderType, o.OrderSource, r.LocationId, r.Status, r.RequestedBy, r.ApprovedBy, r.CreatedAt,
                // The price on the order line times the quantity returned, as the source engine worked it out.
                UnitPrice = o.OrderItems.Where(i => i.VariationId == r.VariationId).OrderBy(i => i.ItemId).Select(i => (decimal?)i.UnitPrice).FirstOrDefault(),
                r.QuantityToReturn,
            })
            .ToListAsync(ct);
        var names = await BranchNamesAsync(ct);
        return rows.OrderBy(r => r.CreatedAt).ThenBy(r => r.RefundRequestId).Select(r => new AnomalyRefund
        {
            RefundId = r.RefundRequestId,
            OrderId = r.OrderId,
            OrderNumber = r.OrderNumber,
            OrderType = r.OrderType,
            OrderSource = r.OrderSource,
            LocationId = r.LocationId,
            LocationName = names.GetValueOrDefault(r.LocationId),
            Status = r.Status,
            RequestedBy = r.RequestedBy.ToString(CultureInfo.InvariantCulture),
            ApprovedBy = r.ApprovedBy?.ToString(CultureInfo.InvariantCulture),
            CreatedUtc = Utc(r.CreatedAt),
            Amount = (double)((r.UnitPrice ?? 0m) * r.QuantityToReturn),
        }).ToList();
    }

    /// <summary>Voided sales updated in [since, until): who asked for the void, falling back to who rang up the sale.</summary>
    private async Task<List<AnomalyEvent>> LoadVoidsAsync(DateTime sinceUtc, DateTime untilUtc, CancellationToken ct)
    {
        var rows = await _db.Orders.AsNoTracking()
            .Where(o => o.OrderStatus == "Voided" && o.UpdatedAt >= sinceUtc && o.UpdatedAt < untilUtc)
            .OrderBy(o => o.UpdatedAt).ThenBy(o => o.OrderId)
            .Select(o => new
            {
                o.OrderId, o.OrderNumber, o.LocationId, LocationName = o.Location != null ? o.Location.LocationName : null, o.TotalAmount, o.UpdatedAt,
                Requester = o.StatusHistory.Where(h => h.NewStatus == "Void Requested").OrderByDescending(h => h.CreatedAt).Select(h => h.ChangedBy).FirstOrDefault(),
                o.SubmittedBy,
            })
            .ToListAsync(ct);
        return rows.Select(o => new AnomalyEvent(
            (o.Requester ?? o.SubmittedBy)?.ToString(CultureInfo.InvariantCulture),
            DateOnly.FromDateTime(ProbeAnomalyEngine.ToLocal(Utc(o.UpdatedAt))),
            o.OrderId, string.IsNullOrEmpty(o.OrderNumber) ? o.OrderId.ToString(CultureInfo.InvariantCulture) : o.OrderNumber,
            (double)o.TotalAmount, o.LocationId, o.LocationName)).ToList();
    }

    /// <summary>Every void request filed in [since, until), one row each.</summary>
    private async Task<List<AnomalyRequest>> LoadVoidRequestsAsync(DateTime sinceUtc, DateTime untilUtc, CancellationToken ct)
    {
        var rows = await _db.OrderStatusHistories.AsNoTracking()
            .Where(h => h.NewStatus == "Void Requested" && h.CreatedAt >= sinceUtc && h.CreatedAt < untilUtc && h.ChangedBy != null)
            .Join(_db.Orders.AsNoTracking().Where(o => o.LocationId != null), h => h.OrderId, o => o.OrderId, (h, o) => new
            {
                h.ChangedBy, LocationId = o.LocationId!.Value, o.OrderId, o.TotalAmount, o.OrderNumber, h.CreatedAt,
            })
            .ToListAsync(ct);
        var names = await BranchNamesAsync(ct);
        return rows.OrderBy(r => r.CreatedAt).Select(r => new AnomalyRequest(
            r.ChangedBy!.Value.ToString(CultureInfo.InvariantCulture), r.LocationId, r.OrderId,
            string.IsNullOrEmpty(r.OrderNumber) ? r.OrderId.ToString(CultureInfo.InvariantCulture) : r.OrderNumber,
            (double)r.TotalAmount, names.GetValueOrDefault(r.LocationId), ProbeAnomalyEngine.ToLocal(Utc(r.CreatedAt)))).ToList();
    }

    private Dictionary<int, string>? _branchNames;

    private async Task<Dictionary<int, string>> BranchNamesAsync(CancellationToken ct) =>
        _branchNames ??= await _db.Locations.AsNoTracking().ToDictionaryAsync(l => l.LocationId, l => l.LocationName, ct);

    /// <summary>Staff number → display name (the POS staff table).</summary>
    private async Task<Dictionary<string, string>> StaffNamesAsync(CancellationToken ct)
    {
        try
        {
            return (await _db.PosStaffUsers.AsNoTracking().Select(s => new { s.Id, s.DisplayName, s.Username }).ToListAsync(ct))
                .ToDictionary(s => s.Id.ToString(CultureInfo.InvariantCulture), s => string.IsNullOrEmpty(s.DisplayName) ? s.Username : s.DisplayName!, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Probe anomaly scan could not read staff names ({Type}).", ex.GetType().Name);
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private static AnomalyEvent BurstOf(AnomalyRefund r) => new(r.RequestedBy, r.LocalDate, r.OrderId, r.Reference, r.Amount, r.LocationId, r.LocationName);

    private static AnomalyRequest RequestOf(AnomalyRefund r) => new(r.RequestedBy, r.LocationId, r.OrderId, r.Reference, r.Amount, r.LocationName, r.CreatedLocal);

    private static DateTime Utc(DateTime value) => value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static DateTime Min(DateTime a, DateTime b) => a <= b ? a : b;
}

/// <summary>What <see cref="ProbeAnomalyAlert.Details"/> holds.</summary>
public sealed class ProbeAnomalyDetails
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public List<string> Explanation { get; init; } = [];
    public List<AnomalyFinding> Findings { get; init; } = [];
    public List<string> Codes { get; init; } = [];
    public AnomalyContext Figures { get; init; } = new();
    public double? ModelScore { get; init; }
}
