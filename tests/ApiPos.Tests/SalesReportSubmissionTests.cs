using System.Net;
using System.Text;
using System.Text.Json;
using Api.Contracts.Analytics;
using Api.Middlewares;
using Applications.SalesReportSubmissions;
using Applications.Services;
using Domains.Entities;
using Microsoft.AspNetCore.Http;

namespace ApiPos.Tests;

public sealed class FixedClock(DateTime utcNow) : TimeProvider
{
    public DateTime UtcNow { get; set; } = utcNow;
    public override DateTimeOffset GetUtcNow() => new(UtcNow, TimeSpan.Zero);
}

/// <summary>Records every email instead of sending it; answers with <see cref="Next"/> (then Accepted).</summary>
public sealed class FakeMailer : IReportMailer
{
    public List<OutgoingEmail> Sent { get; } = [];
    public Queue<SendResult> Next { get; } = new();

    public Task<SendResult> SendAsync(OutgoingEmail email, CancellationToken cancellationToken = default)
    {
        Sent.Add(email);
        return Task.FromResult(Next.Count > 0 ? Next.Dequeue() : SendResult.Sent($"gmail-{Sent.Count}"));
    }
}

/// <summary>Issue #30: a Manager or General Manager emails the signed Sales Report PDF to the configured owner.</summary>
public class SalesReportSubmissionTests
{
    // March 2025 in Manila, as UTC.
    private static readonly DateTime MarStart = new(2025, 2, 28, 16, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime MarEnd = new DateTime(2025, 3, 31, 16, 0, 0, DateTimeKind.Utc).AddMilliseconds(-1);

    private const string Owner = "owner@example.com";

    private static readonly CurrentUserContext Manager = PosHarness.Staff("portal-mgr-8", "Ana Reyes", "Manager", 8);
    private static readonly CurrentUserContext Cashier = PosHarness.Staff("portal-cashier-8", "Dina Cruz", "Cashier", 8);
    private static readonly CurrentUserContext GeneralManager = WithSuper(PosHarness.Staff("portal-gm", "Gina Mendoza", "General Manager"));

    private static CurrentUserContext WithSuper(CurrentUserContext user)
    {
        user.IsSuperUser = true;
        return user;
    }

    private static SalesReportSubmissionOptions Ready() => new()
    {
        OwnerEmail = Owner,
        MailerUrl = AppsScriptMailerTests.ScriptUrl,
        MailerSecret = AppsScriptMailerTests.Secret,
    };

    private sealed class Rig : IDisposable
    {
        public PosHarness Pos { get; } = new();
        public FakeMailer Mailer { get; } = new();
        public FixedClock Clock { get; } = new(new DateTime(2025, 4, 2, 3, 15, 0, DateTimeKind.Utc));
        public SalesReportSubmissionOptions Options { get; set; } = Ready();

        public Rig()
        {
            var db = Pos.Db;
            db.Locations.Add(new Location { LocationId = 8, LocationName = "Antipolo Store Branch", CreatedAt = MarStart.AddYears(-1) });
            db.Locations.Add(new Location { LocationId = 9, LocationName = "Pasig Branch", CreatedAt = MarStart.AddYears(-1) });
            db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya Smooth", ProductCategory = "Spreads" });
            db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "UHS-301|Jar|301 ML", Sku = "UHS-301" });
            db.PosUserLocations.Add(new PosUserLocation { AuthUserId = Manager.PortalUserId!, LocationId = 8, IsPrimary = true });
            db.PosUserLocations.Add(new PosUserLocation { AuthUserId = Cashier.PortalUserId!, LocationId = 8, IsPrimary = true });
            db.SaveChanges();
            AddSale(1, 8, MarStart.AddDays(9), quantity: 2, unitPrice: 500m);
            AddSale(2, 9, MarStart.AddDays(10), quantity: 1, unitPrice: 300m);
        }

