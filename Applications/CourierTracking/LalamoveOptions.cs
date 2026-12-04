namespace Applications.CourierTracking;

/// <summary>
/// Lalamove courier tracking for institutional shipments (issue #31). Off unless
/// LALAMOVE_INTEGRATION is exactly "true" (any case): with it missing or false the API needs no
/// Lalamove credentials, makes no provider calls, runs no reconciliation and ignores webhooks, and
/// staff ship and confirm delivery with the tracking link as before. See LALAMOVE-TRACKING.md.
/// </summary>
public sealed class LalamoveOptions
{
    public const string FlagVariable = "LALAMOVE_INTEGRATION";
    public const string ApiKeyVariable = "LALAMOVE_API_KEY";
    public const string ApiSecretVariable = "LALAMOVE_API_SECRET";
    public const string MarketVariable = "LALAMOVE_MARKET";
    public const string EnvironmentVariable = "LALAMOVE_ENVIRONMENT";
    public const string WebhookPathVariable = "LALAMOVE_WEBHOOK_PATH";

    public const string SandboxBaseUrl = "https://rest.sandbox.lalamove.com";
    public const string ProductionBaseUrl = "https://rest.lalamove.com";

    /// <summary>The route Lalamove posts to; LALAMOVE_WEBHOOK_PATH overrides it behind a path-rewriting proxy.</summary>
    public const string DefaultWebhookPath = "/api-pos/webhooks/lalamove";

    /// <summary>LALAMOVE_INTEGRATION=true.</summary>
    public bool Requested { get; init; }
    public string? ApiKey { get; init; }
    public string? ApiSecret { get; init; }
    public string Market { get; init; } = "PH";

    /// <summary>"sandbox" or "production".</summary>
    public string Environment { get; init; } = "sandbox";

    /// <summary>The webhook path exactly as Lalamove calls it (part of the signed string).</summary>
    public string WebhookPath { get; init; } = DefaultWebhookPath;

    /// <summary>Deadline for one provider call.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(8);

    public bool IsProduction => string.Equals(Environment, "production", StringComparison.OrdinalIgnoreCase);
    public string BaseUrl => IsProduction ? ProductionBaseUrl : SandboxBaseUrl;

    // Sandbox keys start pk_test/sk_test, production keys pk_prod/sk_prod.
    private string ExpectedKeyPrefix => IsProduction ? "pk_prod" : "pk_test";
    private string ExpectedSecretPrefix => IsProduction ? "sk_prod" : "sk_test";

    public bool HasKey => !string.IsNullOrWhiteSpace(ApiKey) && ApiKey.StartsWith(ExpectedKeyPrefix, StringComparison.Ordinal);
    public bool HasSecret => !string.IsNullOrWhiteSpace(ApiSecret) && ApiSecret.StartsWith(ExpectedSecretPrefix, StringComparison.Ordinal);
    public bool HasMarket => Market.Length is >= 2 and <= 10 && Market.All(char.IsAsciiLetterUpper);

    /// <summary>Flag on and setup complete: lookups, webhooks and reconciliation run.</summary>
    public bool Enabled => Requested && HasKey && HasSecret && HasMarket;

    /// <summary>What staff get: manual (flag off), unavailable (on, setup incomplete) or enabled.</summary>
    public string Mode => !Requested ? CourierTrackingModes.Manual : Enabled ? CourierTrackingModes.Enabled : CourierTrackingModes.Unavailable;

    /// <summary>Names of the settings still missing or invalid (never their values).</summary>
    public IReadOnlyList<string> Missing()
    {
        var missing = new List<string>();
        if (!HasKey) missing.Add(ApiKeyVariable);
        if (!HasSecret) missing.Add(ApiSecretVariable);
        if (!HasMarket) missing.Add(MarketVariable);
        return missing;
    }

    public static LalamoveOptions FromEnvironment(Func<string, string?> read)
    {
        var environment = read(EnvironmentVariable)?.Trim().ToLowerInvariant();
        var path = read(WebhookPathVariable)?.Trim();
        var market = read(MarketVariable)?.Trim().ToUpperInvariant();
        return new LalamoveOptions
        {
            Requested = string.Equals(read(FlagVariable)?.Trim(), "true", StringComparison.OrdinalIgnoreCase),
            ApiKey = read(ApiKeyVariable)?.Trim(),
            ApiSecret = read(ApiSecretVariable)?.Trim(),
            Market = string.IsNullOrWhiteSpace(market) ? "PH" : market,
            Environment = environment == "production" ? "production" : "sandbox",
            WebhookPath = string.IsNullOrWhiteSpace(path) || !path.StartsWith('/') ? DefaultWebhookPath : path,
        };
    }
}

public static class CourierTrackingModes
{
    public const string Manual = "manual";
    public const string Unavailable = "unavailable";
    public const string Enabled = "enabled";
}
