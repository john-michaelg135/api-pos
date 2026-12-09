using System.Globalization;
using System.Text;
using System.Text.Json;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Applications.Probe;

/// <summary>What code read for one item at one branch: the facts the AI predicts from and the checks it must pass.</summary>
public sealed record ProbeRestockFact(
    int LocationId, string Branch, int VariationId, string Name, int[] Daily, int Available, int OpenRequested, decimal Pace,
    int PaceDays = ProbeRestockForecast.PaceDays)
{
    /// <summary>The plain pace over the forecast horizon: the fallback, and the anchor of the sanity check.</summary>
    public int PaceNext => (int)Math.Ceiling(Pace * ProbeRestockForecast.HorizonDays);

    /// <summary>Days the stock lasts at the plain pace; what picks the items sent to the AI.</summary>
    public decimal PaceDaysLeft => Pace > 0 ? Available / Pace : decimal.MaxValue;
}

/// <summary>One item on Copilot's restock list. Every number here is worked out or checked by code.</summary>
public sealed class ProbeRestockItem
{
    public int LocationId { get; init; }
    public string Branch { get; init; } = string.Empty;
    public int VariationId { get; init; }
    public string Name { get; init; } = string.Empty;
    public int Available { get; init; }
    public int OpenRequested { get; init; }
    /// <summary>Units a day at the plain pace, one decimal.</summary>
    public decimal Pace { get; init; }
    /// <summary>Units expected over the next 10 days: the checked AI forecast, or the plain pace.</summary>
    public int Predicted { get; init; }
    /// <summary>"ai" when the AI's forecast passed the checks, otherwise "pace".</summary>
    public string Source { get; init; } = ProbeRestockForecast.PaceSource;
    /// <summary>The AI's one-line reason, when it passed the number and link check.</summary>
    public string? Reason { get; init; }
    /// <summary>Why the average pace was used, for an item that isn't an AI forecast (issue #96): see <see cref="ProbeRestockForecast.NotSent"/>.</summary>
    public string? Fallback { get; init; }
    /// <summary>Units sold over the 28 days the AI reads (issue #96).</summary>
    public int SoldLast28Days { get; init; }
    /// <summary>The days the pace was taken over: the last 14, or all 28 for an item with no sale in the last 14.</summary>
    public int PaceDays { get; init; } = ProbeRestockForecast.PaceDays;
    public int DaysLeft { get; init; }
    public int Suggested { get; init; }
    /// <summary>high or watch.</summary>
    public string Priority { get; init; } = "watch";
    /// <summary>Opens Stock Management with the request form filled in. Only for a Manager or POS Manager.</summary>
    public string? Href { get; init; }
}

public sealed class ProbeRestockList
{
    /// <summary>The items shown, most urgent first (at most <see cref="ProbeRestockForecast.MaxItems"/>).</summary>
    public List<ProbeRestockItem> Items { get; init; } = [];
    /// <summary>Further items that need a request but aren't shown.</summary>
    public int More { get; init; }
    /// <summary>Items that will run short but are already covered by open stock requests.</summary>
    public int Covered { get; init; }
    public int? LocationId { get; init; }
    public string ScopeName { get; init; } = string.Empty;

    /// <summary>For review only (kept on the question's row, never sent to the browser).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ProbeRestockReview Review { get; init; } = new();
}

public sealed class ProbeRestockReview
{
    public string? Model { get; init; }
    public string? SentText { get; init; }
    public string? Answer { get; init; }
    /// <summary>Items the AI's forecast was kept for (location:variation).</summary>
    public List<string> Kept { get; init; } = [];
    /// <summary>Every listed item, including those past the first five.</summary>
    public List<ProbeRestockItem> All { get; init; } = [];
}