        public void AddSale(int orderId, int locationId, DateTime at, int quantity, decimal unitPrice)
        {
            Pos.Db.Orders.Add(new Order
            {
                OrderId = orderId, OrderNumber = $"ORD-{orderId}", OrderType = "Store", OrderSource = "POS", LocationId = locationId,
                PaymentMethod = "Cash", PaymentStatus = "Paid", OrderStatus = "Completed", TotalAmount = quantity * unitPrice,
                CreatedAt = at, UpdatedAt = at,
            });
            Pos.Db.OrderItems.Add(new OrderItem { OrderId = orderId, VariationId = 11, Quantity = quantity, UnitPrice = unitPrice, Subtotal = quantity * unitPrice });
            Pos.Db.Payments.Add(new Payment { OrderId = orderId, AmountPaid = quantity * unitPrice, PaymentStatus = "Success", PaymentChannel = "Cash", PaidAt = at });
            Pos.Db.SaveChanges();
        }

        public SalesReportSubmissionService Service(IRateLimitStore? limits = null) =>
            new(Pos.Db, new AnalyticsService(Pos.Db, Pos.Accessor), Mailer, Options, Pos.Accessor,
                NullLogger.For<SalesReportSubmissionService>(), Clock, limits);

        public async Task<string> FingerprintAsync(int? locationId) =>
            (await new AnalyticsService(Pos.Db, Pos.Accessor).GetSalesReportAsync(new AnalyticsFilterDto
            {
                DateFrom = MarStart, DateTo = MarEnd, LocationId = locationId,
            })).Fingerprint;

        public async Task<SubmitSalesReportDto> RequestAsync(int? locationId, Guid? key = null, string? signature = null) => new()
        {
            ConfirmationKey = key ?? Guid.NewGuid(),
            DateFrom = MarStart,
            DateTo = MarEnd,
            LocationId = locationId,
            Fingerprint = await FingerprintAsync(locationId),
            Signature = signature ?? TestSignatures.Signed,
        };

