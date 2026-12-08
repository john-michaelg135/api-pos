using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Infrastructures.Persistence;
using Domains.Entities;
using Api.Middlewares;
using Applications.Audit;
using Applications.Interfaces;
using Applications.Services;

namespace Api.Controllers;

public class SetStartingCashDto
{
    public int? LocationId { get; set; }
    public decimal Amount { get; set; }
    public string? CashierName { get; set; }
}

public class EndShiftCashDto
{
    public int? LocationId { get; set; }
    public decimal? Amount { get; set; }
}

public class StartingCashDto
{
    public int Id { get; set; }
    public string CashierName { get; set; } = string.Empty;
    public int LocationId { get; set; }
    public string? LocationName { get; set; }
    public DateOnly BusinessDate { get; set; }
    public decimal Amount { get; set; }
    public DateTime CreatedAt { get; set; }
    public decimal? EndShiftAmount { get; set; }
    public DateTime? EndShiftAt { get; set; }
    public string? EndShiftCashierName { get; set; }
    /// <summary>Cash sales only; with cash refunds this is what the drawer count is checked against.</summary>
    public decimal? SuccessfulSalesAmount { get; set; }
    /// <summary>Refunds on cash-paid orders (handed back from the drawer).</summary>
    public decimal? ApprovedRefundAmount { get; set; }
    /// <summary>GCash and other non-cash payments received; they go to the wallet, not the drawer.</summary>
    public decimal? NonCashSalesAmount { get; set; }
    /// <summary>Cash customers handed over for cash sales (amount tendered).</summary>
    public decimal? CashTenderedAmount { get; set; }
    /// <summary>Change handed back from the drawer. Tendered less change equals the cash sales plus kept change.</summary>
    public decimal? ChangeGivenAmount { get; set; }
    /// <summary>Change customers let the store keep: stays in the drawer, other income (not a sale).</summary>
    public decimal? KeptChangeAmount { get; set; }
    /// <summary>Starting cash + cash tendered - change given - cash refunds.</summary>
    public decimal? ExpectedCash { get; set; }
    /// <summary>True while the shift is open: the figures are running totals so far.</summary>
    public bool IsLive { get; set; }
    public decimal? CashVariance { get; set; }
    public decimal? CashShortage { get; set; }
    /// <summary>Closed by the system at the end of the business day, not by a cashier.</summary>
    public bool AutoClosed { get; set; }
}

/// <summary>
/// Cashier declares the starting cash in the drawer before selling; managers
/// can review every declaration.
/// </summary>
[ApiController]
[Route("api-pos/starting-cash")]
public class StartingCashController : ControllerBase
{
    private const decimal MaxAmount = 10_000_000m;
    private const decimal MaxStartingCashAmount = 999_999.99m;

    /// <summary>The drawer must open with enough cash to give change.</summary>
    public const decimal MinStartingCashAmount = 300m;

    private readonly PosDbContext _db;
    private readonly IPortalUserDirectory _portalUserDirectory;
    private readonly IShiftAutoCloseService _shiftAutoClose;
    private readonly IAuditLogService _audit;
    private readonly bool _authEnabled;

    public StartingCashController(
        PosDbContext db,
        IConfiguration configuration,
        IPortalUserDirectory portalUserDirectory,
        IShiftAutoCloseService shiftAutoClose,
        IAuditLogService audit)
    {
        _db = db;
        _portalUserDirectory = portalUserDirectory;
        _shiftAutoClose = shiftAutoClose;
        _audit = audit;
        _authEnabled = string.Equals(
            configuration["AUTH_MIDDLEWARE_ENABLED"], "true",
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Business date in Philippine time (UTC+8).</summary>
    private static DateOnly Today() => DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8));

    private (string AuthUserId, string Name, CurrentUserContext? User) Identity(string? fallbackName = null)
    {
        var user = HttpContext.GetCurrentUser();
        var id = user?.PortalUserId
            ?? (user?.Id != Guid.Empty ? user?.Id.ToString() : null)
            ?? "anonymous";

        // 1. Prefer authenticated username if valid and not "Unknown"
        var rawName = !string.IsNullOrWhiteSpace(user?.DisplayName)
            ? user.DisplayName
            : !string.IsNullOrWhiteSpace(user?.Username) && !string.Equals(user.Username, "Unknown", StringComparison.OrdinalIgnoreCase)
                ? user.Username
                : fallbackName;

        // 2. If authenticated username is an email address but the UI sent a human display name:
        if (!string.IsNullOrWhiteSpace(fallbackName) && (string.IsNullOrWhiteSpace(rawName) || rawName.Contains('@')))
        {
            rawName = fallbackName;
        }

        var name = !string.IsNullOrWhiteSpace(rawName) ? rawName.Trim() : "Unknown";
        return (id, name, user);
    }