/// <summary>
/// Predictive restocking for Copilot (issue #46). The AI predicts each item's sales over the next 10 days from
/// 28 days of daily sales and the stock; code checks every prediction against the plain pace and falls back to it,
/// then works out the request. Nothing here sends a request: a Manager does that from Stock Management.
/// </summary>
public sealed class ProbeRestockForecast
{
    public const int HistoryDays = 28;
    public const int PaceDays = ProbeRules.StockLookbackDays;
    /// <summary>Days between sending a request and the stock arriving (IMS approves, then it is delivered and received).</summary>
    public const int LeadTimeDays = 3;
    /// <summary>Days of sales a delivery should last after it arrives.</summary>
    public const int CoverDays = 7;
    public const int HorizonDays = LeadTimeDays + CoverDays;
    public const int Candidates = 15;
    public const decimal MinShare = 0.5m;
    public const decimal MaxShare = 2.0m;
    public const int MaxItems = 5;
    public const int HighDays = ProbeRules.StockHighDays;
    public const int MaxRequest = 10_000;
    public const int ReasonMax = 160;

    public const string AiSource = "ai";
    public const string PaceSource = "pace";
    /// <summary>Why the average pace stands in: the item wasn't among those sent to the AI…</summary>
    public const string NotSent = "not-sent";
    /// <summary>…the AI gave no usable forecast for it (no answer, an unreadable one, or two for one item)…</summary>
    public const string NoAnswer = "no-answer";
    /// <summary>…or its forecast fell outside the accepted range.</summary>
    public const string OutOfRange = "out-of-range";

    public const string System =
        "You forecast demand for one branch of a small Philippine food shop. For each numbered item you get its units sold on each of " +
        "the last 28 days (oldest first; the last value is yesterday), the weekday the first of those days fell on, the stock on hand, " +
        "the stock already requested and its average pace over 10 days. Predict the total units it will sell over the next 10 days, " +
        "taking account of trends and weekday patterns. Reply with a JSON object: \"items\": an array with, for each item, \"n\": its number, " +
        "\"next10Days\": a whole number, and \"reason\": one sentence (at most 160 characters) on the pattern you saw. " +
        "Quote only numbers that appear in that item's facts. No links and no names of people. You only forecast; a person decides.";

    private static readonly string[] ClosedStatuses = ["Cancelled", "Voided"];
    private static readonly TimeSpan Manila = TimeSpan.FromHours(8);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly PosDbContext _db;
    private readonly IProbeLanguageModel _model;

    public ProbeRestockForecast(PosDbContext db, IProbeLanguageModel model)
    {
        _db = db;
        _model = model;
    }

