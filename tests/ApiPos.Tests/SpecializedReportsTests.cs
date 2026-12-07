using System.Text.Json;
using Api.Contracts.Analytics;
using Api.Middlewares;
using Applications.SalesReportSubmissions;
using Applications.Services;
using Domains.Entities;

namespace ApiPos.Tests;

/// <summary>
/// The specialized reports (issue #57) on one fixed business day at one branch:
/// ₱1,250 gross − ₱50 discounts − ₱20 approved returns = ₱1,180 net sales, with a ₱30 refund still pending.
/// </summary>
public class SpecializedReportsTests
{
    private static readonly CurrentUserContext Manager = PosHarness.Staff("portal-manager-8", "Mira Reyes", "Manager", 8);
    private static readonly CurrentUserContext GeneralManager = SuperStaff("portal-gm", "Gina Santos", "General Manager");

    // Dec 7, 2026 in Manila (UTC+8): from Dec 6 16:00 UTC.
    private static readonly DateOnly Day = new(2026, 12, 7);
    private static readonly DateTime DayStart = new(2026, 12, 6, 16, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime DayEnd = DayStart.AddDays(1).AddTicks(-1);

    private static CurrentUserContext SuperStaff(string id, string name, string role)
    {
        var user = PosHarness.Staff(id, name, role);
        user.IsSuperUser = true;
        return user;
    }

    private static AnalyticsService Service(PosHarness pos, decimal counted = 790m, bool count = true)
    {
        Seed(pos, counted, count);
        // Drawer: ₱300 opening + ₱600 tendered − ₱100 change = ₱800 expected; ₱250 GCash isn't drawer cash.
        ShiftTotalsLoader drawer = (ids, _, _) => Task.FromResult(ids.ToDictionary(id => id,
            _ => new ShiftCashTotals(CashSales: 500m, CashRefunds: 0m, NonCashSales: 250m, CashTendered: 600m, ChangeGiven: 100m)));
        return new AnalyticsService(pos.Db, pos.Accessor, drawer, new ReportSettings(RetailOverviewEnabled: true));
    }

    private static void Seed(PosHarness pos, decimal counted, bool count)
    {
        var db = pos.Db;
        db.Locations.AddRange(
            new Location { LocationId = 8, LocationName = "Antipolo Store Branch", CreatedAt = DayStart },
            new Location { LocationId = 9, LocationName = "Cainta Store Branch", CreatedAt = DayStart });
        db.Products.AddRange(
            new Product { ProductId = 1, ProductName = "Ube Halaya", ProductCategory = "Spreads" },
            new Product { ProductId = 2, ProductName = "Ensaymada", ProductCategory = "Pastries" },
            new Product { ProductId = 3, ProductName = "Polvoron", ProductCategory = "Sweets" });
        db.ProductVariations.AddRange(
            new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "Jar", Sku = "UH-1" },
            new ProductVariation { VariationId = 12, ProductId = 2, VariationName = "Box", Sku = "EN-1" },
            new ProductVariation { VariationId = 13, ProductId = 3, VariationName = "Pack", Sku = "PV-1" });
        db.PosStaffUsers.AddRange(
            new PosStaffUser { Id = 1001, AuthUserId = "portal-cashier", Username = "ana", DisplayName = "Ana Cruz" },
            new PosStaffUser { Id = 1002, AuthUserId = "portal-ben", Username = "ben", DisplayName = "Ben Lim" },
            new PosStaffUser { Id = 1003, AuthUserId = Manager.PortalUserId!, Username = "mira", DisplayName = "Mira Reyes" });
        db.PosUserLocations.Add(new PosUserLocation { AuthUserId = Manager.PortalUserId!, LocationId = 8, IsPrimary = true });

        // A: one Senior discount, two lines (₱1,000 gross, ₱50 off), cash, rung up by Ana.
        AddOrder(db, 1, "ORD-A", DayStart.AddHours(10), "Cash", 1001,
            (11, 1, 500m, 50m), (12, 1, 500m, null));
        // B: ₱250 GCash, nobody recorded on it.
        AddOrder(db, 2, "ORD-B", DayStart.AddHours(15), "GCash", null, (12, 1, 250m, null));
        // C: two days earlier, Ana; one of its two units is refunded today (a partial return of an earlier sale).
        AddOrder(db, 3, "ORD-C", DayStart.AddDays(-2).AddHours(9), "Cash", 1001, (13, 2, 20m, null));
        db.RefundRequests.Add(new RefundRequest
        {
            OrderId = 3, VariationId = 13, LocationId = 8, QuantityToReturn = 1, RefundAmount = 20m,
            Reason = "Return (Sealed/Sellable Condition)", Status = "Approved", RequestedBy = 1001, ApprovedBy = 1003,
            CreatedAt = DayStart.AddHours(-3), UpdatedAt = DayStart.AddHours(9),
            ApprovedAt = DayStart.AddHours(9), DecidedAt = DayStart.AddHours(9),
        });
        // D: yesterday; a ₱30 refund filed today is still pending.
        AddOrder(db, 4, "ORD-D", DayStart.AddHours(-5), "Cash", 1001, (11, 1, 30m, null));
        db.RefundRequests.Add(new RefundRequest
        {
            OrderId = 4, VariationId = 11, LocationId = 8, QuantityToReturn = 1, RefundAmount = 30m,
            Reason = "Damaged", Status = "Pending", RequestedBy = 1001,
            CreatedAt = DayStart.AddHours(12), UpdatedAt = DayStart.AddHours(12),
        });
        // Either side of the business-day close: 11:59 PM the night before and 12:00 AM the day after.
        AddOrder(db, 5, "ORD-E", DayStart.AddSeconds(-30), "Cash", 1001, (11, 1, 999m, null));
        AddOrder(db, 6, "ORD-F", DayEnd.AddSeconds(30), "Cash", 1001, (11, 1, 888m, null));
        // G: voided today: requested by Ben, approved by Mira. Never a sale.
        AddOrder(db, 7, "ORD-G", DayStart.AddHours(11), "Cash", 1002, (12, 1, 150m, null), status: "Voided");
        db.OrderStatusHistories.AddRange(
            new OrderStatusHistory { OrderId = 7, OldStatus = "Completed", NewStatus = "Void Requested", ChangedBy = 1002, Remarks = "Wrong item", CreatedAt = DayStart.AddHours(11).AddMinutes(5) },
            new OrderStatusHistory { OrderId = 7, OldStatus = "Void Requested", NewStatus = "Voided", ChangedBy = 1003, Remarks = "Void approved", CreatedAt = DayStart.AddHours(11).AddMinutes(20) });
        // Branch 9 sales stay out of branch 8's reports.
        AddOrder(db, 8, "ORD-H", DayStart.AddHours(10), "Cash", 1002, (11, 1, 400m, null), location: 9);

        // Stock: Polvoron is stocked but didn't sell today; Ube Halaya is out of stock.
        db.Stocks.AddRange(
            new Stock { StockId = 1, LocationId = 8, VariationId = 13, Quantity = 10, UpdatedAt = DayStart },
            new Stock { StockId = 2, LocationId = 8, VariationId = 11, Quantity = 0, MinThreshold = 5, UpdatedAt = DayStart },
            new Stock { StockId = 3, LocationId = 8, VariationId = 12, Quantity = 20, UpdatedAt = DayStart });
        // A transfer received today: on hand goes up, shrinkage doesn't.
        db.StockMovements.Add(new StockMovement
        {
            StockMovementId = 1, LocationId = 8, VariationId = 12, QuantityDelta = 5, MovementType = "Receipt",
            Reference = "Transfer #TR-001", OccurredAt = DayStart.AddHours(8),
        });

        // Drawer: opened with ₱300 by Ana.
        db.StartingCashEntries.Add(new StartingCash
        {
            Id = 1, AuthUserId = "portal-cashier", CashierName = "Ana Cruz", LocationId = 8, BusinessDate = Day,
            Amount = 300m, CreatedAt = DayStart.AddHours(8),
            EndShiftAmount = count ? counted : null,
            EndShiftAt = count ? DayStart.AddHours(20) : null,
            EndShiftAuthUserId = count ? "portal-cashier" : null,
            EndShiftCashierName = count ? "Ana Cruz" : null,
        });
        db.SaveChanges();
    }

