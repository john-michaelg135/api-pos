using Api.Contracts.Analytics;
using Api.Contracts.OrderManagement;
using Api.Middlewares;
using Applications.Services;
using Domains.Entities;

namespace ApiPos.Tests;

/// <summary>
/// Refunds in the Sales Report: a return lands in the period it was approved; a request still
/// waiting for a decision is disclosed as pending, never deducted; a rejection never touches sales.
/// Also: other income (forfeited deposits), the three sources of system losses, and statuses can't be set by hand.
/// </summary>
public class AccrualRefundReportTests
{
    private static readonly CurrentUserContext Cashier = PosHarness.Staff("portal-cashier-7", "Ana Cruz", "Cashier", 8);
    private static readonly CurrentUserContext Manager = PosHarness.Staff("portal-user-42", "Mira Reyes", "Manager", 8);

    // Manila month boundaries, in UTC.
    private static readonly DateTime NovStart = new(2026, 10, 31, 16, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime DecStart = new(2026, 11, 30, 16, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime JanStart = new(2026, 12, 31, 16, 0, 0, DateTimeKind.Utc);

    private static OrderManagementService Seed(PosHarness pos, string orderType = "Walk-in", string orderStatus = "Completed", string paymentStatus = "Paid")
    {
        pos.Db.Locations.Add(new Location { LocationId = 8, LocationName = "Antipolo Store Branch", CreatedAt = DateTime.UtcNow });
        pos.Db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya Smooth", ProductCategory = "Spreads" });
        pos.Db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "UHS-301|Jar|301 ML" });
        pos.Db.Orders.Add(new Order
        {
            OrderId = 47, OrderNumber = "ORD-20261130-0006", OrderType = orderType, OrderSource = "POS", LocationId = 8,
            PaymentMethod = "Cash", PaymentStatus = paymentStatus, OrderStatus = orderStatus, TotalAmount = 310m,
            CreatedAt = DecStart.AddHours(-4), UpdatedAt = DecStart.AddHours(-4), // Nov 30, 8 PM Manila
        });
        pos.Db.OrderItems.Add(new OrderItem { OrderId = 47, VariationId = 11, Quantity = 1, UnitPrice = 310m, Subtotal = 310m });
        pos.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = Manager.PortalUserId!, LocationId = 8, IsPrimary = true });
        pos.Db.SaveChanges();
        return new OrderManagementService(pos.Db, new NoopInventory(), pos.Accessor, pos.Audit, new FakeStaffIdentity(pos.Accessor));
    }

    private static void AddRequest(PosHarness pos, string status, DateTime requestedAt, DateTime? decidedAt)
    {
        pos.Db.RefundRequests.Add(new RefundRequest
        {
            OrderId = 47, VariationId = 11, LocationId = 8, QuantityToReturn = 1, RefundAmount = 310m,
            Reason = "Return (Sealed/Sellable Condition)", Status = status, RequestedBy = 7,
            CreatedAt = requestedAt, UpdatedAt = decidedAt ?? requestedAt,
            ApprovedAt = status == "Approved" ? decidedAt : null, DecidedAt = decidedAt,
        });
        pos.Db.SaveChanges();
    }

    private static Task<SalesReportDto> Report(PosHarness pos, DateTime from, DateTime toExclusive) =>
        new AnalyticsService(pos.Db, pos.Accessor).GetSalesReportAsync(new AnalyticsFilterDto
        {
            DateFrom = from,
            DateTo = toExclusive.AddMilliseconds(-1),
        });

    [Fact]
    public async Task A_refund_requested_in_November_and_approved_in_December_is_pending_in_November_and_a_December_return()
    {
        using var pos = new PosHarness();
        Seed(pos);
        AddRequest(pos, "Approved", requestedAt: DecStart.AddHours(-4), decidedAt: DecStart.AddDays(2)); // Nov 30 → Dec 3

        // November: the sale stands; the request is only disclosed as pending.
        var nov = await Report(pos, NovStart, DecStart);
        Assert.Equal((310m, 0m, 310m), (nov.Current.GrossSales, nov.Current.Returns, nov.Current.NetSales));
        Assert.Equal(0, nov.Current.RefundCount);
        Assert.Equal((0m, 310m, 0m, 0m, 310m),
            (nov.PendingRefunds.Opening, nov.PendingRefunds.NewRequests, nov.PendingRefunds.Approved, nov.PendingRefunds.Rejected, nov.PendingRefunds.Closing));
        var open = Assert.Single(nov.PendingRefunds.OpenRequests);
        Assert.Equal(("ORD-20261130-0006", 310m), (open.OrderNumber, open.Amount));

        // December: the return lands when approved, flagged as a refund of an earlier period's sale.
        var dec = await Report(pos, DecStart, JanStart);
        Assert.Equal((0m, 310m, -310m), (dec.Current.GrossSales, dec.Current.Returns, dec.Current.NetSales));
        Assert.Equal(310m, dec.Current.ReturnsOfEarlierSales);
        Assert.Equal(1, dec.Current.RefundCount);
        Assert.Equal((310m, 0m, 310m, 0m, 0m),
            (dec.PendingRefunds.Opening, dec.PendingRefunds.NewRequests, dec.PendingRefunds.Approved, dec.PendingRefunds.Rejected, dec.PendingRefunds.Closing));
        Assert.Empty(dec.PendingRefunds.OpenRequests);
    }

    [Fact]
    public async Task A_request_rejected_in_a_later_month_never_touches_sales()
    {
        using var pos = new PosHarness();
        Seed(pos);
        AddRequest(pos, "Rejected", requestedAt: DecStart.AddHours(-4), decidedAt: DecStart.AddDays(2));

        var nov = await Report(pos, NovStart, DecStart);
        Assert.Equal((0m, 310m), (nov.Current.Returns, nov.Current.NetSales));
        Assert.Equal(310m, nov.PendingRefunds.Closing);

        var dec = await Report(pos, DecStart, JanStart);
        Assert.Equal((0m, 0m), (dec.Current.Returns, dec.Current.NetSales));
        Assert.Equal((310m, 0m, 310m, 0m),
            (dec.PendingRefunds.Opening, dec.PendingRefunds.Approved, dec.PendingRefunds.Rejected, dec.PendingRefunds.Closing));
    }

    [Fact]
    public async Task A_request_rejected_in_the_same_month_leaves_nothing_behind()
    {
        using var pos = new PosHarness();
        Seed(pos);
        AddRequest(pos, "Rejected", requestedAt: DecStart.AddHours(-6), decidedAt: DecStart.AddHours(-5));

        var nov = await Report(pos, NovStart, DecStart);
        Assert.Equal((0m, 310m), (nov.Current.Returns, nov.Current.NetSales));
        Assert.Equal(0m, nov.PendingRefunds.Closing);
    }

    [Fact]
    public async Task The_owner_dashboard_summary_matches_the_report_per_branch()
    {
        using var pos = new PosHarness();
        Seed(pos);
        AddRequest(pos, "Pending", requestedAt: DecStart.AddHours(-4), decidedAt: null);

        var summary = await new AnalyticsService(pos.Db, pos.Accessor).GetNetSalesSummaryAsync(NovStart, DecStart.AddTicks(-1), null);
        var nov = await Report(pos, NovStart, DecStart);

        Assert.Equal(nov.Current.NetSales, summary.NetSales);
        Assert.Equal(310m, summary.NetSales); // a pending request is not deducted
        Assert.Equal((310m, 1), (summary.RefundsPending, summary.RefundsPendingCount));
        Assert.Equal(310m, summary.RefundsPendingByLocation[8]);
    }

    [Fact]
    public async Task Filing_and_deciding_a_refund_records_the_amount_and_the_decision_time()
    {
        using var pos = new PosHarness();
        var orders = Seed(pos);
        pos.Db.PosUserPins.Add(new PosUserPin { AuthUserId = Manager.PortalUserId!, PinHash = ManagerPins.Hash("2468") });
        pos.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = Cashier.PortalUserId!, LocationId = 8, IsPrimary = true });
        pos.Db.SaveChanges();
        // Recent enough for the refund window.
        var order = pos.Db.Orders.Single();
        order.CreatedAt = DateTime.UtcNow;
        pos.Db.SaveChanges();

        pos.SignIn(Cashier);
        await orders.RequestRefundAsync(47, "Return (Sealed/Sellable Condition)", null, [new RefundItemDto { VariationId = 11, Quantity = 1 }]);
        var filed = pos.Db.RefundRequests.Single();
        Assert.Equal(310m, filed.RefundAmount);
        Assert.Null(filed.DecidedAt);

        pos.SignIn(Manager);
        await orders.ApproveRefundAsync(47, 0, "2468");
        Assert.NotNull(pos.Db.RefundRequests.Single().DecidedAt);
    }

    [Theory]
    [InlineData("Processing")]
    [InlineData("Completed")]
    [InlineData("Paid")]
    [InlineData("Pending")]
    [InlineData("Delivered")]
    public async Task A_status_cannot_be_set_by_hand(string target)
    {
        using var pos = new PosHarness();
        var orders = Seed(pos, orderStatus: target == "Completed" ? "Paid" : "Completed");
        pos.SignIn(Manager);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            orders.UpdateOrderStatusAsync(47, new UpdateOrderStatusDto { Status = target }));

        Assert.Contains("can't be changed by hand", error.Message);
        Assert.Empty(pos.Db.OrderStatusHistories);
    }

    [Fact]
    public async Task A_walk_in_sale_cannot_be_shipped()
    {
        using var pos = new PosHarness();
        var orders = Seed(pos, orderStatus: "Paid");
        pos.SignIn(Manager);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            orders.UpdateOrderStatusAsync(47, new UpdateOrderStatusDto { Status = "Shipped", ShipmentCourierReference = "https://track.test/abc" }));

        Assert.Contains("walk-in", error.Message);
    }

    [Fact]
    public async Task An_institutional_order_can_still_be_shipped()
    {
        using var pos = new PosHarness();
        var orders = Seed(pos, orderType: "Institutional", orderStatus: "Paid");
        pos.SignIn(Manager);

        var shipped = await orders.UpdateOrderStatusAsync(47, new UpdateOrderStatusDto { Status = "Shipped", ShipmentCourierReference = "https://track.test/abc" });

        Assert.Equal("Shipped", pos.Db.Orders.Single().OrderStatus);
        Assert.NotNull(shipped);
    }

    [Fact]
    public async Task A_forfeited_downpayment_is_other_income_not_a_sale_a_transaction_or_a_product()
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.Db.Orders.Add(new Order
        {
            OrderId = 60, OrderNumber = "ORD-20261115-0001", OrderType = "Institutional", OrderSource = "POS", LocationId = 8,
            PaymentMethod = "GCash", PaymentStatus = "Forfeited", OrderStatus = "Cancelled", TotalAmount = 1000m,
            CreatedAt = NovStart.AddDays(10), UpdatedAt = NovStart.AddDays(12), ApprovedAt = NovStart.AddDays(12),
        });
        pos.Db.Payments.Add(new Payment { OrderId = 60, AmountPaid = 500m, PaymentStatus = "Success", PaymentChannel = "GCash", PaidAt = NovStart.AddDays(10) });
        pos.Db.SaveChanges();

        var nov = await Report(pos, NovStart, DecStart);

        Assert.Equal(310m, nov.Current.GrossSales);
        Assert.Equal(310m, nov.Current.NetSales);
        Assert.Equal(500m, nov.Current.OtherIncome);
        Assert.Equal(810m, nov.Current.NetSalesAndOtherIncome);
        Assert.Equal((1, 310m), (nov.Current.Transactions, nov.Current.AverageTransaction));
        Assert.DoesNotContain(nov.ByProduct, p => p.ProductName == "Forfeited downpayment");
    }

    [Fact]
    public async Task System_losses_cover_recorded_losses_unsellable_refunds_and_damaged_deliveries()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var at = NovStart.AddDays(5);
        pos.Db.ProductPrices.Add(new ProductPrice { PriceId = 1, VariationId = 11, Price = 300m, IsActive = true, EffectiveFrom = NovStart.AddDays(-30), CreatedAt = NovStart.AddDays(-30) });
        // Recorded by a manager.
        pos.Db.StockAdjustments.Add(new StockAdjustment
        {
            AdjustmentId = 1, VariationId = 11, LocationId = 8, Quantity = -1, AdjustmentType = InventoryService.StockLossType,
            Status = "Approved", Reason = "Mishandled", LossReason = "Mishandled", UnitPrice = 300m, CreatedAt = at,
        });
        // Refunded as unsellable: written off when the refund was approved.
        pos.Db.StockMovements.Add(new StockMovement
        {
            VariationId = 11, LocationId = 8, QuantityDelta = -1, MovementType = "Loss", OrderId = 47,
            Notes = "Damaged/Expired (Unsellable)", OccurredAt = at,
        });
        // Damaged on delivery: 2 units never went into stock.
        pos.Db.StockTransfers.Add(new StockTransfer
        {
            TransferId = "TR-001", DestinationBranchId = "8", Status = "Completed", ReceivedAt = at, TransferDate = at,
            Items = [new StockTransferItem { ProductId = "p", ProductName = "Ube Halaya Smooth", Quantity = 10, ResolvedVariationId = 11, ReceivedQuantity = 8, DamagedQuantity = 2 }],
        });
        pos.Db.SaveChanges();

        var nov = await Report(pos, NovStart, DecStart);

        Assert.Equal(300m + 310m + 600m, nov.Current.SystemLosses);
        Assert.Equal(4, nov.Current.UnitsLost);
        Assert.Equal(3, nov.Current.LossCount);
        Assert.Equal(
            ["Recorded by a manager", "Refunded as unsellable", "Damaged on delivery"],
            nov.ByLossReason.Select(l => l.Source));
        Assert.Equal("Damaged/Expired (Unsellable)", nov.ByLossReason[1].Label);
        Assert.Equal("Delivery TR-001", nov.ByLossReason[2].Label);
        Assert.Equal(310m, nov.Current.NetSales); // losses never change net sales
    }
}
