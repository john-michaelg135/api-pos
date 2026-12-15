using System.Text;
using Api.Contracts.Analytics;
using Api.Middlewares;
using Applications.SalesReportSubmissions;
using Applications.Services;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace ApiPos.Tests;

/// <summary>Issue #64: the POS submits the all-locations Sales Summary to the owner every day at 10 PM Manila.</summary>
public class ScheduledSalesSummaryTests
{
    private const string Owner = "owner@example.com";
    private static readonly DateOnly Dec7 = new(2026, 12, 7);

    /// <summary>A Manila wall-clock time on a date, as UTC.</summary>
    private static DateTime Manila(DateOnly date, int hour, int minute = 0, int second = 0) =>
        DateTime.SpecifyKind(date.ToDateTime(new TimeOnly(hour, minute, second)).AddHours(-8), DateTimeKind.Utc);

    private static readonly CurrentUserContext GeneralManager = GmUser();

    private static CurrentUserContext GmUser()
    {
        var user = PosHarness.Staff("portal-gm", "Gina Mendoza", "General Manager");
        user.IsSuperUser = true;
        return user;
    }

    /// <summary>A mailer that, like the Apps Script, sends once per reference and answers a repeat with the first id.</summary>
    private sealed class ScriptLikeMailer : IReportMailer
    {
        public List<OutgoingEmail> Calls { get; } = [];
        public Dictionary<string, string> Delivered { get; } = [];
        public Queue<Func<OutgoingEmail, Task<SendResult>>> Next { get; } = new();

        public async Task<SendResult> SendAsync(OutgoingEmail email, CancellationToken cancellationToken = default)
        {
            Calls.Add(email);
            if (Next.Count > 0) return await Next.Dequeue()(email);
            return Deliver(email);
        }

        public SendResult Deliver(OutgoingEmail email)
        {
            if (!Delivered.TryGetValue(email.Reference, out var id))
                Delivered[email.Reference] = id = $"gmail-{Delivered.Count + 1}";
            return SendResult.Sent(id);
        }
    }

    private sealed class ThrowingReader : IScheduledSalesSummaryReader
    {
        public Task<SalesReportDto> ReadAsync(DateTime fromUtc, DateTime toUtcInclusive, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("database unavailable");
    }

    private sealed class Rig : IDisposable
    {
        public PosHarness Pos { get; } = new();
        public ScriptLikeMailer Mailer { get; } = new();
        public FixedClock Clock { get; } = new(Manila(Dec7, 10));
        public SalesReportSubmissionOptions Options { get; set; } = new()
        {
            OwnerEmail = Owner,
            MailerUrl = AppsScriptMailerTests.ScriptUrl,
            MailerSecret = AppsScriptMailerTests.Secret,
        };
        private readonly List<PosDbContext> _contexts = [];

        public Rig()
        {
            var db = Pos.Db;
            db.Locations.Add(new Location { LocationId = 8, LocationName = "Antipolo Store Branch", CreatedAt = Manila(Dec7, 0).AddYears(-1) });
            db.Locations.Add(new Location { LocationId = 9, LocationName = "Pasig Branch", CreatedAt = Manila(Dec7, 0).AddYears(-1) });
            db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya Smooth", ProductCategory = "Spreads" });
            db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "UHS-301|Jar|301 ML", Sku = "UHS-301" });
            db.SaveChanges();
        }

        /// <summary>Another worker or a restarted process: its own context on the same database.</summary>
        public PosDbContext NewContext()
        {
            var options = (DbContextOptions<PosDbContext>)Pos.Db.GetService<IDbContextOptions>();
            var context = new PosDbContext(options);
            _contexts.Add(context);
            return context;
        }

        public ScheduledSalesSummaryService Worker(
            IScheduledSalesSummaryReader? reader = null, Func<SalesReportPdfInput, byte[]>? render = null, PosDbContext? db = null)
        {
            db ??= NewContext();
            return new(db, reader ?? new AllLocationsSalesSummaryReader(db), Mailer, Options,
                NullLogger.For<ScheduledSalesSummaryService>(), Clock, render);
        }