    private static void AddOrder(
        Infrastructures.Persistence.PosDbContext db, int id, string number, DateTime at, string payment, int? staff,
        (int Variation, int Qty, decimal Price, decimal? Discount) first,
        (int Variation, int Qty, decimal Price, decimal? Discount)? second = null,
        string status = "Completed", int location = 8)
    {
        var lines = second.HasValue ? new[] { first, second.Value } : new[] { first };
        db.Orders.Add(new Order
        {
            OrderId = id, OrderNumber = number, OrderType = "Store", OrderSource = "POS", LocationId = location,
            PaymentMethod = payment, PaymentStatus = "Paid", OrderStatus = status, SubmittedBy = staff,
            TotalAmount = lines.Sum(l => l.Price * l.Qty - (l.Discount ?? 0)), CreatedAt = at, UpdatedAt = at,
        });
        foreach (var line in lines)
            db.OrderItems.Add(new OrderItem
            {
                OrderId = id, VariationId = line.Variation, Quantity = line.Qty, UnitPrice = line.Price,
                SeniorPwdDiscount = line.Discount, Subtotal = line.Price * line.Qty - (line.Discount ?? 0), CreatedAt = at,
            });
    }

    private static AnalyticsFilterDto TheDay(int? location = 8) => new() { DateFrom = DayStart, DateTo = DayEnd, LocationId = location };

