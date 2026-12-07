namespace Api.Middlewares;

/// <summary>
/// US-POS-Rate-Limit: Protects transaction-critical endpoints (order creation,
/// payment/confirm, refunds, stock adjustments) from duplicate submissions caused
/// by button spamming / double-clicks / retried requests.
///
/// It only acts on endpoints decorated with <see cref="RateLimitAttribute"/>.
/// The key is identity + HTTP method + route template, plus the target resource
/// when the attribute names one. On breach it short-circuits with HTTP 429 and a
/// Retry-After header, so the second (duplicate) click never reaches the controller.
///
/// Issue #66: counts live in <see cref="IRateLimitStore"/>, the API database by
/// default, so every replica shares one allowance and a restart keeps a running
/// cooldown. On actions that honour operation keys, a request carrying the same
/// Idempotency-Key as the one that opened a cooldown is a retry of that operation
/// and goes through to its recorded result.
/// The 429 only says how long to wait: it is not the operation's outcome.
/// </summary>
public class RateLimitingMiddleware
{
    public const string IdempotencyHeader = "Idempotency-Key";

    private readonly RequestDelegate _next;
    private readonly ILogger<RateLimitingMiddleware> _logger;
    private readonly RateLimitOptions _options;
    private readonly IRateLimitStore _store;

    public RateLimitingMiddleware(RequestDelegate next, ILogger<RateLimitingMiddleware> logger, RateLimitOptions options, IRateLimitStore store)
    {
        _next = next;
        _logger = logger;
        _options = options;
        _store = store;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!_options.Enabled)
        {
            await _next(context);
            return;
        }

        // Only endpoints explicitly marked with [RateLimit] are throttled.
        var endpoint = context.GetEndpoint();
        var attribute = endpoint?.Metadata.GetMetadata<RateLimitAttribute>();
        if (attribute == null)
        {
            await _next(context);
            return;
        }

        var key = BuildKey(context, endpoint!, attribute);
        var (windowSeconds, maxRequests) = _options.Resolve(attribute);
        var holder = attribute.HonorsOperationKey ? OperationKey(context) : null;

        var decision = await _store.TryAcquireAsync(key, holder, maxRequests, TimeSpan.FromSeconds(windowSeconds), context.RequestAborted);
        if (decision.Allowed)
        {
            await _next(context);
            return;
        }

        _logger.LogWarning(
            "Rate limit hit: key={Key} window={Window}s max={Max}",
            key, windowSeconds, maxRequests);

        await WriteTooManyAsync(context, attribute.Message
            ?? "You're doing that too fast. Please wait a moment before trying again.", decision.RetryAfterSeconds);
    }

    /// <summary>HTTP 429 with Retry-After (seconds) and { message, retryAfterSeconds }.</summary>
    public static async Task WriteTooManyAsync(HttpContext context, string message, int retryAfterSeconds)
    {
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await context.Response.WriteAsJsonAsync(new
        {
            message,
            retryAfterSeconds
        });
    }

    /// <summary>The client's operation key, if it sent a usable one.</summary>
    public static string? OperationKey(HttpContext context)
    {
        var value = context.Request.Headers[IdempotencyHeader].ToString().Trim();
        return value.Length is > 0 and <= 100 ? value : null;
    }

    public static string BuildKey(HttpContext context, Endpoint endpoint, RateLimitAttribute attribute)
    {
        var key = $"{ResolveIdentity(context)}::{BuildRouteKey(context, endpoint)}";
        if (attribute.Target is { } target && context.Request.RouteValues.TryGetValue(target, out var id) && id is not null)
            key += $"::{target}={id}";
        return key;
    }

    /// <summary>
    /// Prefer the authenticated user's stable GUID (survives IP/proxy changes).
    /// Fall back to client IP for unauthenticated/dev requests so anonymous
    /// callers are still de-duplicated.
    /// </summary>
    public static string ResolveIdentity(HttpContext context)
    {
        var user = context.GetCurrentUser();
        if (user != null && user.Id != Guid.Empty)
            return $"user:{user.Id}";

        if (!string.IsNullOrWhiteSpace(user?.Username))
            return $"user:{user!.Username}";

        var ip = context.Connection.RemoteIpAddress?.ToString();
        return string.IsNullOrWhiteSpace(ip) ? "anon" : $"ip:{ip}";
    }

    /// <summary>
    /// Key by HTTP method + matched route pattern (not the raw path), so that a
    /// route without a <see cref="RateLimitAttribute.Target"/> shares one bucket per
    /// user regardless of id.
    /// </summary>
    private static string BuildRouteKey(HttpContext context, Endpoint endpoint)
    {
        var routePattern = (endpoint as RouteEndpoint)?.RoutePattern.RawText;
        var route = string.IsNullOrWhiteSpace(routePattern)
            ? context.Request.Path.Value ?? string.Empty
            : routePattern;
        return $"{context.Request.Method}:{route}";
    }
}
