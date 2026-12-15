using System.Globalization;
using System.Text;
using Api.Contracts.Analytics;
using Applications.Interfaces;
using Applications.Manage;
using Applications.Services;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Applications.SalesReportSubmissions;

/// <summary>
/// When the daily Sales Summary is due (issue #64): every day at 10:00 PM Asia/Manila (14:00 UTC),
/// covering that Manila date from midnight up to, but excluding, the cutoff. Manila has no daylight
/// saving, so the cutoff is a fixed UTC time whatever the host's time zone.
/// </summary>
public static class SalesSummarySchedule
{
    public static readonly TimeSpan ManilaOffset = TimeSpan.FromHours(8);

    /// <summary>The cutoff's Manila time of day.</summary>
    public static readonly TimeOnly CutoffTime = new(22, 0);

    /// <summary>Missed dates older than this are not caught up after a long outage.</summary>
    public const int CatchUpDays = 7;

    /// <summary>Automatic retries of a failed or uncertain run, and the wait between them.</summary>
    public const int MaxAutomaticAttempts = 6;
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(10);

    public static DateOnly ManilaDate(DateTime utc) => DateOnly.FromDateTime(utc + ManilaOffset);

    /// <summary>The start of a Manila date, as UTC.</summary>
    public static DateTime Midnight(DateOnly date) =>
        DateTime.SpecifyKind(date.ToDateTime(TimeOnly.MinValue) - ManilaOffset, DateTimeKind.Utc);

    /// <summary>The exclusive cutoff of a Manila date (10:00 PM Manila), as UTC.</summary>
    public static DateTime Cutoff(DateOnly date) =>
        DateTime.SpecifyKind(date.ToDateTime(CutoffTime) - ManilaOffset, DateTimeKind.Utc);

    /// <summary>The latest Manila date whose cutoff has passed: 10:00 PM itself is due, 9:59 PM is not.</summary>
    public static DateOnly LatestDue(DateTime utcNow)
    {
        var today = ManilaDate(utcNow);
        return utcNow >= Cutoff(today) ? today : today.AddDays(-1);
    }

    /// <summary>The next cutoff strictly after now: the first run after the schedule is enabled.</summary>
    public static DateOnly NextRun(DateTime utcNow) => LatestDue(utcNow).AddDays(1);

    /// <summary>The next cutoff strictly after now on one of the selected weekdays (web-pos#164), or null when none is selected.</summary>
    public static DateOnly? NextRunOn(DateTime utcNow, int days)
    {
        var date = NextRun(utcNow);
        for (var i = 0; i < 7; i++, date = date.AddDays(1))
            if (ReportWeekdays.Includes(days, date)) return date;
        return null;
    }

    /// <summary>The report's inclusive end, as the Sales Report filter takes it: the last microsecond before the cutoff.</summary>
    public static DateTime InclusiveEnd(DateOnly date) => Cutoff(date).AddTicks(-TimeSpan.TicksPerMicrosecond);

    /// <summary>"December 7, 2026".</summary>
    public static string DateLabel(DateOnly date) => date.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture);

    /// <summary>"SR-20261207-AUTO": one reference per date, reused by every retry and worker.</summary>
    public static string Reference(DateOnly date) => $"SR-{date:yyyyMMdd}-AUTO";
}

/// <summary>Reads the Sales Summary with the General Manager's all-locations scope, for the scheduler.</summary>
public interface IScheduledSalesSummaryReader
{
    Task<SalesReportDto> ReadAsync(DateTime fromUtc, DateTime toUtcInclusive, CancellationToken cancellationToken);
}

/// <summary>
/// The same report calculation as the Sales Report page, with no signed-in user: AnalyticsService
/// then scopes to every branch, exactly as for a General Manager with All Locations selected.
/// </summary>
public sealed class AllLocationsSalesSummaryReader(PosDbContext db) : IScheduledSalesSummaryReader
{
    private sealed class NoUser : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get => null; set { } }
    }

    public Task<SalesReportDto> ReadAsync(DateTime fromUtc, DateTime toUtcInclusive, CancellationToken cancellationToken) =>
        new AnalyticsService(db, new NoUser()).GetSalesReportAsync(new AnalyticsFilterDto
        {
            DateFrom = fromUtc,
            DateTo = toUtcInclusive,
            LocationId = null,
        });
}

