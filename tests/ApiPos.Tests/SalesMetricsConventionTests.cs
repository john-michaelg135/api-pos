using Api.Contracts.Analytics;
using Applications.Services;
using Domains.Entities;

namespace ApiPos.Tests;

/// <summary>
/// Issue #24: gross sales − discounts − returns = net sales on every surface. A sale counts when it
/// is completed, a forfeited deposit is other income, stock losses never reduce sales, and the
/// owner's dashboard agrees with the Sales Report.
/// </summary>
public class SalesMetricsConventionTests
{
    // Manila month boundaries, in UTC.
    private static readonly DateTime FebStart = new(2025, 1, 31, 16, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime MarStart = new(2025, 2, 28, 16, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime AprStart = new(2025, 3, 31, 16, 0, 0, DateTimeKind.Utc);

    private static void SeedCatalog(PosHarness pos)
    {
        pos.Db.Locations.Add(new Location { LocationId = 8, LocationName = "Antipolo Store Branch", CreatedAt = MarStart.AddYears(-1) });
        pos.Db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya Smooth", ProductCategory = "Spreads" });
        pos.Db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "Jar 301 ML", Sku = "UHS-301" });
        pos.Db.SaveChanges();
    }

    // ₱1,000 gross, ₱100 Senior/PWD discount, ₱180 approved return, ₱50 forfeited deposit and
    // ₱40 of stock written off, all in March.
    private static void SeedMarch(PosHarness pos)
    {
        SeedCatalog(pos);
        var sold = MarStart.AddDays(9);
        pos.Db.Orders.Add(new Order
        {
            OrderId = 1, OrderNumber = "ORD-1", OrderType = "Store", OrderSource = "POS", LocationId = 8,
            PaymentMethod = "Cash", PaymentStatus = "Paid", OrderStatus = "Completed", TotalAmount = 900m,
            SeniorPwdId = "SC-1", SeniorPwdDiscountKind = "percent", CreatedAt = sold, UpdatedAt = sold,
        });
        pos.Db.OrderItems.Add(new OrderItem { OrderId = 1, VariationId = 11, Quantity = 2, UnitPrice = 500m, Subtotal = 900m, SeniorPwdDiscount = 100m });
        pos.Db.Payments.Add(new Payment { OrderId = 1, AmountPaid = 900m, PaymentStatus = "Success", PaymentChannel = "Cash", PaidAt = sold });
        pos.Db.RefundRequests.Add(new RefundRequest
        {
            OrderId = 1, VariationId = 11, LocationId = 8, QuantityToReturn = 1, RefundAmount = 180m,
            Reason = "Return (Sealed/Sellable Condition)", Status = "Approved", RequestedBy = 7,
            CreatedAt = MarStart.AddDays(18), UpdatedAt = MarStart.AddDays(19), ApprovedAt = MarStart.AddDays(19), DecidedAt = MarStart.AddDays(19),
        });
        AddForfeit(pos, paidAt: MarStart.AddDays(4), cancelledAt: MarStart.AddDays(14));
        pos.Db.StockAdjustments.Add(new StockAdjustment
        {
            AdjustmentId = 1, VariationId = 11, LocationId = 8, Quantity = -1, AdjustmentType = InventoryService.StockLossType,
            Status = "Approved", Reason = "Expired", LossReason = "Expired", UnitPrice = 40m, CreatedAt = MarStart.AddDays(11),
        });
        pos.Db.SaveChanges();
    }

    private static void AddForfeit(PosHarness pos, DateTime paidAt, DateTime cancelledAt)
    {
        pos.Db.Orders.Add(new Order
        {
            OrderId = 2, OrderNumber = "ORD-2", OrderType = "Institutional", OrderSource = "POS", LocationId = 8,
            PaymentMethod = "GCash", PaymentStatus = "Forfeited", OrderStatus = "Cancelled", TotalAmount = 500m,
            CreatedAt = paidAt, UpdatedAt = cancelledAt, ApprovedAt = cancelledAt,
        });
        pos.Db.Payments.Add(new Payment { OrderId = 2, AmountPaid = 50m, PaymentStatus = "Success", PaymentChannel = "GCash", PaidAt = paidAt });
        pos.Db.SaveChanges();
    }

    private static Task<SalesReportDto> Report(PosHarness pos, DateTime from, DateTime toExclusive) =>
        new AnalyticsService(pos.Db, pos.Accessor).GetSalesReportAsync(new AnalyticsFilterDto
        {
            DateFrom = from,
            DateTo = toExclusive.AddMilliseconds(-1),
        });