    [Fact]
    public async Task Daily_sales_summary_and_overview_all_show_1180_net_sales()
    {
        using var pos = new PosHarness();
        var reports = Service(pos);
        pos.SignIn(Manager);

        var daily = await reports.GetDailySalesAsync(Day, 8);
        Assert.Equal((1250m, 50m, 20m, 1180m), (daily.Totals.GrossSales, daily.Totals.Discounts, daily.Totals.Returns, daily.Totals.NetSales));
        // The two-line order counts once; the voided order and the sales either side of midnight not at all.
        Assert.Equal(2, daily.Totals.Transactions);
        Assert.Equal("2026-12-07", daily.Scope.BusinessDate);
        Assert.Equal("Antipolo Store Branch", daily.Scope.BranchLabel);
        Assert.Equal(new[] { "Pastries", "Spreads", "Sweets" }, daily.ByCategory.Select(c => c.Label).OrderBy(l => l));
        Assert.Equal(750m, daily.ByCategory.Single(c => c.Label == "Pastries").NetSales);
        Assert.Equal(-20m, daily.ByCategory.Single(c => c.Label == "Sweets").NetSales);
        Assert.Equal(new[] { "Cash", "GCash" }, daily.ByTender.Select(t => t.Label).OrderBy(l => l));
        Assert.Equal(2, daily.TopProducts.Single(p => p.Sku == "EN-1").UnitsSold);

        var summary = await reports.GetSalesReportAsync(TheDay());
        Assert.Equal(1180m, summary.Current.NetSales);
        Assert.Equal(20m, summary.Current.ReturnsOfEarlierSales);
        Assert.Equal(30m, summary.PendingRefunds.Closing);

        var overview = await reports.GetRetailOverviewAsync(TheDay());
        Assert.Equal(1180m, overview.Current.NetSales);
        Assert.Equal(30m, overview.PendingRefunds);
        Assert.Equal(1180m, overview.ByCategory.Sum(c => c.NetSales));
    }

