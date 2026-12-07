using System.Globalization;
using System.Text;
using Api.Contracts.Analytics;
using Api.Middlewares;
using Applications.Interfaces;
using Applications.Services;
using Applications.StockLosses;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Applications.SalesReportSubmissions;

/// <summary>An HTTP status and the body to answer with.</summary>
/// <summary>RetryAfterSeconds is set on a 429 and becomes the Retry-After header.</summary>
public sealed record SubmissionResponse(int StatusCode, object Body, int? RetryAfterSeconds = null);

/// <summary>
/// Emails a signed Sales Report to the configured owner (issue #30). A Manager or General Manager
/// signs the report they reviewed; the server rechecks their role and branch scope, rebuilds the
/// report, refuses it if the figures changed, renders the PDF and sends one copy through the Gmail mailer.
/// Each confirmation is one row: repeats return that row instead of sending again, and a delivery
/// Gmail never confirmed is only resent when the signer explicitly asks.
/// </summary>
public sealed class SalesReportSubmissionService
{
    /// <summary>A send still marked in progress after this long has lost its request (a restart, say).</summary>
    public static readonly TimeSpan StaleSend = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Issue #66: one new manual send per signer in this many seconds (override with
    /// RATE_LIMIT_POLICY_REPORT_SEND_WINDOW_SECONDS). Retries of one confirmation never count; the scheduled
    /// Sales Summary doesn't go through here.
    /// </summary>
    public const int DefaultSendCooldownSeconds = 30;

    private static readonly HashSet<string> SignerRoles = new(StringComparer.Ordinal)
    {
        "Manager",
        "POS Manager",
        "General Manager",
    };

    private const string GeneralManagerRole = "General Manager";
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private readonly PosDbContext _db;
    private readonly IAnalyticsService _analytics;
    private readonly IReportMailer _mailer;
    private readonly SalesReportSubmissionOptions _options;
    private readonly IHttpContextAccessor _accessor;
    private readonly ILogger<SalesReportSubmissionService> _logger;
    private readonly TimeProvider _clock;
    private readonly IRateLimitStore? _limits;
    private readonly RateLimitOptions _limitOptions;