    /// <summary>Reads the facts for every item stocked in the scope that sold in the last 28 days.</summary>
    public async Task<List<ProbeRestockFact>> LoadFactsAsync(ProbeScope scope, DateTime nowUtc, CancellationToken ct = default)
    {
        var ids = scope.LocationIds;
        var all = scope.IsAll;
        var historyStart = ProbeFactsLoader.PeriodSpan(HistoryDays, nowUtc).Start;
        var historyEnd = ProbeFactsLoader.PeriodSpan(HistoryDays, nowUtc).End;
        var paceSince = nowUtc.AddDays(-PaceDays);
        var from = paceSince < historyStart ? paceSince : historyStart;

        // Every sale that took stock, completed or not: the same pace as Probe's stock card, so the two agree.
        var sold = await _db.OrderItems.AsNoTracking()
            .Where(i => i.Order.CreatedAt >= from && i.Order.CreatedAt < nowUtc && !ClosedStatuses.Contains(i.Order.OrderStatus) &&
                        i.Order.LocationId.HasValue && (all || ids.Contains(i.Order.LocationId.Value)))
            .Select(i => new { LocationId = i.Order.LocationId!.Value, i.VariationId, i.Quantity, i.Order.CreatedAt })
            .ToListAsync(ct);
        if (sold.Count == 0) return [];
        var byItem = sold.GroupBy(s => (s.LocationId, s.VariationId)).ToDictionary(g => g.Key, g => g.ToList());

        var stock = await _db.Stocks.AsNoTracking()
            .Where(s => (all || ids.Contains(s.LocationId)) && s.Variation!.IsActive)
            .Select(s => new { s.LocationId, s.VariationId, s.Quantity })
            .ToListAsync(ct);

        var open = await _db.StockRequests.AsNoTracking()
            .Where(r => (all || ids.Contains(r.LocationId)) && StockRequestStatuses.Open.Contains(r.Status))
            .GroupBy(r => new { r.LocationId, r.VariationId })
            .Select(g => new { g.Key.LocationId, g.Key.VariationId, Quantity = g.Sum(r => r.ApprovedQuantity ?? r.Quantity) })
            .ToListAsync(ct);
        var openBy = open.ToDictionary(o => (o.LocationId, o.VariationId), o => o.Quantity);

        var names = await _db.ProductVariations.AsNoTracking()
            .Select(v => new { v.VariationId, v.VariationName, v.Product.ProductName })
            .ToDictionaryAsync(v => v.VariationId, v => ProbeText.ProductName(v.ProductName, v.VariationName), ct);
        var branches = await _db.Locations.AsNoTracking()
            .Where(l => all || ids.Contains(l.LocationId))
            .ToDictionaryAsync(l => l.LocationId, l => l.LocationName, ct);

        var facts = new List<ProbeRestockFact>();
        foreach (var s in stock)
        {
            if (!byItem.TryGetValue((s.LocationId, s.VariationId), out var rows)) continue;
            var daily = new int[HistoryDays];
            foreach (var r in rows.Where(r => r.CreatedAt >= historyStart && r.CreatedAt < historyEnd))
            {
                var day = (int)Math.Floor((r.CreatedAt - historyStart).TotalDays);
                if (day is >= 0 and < HistoryDays) daily[day] += r.Quantity;
            }
            var recent = rows.Where(r => r.CreatedAt >= paceSince).Sum(r => r.Quantity);
            // A slow seller with nothing in the last 14 days still has a pace from the 28.
            var pace = recent > 0 ? (decimal)recent / PaceDays : (decimal)daily.Sum() / HistoryDays;
            if (pace <= 0) continue;
            facts.Add(new ProbeRestockFact(
                s.LocationId, branches.GetValueOrDefault(s.LocationId, $"Branch {s.LocationId}"), s.VariationId,
                names.GetValueOrDefault(s.VariationId, $"Variation {s.VariationId}"),
                daily, Math.Max(0, s.Quantity), openBy.GetValueOrDefault((s.LocationId, s.VariationId)), Math.Round(pace, 1),
                recent > 0 ? PaceDays : HistoryDays));
        }
        return facts;
    }

    /// <summary>The items sent to the AI: the soonest to run out at the plain pace.</summary>
    public static List<ProbeRestockFact> PickCandidates(IEnumerable<ProbeRestockFact> facts) =>
        facts.OrderBy(f => f.PaceDaysLeft).ThenByDescending(f => f.Pace).ThenBy(f => f.LocationId).ThenBy(f => f.VariationId)
            .Take(Candidates).ToList();

    private static string Weekday(DateTime startUtc) =>
        (startUtc + Manila).ToString("dddd", CultureInfo.InvariantCulture);

    /// <summary>One item's facts as the AI reads them; also what its reason is checked against.</summary>
    public static string FactLine(int n, ProbeRestockFact f, bool withBranch) =>
        $"{n}. {f.Name}{(withBranch ? $" at {f.Branch}" : "")}: daily [{string.Join(",", f.Daily)}]; on hand {f.Available}; " +
        $"already requested {f.OpenRequested}; average pace over 10 days {f.PaceNext}.";

