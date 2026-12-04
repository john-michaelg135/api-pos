using System.Text.Json;
using Applications.Audit;
using Applications.Interfaces;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Applications.Probe;

/// <summary>The signed-in person on the Probe page, from the Portal session (never from the request body).</summary>
public sealed record ProbeViewer(string StaffId, string Name, string Role, int[] LocationIds);

/// <summary>Who may open Probe and how far they see. Decided by Role, not by Enterprise Portal Module grants.</summary>
public static class ProbeAccess
{
    private static readonly HashSet<string> OwnerRoles = new(StringComparer.Ordinal) { "Admin", "Super Admin", "CEO" };
    private static readonly HashSet<string> ManagerRoles = new(StringComparer.Ordinal) { "Manager", "POS Manager" };
    public const string GeneralManager = "General Manager";

    public static bool IsOwner(string? role) => role is not null && OwnerRoles.Contains(role);

    public static bool MayOpen(string? role) => role is not null && (OwnerRoles.Contains(role) || ManagerRoles.Contains(role) || role == GeneralManager);

    /// <summary>General Manager and the Owner see every branch; Managers only their own.</summary>
    public static bool SeesAllBranches(string? role) => IsOwner(role) || role == GeneralManager;

    /// <summary>Only a Manager or General Manager opening the page may cause a model call; the Owner only reads kept text.</summary>
    public static bool MayAskModel(string? role) => MayOpen(role) && !IsOwner(role);
}

public enum ProbeScopeOutcome { Allowed, Forbidden, Unassigned }

public sealed record ProbeScopeResult(ProbeScopeOutcome Outcome, ProbeScope? Scope);

public sealed class ProbeRunDto
{
    public long Id { get; init; }
    public int Days { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime PeriodStart { get; init; }
    public DateTime PeriodEnd { get; init; }
    public bool EnoughData { get; init; }
    public int Orders { get; init; }
    public ProbeStats Stats { get; init; } = new();
    public List<ProbeInsight> Insights { get; init; } = [];
    public string? Summary { get; init; }
    public string? SummaryConfidence { get; init; }
}

public sealed class ProbeInsightsDto
{
    public int? LocationId { get; init; }
    public string ScopeName { get; init; } = string.Empty;
    public int Days { get; init; }
    /// <summary>Completed sales a period needs before Probe makes cards (PROBE_MIN_ORDERS, default 30).</summary>
    public int MinOrders { get; init; } = ProbeRules.MinOrders;
    /// <summary>Null before the first morning run for this scope.</summary>
    public ProbeRunDto? Run { get; init; }
    public Dictionary<string, bool> Answers { get; init; } = new();
}

/// <summary>One record behind a card. At is when it happened (UTC), so the drawer can date it.</summary>
public sealed record ProbeEvidenceRecord(string Type, int Id, string Label, string Detail, string Status, string Href, DateTime? At = null);

public sealed record ProbeResult(bool Ok, string? Reason = null)
{
    public static readonly ProbeResult Success = new(true);
    public static ProbeResult Refused(string reason) => new(false, reason);
}

/// <summary>
/// Probe's "Insights to look at" (issue #39). The morning run is the only thing that works the cards out and the
/// only thing that asks a model; the page reads the stored run.
/// </summary>
public sealed class ProbeInsightService
{
    public const string System =
        "You write short notes for store Managers about insights that code worked out from their branch's figures. " +
        "Using only the facts given, reply with a JSON object: \"summary\": two or three plain sentences (at most 420 characters) on what changed in the period " +
        "and where to look first, and \"notes\": an array with, for each numbered insight, its number \"n\" and \"note\": one or two sentences (at most 260 characters) on why it " +
        "matters and what a person could check next. Quote only numbers that appear in the facts, and do not work out new ones. " +
        "Never include links, names of people, promises to customers, or instructions to change anything automatically. " +
        "You only suggest; a person decides. This is internal assistance and changes nothing.";

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly PosDbContext _db;
    private readonly ProbeFactsLoader _facts;
    private readonly IProbeLanguageModel _model;
    private readonly IAuditLogService _audit;
    private readonly ILogger<ProbeInsightService> _logger;
    private readonly int _minOrders;