    public SalesReportSubmissionService(
        PosDbContext db,
        IAnalyticsService analytics,
        IReportMailer mailer,
        SalesReportSubmissionOptions options,
        IHttpContextAccessor accessor,
        ILogger<SalesReportSubmissionService> logger,
        TimeProvider? clock = null,
        IRateLimitStore? limits = null,
        RateLimitOptions? limitOptions = null)
    {
        _limits = limits;
        _limitOptions = limitOptions ?? new RateLimitOptions();
        _db = db;
        _analytics = analytics;
        _mailer = mailer;
        _options = options;
        _accessor = accessor;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Managers and General Managers sign and submit; nobody else (the owner receives).</summary>
    public static bool MaySubmit(CurrentUserContext? user) => user?.Role is { } role && SignerRoles.Contains(role);

    public SubmissionResponse Settings()
    {
        if (Denied() is { } denied) return denied;
        return new(StatusCodes.Status200OK, new SalesReportSubmissionSettingsDto
        {
            Ready = _options.IsReady,
            Recipient = _options.HasRecipient ? _options.OwnerEmail : null,
            Message = NotConfiguredMessage(),
        });
    }

    public async Task<SubmissionResponse> StatusAsync(Guid confirmationKey, CancellationToken cancellationToken = default)
    {
        if (Denied() is { } denied) return denied;
        var user = CurrentUser()!;
        var row = await _db.SalesReportSubmissions.FirstOrDefaultAsync(s => s.ConfirmationKey == confirmationKey, cancellationToken);
        if (row is null || row.SignerPortalUserId != SignerId(user))
            return Error(StatusCodes.Status404NotFound, "not_found", "No submission was found for this confirmation.");

        await ExpireStaleSendAsync(row);
        return new(StatusCodes.Status200OK, ToDto(row));
    }

    public async Task<SubmissionResponse> SubmitAsync(SubmitSalesReportDto request, CancellationToken cancellationToken = default)
    {
        if (Denied() is { } denied) return denied;
        var user = CurrentUser()!;
        if (request.ConfirmationKey == Guid.Empty)
            return Error(StatusCodes.Status400BadRequest, "invalid", "The confirmation is missing. Close the dialog and sign again.");

        var existing = await _db.SalesReportSubmissions.FirstOrDefaultAsync(s => s.ConfirmationKey == request.ConfirmationKey, cancellationToken);
        if (existing is not null) return await ResumeAsync(existing, user, request.ResendUncertain);

        if (!_options.IsReady)
            return Error(StatusCodes.Status503ServiceUnavailable, SendErrors.NotConfigured, NotConfiguredMessage()!);

        if (request.DateFrom is not { } from || request.DateTo is not { } to)
            return Error(StatusCodes.Status400BadRequest, "invalid", "Pick a period with a start and an end date before submitting.");
        if (from > to)
            return Error(StatusCodes.Status400BadRequest, "invalid", "The period ends before it starts.");

        var reportKey = string.IsNullOrWhiteSpace(request.Report) ? ReportAccess.SalesSummary : request.Report.Trim().ToLowerInvariant();
        if (!ReportAccess.All.Contains(reportKey))
            return Error(StatusCodes.Status400BadRequest, "invalid", "That report can't be submitted.");
        if (reportKey == ReportAccess.Overview)
            return Error(StatusCodes.Status400BadRequest, "invalid", "The Retail Overview can't be submitted; submit the detail reports instead.");
        if (reportKey == ReportAccess.DailySales && request.LocationId is null)
            return Error(StatusCodes.Status400BadRequest, "invalid", "Daily Sales is for one branch: pick a branch before submitting.");

        // Branch scope, rechecked here whatever the page allowed.
        var isGeneralManager = user.Role == GeneralManagerRole;
        string scopeLabel;
        string? scopeDetail = null;
        if (request.LocationId is { } locationId)
        {
            var location = await _db.Locations.AsNoTracking().FirstOrDefaultAsync(l => l.LocationId == locationId, cancellationToken);
            if (location is null)
                return Error(StatusCodes.Status404NotFound, "not_found", "That branch does not exist.");
            if (!isGeneralManager && !user.LocationIds.Contains(locationId))
                return Error(StatusCodes.Status403Forbidden, "forbidden", "You can only submit reports for the branches you are assigned to.");
            scopeLabel = location.LocationName;
        }
        else if (isGeneralManager)
        {
            scopeLabel = "All branches";
            scopeDetail = "All branches (consolidated)";
        }
        else
        {
            if (user.LocationIds.Length == 0)
                return Error(StatusCodes.Status403Forbidden, "forbidden", "You are not assigned to a branch, so there is no report to submit.");
            var names = await _db.Locations.AsNoTracking()
                .Where(l => user.LocationIds.Contains(l.LocationId))
                .OrderBy(l => l.LocationName)
                .Select(l => l.LocationName)
                .ToListAsync(cancellationToken);
            scopeLabel = names.Count == 1 ? names[0] : "All assigned branches";
            scopeDetail = names.Count == 1 ? null : $"All assigned branches (consolidated): {string.Join(", ", names)}";
        }

        var (signature, signatureError) = SignatureImage.Parse(request.Signature);
        if (signature is null)
            return Error(StatusCodes.Status400BadRequest, "signature", signatureError!);

        // A genuinely new send (an existing confirmation was answered above): one per signer per cooldown.
        if (await NewSendCooldownAsync(user, request.ConfirmationKey, cancellationToken) is { } wait) return wait;

        if (reportKey != ReportAccess.SalesSummary)
            return await SubmitSpecializedAsync(request, reportKey, user, from, to, scopeLabel, scopeDetail, signature, cancellationToken);

        var report = await _analytics.GetSalesReportAsync(new AnalyticsFilterDto
        {
            DateFrom = from,
            DateTo = to,
            LocationId = request.LocationId,
        });
        if (!string.Equals(report.Fingerprint, request.Fingerprint, StringComparison.Ordinal))
        {
            return new(StatusCodes.Status409Conflict, new
            {
                code = "report_changed",
                message = "The report's figures changed after you opened it. Review the updated report, then sign and submit again.",
                fingerprint = report.Fingerprint,
            });
        }

        var now = _clock.GetUtcNow().UtcDateTime;
        var id = Guid.NewGuid();
        var signerName = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName!;
        var signerRole = user.Role == "POS Manager" ? "Manager" : user.Role!;
        var period = PeriodLabel(from, to);
        var reference = $"SR-{SalesReportPdf.ToManila(now):yyyyMMdd}-{id.ToString("N")[..6].ToUpperInvariant()}";
        var fileName = $"Sales-Report_{Slug(scopeLabel)}_{SalesReportPdf.ToManila(from):yyyy-MM-dd}_{SalesReportPdf.ToManila(to):yyyy-MM-dd}.pdf";

        byte[] pdf;
        try
        {
            pdf = SalesReportPdf.Render(new SalesReportPdfInput(
                report, period, scopeLabel, ShowBranches: report.ByBranch.Count > 1 || request.LocationId is null,
                signerName, signerRole, now, signature, reference));
        }
        catch (QuestPDF.Drawing.Exceptions.DocumentComposeException)
        {
            // SignatureImage checks the PNG's structure; the renderer also checks its checksums.
            return Error(StatusCodes.Status400BadRequest, "signature", "The signature could not be read. Sign again.");
        }

        var row = new SalesReportSubmission
        {
            SubmissionId = id,
            ConfirmationKey = request.ConfirmationKey,
            Reference = reference,
            SignerPortalUserId = SignerId(user),
            SignerName = Truncate(signerName, 200),
            SignerRole = Truncate(signerRole, 50),
            SignedAt = now,
            PeriodFrom = from,
            PeriodTo = to,
            LocationId = request.LocationId,
            ScopeLabel = Truncate(scopeLabel, 300),
            ReportType = ReportAccess.SalesSummary,
            Fingerprint = report.Fingerprint,
            Transactions = report.Current.Transactions,
            GrossSales = report.Current.GrossSales,
            NetSales = report.Current.NetSales,
            Recipient = _options.OwnerEmail!,
            Subject = Truncate($"Signed POS Sales Report | {scopeLabel} | {period}", 300),
            FileName = Truncate(fileName, 200),
            Pdf = pdf,
            Body = Body(report, period, scopeLabel, scopeDetail, signerName, signerRole, now, reference, fileName),
            Status = SalesReportSubmissionStatus.Sending,
            Attempts = 1,
            CreatedAt = now,
            UpdatedAt = now,
            Version = Guid.NewGuid(),
        };
        _db.SalesReportSubmissions.Add(row);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex) when (IsDuplicateConfirmation(ex))
        {
            // Another request for this confirmation got there first: answer with its row, send nothing.
            _db.Entry(row).State = EntityState.Detached;
            var winner = await _db.SalesReportSubmissions.FirstAsync(s => s.ConfirmationKey == request.ConfirmationKey, CancellationToken.None);
            return await ResumeAsync(winner, user, resendUncertain: false);
        }

        _logger.LogInformation("Sales report submission {Reference} created; sending to the configured owner.", reference);
        return await SendAsync(row);
    }