    [Fact]
    public async Task Drawer_shows_ten_pesos_short_or_awaiting_count()
    {
        using (var pos = new PosHarness())
        {
            var reports = Service(pos, counted: 790m);
            pos.SignIn(Manager);
            var shift = Assert.Single((await reports.GetDailySalesAsync(Day, 8)).Drawer!.Shifts);
            Assert.Equal((300m, 800m, 790m, -10m, "Counted"), (shift.OpeningCash, shift.ExpectedCash, shift.CountedCash, shift.Variance, shift.Status));
            // GCash receipts are shown beside the drawer, never added to expected cash.
            Assert.Equal(250m, shift.NonCashReceipts);
        }

        using (var pos = new PosHarness())
        {
            var reports = Service(pos, count: false);
            pos.SignIn(Manager);
            var daily = await reports.GetDailySalesAsync(Day, 8);
            var shift = Assert.Single(daily.Drawer!.Shifts);
            Assert.Equal(("Awaiting count", (decimal?)null, (decimal?)null), (shift.Status, shift.CountedCash, shift.Variance));
            Assert.Equal(1, daily.Drawer.AwaitingCount);
            Assert.Null(daily.Drawer.TotalVariance);
        }
    }

    [Fact]
    public async Task Category_and_payment_filters_reconcile_and_an_empty_period_has_no_average()
    {
        using var pos = new PosHarness();
        var reports = Service(pos);
        pos.SignIn(Manager);

        // Spreads: only order A's first line; the order counts once.
        var spreads = await reports.GetSalesReportAsync(new AnalyticsFilterDto { DateFrom = DayStart, DateTo = DayEnd, LocationId = 8, Category = "Spreads" });
        Assert.Equal((500m, 50m, 450m, 1), (spreads.Current.GrossSales, spreads.Current.Discounts, spreads.Current.NetSales, spreads.Current.Transactions));

        var gcash = await reports.GetSalesReportAsync(new AnalyticsFilterDto { DateFrom = DayStart, DateTo = DayEnd, LocationId = 8, PaymentMethod = "GCash" });
        Assert.Equal((250m, 1), (gcash.Current.NetSales, gcash.Current.Transactions));

        var all = await reports.GetSalesReportAsync(TheDay());
        Assert.Equal(1.5m, all.Current.AverageUnitsPerTransaction);

        var empty = await reports.GetSalesReportAsync(new AnalyticsFilterDto { DateFrom = DayStart.AddDays(5), DateTo = DayEnd.AddDays(5), LocationId = 8 });
        Assert.Equal(0, empty.Current.Transactions);
        Assert.Null(empty.Current.AverageUnitsPerTransaction);
    }

    [Fact]
    public async Task Product_performance_finds_idle_stock_and_never_invents_a_margin()
    {
        using var pos = new PosHarness();
        var reports = Service(pos);
        pos.SignIn(Manager);

        var products = await reports.GetProductPerformanceAsync(TheDay());
        var polvoron = products.Rows.Single(r => r.Sku == "PV-1");
        // Stocked, nothing sold today, one unit of an earlier sale returned.
        Assert.Equal((0, 1, -20m, 10), (polvoron.UnitsSold, polvoron.UnitsReturned, polvoron.NetSales, polvoron.OnHand));
        Assert.True(polvoron.StockedNoSales);
        Assert.Equal("PV-1", products.SlowMovers.First().Sku);
        // No product cost is recorded, so margin is unavailable, not zero, and nothing is ranked by it.
        Assert.All(products.Rows, r => Assert.Null(r.GrossMarginPercent));
        Assert.Empty(products.HighMargin);
        Assert.Equal(0m, products.Totals.CostCoveragePercent);
        Assert.Null(products.Totals.Cogs);
        Assert.Equal(1180m, products.Totals.NetSales);
    }