    private static Task<Api.Contracts.Dashboard.OwnerDashboardDto> Dashboard(PosHarness pos, DateOnly from, DateOnly to) =>
        new DashboardService(pos.Db, new AnalyticsService(pos.Db, pos.Accessor)).GetOwnerDashboardAsync(from, to, null);

    [Fact]
    public async Task Net_sales_is_gross_less_discounts_and_returns_with_other_income_and_losses_kept_apart()
    {
        using var pos = new PosHarness();
        SeedMarch(pos);

        var mar = (await Report(pos, MarStart, AprStart)).Current;

        Assert.Equal((1000m, 100m, 180m), (mar.GrossSales, mar.Discounts, mar.Returns));
        Assert.Equal(720m, mar.NetSales);
        Assert.Equal((50m, 770m), (mar.OtherIncome, mar.NetSalesAndOtherIncome));
        Assert.Equal(40m, mar.SystemLosses); // disclosed; net sales stay ₱720
        Assert.Equal((1, 2), (mar.Transactions, mar.UnitsSold));
        Assert.Equal(900m, mar.AverageTransaction); // gross less discounts: no forfeit, no later return
    }

    [Fact]
    public async Task Breakdowns_reconcile_to_net_sales_with_other_income_in_its_own_column()
    {
        using var pos = new PosHarness();
        SeedMarch(pos);

        var report = await Report(pos, MarStart, AprStart);

        Assert.Equal(report.Current.NetSales, report.ByProduct.Sum(p => p.NetSales));
        Assert.Equal(report.Current.NetSales, report.ByBranch.Sum(b => b.NetSales));
        Assert.Equal(report.Current.NetSales, report.ByChannel.Sum(c => c.NetSales));
        Assert.Equal(50m, report.ByChannel.Single(c => c.Label == "Institutional").OtherIncome);
        Assert.Equal(0m, report.ByChannel.Single(c => c.Label == "Institutional").GrossSales);
        Assert.Equal(report.Current.NetSales, report.Trend.Sum(t => t.NetSales));
        Assert.DoesNotContain(report.ByProduct, p => p.ProductName == "Forfeited downpayment");
    }

    [Fact]
    public async Task A_sale_counts_in_the_month_it_was_completed_and_a_closed_month_does_not_change()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        pos.Db.Orders.Add(new Order
        {
            OrderId = 5, OrderNumber = "ORD-5", OrderType = "Institutional", OrderSource = "POS", LocationId = 8,
            PaymentMethod = "BankTransfer", PaymentStatus = "Paid", OrderStatus = "Processing", TotalAmount = 2500m,
            CreatedAt = MarStart.AddHours(-6), UpdatedAt = MarStart.AddHours(-6), // Feb 28, 6 PM Manila
        });
        pos.Db.OrderItems.Add(new OrderItem { OrderId = 5, VariationId = 11, Quantity = 10, UnitPrice = 250m, Subtotal = 2500m });
        pos.Db.SaveChanges();

        var febBefore = (await Report(pos, FebStart, MarStart)).Current;

        // Delivered and completed on March 2.
        var order = pos.Db.Orders.Single(o => o.OrderId == 5);
        order.OrderStatus = "Completed";
        pos.Db.OrderStatusHistories.Add(new OrderStatusHistory { OrderId = 5, OldStatus = "Shipped", NewStatus = "Completed", CreatedAt = MarStart.AddDays(1) });
        pos.Db.SaveChanges();

        var febAfter = (await Report(pos, FebStart, MarStart)).Current;
        var mar = (await Report(pos, MarStart, AprStart)).Current;