    // The specialized reports (issue #57): rebuilt with the signer's own access, checked against the
    // fingerprint they reviewed, rendered as a signed PDF and sent the same way as the Sales Report.
    private async Task<SubmissionResponse> SubmitSpecializedAsync(
        SubmitSalesReportDto request, string reportKey, CurrentUserContext user, DateTime from, DateTime to,
        string scopeLabel, string? scopeDetail, byte[] signature, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var signerName = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName!;
        var signerRole = user.Role == "POS Manager" ? "Manager" : user.Role!;
        var filter = new AnalyticsFilterDto { DateFrom = from, DateTo = to, LocationId = request.LocationId };

        ReportPdfDocument document;
        ReportScopeDto scope;
        (int Transactions, decimal Gross, decimal Net) figures = (0, 0, 0);
        try
        {
            switch (reportKey)
            {
                case ReportAccess.DailySales:
                    var daily = await _analytics.GetDailySalesAsync(DateOnly.FromDateTime(SalesReportPdf.ToManila(from)), request.LocationId, cancellationToken);
                    (document, scope) = (RetailReportPdf.Daily(daily, signerName), daily.Scope);
                    figures = (daily.Totals.Transactions, daily.Totals.GrossSales, daily.Totals.NetSales);
                    break;
                case ReportAccess.ProductPerformance:
                    var products = await _analytics.GetProductPerformanceAsync(filter, cancellationToken);
                    (document, scope) = (RetailReportPdf.Products(products, signerName), products.Scope);
                    figures = (0, products.Rows.Sum(r => r.GrossSales), products.Totals.NetSales);
                    break;
                case ReportAccess.Inventory:
                    var inventory = await _analytics.GetInventoryAsync(filter, cancellationToken);
                    (document, scope) = (RetailReportPdf.Inventory(inventory, signerName), inventory.Scope);
                    break;
                case ReportAccess.EmployeePerformance:
                    var employees = await _analytics.GetEmployeePerformanceAsync(filter, cancellationToken);
                    (document, scope) = (RetailReportPdf.EmployeePerformance(employees, signerName), employees.Scope);
                    figures = (employees.TotalTransactions, 0, employees.TotalNetSales);
                    break;
                case ReportAccess.Exceptions:
                    var exceptions = await _analytics.GetExceptionsAsync(filter, request.EventType, request.EventStatus, cancellationToken);
                    (document, scope) = (RetailReportPdf.Exceptions(exceptions, signerName), exceptions.Scope);
                    break;
                default:
                    return Error(StatusCodes.Status400BadRequest, "invalid", "That report can't be submitted.");
            }
        }
        catch (ReportAccessException ex)
        {
            return Error(ex.StatusCode, ex.StatusCode == StatusCodes.Status403Forbidden ? "forbidden" : "invalid", ex.Message);
        }

        if (!string.Equals(scope.Fingerprint, request.Fingerprint, StringComparison.Ordinal))
        {
            return new(StatusCodes.Status409Conflict, new
            {
                code = "report_changed",
                message = "The report's figures changed after you opened it. Review the updated report, then sign and submit again.",
                fingerprint = scope.Fingerprint,
            });
        }

        var id = Guid.NewGuid();
        var title = scope.Title;
        var period = PeriodLabel(from, to);
        var reference = $"SR-{SalesReportPdf.ToManila(now):yyyyMMdd}-{id.ToString("N")[..6].ToUpperInvariant()}";
        var fileName = reportKey == ReportAccess.DailySales
            ? $"{Slug(title)}_{Slug(scopeLabel)}_{SalesReportPdf.ToManila(from):yyyy-MM-dd}.pdf"
            : $"{Slug(title)}_{Slug(scopeLabel)}_{SalesReportPdf.ToManila(from):yyyy-MM-dd}_{SalesReportPdf.ToManila(to):yyyy-MM-dd}.pdf";
        document = document with { Details = document.Details.Select(d => d.Label == "Prepared by" ? (d.Label, $"{signerName} ({signerRole})") : d).ToList() };

        byte[] pdf;
        try
        {
            pdf = RetailReportPdf.Render(new RetailReportPdfInput(document, period, scopeLabel, signerName, signerRole, now, signature, reference));
        }
        catch (QuestPDF.Drawing.Exceptions.DocumentComposeException)
        {
            return Error(StatusCodes.Status400BadRequest, "signature", "The signature could not be read. Sign again.");
        }

        var body = new StringBuilder();
        body.AppendLine("Hello,");
        body.AppendLine();
        body.AppendLine($"{signerName} has signed and submitted the POS {title} report below. The signed PDF ({fileName}) is attached.");
        body.AppendLine();
        body.AppendLine($"{(reportKey == ReportAccess.DailySales ? "Business day" : "Report period")}: {period}");
        body.AppendLine($"Branch: {scopeDetail ?? scopeLabel}");
        foreach (var (label, value) in document.Figures)
            body.AppendLine($"{label}: {value.Replace("₱", "PHP ")}");
        body.AppendLine();
        body.AppendLine($"Signed by: {signerName} ({signerRole})");
        body.AppendLine($"Signed on: {SalesReportPdf.ManilaTime(now)} (Asia/Manila)");
        body.AppendLine($"Submission reference: {reference}");
        body.AppendLine();
        body.AppendLine("These figures are taken from the signed report. See the attachment for the full detail and notes.");
        body.AppendLine();
        body.AppendLine($"Sent automatically by {SalesReportPdf.CompanyName} POS.");

        var row = new SalesReportSubmission
        {
            SubmissionId = id,
            ConfirmationKey = request.ConfirmationKey,
            Reference = reference,
            SignerPortalUserId = SignerId(user),
            SignerName = Truncate(signerName, 200),
            SignerRole = Truncate(signerRole, 50),
            SignedAt = now,
            PeriodFrom = from,
            PeriodTo = to,
            LocationId = request.LocationId,
            ScopeLabel = Truncate(scopeLabel, 300),
            ReportType = reportKey,
            Fingerprint = scope.Fingerprint,
            Transactions = figures.Transactions,
            GrossSales = figures.Gross,
            NetSales = figures.Net,
            Recipient = _options.OwnerEmail!,
            Subject = Truncate($"Signed POS {title} | {scopeLabel} | {period}", 300),
            FileName = Truncate(fileName, 200),
            Pdf = pdf,
            Body = body.ToString(),
            Status = SalesReportSubmissionStatus.Sending,
            Attempts = 1,
            CreatedAt = now,
            UpdatedAt = now,
            Version = Guid.NewGuid(),
        };
        _db.SalesReportSubmissions.Add(row);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex) when (IsDuplicateConfirmation(ex))
        {
            _db.Entry(row).State = EntityState.Detached;
            var winner = await _db.SalesReportSubmissions.FirstAsync(s => s.ConfirmationKey == request.ConfirmationKey, CancellationToken.None);
            return await ResumeAsync(winner, user, resendUncertain: false);
        }