/// <summary>What one pass of the scheduler did, for the logs and the cron endpoint.</summary>
public sealed record ScheduledRunSummary(bool Enabled, string? LatestDue, IReadOnlyList<ScheduledSalesSummaryDto> Runs);

/// <summary>
/// Submits the all-locations Sales Summary to the configured owner every day at 10 PM Manila (issue #64).
/// The POS is the submitter: no person signs it. One row per Manila date (unique index) holds the
/// reference, the generated PDF and email, and the delivery state, so concurrent workers, restarts and
/// retries all send the same attachment under the same reference, and the mailer's reference check
/// turns a repeat after an ambiguous answer into the first message instead of a second copy.
/// </summary>
public sealed class ScheduledSalesSummaryService
{
    public const string SchedulerId = "pos-scheduler";
    public const string ScopeLabel = "All Locations";

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private readonly PosDbContext _db;
    private readonly IScheduledSalesSummaryReader _reader;
    private readonly IReportMailer _mailer;
    private readonly SalesReportSubmissionOptions _options;
    private readonly ILogger<ScheduledSalesSummaryService> _logger;
    private readonly TimeProvider _clock;
    private readonly Func<SalesReportPdfInput, byte[]> _render;

    public ScheduledSalesSummaryService(
        PosDbContext db,
        IScheduledSalesSummaryReader reader,
        IReportMailer mailer,
        SalesReportSubmissionOptions options,
        ILogger<ScheduledSalesSummaryService> logger,
        TimeProvider? clock = null,
        Func<SalesReportPdfInput, byte[]>? render = null)
    {
        _db = db;
        _reader = reader;
        _mailer = mailer;
        _options = options;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _render = render ?? SalesReportPdf.Render;
    }

    public bool Enabled => _options.ScheduleEnabled && _options.IsReady;

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    /// <summary>
    /// One pass: records every date that is due (from the first run after enablement, catching up
    /// missed dates), then generates and sends whatever is pending, failed or uncertain.
    /// </summary>
    public async Task<ScheduledRunSummary> RunDueAsync(CancellationToken cancellationToken = default)
    {
        if (!Enabled) return new(false, null, []);

        var now = Now;
        var latestDue = SalesSummarySchedule.LatestDue(now);
        await EnsureRowsAsync(now, latestDue, cancellationToken);

        var candidates = await _db.SalesReportSubmissions
            .Where(s => s.Source == SalesReportSubmissionSource.Scheduled && s.ScheduledFor <= latestDue &&
                        s.Status != SalesReportSubmissionStatus.Sent)
            .OrderBy(s => s.ScheduledFor)
            .ToListAsync(cancellationToken);

        var touched = new List<ScheduledSalesSummaryDto>();
        foreach (var row in candidates)
        {
            if (cancellationToken.IsCancellationRequested) break;
            if (!await ExpireStaleSendAsync(row, now) && !IsAutomaticallyRetryable(row, now)) continue;
            if (await ProcessAsync(row, cancellationToken)) touched.Add(ToDto(row));
        }

        return new(true, latestDue.ToString("yyyy-MM-dd", Invariant), touched);
    }

    /// <summary>A General Manager's "Try again": sends a failed or uncertain run now, whatever the automatic limits.</summary>
    public async Task<ScheduledSalesSummaryDto?> RetryAsync(DateOnly date, CancellationToken cancellationToken = default)
    {
        var row = await _db.SalesReportSubmissions.FirstOrDefaultAsync(
            s => s.Source == SalesReportSubmissionSource.Scheduled && s.ScheduledFor == date, cancellationToken);
        if (row is null) return null;

        await ExpireStaleSendAsync(row, Now);
        var due = date <= SalesSummarySchedule.LatestDue(Now);
        if (due && _options.IsReady &&
            row.Status is SalesReportSubmissionStatus.Failed or SalesReportSubmissionStatus.Uncertain or SalesReportSubmissionStatus.Pending)
            await ProcessAsync(row, cancellationToken);
        return ToDto(row);
    }

