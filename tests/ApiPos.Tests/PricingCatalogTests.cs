using Api.Contracts.ProductCatalog;
using Api.Controllers;
using Api.Middlewares;
using Applications.Services;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ApiPos.Tests;

/// <summary>
/// Issue #81: the Pricing screen reads its rows and counts in one call, scoped on the server to what the
/// viewer's branches carry, without stock rows or the detailed price history.
/// </summary>
public class PricingCatalogTests
{
    private static readonly DateTime T0 = new(2026, 6, 1, 2, 0, 0, DateTimeKind.Utc);
    private static readonly CurrentUserContext TwoBranchManager = PosHarness.Staff("portal-mgr-89", "Mira Reyes", "Manager", 8, 9);
    private static readonly CurrentUserContext UnassignedManager = PosHarness.Staff("portal-mgr-0", "Nobody Yet", "Manager");

    private static CurrentUserContext Owner()
    {
        var user = PosHarness.Staff("portal-owner", "Owner", "Super Admin");
        user.IsSuperUser = true;
        return user;
    }

    /// <summary>
    /// Ube Halaya: 11 at branches 8 and 9 (150 → 180 → 171, the last two saved at the same moment),
    /// 12 at branch 8 only (unpriced ₱0 placeholder, then 200), 13 at no branch (220 → 230).
    /// Polvoron: 21 at branch 10 only (90 → 95). Leche Flan: 31, not delivered anywhere, never priced.
    /// </summary>
    private static void Seed(PosHarness pos)
    {
        var db = pos.Db;
        foreach (var id in new[] { 8, 9, 10 })
            db.Locations.Add(new Location { LocationId = id, LocationName = $"Branch {id}", CreatedAt = T0 });
        db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya", ProductCategory = "Spreads" });
        db.Products.Add(new Product { ProductId = 2, ProductName = "Polvoron", ProductCategory = "Sweets" });
        db.Products.Add(new Product { ProductId = 3, ProductName = "Leche Flan", ProductCategory = "Desserts" });
        db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "UH-300|Jar|300g" });
        db.ProductVariations.Add(new ProductVariation { VariationId = 12, ProductId = 1, VariationName = "UH-500|Jar|500g" });
        db.ProductVariations.Add(new ProductVariation { VariationId = 13, ProductId = 1, VariationName = "UH-1K|Tub|1kg" });
        db.ProductVariations.Add(new ProductVariation { VariationId = 21, ProductId = 2, VariationName = "PV-12|Box|12pc" });
        db.ProductVariations.Add(new ProductVariation { VariationId = 31, ProductId = 3, VariationName = "LF-1|Llanera|1pc" });

        void Price(int id, int variation, decimal price, DateTime from, bool active = false) =>
            db.ProductPrices.Add(new ProductPrice { PriceId = id, VariationId = variation, Price = price, IsActive = active, EffectiveFrom = from, CreatedAt = from });
        Price(1, 11, 150m, T0);
        Price(2, 11, 180m, T0.AddDays(1));
        Price(3, 11, 171m, T0.AddDays(1), active: true);
        Price(4, 12, 0m, T0);
        Price(5, 12, 200m, T0.AddDays(2), active: true);
        Price(6, 13, 220m, T0);
        Price(7, 13, 230m, T0.AddDays(3), active: true);
        Price(8, 21, 90m, T0);
        Price(9, 21, 95m, T0.AddDays(1), active: true);

        db.Stocks.Add(new Stock { VariationId = 11, LocationId = 8, Quantity = 5, UpdatedAt = T0 });
        db.Stocks.Add(new Stock { VariationId = 11, LocationId = 9, Quantity = 3, UpdatedAt = T0 });
        db.Stocks.Add(new Stock { VariationId = 12, LocationId = 8, Quantity = 0, UpdatedAt = T0 });
        db.Stocks.Add(new Stock { VariationId = 21, LocationId = 10, Quantity = 7, UpdatedAt = T0 });
        db.PosUserLocations.Add(new PosUserLocation { AuthUserId = TwoBranchManager.PortalUserId!, LocationId = 8, IsPrimary = true });
        db.PosUserLocations.Add(new PosUserLocation { AuthUserId = TwoBranchManager.PortalUserId!, LocationId = 9 });
        db.SaveChanges();
    }

    private static ProductCatalogController Controller(PosHarness pos, ProductCatalogService catalog) =>
        new(catalog) { ControllerContext = new ControllerContext { HttpContext = pos.Accessor.HttpContext! } };

    [Fact]
    public async Task Branch_staff_get_the_union_of_what_their_branches_carry_once_each()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var catalog = new ProductCatalogService(pos.Db, pos.Audit);

        var pricing = await catalog.GetPricingAsync([8, 9]);

        var product = Assert.Single(pricing.Products);
        Assert.Equal("Ube Halaya", product.ProductName);
        Assert.Equal([11, 12], product.Variations.Select(v => Convert.ToInt32(v.VariationId)));
        Assert.Equal([171m, 200m], product.Variations.Select(v => v.CurrentPrice));
        // 11: 180 and 171 replaced a price; 12's ₱0 placeholder is not a price, so 200 is its first.
        Assert.Equal(2, pricing.PriceChanges);
    }

    [Fact]
    public async Task The_owner_sees_items_before_their_first_delivery()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var catalog = new ProductCatalogService(pos.Db, pos.Audit);

        var pricing = await catalog.GetPricingAsync(null);

        Assert.Equal(["Leche Flan", "Polvoron", "Ube Halaya"], pricing.Products.Select(p => p.ProductName));
        Assert.Null(Assert.Single(pricing.Products[0].Variations).CurrentPrice);
        Assert.Equal([11, 12, 13], pricing.Products[2].Variations.Select(v => Convert.ToInt32(v.VariationId)));
        Assert.Equal(4, pricing.PriceChanges); // 180, 171, 230, 95
    }

    [Fact]
    public async Task No_assigned_branch_sees_nothing_rather_than_everything()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var catalog = new ProductCatalogService(pos.Db, pos.Audit);

        var pricing = await catalog.GetPricingAsync([]);

        Assert.Empty(pricing.Products);
        Assert.Equal(0, pricing.PriceChanges);
    }

    [Theory]
    [InlineData(new[] { 8, 9 })]
    [InlineData(new[] { 10 })]
    [InlineData(null)]
    public async Task The_price_change_count_matches_the_history_rows_with_an_old_price(int[]? locations)
    {
        using var pos = new PosHarness();
        Seed(pos);
        var catalog = new ProductCatalogService(pos.Db, pos.Audit);

        var pricing = await catalog.GetPricingAsync(locations);
        var history = await catalog.GetPriceChangesAsync(null, null, locations);

        Assert.Equal(history.Count(h => h.Change != null), pricing.PriceChanges);
    }

    [Fact]
    public async Task A_new_price_is_counted_and_shown_after_a_save()
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.SignIn(TwoBranchManager);
        var catalog = new ProductCatalogService(pos.Db, pos.Audit, new FakeStaffIdentity(pos.Accessor));

        await catalog.SetVariationPriceAsync(12, new SetPriceDto { Price = 210m });
        var pricing = await catalog.GetPricingAsync([8, 9]);

        Assert.Equal(210m, pricing.Products[0].Variations.Single(v => Convert.ToInt32(v.VariationId) == 12).CurrentPrice);
        Assert.Equal(3, pricing.PriceChanges);
    }

    [Fact]
    public async Task The_endpoint_scopes_staff_to_their_assigned_branches()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var catalog = new ProductCatalogService(pos.Db, pos.Audit);

        pos.SignIn(TwoBranchManager);
        var staff = Assert.IsType<PricingCatalogDto>(Assert.IsType<OkObjectResult>(await Controller(pos, catalog).GetPricing()).Value);
        Assert.Equal([1], staff.Products.Select(p => Convert.ToInt32(p.ProductId)));

        pos.SignIn(UnassignedManager);
        var unassigned = Assert.IsType<PricingCatalogDto>(Assert.IsType<OkObjectResult>(await Controller(pos, catalog).GetPricing()).Value);
        Assert.Empty(unassigned.Products);

        pos.SignIn(Owner());
        var owner = Assert.IsType<PricingCatalogDto>(Assert.IsType<OkObjectResult>(await Controller(pos, catalog).GetPricing()).Value);
        Assert.Equal(3, owner.Products.Count);

        pos.SignIn(null);
        Assert.IsType<UnauthorizedObjectResult>(await Controller(pos, catalog).GetPricing());
    }

    [Fact]
    public async Task Price_history_endpoint_keeps_staff_to_their_branches()
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.SignIn(TwoBranchManager);
        var catalog = new ProductCatalogService(pos.Db, pos.Audit);

        var rows = Assert.IsType<List<PriceChangeDto>>(Assert.IsType<OkObjectResult>(
            await Controller(pos, catalog).GetPriceChanges(null, null)).Value);

        Assert.Equal([11, 12], rows.Select(r => r.VariationId).Distinct().Order());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_queries_translate_to_postgresql(bool scoped)
    {
        // No connection is opened: this only checks that Npgsql can turn the queries into SQL.
        using var db = new PosDbContext(new DbContextOptionsBuilder<PosDbContext>()
            .UseNpgsql("Host=localhost;Database=translate_only").Options);
        var catalog = new ProductCatalogService(db, null!);
        int[]? locations = scoped ? [8, 9] : null;

        var rows = catalog.PricingRows(locations).ToQueryString();
        var changes = catalog.PriceChangeRows(locations).ToQueryString();

        Assert.Contains("FROM", rows);
        Assert.Contains("EXISTS", changes);
        if (scoped) Assert.Contains("stock", rows, StringComparison.OrdinalIgnoreCase);
    }
}
