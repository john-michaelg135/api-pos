using System.Globalization;
using Domains.Entities;

namespace Applications.Services;

/// <summary>
/// The store-wide low-stock level: the one saved on Manage → Settings → Stocks (web-pos#164), or else
/// <c>NEXT_PUBLIC_LOW_STOCK_THRESHOLD</c> (shared with web-pos, like the institutional minimum weight).
/// An item is low when its quantity is under the level. A stock row with its own
/// <see cref="Stock.MinThreshold"/> above 0 keeps that instead; 0 in the setting turns the store-wide level off.
/// </summary>
public static class LowStockThreshold
{
    public const string EnvironmentKey = "NEXT_PUBLIC_LOW_STOCK_THRESHOLD";
    public const int Fallback = 50;

    /// <summary>The environment's store-wide level, read once at start-up (50 when unset or not a whole number).</summary>
    public static int EnvironmentDefault { get; } = Parse(Environment.GetEnvironmentVariable(EnvironmentKey));

    private const int NotSaved = -1;
    private static int _saved = NotSaved;

    /// <summary>The level in force: the saved setting when there is one, else the environment's.</summary>
    public static int Default => Volatile.Read(ref _saved) is var saved and >= 0 ? saved : EnvironmentDefault;

    /// <summary>Puts the saved setting in force (null: back to the environment's level). See PosSettingsService.</summary>
    public static void UseSaved(int? units) => Volatile.Write(ref _saved, units is >= 0 ? units.Value : NotSaved);

    /// <summary>A whole number of units, 0 included; anything else is the fallback of 50.</summary>
    public static int Parse(string? value) =>
        int.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var units) ? units : Fallback;

    /// <summary>The level that applies to one stock row: its own threshold, or else the store-wide one.</summary>
    public static int For(int minThreshold) => For(minThreshold, Default);

    public static int For(int minThreshold, int storeWide) => minThreshold > 0 ? minThreshold : storeWide;

    /// <summary>True when the quantity is under the level (a level of 0 never reports low).</summary>
    public static bool IsLow(int quantity, int minThreshold) => IsLow(quantity, minThreshold, Default);

    public static bool IsLow(int quantity, int minThreshold, int storeWide)
    {
        var level = For(minThreshold, storeWide);
        return level > 0 && quantity < level;
    }
}
