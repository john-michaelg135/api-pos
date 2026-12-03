using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Applications.SalesReportSubmissions;

/// <summary>One plain-text email with one attachment.</summary>
public sealed record OutgoingEmail(
    string To,
    string Subject,
    string Body,
    string AttachmentName,
    string AttachmentContentType,
    byte[] Attachment,
    // Our submission reference. The script remembers what it sent under it, so repeats of the same
    // reference return the first message instead of sending another copy.
    string Reference);

public enum SendOutcome
{
    /// <summary>Gmail accepted the message and returned its id.</summary>
    Accepted,

    /// <summary>Certainly not sent (refused before Gmail was asked to send). Safe to retry.</summary>
    Failed,

    /// <summary>The mailer may have run, but no definite answer came back. It may have been delivered.</summary>
    Uncertain,
}

public sealed record SendResult(SendOutcome Outcome, string? MessageId = null, string? ErrorCode = null, string? Error = null)
{
    public static SendResult Sent(string messageId) => new(SendOutcome.Accepted, messageId);
    public static SendResult Fail(string code, string message) => new(SendOutcome.Failed, null, code, message);
    public static SendResult Unknown(string code, string message) => new(SendOutcome.Uncertain, null, code, message);
}

public interface IReportMailer
{
    Task<SendResult> SendAsync(OutgoingEmail email, CancellationToken cancellationToken = default);
}

/// <summary>Why a send failed, as shown to the manager.</summary>
public static class SendErrors
{
    public const string NotConfigured = "not_configured";
    public const string SenderAuthorization = "sender_authorization";
    public const string RateLimited = "rate_limited";
    public const string Rejected = "rejected";
    public const string Unavailable = "gmail_unavailable";
    public const string Timeout = "timeout";
}

/// <summary>
/// Sends through a Google Apps Script web app (deploy/sales-report-mailer.gs) running as the
/// dedicated Gmail account: one HTTPS POST with the shared secret, the message and the PDF. The
/// script checks the secret and the recipient, sends with GmailApp and answers with Gmail's message
/// id. Apps Script always answers HTTP 200, so the outcome is read from its JSON.
/// Never logs message contents, attachments or the secret.
/// </summary>
public sealed class AppsScriptMailer : IReportMailer
{
    public const string HttpClientName = "SalesReportMailer";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SalesReportSubmissionOptions _options;
    private readonly ILogger<AppsScriptMailer> _logger;

    public AppsScriptMailer(IHttpClientFactory httpClientFactory, SalesReportSubmissionOptions options, ILogger<AppsScriptMailer> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _logger = logger;
    }

    public async Task<SendResult> SendAsync(OutgoingEmail email, CancellationToken cancellationToken = default)
    {
        if (!_options.IsReady)
            return SendResult.Fail(SendErrors.NotConfigured, "Emailing the Sales Report is not set up on the server.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        var client = _httpClientFactory.CreateClient(HttpClientName);

        // Until the script answers with a redirect we know it hasn't run; after that it may have sent.
        var scriptRan = false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _options.MailerUrl)
            {
                Content = JsonContent.Create(new MailerRequest(
                    _options.MailerSecret!, email.To, email.Subject, email.Body, email.AttachmentName,
                    email.AttachmentContentType, Convert.ToBase64String(email.Attachment), email.Reference, _options.SenderName)),
            };
            using var posted = await client.SendAsync(request, timeout.Token);

            // A web app runs doPost on this POST, then redirects once to where its output can be read.
            if (posted.StatusCode is HttpStatusCode.Found or HttpStatusCode.MovedPermanently or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect)
            {
                scriptRan = true;
                var location = posted.Headers.Location;
                if (location is null || !IsScriptOutput(location))
                {
                    _logger.LogWarning("Sales report mailer redirected somewhere unexpected.");
                    return SendResult.Unknown(SendErrors.Unavailable, "The mailer answered unexpectedly, so it is not known whether the email was sent.");
                }
                using var output = await client.GetAsync(location, timeout.Token);
                return await ReadAnswerAsync(output, scriptRan, timeout.Token);
            }

            return await ReadAnswerAsync(posted, scriptRan, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Sales report mailer timed out after {Seconds}s.", _options.Timeout.TotalSeconds);
            return SendResult.Unknown(SendErrors.Timeout, "The mailer did not answer in time, so it is not known whether the email was sent.");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Sales report mailer failed with {Error}.", ex.HttpRequestError);
            return !scriptRan && ex.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                ? SendResult.Fail(SendErrors.Unavailable, "The mailer could not be reached. Nothing was sent; try again shortly.")
                : SendResult.Unknown(SendErrors.Unavailable, "The connection to the mailer broke off, so it is not known whether the email was sent.");
        }
    }

