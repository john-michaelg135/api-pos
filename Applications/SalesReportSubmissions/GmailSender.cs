using System.Net;
using System.Net.Http.Json;
using System.Text;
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
    // Our submission reference, sent as an X- header so a copy can be traced in Gmail.
    string Reference);

public enum SendOutcome
{
    /// <summary>Gmail accepted the message and returned its id.</summary>
    Accepted,

    /// <summary>Gmail certainly did not send it (refused before or at the send call). Safe to retry.</summary>
    Failed,

    /// <summary>The send call went out but no definite answer came back. It may have been delivered.</summary>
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
/// Sends through the Gmail API over HTTPS (users.messages.send) as the dedicated sender account,
/// using an OAuth refresh token for the gmail.send scope only. Never logs message contents,
/// attachments or credentials.
/// </summary>
public sealed class GmailSender : IReportMailer
{
    public const string HttpClientName = "Gmail";
    public const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    public const string SendEndpoint = "https://gmail.googleapis.com/gmail/v1/users/me/messages/send";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SalesReportSubmissionOptions _options;
    private readonly ILogger<GmailSender> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTime _accessTokenExpires;

    public GmailSender(IHttpClientFactory httpClientFactory, SalesReportSubmissionOptions options, ILogger<GmailSender> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _logger = logger;
    }

    public async Task<SendResult> SendAsync(OutgoingEmail email, CancellationToken cancellationToken = default)
    {
        if (!_options.IsReady)
            return SendResult.Fail(SendErrors.NotConfigured, "Emailing the Sales Report is not set up on the server.");

        var (token, tokenFailure) = await AccessTokenAsync(forceRefresh: false, cancellationToken);
        if (tokenFailure is not null) return tokenFailure;

        var raw = Base64Url(BuildMime(email));
        var (result, unauthorized) = await PostSendAsync(token!, raw, cancellationToken);

        // An access token can be revoked before it expires (HTTP 401, nothing sent): refresh once and try again.
        if (unauthorized)
        {
            (token, tokenFailure) = await AccessTokenAsync(forceRefresh: true, cancellationToken);
            if (tokenFailure is not null) return tokenFailure;
            (result, _) = await PostSendAsync(token!, raw, cancellationToken);
        }

        return result;
    }

    private async Task<(SendResult Result, bool Unauthorized)> PostSendAsync(string token, string raw, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, SendEndpoint)
            {
                Content = JsonContent.Create(new { raw }),
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var response = await _httpClientFactory.CreateClient(HttpClientName).SendAsync(request, timeout.Token);

            if (response.IsSuccessStatusCode)
            {
                var sent = await ReadJsonAsync<GmailMessage>(response, timeout.Token);
                if (!string.IsNullOrWhiteSpace(sent?.Id)) return (SendResult.Sent(sent.Id), false);
                // Accepted, but we can't prove it with an id: don't let anyone resend blindly.
                _logger.LogWarning("Gmail returned HTTP {Status} without a message id.", (int)response.StatusCode);
                return (SendResult.Unknown(SendErrors.Unavailable, "Gmail answered without a message id, so delivery could not be confirmed."), false);
            }

            var reason = await ErrorReasonAsync(response, timeout.Token);
            _logger.LogWarning("Gmail send returned HTTP {Status} ({Reason}).", (int)response.StatusCode, reason ?? "no reason");
            return (Classify(response.StatusCode, reason), response.StatusCode == HttpStatusCode.Unauthorized);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Gmail send timed out after {Seconds}s.", _options.Timeout.TotalSeconds);
            return (SendResult.Unknown(SendErrors.Timeout, "Gmail did not answer in time, so it is not known whether the email was sent."), false);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Gmail send failed with {Error}.", ex.HttpRequestError);
            // Name resolution and connection errors happen before anything reaches Google.
            return (ex.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                ? SendResult.Fail(SendErrors.Unavailable, "Gmail could not be reached. Nothing was sent; try again shortly.")
                : SendResult.Unknown(SendErrors.Unavailable, "The connection to Gmail broke off, so it is not known whether the email was sent."), false);
        }
    }

    internal static SendResult Classify(HttpStatusCode status, string? reason) => (int)status switch
    {
        401 => SendResult.Fail(SendErrors.SenderAuthorization,
            "The Gmail sender's authorization has expired or was revoked. Ask the administrator to re-authorize it."),
        429 => SendResult.Fail(SendErrors.RateLimited, "Gmail's sending limit has been reached. Try again later."),
        403 when reason is "rateLimitExceeded" or "userRateLimitExceeded" or "dailyLimitExceeded" or "quotaExceeded" =>
            SendResult.Fail(SendErrors.RateLimited, "Gmail's sending limit has been reached. Try again later."),
        403 => SendResult.Fail(SendErrors.SenderAuthorization,
            "The Gmail sender is not allowed to send email. Ask the administrator to check its authorization."),
        >= 400 and < 500 => SendResult.Fail(SendErrors.Rejected, "Gmail refused the email. Ask the administrator to check the configured recipient."),
        // A server error on Google's side may come after the message was queued.
        _ => SendResult.Unknown(SendErrors.Unavailable, "Gmail reported an error, so it is not known whether the email was sent."),
    };

