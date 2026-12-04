using System.Text.Json;
using Applications.Services;
using Applications.StaffAlerts;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Applications.Probe;

public sealed record ProbeLink(string Label, string Href);

/// <summary>One Unusual activity card. Worked out from current records on every request; no model decides it.</summary>
public sealed class ProbeUnusualCard
{
    public string Key { get; init; } = string.Empty;
    /// <summary>The rule in plain words, with no names: the only text a model ever sees, with the numbers.</summary>
    public string Rule { get; init; } = string.Empty;
    public string Headline { get; init; } = string.Empty;
    public int LocationId { get; init; }
    public string Branch { get; init; } = string.Empty;
    public Dictionary<string, int> Numbers { get; init; } = new();
    public List<ProbeLink> Links { get; init; } = [];
    public string? Why { get; set; }
    public string? WhatToDo { get; set; }
    /// <summary>The largest ratio of a number to its rule's limit; higher is more urgent.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public double Urgency { get; init; }
}

public sealed class ProbeUnusualActivityDto
{
    public List<ProbeUnusualCard> Cards { get; init; } = [];
    /// <summary>Parts that could not be read, reported rather than claimed clear.</summary>
    public List<string> Unavailable { get; init; } = [];
}

public sealed record ProbeExplanation(string? Why, string? WhatToDo);

/// <summary>Probe's Unusual activity (issue #39), ported from CREOMS features/dashboard/unusual-activity.ts with POS rules.</summary>
public sealed class ProbeUnusualActivityService
{
    public const int CardLimit = 5;
    public const int WindowDays = 7;
    public const int RefundSpikeCount = 3;
    public const int WaitingCount = 5;
    public const int WaitingHours = 24;
    public const int VoidCount = 3;
    public const int LossCount = 3;

    public const string System =
        "You help store Managers read an Unusual activity alert. Using only the rule and numbers given, reply with a JSON object: " +
        "\"why\": one sentence (at most 250 characters) on why this is unusual, and \"whatToDo\": one sentence (at most 250 characters) " +
        "suggesting a next step for the team. Quote only numbers that appear in the alert. Never include links, names, " +
        "promises of refunds, or anything about a customer. This is internal assistance and changes nothing.";

    private static readonly string[] LossTypes = [InventoryService.StockLossType, "Damage", "Loss"];

    private readonly PosDbContext _db;
    private readonly IProbeLanguageModel _model;

    public ProbeUnusualActivityService(PosDbContext db, IProbeLanguageModel model)
    {
        _db = db;
        _model = model;
    }