    /// <summary>The latest scheduled runs, newest first, for the General Manager's Sales Report page.</summary>
    public async Task<ScheduledSalesSummaryStatusDto> StatusAsync(int take = 14, CancellationToken cancellationToken = default)
    {
        var rows = await _db.SalesReportSubmissions
            .Where(s => s.Source == SalesReportSubmissionSource.Scheduled)
            .OrderByDescending(s => s.ScheduledFor)
            .Take(take)
            .ToListAsync(cancellationToken);
        foreach (var row in rows) await ExpireStaleSendAsync(row, Now);

        var days = await ManageSettingsService.ReportDaysAsync(_db, cancellationToken);
        var next = SalesSummarySchedule.NextRunOn(Now, days);
        return new ScheduledSalesSummaryStatusDto
        {
            Enabled = Enabled,
            Message = !Enabled
                ? !_options.ScheduleEnabled ? "The daily 10 PM Sales Summary is turned off on the server."
                : "The daily 10 PM Sales Summary is waiting for the email setup (owner address and mailer) on the server."
                : next is null ? "No days are selected in Manage → Settings → Reports, so nothing is submitted automatically."
                : null,
            Recipient = _options.HasRecipient ? _options.OwnerEmail : null,
            CutoffTime = "10:00 PM",
            TimeZone = "Asia/Manila",
            Scope = ScopeLabel,
            Days = [.. ReportWeekdays.ToDays(days).Select(d => d.ToString())],
            NextRunAt = next is { } date ? SalesSummarySchedule.Cutoff(date) : null,
            Runs = rows.Select(ToDto).ToList(),
        };
    }

    // ── Rows ──

    /// <summary>
    /// Records the dates that are due on a selected weekday (web-pos#164). Each Manila date is decided once, at
    /// its cutoff, with the days saved then: a day turned off before 10 PM is skipped for good, turning it back on
    /// later doesn't catch it up, and a date already recorded keeps going (and retrying) whatever changes after.
    /// </summary>
    private async Task EnsureRowsAsync(DateTime now, DateOnly latestDue, CancellationToken cancellationToken)
    {
        var days = await ManageSettingsService.ReportDaysAsync(_db, cancellationToken);
        await DropDeselectedFutureRowsAsync(latestDue, days, cancellationToken);

        var latest = await _db.SalesReportSubmissions
            .Where(s => s.Source == SalesReportSubmissionSource.Scheduled)
            .MaxAsync(s => s.ScheduledFor, cancellationToken);
        var decidedThrough = await _db.PosSettings.AsNoTracking()
            .Where(s => s.Id == 1).Select(s => s.ReportScheduleEvaluatedThrough).FirstOrDefaultAsync(cancellationToken);

        if (latest is null && decidedThrough is null)
        {
            // First pass after enablement: start with the next selected cutoff, never a date already past.
            if (SalesSummarySchedule.NextRunOn(now, days) is { } next) await InsertAsync(next, now, cancellationToken);
            await MarkDecidedAsync(latestDue, cancellationToken);
            return;
        }

        var first = new[] { latest, decidedThrough }.Max()!.Value.AddDays(1);
        var oldest = latestDue.AddDays(1 - SalesSummarySchedule.CatchUpDays);
        if (first < oldest)
        {
            _logger.LogWarning("Scheduled Sales Summary: skipping {Count} missed date(s) older than {Days} days.",
                oldest.DayNumber - first.DayNumber, SalesSummarySchedule.CatchUpDays);
            first = oldest;
        }
        for (var date = first; date <= latestDue; date = date.AddDays(1))
            if (ReportWeekdays.Includes(days, date)) await InsertAsync(date, now, cancellationToken);
        await MarkDecidedAsync(latestDue, cancellationToken);
    }