        public void AddSale(int orderId, int locationId, DateTime at, decimal amount, string orderType = "Store")
        {
            Pos.Db.Orders.Add(new Order
            {
                OrderId = orderId, OrderNumber = $"ORD-{orderId}", OrderType = orderType, OrderSource = "POS", LocationId = locationId,
                PaymentMethod = "Cash", PaymentStatus = "Paid", OrderStatus = "Completed", TotalAmount = amount,
                CreatedAt = at, UpdatedAt = at,
            });
            Pos.Db.OrderItems.Add(new OrderItem { OrderId = orderId, VariationId = 11, Quantity = 1, UnitPrice = amount, Subtotal = amount });
            Pos.Db.Payments.Add(new Payment { OrderId = orderId, AmountPaid = amount, PaymentStatus = "Success", PaymentChannel = "Cash", PaidAt = at });
            Pos.Db.SaveChanges();
        }

        public void ApproveRefund(int orderId, int locationId, decimal amount, DateTime approvedAt)
        {
            Pos.Db.RefundRequests.Add(new RefundRequest
            {
                OrderId = orderId, VariationId = 11, LocationId = locationId, QuantityToReturn = 1, RefundAmount = amount,
                Reason = "Return (Sealed/Sellable Condition)", Status = "Approved", RequestedBy = 7,
                CreatedAt = approvedAt.AddHours(-1), UpdatedAt = approvedAt, ApprovedAt = approvedAt, DecidedAt = approvedAt,
            });
            Pos.Db.SaveChanges();
        }

        /// <summary>Enables the schedule on the morning of Dec 7, so Dec 7 is the first run.</summary>
        public async Task EnableOnDec7MorningAsync()
        {
            Clock.UtcNow = Manila(Dec7, 10);
            var summary = await Worker().RunDueAsync();
            Assert.True(summary.Enabled);
            Assert.Empty(Mailer.Calls);
        }

        /// <summary>Saves the Manage → Settings → Reports days (web-pos#164), as a General Manager would.</summary>
        public void SelectDays(params DayOfWeek[] days)
        {
            using var db = NewContext();
            var row = db.PosSettings.FirstOrDefault(s => s.Id == 1);
            if (row is null) db.PosSettings.Add(row = new PosSetting());
            row.ReportDays = ReportWeekdays.From(days);
            db.SaveChanges();
        }

        public List<SalesReportSubmission> Rows() =>
            NewContext().SalesReportSubmissions.AsNoTracking().OrderBy(s => s.CreatedAt).ToList();

