using Applications.SeniorPwd;
using Applications.Services;
using Domains.Entities;

namespace ApiPos.Tests;

/// <summary>
/// Issue #79: the Sales Processing grid reads a branch's catalog in one query from its stock rows.
/// The rules it had before stay: only what the branch carries, its quantities, and unpriced items
/// only for those who price them.
/// </summary>
public class ProductGridTests
{
    private const int Antipolo = 1, Makati = 2, Elsewhere = 3;

    private static void Seed(PosHarness pos)
    {
        var db = pos.Db;
        var now = DateTime.UtcNow;
        db.Products.AddRange(
            new Product { ProductId = 1, ProductName = "Ube Jam", ProductCategory = "Jams", ProductImage = "jam.png", PosImage = "jam-pos.png" },
            new Product { ProductId = 2, ProductName = "Ube Halaya", ProductCategory = "Jams", ProductImage = "halaya.png" },
            new Product { ProductId = 3, ProductName = "Retired", ProductCategory = "Old", IsActive = false });
        db.ProductVariations.AddRange(
            new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "250 g" },
            new ProductVariation { VariationId = 12, ProductId = 1, VariationName = "500 g" },  // carried, sold out
            new ProductVariation { VariationId = 13, ProductId = 1, VariationName = "1 kg" },   // carried, no price yet
            new ProductVariation { VariationId = 21, ProductId = 2, VariationName = "Tub" },    // not carried at Antipolo
            new ProductVariation { VariationId = 22, ProductId = 2, VariationName = "Jar", IsActive = false },
            new ProductVariation { VariationId = 31, ProductId = 3, VariationName = "Any" });
        db.ProductPrices.AddRange(
            new ProductPrice { PriceId = 1, VariationId = 11, Price = 150m, EffectiveFrom = now, CreatedAt = now },
            new ProductPrice { PriceId = 2, VariationId = 11, Price = 120m, IsActive = false, EffectiveFrom = now, CreatedAt = now },
            new ProductPrice { PriceId = 3, VariationId = 12, Price = 280m, EffectiveFrom = now, CreatedAt = now },
            new ProductPrice { PriceId = 4, VariationId = 13, Price = 0m, EffectiveFrom = now, CreatedAt = now },
            new ProductPrice { PriceId = 5, VariationId = 21, Price = 90m, EffectiveFrom = now, CreatedAt = now },
            new ProductPrice { PriceId = 6, VariationId = 22, Price = 99m, EffectiveFrom = now, CreatedAt = now },
            new ProductPrice { PriceId = 7, VariationId = 31, Price = 50m, EffectiveFrom = now, CreatedAt = now });
        db.Stocks.AddRange(
            new Stock { StockId = 1, VariationId = 11, LocationId = Antipolo, Quantity = 7 },
            new Stock { StockId = 2, VariationId = 12, LocationId = Antipolo, Quantity = 0 },
            new Stock { StockId = 3, VariationId = 13, LocationId = Antipolo, Quantity = 4 },
            new Stock { StockId = 4, VariationId = 22, LocationId = Antipolo, Quantity = 5 },
            new Stock { StockId = 5, VariationId = 31, LocationId = Antipolo, Quantity = 5 },
            new Stock { StockId = 6, VariationId = 21, LocationId = Makati, Quantity = 3 },
            new Stock { StockId = 7, VariationId = 11, LocationId = Makati, Quantity = 1 });
        db.SaveChanges();
    }

    /// <summary>Signs in a staff member; their branches are read back from assignments, primary first.</summary>
    private static void SignIn(PosHarness pos, string id, string role, params int[] branches)
    {
        foreach (var (branch, i) in branches.Select((b, i) => (b, i)))
            pos.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = id, LocationId = branch, IsPrimary = i == 0 });
        pos.Db.SaveChanges();
        pos.SignIn(PosHarness.Staff(id, id, role, branches));
    }

    private static OrderEntryService Service(PosHarness pos) => new(
        pos.Db, new NoopInventory(), pos.Accessor, null!, pos.Audit, new FakeStaffIdentity(pos.Accessor), new SeniorPwdDiscountService(pos.Db, pos.Accessor, pos.Audit));

    [Fact]
    public async Task A_branch_gets_what_it_carries_with_its_quantities_and_prices()
    {
        using var pos = new PosHarness();
        Seed(pos);
        SignIn(pos, "manager-m", "Manager", Antipolo, Makati);

        var grid = await Service(pos).GetProductGridAsync(Antipolo, includeUnpriced: true);

        Assert.Equal([13, 11, 12], grid.Select(g => g.VariationId)); // by product, then "1 kg" < "250 g" < "500 g"
        var jam = grid.Single(g => g.VariationId == 11);
        Assert.Equal((150m, true, 7, true, "jam-pos.png"), (jam.Price, jam.HasPrice, jam.StockQuantity, jam.IsInStock, jam.ProductImage));
        var soldOut = grid.Single(g => g.VariationId == 12);
        Assert.Equal((280m, true, 0, false), (soldOut.Price, soldOut.HasPrice, soldOut.StockQuantity, soldOut.IsInStock));
        var unpriced = grid.Single(g => g.VariationId == 13);
        Assert.Equal((0m, false, 4, true), (unpriced.Price, unpriced.HasPrice, unpriced.StockQuantity, unpriced.IsInStock));
    }

    [Fact]
    public async Task Without_unpriced_only_sellable_prices_come_back()
    {
        using var pos = new PosHarness();
        Seed(pos);
        SignIn(pos, "manager-m", "Manager", Antipolo);

        var grid = await Service(pos).GetProductGridAsync(Antipolo);

        Assert.Equal([11, 12], grid.Select(g => g.VariationId));
        Assert.All(grid, g => Assert.True(g.HasPrice));
    }

    [Fact]
    public async Task A_cashier_gets_the_register_they_picked_and_never_unpriced_items()
    {
        using var pos = new PosHarness();
        Seed(pos);
        SignIn(pos, "cashier-a", "Cashier", Antipolo, Makati); // Antipolo is primary

        var grid = await Service(pos).GetProductGridAsync(Makati, includeUnpriced: true);

        Assert.Equal([21, 11], grid.Select(g => g.VariationId));
        Assert.Equal(1, grid.Single(g => g.VariationId == 11).StockQuantity); // Makati's quantity, not Antipolo's
    }

    [Fact]
    public async Task A_cashier_asking_for_a_branch_not_theirs_gets_their_own()
    {
        using var pos = new PosHarness();
        Seed(pos);
        SignIn(pos, "cashier-a", "Cashier", Antipolo);

        var grid = await Service(pos).GetProductGridAsync(Elsewhere);

        Assert.Equal([11, 12], grid.Select(g => g.VariationId));
    }

    [Fact]
    public async Task Without_a_branch_the_whole_catalog_comes_back_without_quantities()
    {
        using var pos = new PosHarness();
        Seed(pos);
        SignIn(pos, "owner", "Manager");

        var grid = await Service(pos).GetProductGridAsync(null, includeUnpriced: true);

        Assert.Equal([21, 13, 11, 12], grid.Select(g => g.VariationId));
        Assert.All(grid, g => Assert.Null(g.StockQuantity));
    }
}