    /// <summary>Cashiers are pinned to their branch; others use the supplied one.</summary>
    private static int? ResolveLocation(CurrentUserContext? user, int? requested)
    {
        if (user is { IsSuperUser: false })
        {
            if (requested.HasValue && user.LocationIds.Contains(requested.Value)) return requested;
            return user.LocationId;
        }

        return requested ?? user?.LocationId;
    }

    /// <summary>
    /// Manager-only. A resolved non-manager is always denied (even in demo mode);
    /// an unresolved user is only tolerated when auth enforcement is off (local dev).
    /// </summary>
    private IActionResult? RequireManager()
    {
        var user = HttpContext.GetCurrentUser();
        if (user == null)
        {
            return _authEnabled
                ? Unauthorized(new { message = "Unauthorized: unable to resolve the current user." })
                : null;
        }

        var isManager = PosRoleAuthorization.IsManager(user)
            || user.Can(PosModules.OrderManagement, PosAction.Approve)
            || string.Equals(user.SubRole, "Manager", StringComparison.OrdinalIgnoreCase);

        return isManager
            ? null
            : StatusCode(StatusCodes.Status403Forbidden, new { message = "Forbidden: only managers can view starting cash records." });
    }

    private static StartingCashDto Map(
        StartingCash s,
        string? cashierName = null,
        string? endShiftCashierName = null,
        decimal? nonCashSales = null,
        decimal? keptChange = null) => new()
    {
        NonCashSalesAmount = nonCashSales,
        KeptChangeAmount = keptChange,
        CashTenderedAmount = s.CashTenderedAmount,
        ChangeGivenAmount = s.ChangeGivenAmount,
        IsLive = !s.EndShiftAt.HasValue,
        Id = s.Id,
        CashierName = cashierName ?? s.CashierName,
        LocationId = s.LocationId,
        LocationName = s.Location?.LocationName,
        BusinessDate = s.BusinessDate,
        Amount = s.Amount,
        CreatedAt = s.CreatedAt,
        EndShiftAmount = s.EndShiftAmount,
        EndShiftAt = s.EndShiftAt,
        EndShiftCashierName = endShiftCashierName ?? s.EndShiftCashierName,
        SuccessfulSalesAmount = s.SuccessfulSalesAmount,
        ApprovedRefundAmount = s.ApprovedRefundAmount,
        ExpectedCash = s.ExpectedCash,
        CashVariance = s.EndShiftAmount.HasValue && s.ExpectedCash.HasValue
            ? s.EndShiftAmount.Value - s.ExpectedCash.Value
            : null,
        CashShortage = s.EndShiftAmount.HasValue && s.ExpectedCash.HasValue
            ? Math.Max(s.ExpectedCash.Value - s.EndShiftAmount.Value, 0)
            : null,
        AutoClosed = s.AutoClosed,
    };

    // GET api-pos/starting-cash/today?locationId=1&cashierName=Jane → { entry: {...} | null }
    [HttpGet("today")]
    public async Task<IActionResult> GetToday([FromQuery] int? locationId, [FromQuery] string? cashierName)
    {
        var (authUserId, name, user) = Identity(cashierName);
        var loc = ResolveLocation(user, locationId);
        if (PosRoleAuthorization.RequireLocationAccess(HttpContext, loc) is { } denied) return denied;
        if (!loc.HasValue) return Ok(new { entry = (StartingCashDto?)null });

        var today = Today();

        // Location-based validation: Find today's starting cash declaration for this branch location
        var entry = await _db.StartingCashEntries
            .Include(s => s.Location)
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync(s => s.LocationId == loc.Value && s.BusinessDate == today);

        // Auto-heal legacy or previously recorded "Unknown" cashier names when the active cashier is resolved
        if (entry != null && entry.CashierName == "Unknown" && name != "Unknown")
        {
            entry.CashierName = name;
            if (authUserId != "anonymous" && entry.AuthUserId == "anonymous")
            {
                entry.AuthUserId = authUserId;
            }
            await _db.SaveChangesAsync();
        }

        return Ok(new { entry = entry == null ? null : Map(entry) });
    }

