using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Applications.CourierTracking;

namespace Infrastructures.Externals;

/// <summary>
/// Lalamove v3 order lookup. Every call is signed:
/// <c>Authorization: hmac {key}:{timestamp}:{signature}</c>, where signature is the lower-case hex
/// HMAC-SHA256 of <c>{timestamp}\r\n{METHOD}\r\n{path}\r\n\r\n{body}</c> with the API secret and the
/// timestamp is Unix milliseconds. Never logs the secret, the share link or stop details.
/// </summary>
public sealed class LalamoveClient : ILalamoveClient
{
    public const string HttpClientName = "Lalamove";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly LalamoveOptions _options;
    private readonly ILogger<LalamoveClient> _logger;
    private readonly TimeProvider _clock;

    public LalamoveClient(IHttpClientFactory httpClientFactory, LalamoveOptions options, ILogger<LalamoveClient> logger, TimeProvider? clock = null)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public static string Sign(string secret, string timestamp, string method, string path, string body)
    {
        var raw = $"{timestamp}\r\n{method}\r\n{path}\r\n\r\n{body}";
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexStringLower(hash);
    }

    public async Task<LalamoveLookup> GetOrderAsync(string providerOrderId, CancellationToken cancellationToken = default)
    {
        // Belt and braces: with the flag off (or setup incomplete) nothing leaves this server.
        if (!_options.Enabled) return LalamoveLookup.Fail(LalamoveLookupOutcome.Unavailable, "disabled");
        if (!CourierBookingIds.IsValid(providerOrderId)) return LalamoveLookup.Fail(LalamoveLookupOutcome.NotFound, "invalid_id");

        var path = $"/v3/orders/{Uri.EscapeDataString(providerOrderId)}";
        var timestamp = _clock.GetUtcNow().ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var signature = Sign(_options.ApiSecret!, timestamp, "GET", path, string.Empty);

        using var request = new HttpRequestMessage(HttpMethod.Get, _options.BaseUrl + path);
        request.Headers.TryAddWithoutValidation("Authorization", $"hmac {_options.ApiKey}:{timestamp}:{signature}");
        request.Headers.TryAddWithoutValidation("Market", _options.Market);
        request.Headers.TryAddWithoutValidation("Request-ID", Guid.NewGuid().ToString());
        request.Headers.Accept.ParseAdd("application/json");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.Timeout);
        HttpResponseMessage response;
        try
        {
            response = await _httpClientFactory.CreateClient(HttpClientName).SendAsync(request, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Lalamove lookup for booking {BookingId} timed out.", providerOrderId);
            return LalamoveLookup.Fail(LalamoveLookupOutcome.Unavailable, "timeout");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Lalamove lookup for booking {BookingId} failed: {Error}.", providerOrderId, ex.HttpRequestError);
            return LalamoveLookup.Fail(LalamoveLookupOutcome.Unavailable, "network");
        }

        using (response)
        {
            switch (response.StatusCode)
            {
                case HttpStatusCode.NotFound:
                    return LalamoveLookup.Fail(LalamoveLookupOutcome.NotFound, "not_found");
                case HttpStatusCode.Forbidden:
                    return LalamoveLookup.Fail(LalamoveLookupOutcome.Inaccessible, "forbidden");
                case HttpStatusCode.TooManyRequests:
                    _logger.LogWarning("Lalamove rate limit reached on order lookup.");
                    return LalamoveLookup.Fail(LalamoveLookupOutcome.RateLimited, "rate_limited");
                case HttpStatusCode.Unauthorized:
                    _logger.LogError("Lalamove rejected the configured credentials (401). Check {Key}, {Secret} and {Environment}.",
                        LalamoveOptions.ApiKeyVariable, LalamoveOptions.ApiSecretVariable, LalamoveOptions.EnvironmentVariable);
                    return LalamoveLookup.Fail(LalamoveLookupOutcome.Unavailable, "auth");
            }
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Lalamove lookup for booking {BookingId} returned HTTP {Status}.", providerOrderId, (int)response.StatusCode);
                return LalamoveLookup.Fail(LalamoveLookupOutcome.Unavailable, $"http_{(int)response.StatusCode}");
            }

            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token);
                var order = ParseOrder(document.RootElement);
                if (order is null)
                {
                    _logger.LogWarning("Lalamove lookup for booking {BookingId} returned an unexpected body.", providerOrderId);
                    return LalamoveLookup.Fail(LalamoveLookupOutcome.Unavailable, "bad_response");
                }
                return new LalamoveLookup(LalamoveLookupOutcome.Found, order);
            }
            catch (Exception ex) when (ex is JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Lalamove lookup for booking {BookingId} returned an unreadable body.", providerOrderId);
                return LalamoveLookup.Fail(LalamoveLookupOutcome.Unavailable, "bad_response");
            }
        }
    }

    /// <summary>Reads <c>{ "data": { orderId, status, shareLink, driverId, stops[] } }</c>.</summary>
    public static LalamoveOrder? ParseOrder(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;
        var id = Text(data, "orderId");
        var status = LalamoveStatuses.Normalize(Text(data, "status"));
        if (string.IsNullOrEmpty(id) || status is null) return null;

        var stops = new List<LalamoveStop>();
        if (data.TryGetProperty("stops", out var stopList) && stopList.ValueKind == JsonValueKind.Array)
        {
            foreach (var stop in stopList.EnumerateArray().Take(20))
            {
                if (stop.ValueKind != JsonValueKind.Object) continue;
                stops.Add(new LalamoveStop(Text(stop, "name"), Text(stop, "address")));
            }
        }
        return new LalamoveOrder(id, status, Text(data, "shareLink"), !string.IsNullOrEmpty(Text(data, "driverId")), stops);
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;
}
