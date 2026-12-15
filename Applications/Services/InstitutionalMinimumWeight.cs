using System.Globalization;

namespace Applications.Services;

/// <summary>
/// The least an institutional order may weigh, in whole kilograms, across the whole order (web-pos#164). An order at
/// exactly the minimum qualifies. The value saved on Manage → Settings → Orders applies; until one is saved,
/// <c>NEXT_PUBLIC_INSTITUTIONAL_MIN_WEIGHT_KG</c> (shared with web-pos), else 20 kg. Orders already placed keep
/// the weight they were accepted at: the minimum is only checked when an order is created.
/// </summary>
public static class InstitutionalMinimumWeight
{
    public const string EnvironmentKey = "NEXT_PUBLIC_INSTITUTIONAL_MIN_WEIGHT_KG";
    public const int Fallback = 20;
    public const int Max = 10_000;

    public static int EnvironmentDefault { get; } =
        int.TryParse(Environment.GetEnvironmentVariable(EnvironmentKey)?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var kg)
        && kg > 0 ? kg : Fallback;

    private static int _saved;

    /// <summary>The minimum in force.</summary>
    public static int Kg => Volatile.Read(ref _saved) is var saved and > 0 ? saved : EnvironmentDefault;

    /// <summary>Puts the saved setting in force (null: back to the environment's minimum). See PosSettingsService.</summary>
    public static void UseSaved(int? kg) => Volatile.Write(ref _saved, kg is > 0 ? kg.Value : 0);
}