    // POST api-pos/starting-cash
    [HttpPost]
    [RateLimit(WindowSeconds = 5, MaxRequests = 1, Message = "Starting cash is already being submitted. Please wait a moment.")]
    public async Task<IActionResult> Set([FromBody] SetStartingCashDto dto)
    {
        if (dto == null) return BadRequest("Starting cash is required.");
        if (dto.Amount < MinStartingCashAmount)
            return BadRequest($"Starting cash must be at least ₱{MinStartingCashAmount:N0} so the drawer can give change.");
        if (dto.Amount > MaxStartingCashAmount) return BadRequest("Starting cash must not exceed 999,999.99.");

        var (authUserId, name, user) = Identity(dto.CashierName);
        var loc = ResolveLocation(user, dto.LocationId);
        if (PosRoleAuthorization.RequireLocationAccess(HttpContext, loc) is { } denied) return denied;
        if (!loc.HasValue) return BadRequest("A branch is required to record starting cash.");

        var location = await _db.Locations.FirstOrDefaultAsync(l => l.LocationId == loc.Value);
        if (location == null) return BadRequest($"Location with ID {loc.Value} not found.");

        var today = Today();

        // One drawer per branch per business day (issue #42). A manager covering the register, or a
        // second login on the same branch, joins the shift already open instead of adding a second float.
        var existing = await _db.StartingCashEntries
            .Include(s => s.Location)
            .FirstOrDefaultAsync(s => s.LocationId == loc.Value && s.BusinessDate == today);
        if (existing != null) return await AlreadyOpenAsync(existing, authUserId, name, location.LocationName);

        var entry = new StartingCash
        {
            AuthUserId = authUserId,
            CashierName = name,
            LocationId = loc.Value,
            BusinessDate = today,
            Amount = Math.Round(dto.Amount, 2),
            CreatedAt = DateTime.UtcNow,
            Location = location
        };

        _db.StartingCashEntries.Add(entry);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (IsBranchDayConflict(ex))
        {
            // Someone else opened this branch's shift a moment ago: theirs is the shift.
            _db.Entry(entry).State = EntityState.Detached;
            var winner = await _db.StartingCashEntries
                .Include(s => s.Location)
                .FirstAsync(s => s.LocationId == loc.Value && s.BusinessDate == today);
            return await AlreadyOpenAsync(winner, authUserId, name, location.LocationName);
        }

        await _audit.RecordAsync(StartingCashAudit.Opened(entry, location.LocationName));

        return Ok(Map(entry));
    }

    /// <summary>
    /// Today's shift for the branch is already open. An entry recorded as "Unknown" takes this
    /// staff member's name; otherwise the caller gets 409 with the open shift, so the register
    /// can carry on with it. The opening float is never changed.
    /// </summary>
    private async Task<IActionResult> AlreadyOpenAsync(StartingCash existing, string authUserId, string name, string? branch)
    {
        if (existing.CashierName == "Unknown" && name != "Unknown")
        {
            existing.CashierName = name;
            if (authUserId != "anonymous" && existing.AuthUserId == "anonymous")
                existing.AuthUserId = authUserId;
            await _db.SaveChangesAsync();
            return Ok(Map(existing));
        }

        return Conflict(new
        {
            message = $"Starting cash for {branch ?? "this branch"} was already recorded for today by {existing.CashierName}.",
            entry = Map(existing),
        });
    }

    private static bool IsBranchDayConflict(DbUpdateException ex) =>
        ex.InnerException is Npgsql.PostgresException
        {
            SqlState: Npgsql.PostgresErrorCodes.UniqueViolation,
            ConstraintName: StartingCashIndexes.BranchDay,
        };