    private async Task<(string? Token, SendResult? Failure)> AccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && _accessToken is not null && DateTime.UtcNow < _accessTokenExpires)
                return (_accessToken, null);
            _accessToken = null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_options.Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = _options.ClientId!,
                    ["client_secret"] = _options.ClientSecret!,
                    ["refresh_token"] = _options.RefreshToken!,
                    ["grant_type"] = "refresh_token",
                }),
            };
            using var response = await _httpClientFactory.CreateClient(HttpClientName).SendAsync(request, timeout.Token);
            var body = await ReadJsonAsync<TokenResponse>(response, timeout.Token);

            if (response.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(body?.AccessToken))
            {
                _accessToken = body.AccessToken;
                // Refresh a minute early so a token never expires mid-send.
                _accessTokenExpires = DateTime.UtcNow.AddSeconds(Math.Max(60, body.ExpiresIn) - 60);
                return (_accessToken, null);
            }

            _logger.LogWarning("Gmail token refresh returned HTTP {Status} ({Error}).", (int)response.StatusCode, body?.Error ?? "no error code");
            return (null, (int)response.StatusCode is 400 or 401
                ? SendResult.Fail(SendErrors.SenderAuthorization,
                    "The Gmail sender's authorization has expired or was revoked. Ask the administrator to re-authorize it.")
                : SendResult.Fail(SendErrors.Unavailable, "Google sign-in for the Gmail sender is unavailable. Nothing was sent; try again shortly."));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Gmail token refresh timed out.");
            return (null, SendResult.Fail(SendErrors.Unavailable, "Google sign-in for the Gmail sender did not answer. Nothing was sent; try again shortly."));
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Gmail token refresh failed with {Error}.", ex.HttpRequestError);
            return (null, SendResult.Fail(SendErrors.Unavailable, "Google sign-in for the Gmail sender could not be reached. Nothing was sent; try again shortly."));
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>RFC 5322 message: a UTF-8 text body and one base64 attachment.</summary>
    internal byte[] BuildMime(OutgoingEmail email)
    {
        var boundary = "pos-" + Guid.NewGuid().ToString("N");
        var mime = new StringBuilder();
        mime.Append("From: ").Append(EncodeWord(_options.SenderName)).Append(" <").Append(_options.SenderAddress).Append(">\r\n");
        mime.Append("To: ").Append(email.To).Append("\r\n");
        mime.Append("Subject: ").Append(EncodeWord(email.Subject)).Append("\r\n");
        mime.Append("X-POS-Submission: ").Append(HeaderSafe(email.Reference)).Append("\r\n");
        mime.Append("MIME-Version: 1.0\r\n");
        mime.Append("Content-Type: multipart/mixed; boundary=\"").Append(boundary).Append("\"\r\n\r\n");

        mime.Append("--").Append(boundary).Append("\r\n");
        mime.Append("Content-Type: text/plain; charset=\"UTF-8\"\r\n");
        mime.Append("Content-Transfer-Encoding: base64\r\n\r\n");
        mime.Append(Wrap(Convert.ToBase64String(Encoding.UTF8.GetBytes(email.Body.Replace("\r\n", "\n").Replace("\n", "\r\n"))))).Append("\r\n");

        var name = HeaderSafe(email.AttachmentName).Replace("\"", "");
        mime.Append("--").Append(boundary).Append("\r\n");
        mime.Append("Content-Type: ").Append(email.AttachmentContentType).Append("; name=\"").Append(name).Append("\"\r\n");
        mime.Append("Content-Disposition: attachment; filename=\"").Append(name).Append("\"\r\n");
        mime.Append("Content-Transfer-Encoding: base64\r\n\r\n");
        mime.Append(Wrap(Convert.ToBase64String(email.Attachment))).Append("\r\n");
        mime.Append("--").Append(boundary).Append("--\r\n");
        return Encoding.ASCII.GetBytes(mime.ToString());
    }

    /// <summary>RFC 2047 encoded-word, so the en dash and accents in a subject survive.</summary>
    internal static string EncodeWord(string text)
    {
        text = HeaderSafe(text);
        return text.All(c => c is >= ' ' and <= '~')
            ? text
            : $"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(text))}?=";
    }

    private static string HeaderSafe(string value) => value.Replace("\r", " ").Replace("\n", " ");

    private static string Wrap(string base64)
    {
        var lines = new StringBuilder(base64.Length + base64.Length / 76 * 2);
        for (var i = 0; i < base64.Length; i += 76)
        {
            if (i > 0) lines.Append("\r\n");
            lines.Append(base64, i, Math.Min(76, base64.Length - i));
        }
        return lines.ToString();
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static async Task<T?> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static async Task<string?> ErrorReasonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await ReadJsonAsync<GmailErrorEnvelope>(response, cancellationToken);
        return body?.Error?.Errors?.FirstOrDefault()?.Reason ?? body?.Error?.Status;
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("error")] string? Error);

    private sealed record GmailMessage([property: JsonPropertyName("id")] string? Id);

    private sealed record GmailErrorEnvelope([property: JsonPropertyName("error")] GmailError? Error);

    private sealed record GmailError(
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("errors")] List<GmailErrorItem>? Errors);

    private sealed record GmailErrorItem([property: JsonPropertyName("reason")] string? Reason);
}
