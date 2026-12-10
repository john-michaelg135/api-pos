using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Applications.CourierTracking;

/// <summary>A verified Lalamove webhook, reduced to what POS uses (no driver or recipient details).</summary>
public sealed record LalamoveWebhookEvent(
    string EventId,
    string EventType,
    string ProviderOrderId,
    string? Status,
    string? PreviousOrderId,
    DateTime OccurredAt);

public enum LalamoveWebhookCheck
{
    Valid,
    /// <summary>No event in the body (Lalamove's URL check, an empty post): answer 200, change nothing.</summary>
    Ping,
    /// <summary>Signature, key or shape is wrong: answer 401, change nothing.</summary>
    Rejected,
}

/// <summary>
/// Verifies and reads Lalamove webhooks. Lalamove signs each one: <c>signature</c> is the lower-case
/// hex HMAC-SHA256, with the API secret, of
/// <c>{timestamp}\r\nPOST\r\n{webhook path}\r\n\r\n{JSON of data}</c>, where timestamp is the body's
/// Unix-seconds <c>timestamp</c> and the JSON is <c>data</c> as JavaScript's JSON.stringify writes it.
/// The body is <c>{ apiKey, timestamp, signature, eventId, eventType, eventVersion, data }</c>.
/// </summary>
public static class LalamoveWebhook
{
    public const string StatusChanged = "ORDER_STATUS_CHANGED";
    public const string DriverAssigned = "DRIVER_ASSIGNED";
    public const string OrderReplaced = "ORDER_REPLACED";

    private static readonly JsonWriterOptions CompactWriter = new()
    {
        Indented = false,
        // JSON.stringify leaves non-ASCII text and HTML characters as they are.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static (LalamoveWebhookCheck Check, LalamoveWebhookEvent? Event, string? Reason) Read(
        string body, LalamoveOptions options, TimeProvider? clock = null)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        }
        catch (JsonException)
        {
            return (LalamoveWebhookCheck.Rejected, null, "unreadable");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (LalamoveWebhookCheck.Rejected, null, "unreadable");
            if (!root.TryGetProperty("eventType", out _) && !root.TryGetProperty("data", out _))
                return (LalamoveWebhookCheck.Ping, null, null);

            var signature = Text(root, "signature");
            var apiKey = Text(root, "apiKey");
            if (!root.TryGetProperty("timestamp", out var ts) || !root.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Object || string.IsNullOrEmpty(signature))
                return (LalamoveWebhookCheck.Rejected, null, "missing_fields");
            if (!string.Equals(apiKey, options.ApiKey, StringComparison.Ordinal))
                return (LalamoveWebhookCheck.Rejected, null, "api_key");

            var timestamp = ts.ValueKind switch
            {
                JsonValueKind.Number => ts.GetRawText(),
                JsonValueKind.String => ts.GetString() ?? string.Empty,
                _ => string.Empty,
            };
            if (timestamp.Length == 0 || !timestamp.All(char.IsAsciiDigit))
                return (LalamoveWebhookCheck.Rejected, null, "timestamp");

            if (!SignatureMatches(options.ApiSecret!, timestamp, options.WebhookPath, data, signature))
                return (LalamoveWebhookCheck.Rejected, null, "signature");

            var eventId = Text(root, "eventId")?.Trim();
            var eventType = Text(root, "eventType")?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(eventId) || eventId.Length > 100 || string.IsNullOrEmpty(eventType))
                return (LalamoveWebhookCheck.Rejected, null, "missing_fields");

            var orderId = data.TryGetProperty("order", out var order) && order.ValueKind == JsonValueKind.Object
                ? Text(order, "orderId")?.Trim()
                : null;
            var status = order.ValueKind == JsonValueKind.Object ? LalamoveStatuses.Normalize(Text(order, "status")) : null;
            var previous = Text(data, "prevOrderId")?.Trim();

            var sentAt = long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(Math.Min(seconds, 253402300799)).UtcDateTime
                : (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            var occurredAt = ProviderEventTime(ParseProviderTime(Text(data, "updatedAt")), sentAt);

            return (LalamoveWebhookCheck.Valid,
                new LalamoveWebhookEvent(eventId, eventType, orderId ?? string.Empty, status, string.IsNullOrEmpty(previous) ? null : previous, occurredAt),
                null);
        }
    }

    public static bool SignatureMatches(string secret, string timestamp, string path, JsonElement data, string signature)
    {
        var expected = Encoding.ASCII.GetBytes(signature.Trim().ToLowerInvariant());
        // The body as received, then as JSON.stringify would re-write it (they match for a compact body).
        foreach (var candidate in new[] { data.GetRawText(), Compact(data) })
        {
            var mine = Encoding.ASCII.GetBytes(Infrastructures.Externals.LalamoveClient.Sign(secret, timestamp, "POST", path, candidate));
            if (CryptographicOperations.FixedTimeEquals(mine, expected)) return true;
        }
        return false;
    }

    private static string Compact(JsonElement element)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, CompactWriter)) element.WriteTo(writer);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>Clock drift allowed between updatedAt and the signed send time.</summary>
    private static readonly TimeSpan UpdatedAtSlack = TimeSpan.FromMinutes(2);

    /// <summary>The PH market's offset. Lalamove writes updatedAt in market time but marks it "Z".</summary>
    private static readonly TimeSpan MarketOffset = TimeSpan.FromHours(8);

    /// <summary>
    /// When the event happened, in UTC. Lalamove's updatedAt is Philippine time labelled "Z": its own
    /// sample pairs timestamp 1775027436 (07:10:36Z) with updatedAt "15:10.00Z", and sandbox events
    /// showed 8 hours ahead in POS. An updatedAt that is ahead of the signed send time is read as
    /// market time; if it still doesn't fit, the send time is used. An event can't happen after it was sent.
    /// </summary>
    public static DateTime ProviderEventTime(DateTime? updatedAt, DateTime sentAt)
    {
        var latest = sentAt.Add(UpdatedAtSlack);
        if (updatedAt is not { } u) return sentAt;
        if (u <= latest) return u;
        var shifted = u - MarketOffset;
        return shifted <= latest ? shifted : sentAt;
    }

    // Lalamove's samples write "2026-04-01T15:10.00Z" (hh:mm.ss); accept that and ISO 8601.
    private static readonly Regex DottedTime = new(
        @"^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})[.:](\d{2})(?:\.\d+)?Z$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static DateTime? ParseProviderTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var m = DottedTime.Match(value.Trim());
        if (m.Success)
        {
            try
            {
                return new DateTime(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value),
                    int.Parse(m.Groups[4].Value), int.Parse(m.Groups[5].Value), int.Parse(m.Groups[6].Value), DateTimeKind.Utc);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.UtcDateTime
            : null;
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;
}

/// <summary>Lalamove order IDs: digits (they exceed 64-bit integers), stored as text.</summary>
public static class CourierBookingIds
{
    public static bool IsValid(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 64 && id.All(char.IsAsciiLetterOrDigit);

    /// <summary>Trims and removes spaces and dashes staff may paste with the ID.</summary>
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var id = new string(raw.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
        return IsValid(id) ? id : null;
    }
}