    [HttpPost("end-shift")]
    [RateLimit(WindowSeconds = 5, MaxRequests = 1, Message = "End shift is already being submitted. Please wait a moment.")]
    public async Task<IActionResult> EndShift(
        [FromBody] EndShiftCashDto dto,
        CancellationToken cancellationToken)
    {
        if (!dto.Amount.HasValue) return BadRequest("End-of-shift cash is required.");
        if (dto.Amount.Value < 0) return BadRequest("End-of-shift cash cannot be negative.");
        if (dto.Amount.Value > MaxAmount) return BadRequest("End-of-shift cash is unrealistically large. Please check the amount.");

        var user = HttpContext.GetCurrentUser();
        if (user is null) return Unauthorized(new { message = "A valid POS session is required." });
        if (!string.Equals(user.Role, "Cashier", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(user.SubRole, "Cashier", StringComparison.OrdinalIgnoreCase))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Only Cashiers can submit an end-of-shift cash count." });
        }

        var (authUserId, name, _) = Identity();
        if (authUserId == "anonymous")
            return Unauthorized(new { message = "A valid POS user is required to submit an end-of-shift cash count." });

        var locationId = ResolveLocation(user, dto.LocationId);
        if (PosRoleAuthorization.RequireLocationAccess(HttpContext, locationId) is { } denied) return denied;
        if (!locationId.HasValue) return BadRequest("A branch is required to record end-of-shift cash.");

        var businessDate = Today();
        var entry = await _db.StartingCashEntries
            .AsNoTracking()
            .FirstOrDefaultAsync(
                record => record.LocationId == locationId.Value && record.BusinessDate == businessDate,
                cancellationToken);
        if (entry is null)
            return BadRequest("Starting cash must be recorded before ending the shift.");
        if (entry.EndShiftAt.HasValue)
            return Conflict(new { message = "End-of-shift cash has already been recorded for this branch today." });

        var recordedAt = DateTime.UtcNow;
        var totals = (await ShiftCashCalculator.CalculateAsync(_db, [entry.Id], recordedAt, cancellationToken))
            .GetValueOrDefault(entry.Id, ShiftCashTotals.Zero);

        var expectedCash = totals.ExpectedCash(entry.Amount);
        var updated = await _db.StartingCashEntries
            .Where(record => record.Id == entry.Id && record.EndShiftAt == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(record => record.EndShiftAmount, Math.Round(dto.Amount.Value, 2))
                .SetProperty(record => record.EndShiftAt, recordedAt)
                .SetProperty(record => record.EndShiftAuthUserId, authUserId)
                .SetProperty(record => record.EndShiftCashierName, name)
                .SetProperty(record => record.SuccessfulSalesAmount, totals.CashSales)
                .SetProperty(record => record.ApprovedRefundAmount, totals.CashRefunds)
                .SetProperty(record => record.CashTenderedAmount, totals.CashTendered)
                .SetProperty(record => record.ChangeGivenAmount, totals.ChangeGiven)
                .SetProperty(record => record.ExpectedCash, expectedCash),
                cancellationToken);
        if (updated == 0)
            return Conflict(new { message = "End-of-shift cash has already been recorded for this branch today." });

        var closedEntry = await _db.StartingCashEntries
            .AsNoTracking()
            .Include(record => record.Location)
            .FirstAsync(record => record.Id == entry.Id, cancellationToken);

        await _audit.RecordAsync(StartingCashAudit.Closed(closedEntry, closedEntry.Location?.LocationName, actor: null));

        return Ok(Map(closedEntry, nonCashSales: totals.NonCashSales, keptChange: totals.KeptChange));
    }

    /// <summary>Shown for a sale with no recorded operator (rung up before staff numbers were kept).</summary>
    public const string UnknownEmployee = "Unknown employee";

