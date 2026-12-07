namespace Api.Middlewares;

/// <summary>
/// Marks a controller action as rate-limited to prevent duplicate submissions
/// from button-spamming (e.g. double-clicking "Checkout" creating two orders).
///
/// The <see cref="RateLimitingMiddleware"/> enforces a per-user, per-endpoint
/// window. Requests beyond the allowed count within the window receive
/// HTTP 429 (Too Many Requests) with a Retry-After header.
///
/// Usage:
///   [RateLimit(WindowSeconds = 5, MaxRequests = 1)]   // one submit per 5s
///   [RateLimit(WindowSeconds = 10, MaxRequests = 3)]  // burst of 3 per 10s
///   [RateLimit(Policy = RateLimitPolicies.Transaction, Target = "orderId")] // per order, retunable
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false)]
public sealed class RateLimitAttribute : Attribute
{
    /// <summary>Length of the window, in seconds.</summary>
    public int WindowSeconds { get; set; } = 5;

    /// <summary>Maximum number of requests allowed within the window. Defaults to 1 (strict de-dupe).</summary>
    public int MaxRequests { get; set; } = 1;

    /// <summary>Optional human-friendly message returned in the 429 body.</summary>
    public string? Message { get; set; }

    /// <summary>
    /// Optional named policy (<see cref="RateLimitPolicies"/>) whose window and allowance the deployment can
    /// override; the values above are its defaults.
    /// </summary>
    public string? Policy { get; set; }

    /// <summary>
    /// Optional route value naming the resource (e.g. "orderId"). Set it when the limit is per target, so a
    /// manager can approve order A and then order B straight away; leave it unset to share one bucket per route.
    /// </summary>
    public string? Target { get; set; }

    /// <summary>
    /// Set only on actions that record their Idempotency-Key and replay it (see OrderDecisionRunner). Then a
    /// request with the key that opened the cooldown is a retry of that operation and goes through to its
    /// recorded result. Elsewhere the key is ignored, so it can't be used to skip the cooldown.
    /// </summary>
    public bool HonorsOperationKey { get; set; }
}