    public static string PromptFor(IReadOnlyList<ProbeRestockFact> candidates, ProbeScope scope, DateTime nowUtc)
    {
        var start = ProbeFactsLoader.PeriodSpan(HistoryDays, nowUtc).Start;
        var text = new StringBuilder();
        text.AppendLine($"Branch: {scope.Name}. The 28 days start on a {Weekday(start)}.");
        for (var i = 0; i < candidates.Count; i++) text.AppendLine(FactLine(i + 1, candidates[i], scope.IsAll));
        return text.ToString();
    }

    public sealed record AiForecast(int N, int Next10Days, string? Reason);

    /// <summary>Reads the AI's JSON. Anything malformed is skipped, never guessed at.</summary>
    public static List<AiForecast> ParseForecast(string? json)
    {
        var result = new List<AiForecast>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return result;
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("n", out var n) || n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out var number)) continue;
                if (!item.TryGetProperty("next10Days", out var next) || next.ValueKind != JsonValueKind.Number || !next.TryGetDecimal(out var units)) continue;
                if (units != Math.Floor(units) || units < 0 || units > int.MaxValue) continue;
                var reason = item.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                result.Add(new AiForecast(number, (int)units, reason));
            }
        }
        catch (JsonException)
        {
            return [];
        }
        return result;
    }

    /// <summary>The lowest and highest 10-day forecast accepted for an item: 0.5× to 2× its plain pace.</summary>
    public static (int Low, int High) Accepted(ProbeRestockFact f) =>
        ((int)Math.Floor(f.PaceNext * MinShare), (int)Math.Ceiling(f.PaceNext * MaxShare));

    /// <summary>
    /// Checks the AI's forecasts and works out the list. A forecast is kept only for an item that was sent, answered
    /// once, with a whole number in the accepted range; a reason is kept only when it quotes no number or link that
    /// the item's facts don't hold. Everything else uses the plain pace.
    /// </summary>
    public static ProbeRestockList Build(
        IReadOnlyList<ProbeRestockFact> facts, IReadOnlyList<ProbeRestockFact> candidates, IReadOnlyList<AiForecast> forecasts,
        ProbeScope scope, bool withLinks, ProbeRestockReview? review = null)
    {
        var answered = forecasts.GroupBy(f => f.N).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
        var ai = new Dictionary<(int, int), (int Units, string? Reason)>();
        var fallback = new Dictionary<(int, int), string>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var fact = candidates[i];
            if (!answered.TryGetValue(i + 1, out var forecast))
            {
                fallback[(fact.LocationId, fact.VariationId)] = NoAnswer;
                continue;
            }
            var (low, high) = Accepted(fact);
            if (forecast.Next10Days < low || forecast.Next10Days > high)
            {
                fallback[(fact.LocationId, fact.VariationId)] = OutOfRange;
                continue;
            }
            var reason = CheckedReason(forecast.Reason, FactLine(i + 1, fact, scope.IsAll));
            ai[(fact.LocationId, fact.VariationId)] = (forecast.Next10Days, reason);
        }

        var listed = new List<ProbeRestockItem>();
        var covered = 0;
        foreach (var f in facts)
        {
            var fromAi = ai.TryGetValue((f.LocationId, f.VariationId), out var kept);
            var predicted = fromAi ? kept.Units : f.PaceNext;
            if (predicted <= 0) continue;
            var short1 = predicted - f.Available;
            if (short1 <= 0) continue;
            var suggested = Math.Min(MaxRequest, short1 - f.OpenRequested);
            if (suggested <= 0)
            {
                covered++;
                continue;
            }
            var daysLeft = (int)Math.Floor(f.Available / (predicted / (decimal)HorizonDays));
            listed.Add(new ProbeRestockItem
            {
                LocationId = f.LocationId,
                Branch = f.Branch,
                VariationId = f.VariationId,
                Name = f.Name,
                Available = f.Available,
                OpenRequested = f.OpenRequested,
                Pace = f.Pace,
                Predicted = predicted,
                Source = fromAi ? AiSource : PaceSource,
                Reason = fromAi ? kept.Reason : null,
                Fallback = fromAi ? null : fallback.GetValueOrDefault((f.LocationId, f.VariationId), NotSent),
                SoldLast28Days = f.Daily.Sum(),
                PaceDays = f.PaceDays,
                DaysLeft = daysLeft,
                Suggested = suggested,
                Priority = daysLeft <= HighDays ? "high" : "watch",
                Href = withLinks ? RequestHref(f.LocationId, f.VariationId, suggested) : null,
            });
        }

        var ordered = listed.OrderBy(i => i.DaysLeft).ThenByDescending(i => i.Predicted)
            .ThenBy(i => i.Name, StringComparer.Ordinal).ThenBy(i => i.LocationId).ToList();
        return new ProbeRestockList
        {
            Items = ordered.Take(MaxItems).ToList(),
            More = Math.Max(0, ordered.Count - MaxItems),
            Covered = covered,
            LocationId = scope.LocationId,
            ScopeName = scope.Name,
            Review = new ProbeRestockReview
            {
                Model = review?.Model,
                SentText = review?.SentText,
                Answer = review?.Answer,
                Kept = ai.Keys.Select(k => $"{k.Item1}:{k.Item2}").ToList(),
                All = ordered,
            },
        };
    }

    /// <summary>Stock Management on the item, at its branch, with the Request stock form filled in (never sent).</summary>
    public static string RequestHref(int locationId, int variationId, int quantity) =>
        $"/stock-management?tab=levels&locationId={locationId}&variationId={variationId}&request={quantity}";

    private static string? CheckedReason(string? reason, string facts)
    {
        var text = ProbeText.Mask((reason ?? string.Empty).Trim());
        if (text.Length == 0 || text.Length > ReasonMax + 40) return null;
        if (text.Length > ReasonMax) text = text[..ReasonMax].TrimEnd() + "…";
        return ProbeText.QuotesOnlyFacts(text, facts, new Dictionary<string, int>()) ? text : null;
    }

    /// <summary>
    /// The whole forecast: read the facts, ask the AI about the items running out soonest, check its answers, build
    /// the list. With no model, or a failed or unusable answer, every item uses the plain pace.
    /// </summary>
    public async Task<ProbeRestockList> ForecastAsync(ProbeScope scope, bool withLinks, DateTime nowUtc, CancellationToken ct = default)
    {
        var facts = await LoadFactsAsync(scope, nowUtc, ct);
        var candidates = PickCandidates(facts);
        if (candidates.Count == 0) return Build(facts, candidates, [], scope, withLinks);

        var prompt = ProbeText.Mask(PromptFor(candidates, scope, nowUtc));
        ProbeModelReply? reply = null;
        try
        {
            reply = await _model.AskAsync(System, prompt, 1200, TimeSpan.FromSeconds(30), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            reply = null; // the plain pace stands in
        }
        var forecasts = ParseForecast(reply?.Json);
        return Build(facts, candidates, forecasts, scope, withLinks,
            new ProbeRestockReview { Model = reply?.Model, SentText = prompt, Answer = reply?.Json });
    }

    /// <summary>
    /// What is kept on the question's row: the review data, every listed item, and which of them were shown as cards
    /// (<paramref name="shown"/> false when the list was worked out but not shown). A follow-up reads it back (issue #96).
    /// </summary>
    public static string ReviewJson(ProbeRestockList list, bool shown = true) => JsonSerializer.Serialize(new
    {
        model = list.Review.Model,
        sent = list.Review.SentText,
        answer = list.Review.Answer,
        kept = list.Review.Kept,
        items = list.Review.All,
        cards = shown,
        shown = shown ? list.Items.Select(Key).ToList() : [],
        more = shown ? list.More : 0,
        covered = list.Covered,
        scopeName = list.ScopeName,
    }, Json);

    /// <summary>An item's key on the list: location:variation.</summary>
    public static string Key(ProbeRestockItem item) => $"{item.LocationId}:{item.VariationId}";
}
