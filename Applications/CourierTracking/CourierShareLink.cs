namespace Applications.CourierTracking;

/// <summary>
/// The courier link staff paste when they confirm shipment of a delivery they booked themselves
/// (issue #106). This only checks the link's form. It does not prove the booking exists, that the
/// link opens, or that live tracking works: live status needs a separately linked Lalamove order ID.
/// web-pos repeats these rules in <c>courierTracking.ts</c> (<c>validateShareLink</c>).
/// </summary>
public static class CourierShareLink
{
    public const int MaxLength = 500;

    /// <summary>
    /// The trimmed link exactly as pasted (path and query left untouched), or the reason it was refused.
    /// Applies only to new shipments: links saved before these rules, including http ones, stay as they are.
    /// </summary>
    public static (string? Link, string? Error) Validate(string? raw)
    {
        var link = raw?.Trim();
        if (string.IsNullOrEmpty(link))
            return (null, "Paste the share link from your Lalamove booking before confirming shipment.");
        if (link.Length > MaxLength)
            return (null, $"The courier link must not exceed {MaxLength} characters.");
        if (link.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return (null, "The courier link can't contain spaces or line breaks. Copy it again from the booking.");
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return (null, "Enter the full courier link, starting with https://.");
        if (uri.Scheme != Uri.UriSchemeHttps)
            return (null, "Use the secure link that starts with https://. Links starting with http:// aren't accepted.");
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return (null, "The courier link can't contain a username or password.");
        if (string.IsNullOrEmpty(uri.Host) || !uri.Host.Contains('.'))
            return (null, "The courier link needs a full web address, such as https://share.lalamove.com/….");
        return (link, null);
    }
}