    [Fact]
    public async Task A_transfer_raises_on_hand_without_counting_as_shrinkage()
    {
        using var pos = new PosHarness();
        var reports = Service(pos);
        pos.SignIn(Manager);

        var inventory = await reports.GetInventoryAsync(TheDay());
        var ensaymada = inventory.Rows.Single(r => r.Sku == "EN-1");
        Assert.Equal((5, 0, 0m), (ensaymada.TransfersIn, ensaymada.UnitsLost, ensaymada.LossValue));
        Assert.Equal(0, inventory.Totals.UnitsLost);
        Assert.Equal("Out of stock", inventory.Rows.Single(r => r.Sku == "UH-1").StockStatus);
        Assert.NotNull(inventory.Scope.SnapshotAt);
        Assert.DoesNotContain(inventory.Rows, r => r.LocationId == 9);
    }

    [Fact]
    public async Task General_manager_reconciles_attributed_and_unattributed_employee_sales()
    {
        using var pos = new PosHarness();
        var reports = Service(pos);
        pos.SignIn(GeneralManager);

        var employees = await reports.GetEmployeePerformanceAsync(TheDay());
        var ana = Assert.Single(employees.Rows);
        // Ana: ₱950 sold today less the ₱20 return of her earlier sale. The approver (Mira) earns nothing.
        Assert.Equal(("Ana Cruz", 950m, 20m, 930m, 1), (ana.Employee, ana.Sales, ana.Returns, ana.NetSales, ana.Transactions));
        Assert.Equal(12m, ana.HoursWorked);
        Assert.Null(ana.Upsells);
        Assert.Equal((250m, 1), (employees.Unattributed.NetSales, employees.Unattributed.Transactions));
        Assert.Equal(1180m, employees.TotalNetSales);

        var daily = await reports.GetDailySalesAsync(Day, 8);
        Assert.Equal("employee", daily.Staff.Detail);
        Assert.NotNull(daily.Staff.Employees);
    }

    [Fact]
    public async Task A_branch_manager_cannot_reach_employee_figures_or_another_branch()
    {
        using var pos = new PosHarness();
        var reports = Service(pos);
        pos.SignIn(Manager);

        var denied = await Assert.ThrowsAsync<ReportAccessException>(() => reports.GetEmployeePerformanceAsync(TheDay()));
        Assert.Equal(403, denied.StatusCode);
        var byCashier = await Assert.ThrowsAsync<ReportAccessException>(() =>
            reports.GetSalesReportAsync(new AnalyticsFilterDto { DateFrom = DayStart, DateTo = DayEnd, CashierId = 1001 }));
        Assert.Equal(403, byCashier.StatusCode);
        var otherBranch = await Assert.ThrowsAsync<ReportAccessException>(() => reports.GetInventoryAsync(TheDay(location: 9)));
        Assert.Equal(403, otherBranch.StatusCode);

        // The day can still be closed: summary staff activity, no employee rows.
        var daily = await reports.GetDailySalesAsync(Day, null);
        Assert.Equal(("summary", 1, 2), (daily.Staff.Detail, daily.Staff.StaffWithSales, daily.Staff.Transactions));
        Assert.Null(daily.Staff.Employees);
        var overview = await reports.GetRetailOverviewAsync(TheDay());
        Assert.Null(overview.Staff.Employees);

        var options = await reports.GetReportFilterOptionsAsync(8);
        Assert.DoesNotContain(ReportAccess.EmployeePerformance, options.Reports);
        Assert.Null(options.Cashiers);
    }