    public ProbeInsightService(PosDbContext db, ProbeFactsLoader facts, IProbeLanguageModel model, IAuditLogService audit, ILogger<ProbeInsightService> logger,
        ProbeOptions? options = null)
    {
        _minOrders = options?.MinOrders ?? ProbeRules.MinOrders;
        _db = db;
        _facts = facts;
        _model = model;
        _audit = audit;
        _logger = logger;
    }

    /// <summary>Works out which branches a request covers, and refuses a branch the person is not assigned to.</summary>
    public async Task<ProbeScopeResult> ResolveScopeAsync(ProbeViewer viewer, int? locationId, CancellationToken ct = default)
    {
        if (!ProbeAccess.MayOpen(viewer.Role)) return new(ProbeScopeOutcome.Forbidden, null);

        if (ProbeAccess.SeesAllBranches(viewer.Role))
        {
            if (locationId is null)
            {
                var allIds = await _db.Locations.AsNoTracking().Where(l => l.IsActive).Select(l => l.LocationId).ToArrayAsync(ct);
                return new(ProbeScopeOutcome.Allowed, new ProbeScope(null, "All branches", allIds));
            }
            var name = await _db.Locations.AsNoTracking().Where(l => l.LocationId == locationId).Select(l => l.LocationName).FirstOrDefaultAsync(ct);
            return name is null
                ? new(ProbeScopeOutcome.Forbidden, null)
                : new(ProbeScopeOutcome.Allowed, new ProbeScope(locationId, name, [locationId.Value]));
        }

        if (viewer.LocationIds.Length == 0) return new(ProbeScopeOutcome.Unassigned, null);
        var chosen = locationId ?? viewer.LocationIds[0];
        if (!viewer.LocationIds.Contains(chosen)) return new(ProbeScopeOutcome.Forbidden, null);
        var branch = await _db.Locations.AsNoTracking().Where(l => l.LocationId == chosen).Select(l => l.LocationName).FirstOrDefaultAsync(ct);
        return branch is null
            ? new(ProbeScopeOutcome.Forbidden, null)
            : new(ProbeScopeOutcome.Allowed, new ProbeScope(chosen, branch, [chosen]));
    }

    public static bool ValidDays(int days) => ProbeRules.PeriodDays.Contains(days);

    public sealed record RunSummary(int Days, int? LocationId, bool EnoughData, int Insights, bool Worded);

    /// <summary>
    /// The 6:00 am run (Philippine time) for both periods, for every active branch and for all branches together.
    /// With too little data nothing is sent and the run says so. Rerunning the same day replaces that day's rows.
    /// </summary>
    public async Task<List<RunSummary>> RunAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        var branches = await _db.Locations.AsNoTracking().Where(l => l.IsActive)
            .OrderBy(l => l.LocationId).Select(l => new { l.LocationId, l.LocationName }).ToListAsync(ct);
        var scopes = branches.Select(b => new ProbeScope(b.LocationId, b.LocationName, [b.LocationId]))
            .Prepend(new ProbeScope(null, "All branches", branches.Select(b => b.LocationId).ToArray()))
            .ToList();
        var results = new List<RunSummary>();
        foreach (var days in ProbeRules.PeriodDays)
        foreach (var scope in scopes)
            results.Add(await RunScopeAsync(scope, days, nowUtc, ct));
        return results;
    }