        Assert.Equal((0m, 0), (febBefore.NetSales, febBefore.Transactions));
        Assert.Equal((0m, 0), (febAfter.NetSales, febAfter.Transactions));
        Assert.Equal((2500m, 1), (mar.NetSales, mar.Transactions));
    }

    [Fact]
    public async Task A_return_of_a_sale_completed_in_the_same_month_is_not_an_earlier_periods_sale()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        pos.Db.Orders.Add(new Order
        {
            OrderId = 5, OrderNumber = "ORD-5", OrderType = "Institutional", OrderSource = "POS", LocationId = 8,
            PaymentMethod = "Cash", PaymentStatus = "Paid", OrderStatus = "Completed", TotalAmount = 250m,
            CreatedAt = MarStart.AddHours(-6), UpdatedAt = MarStart.AddDays(1),
        });
        pos.Db.OrderItems.Add(new OrderItem { OrderId = 5, VariationId = 11, Quantity = 1, UnitPrice = 250m, Subtotal = 250m });
        pos.Db.OrderStatusHistories.Add(new OrderStatusHistory { OrderId = 5, OldStatus = "Shipped", NewStatus = "Completed", CreatedAt = MarStart.AddDays(1) });
        pos.Db.RefundRequests.Add(new RefundRequest
        {
            OrderId = 5, VariationId = 11, LocationId = 8, QuantityToReturn = 1, RefundAmount = 250m, Reason = "Return",
            Status = "Approved", RequestedBy = 7, CreatedAt = MarStart.AddDays(3), UpdatedAt = MarStart.AddDays(4), DecidedAt = MarStart.AddDays(4),
        });
        pos.Db.SaveChanges();

        var mar = (await Report(pos, MarStart, AprStart)).Current;

        Assert.Equal((250m, 250m, 0m), (mar.GrossSales, mar.Returns, mar.NetSales));
        Assert.Equal(0m, mar.ReturnsOfEarlierSales);
    }

    [Fact]
    public async Task A_deposit_paid_one_month_and_forfeited_the_next_is_collected_once_and_other_income_once()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        AddForfeit(pos, paidAt: FebStart.AddDays(24), cancelledAt: MarStart.AddDays(14));

        var feb = (await Report(pos, FebStart, MarStart)).Current;
        var mar = (await Report(pos, MarStart, AprStart)).Current;
        var febBoard = await Dashboard(pos, new DateOnly(2025, 2, 1), new DateOnly(2025, 2, 28));
        var marBoard = await Dashboard(pos, new DateOnly(2025, 3, 1), new DateOnly(2025, 3, 31));

        Assert.Equal((0m, 0m), (feb.OtherIncome, feb.NetSales));
        Assert.Equal((50m, 0m, 0m, 0), (mar.OtherIncome, mar.GrossSales, mar.NetSales, mar.Transactions));
        Assert.Equal((50m, 0m), (febBoard.Collections.Current, febBoard.OtherIncome.Current));
        Assert.Equal((0m, 50m), (marBoard.Collections.Current, marBoard.OtherIncome.Current));
    }

    [Fact]
    public async Task An_unsellable_return_reduces_net_sales_once_and_is_disclosed_as_a_loss()
    {
        using var pos = new PosHarness();
        SeedMarch(pos);
        pos.Db.StockMovements.Add(new StockMovement
        {
            VariationId = 11, LocationId = 8, QuantityDelta = -1, MovementType = "Loss", OrderId = 1,
            Notes = "Damaged/Expired (Unsellable)", OccurredAt = MarStart.AddDays(19),
        });
        pos.Db.SaveChanges();

        var mar = (await Report(pos, MarStart, AprStart)).Current;

        Assert.Equal((180m, 720m), (mar.Returns, mar.NetSales));
        Assert.Equal(40m + 500m, mar.SystemLosses);
    }

    [Fact]
    public async Task The_owner_dashboard_agrees_with_the_sales_report()
    {
        using var pos = new PosHarness();
        SeedMarch(pos);

        var report = await Report(pos, MarStart, AprStart);
        var board = await Dashboard(pos, new DateOnly(2025, 3, 1), new DateOnly(2025, 3, 31));

        Assert.Equal(report.Current.NetSales, board.NetSales.Current);
        Assert.Equal((report.Current.GrossSales, report.Current.Discounts, report.Current.Returns), (board.GrossSales, board.Discounts, board.Returns));
        Assert.Equal(report.Current.OtherIncome, board.OtherIncome.Current);
        Assert.Equal(report.Current.Transactions, (int)board.Transactions.Current);
        Assert.Equal(report.Current.AverageTransaction, board.AverageSaleValue.Current);
        Assert.Equal(report.Current.UnitsSold, (int)board.UnitsSold.Current);
        Assert.Equal(report.Current.SystemLosses, board.StockLosses.Current);
        // Payments (₱900 + ₱50) less the same ₱180 the report shows as returns.
        Assert.Equal(950m - report.Current.Returns, board.Collections.Current);
        Assert.Equal(report.Current.NetSales, board.SalesByBranch.Sum(b => b.NetSales));
        Assert.Equal(report.Current.NetSales, board.SalesByChannel.Sum(c => c.NetSales));
        var top = Assert.Single(board.TopProducts);
        Assert.Equal((2, 720m), (top.UnitsSold, top.NetSales));
    }

    [Fact]
    public async Task A_period_with_no_transactions_has_no_average_sale_value()
    {
        using var pos = new PosHarness();
        SeedMarch(pos);

        var feb = (await Report(pos, FebStart, MarStart)).Current;

        Assert.Equal((0, 0m, 0m), (feb.Transactions, feb.AverageTransaction, feb.NetSales));
    }
}