        public void Dispose() => Pos.Dispose();
    }

    private static SalesReportSubmissionDto Dto(SubmissionResponse response) =>
        Assert.IsType<SalesReportSubmissionDto>(response.Body);

    private static string Code(SubmissionResponse response) =>
        JsonSerializer.SerializeToElement(response.Body).GetProperty("code").GetString()!;

    // ── Sending ──

    [Fact]
    public async Task A_manager_emails_one_signed_pdf_of_their_branch_to_the_configured_owner()
    {
        using var rig = new Rig();
        rig.Pos.SignIn(Manager);

        var response = await rig.Service().SubmitAsync(await rig.RequestAsync(8));

        Assert.Equal(StatusCodes.Status200OK, response.StatusCode);
        var dto = Dto(response);
        Assert.Equal(SalesReportSubmissionStatus.Sent, dto.Status);
        Assert.Equal(Owner, dto.Recipient);
        Assert.StartsWith("SR-20250402-", dto.Reference);

        var email = Assert.Single(rig.Mailer.Sent);
        Assert.Equal(Owner, email.To);
        Assert.Equal("Signed POS Sales Report | Antipolo Store Branch | 1–31 Mar 2025", email.Subject);
        Assert.Equal("Sales-Report_Antipolo-Store-Branch_2025-03-01_2025-03-31.pdf", email.AttachmentName);
        Assert.Equal("application/pdf", email.AttachmentContentType);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(email.Attachment, 0, 4));
        Assert.Equal(dto.Reference, email.Reference);

        // Totals from the signed snapshot: branch 8 only (₱1,000), not Pasig's ₱300.
        Assert.Contains("Report period: 1–31 Mar 2025", email.Body);
        Assert.Contains("Branch: Antipolo Store Branch", email.Body);
        Assert.Contains("Transactions: 1", email.Body);
        Assert.Contains("Gross sales: PHP 1,000.00", email.Body);
        Assert.Contains("Net sales: PHP 1,000.00", email.Body);
        Assert.Contains("Signed by: Ana Reyes (Manager)", email.Body);
        Assert.Contains("Signed on: Apr 2, 2025, 11:15 AM (Asia/Manila)", email.Body);
        Assert.Contains($"Submission reference: {dto.Reference}", email.Body);
        Assert.Contains("is attached", email.Body);

        var row = Assert.Single(rig.Pos.Db.SalesReportSubmissions);
        Assert.Equal(("gmail-1", 1), (row.GmailMessageId, row.Attempts));
        Assert.Null(row.Pdf); // delivered: not kept
    }

    [Fact]
    public async Task Repeating_the_same_confirmation_never_sends_a_second_copy()
    {
        using var rig = new Rig();
        rig.Pos.SignIn(Manager);
        var request = await rig.RequestAsync(8);

        var first = Dto(await rig.Service().SubmitAsync(request));
        var second = Dto(await rig.Service().SubmitAsync(request));

        Assert.Single(rig.Mailer.Sent);
        Assert.Equal(first.Reference, second.Reference);
        Assert.Equal(SalesReportSubmissionStatus.Sent, second.Status);
    }

    [Fact]
    public async Task A_general_manager_may_submit_every_branch_consolidated()
    {
        using var rig = new Rig();
        rig.Pos.SignIn(GeneralManager);

        var dto = Dto(await rig.Service().SubmitAsync(await rig.RequestAsync(null)));

        Assert.Equal(SalesReportSubmissionStatus.Sent, dto.Status);
        var email = Assert.Single(rig.Mailer.Sent);
        Assert.Equal("Signed POS Sales Report | All branches | 1–31 Mar 2025", email.Subject);
        Assert.Equal("Sales-Report_All-branches_2025-03-01_2025-03-31.pdf", email.AttachmentName);
        Assert.Contains("Branch: All branches (consolidated)", email.Body);
        Assert.Contains("Gross sales: PHP 1,300.00", email.Body);
        Assert.Contains("Signed by: Gina Mendoza (General Manager)", email.Body);
    }

    // ── Who and what ──

    [Fact]
    public async Task A_cashier_can_neither_see_the_settings_nor_submit()
    {
        using var rig = new Rig();
        rig.Pos.SignIn(Manager);
        var request = await rig.RequestAsync(8);
        rig.Pos.SignIn(Cashier);

        Assert.Equal(StatusCodes.Status403Forbidden, rig.Service().Settings().StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, (await rig.Service().SubmitAsync(request)).StatusCode);
        Assert.Empty(rig.Mailer.Sent);
    }

    [Fact]
    public async Task A_manager_cannot_submit_a_branch_outside_their_assignment()
    {
        using var rig = new Rig();
        rig.Pos.SignIn(GeneralManager);
        var request = await rig.RequestAsync(9); // a fingerprint that would match
        rig.Pos.SignIn(Manager);

        var response = await rig.Service().SubmitAsync(request);

        Assert.Equal(StatusCodes.Status403Forbidden, response.StatusCode);
        Assert.Empty(rig.Mailer.Sent);
        Assert.Empty(rig.Pos.Db.SalesReportSubmissions);
    }

    [Fact]
    public async Task A_manager_submitting_all_their_branches_gets_only_their_branches()
    {
        using var rig = new Rig();
        rig.Pos.SignIn(Manager);

        await rig.Service().SubmitAsync(await rig.RequestAsync(null));

        var email = Assert.Single(rig.Mailer.Sent);
        Assert.Contains("Branch: Antipolo Store Branch", email.Body); // their one branch
        Assert.Contains("Gross sales: PHP 1,000.00", email.Body);
    }

    [Fact]
    public async Task Changed_figures_are_refused_so_the_updated_report_can_be_reviewed()
    {
        using var rig = new Rig();
        rig.Pos.SignIn(Manager);
        var request = await rig.RequestAsync(8);
        rig.AddSale(3, 8, MarStart.AddDays(20), quantity: 1, unitPrice: 250m);

        var response = await rig.Service().SubmitAsync(request);

        Assert.Equal(StatusCodes.Status409Conflict, response.StatusCode);
        Assert.Equal("report_changed", Code(response));
        Assert.Empty(rig.Mailer.Sent);
        Assert.Empty(rig.Pos.Db.SalesReportSubmissions);
    }

    [Fact]
    public async Task The_fingerprint_is_stable_for_the_same_figures_and_changes_with_them()
    {
        using var rig = new Rig();
        rig.Pos.SignIn(Manager);

        var first = await rig.FingerprintAsync(8);
        rig.Clock.UtcNow = rig.Clock.UtcNow.AddHours(5);
        Assert.Equal(first, await rig.FingerprintAsync(8));
        rig.Pos.SignIn(GeneralManager);
        Assert.NotEqual(first, await rig.FingerprintAsync(null)); // another scope, other figures
        rig.Pos.SignIn(Manager);

        rig.AddSale(3, 8, MarStart.AddDays(20), quantity: 1, unitPrice: 250m);
        Assert.NotEqual(first, await rig.FingerprintAsync(8));
    }

    [Fact]
    public async Task A_blank_signature_is_refused()
    {
        using var rig = new Rig();
        rig.Pos.SignIn(Manager);

        var response = await rig.Service().SubmitAsync(await rig.RequestAsync(8, signature: TestSignatures.Blank));

        Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
        Assert.Equal("signature", Code(response));
        Assert.Empty(rig.Mailer.Sent);
    }

    [Fact]
    public async Task Missing_configuration_is_explained_and_nothing_is_sent()
    {
        using var rig = new Rig();
        rig.Options = new SalesReportSubmissionOptions { MailerUrl = AppsScriptMailerTests.ScriptUrl, MailerSecret = AppsScriptMailerTests.Secret };
        rig.Pos.SignIn(Manager);

        var settings = Assert.IsType<SalesReportSubmissionSettingsDto>(rig.Service().Settings().Body);
        Assert.False(settings.Ready);
        Assert.Null(settings.Recipient);
        Assert.Contains("owner's email address", settings.Message);
        Assert.Contains("print the report or download it as Excel", settings.Message);

        var response = await rig.Service().SubmitAsync(await rig.RequestAsync(8));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, response.StatusCode);
        Assert.Equal(SendErrors.NotConfigured, Code(response));
        Assert.Empty(rig.Mailer.Sent);
    }

    [Fact]
    public void The_settings_show_the_configured_recipient()
    {
        using var rig = new Rig();
        rig.Pos.SignIn(Manager);

        var settings = Assert.IsType<SalesReportSubmissionSettingsDto>(rig.Service().Settings().Body);

        Assert.True(settings.Ready);
        Assert.Equal(Owner, settings.Recipient);
        Assert.Null(settings.Message);
    }

    // ── Delivery states ──

    [Fact]
    public async Task A_definite_failure_keeps_the_signed_report_and_a_retry_sends_it()
    {
        using var rig = new Rig();
        rig.Pos.SignIn(Manager);
        rig.Mailer.Next.Enqueue(SendResult.Fail(SendErrors.RateLimited, "Gmail's sending limit has been reached. Try again later."));
        var request = await rig.RequestAsync(8);

        var failed = Dto(await rig.Service().SubmitAsync(request));
        Assert.Equal((SalesReportSubmissionStatus.Failed, SendErrors.RateLimited), (failed.Status, failed.ErrorCode));
        Assert.NotNull(Assert.Single(rig.Pos.Db.SalesReportSubmissions).Pdf);

        // Retried after the figures changed: the signed PDF is what goes, not a new one.
        rig.AddSale(3, 8, MarStart.AddDays(20), quantity: 1, unitPrice: 250m);
        var sent = Dto(await rig.Service().SubmitAsync(request));

        Assert.Equal((SalesReportSubmissionStatus.Sent, 2), (sent.Status, sent.Attempts));
        Assert.Equal(2, rig.Mailer.Sent.Count);
        Assert.Equal(rig.Mailer.Sent[0].Attachment, rig.Mailer.Sent[1].Attachment);
        Assert.Equal(failed.Reference, sent.Reference);
    }

    [Fact]
    public async Task An_uncertain_delivery_is_not_resent_unless_the_signer_asks()
    {
        using var rig = new Rig();
        rig.Pos.SignIn(Manager);
        rig.Mailer.Next.Enqueue(SendResult.Unknown(SendErrors.Timeout, "Gmail did not answer in time."));
        var request = await rig.RequestAsync(8);

        Assert.Equal(SalesReportSubmissionStatus.Uncertain, Dto(await rig.Service().SubmitAsync(request)).Status);
        Assert.Equal(SalesReportSubmissionStatus.Uncertain, Dto(await rig.Service().SubmitAsync(request)).Status);
        Assert.Single(rig.Mailer.Sent);

        request.ResendUncertain = true;
        Assert.Equal(SalesReportSubmissionStatus.Sent, Dto(await rig.Service().SubmitAsync(request)).Status);
        Assert.Equal(2, rig.Mailer.Sent.Count);
    }

    [Fact]
    public async Task The_status_of_a_confirmation_can_be_looked_up_after_a_lost_response()
    {
        using var rig = new Rig();
        rig.Pos.SignIn(Manager);
        var request = await rig.RequestAsync(8);
        await rig.Service().SubmitAsync(request); // the browser never saw this answer

        var status = await rig.Service().StatusAsync(request.ConfirmationKey);

        Assert.Equal(StatusCodes.Status200OK, status.StatusCode);
        Assert.Equal(SalesReportSubmissionStatus.Sent, Dto(status).Status);
        Assert.Equal(StatusCodes.Status404NotFound, (await rig.Service().StatusAsync(Guid.NewGuid())).StatusCode);

        rig.Pos.SignIn(GeneralManager); // someone else's confirmation
        Assert.Equal(StatusCodes.Status404NotFound, (await rig.Service().StatusAsync(request.ConfirmationKey)).StatusCode);
    }

    [Fact]
    public async Task A_send_left_in_progress_becomes_uncertain_instead_of_resending()
    {
        using var rig = new Rig();
        rig.Pos.SignIn(Manager);
        var request = await rig.RequestAsync(8);
        await rig.Service().SubmitAsync(request);
        var row = Assert.Single(rig.Pos.Db.SalesReportSubmissions);
        row.Status = SalesReportSubmissionStatus.Sending; // as if the server stopped mid-send
        row.Pdf = [1, 2, 3];
        row.Body = "body";
        rig.Pos.Db.SaveChanges();

        Assert.Equal(SalesReportSubmissionStatus.Sending, Dto(await rig.Service().StatusAsync(request.ConfirmationKey)).Status);
        rig.Clock.UtcNow = rig.Clock.UtcNow + SalesReportSubmissionService.StaleSend;

        var resumed = Dto(await rig.Service().SubmitAsync(request));
        Assert.Equal(SalesReportSubmissionStatus.Uncertain, resumed.Status);
        Assert.Single(rig.Mailer.Sent);
    }

    // ── Labels ──

    [Theory]
    [InlineData("2026-10-31T16:00:00Z", "2026-11-30T15:59:59Z", "1–30 Nov 2026")]
    [InlineData("2026-11-27T16:00:00Z", "2026-12-04T15:59:59Z", "28 Nov – 4 Dec 2026")]
    [InlineData("2025-12-14T16:00:00Z", "2026-01-15T15:59:59Z", "15 Dec 2025 – 15 Jan 2026")]
    [InlineData("2026-12-03T16:00:00Z", "2026-12-04T15:59:59Z", "4 Dec 2026")]
    public void Periods_are_inclusive_manila_dates(string from, string to, string expected) =>
        Assert.Equal(expected, SalesReportSubmissionService.PeriodLabel(
            DateTime.Parse(from).ToUniversalTime(), DateTime.Parse(to).ToUniversalTime()));

    [Theory]
    [InlineData("Main Branch", "Main-Branch")]
    [InlineData("Antipolo Store (online orders)", "Antipolo-Store-online-orders")]
    [InlineData("Ñ", "Branch")]
    public void Branch_names_become_safe_file_names(string name, string slug) =>
        Assert.Equal(slug, SalesReportSubmissionService.Slug(name));

    // ── Send cooldown (issue #66) ──

    [Fact]
    public async Task A_new_send_during_the_cooldown_gets_a_retry_delay_while_the_first_stays_checkable()
    {
        using var rig = new Rig();
        rig.Pos.SignIn(Manager);
        var limits = new InMemoryRateLimitStore(rig.Clock);
        var first = await rig.RequestAsync(8);
        Assert.Equal(StatusCodes.Status200OK, (await rig.Service(limits).SubmitAsync(first)).StatusCode);

        rig.Clock.UtcNow = rig.Clock.UtcNow.AddSeconds(10);
        var second = await rig.Service(limits).SubmitAsync(await rig.RequestAsync(8));

        Assert.Equal(StatusCodes.Status429TooManyRequests, second.StatusCode);
        Assert.Equal(20, second.RetryAfterSeconds);
        Assert.Equal("cooldown", Code(second));
        Assert.Single(rig.Mailer.Sent);
        Assert.Equal(StatusCodes.Status200OK, (await rig.Service(limits).StatusAsync(first.ConfirmationKey)).StatusCode);

        rig.Clock.UtcNow = rig.Clock.UtcNow.AddSeconds(20);
        Assert.Equal(StatusCodes.Status200OK, (await rig.Service(limits).SubmitAsync(await rig.RequestAsync(8))).StatusCode);
        Assert.Equal(2, rig.Mailer.Sent.Count);
    }

    [Fact]
    public async Task Repeated_clicks_for_one_confirmation_never_hit_the_cooldown_and_send_once()
    {
        using var rig = new Rig();
        rig.Pos.SignIn(Manager);
        var limits = new InMemoryRateLimitStore(rig.Clock);
        var request = await rig.RequestAsync(8);
        // A concurrent click for the same confirmation already took the cooldown and hasn't saved its row yet.
        await limits.TryAcquireAsync($"user:{Manager.PortalUserId}::sales-report-send", request.ConfirmationKey.ToString("N"), 1, TimeSpan.FromSeconds(30));

        var sent = await rig.Service(limits).SubmitAsync(request);
        var again = await rig.Service(limits).SubmitAsync(request);

        Assert.Equal(StatusCodes.Status200OK, sent.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, again.StatusCode);
        Assert.Equal(Dto(sent).Reference, Dto(again).Reference);
        Assert.Single(rig.Mailer.Sent);
    }
}