    /// <summary>Every card that fires now in the scope, before dismissals, most urgent first.</summary>
    public async Task<List<ProbeUnusualCard>> ComputeAsync(ProbeScope scope, DateTime nowUtc, CancellationToken ct = default)
    {
        var ids = scope.LocationIds;
        var all = scope.IsAll;
        var since = nowUtc.AddDays(-WindowDays);
        var branches = await _db.Locations.AsNoTracking().ToDictionaryAsync(l => l.LocationId, l => l.LocationName, ct);
        string Branch(int id) => branches.GetValueOrDefault(id, $"Branch {id}");
        string At(int id) => all ? $" at {Branch(id)}" : string.Empty;
        var names = await _db.ProductVariations.AsNoTracking()
            .Select(v => new { v.VariationId, v.Product.ProductName, v.VariationName })
            .ToDictionaryAsync(v => v.VariationId, v => ProbeText.ProductName(v.ProductName, v.VariationName), ct);
        string Product(int id) => names.GetValueOrDefault(id, $"Variation {id}");
        var cards = new List<ProbeUnusualCard>();

        // Refunds for one product: at least 3 separate requests in the last 7 days.
        var refunds = await _db.RefundRequests.AsNoTracking()
            .Where(r => (all || ids.Contains(r.LocationId)) && (r.Status == "Pending" || r.Status == "Approved") && r.CreatedAt > since && r.CreatedAt <= nowUtc)
            .Select(r => new { r.RefundRequestId, r.OrderId, r.LocationId, r.VariationId, r.CreatedAt })
            .ToListAsync(ct);
        foreach (var g in refunds.GroupBy(r => (r.LocationId, r.VariationId)))
        {
            var count = g.Select(r => r.RefundRequestId).Distinct().Count();
            if (count < RefundSpikeCount) continue;
            cards.Add(new ProbeUnusualCard
            {
                Key = $"refunds:{g.Key.LocationId}:{g.Key.VariationId}",
                Rule = $"At least {RefundSpikeCount} refund requests for one product at one branch in the last {WindowDays} days.",
                Headline = $"{count} returns for {Product(g.Key.VariationId)} in the last {WindowDays} days{At(g.Key.LocationId)}",
                LocationId = g.Key.LocationId,
                Branch = Branch(g.Key.LocationId),
                Numbers = new() { ["count"] = count, ["days"] = WindowDays },
                Links = g.OrderByDescending(r => r.CreatedAt).Select(r => new ProbeLink($"Return #{r.RefundRequestId}", $"/order-management?orderId={r.OrderId}")).ToList(),
                Urgency = (double)count / RefundSpikeCount,
            });
        }

        // Requests waiting for a Manager: more than 5, or the oldest waiting a day or more.
        var waiting = await _db.Orders.AsNoTracking()
            .Where(o => o.LocationId.HasValue && (all || ids.Contains(o.LocationId.Value)) &&
                        (o.OrderStatus == "Refund Requested" || o.OrderStatus == "Void Requested"))
            .Select(o => new
            {
                o.OrderId, o.OrderNumber, LocationId = o.LocationId!.Value, o.OrderStatus,
                Since = o.StatusHistory.Where(h => h.NewStatus == o.OrderStatus).Max(h => (DateTime?)h.CreatedAt) ?? o.UpdatedAt,
            })
            .ToListAsync(ct);
        foreach (var g in waiting.GroupBy(o => o.LocationId))
        {
            var count = g.Count();
            var hours = (int)Math.Floor(g.Max(o => (nowUtc - o.Since).TotalHours));
            if (count <= WaitingCount && hours < WaitingHours) continue;
            cards.Add(new ProbeUnusualCard
            {
                Key = $"waiting:{g.Key}",
                Rule = $"More than {WaitingCount} refund or void requests waiting for a Manager at one branch, or the oldest waiting {WaitingHours} hours or more.",
                Headline = count > WaitingCount
                    ? $"{count} refund or void requests are waiting for a Manager{At(g.Key)}"
                    : $"A refund or void request has waited {hours} hours for a Manager{At(g.Key)}",
                LocationId = g.Key,
                Branch = Branch(g.Key),
                Numbers = new() { ["count"] = count, ["hours"] = Math.Max(0, hours) },
                Links = g.OrderBy(o => o.Since).Select(o => new ProbeLink($"Order {o.OrderNumber}", $"/order-management?orderId={o.OrderId}")).ToList(),
                Urgency = Math.Max((double)count / (WaitingCount + 1), (double)hours / WaitingHours),
            });
        }

        // Voids by one cashier: 3 or more void requests in the last 7 days.
        var voids = await _db.StaffAlerts.AsNoTracking()
            .Where(a => a.Kind == StaffAlertKinds.VoidRequested && a.CreatedAt > since && a.CreatedAt <= nowUtc &&
                        a.LocationId.HasValue && (all || ids.Contains(a.LocationId.Value)) && a.RequesterPortalUserId != null)
            .Select(a => new { LocationId = a.LocationId!.Value, Requester = a.RequesterPortalUserId!, a.OrderId, a.CreatedAt })
            .ToListAsync(ct);
        var voidGroups = voids.GroupBy(v => (v.LocationId, v.Requester)).Where(g => g.Select(v => v.OrderId).Distinct().Count() >= VoidCount).ToList();
        if (voidGroups.Count > 0)
        {
            var requesters = voidGroups.Select(g => g.Key.Requester).Distinct().ToList();
            var staff = await _db.PosStaffUsers.AsNoTracking().Where(s => requesters.Contains(s.AuthUserId))
                .ToDictionaryAsync(s => s.AuthUserId, s => s.DisplayName ?? s.Username, ct);
            var orderIds = voidGroups.SelectMany(g => g.Select(v => v.OrderId)).OfType<int>().Distinct().ToList();
            var numbers = await _db.Orders.AsNoTracking().Where(o => orderIds.Contains(o.OrderId)).ToDictionaryAsync(o => o.OrderId, o => o.OrderNumber, ct);
            foreach (var g in voidGroups)
            {
                var count = g.Select(v => v.OrderId).Distinct().Count();
                cards.Add(new ProbeUnusualCard
                {
                    Key = $"voids:{g.Key.LocationId}:{g.Key.Requester}",
                    Rule = $"One cashier filed at least {VoidCount} void requests at one branch in the last {WindowDays} days.",
                    Headline = $"{staff.GetValueOrDefault(g.Key.Requester, "One cashier")} filed {count} void requests in the last {WindowDays} days{At(g.Key.LocationId)}",
                    LocationId = g.Key.LocationId,
                    Branch = Branch(g.Key.LocationId),
                    Numbers = new() { ["count"] = count, ["days"] = WindowDays },
                    Links = g.Where(v => v.OrderId.HasValue).OrderByDescending(v => v.CreatedAt).Select(v => v.OrderId!.Value).Distinct()
                        .Select(id => new ProbeLink($"Order {numbers.GetValueOrDefault(id, $"#{id}")}", $"/order-management?orderId={id}")).ToList(),
                    Urgency = (double)count / VoidCount,
                });
            }
        }

        // Stock losses for one product: 3 or more loss or damage records in the last 7 days.
        var losses = await _db.StockAdjustments.AsNoTracking()
            .Where(a => (all || ids.Contains(a.LocationId)) && LossTypes.Contains(a.AdjustmentType) && a.Status != "Rejected" &&
                        a.CreatedAt > since && a.CreatedAt <= nowUtc)
            .Select(a => new { a.AdjustmentId, a.LocationId, a.VariationId, a.CreatedAt })
            .ToListAsync(ct);
        foreach (var g in losses.GroupBy(a => (a.LocationId, a.VariationId)))
        {
            var count = g.Count();
            if (count < LossCount) continue;
            cards.Add(new ProbeUnusualCard
            {
                Key = $"losses:{g.Key.LocationId}:{g.Key.VariationId}",
                Rule = $"At least {LossCount} stock loss or damage records for one product at one branch in the last {WindowDays} days.",
                Headline = $"{count} stock losses for {Product(g.Key.VariationId)} in the last {WindowDays} days{At(g.Key.LocationId)}",
                LocationId = g.Key.LocationId,
                Branch = Branch(g.Key.LocationId),
                Numbers = new() { ["count"] = count, ["days"] = WindowDays },
                Links = g.OrderByDescending(a => a.CreatedAt).Select(a => new ProbeLink($"Stock loss #{a.AdjustmentId}", "/stock-management?tab=losses")).ToList(),
                Urgency = (double)count / LossCount,
            });
        }

        return cards.OrderByDescending(c => c.Urgency).ThenBy(c => c.Key, StringComparer.Ordinal).ToList();
    }

    private static Dictionary<string, int> Numbers(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, int>>(json, ProbeInsightService.Json) ?? new Dictionary<string, int>();

    /// <summary>The top five cards this person has not dismissed (or that got worse since), with any kept explanation.</summary>
    public async Task<ProbeUnusualActivityDto> LoadAsync(ProbeViewer viewer, ProbeScope scope, DateTime nowUtc, CancellationToken ct = default)
    {
        List<ProbeUnusualCard> cards;
        try
        {
            cards = await ComputeAsync(scope, nowUtc, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new ProbeUnusualActivityDto { Unavailable = ["Unusual activity"] };
        }

        var dismissed = (await _db.ProbeUnusualDismissals.AsNoTracking().Where(d => d.StaffId == viewer.StaffId).ToListAsync(ct))
            .ToDictionary(d => d.AlertKey, d => Numbers(d.Numbers), StringComparer.Ordinal);
        var visible = cards
            .Where(c => !dismissed.TryGetValue(c.Key, out var seen) || ProbeRules.Worsened(c.Numbers, seen))
            .Take(CardLimit)
            .ToList();

        var keys = visible.Select(c => c.Key).ToList();
        var kept = await _db.ProbeUnusualExplanations.AsNoTracking().Where(e => keys.Contains(e.AlertKey)).ToDictionaryAsync(e => e.AlertKey, ct);
        foreach (var card in visible)
            if (kept.TryGetValue(card.Key, out var e))
            {
                card.Why = e.Why;
                card.WhatToDo = e.WhatToDo;
            }
        return new ProbeUnusualActivityDto { Cards = visible };
    }

    private const string Changed = "This alert has changed. Reload to see the latest numbers before dismissing it.";

    /// <summary>
    /// Dismisses a card for this person only. The rule is checked again and a changed snapshot refused. The highest
    /// dismissed value of each number is kept, so a later request can never lower it.
    /// </summary>
    public async Task<ProbeResult> DismissAsync(ProbeViewer viewer, ProbeScope scope, string key, IReadOnlyDictionary<string, int> numbers, DateTime nowUtc, CancellationToken ct = default)
    {
        var card = (await ComputeAsync(scope, nowUtc, ct)).FirstOrDefault(c => c.Key == key);
        if (card is null) return ProbeResult.Refused("This alert no longer applies. Reload to see the latest.");
        if (card.Numbers.Count != numbers.Count || card.Numbers.Any(kv => !numbers.TryGetValue(kv.Key, out var v) || v != kv.Value))
            return ProbeResult.Refused(Changed);

        var existing = await _db.ProbeUnusualDismissals.FirstOrDefaultAsync(d => d.StaffId == viewer.StaffId && d.AlertKey == key, ct);
        var highest = new Dictionary<string, int>(card.Numbers);
        if (existing is not null)
            foreach (var (k, v) in Numbers(existing.Numbers))
                highest[k] = Math.Max(highest.GetValueOrDefault(k, v), v);
        var json = JsonSerializer.Serialize(highest, ProbeInsightService.Json);
        if (existing is null)
            _db.ProbeUnusualDismissals.Add(new ProbeUnusualDismissal { StaffId = viewer.StaffId, AlertKey = key, Numbers = json, DismissedAt = nowUtc });
        else
        {
            existing.Numbers = json;
            existing.DismissedAt = nowUtc;
        }
        await _db.SaveChangesAsync(ct);
        return ProbeResult.Success;
    }

    /// <summary>The only text sent: the rule and the alert's own numbers. No names, links, orders or customers.</summary>
    public static string AlertText(ProbeUnusualCard card) =>
        $"Rule: {ProbeText.Mask(card.Rule)}\nNumbers: {string.Join(", ", card.Numbers.Select(kv => $"{kv.Key}={kv.Value}"))}";

    /// <summary>
    /// The "Why" and "What to do" for one card. Kept per alert and written again only when a number is larger than the
    /// kept one. The server works the card out again and never trusts numbers from the browser. The Owner never causes a call.
    /// </summary>
    public async Task<(ProbeResult Result, ProbeExplanation? Explanation)> ExplainAsync(ProbeViewer viewer, ProbeScope scope, string key, DateTime nowUtc, CancellationToken ct = default)
    {
        var card = (await ComputeAsync(scope, nowUtc, ct)).FirstOrDefault(c => c.Key == key);
        if (card is null) return (ProbeResult.Refused("This alert no longer applies. Reload to see the latest."), null);

        var kept = await _db.ProbeUnusualExplanations.FirstOrDefaultAsync(e => e.AlertKey == key, ct);
        if (kept is not null && !ProbeRules.Worsened(card.Numbers, Numbers(kept.Numbers)))
            return (ProbeResult.Success, new ProbeExplanation(kept.Why, kept.WhatToDo));
        if (!ProbeAccess.MayAskModel(viewer.Role))
            return (ProbeResult.Success, kept is null ? null : new ProbeExplanation(kept.Why, kept.WhatToDo));

        var sent = AlertText(card);
        var reply = await _model.AskAsync(System, sent, 300, TimeSpan.FromSeconds(20), ct);
        if (reply is null || !TryParse(reply.Json, out var why, out var whatToDo))
            return (ProbeResult.Success, kept is null ? null : new ProbeExplanation(kept.Why, kept.WhatToDo));

        why = why is not null && ProbeText.QuotesOnlyFacts(why, card.Rule, card.Numbers) ? why : null;
        whatToDo = whatToDo is not null && ProbeText.QuotesOnlyFacts(whatToDo, card.Rule, card.Numbers) ? whatToDo : null;
        if (why is null && whatToDo is null)
            return (ProbeResult.Success, kept is null ? null : new ProbeExplanation(kept.Why, kept.WhatToDo));

        var numbers = JsonSerializer.Serialize(card.Numbers, ProbeInsightService.Json);
        if (kept is null)
            _db.ProbeUnusualExplanations.Add(new ProbeUnusualExplanation
            {
                AlertKey = key, Numbers = numbers, Why = why, WhatToDo = whatToDo, Model = reply.Model, SentText = sent, SystemPrompt = System, CreatedAt = nowUtc,
            });
        else
        {
            kept.Numbers = numbers;
            kept.Why = why;
            kept.WhatToDo = whatToDo;
            kept.Model = reply.Model;
            kept.SentText = sent;
            kept.SystemPrompt = System;
            kept.CreatedAt = nowUtc;
        }
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Another viewer kept one at the same moment; theirs stands.
        }
        return (ProbeResult.Success, new ProbeExplanation(why, whatToDo));
    }

    private static bool TryParse(string json, out string? why, out string? whatToDo)
    {
        why = whatToDo = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            why = Read(doc.RootElement, "why");
            whatToDo = Read(doc.RootElement, "whatToDo");
            return true;
        }
        catch (JsonException)
        {
            return false;
        }

        static string? Read(JsonElement root, string name) =>
            root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()?.Trim() is { Length: > 0 and <= 250 } s ? s : null;
    }
}
