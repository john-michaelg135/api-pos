using System.Globalization;
using Api.Middlewares;
using Applications.Audit;
using Applications.Interfaces;
using Applications.SalesReportSubmissions;
using Applications.Services;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Applications.Manage;

/// <summary>The Manage → Settings subtabs (web-pos#164), as the page and the grants name them.</summary>
public static class ManageSubtabs
{
    public const string Orders = "orders";
    public const string Stocks = "stocks";
    public const string Reports = "reports";
    public const string Pricing = "pricing";
    public const string Access = "access";

    /// <summary>Every subtab, in the page's order. The General Manager opens all of them.</summary>
    public static readonly string[] All = [Orders, Stocks, Reports, Pricing, Access];

    /// <summary>
    /// What a General Manager may grant a Manager. Access is never grantable, so no Manager can change grants;
    /// Reports stays with the General Manager, like the all-locations daily submission it controls.
    /// </summary>
    public static readonly string[] Grantable = [Orders, Stocks, Pricing];

    public const string GeneralManagerRole = "General Manager";
    public static readonly string[] ManagerRoles = ["Manager", "POS Manager"];

    /// <summary>
    /// The Roles that open every subtab and manage grants: the General Manager, and Admin (the Portal's old name
    /// "Super Admin" included). The CEO, the Owner, has no Manage at all.
    /// </summary>
    public static readonly string[] FullAccessRoles = [GeneralManagerRole, "Admin", "Super Admin"];

    public static bool HasFullAccess(CurrentUserContext? user) => user?.Role is { } role && FullAccessRoles.Contains(role);
    public static bool IsManager(string? role) => role is not null && ManagerRoles.Contains(role);

    /// <summary>Grantable keys from a stored or requested list, deduplicated and in page order; anything else is dropped.</summary>
    public static string[] Normalize(IEnumerable<string>? keys)
    {
        var wanted = (keys ?? []).Select(k => k?.Trim().ToLowerInvariant()).ToHashSet();
        return Grantable.Where(wanted.Contains).ToArray();
    }

    public static string[] Parse(string? stored) => Normalize((stored ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries));
}

public sealed record ManageResult<T>(T? Value, string? Reason, int Status) where T : class
{
    public static ManageResult<T> Ok(T value) => new(value, null, StatusCodes.Status200OK);
    public static ManageResult<T> Fail(string reason, int status = StatusCodes.Status400BadRequest) => new(null, reason, status);
}

// ── Contracts ──

public sealed class OrdersSettingDto
{
    public int MinimumKg { get; set; }
    public string Unit { get; set; } = "kg";
    public int Max { get; set; } = InstitutionalMinimumWeight.Max;
    /// <summary>True when the value was saved on this page; false while the deployment's default applies.</summary>
    public bool Saved { get; set; }
}

public sealed class SaveOrdersSettingDto
{
    public decimal? MinimumKg { get; set; }
}

public sealed class StocksSettingDto
{
    public int Threshold { get; set; }
    public string Unit { get; set; } = "units";
    public int Max { get; set; } = ManageSettingsService.MaxLowStockThreshold;
    public bool Saved { get; set; }
    /// <summary>How many stock rows keep their own level and so ignore this one.</summary>
    public int ItemOverrides { get; set; }
}

public sealed class SaveStocksSettingDto
{
    public decimal? Threshold { get; set; }
}

public sealed class ReportsSettingDto
{
    /// <summary>Monday first: "Monday" … "Sunday".</summary>
    public List<string> Days { get; set; } = [];
    public string Summary { get; set; } = string.Empty;
    public string CutoffTime { get; set; } = "10:00 PM";
    public string TimeZone { get; set; } = "Asia/Manila";
    /// <summary>The next 10 PM cutoff that will submit, or null when no day is selected.</summary>
    public DateTime? NextRunAt { get; set; }
    public string? ChangedByName { get; set; }
    public DateTime? ChangedAt { get; set; }
}