    public async Task<RunSummary> RunScopeAsync(ProbeScope scope, int days, DateTime nowUtc, CancellationToken ct = default)
    {
        var facts = await _facts.LoadAsync(scope, days, nowUtc, ct);
        var insights = ProbeRules.BuildInsights(facts, _minOrders);
        var stats = ProbeRules.BuildStats(facts);
        var enough = ProbeRules.EnoughData(facts, _minOrders);
        string? summary = null, model = null, sent = null;

        if (enough)
        {
            sent = PromptFor(facts, insights);
            var reply = await _model.AskAsync(System, sent, 2500, TimeSpan.FromSeconds(45), ct);
            if (reply is not null && TryParseWords(reply.Json, out var words))
            {
                model = reply.Model;
                var checkedWords = CheckedWords(facts, insights, words);
                summary = checkedWords.Summary;
                foreach (var insight in insights) insight.Ai = checkedWords.Notes.GetValueOrDefault(insight.Key);
            }
        }

        var span = ProbeFactsLoader.PeriodSpan(days, nowUtc);
        var runDay = ProbeFactsLoader.ManilaDay(nowUtc);
        var row = await _db.ProbeInsightRuns.FirstOrDefaultAsync(r => r.RunDay == runDay && r.PeriodDays == days && r.ScopeLocationId == scope.StoredId, ct);
        if (row is null)
        {
            row = new ProbeInsightRun { RunDay = runDay, PeriodDays = days, ScopeLocationId = scope.StoredId };
            _db.ProbeInsightRuns.Add(row);
        }
        row.PeriodStart = span.Start;
        row.PeriodEnd = span.End;
        row.EnoughData = enough;
        row.Orders = facts.Orders;
        row.Figures = JsonSerializer.Serialize(stats, Json);
        row.Insights = JsonSerializer.Serialize(insights, Json);
        row.Summary = summary;
        row.SummaryConfidence = summary is null ? null : facts.Orders >= 100 ? "high" : facts.Orders >= 60 ? "medium" : "low";
        row.Model = model;
        row.SentText = sent;
        row.SystemPrompt = model is null ? null : System;
        row.CreatedAt = nowUtc;
        await _db.SaveChangesAsync(ct);

        return new RunSummary(days, scope.LocationId, enough, insights.Count, model is not null);
    }

    private static string PeriodLine(int days) => $"Period: the last {days} days, compared with the previous {days} days.";

    private static string InsightText(ProbeInsight i) => $"{i.Headline}. Based on: {i.BasedOn}. {string.Join(" ", i.Steps)} Next step idea: {i.NextStep}";

    private static string NumbersText(IReadOnlyDictionary<string, int> numbers) => string.Join(", ", numbers.Select(kv => $"{kv.Key}={kv.Value}"));

    /// <summary>The figures the summary may quote, by name.</summary>
    private static Dictionary<string, int> HeadlineNumbers(ProbeFacts facts) => new()
    {
        ["days"] = facts.Days,
        ["completedSales"] = facts.Orders,
        ["previousCompletedSales"] = facts.PreviousOrders,
        ["salesPesos"] = (int)Math.Round(facts.Sales, MidpointRounding.AwayFromZero),
        ["previousSalesPesos"] = (int)Math.Round(facts.PreviousSales, MidpointRounding.AwayFromZero),
        ["refundRequests"] = facts.Refunds.Requests,
        ["unpaidOrders"] = facts.Unpaid.Orders,
    };

    /// <summary>
    /// The only thing sent to a model: the period, the branch name, aggregate figures, and each card's own text and
    /// numbers. Never a customer, cashier, Senior/PWD detail, GCash reference or order number; masked again anyway.
    /// </summary>
    public static string PromptFor(ProbeFacts facts, IReadOnlyList<ProbeInsight> insights)
    {
        var lines = new List<string>
        {
            PeriodLine(facts.Days),
            $"Scope: {facts.Scope.Name}.",
            $"Figures: {NumbersText(HeadlineNumbers(facts))}",
        };
        lines.AddRange(insights.Select((i, index) => ProbeText.Mask(
            $"Insight {index + 1} ({i.Category}, {i.Priority} priority, {i.Confidence} confidence): {InsightText(i)} Numbers: {NumbersText(i.Numbers)}")));
        return string.Join("\n", lines);
    }

    public sealed record Words(string? Summary, List<(int N, string Note)> Notes);