    [Fact]
    public async Task Exceptions_name_the_actors_and_agree_with_approved_returns()
    {
        using var pos = new PosHarness();
        var reports = Service(pos);
        pos.SignIn(Manager);

        var exceptions = await reports.GetExceptionsAsync(TheDay(), null, null);
        var refund = exceptions.Events.Single(e => e.EventType == "Refund" && e.Status == "Approved");
        // Requested the night before, approved today: listed on its approval date.
        Assert.Equal(("ORD-C", 20m, "Ana Cruz", "Mira Reyes", true), (refund.OrderNumber, refund.Amount, refund.InitiatedBy, refund.ApprovedBy, refund.Partial));
        Assert.Equal(DayStart.AddHours(9), refund.OccurredAt);
        var summary = await reports.GetSalesReportAsync(TheDay());
        Assert.Equal(summary.Current.Returns, exceptions.ApprovedReturns);

        var pending = exceptions.Events.Single(e => e.EventType == "Refund" && e.Status == "Pending");
        Assert.Equal((30m, (string?)null), (pending.Amount, pending.ApprovedBy));

        var voided = exceptions.Events.Single(e => e.EventType == "Void");
        Assert.Equal(("Approved", "Ben Lim", "Mira Reyes", "Wrong item"), (voided.Status, voided.InitiatedBy, voided.ApprovedBy, voided.Reason));

        var discount = exceptions.Events.Single(e => e.EventType == "Discount");
        Assert.Equal(("ORD-A", 50m, "Ana Cruz"), (discount.OrderNumber, discount.Amount, discount.InitiatedBy));

        var onlyVoids = await reports.GetExceptionsAsync(TheDay(), "Void", null);
        Assert.All(onlyVoids.Events, e => Assert.Equal("Void", e.EventType));
    }

    [Fact]
    public async Task The_retail_overview_is_off_by_default_and_reads_nothing()
    {
        using var pos = new PosHarness();
        Seed(pos, 790m, true);
        var reports = new AnalyticsService(pos.Db, pos.Accessor);
        pos.SignIn(GeneralManager);

        var off = await Assert.ThrowsAsync<ReportAccessException>(() => reports.GetRetailOverviewAsync(TheDay()));
        Assert.Equal(503, off.StatusCode);
        Assert.DoesNotContain(ReportAccess.Overview, (await reports.GetReportFilterOptionsAsync(8)).Reports);
        Assert.Contains(ReportAccess.EmployeePerformance, (await reports.GetReportFilterOptionsAsync(8)).Reports);
    }

    [Fact]
    public async Task A_report_fingerprint_holds_between_loads_and_changes_with_the_figures()
    {
        using var pos = new PosHarness();
        var reports = Service(pos);
        pos.SignIn(Manager);

        var first = (await reports.GetDailySalesAsync(Day, 8)).Scope.Fingerprint;
        Assert.Equal(first, (await reports.GetDailySalesAsync(Day, 8)).Scope.Fingerprint);
        Assert.NotEqual(first, (await reports.GetInventoryAsync(TheDay())).Scope.Fingerprint);

        AddOrder(pos.Db, 20, "ORD-NEW", DayStart.AddHours(16), "Cash", 1001, (12, 1, 100m, null));
        pos.Db.SaveChanges();
        Assert.NotEqual(first, (await reports.GetDailySalesAsync(Day, 8)).Scope.Fingerprint);
    }

    private static SalesReportSubmissionService Submissions(PosHarness pos, AnalyticsService reports, FakeMailer mailer) =>
        new(pos.Db, reports, mailer,
            new SalesReportSubmissionOptions { OwnerEmail = "owner@example.test", MailerUrl = AppsScriptMailerTests.ScriptUrl, MailerSecret = AppsScriptMailerTests.Secret },
            pos.Accessor, NullLogger.For<SalesReportSubmissionService>(), new FixedClock(DayEnd.AddHours(1)));