public sealed class SaveReportsSettingDto
{
    public List<string>? Days { get; set; }
}

public sealed class ReportScheduleChangeDto
{
    public long Id { get; set; }
    public string ActorName { get; set; } = string.Empty;
    public string? ActorRole { get; set; }
    public DateTime ChangedAt { get; set; }
    public List<string> PreviousDays { get; set; } = [];
    public List<string> NewDays { get; set; } = [];
    public string PreviousSummary { get; set; } = string.Empty;
    public string NewSummary { get; set; } = string.Empty;
}

public sealed class ManageAccessDto
{
    public string Role { get; set; } = string.Empty;
    /// <summary>True for the General Manager and Admin: every subtab, and they manage the grants.</summary>
    public bool IsGeneralManager { get; set; }
    public List<string> Subtabs { get; set; } = [];
}

public sealed class ManagerGrantDto
{
    public string PortalUserId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public List<string> Subtabs { get; set; } = [];
    public string? GrantedByName { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class ManagerGrantListDto
{
    public List<string> Grantable { get; set; } = [.. ManageSubtabs.Grantable];
    public List<ManagerGrantDto> Managers { get; set; } = [];
}

public sealed class SaveManagerGrantDto
{
    public List<string>? Subtabs { get; set; }
}

/// <summary>
/// Manage → Settings (web-pos#164): the POS-wide settings, who may open each subtab, and the General Manager's
/// grants. Every read and write checks the caller here, so the page hiding a subtab is never the only guard.
/// Settings are company-wide (one row), and a Manager granted a subtab may change its company-wide setting.
/// </summary>
public sealed class ManageSettingsService
{
    public const int MaxLowStockThreshold = 100_000;
    public const int HistoryLimit = 100;

    private readonly PosDbContext _db;
    private readonly IHttpContextAccessor _http;
    private readonly IAuditLogService _audit;
    private readonly IPortalUserDirectory? _directory;
    private readonly TimeProvider _clock;
    private readonly IMemoryCache? _cache;

    /// <summary>
    /// How long the Access subtab reuses the Enterprise Portal's staff list. A Manager added in the Portal shows up
    /// within this time; a grant is always checked against a fresh lookup when it is saved.
    /// </summary>
    public static readonly TimeSpan DirectoryCacheFor = TimeSpan.FromSeconds(60);
    private const string DirectoryCacheKey = "manage:portal-directory";

    public ManageSettingsService(
        PosDbContext db, IHttpContextAccessor http, IAuditLogService audit,
        IPortalUserDirectory? directory = null, TimeProvider? clock = null, IMemoryCache? cache = null)
    {
        _cache = cache;
        _db = db;
        _http = http;
        _audit = audit;
        _directory = directory;
        _clock = clock ?? TimeProvider.System;
    }

    private CurrentUserContext? User => _http.HttpContext?.GetCurrentUser();
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    // ── Who may open what ──

    /// <summary>The subtabs this person may open: all five for the General Manager, their grant for a Manager, none for anyone else.</summary>
    public async Task<string[]> SubtabsForAsync(CurrentUserContext? user, CancellationToken ct = default)
    {
        if (user is null) return [];
        if (ManageSubtabs.HasFullAccess(user)) return ManageSubtabs.All;
        if (!ManageSubtabs.IsManager(user.Role) || string.IsNullOrWhiteSpace(user.PortalUserId)) return [];

        var stored = await _db.ManageAccessGrants.AsNoTracking()
            .Where(g => g.PortalUserId == user.PortalUserId)
            .Select(g => g.Subtabs)
            .FirstOrDefaultAsync(ct);
        return ManageSubtabs.Parse(stored);
    }

    public async Task<ManageAccessDto> AccessAsync(CancellationToken ct = default)
    {
        var user = User;
        return new ManageAccessDto
        {
            Role = user?.Role ?? string.Empty,
            IsGeneralManager = ManageSubtabs.HasFullAccess(user),
            Subtabs = [.. await SubtabsForAsync(user, ct)],
        };
    }

    /// <summary>Null when the caller may use the subtab; otherwise the refusal (401 or 403) to send.</summary>
    public async Task<(int Status, string Message)?> RefuseAsync(string subtab, CancellationToken ct = default)
    {
        var user = User;
        if (user is null) return (StatusCodes.Status401Unauthorized, "A valid POS session is required.");
        if ((await SubtabsForAsync(user, ct)).Contains(subtab)) return null;
        return (StatusCodes.Status403Forbidden, subtab == ManageSubtabs.Access
            ? "Only the General Manager or an Admin can manage access to Settings."
            : "You don't have access to this part of Settings. Ask the General Manager or an Admin.");
    }

    // ── The settings row ──

    private Task<PosSetting?> ReadRowAsync(CancellationToken ct) =>
        _db.PosSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1, ct);

    /// <summary>The row, locked for this transaction on Postgres so two saves are applied one after the other.</summary>
    private async Task<PosSetting> LockRowAsync(CancellationToken ct)
    {
        var row = _db.Database.IsNpgsql()
            ? (await _db.PosSettings.FromSqlRaw("SELECT * FROM \"PosSettings\" WHERE \"Id\" = 1 FOR UPDATE").ToListAsync(ct)).FirstOrDefault()
            : await _db.PosSettings.FirstOrDefaultAsync(s => s.Id == 1, ct);
        if (row is not null) return row;

        row = new PosSetting();
        _db.PosSettings.Add(row);
        return row;
    }

    private (string Id, string Name, string? Role) Actor()
    {
        var user = User!;
        var name = !string.IsNullOrWhiteSpace(user.DisplayName) ? user.DisplayName!.Trim() : user.Username;
        return (user.PortalUserId ?? user.Username, name, user.Role);
    }

    /// <summary>Loads the saved values into the running process (start-up, every minute, and after each save).</summary>
    public async Task ApplySavedAsync(CancellationToken ct = default)
    {
        var row = await ReadRowAsync(ct);
        Apply(row);
    }

    public static void Apply(PosSetting? row)
    {
        InstitutionalMinimumWeight.UseSaved(row?.InstitutionalMinWeightKg);
        LowStockThreshold.UseSaved(row?.LowStockThreshold);
    }

    /// <summary>A whole number in range, or the reason it isn't.</summary>
    private static (int? Value, string? Reason) WholeNumber(decimal? input, int min, int max, string what)
    {
        if (input is null) return (null, $"Enter the {what}.");
        if (input.Value != decimal.Truncate(input.Value)) return (null, $"The {what} must be a whole number.");
        if (input.Value < min || input.Value > max)
            return (null, $"The {what} must be from {min.ToString("N0", CultureInfo.InvariantCulture)} to {max.ToString("N0", CultureInfo.InvariantCulture)}.");
        return ((int)input.Value, null);
    }

    // ── Orders: the institutional minimum ──

    public async Task<OrdersSettingDto> GetOrdersAsync(CancellationToken ct = default)
    {
        var row = await ReadRowAsync(ct);
        return OrdersDto(row);
    }

    private static OrdersSettingDto OrdersDto(PosSetting? row) => new()
    {
        MinimumKg = row?.InstitutionalMinWeightKg is int kg and > 0 ? kg : InstitutionalMinimumWeight.EnvironmentDefault,
        Saved = row?.InstitutionalMinWeightKg is > 0,
    };

    public async Task<ManageResult<OrdersSettingDto>> SaveOrdersAsync(SaveOrdersSettingDto input, CancellationToken ct = default)
    {
        if (await RefuseAsync(ManageSubtabs.Orders, ct) is { } refused) return ManageResult<OrdersSettingDto>.Fail(refused.Message, refused.Status);
        var (kg, reason) = WholeNumber(input.MinimumKg, 1, InstitutionalMinimumWeight.Max, "minimum weight");
        if (reason is not null) return ManageResult<OrdersSettingDto>.Fail(reason);

        var before = InstitutionalMinimumWeight.Kg;
        var row = await SaveRowAsync(r => r.InstitutionalMinWeightKg = kg, ct);
        await RecordAsync(PosModules.SalesProcessing, "institutional-minimum-weight", "Institutional order minimum weight",
            "institutional_minimum_changed", $"{before} kg", $"{kg} kg",
            who => $"{who} changed the institutional order minimum from {before} kg to {kg} kg.", row.ChangedAt!.Value);
        return ManageResult<OrdersSettingDto>.Ok(OrdersDto(row));
    }

    // ── Stocks: the store-wide low-stock level ──

    public async Task<StocksSettingDto> GetStocksAsync(CancellationToken ct = default)
    {
        var row = await ReadRowAsync(ct);
        return await StocksDtoAsync(row, ct);
    }

    private async Task<StocksSettingDto> StocksDtoAsync(PosSetting? row, CancellationToken ct) => new()
    {
        Threshold = row?.LowStockThreshold is int units and >= 0 ? units : LowStockThreshold.EnvironmentDefault,
        Saved = row?.LowStockThreshold is >= 0,
        ItemOverrides = await _db.Stocks.AsNoTracking().CountAsync(s => s.MinThreshold > 0, ct),
    };

    public async Task<ManageResult<StocksSettingDto>> SaveStocksAsync(SaveStocksSettingDto input, CancellationToken ct = default)
    {
        if (await RefuseAsync(ManageSubtabs.Stocks, ct) is { } refused) return ManageResult<StocksSettingDto>.Fail(refused.Message, refused.Status);
        var (units, reason) = WholeNumber(input.Threshold, 0, MaxLowStockThreshold, "low-stock threshold");
        if (reason is not null) return ManageResult<StocksSettingDto>.Fail(reason);

        var before = LowStockThreshold.Default;
        var row = await SaveRowAsync(r => r.LowStockThreshold = units, ct);
        await RecordAsync(PosModules.StockManagement, "low-stock-threshold", "Low-stock threshold",
            "low_stock_threshold_changed", $"{before} units", $"{units} units",
            who => $"{who} changed the store-wide low-stock threshold from {before} to {units} units.", row.ChangedAt!.Value);
        return ManageResult<StocksSettingDto>.Ok(await StocksDtoAsync(row, ct));
    }

    private async Task<PosSetting> SaveRowAsync(Action<PosSetting> change, CancellationToken ct)
    {
        var (id, name, _) = Actor();
        PosSetting row;
        await using (var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null)
        {
            row = await LockRowAsync(ct);
            change(row);
            row.ChangedById = id;
            row.ChangedByName = name;
            row.ChangedAt = Now;
            await _db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
        }
        // In force on this instance at once; other instances pick it up within a minute (PosSettingsRefresher).
        Apply(row);
        return row;
    }

    // ── Reports: the days the 10 PM Sales Summary is submitted ──

    /// <summary>The saved days, or every day when nothing was ever saved (the behaviour before web-pos#164).</summary>
    public static async Task<int> ReportDaysAsync(PosDbContext db, CancellationToken ct = default) =>
        await db.PosSettings.AsNoTracking().Where(s => s.Id == 1).Select(s => (int?)s.ReportDays).FirstOrDefaultAsync(ct)
        ?? ReportWeekdays.All;

    public async Task<ReportsSettingDto> GetReportsAsync(CancellationToken ct = default)
    {
        var row = await ReadRowAsync(ct);
        var lastChange = await _db.ReportScheduleChanges.AsNoTracking()
            .OrderByDescending(c => c.ChangedAt).ThenByDescending(c => c.Id).FirstOrDefaultAsync(ct);
        return ReportsDto(row?.ReportDays ?? ReportWeekdays.All, lastChange);
    }

    private ReportsSettingDto ReportsDto(int days, ReportScheduleChange? lastChange) => new()
    {
        Days = [.. ReportWeekdays.ToDays(days).Select(d => d.ToString())],
        Summary = ReportWeekdays.Describe(days),
        NextRunAt = SalesSummarySchedule.NextRunOn(Now, days) is { } next ? SalesSummarySchedule.Cutoff(next) : null,
        ChangedByName = lastChange?.ActorName,
        ChangedAt = lastChange?.ChangedAt,
    };

    public async Task<ManageResult<ReportsSettingDto>> SaveReportsAsync(SaveReportsSettingDto input, CancellationToken ct = default)
    {
        if (await RefuseAsync(ManageSubtabs.Reports, ct) is { } refused) return ManageResult<ReportsSettingDto>.Fail(refused.Message, refused.Status);
        if (input.Days is null) return ManageResult<ReportsSettingDto>.Fail("Choose the days the Sales Summary is submitted.");

        var parsed = new List<DayOfWeek>();
        foreach (var name in input.Days)
        {
            // Full English names only ("Monday"), never numbers or combinations.
            var day = ReportWeekdays.Order.Where(d => string.Equals(d.ToString(), name?.Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(d => (DayOfWeek?)d).FirstOrDefault();
            if (day is null) return ManageResult<ReportsSettingDto>.Fail($"\"{name}\" is not a day of the week.");
            parsed.Add(day.Value);
        }
        var next = ReportWeekdays.From(parsed);

        var (id, actorName, role) = Actor();
        ReportScheduleChange? change = null;
        int previous;
        await using (var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(ct) : null)
        {
            var row = await LockRowAsync(ct);
            previous = _db.Entry(row).State == EntityState.Added ? ReportWeekdays.All : row.ReportDays;
            if (previous != next)
            {
                var now = Now;
                row.ReportDays = next;
                row.ChangedById = id;
                row.ChangedByName = actorName;
                row.ChangedAt = now;
                change = new ReportScheduleChange
                {
                    ActorId = id, ActorName = actorName, ActorRole = role, ChangedAt = now, PreviousDays = previous, NewDays = next,
                };
                // The history row commits with the change or not at all, so a failed save leaves no entry.
                _db.ReportScheduleChanges.Add(change);
                await _db.SaveChangesAsync(ct);
            }
            if (tx is not null) await tx.CommitAsync(ct);
        }

        if (change is not null)
        {
            await RecordAsync(PosModules.SalesReports, "sales-summary-schedule", "Automatic Sales Summary days",
                "sales_summary_days_changed", ReportWeekdays.Describe(previous), ReportWeekdays.Describe(next),
                who => $"{who} changed the automatic Sales Summary days from {ReportWeekdays.Describe(previous)} to {ReportWeekdays.Describe(next)}.",
                change.ChangedAt);
        }

        var latest = change ?? await _db.ReportScheduleChanges.AsNoTracking()
            .OrderByDescending(c => c.ChangedAt).ThenByDescending(c => c.Id).FirstOrDefaultAsync(ct);
        return ManageResult<ReportsSettingDto>.Ok(ReportsDto(next, latest));
    }

    public async Task<List<ReportScheduleChangeDto>> ReportHistoryAsync(CancellationToken ct = default) =>
        (await _db.ReportScheduleChanges.AsNoTracking()
            .OrderByDescending(c => c.ChangedAt).ThenByDescending(c => c.Id)
            .Take(HistoryLimit)
            .ToListAsync(ct))
        .Select(c => new ReportScheduleChangeDto
        {
            Id = c.Id,
            ActorName = c.ActorName,
            ActorRole = c.ActorRole,
            ChangedAt = c.ChangedAt,
            PreviousDays = [.. ReportWeekdays.ToDays(c.PreviousDays).Select(d => d.ToString())],
            NewDays = [.. ReportWeekdays.ToDays(c.NewDays).Select(d => d.ToString())],
            PreviousSummary = ReportWeekdays.Describe(c.PreviousDays),
            NewSummary = ReportWeekdays.Describe(c.NewDays),
        })
        .ToList();

    // ── Access: the General Manager's grants ──

    /// <summary>Every Manager the Enterprise Portal lists for POS, with what each was granted.</summary>
    public async Task<ManagerGrantListDto> ListGrantsAsync(CancellationToken ct = default)
    {
        var grants = await _db.ManageAccessGrants.AsNoTracking().ToDictionaryAsync(g => g.PortalUserId, ct);
        var managers = _directory is null ? [] : await DirectoryAsync(ct);

        return new ManagerGrantListDto
        {
            Managers = managers
                .Where(m => ManageSubtabs.IsManager(m.Role))
                .GroupBy(m => m.Id, StringComparer.Ordinal).Select(g => g.First())
                .Select(m =>
                {
                    grants.TryGetValue(m.Id, out var grant);
                    var name = $"{m.FirstName} {m.LastName}".Trim();
                    return new ManagerGrantDto
                    {
                        PortalUserId = m.Id,
                        Name = name.Length > 0 ? name : m.Username,
                        Username = m.Username,
                        Role = m.Role,
                        Subtabs = [.. ManageSubtabs.Parse(grant?.Subtabs)],
                        GrantedByName = grant?.GrantedByName,
                        UpdatedAt = grant?.UpdatedAt,
                    };
                })
                .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .ToList(),
        };
    }

    /// <summary>The Portal's staff list, reused for <see cref="DirectoryCacheFor"/> so the Access subtab opens without waiting on it.</summary>
    private async Task<IReadOnlyList<PortalPosUser>> DirectoryAsync(CancellationToken ct)
    {
        if (_cache?.TryGetValue(DirectoryCacheKey, out IReadOnlyList<PortalPosUser>? kept) == true && kept is not null) return kept;
        var fresh = await _directory!.ListEligiblePosUsersAsync(ct);
        _cache?.Set(DirectoryCacheKey, fresh, DirectoryCacheFor);
        return fresh;
    }

    /// <summary>
    /// Sets one Manager's subtabs (an empty list revokes everything). General Manager or Admin only; the target must be a
    /// Manager the Enterprise Portal lists for POS, and only grantable subtabs are accepted, so no request can hand
    /// out Access, Reports or General Manager rights, nor grant anything to the caller.
    /// </summary>
    public async Task<ManageResult<ManagerGrantDto>> SaveGrantAsync(string portalUserId, SaveManagerGrantDto input, CancellationToken ct = default)
    {
        if (await RefuseAsync(ManageSubtabs.Access, ct) is { } refused) return ManageResult<ManagerGrantDto>.Fail(refused.Message, refused.Status);
        if (input.Subtabs is null) return ManageResult<ManagerGrantDto>.Fail("Choose which parts of Settings the Manager may open.");

        var requested = input.Subtabs.Select(s => s?.Trim().ToLowerInvariant() ?? string.Empty).ToArray();
        var notGrantable = requested.FirstOrDefault(s => !ManageSubtabs.Grantable.Contains(s));
        if (notGrantable is not null)
            return ManageResult<ManagerGrantDto>.Fail(notGrantable is ManageSubtabs.Access or ManageSubtabs.Reports
                ? $"{char.ToUpperInvariant(notGrantable[0])}{notGrantable[1..]} stays with the General Manager and Admin and can't be granted."
                : $"\"{notGrantable}\" is not a part of Settings.");

        var self = User!;
        if (string.Equals(self.PortalUserId, portalUserId, StringComparison.Ordinal))
            return ManageResult<ManagerGrantDto>.Fail("You can't change your own access.", StatusCodes.Status403Forbidden);
        if (_directory is null)
            return ManageResult<ManagerGrantDto>.Fail("The Enterprise Portal staff directory is not configured.", StatusCodes.Status503ServiceUnavailable);

        var target = await _directory.FindEligiblePosUserAsync(portalUserId, ct);
        if (target is null || !ManageSubtabs.IsManager(target.Role))
            return ManageResult<ManagerGrantDto>.Fail("Access can only be granted to a POS Manager.", StatusCodes.Status404NotFound);

        var subtabs = ManageSubtabs.Normalize(requested);
        var (id, name, _) = Actor();
        var staffName = $"{target.FirstName} {target.LastName}".Trim() is { Length: > 0 } full ? full : target.Username;
        var now = Now;

        var grant = await _db.ManageAccessGrants.FirstOrDefaultAsync(g => g.PortalUserId == portalUserId, ct);
        var before = ManageSubtabs.Parse(grant?.Subtabs);
        if (subtabs.Length == 0)
        {
            if (grant is not null) _db.ManageAccessGrants.Remove(grant);
        }
        else
        {
            if (grant is null)
            {
                grant = new ManageAccessGrant { PortalUserId = portalUserId };
                _db.ManageAccessGrants.Add(grant);
            }
            grant.StaffName = staffName;
            grant.Subtabs = string.Join(',', subtabs);
            grant.GrantedById = id;
            grant.GrantedByName = name;
            grant.UpdatedAt = now;
        }
        await _db.SaveChangesAsync(ct);

        if (!before.SequenceEqual(subtabs))
        {
            string Words(string[] keys) => keys.Length == 0 ? "no access" : string.Join(", ", keys.Select(k => $"{char.ToUpperInvariant(k[0])}{k[1..]}"));
            await _audit.RecordAsync(new AuditEvent
            {
                Module = null,
                Action = AuditActions.Updated,
                Target = new AuditTarget("manage_access", portalUserId, $"{staffName} Settings access"),
                Describe = who => $"{who} changed {staffName}'s Settings access from {Words(before)} to {Words(subtabs)}.",
                OccurredAt = now,
                OperationId = $"manage-access:{portalUserId}:{now:yyyyMMddHHmmssfff}",
                Metadata = new Dictionary<string, object?>
                {
                    ["operation"] = "manage_access_changed",
                    ["previous_rule"] = Words(before),
                    ["new_rule"] = Words(subtabs),
                },
            });
        }

        return ManageResult<ManagerGrantDto>.Ok(new ManagerGrantDto
        {
            PortalUserId = portalUserId,
            Name = staffName,
            Username = target.Username,
            Role = target.Role,
            Subtabs = [.. subtabs],
            GrantedByName = subtabs.Length == 0 ? null : name,
            UpdatedAt = subtabs.Length == 0 ? null : now,
        });
    }

    private Task RecordAsync(string module, string targetId, string targetName, string operation,
        string previous, string next, Func<string, string> describe, DateTime at) =>
        _audit.RecordAsync(new AuditEvent
        {
            Module = module,
            Action = AuditActions.Updated,
            Target = new AuditTarget("setting", targetId, targetName),
            Describe = describe,
            OccurredAt = at,
            OperationId = $"{targetId}:{at:yyyyMMddHHmmssfff}",
            Metadata = new Dictionary<string, object?>
            {
                ["operation"] = operation,
                ["previous_rule"] = previous,
                ["new_rule"] = next,
            },
        });
}

/// <summary>
/// Keeps this process's institutional minimum and low-stock level in step with the saved settings: at start-up,
/// then every minute, so a change saved through another instance applies here too.
/// </summary>
public sealed class PosSettingsRefresher(IServiceProvider services, ILogger<PosSettingsRefresher> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<PosDbContext>();
                ManageSettingsService.Apply(await db.PosSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1, stoppingToken));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // Keep the values already in force; the next pass tries again.
                logger.LogWarning("POS settings refresh failed ({ExceptionType}).", ex.GetType().Name);
            }

            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
