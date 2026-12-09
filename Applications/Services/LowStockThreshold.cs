using System.Globalization;
using Domains.Entities;

namespace Applications.Services;

/// <summary>
/// The store-wide low-stock level, from <c>NEXT_PUBLIC_LOW_STOCK_THRESHOLD</c> (shared with web-pos, like the
/// institutional minimum weight). An item is low when its quantity is under the level. A stock row with its own
/// <see cref="Stock.MinThreshold"/> above 0 keeps that instead; 0 in the setting turns the store-wide level off.
/// </summary>
public static class LowStockThreshold
{
    public const string EnvironmentKey = "NEXT_PUBLIC_LOW_STOCK_THRESHOLD";
    public const int Fallback = 50;

    /// <summary>The configured store-wide level, read once at start-up (50 when unset or not a whole number).</summary>
    public static int Default { get; } = Parse(Environment.GetEnvironmentVariable(EnvironmentKey));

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