    [Fact]
    public async Task A_manager_signs_and_submits_daily_sales_as_a_pdf()
    {
        using var pos = new PosHarness();
        var reports = Service(pos);
        pos.SignIn(Manager);
        var mailer = new FakeMailer();
        var daily = await reports.GetDailySalesAsync(Day, 8);

        var response = await Submissions(pos, reports, mailer).SubmitAsync(new SubmitSalesReportDto
        {
            ConfirmationKey = Guid.NewGuid(), Report = ReportAccess.DailySales, DateFrom = DayStart, DateTo = DayEnd,
            LocationId = 8, Fingerprint = daily.Scope.Fingerprint, Signature = TestSignatures.Signed,
        });

        var sent = Assert.IsType<SalesReportSubmissionDto>(response.Body);
        Assert.Equal(("Sent", "daily-sales"), (sent.Status, sent.ReportType));
        var email = Assert.Single(mailer.Sent);
        Assert.StartsWith("Signed POS Daily Sales | Antipolo Store Branch", email.Subject);
        Assert.StartsWith("Daily-Sales_Antipolo-Store-Branch_2026-12-07", email.AttachmentName);
        Assert.Contains("Net sales: PHP 1,180.00", email.Body);
        Assert.True(email.Attachment.Length > 1000);
        Assert.Equal(1180m, pos.Db.SalesReportSubmissions.Single().NetSales);
    }

    [Fact]
    public async Task Each_other_report_can_be_submitted_and_a_changed_report_is_refused()
    {
        using var pos = new PosHarness();
        var reports = Service(pos);
        pos.SignIn(GeneralManager);
        var mailer = new FakeMailer();
        var service = Submissions(pos, reports, mailer);

        async Task<SubmissionResponse> Submit(string report, string fingerprint, string? eventType = null) =>
            await service.SubmitAsync(new SubmitSalesReportDto
            {
                ConfirmationKey = Guid.NewGuid(), Report = report, DateFrom = DayStart, DateTo = DayEnd, LocationId = 8,
                Fingerprint = fingerprint, Signature = TestSignatures.Signed, EventType = eventType,
            });

        Assert.Equal(200, (await Submit(ReportAccess.ProductPerformance, (await reports.GetProductPerformanceAsync(TheDay())).Scope.Fingerprint)).StatusCode);
        Assert.Equal(200, (await Submit(ReportAccess.Inventory, (await reports.GetInventoryAsync(TheDay())).Scope.Fingerprint)).StatusCode);
        Assert.Equal(200, (await Submit(ReportAccess.EmployeePerformance, (await reports.GetEmployeePerformanceAsync(TheDay())).Scope.Fingerprint)).StatusCode);
        // The exception filters the signer reviewed are part of what was signed.
        var voids = await reports.GetExceptionsAsync(TheDay(), "Void", null);
        Assert.Equal(200, (await Submit(ReportAccess.Exceptions, voids.Scope.Fingerprint, "Void")).StatusCode);
        Assert.Equal(409, (await Submit(ReportAccess.Exceptions, voids.Scope.Fingerprint)).StatusCode);
        Assert.Equal(4, mailer.Sent.Count);
        Assert.Equal(400, (await Submit(ReportAccess.Overview, "x")).StatusCode);

        var stale = (await reports.GetInventoryAsync(TheDay())).Scope.Fingerprint;
        pos.Db.Stocks.Single(s => s.StockId == 1).Quantity = 3;
        pos.Db.SaveChanges();
        var changed = await Submit(ReportAccess.Inventory, stale);
        Assert.Equal(409, changed.StatusCode);
        Assert.Equal("report_changed", JsonSerializer.SerializeToElement(changed.Body).GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_manager_cannot_submit_employee_performance()
    {
        using var pos = new PosHarness();
        var reports = Service(pos);
        pos.SignIn(Manager);
        var response = await Submissions(pos, reports, new FakeMailer()).SubmitAsync(new SubmitSalesReportDto
        {
            ConfirmationKey = Guid.NewGuid(), Report = ReportAccess.EmployeePerformance, DateFrom = DayStart, DateTo = DayEnd,
            LocationId = 8, Fingerprint = "anything", Signature = TestSignatures.Signed,
        });
        Assert.Equal(403, response.StatusCode);
    }
}