    /// <summary>A date not yet due that was recorded ahead (the first run) but whose weekday is now off: never attempted, so drop it.</summary>
    private async Task DropDeselectedFutureRowsAsync(DateOnly latestDue, int days, CancellationToken cancellationToken)
    {
        var ahead = await _db.SalesReportSubmissions
            .Where(s => s.Source == SalesReportSubmissionSource.Scheduled && s.ScheduledFor > latestDue &&
                        s.Status == SalesReportSubmissionStatus.Pending && s.Attempts == 0 && s.GeneratedAt == null)
            .ToListAsync(cancellationToken);
        var off = ahead.Where(s => !ReportWeekdays.Includes(days, s.ScheduledFor!.Value)).ToList();
        if (off.Count == 0) return;

        _db.SalesReportSubmissions.RemoveRange(off);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Scheduled Sales Summary: {Count} upcoming date(s) dropped; their weekday is no longer selected.", off.Count);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another worker dropped or claimed it first.
            foreach (var row in off) _db.Entry(row).State = EntityState.Detached;
        }
    }

    /// <summary>Remembers the latest date decided, so a weekday switched on afterwards never sends a past date.</summary>
    private async Task MarkDecidedAsync(DateOnly latestDue, CancellationToken cancellationToken)
    {
        var settings = await _db.PosSettings.FirstOrDefaultAsync(s => s.Id == 1, cancellationToken);
        if (settings is null)
        {
            settings = new PosSetting();
            _db.PosSettings.Add(settings);
        }
        if (settings.ReportScheduleEvaluatedThrough is { } through && through >= latestDue) return;

        settings.ReportScheduleEvaluatedThrough = latestDue;
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException)
        {
            // Another worker wrote it (or created the row) first; the next pass reads theirs.
            _db.Entry(settings).State = EntityState.Detached;
        }
    }

    private async Task InsertAsync(DateOnly date, DateTime now, CancellationToken cancellationToken)
    {
        if (await _db.SalesReportSubmissions.AnyAsync(s => s.ScheduledFor == date, cancellationToken)) return;

        var from = SalesSummarySchedule.Midnight(date);
        var row = new SalesReportSubmission
        {
            SubmissionId = Guid.NewGuid(),
            ConfirmationKey = Guid.NewGuid(),
            Reference = SalesSummarySchedule.Reference(date),
            Source = SalesReportSubmissionSource.Scheduled,
            ScheduledFor = date,
            CutoffAt = SalesSummarySchedule.Cutoff(date),
            SignerPortalUserId = SchedulerId,
            SignerName = SalesReportPdf.AutomaticLabel,
            SignerRole = "POS",
            SignedAt = now,
            PeriodFrom = from,
            PeriodTo = SalesSummarySchedule.InclusiveEnd(date),
            LocationId = null,
            ScopeLabel = ScopeLabel,
            ReportType = ReportAccess.SalesSummary,
            Recipient = _options.OwnerEmail!,
            Subject = Subject(date),
            FileName = FileName(date),
            Status = SalesReportSubmissionStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now,
            Version = Guid.NewGuid(),
        };
        _db.SalesReportSubmissions.Add(row);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            _logger.LogInformation("Scheduled Sales Summary {Reference} recorded for {Date}.", row.Reference, date);
        }
        catch (DbUpdateException ex) when (IsDuplicate(ex))
        {
            // Another worker recorded this date first: use its row.
            _db.Entry(row).State = EntityState.Detached;
        }
    }

    private static bool IsAutomaticallyRetryable(SalesReportSubmission row, DateTime now) => row.Status switch
    {
        SalesReportSubmissionStatus.Pending => true,
        SalesReportSubmissionStatus.Failed or SalesReportSubmissionStatus.Uncertain =>
            row.Attempts < SalesSummarySchedule.MaxAutomaticAttempts &&
            (row.LastAttemptAt is not { } last || now - last >= SalesSummarySchedule.RetryDelay),
        _ => false,
    };

    // ── One attempt ──

    /// <summary>Claims the row, generates the PDF once, then sends it. False if another worker had it.</summary>
    private async Task<bool> ProcessAsync(SalesReportSubmission row, CancellationToken cancellationToken)
    {
        if (row.Status == SalesReportSubmissionStatus.Sending || row.Status == SalesReportSubmissionStatus.Sent) return false;

        var now = Now;
        row.Status = SalesReportSubmissionStatus.Sending;
        row.Attempts++;
        row.LastAttemptAt = now;
        row.ErrorCode = null;
        row.Error = null;
        row.UpdatedAt = now;
        row.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(row).ReloadAsync(CancellationToken.None);
            return false;
        }

        if (row.Pdf is null || row.Body is null)
        {
            if (!await GenerateAsync(row, cancellationToken)) return true;
        }

        _logger.LogInformation("Scheduled Sales Summary {Reference}: attempt {Attempt}.", row.Reference, row.Attempts);
        var result = await _mailer.SendAsync(new OutgoingEmail(
            row.Recipient, row.Subject, row.Body!, row.FileName, SalesReportPdf.ContentType, row.Pdf!, row.Reference), CancellationToken.None);

        now = Now;
        switch (result.Outcome)
        {
            case SendOutcome.Accepted:
                row.Status = SalesReportSubmissionStatus.Sent;
                row.GmailMessageId = result.MessageId;
                row.SentAt = now;
                row.Pdf = null;
                row.Body = null;
                break;
            case SendOutcome.Failed:
                row.Status = SalesReportSubmissionStatus.Failed;
                row.ErrorCode = result.ErrorCode;
                row.Error = Truncate(result.Error ?? "The email was not sent.", 500);
                break;
            default:
                row.Status = SalesReportSubmissionStatus.Uncertain;
                row.ErrorCode = result.ErrorCode;
                row.Error = Truncate(result.Error ?? "It is not known whether the email was sent.", 500);
                break;
        }
        row.UpdatedAt = now;
        row.Version = Guid.NewGuid();
        await _db.SaveChangesAsync(CancellationToken.None);

        _logger.LogInformation("Scheduled Sales Summary {Reference}: {Status}{Code}.",
            row.Reference, row.Status, row.ErrorCode is null ? "" : $" ({row.ErrorCode})");
        return true;
    }

    /// <summary>
    /// Reads the report and renders the PDF, then stores both with the email before anything is sent.
    /// A read or render failure is recorded as Failed and nothing is sent, never an empty report.
    /// </summary>
    private async Task<bool> GenerateAsync(SalesReportSubmission row, CancellationToken cancellationToken)
    {
        var date = row.ScheduledFor!.Value;
        var cutoff = row.CutoffAt ?? SalesSummarySchedule.Cutoff(date);

        SalesReportDto report;
        try
        {
            report = await _reader.ReadAsync(row.PeriodFrom, row.PeriodTo, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError("Scheduled Sales Summary {Reference}: the report could not be read ({ExceptionType}).", row.Reference, ex.GetType().Name);
            await FailAsync(row, "report_failed", "The Sales Summary could not be read from the database, so nothing was sent.");
            return false;
        }
        catch (OperationCanceledException)
        {
            await FailAsync(row, "report_failed", "The run stopped before the Sales Summary was read, so nothing was sent.");
            return false;
        }

        var now = Now;
        var dateLabel = SalesSummarySchedule.DateLabel(date);
        byte[] pdf;
        try
        {
            pdf = _render(PdfInput(report, date, now, row.Reference));
        }
        catch (Exception ex)
        {
            _logger.LogError("Scheduled Sales Summary {Reference}: the PDF could not be rendered ({ExceptionType}).", row.Reference, ex.GetType().Name);
            await FailAsync(row, "render_failed", "The Sales Summary PDF could not be generated, so nothing was sent.");
            return false;
        }

        row.Fingerprint = report.Fingerprint;
        row.Transactions = report.Current.Transactions;
        row.GrossSales = report.Current.GrossSales;
        row.NetSales = report.Current.NetSales;
        row.Subject = Subject(date);
        row.FileName = FileName(date);
        row.Recipient = _options.OwnerEmail!;
        row.Body = Body(report, date, cutoff, now, row.Reference, row.FileName);
        row.Pdf = pdf;
        row.GeneratedAt = now;
        row.UpdatedAt = now;
        row.Version = Guid.NewGuid();
        // Stored before the mailer sees it: every later attempt sends these same bytes.
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Scheduled Sales Summary {Reference} generated for {Date}.", row.Reference, dateLabel);
        return true;
    }

    private async Task FailAsync(SalesReportSubmission row, string code, string message)
    {
        row.Status = SalesReportSubmissionStatus.Failed;
        row.ErrorCode = code;
        row.Error = message;
        row.UpdatedAt = Now;
        row.Version = Guid.NewGuid();
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<bool> ExpireStaleSendAsync(SalesReportSubmission row, DateTime now)
    {
        if (row.Status != SalesReportSubmissionStatus.Sending) return false;
        if (now - row.UpdatedAt < SalesReportSubmissionService.StaleSend) return false;

        // A worker stopped mid-send (a restart, say). The mailer's reference check makes a resend safe.
        row.Status = row.Pdf is null ? SalesReportSubmissionStatus.Failed : SalesReportSubmissionStatus.Uncertain;
        row.ErrorCode = row.Pdf is null ? "report_failed" : SendErrors.Timeout;
        row.Error = row.Pdf is null
            ? "The run stopped before the Sales Summary was generated, so nothing was sent."
            : "The send was interrupted before Gmail answered, so it is not known whether the email was sent.";
        row.UpdatedAt = now;
        row.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            return IsAutomaticallyRetryable(row, now);
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(row).ReloadAsync(CancellationToken.None);
            return false;
        }
    }

    // ── Content ──

    public static SalesReportPdfInput PdfInput(SalesReportDto report, DateOnly date, DateTime generatedAtUtc, string reference) =>
        new(report, SalesSummarySchedule.DateLabel(date), ScopeLabel, ShowBranches: true,
            SignerName: SalesReportPdf.AutomaticLabel, SignerRole: "POS", SignedAtUtc: generatedAtUtc,
            SignaturePng: [], Reference: reference, AutomaticCutoffUtc: SalesSummarySchedule.Cutoff(date));

    public static string Subject(DateOnly date) =>
        $"[Auto-submitted] Sales Summary | {ScopeLabel} | {SalesSummarySchedule.DateLabel(date)}";

    public static string FileName(DateOnly date) => $"Sales-Summary_All-Locations_{date:yyyy-MM-dd}.pdf";

    public static string Body(SalesReportDto report, DateOnly date, DateTime cutoffUtc, DateTime generatedAtUtc, string reference, string fileName)
    {
        var dateLabel = SalesSummarySchedule.DateLabel(date);
        var cutoff = SalesReportPdf.CutoffTime(cutoffUtc);
        var body = new StringBuilder();
        body.AppendLine($"The POS automatically submitted the attached Sales Summary for all locations for {dateLabel}. " +
                        $"It covers activity from midnight up to the {cutoff} cutoff, Manila time.");
        body.AppendLine();
        body.AppendLine($"Report date: {dateLabel}");
        body.AppendLine($"Scope: {ScopeLabel}");
        body.AppendLine($"Reporting window: 12:00 AM up to, but excluding, {cutoff} (Asia/Manila)");
        body.AppendLine($"Transactions: {report.Current.Transactions.ToString("#,##0", Invariant)}");
        body.AppendLine($"Gross sales: {Php(report.Current.GrossSales)}");
        body.AppendLine($"Net sales: {Php(report.Current.NetSales)}");
        body.AppendLine();
        body.AppendLine($"Submitted by: {SalesReportPdf.AutomaticLabel} (no personal signature)");
        body.AppendLine($"Generated on: {SalesReportPdf.ManilaTime(generatedAtUtc)} (Asia/Manila)");
        body.AppendLine($"Submission reference: {reference}");
        body.AppendLine($"Attachment: {fileName}");
        body.AppendLine();
        body.AppendLine($"This is an evening snapshot. Activity after {cutoff} still belongs to {dateLabel} in the full-day Sales Summary.");
        return body.ToString();
    }

    private static string Php(decimal amount) =>
        amount < 0 ? $"-PHP {(-amount).ToString("#,##0.00", Invariant)}" : $"PHP {amount.ToString("#,##0.00", Invariant)}";

    private static ScheduledSalesSummaryDto ToDto(SalesReportSubmission row) => new()
    {
        ReportDate = row.ScheduledFor!.Value.ToString("yyyy-MM-dd", Invariant),
        DateLabel = SalesSummarySchedule.DateLabel(row.ScheduledFor!.Value),
        CutoffAt = row.CutoffAt ?? SalesSummarySchedule.Cutoff(row.ScheduledFor!.Value),
        Reference = row.Reference,
        Status = row.Status,
        Attempts = row.Attempts,
        LastAttemptAt = row.LastAttemptAt,
        GeneratedAt = row.GeneratedAt,
        SentAt = row.SentAt,
        Transactions = row.GeneratedAt is null ? null : row.Transactions,
        NetSales = row.GeneratedAt is null ? null : row.NetSales,
        ErrorCode = row.ErrorCode,
        Error = row.Error,
    };

    private static bool IsDuplicate(DbUpdateException exception) =>
        exception.InnerException is Npgsql.PostgresException { SqlState: "23505" };

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}

/// <summary>Runs the scheduler every minute while the API is awake (the GitHub workflow wakes a sleeping one).</summary>
public sealed class ScheduledSalesSummaryBackgroundService(IServiceProvider services, ILogger<ScheduledSalesSummaryBackgroundService> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(InitialDelay, stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = services.CreateScope();
                await scope.ServiceProvider.GetRequiredService<ScheduledSalesSummaryService>().RunDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError("Scheduled Sales Summary pass failed ({ExceptionType}).", ex.GetType().Name);
            }

            if (!await Wait(stoppingToken)) break;
        }
    }

    private static async Task<bool> Wait(CancellationToken stoppingToken)
    {
        try { await Task.Delay(Interval, stoppingToken); return true; }
        catch (OperationCanceledException) { return false; }
    }
}
