using Api.Contracts.Inventory;
using Api.Contracts.StockRequests;
using Api.Controllers;
using Api.Middlewares;
using Applications.Services;
using Domains.Entities;
using Microsoft.AspNetCore.Mvc;

namespace ApiPos.Tests;

/// <summary>
/// Issue #82: Stock Management reads only what the open tab or item needs, scoped in the database, and the
/// movement history keeps correct balances when it reads one item or reaches its row limit.
/// </summary>
public class StockScopedReadsTests
{
    private static readonly CurrentUserContext Manager = PosHarness.Staff("portal-user-42", "Mira Reyes", "Manager", 8);
    private static readonly CurrentUserContext Owner = new()
    {
        PortalUserId = "portal-owner", Username = "owner", DisplayName = "Owner", Role = "Owner", IsSuperUser = true,
        LocationIds = [], Apps = ["POS"],
    };

    private static readonly DateTime T0 = new(2026, 11, 1, 2, 0, 0, DateTimeKind.Utc);

    private static void Seed(PosHarness pos)
    {
        pos.Db.Locations.Add(new Location { LocationId = 8, LocationName = "Antipolo Store", CreatedAt = T0 });
        pos.Db.Locations.Add(new Location { LocationId = 9, LocationName = "Makati Store", CreatedAt = T0 });
        pos.Db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya", ProductCategory = "Spreads" });
        pos.Db.Products.Add(new Product { ProductId = 2, ProductName = "Yema Spread", ProductCategory = "Spreads" });
        pos.Db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "UH-300|Jar|300g" });
        pos.Db.ProductVariations.Add(new ProductVariation { VariationId = 21, ProductId = 2, VariationName = "YS-250|Jar|250g", Sku = "YS-250" });
        pos.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = Manager.PortalUserId!, LocationId = 8, IsPrimary = true });
        pos.Db.SaveChanges();
    }

    private static InventoryService Inventory(PosHarness pos) => new(pos.Db, pos.Accessor, null!, pos.Audit);

    private static InventoryController Controller(PosHarness pos) => new(Inventory(pos))
    {
        ControllerContext = new ControllerContext { HttpContext = pos.Accessor.HttpContext! },
    };

    // ── Stock levels ──

    [Fact]
    public async Task Stock_levels_are_read_for_the_asked_branch_or_the_callers_branches()
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.Db.Stocks.AddRange(
            new Stock { VariationId = 11, LocationId = 8, Quantity = 5, UpdatedAt = T0 },
            new Stock { VariationId = 21, LocationId = 8, Quantity = 7, UpdatedAt = T0 },
            new Stock { VariationId = 11, LocationId = 9, Quantity = 3, UpdatedAt = T0 });
        pos.Db.SaveChanges();

        pos.SignIn(Manager);
        var mine = Assert.IsType<List<StockResponseDto>>(Assert.IsType<OkObjectResult>(await Controller(pos).GetAllStock(null)).Value);
        Assert.All(mine, row => Assert.Equal(8, row.LocationId));
        Assert.Equal(["Ube Halaya", "Yema Spread"], mine.Select(row => row.ProductName));
        Assert.Equal("YS-250", mine[1].Sku);
        Assert.Equal("UH-300", mine[0].Sku);

        var other = await Controller(pos).GetAllStock(9);
        Assert.Equal(403, Assert.IsType<ObjectResult>(other).StatusCode);

        pos.SignIn(Owner);
        var all = Assert.IsType<List<StockResponseDto>>(Assert.IsType<OkObjectResult>(await Controller(pos).GetAllStock(null)).Value);
        Assert.Equal(3, all.Count);
        var makati = Assert.IsType<List<StockResponseDto>>(Assert.IsType<OkObjectResult>(await Controller(pos).GetAllStock(9)).Value);
        Assert.Equal("Makati Store", Assert.Single(makati).LocationName);
    }

    [Fact]
    public async Task A_scoped_stock_read_reads_the_callers_branch_assignments_once_per_request()
    {
        // Issue #92: the location check, the allowed-branch list and the service each ask for the user; the branch
        // assignments behind those answers are read once per request, not once per question.
        using var pos = new PosHarness();
        Seed(pos);
        pos.Db.Stocks.Add(new Stock { VariationId = 11, LocationId = 8, Quantity = 5, UpdatedAt = T0 });
        pos.Db.SaveChanges();
        var manager = PosHarness.Staff("portal-user-42", "Mira Reyes", "Manager");
        pos.SignIn(manager);
        var http = pos.Accessor.HttpContext!;

        Assert.Equal([8], http.GetCurrentUser()!.LocationIds);
        // An assignment added mid-request is not read again by the same request...
        pos.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = manager.PortalUserId!, LocationId = 9 });
        pos.Db.SaveChanges();
        var rows = Assert.IsType<List<StockResponseDto>>(Assert.IsType<OkObjectResult>(await Controller(pos).GetAllStock(8)).Value);
        Assert.Equal(8, Assert.Single(rows).LocationId);
        Assert.Equal([8], http.GetCurrentUser()!.LocationIds);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Controller(pos).GetAllStock(9)).StatusCode);

        // ...the next request reads it.
        pos.SignIn(PosHarness.Staff("portal-user-42", "Mira Reyes", "Manager"));
        Assert.Equal([8, 9], pos.Accessor.HttpContext!.GetCurrentUser()!.LocationIds);

        // A different user placed in the same request's Items (as a middleware does) gets its own read.
        var other = PosHarness.Staff("portal-user-77", "Ana Cruz", "Manager");
        pos.Accessor.HttpContext!.Items["CurrentUser"] = other;
        Assert.Empty(pos.Accessor.HttpContext!.GetCurrentUser()!.LocationIds);
    }

    [Fact]
    public async Task A_manually_supplied_unassigned_branch_is_still_denied_on_every_read()
    {
        // Issue #92: web-pos now starts the stock read from the assigned branch before the branch directory loads.
        // The client's location ID proves nothing: the server keeps refusing a branch the caller isn't assigned to.
        using var pos = new PosHarness();
        Seed(pos);
        pos.Db.Stocks.Add(new Stock { VariationId = 11, LocationId = 9, Quantity = 3, UpdatedAt = T0 });
        pos.Db.SaveChanges();
        pos.SignIn(PosHarness.Staff("portal-user-42", "Mira Reyes", "Manager"));

        Assert.Equal(403, Assert.IsType<ObjectResult>(await Controller(pos).GetAllStock(9)).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Controller(pos).GetAllStock(404)).StatusCode);
        var mine = Assert.IsType<List<StockResponseDto>>(Assert.IsType<OkObjectResult>(await Controller(pos).GetAllStock(8)).Value);
        Assert.Empty(mine);
    }

    // ── Receipt history ──

    private static void SeedReceipts(PosHarness pos)
    {
        for (var i = 0; i < 25; i++)
        {
            pos.Db.StockReceivings.Add(new StockReceiving
            {
                ReceivingId = i + 1, VariationId = i % 2 == 0 ? 11 : 21, LocationId = 8, QuantityReceived = i + 1,
                ReceivedAt = T0.AddHours(i), TransferId = i == 24 ? "4471" : null,
                Notes = i == 24 ? "SCMS delivery 4471 (2 lines)" : "Counted at the door",
            });
        }
        pos.Db.StockReceivings.Add(new StockReceiving
        {
            ReceivingId = 100, VariationId = 11, LocationId = 9, QuantityReceived = 9, ReceivedAt = T0.AddDays(3), Notes = "Makati",
        });
        pos.Db.SaveChanges();
    }

    [Fact]
    public async Task Receipt_pages_are_scoped_counted_and_cut_in_the_database()
    {
        using var pos = new PosHarness();
        Seed(pos);
        SeedReceipts(pos);
        pos.SignIn(Manager);

        var first = Assert.IsType<StockReceivingPageDto>(Assert.IsType<OkObjectResult>(
            await Controller(pos).GetStockReceivingPage(new StockReceivingPageQueryDto { Page = 1, PageSize = 10 })).Value);
        Assert.Equal(25, first.Total);
        Assert.Equal(10, first.Items.Count);
        Assert.All(first.Items, row => Assert.Equal(8, row.LocationId));
        Assert.Equal(25, first.Items[0].ReceivingId);
        Assert.Equal("4471", first.Items[0].TransferId);
        Assert.Equal("IMS Delivery (2 lines)", first.Items[0].Notes);
        Assert.Equal("Yema Spread", first.Items[1].ProductName);

        // A page past the end answers with the last page.
        var late = Assert.IsType<StockReceivingPageDto>(Assert.IsType<OkObjectResult>(
            await Controller(pos).GetStockReceivingPage(new StockReceivingPageQueryDto { Page = 9, PageSize = 10 })).Value);
        Assert.Equal(3, late.Page);
        Assert.Equal(5, late.Items.Count);

        // Another branch is refused; the whole list is scoped too.
        Assert.Equal(403, Assert.IsType<ObjectResult>(
            await Controller(pos).GetStockReceivingPage(new StockReceivingPageQueryDto { LocationId = 9 })).StatusCode);
        var list = Assert.IsType<List<StockReceivingResponseDto>>(Assert.IsType<OkObjectResult>(await Controller(pos).GetStockReceivingHistory()).Value);
        Assert.Equal(25, list.Count);
        Assert.DoesNotContain(list, row => row.LocationId == 9);
    }

    [Theory]
    [InlineData("yema", 12)]
    [InlineData("ube jar", 14)] // Makati's receipt too: the owner sees every branch
    [InlineData("IMS", 1)]
    [InlineData("4471", 1)]
    public async Task Receipt_search_needs_every_word(string search, int expected)
    {
        using var pos = new PosHarness();
        Seed(pos);
        SeedReceipts(pos);
        pos.SignIn(Owner);

        var page = await Inventory(pos).GetStockReceivingPageAsync(new StockReceivingPageQueryDto { Search = search, PageSize = 100 }, null);

        Assert.Equal(expected, page.Total);
    }

    [Theory]
    [InlineData("11/1/2026")]
    [InlineData("2026-11-01")]
    [InlineData("Nov 1, 2026")]
    public async Task A_date_search_lists_that_manila_day(string search)
    {
        using var pos = new PosHarness();
        Seed(pos);
        SeedReceipts(pos);
        pos.SignIn(Owner);

        var page = await Inventory(pos).GetStockReceivingPageAsync(new StockReceivingPageQueryDto { Search = search, PageSize = 100 }, null);

        // Receipts are hourly from 10:00 Manila on Nov 1, so that day holds the first 14 (to 23:00).
        Assert.Equal(14, page.Total);
        Assert.Equal(Enumerable.Range(1, 14).Reverse(), page.Items.Select(row => row.ReceivingId));
    }

    // ── Open request counts ──

    [Fact]
    public async Task Open_request_counts_are_grouped_per_item_and_branch_in_scope()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var n = 0;
        void Request(int variation, int location, string status) => pos.Db.StockRequests.Add(new StockRequest
        {
            RequestId = $"SR-{++n:000000}", VariationId = variation, LocationId = location, Status = status, Quantity = 1,
            Sku = "x", Notes = "x", RequestedAt = T0,
        });
        Request(11, 8, StockRequestStatuses.Submitted);
        Request(11, 8, StockRequestStatuses.InTransit);
        Request(11, 8, StockRequestStatuses.Fulfilled);
        Request(21, 8, StockRequestStatuses.Cancelled);
        Request(11, 9, StockRequestStatuses.Approved);
        pos.Db.SaveChanges();

        var service = new StockRequestService(pos.Db, null!, pos.Accessor, pos.Audit, NullLogger.For<StockRequestService>());
        pos.SignIn(Manager);
        var mine = await service.CountOpenAsync(null);
        var only = Assert.Single(mine);
        Assert.Equal((11, 8, 2), (only.VariationId, only.LocationId, only.Count));

        pos.SignIn(Owner);
        var all = await service.CountOpenAsync(null);
        Assert.Equal(2, all.Count);
        Assert.Equal(1, Assert.Single(await service.CountOpenAsync(9)).Count);
    }

    // ── Movement history ──

    [Fact]
    public async Task One_items_movements_reconcile_legacy_rows_with_the_right_balances()
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.Db.Stocks.AddRange(
            new Stock { VariationId = 11, LocationId = 8, Quantity = 14, UpdatedAt = T0 },
            new Stock { VariationId = 21, LocationId = 8, Quantity = 40, UpdatedAt = T0 });
        // A receipt logged before the ledger existed, and one the ledger also has.
        pos.Db.StockReceivings.Add(new StockReceiving { ReceivingId = 1, VariationId = 11, LocationId = 8, QuantityReceived = 10, ReceivedAt = T0, TransferId = "77" });
        pos.Db.StockReceivings.Add(new StockReceiving { ReceivingId = 2, VariationId = 11, LocationId = 8, QuantityReceived = 6, ReceivedAt = T0.AddHours(5) });
        pos.Db.StockMovements.Add(new StockMovement { StockMovementId = 1, VariationId = 11, LocationId = 8, QuantityDelta = 6, MovementType = "Receipt", OccurredAt = T0.AddHours(5) });
        // A paid order before the ledger, with another item on it.
        var order = new Order { OrderId = 500, OrderNumber = "ORD-500", LocationId = 8, PaymentStatus = "Paid", OrderStatus = "Completed", CreatedAt = T0.AddHours(2) };
        order.OrderItems.Add(new OrderItem { OrderId = 500, VariationId = 11, Quantity = 2 });
        order.OrderItems.Add(new OrderItem { OrderId = 500, VariationId = 21, Quantity = 4 });
        pos.Db.Orders.Add(order);
        // Another item's ledger row, which must not appear.
        pos.Db.StockMovements.Add(new StockMovement { StockMovementId = 2, VariationId = 21, LocationId = 8, QuantityDelta = 40, MovementType = "Receipt", OccurredAt = T0 });
        pos.Db.SaveChanges();
        pos.SignIn(Manager);

        var result = Assert.IsType<OkObjectResult>(await Controller(pos).GetStockMovements(8, null, null, 11));
        var rows = Assert.IsType<List<StockMovementResponseDto>>(result.Value);

        Assert.All(rows, row => Assert.Equal(11, row.VariationId));
        Assert.Equal(["Receipt", "Sale", "Receipt"], rows.Select(row => row.MovementType));
        Assert.Equal([6, -2, 10], rows.Select(row => row.QuantityDelta));
        Assert.Equal([(8, 14), (10, 8), (0, 10)], rows.Select(row => (row.QuantityBefore, row.QuantityAfter)));
        Assert.Equal("77", rows[2].TransferId);
        Assert.Equal("Antipolo Store", rows[0].LocationName);
    }

    [Fact]
    public async Task Reaching_the_ledger_limit_leaves_out_older_legacy_rows_so_balances_stay_right()
    {
        using var pos = new PosHarness();
        Seed(pos);
        // Three legacy receipts (+3) long ago, then 1,001 ledger receipts of one unit each.
        for (var i = 0; i < 3; i++)
            pos.Db.StockReceivings.Add(new StockReceiving { ReceivingId = i + 1, VariationId = 11, LocationId = 8, QuantityReceived = 1, ReceivedAt = T0.AddDays(-30).AddMinutes(i) });
        for (var i = 0; i < 1001; i++)
            pos.Db.StockMovements.Add(new StockMovement { StockMovementId = i + 1, VariationId = 11, LocationId = 8, QuantityDelta = 1, MovementType = "Adjustment", OccurredAt = T0.AddMinutes(i) });
        pos.Db.Stocks.Add(new Stock { VariationId = 11, LocationId = 8, Quantity = 1004, UpdatedAt = T0 });
        pos.Db.SaveChanges();

        var rows = await Inventory(pos).GetStockMovementsAsync(8, null, null, 11);

        // The 1,000th newest row marks where the ledger was cut: it and everything older are left out together.
        Assert.Equal(999, rows.Count);
        Assert.DoesNotContain(rows, row => row.MovementType == "Receipt");
        var oldest = rows[^1];
        Assert.Equal(5, oldest.QuantityBefore); // 3 legacy + the 2 oldest ledger rows came before it
        Assert.Equal(1004, rows[0].QuantityAfter);
        Assert.Equal(rows.Count, rows.Select(row => row.StockMovementId).Distinct().Count());
    }
}