    public static bool TryParseWords(string json, out Words words)
    {
        words = new Words(null, []);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var summary = root.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()?.Trim() : null;
            if (summary is { Length: > 420 }) summary = null;
            var notes = new List<(int, string)>();
            if (root.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.Array)
                foreach (var item in n.EnumerateArray().Take(30))
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (!item.TryGetProperty("n", out var num) || num.ValueKind != JsonValueKind.Number || !num.TryGetInt32(out var index)) continue;
                    if (!item.TryGetProperty("note", out var note) || note.ValueKind != JsonValueKind.String) continue;
                    var text = note.GetString()?.Trim();
                    if (string.IsNullOrEmpty(text) || text.Length > 260) continue;
                    notes.Add((index, text));
                }
            words = new Words(string.IsNullOrEmpty(summary) ? null : summary, notes);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Keeps only sentences that quote nothing the facts do not hold. A dropped note leaves the card with the rule's next step.</summary>
    public static (string? Summary, Dictionary<string, string> Notes) CheckedWords(ProbeFacts facts, IReadOnlyList<ProbeInsight> insights, Words words)
    {
        var allFacts = $"{PeriodLine(facts.Days)} {string.Join(" ", insights.Select(InsightText))}";
        var summary = words.Summary is { } s && ProbeText.QuotesOnlyFacts(s, allFacts, HeadlineNumbers(facts)) ? s : null;
        var notes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (n, note) in words.Notes)
        {
            if (n < 1 || n > insights.Count) continue;
            var insight = insights[n - 1];
            if (notes.ContainsKey(insight.Key)) continue;
            if (ProbeText.QuotesOnlyFacts(note, $"{PeriodLine(facts.Days)} {InsightText(insight)}", insight.Numbers)) notes[insight.Key] = note;
        }
        return (summary, notes);
    }

    private async Task<ProbeInsightRun?> LatestRowAsync(ProbeScope scope, int days, CancellationToken ct) =>
        await _db.ProbeInsightRuns.AsNoTracking()
            .Where(r => r.PeriodDays == days && r.ScopeLocationId == scope.StoredId)
            .OrderByDescending(r => r.RunDay)
            .FirstOrDefaultAsync(ct);

    /// <summary>The newest stored run for the scope and period as it was stored (no dismissals applied), or null. Copilot's snapshot reads it.</summary>
    public async Task<ProbeRunDto?> StoredRunAsync(ProbeScope scope, int days, CancellationToken ct = default) =>
        await LatestRowAsync(scope, days, ct) is { } row ? ToDto(row) : null;

    private static ProbeRunDto ToDto(ProbeInsightRun row) => new()
    {
        Id = row.Id,
        Days = row.PeriodDays,
        CreatedAt = DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc),
        PeriodStart = DateTime.SpecifyKind(row.PeriodStart, DateTimeKind.Utc),
        PeriodEnd = DateTime.SpecifyKind(row.PeriodEnd, DateTimeKind.Utc),
        EnoughData = row.EnoughData,
        Orders = row.Orders,
        // Runs stored before product names were cleaned up still hold "CODE|Packaging|Size"; tidy them on the way out.
        Stats = JsonSerializer.Deserialize<ProbeStats>(ProbeText.TidyStoredNames(row.Figures), Json) ?? new ProbeStats(),
        Insights = JsonSerializer.Deserialize<List<ProbeInsight>>(ProbeText.TidyStoredNames(row.Insights), Json) ?? [],
        Summary = row.Summary,
        SummaryConfidence = row.SummaryConfidence,
    };

    private static Dictionary<string, int> Numbers(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, int>>(json, Json) ?? new Dictionary<string, int>();

    /// <summary>The newest stored run for this scope and period, minus this person's dismissed cards. Never computes and never asks a model.</summary>
    public async Task<ProbeInsightsDto> LatestAsync(ProbeViewer viewer, ProbeScope scope, int days, CancellationToken ct = default)
    {
        var row = await LatestRowAsync(scope, days, ct);
        if (row is null) return new ProbeInsightsDto { LocationId = scope.LocationId, ScopeName = scope.Name, Days = days, MinOrders = _minOrders };

        var run = ToDto(row);
        var dismissed = (await _db.ProbeInsightDismissals.AsNoTracking().Where(d => d.StaffId == viewer.StaffId).ToListAsync(ct))
            .ToDictionary(d => d.InsightKey, d => Numbers(d.Numbers), StringComparer.Ordinal);
        var answers = await _db.ProbeInsightFeedback.AsNoTracking()
            .Where(f => f.StaffId == viewer.StaffId && f.RunId == row.Id)
            .ToDictionaryAsync(f => f.InsightKey, f => f.Helpful, ct);

        var visible = run.Insights
            .Where(i => !dismissed.TryGetValue(i.Key, out var seen) || ProbeRules.Worsened(i.Numbers, seen))
            .ToList();
        return new ProbeInsightsDto
        {
            LocationId = scope.LocationId,
            ScopeName = scope.Name,
            Days = days,
            MinOrders = _minOrders,
            Run = new ProbeRunDto
            {
                Id = run.Id, Days = run.Days, CreatedAt = run.CreatedAt, PeriodStart = run.PeriodStart, PeriodEnd = run.PeriodEnd,
                EnoughData = run.EnoughData, Orders = run.Orders, Stats = run.Stats, Insights = visible,
                Summary = run.Summary, SummaryConfidence = run.SummaryConfidence,
            },
            Answers = answers,
        };
    }

    private async Task<(ProbeInsightRun? Row, ProbeInsight? Insight)> FindAsync(ProbeScope scope, int days, string key, CancellationToken ct)
    {
        var row = await LatestRowAsync(scope, days, ct);
        var insight = row is null ? null : ToDto(row).Insights.FirstOrDefault(i => i.Key == key);
        return (row, insight);
    }

    private const string Stale = "This insight has been updated. Reload the page to see the latest.";

    /// <summary>"Dismiss for me": hides the card for this person until its numbers get worse. Changes nothing in the shop.</summary>
    public async Task<ProbeResult> DismissAsync(ProbeViewer viewer, ProbeScope scope, int days, string key, DateTime nowUtc, CancellationToken ct = default)
    {
        var (_, insight) = await FindAsync(scope, days, key, ct);
        if (insight is null) return ProbeResult.Refused(Stale);

        var numbers = JsonSerializer.Serialize(insight.Numbers, Json);
        var existing = await _db.ProbeInsightDismissals.FirstOrDefaultAsync(d => d.StaffId == viewer.StaffId && d.InsightKey == key, ct);
        if (existing is null)
            _db.ProbeInsightDismissals.Add(new ProbeInsightDismissal { StaffId = viewer.StaffId, StaffName = viewer.Name, InsightKey = key, Numbers = numbers, DismissedAt = nowUtc });
        else
        {
            existing.StaffName = viewer.Name;
            existing.Numbers = numbers;
            existing.DismissedAt = nowUtc;
        }
        await _db.SaveChangesAsync(ct);

        await _audit.RecordAsync(new AuditEvent
        {
            Action = AuditActions.Created,
            Target = new AuditTarget("probe_insight", key, insight.Headline.Length > 120 ? insight.Headline[..120] : insight.Headline),
            Describe = actor => $"{actor} dismissed the Probe insight for themselves: {insight.Headline}",
            OccurredAt = nowUtc,
            OperationId = $"probe-insight:{viewer.StaffId}:{key}:dismissed:{nowUtc.Ticks}",
            Metadata = new Dictionary<string, object?> { ["operation"] = "probe_insight.dismissed", ["location_id"] = scope.LocationId },
        });
        return ProbeResult.Success;
    }

    /// <summary>"Was this useful?": one answer per person, card and run; answering again changes it.</summary>
    public async Task<ProbeResult> AnswerAsync(ProbeViewer viewer, ProbeScope scope, int days, string key, bool helpful, DateTime nowUtc, CancellationToken ct = default)
    {
        var (row, insight) = await FindAsync(scope, days, key, ct);
        if (row is null || insight is null) return ProbeResult.Refused(Stale);

        var existing = await _db.ProbeInsightFeedback.FirstOrDefaultAsync(f => f.StaffId == viewer.StaffId && f.RunId == row.Id && f.InsightKey == key, ct);
        if (existing is null)
            _db.ProbeInsightFeedback.Add(new ProbeInsightFeedback { StaffId = viewer.StaffId, StaffName = viewer.Name, RunId = row.Id, InsightKey = key, Helpful = helpful, AnsweredAt = nowUtc });
        else
        {
            existing.StaffName = viewer.Name;
            existing.Helpful = helpful;
            existing.AnsweredAt = nowUtc;
        }
        await _db.SaveChangesAsync(ct);
        return ProbeResult.Success;
    }

    /// <summary>
    /// The records behind a card, read now so statuses are current. Shown only to the person on the page; none of it
    /// is ever sent to a model. Records that are gone are left out.
    /// </summary>
    public async Task<(ProbeResult Result, List<ProbeEvidenceRecord> Records)> EvidenceAsync(ProbeScope scope, int days, string key, CancellationToken ct = default)
    {
        var (_, insight) = await FindAsync(scope, days, key, ct);
        if (insight is null) return (ProbeResult.Refused(Stale), []);
        return (ProbeResult.Success, await LoadRecordsAsync(_db, insight.Records, ct));
    }

    internal static async Task<List<ProbeEvidenceRecord>> LoadRecordsAsync(PosDbContext db, IReadOnlyList<ProbeRecordRef> refs, CancellationToken ct)
    {
        List<int> Ids(string type) => refs.Where(r => r.Type == type).Select(r => r.Id).ToList();
        var orderIds = Ids("order");
        var refundIds = Ids("refund");
        var adjustmentIds = Ids("adjustment");

        var orders = await db.Orders.AsNoTracking().Where(o => orderIds.Contains(o.OrderId))
            .Select(o => new { o.OrderId, o.OrderNumber, Branch = o.Location != null ? o.Location.LocationName : null, o.OrderStatus, o.TotalAmount, o.SubmittedBy, o.CreatedAt })
            .ToListAsync(ct);
        var cashierIds = orders.Where(o => o.SubmittedBy.HasValue).Select(o => o.SubmittedBy!.Value).Distinct().ToList();
        var cashiers = await db.PosStaffUsers.AsNoTracking().Where(s => cashierIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, s => s.DisplayName ?? s.Username, ct);

        var refunds = await db.RefundRequests.AsNoTracking().Where(r => refundIds.Contains(r.RefundRequestId))
            .Select(r => new
            {
                r.RefundRequestId, r.OrderId, r.QuantityToReturn, r.Status, r.RefundAmount, r.Reason, r.CreatedAt,
                OrderNumber = db.Orders.Where(o => o.OrderId == r.OrderId).Select(o => o.OrderNumber).FirstOrDefault(),
                ProductName = r.Variation != null ? r.Variation.Product.ProductName : null,
                VariationName = r.Variation != null ? r.Variation.VariationName : null,
            })
            .ToListAsync(ct);

        var adjustments = await db.StockAdjustments.AsNoTracking().Where(a => adjustmentIds.Contains(a.AdjustmentId))
            .Select(a => new
            {
                a.AdjustmentId, a.Quantity, a.LossReason, a.AdjustmentType, a.Status, a.CreatedAt,
                ProductName = a.Variation != null ? a.Variation.Product.ProductName : null,
                VariationName = a.Variation != null ? a.Variation.VariationName : null,
                Branch = a.Location != null ? a.Location.LocationName : null,
            })
            .ToListAsync(ct);

        static string Join(params string?[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        var byKey = new Dictionary<string, ProbeEvidenceRecord>(StringComparer.Ordinal);
        foreach (var o in orders)
            byKey[$"order:{o.OrderId}"] = new ProbeEvidenceRecord("order", o.OrderId, $"Order {o.OrderNumber}",
                Join(o.Branch, o.SubmittedBy is { } c && cashiers.TryGetValue(c, out var cashier) ? $"Cashier: {cashier}" : null, ProbeRules.Peso(o.TotalAmount)),
                o.OrderStatus, $"/order-management?orderId={o.OrderId}", o.CreatedAt);
        foreach (var r in refunds)
            byKey[$"refund:{r.RefundRequestId}"] = new ProbeEvidenceRecord("refund", r.RefundRequestId, $"Return #{r.RefundRequestId}",
                Join(r.OrderNumber is null ? null : $"Order {r.OrderNumber}", r.ProductName is null ? null : ProbeText.ProductName(r.ProductName, r.VariationName),
                    $"{r.QuantityToReturn} returned", r.Reason),
                r.Status, $"/order-management?orderId={r.OrderId}", r.CreatedAt);
        foreach (var a in adjustments)
            byKey[$"adjustment:{a.AdjustmentId}"] = new ProbeEvidenceRecord("adjustment", a.AdjustmentId, $"Stock loss #{a.AdjustmentId}",
                Join(a.Branch, a.ProductName is null ? null : ProbeText.ProductName(a.ProductName, a.VariationName),
                    $"{Math.Abs(a.Quantity)} {(Math.Abs(a.Quantity) == 1 ? "unit" : "units")}", a.LossReason ?? a.AdjustmentType),
                a.Status, "/stock-management?tab=losses", a.CreatedAt);

        return refs.Select(r => byKey.GetValueOrDefault($"{r.Type}:{r.Id}")).OfType<ProbeEvidenceRecord>().ToList();
    }
}
