using System.Security.Cryptography;
using System.Text;
using Api.Contracts.SeniorPwd;
using Api.Middlewares;
using Applications.Audit;
using Applications.Interfaces;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Applications.SeniorPwd;

/// <summary>The rule could not be read, so checkout can't price the discount (never treated as the default).</summary>
public sealed class SeniorPwdRuleUnavailableException()
    : InvalidOperationException("The Senior/PWD discount rule could not be read. Remove the discount or try again.");

/// <summary>The total the cashier confirmed is no longer what the server charges.</summary>
public sealed class SeniorPwdQuoteChangedException(SeniorPwdQuoteDto quote)
    : InvalidOperationException($"The Senior/PWD discount changed. The new total is ₱{quote.Total:N2}. Confirm it with the customer before taking payment.")
{
    public SeniorPwdQuoteDto Quote { get; } = quote;
}

public sealed record SeniorPwdRuleSaveResult(SeniorPwdDiscountSettingsDto? Saved, string? Reason, int Status)
{
    public static SeniorPwdRuleSaveResult Ok(SeniorPwdDiscountSettingsDto saved) => new(saved, null, StatusCodes.Status200OK);
    public static SeniorPwdRuleSaveResult Fail(string reason, int status = StatusCodes.Status400BadRequest) => new(null, reason, status);
}

/// <summary>One priced cart line: shelf price, before any Senior/PWD discount.</summary>
public sealed record SeniorPwdLine(int VariationId, int Quantity, decimal UnitPrice);

/// <summary>
/// Issue #17: the Senior/PWD rule (a POS copy of CRMS's settings service) and the one pricing routine that
/// both the checkout preview and the saved sale use.
/// </summary>
public class SeniorPwdDiscountService
{
    private readonly PosDbContext _db;
    private readonly IHttpContextAccessor _http;
    private readonly IAuditLogService _audit;

    public SeniorPwdDiscountService(PosDbContext db, IHttpContextAccessor http, IAuditLogService audit)
    {
        _db = db;
        _http = http;
        _audit = audit;
    }

    // ── The rule ─────────────────────────────────────────────────────