    private async Task<SendResult> ReadAnswerAsync(HttpResponseMessage response, bool scriptRan, CancellationToken cancellationToken)
    {
        MailerAnswer? answer = null;
        try
        {
            answer = await response.Content.ReadFromJsonAsync<MailerAnswer>(cancellationToken);
        }
        catch (JsonException) { }
        catch (NotSupportedException) { }

        if (answer is null)
        {
            _logger.LogWarning("Sales report mailer returned HTTP {Status} without a readable answer.", (int)response.StatusCode);
            // Before the script ran, an HTML page is Google refusing the call (deployment access, a
            // removed deployment): nothing was sent. After it ran, we can't tell.
            return scriptRan
                ? SendResult.Unknown(SendErrors.Unavailable, "The mailer answered unexpectedly, so it is not known whether the email was sent.")
                : SendResult.Fail(SendErrors.SenderAuthorization,
                    "The mailer is not reachable as a web app. Ask the administrator to check its deployment (Execute as: Me, Who has access: Anyone).");
        }

        if (answer.Ok && !string.IsNullOrWhiteSpace(answer.Id)) return SendResult.Sent(answer.Id);
        if (answer.Ok)
            return SendResult.Unknown(SendErrors.Unavailable, "The mailer answered without a message id, so delivery could not be confirmed.");

        _logger.LogWarning("Sales report mailer refused the email ({Code}).", answer.Code ?? "no code");
        return Classify(answer.Code, answer.Message);
    }

    internal static SendResult Classify(string? code, string? message) => code switch
    {
        "unauthorized" => SendResult.Fail(SendErrors.SenderAuthorization,
            "The mailer refused the server's secret. Ask the administrator to make SALES_REPORT_MAILER_SECRET match the script."),
        "recipient_mismatch" => SendResult.Fail(SendErrors.Rejected,
            "The mailer only sends to its own owner address, which differs from SALES_REPORT_OWNER_EMAIL. Ask the administrator to make them match."),
        "quota" => SendResult.Fail(SendErrors.RateLimited, "Today's Gmail sending limit has been reached. Try again tomorrow."),
        "invalid" => SendResult.Fail(SendErrors.Rejected, "The mailer could not read the email. Ask the administrator to update the script."),
        // Gmail sent it but the script failed afterwards: don't call it failed.
        "uncertain" => SendResult.Unknown(SendErrors.Unavailable, "The mailer stopped after sending, so delivery could not be confirmed."),
        // The script catches Gmail's own errors before anything is sent.
        _ => SendResult.Fail(SendErrors.Unavailable, $"Gmail could not send the email{(string.IsNullOrWhiteSpace(message) ? "" : $": {Shorten(message)}")}. Try again shortly."),
    };

    private static string Shorten(string text) => text.Length <= 200 ? text : text[..200];

    // Web app output is served from googleusercontent.com.
    private static bool IsScriptOutput(Uri location) =>
        location.IsAbsoluteUri &&
        location.Scheme == Uri.UriSchemeHttps &&
        (location.Host == "script.googleusercontent.com" || location.Host.EndsWith(".googleusercontent.com", StringComparison.Ordinal));

    private sealed record MailerRequest(
        [property: JsonPropertyName("secret")] string Secret,
        [property: JsonPropertyName("to")] string To,
        [property: JsonPropertyName("subject")] string Subject,
        [property: JsonPropertyName("body")] string Body,
        [property: JsonPropertyName("fileName")] string FileName,
        [property: JsonPropertyName("contentType")] string ContentType,
        [property: JsonPropertyName("attachment")] string Attachment,
        [property: JsonPropertyName("reference")] string Reference,
        [property: JsonPropertyName("senderName")] string SenderName);

    private sealed record MailerAnswer(
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("code")] string? Code,
        [property: JsonPropertyName("message")] string? Message);
}
