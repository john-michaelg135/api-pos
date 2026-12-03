namespace Applications.SalesReportSubmissions;

/// <summary>
/// Where a signed Sales Report goes, and the Gmail account that sends it. All server-side:
/// managers never type an address, and the client can't choose one.
/// The sender is a dedicated Gmail account authorised once for the gmail.send scope; see
/// SALES-REPORT-EMAIL.md for provisioning the refresh token and rotating credentials.
/// </summary>
public sealed class SalesReportSubmissionOptions
{
    public const string OwnerEmailVariable = "SALES_REPORT_OWNER_EMAIL";
    public const string SenderAddressVariable = "GMAIL_SENDER_ADDRESS";
    public const string SenderNameVariable = "GMAIL_SENDER_NAME";
    public const string ClientIdVariable = "GMAIL_OAUTH_CLIENT_ID";
    public const string ClientSecretVariable = "GMAIL_OAUTH_CLIENT_SECRET";
    public const string RefreshTokenVariable = "GMAIL_OAUTH_REFRESH_TOKEN";

    /// <summary>The owner who receives every signed report (one copy).</summary>
    public string? OwnerEmail { get; init; }

    /// <summary>The dedicated Gmail account the OAuth refresh token belongs to.</summary>
    public string? SenderAddress { get; init; }

    public string SenderName { get; init; } = "Bren Raphael's POS";
    public string? ClientId { get; init; }
    public string? ClientSecret { get; init; }
    public string? RefreshToken { get; init; }

    /// <summary>Deadline for one call to Google (token refresh or send).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    public bool HasRecipient => IsEmail(OwnerEmail);

    public bool HasSender =>
        IsEmail(SenderAddress) &&
        !string.IsNullOrWhiteSpace(ClientId) &&
        !string.IsNullOrWhiteSpace(ClientSecret) &&
        !string.IsNullOrWhiteSpace(RefreshToken);

    public bool IsReady => HasRecipient && HasSender;

    /// <summary>Names of the settings still missing (never their values).</summary>
    public IReadOnlyList<string> Missing()
    {
        var missing = new List<string>();
        if (!HasRecipient) missing.Add(OwnerEmailVariable);
        if (!IsEmail(SenderAddress)) missing.Add(SenderAddressVariable);
        if (string.IsNullOrWhiteSpace(ClientId)) missing.Add(ClientIdVariable);
        if (string.IsNullOrWhiteSpace(ClientSecret)) missing.Add(ClientSecretVariable);
        if (string.IsNullOrWhiteSpace(RefreshToken)) missing.Add(RefreshTokenVariable);
        return missing;
    }

    public static SalesReportSubmissionOptions FromEnvironment(Func<string, string?> read)
    {
        var senderName = read(SenderNameVariable)?.Trim();
        return new SalesReportSubmissionOptions
        {
            OwnerEmail = read(OwnerEmailVariable)?.Trim(),
            SenderAddress = read(SenderAddressVariable)?.Trim(),
            SenderName = string.IsNullOrWhiteSpace(senderName) ? "Bren Raphael's POS" : senderName,
            ClientId = read(ClientIdVariable)?.Trim(),
            ClientSecret = read(ClientSecretVariable)?.Trim(),
            RefreshToken = read(RefreshTokenVariable)?.Trim(),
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