        _logger.LogInformation("{Report} submission {Reference} created; sending to the configured owner.", reportKey, reference);
        return await SendAsync(row);
    }

    private async Task<SubmissionResponse> ResumeAsync(SalesReportSubmission row, CurrentUserContext user, bool resendUncertain)
    {
        if (row.SignerPortalUserId != SignerId(user))
            return Error(StatusCodes.Status409Conflict, "conflict", "This confirmation belongs to another signer. Close the dialog and sign again.");

        await ExpireStaleSendAsync(row);
        var retry = row.Status == SalesReportSubmissionStatus.Failed ||
                    (row.Status == SalesReportSubmissionStatus.Uncertain && resendUncertain);
        if (!retry || row.Pdf is null || row.Body is null)
            return new(row.Status == SalesReportSubmissionStatus.Sending ? StatusCodes.Status202Accepted : StatusCodes.Status200OK, ToDto(row));

        if (!_options.IsReady)
            return Error(StatusCodes.Status503ServiceUnavailable, SendErrors.NotConfigured, NotConfiguredMessage()!);

        // Claim the send: if another request changed the row first, report its state instead.
        row.Status = SalesReportSubmissionStatus.Sending;
        row.Attempts++;
        row.ErrorCode = null;
        row.Error = null;
        row.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        row.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(row).ReloadAsync(CancellationToken.None);
            return new(StatusCodes.Status202Accepted, ToDto(row));
        }

        _logger.LogInformation("Sales report submission {Reference}: attempt {Attempt}.", row.Reference, row.Attempts);
        return await SendAsync(row);
    }

    private async Task<SubmissionResponse> SendAsync(SalesReportSubmission row)
    {
        // Once the send has started it runs to an answer even if the browser goes away, so the
        // stored state is always what Gmail said.
        var result = await _mailer.SendAsync(new OutgoingEmail(
            row.Recipient, row.Subject, row.Body!, row.FileName, SalesReportPdf.ContentType, row.Pdf!, row.Reference), CancellationToken.None);

        var now = _clock.GetUtcNow().UtcDateTime;
        switch (result.Outcome)
        {
            case SendOutcome.Accepted:
                row.Status = SalesReportSubmissionStatus.Sent;
                row.GmailMessageId = result.MessageId;
                row.SentAt = now;
                row.ErrorCode = null;
                row.Error = null;
                // The owner has it; nothing more to resend.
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

        _logger.LogInformation("Sales report submission {Reference}: {Status}{Code}.",
            row.Reference, row.Status, row.ErrorCode is null ? "" : $" ({row.ErrorCode})");
        return new(StatusCodes.Status200OK, ToDto(row));
    }

    private async Task ExpireStaleSendAsync(SalesReportSubmission row)
    {
        if (row.Status != SalesReportSubmissionStatus.Sending) return;
        if (_clock.GetUtcNow().UtcDateTime - row.UpdatedAt < StaleSend) return;

        row.Status = SalesReportSubmissionStatus.Uncertain;
        row.ErrorCode = SendErrors.Timeout;
        row.Error = "The send was interrupted before Gmail answered, so it is not known whether the email was sent.";
        row.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        row.Version = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(row).ReloadAsync(CancellationToken.None);
        }
    }

    // ── Message ──

    internal static string Body(SalesReportDto report, string period, string scopeLabel, string? scopeDetail,
        string signerName, string signerRole, DateTime signedAtUtc, string reference, string fileName)
    {
        var body = new StringBuilder();
        body.AppendLine("Hello,");
        body.AppendLine();
        body.AppendLine($"{signerName} has signed and submitted the POS Sales Report below. The signed PDF ({fileName}) is attached.");
        body.AppendLine();
        body.AppendLine($"Report period: {period}");
        body.AppendLine($"Branch: {scopeDetail ?? scopeLabel}");
        body.AppendLine($"Transactions: {report.Current.Transactions.ToString("#,##0", Invariant)}");
        body.AppendLine($"Gross sales: {Php(report.Current.GrossSales)}");
        body.AppendLine($"Net sales: {Php(report.Current.NetSales)}");
        body.AppendLine();
        body.AppendLine($"Signed by: {signerName} ({signerRole})");
        body.AppendLine($"Signed on: {SalesReportPdf.ManilaTime(signedAtUtc)} (Asia/Manila)");
        body.AppendLine($"Submission reference: {reference}");
        body.AppendLine();
        body.AppendLine("These totals are taken from the signed report. See the attachment for the full breakdown and notes.");
        body.AppendLine();
        body.AppendLine($"Sent automatically by {SalesReportPdf.CompanyName} POS.");
        return body.ToString();
    }

    private static string Php(decimal amount) =>
        amount < 0 ? $"-PHP {(-amount).ToString("#,##0.00", Invariant)}" : $"PHP {amount.ToString("#,##0.00", Invariant)}";

    /// <summary>Inclusive Manila dates, e.g. "1–30 Nov 2026", "28 Nov – 4 Dec 2026", "4 Dec 2026".</summary>
    public static string PeriodLabel(DateTime fromUtc, DateTime toUtc)
    {
        var from = SalesReportPdf.ToManila(fromUtc).Date;
        var to = SalesReportPdf.ToManila(toUtc).Date;
        if (from == to) return from.ToString("d MMM yyyy", Invariant);
        if (from.Year == to.Year && from.Month == to.Month)
            return $"{from.Day}–{to.ToString("d MMM yyyy", Invariant)}";
        if (from.Year == to.Year)
            return $"{from.ToString("d MMM", Invariant)} – {to.ToString("d MMM yyyy", Invariant)}";
        return $"{from.ToString("d MMM yyyy", Invariant)} – {to.ToString("d MMM yyyy", Invariant)}";
    }

    /// <summary>"Main Branch" → "Main-Branch", for the attachment's file name.</summary>
    public static string Slug(string text)
    {
        var slug = new StringBuilder();
        foreach (var c in text)
        {
            if (char.IsAsciiLetterOrDigit(c)) slug.Append(c);
            else if (slug.Length > 0 && slug[^1] != '-') slug.Append('-');
        }
        var result = slug.ToString().Trim('-');
        return result.Length == 0 ? "Branch" : result.Length > 60 ? result[..60].TrimEnd('-') : result;
    }

    // ── Helpers ──

    private CurrentUserContext? CurrentUser() => _accessor.HttpContext?.GetCurrentUser();

    private SubmissionResponse? Denied()
    {
        var user = CurrentUser();
        if (user is null)
            return Error(StatusCodes.Status401Unauthorized, "unauthorized", "A valid POS session is required.");
        if (!MaySubmit(user))
            return Error(StatusCodes.Status403Forbidden, "forbidden", "Only Managers and General Managers can submit the Sales Report.");
        return null;
    }

    private static string SignerId(CurrentUserContext user) =>
        !string.IsNullOrWhiteSpace(user.PortalUserId) ? user.PortalUserId!
        : user.Id != Guid.Empty ? user.Id.ToString()
        : user.Username;

    private string? NotConfiguredMessage()
    {
        if (_options.IsReady) return null;
        var who = !_options.HasRecipient && !_options.HasSender ? "the owner's email address and the mailer are"
            : !_options.HasRecipient ? "the owner's email address is"
            : "the mailer (Google Apps Script) is";
        return $"Emailing the Sales Report is not set up: {who} not configured on the server. " +
               "Ask the administrator to finish the setup. You can still print the report or download it as Excel.";
    }

    private SalesReportSubmissionDto ToDto(SalesReportSubmission row) => new()
    {
        ConfirmationKey = row.ConfirmationKey,
        Reference = row.Reference,
        Status = row.Status,
        Recipient = row.Recipient,
        PeriodLabel = PeriodLabel(row.PeriodFrom, row.PeriodTo),
        ScopeLabel = row.ScopeLabel,
        ReportType = row.ReportType,
        SignerName = row.SignerName,
        SignedAt = row.SignedAt,
        SentAt = row.SentAt,
        Attempts = row.Attempts,
        ErrorCode = row.ErrorCode,
        Error = row.Error,
    };

    private static SubmissionResponse Error(int status, string code, string message) => new(status, new { code, message });

    /// <summary>
    /// Null when this signer may start a new send now. The confirmation key holds the cooldown, so the same
    /// confirmation sent twice at once passes here both times and the unique index then keeps one submission.
    /// </summary>
    private async Task<SubmissionResponse?> NewSendCooldownAsync(CurrentUserContext user, Guid confirmationKey, CancellationToken ct)
    {
        if (_limits is null || !_limitOptions.Enabled) return null;
        var (windowSeconds, _) = _limitOptions.Resolve(new RateLimitAttribute
        {
            Policy = RateLimitPolicies.ReportSend,
            WindowSeconds = DefaultSendCooldownSeconds,
            MaxRequests = 1,
        });
        var decision = await _limits.TryAcquireAsync($"user:{SignerId(user)}::sales-report-send", confirmationKey.ToString("N"),
            1, TimeSpan.FromSeconds(windowSeconds), ct);
        if (decision.Allowed) return null;
        return new(StatusCodes.Status429TooManyRequests, new
        {
            code = "cooldown",
            message = $"You sent a report moments ago. Wait {decision.RetryAfterSeconds} seconds before sending another.",
            retryAfterSeconds = decision.RetryAfterSeconds,
        }, decision.RetryAfterSeconds);
    }

    private static bool IsDuplicateConfirmation(DbUpdateException exception) =>
        exception.InnerException is Npgsql.PostgresException { SqlState: "23505" } clash &&
        clash.ConstraintName == SalesReportSubmissionIndexes.ConfirmationKey;

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
