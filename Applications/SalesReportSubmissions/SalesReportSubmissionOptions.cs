namespace Applications.SalesReportSubmissions;

/// <summary>
/// Where a signed Sales Report goes, and the mailer that sends it. All server-side: managers never
/// type an address, and the client can't choose one.
/// The mailer is a Google Apps Script web app deployed from a dedicated Gmail account
/// (deploy/sales-report-mailer.gs); it sends through that account's Gmail. See SALES-REPORT-EMAIL.md.
/// </summary>
public sealed class SalesReportSubmissionOptions
{
    public const string OwnerEmailVariable = "SALES_REPORT_OWNER_EMAIL";
    public const string MailerUrlVariable = "SALES_REPORT_MAILER_URL";
    public const string MailerSecretVariable = "SALES_REPORT_MAILER_SECRET";
    public const string SenderNameVariable = "SALES_REPORT_SENDER_NAME";
    public const string ScheduleEnabledVariable = "SALES_REPORT_SCHEDULE_ENABLED";
    public const string CronSecretVariable = "SALES_REPORT_CRON_SECRET";

    /// <summary>The shared secret must be at least this long (a random string, not a password).</summary>
    public const int MinSecretLength = 32;

    /// <summary>The owner who receives every signed report (one copy).</summary>
    public string? OwnerEmail { get; init; }

    /// <summary>The Apps Script web app's /exec URL (https://script.google.com/macros/s/…/exec).</summary>
    public string? MailerUrl { get; init; }

    /// <summary>The same random string as SECRET in the script.</summary>
    public string? MailerSecret { get; init; }

    public string SenderName { get; init; } = "Bren Raphael's POS";

    /// <summary>Deadline for one call to the mailer (Apps Script can take several seconds).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// The daily 10 PM all-locations Sales Summary (issue #64). On unless SALES_REPORT_SCHEDULE_ENABLED is
    /// "false"; it only runs once the owner's address and the mailer are configured too.
    /// </summary>
    public bool ScheduleEnabled { get; init; } = true;

    /// <summary>The bearer secret of the workflow that wakes the API at 10 PM (SALES_REPORT_CRON_SECRET).</summary>
    public string? CronSecret { get; init; }

    public bool HasRecipient => IsEmail(OwnerEmail);

    public bool HasMailerUrl =>
        Uri.TryCreate(MailerUrl, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host == "script.google.com" &&
        uri.AbsolutePath.StartsWith("/macros/s/", StringComparison.Ordinal) &&
        uri.AbsolutePath.EndsWith("/exec", StringComparison.Ordinal);

    public bool HasSecret => (MailerSecret?.Length ?? 0) >= MinSecretLength;

    public bool HasSender => HasMailerUrl && HasSecret;

    public bool IsReady => HasRecipient && HasSender;

    /// <summary>Names of the settings still missing or invalid (never their values).</summary>
    public IReadOnlyList<string> Missing()
    {
        var missing = new List<string>();
        if (!HasRecipient) missing.Add(OwnerEmailVariable);
        if (!HasMailerUrl) missing.Add(MailerUrlVariable);
        if (!HasSecret) missing.Add(MailerSecretVariable);
        return missing;
    }

    public static SalesReportSubmissionOptions FromEnvironment(Func<string, string?> read)
    {
        var senderName = read(SenderNameVariable)?.Trim();
        return new SalesReportSubmissionOptions
        {
            OwnerEmail = read(OwnerEmailVariable)?.Trim(),
            MailerUrl = read(MailerUrlVariable)?.Trim(),
            MailerSecret = read(MailerSecretVariable)?.Trim(),
            SenderName = string.IsNullOrWhiteSpace(senderName) ? "Bren Raphael's POS" : senderName,
            ScheduleEnabled = !string.Equals(read(ScheduleEnabledVariable)?.Trim(), "false", StringComparison.OrdinalIgnoreCase),
            CronSecret = read(CronSecretVariable)?.Trim() is { Length: >= MinSecretLength } secret ? secret : null,
        };
    }

    // One address, no display name, no header-breaking characters.
    private static bool IsEmail(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 254 &&
        value.IndexOfAny(['\r', '\n', ' ', ',', ';', '<', '>', '"']) < 0 &&
        value.IndexOf('@') is > 0 and var at &&
        at < value.Length - 3 &&
        value.IndexOf('.', at) > at + 1;
}
