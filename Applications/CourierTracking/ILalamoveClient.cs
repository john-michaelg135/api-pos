namespace Applications.CourierTracking;

/// <summary>Authenticated Lalamove order lookup (GET /v3/orders/{orderId}).</summary>
public interface ILalamoveClient
{
    Task<LalamoveLookup> GetOrderAsync(string providerOrderId, CancellationToken cancellationToken = default);
}

public enum LalamoveLookupOutcome
{
    Found,
    /// <summary>404: no such booking.</summary>
    NotFound,
    /// <summary>403: not visible to the company credentials, or older than Lalamove's 60-day window.</summary>
    Inaccessible,
    /// <summary>429: back off until the next run.</summary>
    RateLimited,
    /// <summary>Timeout, network failure, bad credentials, provider error or tracking switched off.</summary>
    Unavailable,
}

public sealed record LalamoveStop(string? Name, string? Address);

public sealed record LalamoveOrder(string OrderId, string Status, string? ShareLink, bool DriverAssigned, IReadOnlyList<LalamoveStop> Stops);

/// <param name="Category">A short, value-free reason for logs and the order's sync error (timeout, auth, http_502…).</param>
public sealed record LalamoveLookup(LalamoveLookupOutcome Outcome, LalamoveOrder? Order = null, string? Category = null)
{
    public static LalamoveLookup Fail(LalamoveLookupOutcome outcome, string category) => new(outcome, null, category);
}

/// <summary>Lalamove v3 order statuses and how POS reads them.</summary>
public static class LalamoveStatuses
{
    public const string AssigningDriver = "ASSIGNING_DRIVER";
    public const string OnGoing = "ON_GOING";
    public const string PickedUp = "PICKED_UP";
    public const string Completed = "COMPLETED";
    public const string Canceled = "CANCELED";
    public const string Rejected = "REJECTED";
    public const string Expired = "EXPIRED";

    public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal)
        { AssigningDriver, OnGoing, PickedUp, Completed, Canceled, Rejected, Expired };

    /// <summary>The booking won't move again: delivered, or ended without delivery.</summary>
    public static bool IsFinal(string? status) => status is Completed or Canceled or Rejected or Expired;

    /// <summary>Ended without delivery: staff review whether to rebook or treat it as a failed delivery.</summary>
    public static bool NeedsReview(string? status) => status is Canceled or Rejected or Expired;

    /// <summary>Progress order. Final statuses share the top rank.</summary>
    public static int Rank(string? status) => status switch
    {
        AssigningDriver => 1,
        OnGoing => 2,
        PickedUp => 3,
        Completed or Canceled or Rejected or Expired => 4,
        _ => 0,
    };

    /// <summary>Upper-case, and the British spelling some integrations send mapped to Lalamove's.</summary>
    public static string? Normalize(string? status)
    {
        var s = status?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(s)) return null;
        return s == "CANCELLED" ? Canceled : s;
    }
}