        public void Dispose()
        {
            foreach (var context in _contexts) context.Dispose();
            Pos.Dispose();
        }
    }

    // ── When ──

    [Theory]
    [InlineData("2026-12-07T13:59:59Z", "2026-12-06")] // 9:59:59 PM Manila: Dec 7 is not due yet
    [InlineData("2026-12-07T14:00:00Z", "2026-12-07")] // 10:00 PM exactly
    [InlineData("2026-12-07T15:59:59Z", "2026-12-07")] // 11:59 PM
    [InlineData("2026-12-07T16:00:00Z", "2026-12-07")] // after midnight Manila: Dec 8's cutoff hasn't come
    [InlineData("2026-12-12T14:00:00Z", "2026-12-12")] // a Saturday
    [InlineData("2026-12-13T14:00:00Z", "2026-12-13")] // a Sunday
    public void The_cutoff_is_10pm_manila_whatever_the_host_time_zone(string utcNow, string latestDue)
    {
        var now = DateTime.Parse(utcNow, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        Assert.Equal(DateOnly.Parse(latestDue), SalesSummarySchedule.LatestDue(now));
        Assert.Equal(new DateTime(2026, 12, 7, 14, 0, 0, DateTimeKind.Utc), SalesSummarySchedule.Cutoff(Dec7));
        Assert.Equal(new DateTime(2026, 12, 6, 16, 0, 0, DateTimeKind.Utc), SalesSummarySchedule.Midnight(Dec7));
    }

    [Fact]
    public async Task Nothing_is_due_at_9_59_pm_and_exactly_one_run_at_10_pm_with_no_browser_or_user()
    {
        using var rig = new Rig();
        await rig.EnableOnDec7MorningAsync();

        rig.Clock.UtcNow = Manila(Dec7, 21, 59);
        await rig.Worker().RunDueAsync();
        Assert.Empty(rig.Mailer.Calls);

        rig.Clock.UtcNow = Manila(Dec7, 22, 0);
        var summary = await rig.Worker().RunDueAsync();
        Assert.Equal("2026-12-07", summary.LatestDue);
        var email = Assert.Single(rig.Mailer.Calls);
        Assert.Equal(Owner, email.To);
        Assert.Equal("SR-20261207-AUTO", email.Reference);

        // Later passes the same evening find it sent and do nothing.
        rig.Clock.UtcNow = Manila(Dec7, 22, 5);
        await rig.Worker().RunDueAsync();
        Assert.Single(rig.Mailer.Calls);

        // No HTTP context, no signed-in user anywhere.
        Assert.Null(rig.Pos.Accessor.HttpContext?.GetCurrentUser());
        var row = Assert.Single(rig.Rows());
        Assert.Equal(SalesReportSubmissionStatus.Sent, row.Status);
        Assert.Equal(SalesReportSubmissionSource.Scheduled, row.Source);
        Assert.Equal(Dec7, row.ScheduledFor);
        Assert.Equal(Manila(Dec7, 22), row.CutoffAt);
        Assert.Equal(Manila(Dec7, 22), row.GeneratedAt);
        Assert.Equal(Manila(Dec7, 22), row.SentAt);
        Assert.Equal(1, row.Attempts);
    }

    [Fact]
    public async Task Weekends_run_too()
    {
        using var rig = new Rig();
        rig.Clock.UtcNow = Manila(new DateOnly(2026, 12, 11), 23); // Friday night: the first run is Saturday
        await rig.Worker().RunDueAsync();

        rig.Clock.UtcNow = Manila(new DateOnly(2026, 12, 12), 22);
        await rig.Worker().RunDueAsync();
        rig.Clock.UtcNow = Manila(new DateOnly(2026, 12, 13), 22);
        await rig.Worker().RunDueAsync();

        Assert.Equal(["SR-20261212-AUTO", "SR-20261213-AUTO"], rig.Mailer.Calls.Select(c => c.Reference));
    }

    [Fact]
    public async Task On_first_enablement_it_starts_with_the_next_cutoff_not_a_past_one()
    {
        using var rig = new Rig();
        rig.Clock.UtcNow = Manila(Dec7, 22, 30); // enabled after tonight's cutoff
        await rig.Worker().RunDueAsync();
        Assert.Empty(rig.Mailer.Calls);
        Assert.Equal(Dec7.AddDays(1), Assert.Single(rig.Rows()).ScheduledFor);

        rig.Clock.UtcNow = Manila(Dec7.AddDays(1), 22);
        await rig.Worker().RunDueAsync();
        Assert.Equal("SR-20261208-AUTO", Assert.Single(rig.Mailer.Calls).Reference);
    }

    [Fact]
    public async Task Without_the_email_setup_or_when_turned_off_nothing_runs()
    {
        using var rig = new Rig();
        rig.Options = new SalesReportSubmissionOptions { OwnerEmail = Owner };
        rig.Clock.UtcNow = Manila(Dec7, 22);
        Assert.False((await rig.Worker().RunDueAsync()).Enabled);

        rig.Options = new SalesReportSubmissionOptions
        {
            OwnerEmail = Owner, MailerUrl = AppsScriptMailerTests.ScriptUrl, MailerSecret = AppsScriptMailerTests.Secret, ScheduleEnabled = false,
        };
        Assert.False((await rig.Worker().RunDueAsync()).Enabled);
        Assert.Empty(rig.Rows());
        Assert.Empty(rig.Mailer.Calls);
    }

    [Fact]
    public void The_schedule_reads_its_switch_and_secret_from_the_environment()
    {
        var secret = new string('s', 40);
        var env = new Dictionary<string, string?> { ["SALES_REPORT_SCHEDULE_ENABLED"] = "False", ["SALES_REPORT_CRON_SECRET"] = secret };
        var options = SalesReportSubmissionOptions.FromEnvironment(k => env.GetValueOrDefault(k));
        Assert.False(options.ScheduleEnabled);
        Assert.Equal(secret, options.CronSecret);

        var defaults = SalesReportSubmissionOptions.FromEnvironment(_ => null);
        Assert.True(defaults.ScheduleEnabled);
        Assert.Null(defaults.CronSecret);
        Assert.Null(SalesReportSubmissionOptions.FromEnvironment(k => k == "SALES_REPORT_CRON_SECRET" ? "short" : null).CronSecret);
    }

    // ── What ──

    [Fact]
    public async Task The_pdf_agrees_with_the_general_managers_all_locations_report_up_to_the_cutoff()
    {
        using var rig = new Rig();
        await rig.EnableOnDec7MorningAsync();
        rig.AddSale(1, 8, Manila(Dec7, 21, 59, 59), 500m);              // just before 10 PM: in
        rig.AddSale(2, 9, Manila(Dec7, 10), 300m, orderType: "Bazaar"); // the other branch and channel: in
        rig.AddSale(3, 8, Manila(Dec7, 22), 700m);                      // at 10 PM: out (it belongs to the full day)
        rig.AddSale(4, 9, Manila(Dec7.AddDays(-2), 15), 250m);          // an earlier sale...
        rig.ApproveRefund(4, 9, 250m, Manila(Dec7, 15));                // ...refunded today: a return today

        rig.Clock.UtcNow = Manila(Dec7, 22, 0, 30);
        await rig.Worker().RunDueAsync();

        // The General Manager's All Locations Sales Summary for the same window.
        rig.Pos.SignIn(GeneralManager);
        var manual = await new AnalyticsService(rig.Pos.Db, rig.Pos.Accessor).GetSalesReportAsync(new AnalyticsFilterDto
        {
            DateFrom = SalesSummarySchedule.Midnight(Dec7),
            DateTo = SalesSummarySchedule.InclusiveEnd(Dec7),
        });
        rig.Pos.SignIn(null);

        var row = Assert.Single(rig.Rows());
        Assert.Equal(SalesReportSubmissionStatus.Sent, row.Status);
        Assert.Equal(manual.Fingerprint, row.Fingerprint);
        Assert.Equal(2, row.Transactions);
        Assert.Equal(800m, row.GrossSales);
        Assert.Equal(manual.Current.NetSales, row.NetSales);
        Assert.Equal(550m, row.NetSales); // 500 + 300 sold, less the 250 approved return
        Assert.Equal(250m, manual.Current.ReturnsOfEarlierSales);
        Assert.Equal(["Bazaar", "Store/Walk-in"], manual.ByChannel.Select(c => c.Label).OrderBy(l => l));

        // The 10 PM sale is in the full-day report for Dec 7.
        rig.Pos.SignIn(GeneralManager);
        var fullDay = await new AnalyticsService(rig.Pos.Db, rig.Pos.Accessor).GetSalesReportAsync(new AnalyticsFilterDto
        {
            DateFrom = SalesSummarySchedule.Midnight(Dec7),
            DateTo = SalesSummarySchedule.Midnight(Dec7.AddDays(1)).AddMilliseconds(-1),
        });
        Assert.Equal(3, fullDay.Current.Transactions);
    }

    [Fact]
    public async Task The_email_and_attachment_identify_automatic_submission_scope_date_and_cutoff_without_a_signature()
    {
        using var rig = new Rig();
        await rig.EnableOnDec7MorningAsync();
        rig.AddSale(1, 8, Manila(Dec7, 12), 500m);
        SalesReportPdfInput? rendered = null;
        rig.Clock.UtcNow = Manila(Dec7, 22);
        await rig.Worker(render: input => { rendered = input; return SalesReportPdf.Render(input); }).RunDueAsync();

        var email = Assert.Single(rig.Mailer.Calls);
        Assert.Equal("[Auto-submitted] Sales Summary | All Locations | December 7, 2026", email.Subject);
        Assert.Equal("Sales-Summary_All-Locations_2026-12-07.pdf", email.AttachmentName);
        Assert.Equal("application/pdf", email.AttachmentContentType);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(email.Attachment, 0, 4));
        Assert.StartsWith(
            "The POS automatically submitted the attached Sales Summary for all locations for December 7, 2026. " +
            "It covers activity from midnight up to the 10:00 PM cutoff, Manila time.", email.Body);
        Assert.Contains("Scope: All Locations", email.Body);
        Assert.Contains("Submitted by: Automatically submitted by POS (no personal signature)", email.Body);
        Assert.Contains("Submission reference: SR-20261207-AUTO", email.Body);
        Assert.Contains("Net sales: PHP 500.00", email.Body);
        Assert.DoesNotContain("Signed by", email.Body);

        Assert.NotNull(rendered);
        Assert.True(rendered!.IsAutomatic);
        Assert.Equal("Sales Summary", rendered.ReportName);
        Assert.Equal("All Locations", rendered.ScopeLabel);
        Assert.Equal("December 7, 2026", rendered.PeriodLabel);
        Assert.Equal(Manila(Dec7, 22), rendered.AutomaticCutoffUtc);
        Assert.Equal("SR-20261207-AUTO", rendered.Reference);
        Assert.Empty(rendered.SignaturePng);
        Assert.Equal(SalesReportPdf.AutomaticLabel, rendered.SignerName);
        Assert.Equal("10:00 PM", SalesReportPdf.CutoffTime(rendered.AutomaticCutoffUtc!.Value));
    }

    [Fact]
    public async Task A_day_with_no_sales_sends_a_valid_zero_activity_report()
    {
        using var rig = new Rig();
        await rig.EnableOnDec7MorningAsync();
        rig.Clock.UtcNow = Manila(Dec7, 22);
        await rig.Worker().RunDueAsync();

        var email = Assert.Single(rig.Mailer.Calls);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(email.Attachment, 0, 4));
        Assert.Contains("Transactions: 0", email.Body);
        Assert.Contains("Net sales: PHP 0.00", email.Body);
        Assert.Equal(SalesReportSubmissionStatus.Sent, Assert.Single(rig.Rows()).Status);
    }

    [Fact]
    public async Task A_failed_report_read_is_recorded_sends_nothing_and_is_retried()
    {
        using var rig = new Rig();
        await rig.EnableOnDec7MorningAsync();
        rig.Clock.UtcNow = Manila(Dec7, 22);
        await rig.Worker(reader: new ThrowingReader()).RunDueAsync();

        Assert.Empty(rig.Mailer.Calls);
        var failed = Assert.Single(rig.Rows());
        Assert.Equal(SalesReportSubmissionStatus.Failed, failed.Status);
        Assert.Equal("report_failed", failed.ErrorCode);
        Assert.Null(failed.Pdf);
        Assert.Null(failed.GeneratedAt);

        // Not before the retry delay...
        rig.Clock.UtcNow = Manila(Dec7, 22, 5);
        await rig.Worker().RunDueAsync();
        Assert.Empty(rig.Mailer.Calls);

        // ...then with the original reference.
        rig.Clock.UtcNow = Manila(Dec7, 22, 10);
        await rig.Worker().RunDueAsync();
        Assert.Equal("SR-20261207-AUTO", Assert.Single(rig.Mailer.Calls).Reference);
        var sent = Assert.Single(rig.Rows());
        Assert.Equal(SalesReportSubmissionStatus.Sent, sent.Status);
        Assert.Equal(2, sent.Attempts);
    }

    [Fact]
    public async Task A_failed_render_is_recorded_and_sends_nothing()
    {
        using var rig = new Rig();
        await rig.EnableOnDec7MorningAsync();
        rig.Clock.UtcNow = Manila(Dec7, 22);
        await rig.Worker(render: _ => throw new InvalidOperationException("font missing")).RunDueAsync();

        Assert.Empty(rig.Mailer.Calls);
        var row = Assert.Single(rig.Rows());
        Assert.Equal(SalesReportSubmissionStatus.Failed, row.Status);
        Assert.Equal("render_failed", row.ErrorCode);
    }

    // ── Delivery and recovery ──

    [Fact]
    public async Task Two_workers_an_ambiguous_answer_and_a_restart_after_midnight_deliver_one_copy_with_the_original_reference_and_pdf()
    {
        using var rig = new Rig();
        await rig.EnableOnDec7MorningAsync();
        rig.AddSale(1, 8, Manila(Dec7, 12), 500m);
        rig.Clock.UtcNow = Manila(Dec7, 22);

        // Worker A sends; while its send is in flight, worker B runs the same due time and must not send.
        // Gmail took the message but the answer was lost: uncertain.
        var workerB = rig.Worker();
        rig.Mailer.Next.Enqueue(async email =>
        {
            await workerB.RunDueAsync();
            rig.Mailer.Deliver(email);
            return SendResult.Unknown(SendErrors.Timeout, "No answer from the mailer.");
        });
        await rig.Worker().RunDueAsync();

        Assert.Single(rig.Mailer.Calls);
        var uncertain = Assert.Single(rig.Rows());
        Assert.Equal(SalesReportSubmissionStatus.Uncertain, uncertain.Status);
        Assert.NotNull(uncertain.Pdf);
        var original = uncertain.Pdf!;

        // The process restarts after midnight (Dec 8, 1 AM Manila): Dec 8 isn't due; Dec 7 is reconciled.
        rig.Clock.UtcNow = Manila(Dec7.AddDays(1), 1);
        var restarted = await rig.Worker().RunDueAsync();
        Assert.Equal("2026-12-07", restarted.LatestDue);

        Assert.Equal(2, rig.Mailer.Calls.Count);
        Assert.All(rig.Mailer.Calls, c => Assert.Equal("SR-20261207-AUTO", c.Reference));
        Assert.Equal(original, rig.Mailer.Calls[1].Attachment);
        Assert.Equal(rig.Mailer.Calls[0].Body, rig.Mailer.Calls[1].Body);
        Assert.Single(rig.Mailer.Delivered); // one copy in the mailbox

        var sent = Assert.Single(rig.Rows());
        Assert.Equal(SalesReportSubmissionStatus.Sent, sent.Status);
        Assert.Equal("gmail-1", sent.GmailMessageId);
        Assert.Equal(Manila(Dec7, 22), sent.GeneratedAt);
        Assert.Equal(Manila(Dec7.AddDays(1), 1), sent.SentAt);
        Assert.Null(sent.Pdf);
    }

    [Fact]
    public async Task A_worker_that_died_mid_send_is_recovered_with_the_stored_attachment()
    {
        using var rig = new Rig();
        await rig.EnableOnDec7MorningAsync();
        rig.Clock.UtcNow = Manila(Dec7, 22);
        rig.Mailer.Next.Enqueue(_ => throw new TaskCanceledException("process stopped"));
        await Assert.ThrowsAsync<TaskCanceledException>(() => rig.Worker().RunDueAsync());
        var stuck = Assert.Single(rig.Rows());
        Assert.Equal(SalesReportSubmissionStatus.Sending, stuck.Status);
        var original = stuck.Pdf!;

        // A minute later the send may still be running: leave it.
        rig.Clock.UtcNow = Manila(Dec7, 22, 1);
        await rig.Worker().RunDueAsync();
        Assert.Single(rig.Mailer.Calls);

        // After the stale window it is uncertain, and after the retry delay it is resent as before.
        rig.Clock.UtcNow = Manila(Dec7, 22, 10);
        await rig.Worker().RunDueAsync();
        Assert.Equal(2, rig.Mailer.Calls.Count);
        Assert.Equal(original, rig.Mailer.Calls[1].Attachment);
        Assert.Equal(SalesReportSubmissionStatus.Sent, Assert.Single(rig.Rows()).Status);
    }

    [Fact]
    public async Task Missed_dates_are_caught_up_with_their_own_date_and_cutoff()
    {
        using var rig = new Rig();
        await rig.EnableOnDec7MorningAsync();
        rig.AddSale(1, 8, Manila(Dec7, 21), 500m);              // Dec 7, before its cutoff
        rig.AddSale(2, 8, Manila(Dec7.AddDays(1), 9), 300m);    // Dec 8

        // The scheduler was down from Dec 7 morning until Dec 9 at 8 AM.
        rig.Clock.UtcNow = Manila(Dec7.AddDays(2), 8);
        await rig.Worker().RunDueAsync();

        Assert.Equal(["SR-20261207-AUTO", "SR-20261208-AUTO"], rig.Mailer.Calls.Select(c => c.Reference));
        Assert.Contains("for December 7, 2026", rig.Mailer.Calls[0].Body);
        Assert.Contains("Net sales: PHP 500.00", rig.Mailer.Calls[0].Body);
        Assert.Contains("for December 8, 2026", rig.Mailer.Calls[1].Body);
        Assert.Contains("Net sales: PHP 300.00", rig.Mailer.Calls[1].Body);
        var rows = rig.Rows().OrderBy(r => r.ScheduledFor).ToList();
        Assert.Equal([Manila(Dec7, 22), Manila(Dec7.AddDays(1), 22)], rows.Select(r => r.CutoffAt!.Value));
        Assert.All(rows, r => Assert.Equal(Manila(Dec7.AddDays(2), 8), r.GeneratedAt));
    }

    [Fact]
    public async Task Automatic_retries_stop_after_the_limit_and_a_general_manager_can_try_again()
    {
        using var rig = new Rig();
        await rig.EnableOnDec7MorningAsync();
        var now = Manila(Dec7, 22);
        for (var i = 0; i < SalesSummarySchedule.MaxAutomaticAttempts + 2; i++)
        {
            rig.Clock.UtcNow = now.AddMinutes(10 * i);
            rig.Mailer.Next.Enqueue(_ => Task.FromResult(SendResult.Fail(SendErrors.RateLimited, "Daily limit reached.")));
            await rig.Worker().RunDueAsync();
        }
        Assert.Equal(SalesSummarySchedule.MaxAutomaticAttempts, rig.Mailer.Calls.Count);
        rig.Mailer.Next.Clear();

        var status = await rig.Worker().StatusAsync();
        var run = Assert.Single(status.Runs);
        Assert.Equal(SalesReportSubmissionStatus.Failed, run.Status);
        Assert.Equal(SendErrors.RateLimited, run.ErrorCode);
        Assert.True(status.Enabled);
        Assert.Equal(Manila(Dec7.AddDays(1), 22), status.NextRunAt);

        var retried = await rig.Worker().RetryAsync(Dec7);
        Assert.Equal(SalesReportSubmissionStatus.Sent, retried!.Status);
        Assert.Equal("SR-20261207-AUTO", rig.Mailer.Calls[^1].Reference);
        Assert.Null(await rig.Worker().RetryAsync(Dec7.AddDays(-30)));
    }

    [Fact]
    public async Task A_general_manager_still_signs_and_submits_that_date_separately()
    {
        using var rig = new Rig();
        await rig.EnableOnDec7MorningAsync();
        rig.AddSale(1, 8, Manila(Dec7, 12), 500m);
        rig.Clock.UtcNow = Manila(Dec7, 22);
        await rig.Worker().RunDueAsync();

        rig.Pos.SignIn(GeneralManager);
        var from = SalesSummarySchedule.Midnight(Dec7);
        var to = SalesSummarySchedule.Midnight(Dec7.AddDays(1)).AddMilliseconds(-1);
        var fingerprint = (await new AnalyticsService(rig.Pos.Db, rig.Pos.Accessor).GetSalesReportAsync(
            new AnalyticsFilterDto { DateFrom = from, DateTo = to })).Fingerprint;
        var manual = new SalesReportSubmissionService(rig.Pos.Db, new AnalyticsService(rig.Pos.Db, rig.Pos.Accessor), rig.Mailer,
            rig.Options, rig.Pos.Accessor, NullLogger.For<SalesReportSubmissionService>(), rig.Clock);
        var key = Guid.NewGuid();
        var response = await manual.SubmitAsync(new SubmitSalesReportDto
        {
            ConfirmationKey = key, DateFrom = from, DateTo = to, Fingerprint = fingerprint, Signature = TestSignatures.Signed,
        });

        var dto = Assert.IsType<SalesReportSubmissionDto>(response.Body);
        Assert.Equal(SalesReportSubmissionStatus.Sent, dto.Status);
        Assert.Equal("Gina Mendoza", dto.SignerName);
        Assert.StartsWith("Signed POS Sales Report | All branches | 7 Dec 2026", rig.Mailer.Calls[^1].Subject);
        Assert.Contains("Gina Mendoza has signed and submitted", rig.Mailer.Calls[^1].Body);
        Assert.NotEqual("SR-20261207-AUTO", dto.Reference);

        // The manual submission's status is still found by its own signer; the scheduled row is not theirs.
        Assert.Equal(200, (await manual.StatusAsync(key)).StatusCode);
        var rows = rig.Rows();
        Assert.Equal(2, rows.Count);
        Assert.Single(rows, r => r.Source == SalesReportSubmissionSource.Scheduled);
        Assert.Single(rows, r => r.Source == SalesReportSubmissionSource.Manual && r.SignerPortalUserId == "portal-gm" && r.ScheduledFor is null);
    }

    // ── web-pos#164: the days saved on Manage → Settings → Reports (Dec 7, 2026 is a Monday) ──

    [Fact]
    public async Task Only_selected_weekdays_are_submitted_and_a_day_switched_on_later_is_not_caught_up()
    {
        using var rig = new Rig();
        rig.SelectDays(DayOfWeek.Monday, DayOfWeek.Wednesday);
        await rig.EnableOnDec7MorningAsync();

        rig.Clock.UtcNow = Manila(Dec7, 22);
        await rig.Worker().RunDueAsync();
        Assert.Equal(["SR-20261207-AUTO"], rig.Mailer.Calls.Select(c => c.Reference));

        // Tuesday is not selected: its cutoff passes with nothing recorded or sent.
        rig.Clock.UtcNow = Manila(Dec7.AddDays(1), 22, 5);
        await rig.Worker().RunDueAsync();
        Assert.Single(rig.Mailer.Calls);
        Assert.DoesNotContain(rig.Rows(), r => r.ScheduledFor == Dec7.AddDays(1));

        // Turning Tuesday on afterwards never sends the Tuesday already skipped.
        rig.SelectDays(DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday);
        rig.Clock.UtcNow = Manila(Dec7.AddDays(2), 22);
        await rig.Worker().RunDueAsync();
        Assert.Equal(["SR-20261207-AUTO", "SR-20261209-AUTO"], rig.Mailer.Calls.Select(c => c.Reference));
        Assert.DoesNotContain(rig.Rows(), r => r.ScheduledFor == Dec7.AddDays(1));

        // The 10 PM time is unchanged: 9:59 PM on a selected Tuesday sends nothing yet.
        rig.Clock.UtcNow = Manila(Dec7.AddDays(8), 21, 59);
        await rig.Worker().RunDueAsync();
        Assert.Equal(3, rig.Mailer.Calls.Count); // Monday Dec 14 is due; Tuesday Dec 15 is not yet
        Assert.Contains("SR-20261214-AUTO", rig.Mailer.Calls.Select(c => c.Reference));
        Assert.DoesNotContain("SR-20261215-AUTO", rig.Mailer.Calls.Select(c => c.Reference));
    }

    [Fact]
    public async Task An_upcoming_date_whose_weekday_is_switched_off_before_10_pm_is_not_sent()
    {
        using var rig = new Rig();
        await rig.EnableOnDec7MorningAsync();
        Assert.Equal(Dec7, Assert.Single(rig.Rows()).ScheduledFor);

        rig.SelectDays(DayOfWeek.Wednesday);
        rig.Clock.UtcNow = Manila(Dec7, 21);
        await rig.Worker().RunDueAsync();
        Assert.Empty(rig.Rows());

        rig.Clock.UtcNow = Manila(Dec7, 22);
        await rig.Worker().RunDueAsync();
        Assert.Empty(rig.Mailer.Calls);

        var status = await rig.Worker().StatusAsync();
        Assert.Equal(Manila(Dec7.AddDays(2), 22), status.NextRunAt);
        Assert.Equal(["Wednesday"], status.Days);
    }

    [Fact]
    public async Task No_selected_day_turns_automatic_submission_off_but_a_date_already_due_still_finishes()
    {
        using var rig = new Rig();
        await rig.EnableOnDec7MorningAsync();

        // Monday's run is recorded at 10 PM and fails; switching every day off afterwards doesn't abandon it.
        rig.Clock.UtcNow = Manila(Dec7, 22);
        rig.Mailer.Next.Enqueue(_ => Task.FromResult(SendResult.Fail(SendErrors.RateLimited, "Daily limit reached.")));
        await rig.Worker().RunDueAsync();
        rig.SelectDays();

        rig.Clock.UtcNow = Manila(Dec7, 22, 15);
        await rig.Worker().RunDueAsync();
        Assert.Equal(SalesReportSubmissionStatus.Sent, Assert.Single(rig.Rows()).Status);

        rig.Clock.UtcNow = Manila(Dec7.AddDays(3), 23);
        await rig.Worker().RunDueAsync();
        Assert.Equal(2, rig.Mailer.Calls.Count);
        Assert.Single(rig.Rows());

        var status = await rig.Worker().StatusAsync();
        Assert.Null(status.NextRunAt);
        Assert.Empty(status.Days);
        Assert.Contains("No days are selected", status.Message);
    }
}
