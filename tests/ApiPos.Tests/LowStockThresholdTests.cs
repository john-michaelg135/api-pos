using System.Runtime.CompilerServices;
using Applications.Services;

namespace ApiPos.Tests;

public static class LowStockTestSetup
{
    /// <summary>
    /// Tests predate the store-wide level and count bell alerts on small made-up stock, so the assembly runs with
    /// it off (only rows with their own MinThreshold go low). The rule itself is covered below without it.
    /// </summary>
    [ModuleInitializer]
    public static void TurnOffStoreWideLevel() =>
        Environment.SetEnvironmentVariable(LowStockThreshold.EnvironmentKey, "0");
}

public class LowStockThresholdTests
{
    [Theory]
    [InlineData(null, 50)]
    [InlineData("", 50)]
    [InlineData("abc", 50)]
    [InlineData("-5", 50)]
    [InlineData("2.5", 50)]
    [InlineData(" 12 ", 12)]
    [InlineData("0", 0)]
    public void The_setting_is_a_whole_number_of_units_or_else_50(string? value, int expected) =>
        Assert.Equal(expected, LowStockThreshold.Parse(value));

    [Theory]
    [InlineData(19, 0, 20, true)]   // under the store-wide level
    [InlineData(20, 0, 20, false)]  // at the level is not low
    [InlineData(4, 5, 20, true)]    // the row's own level wins
    [InlineData(10, 5, 20, false)]
    [InlineData(0, 0, 0, false)]    // level off: never low
    public void An_item_is_low_under_its_level(int quantity, int minThreshold, int storeWide, bool low) =>
        Assert.Equal(low, LowStockThreshold.IsLow(quantity, minThreshold, storeWide));

    [Fact]
    public void A_row_without_its_own_level_uses_the_store_wide_one()
    {
        Assert.Equal(30, LowStockThreshold.For(0, 30));
        Assert.Equal(8, LowStockThreshold.For(8, 30));
    }
}