    /// <summary>The saved rule, or null when there is no row (a read failure, never silently the default).</summary>
    public async Task<SeniorPwdDiscountSetting?> LoadAsync() =>
        await _db.SeniorPwdDiscountSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1);

    public static SeniorPwdDiscountRule RuleOf(SeniorPwdDiscountSetting s) =>
        new(s.DiscountKind, s.DiscountHundredths, s.LimitInCentavos, s.LimitPer);

    public static SeniorPwdDiscountSettingsDto ToDto(SeniorPwdDiscountSetting s) => new()
    {
        Kind = s.DiscountKind,
        Hundredths = s.DiscountHundredths,
        LimitInCentavos = s.LimitInCentavos,
        Per = s.LimitPer,
        Summary = RuleOf(s).Describe(),
        ChangedByName = s.ChangedByName,
        ChangedAt = s.ChangedAt,
    };

    /// <summary>The General Manager or a Manager granted Pricing (web-pos#164), checked here and not only on the page. Saved at once and audited with the old and new rule.</summary>
    public async Task<SeniorPwdRuleSaveResult> SaveAsync(SaveSeniorPwdDiscountDto input)
    {
        var user = _http.HttpContext?.GetCurrentUser();
        if (user is null) return SeniorPwdRuleSaveResult.Fail("A valid POS session is required.", StatusCodes.Status401Unauthorized);
        // web-pos#164: changed only on Manage → Settings → Pricing, by the General Manager, an Admin, or a Manager granted
        // Pricing. Every route that saves the rule comes through here, so the old Product Management address follows too.
        if (!await MayChangeRuleAsync(user))
            return SeniorPwdRuleSaveResult.Fail(
                "Only the General Manager, an Admin, or a Manager they allow on Settings → Pricing, can change the Senior/PWD discount.",
                StatusCodes.Status403Forbidden);

        var parsed = SeniorPwdDiscountRule.Parse(input.Kind, input.Amount, input.Limit, input.Per);
        if (!parsed.IsOk) return SeniorPwdRuleSaveResult.Fail(parsed.Reason!);
        var next = parsed.Rule!;

        var now = DateTime.UtcNow;
        var actorName = !string.IsNullOrWhiteSpace(user.DisplayName) ? user.DisplayName!.Trim() : user.Username;
        SeniorPwdDiscountRule? previous;
        SeniorPwdDiscountSetting row;

        await using (var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync() : null)
        {
            // Lock the one row so two managers saving at once are applied one after the other.
            row = (_db.Database.IsNpgsql()
                ? (await _db.SeniorPwdDiscountSettings
                    .FromSqlRaw("SELECT * FROM \"SeniorPwdDiscountSettings\" WHERE \"Id\" = 1 FOR UPDATE")
                    .ToListAsync()).FirstOrDefault()
                : await _db.SeniorPwdDiscountSettings.FirstOrDefaultAsync(s => s.Id == 1)) ?? AddRow();
            previous = _db.Entry(row).State == EntityState.Added ? null : RuleOf(row);

            row.DiscountKind = next.Kind;
            row.DiscountHundredths = next.Hundredths;
            row.LimitInCentavos = next.LimitInCentavos;
            row.LimitPer = next.Per;
            row.ChangedById = user.PortalUserId ?? user.Username;
            row.ChangedByName = actorName;
            row.ChangedAt = now;
            await _db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
        }

        await _audit.RecordAsync(new AuditEvent
        {
            Module = PosModules.ProductManagement,
            Action = AuditActions.Updated,
            Target = new AuditTarget("setting", "senior-pwd-discount", "Senior/PWD discount"),
            Describe = who => $"{who} changed the Senior/PWD discount from {previous?.Describe() ?? "an unknown rule"} to {next.Describe()}.",
            OccurredAt = now,
            OperationId = $"senior-pwd-discount:{row.ChangedById}:{Fingerprint(next)}:{now:yyyyMMddHHmm}",
            Metadata = new Dictionary<string, object?>
            {
                ["operation"] = "senior_pwd_discount_changed",
                ["previous_rule"] = previous?.Describe(),
                ["new_rule"] = next.Describe(),
            },
        });

        return SeniorPwdRuleSaveResult.Ok(ToDto(row));
    }

    private async Task<bool> MayChangeRuleAsync(CurrentUserContext user)
    {
        if (Manage.ManageSubtabs.HasFullAccess(user)) return true;
        if (!Manage.ManageSubtabs.IsManager(user.Role) || string.IsNullOrWhiteSpace(user.PortalUserId)) return false;
        var granted = await _db.ManageAccessGrants.AsNoTracking()
            .Where(g => g.PortalUserId == user.PortalUserId).Select(g => g.Subtabs).FirstOrDefaultAsync();
        return Manage.ManageSubtabs.Parse(granted).Contains(Manage.ManageSubtabs.Pricing);
    }

    private SeniorPwdDiscountSetting AddRow()
    {
        var row = new SeniorPwdDiscountSetting();
        _db.SeniorPwdDiscountSettings.Add(row);
        return row;
    }

    private static string Fingerprint(SeniorPwdDiscountRule r) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{r.Kind}|{r.Hundredths}|{r.LimitInCentavos}|{r.Per}")))[..12];

    // ── Pricing ──────────────────────────────────────────────────────

    /// <summary>Statuses whose discount no longer counts toward the allowance: a voided sale gives it back.</summary>
    public static readonly string[] ReleasingStatuses = ["Voided"];

    /// <summary>What this ID has already received in the period, across every register and branch.</summary>
    public async Task<decimal> UsedInPeriodAsync(string idKey, DateTime start, DateTime end) =>
        await _db.Orders.AsNoTracking()
            .Where(o => o.SeniorPwdIdKey == idKey
                && o.SeniorPwdDiscountAmount != null
                && o.CreatedAt >= start && o.CreatedAt < end
                && !ReleasingStatuses.Contains(o.OrderStatus))
            .SumAsync(o => o.SeniorPwdDiscountAmount ?? 0m);

    /// <summary>
    /// Prices the cart with the rule: one unit of the chosen line (or the highest-priced line) gets the benefit,
    /// capped at its price and at what is left of the ID's allowance this period. Every other unit is full price.
    /// </summary>
    public async Task<SeniorPwdQuoteDto> QuoteAsync(
        SeniorPwdDiscountRule rule, SeniorPwdDiscountSettingsDto ruleDto, string idKey,
        IReadOnlyList<SeniorPwdLine> lines, int? selectedVariationId, DateTime utcNow)
    {
        if (lines.Count == 0) throw new InvalidOperationException("Order must have at least one item.");
        SeniorPwdLine selected;
        if (selectedVariationId.HasValue)
        {
            selected = lines.FirstOrDefault(l => l.VariationId == selectedVariationId.Value)
                ?? throw new InvalidOperationException("The item chosen for the Senior/PWD discount is not in the cart.");
        }
        else
        {
            selected = lines.OrderByDescending(l => l.UnitPrice).ThenBy(l => l.VariationId).First();
        }

        var (start, end) = SeniorPwdPeriods.Containing(rule.Per, utcNow);
        var used = await UsedInPeriodAsync(idKey, start, end);
        var remaining = Math.Max(0m, rule.Limit - used);
        var (discount, nominal, reason) = rule.Apply(selected.UnitPrice, remaining);
        var subtotal = lines.Sum(l => l.UnitPrice * l.Quantity);

        return new SeniorPwdQuoteDto
        {
            Rule = ruleDto,
            VariationId = selected.VariationId,
            UnitPrice = selected.UnitPrice,
            NominalDiscount = nominal,
            Discount = discount,
            ReductionReason = reason,
            ReductionMessage = SeniorPwdReductionReasons.Explain(reason, rule),
            AllowanceLimit = rule.Limit,
            AllowanceUsedBefore = used,
            AllowanceRemainingAfter = remaining - discount,
            PeriodStart = start,
            PeriodEnd = end,
            Subtotal = subtotal,
            Total = subtotal - discount,
        };
    }

    /// <summary>
    /// Holds a per-ID lock until the surrounding transaction ends, so two registers redeeming the same allowance
    /// are priced one after the other. No-op outside PostgreSQL (tests use the in-memory store).
    /// </summary>
    public async Task LockAllowanceAsync(string idKey)
    {
        if (!_db.Database.IsNpgsql()) return;
        var key = BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes("senior-pwd:" + idKey)), 0);
        await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})");
    }

    /// <summary>The discount saved with an order, or null when the order has none (or predates issue #17).</summary>
    public static SeniorPwdOrderDiscountDto? Snapshot(Order order)
    {
        if (order.SeniorPwdDiscountKind is null || order.SeniorPwdDiscountAmount is null) return null;
        var rule = new SeniorPwdDiscountRule(order.SeniorPwdDiscountKind, order.SeniorPwdDiscountHundredths ?? 0,
            order.SeniorPwdLimitInCentavos ?? 0, order.SeniorPwdLimitPer ?? "week");
        var used = order.SeniorPwdAllowanceUsed ?? order.SeniorPwdDiscountAmount.Value;
        return new SeniorPwdOrderDiscountDto
        {
            Type = order.SeniorPwdType,
            Kind = rule.Kind,
            Hundredths = rule.Hundredths,
            LimitInCentavos = rule.LimitInCentavos,
            Per = rule.Per,
            RuleSummary = rule.Describe(),
            VariationId = order.OrderItems.FirstOrDefault(i => i.SeniorPwdDiscount != null)?.VariationId,
            DiscountAmount = order.SeniorPwdDiscountAmount.Value,
            AllowanceUsed = used,
            AllowanceRemaining = Math.Max(0m, rule.Limit - used),
            PeriodStart = order.SeniorPwdPeriodStart,
            ReductionReason = order.SeniorPwdReductionReason,
            ReductionMessage = SeniorPwdReductionReasons.Explain(order.SeniorPwdReductionReason, rule),
        };
    }
}

/// <summary>Money paid for returned units of a line. The discounted unit (if any) is the first one returned.</summary>
public static class SeniorPwdRefunds
{
    /// <summary>What the first <paramref name="units"/> units of the line cost the customer.</summary>
    public static decimal PaidForFirst(OrderItem? item, int units)
    {
        if (item is null || units <= 0) return 0m;
        return item.UnitPrice * units - (item.SeniorPwdDiscount ?? 0m);
    }

    /// <summary>Refund owed for <paramref name="quantity"/> more units when <paramref name="alreadyReturned"/> are already back.</summary>
    public static decimal For(OrderItem? item, int alreadyReturned, int quantity) =>
        PaidForFirst(item, alreadyReturned + quantity) - PaidForFirst(item, alreadyReturned);
}