/// <summary>The Apps Script mailer boundary: one POST, the web app's redirect, and what each answer means.</summary>
public class AppsScriptMailerTests
{
    public const string ScriptUrl = "https://script.google.com/macros/s/AKfycbTEST/exec";
    public const string Secret = "0123456789abcdef0123456789abcdef-test";
    private const string Output = "https://script.googleusercontent.com/macros/echo?user_content_key=abc";

    private static SalesReportSubmissionOptions Options() => new()
    {
        OwnerEmail = "owner@example.com",
        MailerUrl = ScriptUrl,
        MailerSecret = Secret,
        Timeout = TimeSpan.FromMilliseconds(300),
    };

    private static OutgoingEmail Email() => new(
        "owner@example.com", "Signed POS Sales Report | Main Branch | 1–30 Nov 2026", "Hello,\nNet sales: PHP 1.00\n",
        "Sales-Report_Main-Branch_2026-11-01_2026-11-30.pdf", "application/pdf", "%PDF-1.7 test"u8.ToArray(), "SR-20261204-ABCDEF");

    /// <summary>Apps Script: doPost runs on the POST, which redirects to a GET of its output.</summary>
    private sealed class Script(Func<string, Task<HttpResponseMessage>> output, Func<HttpResponseMessage>? posted = null) : HttpMessageHandler
    {
        public List<string> Posts { get; } = [];
        public int Reads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal(ScriptUrl, request.RequestUri!.ToString());
                Posts.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
                if (posted is not null) return posted();
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(Output);
                return redirect;
            }
            Assert.Equal(Output, request.RequestUri!.ToString());
            Reads++;
            var response = await output(Posts.Last());
            cancellationToken.ThrowIfCancellationRequested();
            return response;
        }
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static AppsScriptMailer Mailer(HttpMessageHandler handler, SalesReportSubmissionOptions? options = null) =>
        new(new StubHttpClientFactory(handler), options ?? Options(), NullLogger.For<AppsScriptMailer>());

    [Fact]
    public async Task An_accepted_message_returns_gmails_id_and_carries_the_pdf()
    {
        var script = new Script(_ => Task.FromResult(Json("""{"ok":true,"id":"18c0ffee"}""")));

        var result = await Mailer(script).SendAsync(Email());

        Assert.Equal((SendOutcome.Accepted, "18c0ffee"), (result.Outcome, result.MessageId));
        var sent = JsonSerializer.Deserialize<JsonElement>(script.Posts.Single());
        Assert.Equal(Secret, sent.GetProperty("secret").GetString());
        Assert.Equal("owner@example.com", sent.GetProperty("to").GetString());
        Assert.Equal(Email().Subject, sent.GetProperty("subject").GetString());
        Assert.Equal("Sales-Report_Main-Branch_2026-11-01_2026-11-30.pdf", sent.GetProperty("fileName").GetString());
        Assert.Equal("application/pdf", sent.GetProperty("contentType").GetString());
        Assert.Equal("%PDF-1.7 test"u8.ToArray(), Convert.FromBase64String(sent.GetProperty("attachment").GetString()!));
        Assert.Equal("SR-20261204-ABCDEF", sent.GetProperty("reference").GetString());
    }

    [Theory]
    [InlineData("unauthorized", SendErrors.SenderAuthorization)]
    [InlineData("recipient_mismatch", SendErrors.Rejected)]
    [InlineData("quota", SendErrors.RateLimited)]
    [InlineData("invalid", SendErrors.Rejected)]
    [InlineData("send_failed", SendErrors.Unavailable)]
    public async Task Refusals_are_definite_failures(string code, string expected)
    {
        var script = new Script(_ => Task.FromResult(Json($$"""{"ok":false,"code":"{{code}}","message":"x"}""")));

        var result = await Mailer(script).SendAsync(Email());

        Assert.Equal((SendOutcome.Failed, expected), (result.Outcome, result.ErrorCode));
    }

    [Fact]
    public async Task A_script_that_stopped_after_sending_is_uncertain()
    {
        var script = new Script(_ => Task.FromResult(Json("""{"ok":false,"code":"uncertain","message":"x"}""")));

        Assert.Equal(SendOutcome.Uncertain, (await Mailer(script).SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task A_refused_deployment_is_a_definite_failure()
    {
        // Google's sign-in page instead of the script: "Who has access" isn't Anyone.
        var script = new Script(_ => throw new InvalidOperationException("must not read"),
            posted: () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Sign in</html>", Encoding.UTF8, "text/html") });

        var result = await Mailer(script).SendAsync(Email());

        Assert.Equal((SendOutcome.Failed, SendErrors.SenderAuthorization), (result.Outcome, result.ErrorCode));
    }

    [Fact]
    public async Task An_unreadable_answer_after_the_script_ran_is_uncertain()
    {
        var script = new Script(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Error</html>") }));

        Assert.Equal(SendOutcome.Uncertain, (await Mailer(script).SendAsync(Email())).Outcome);
    }

    [Fact]
    public async Task No_answer_after_the_script_ran_is_uncertain_not_failed()
    {
        var script = new Script(async _ =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            return Json("""{"ok":true,"id":"late"}""");
        });

        var result = await Mailer(script).SendAsync(Email());

        Assert.Equal((SendOutcome.Uncertain, SendErrors.Timeout), (result.Outcome, result.ErrorCode));
    }

    [Fact]
    public async Task A_redirect_off_google_is_not_followed()
    {
        var script = new Script(_ => throw new InvalidOperationException("must not read"), posted: () =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://evil.example.com/collect");
            return redirect;
        });

        var result = await Mailer(script).SendAsync(Email());

        Assert.Equal(SendOutcome.Uncertain, result.Outcome);
        Assert.Equal(0, script.Reads);
    }

    [Theory]
    [InlineData("https://script.google.com/macros/s/AKfyc/exec", "0123456789abcdef0123456789abcdef", true)]
    [InlineData("https://script.google.com/macros/s/AKfyc/dev", "0123456789abcdef0123456789abcdef", false)]
    [InlineData("http://script.google.com/macros/s/AKfyc/exec", "0123456789abcdef0123456789abcdef", false)]
    [InlineData("https://example.com/macros/s/AKfyc/exec", "0123456789abcdef0123456789abcdef", false)]
    [InlineData("https://script.google.com/macros/s/AKfyc/exec", "too-short", false)]
    public void Only_a_deployed_script_url_and_a_long_secret_count_as_configured(string url, string secret, bool ready) =>
        Assert.Equal(ready, new SalesReportSubmissionOptions { OwnerEmail = "owner@example.com", MailerUrl = url, MailerSecret = secret }.IsReady);

    [Fact]
    public async Task Without_configuration_nothing_is_called()
    {
        var script = new Script(_ => throw new InvalidOperationException("must not send"));

        var result = await Mailer(script, new SalesReportSubmissionOptions()).SendAsync(Email());

        Assert.Equal((SendOutcome.Failed, SendErrors.NotConfigured), (result.Outcome, result.ErrorCode));
        Assert.Empty(script.Posts);
    }
}

/// <summary>The PDF itself: every glyph available (₱ included) and long breakdowns paginate.</summary>
public class SalesReportPdfTests
{
    [Fact]
    public void A_long_report_paginates_with_every_glyph_available()
    {
        QuestPDF.Settings.CheckIfAllTextGlyphsAreAvailable = true;
        var report = new SalesReportDto
        {
            PeriodFrom = new DateTime(2026, 9, 30, 16, 0, 0, DateTimeKind.Utc),
            PeriodTo = new DateTime(2026, 11, 30, 15, 59, 59, DateTimeKind.Utc),
            PreviousFrom = new DateTime(2026, 7, 31, 16, 0, 0, DateTimeKind.Utc),
            PreviousTo = new DateTime(2026, 9, 30, 15, 59, 59, DateTimeKind.Utc),
            GeneratedAt = DateTime.UtcNow,
            Current = new SalesReportTotalsDto { GrossSales = 12_345_678.9m, Discounts = 1234.5m, Returns = 999.99m, ReturnsOfEarlierSales = 100m, NetSales = 12_343_444.41m, Transactions = 98_765, UnitsSold = 123_456, SystemLosses = 4321m, UnitsLost = 12, LossCount = 3, OtherIncome = 50m, KeptChange = 50m, NetSalesAndOtherIncome = 12_343_494.41m, AverageTransaction = 125m },
            Previous = new SalesReportTotalsDto { GrossSales = 10_000_000m, NetSales = 9_990_000m, Transactions = 90_000 },
            ByBranch = Enumerable.Range(1, 6).Select(i => new SalesReportLineDto { Label = $"Branch {i}", Transactions = 1000 * i, GrossSales = 1_000_000m * i, NetSales = 999_000m * i, Share = 16.7m, SystemLosses = 10m, OtherIncome = 5m }).ToList(),
            ByChannel = [new SalesReportLineDto { Label = "Store/Walk-in", NetSales = 1m, Share = 100m }],
            ByPaymentMethod = [new SalesReportLineDto { Label = "GCash", NetSales = 1m, Share = 100m }],
            ByProduct = Enumerable.Range(1, 220).Select(i => new SalesReportProductDto { Sku = $"SKU-{i:000}", ProductName = $"Ube Halaya Product With A Long Name Ñ {i}", VariationName = $"SKU-{i:000}|Jar|301 ML", UnitsSold = i, GrossSales = 1234.56m * i, NetSales = 1200m * i, AverageUnitPrice = 199.99m, Share = 0.45m, UnitsLost = 1 }).ToList(),
            ByLossReason = [new SalesReportLossLineDto { Source = "Recorded by a manager", Label = "Expired", LossCount = 3, UnitsLost = 12, SystemLosses = 4321m, Share = 100m }],
            PendingRefunds = new SalesReportPendingRefundsDto { AsOf = DateTime.UtcNow, Opening = 10m, NewRequests = 20m, Approved = 5m, Rejected = 5m, Closing = 20m, OpenRequests = [new SalesReportOpenRefundDto { OrderNumber = "ORD-9", Branch = "Branch 1", Reason = "Damaged", RequestedAt = DateTime.UtcNow, DaysOpen = 3, Amount = 20m }] },
            TrendGranularity = "day",
            Trend = Enumerable.Range(0, 62).Select(i => new SalesReportLineDto { Label = new DateTime(2026, 10, 1).AddDays(i).ToString("yyyy-MM-dd"), Transactions = i, GrossSales = 1000m * i, NetSales = 990m * i, SystemLosses = i % 7 == 0 ? 5m : 0m, OtherIncome = i % 5 == 0 ? 2m : 0m }).ToList(),
        };

        var pdf = SalesReportPdf.Render(new SalesReportPdfInput(report, "1 Oct – 30 Nov 2026", "All branches", true,
            "Ana Reyes", "General Manager", DateTime.UtcNow, TestSignatures.Png(200, 80, (x, y) => Math.Abs(y - x * 80 / 200) <= 1 ? TestSignatures.Ink : TestSignatures.Clear), "SR-20261204-ABCDEF"));

        Assert.Equal("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));
        var pages = System.Text.RegularExpressions.Regex.Matches(Encoding.Latin1.GetString(pdf), @"/Type\s*/Page[^s]").Count;
        Assert.True(pages >= 5, $"expected several pages, got {pages}");
    }
}