    // GET api-pos/starting-cash/{id}/sales   (manager only)
    // Every payment the shift counts, with who rang up each sale. The opener and closer stay on the shift.
    [HttpGet("{id:int}/sales")]
    public async Task<IActionResult> GetSales(int id, CancellationToken cancellationToken)
    {
        if (RequireManager() is { } denied) return denied;

        var entry = await _db.StartingCashEntries.AsNoTracking().Include(e => e.Location)
            .FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
        if (entry is null) return NotFound(new { message = "Shift not found." });

        var user = HttpContext.GetCurrentUser();
        if (user?.IsSuperUser != true && !(user?.LocationIds ?? []).Contains(entry.LocationId))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "You do not have access to this location." });

        var sales = await ShiftCashCalculator.ListSalesAsync(_db, entry.Id, DateTime.UtcNow, cancellationToken);
        return Ok(new
        {
            entry.Id,
            entry.LocationId,
            LocationName = entry.Location?.LocationName,
            entry.BusinessDate,
            OpenedBy = entry.CashierName,
            ClosedBy = entry.AutoClosed ? "System (end of day)" : entry.EndShiftCashierName,
            Receipts = sales.Select(s => s.OrderId).Distinct().Count(),
            CashSales = sales.Where(s => s.IsCash).Sum(s => s.Amount),
            NonCashSales = sales.Where(s => !s.IsCash).Sum(s => s.Amount),
            Sales = sales.Select(s => new
            {
                s.OrderId,
                s.OrderNumber,
                s.PaidAt,
                s.Amount,
                s.PaymentMethod,
                s.IsCash,
                s.ChangeGiven,
                s.KeptChange,
                s.StaffId,
                RungUpBy = !string.IsNullOrWhiteSpace(s.StaffDisplayName) ? s.StaffDisplayName
                    : !string.IsNullOrWhiteSpace(s.StaffUsername) ? s.StaffUsername
                    : UnknownEmployee,
            }),
        });
    }

    // GET api-pos/starting-cash?locationId=&from=2026-10-01&to=2026-10-09   (manager only)
    [HttpGet]
    public async Task<IActionResult> GetAll(
        [FromQuery] int? locationId,
        [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to,
        CancellationToken cancellationToken)
    {
        if (RequireManager() is { } denied) return denied;

        // Close any past shift nobody ended, even if the background sweep hasn't run (e.g. the host slept).
        await _shiftAutoClose.CloseOverdueShiftsAsync(cancellationToken);

        // Branch managers are strictly limited to their own branch; super users see all with filtering.
        var user = HttpContext.GetCurrentUser();
        var isSuperUser = user?.IsSuperUser == true;

        var query = _db.StartingCashEntries.AsNoTracking().Include(s => s.Location).AsQueryable();

        if (!isSuperUser)
        {
            var assignedLocationIds = user?.LocationIds ?? Array.Empty<int>();
            if (locationId.HasValue && !assignedLocationIds.Contains(locationId.Value))
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "You do not have access to this location." });

            query = query.Where(entry => assignedLocationIds.Contains(entry.LocationId));
        }
        else if (locationId.HasValue)
        {
            query = query.Where(s => s.LocationId == locationId.Value);
        }

        if (from.HasValue) query = query.Where(s => s.BusinessDate >= from.Value);
        if (to.HasValue) query = query.Where(s => s.BusinessDate <= to.Value);

        var entries = await query
            .OrderByDescending(s => s.CreatedAt)
            .Take(500)
            .ToListAsync();

        // Closed shifts are recounted up to their end (a late-approved refund still lands in its shift);
        // open shifts are counted up to now, so the manager sees the running expected cash.
        var reconciledTotals = await ShiftCashCalculator.CalculateAsync(
            _db, entries.Select(entry => entry.Id).ToArray(), DateTime.UtcNow, cancellationToken);
        foreach (var entry in entries)
        {
            if (!reconciledTotals.TryGetValue(entry.Id, out var totals)) continue;
            entry.SuccessfulSalesAmount = totals.CashSales;
            entry.ApprovedRefundAmount = totals.CashRefunds;
            entry.CashTenderedAmount = totals.CashTendered;
            entry.ChangeGivenAmount = totals.ChangeGiven;
            entry.ExpectedCash = totals.ExpectedCash(entry.Amount);
        }

        IReadOnlyList<PortalPosUser> portalUsers;
        try
        {
            portalUsers = await _portalUserDirectory.ListEligiblePosUsersAsync(cancellationToken);
        }
        catch (PortalDirectoryNotConfiguredException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                message = "The read-only Enterprise Portal staff directory is not configured for api-pos.",
            });
        }

        var usersById = portalUsers.ToDictionary(user => user.Id, StringComparer.Ordinal);
        var usersByUsername = portalUsers.ToDictionary(user => user.Username, StringComparer.OrdinalIgnoreCase);

        return Ok(entries.Select(entry =>
        {
            var portalUser = usersById.GetValueOrDefault(entry.AuthUserId)
                ?? usersByUsername.GetValueOrDefault(entry.CashierName);
            var endShiftUser = entry.EndShiftAuthUserId is { Length: > 0 } endShiftUserId
                ? usersById.GetValueOrDefault(endShiftUserId)
                : null;
            var displayName = portalUser is null
                ? null
                : $"{portalUser.FirstName} {portalUser.LastName}".Trim();
            var endShiftDisplayName = endShiftUser is null
                ? null
                : $"{endShiftUser.FirstName} {endShiftUser.LastName}".Trim();
            return Map(entry,
                string.IsNullOrWhiteSpace(displayName) ? null : displayName,
                string.IsNullOrWhiteSpace(endShiftDisplayName) ? null : endShiftDisplayName,
                reconciledTotals.TryGetValue(entry.Id, out var totals) ? totals.NonCashSales : null,
                reconciledTotals.TryGetValue(entry.Id, out var kept) ? kept.KeptChange : null);
        }).ToList());
    }
}
