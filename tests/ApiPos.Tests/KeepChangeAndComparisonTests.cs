using Api.Contracts.Analytics;
using Api.Contracts.OrderEntry;
using Api.Middlewares;
using Applications.Interfaces;
using Applications.SeniorPwd;
using Applications.Services;
using Domains.Entities;

namespace ApiPos.Tests;

/// <summary>
/// Change a customer lets the store keep (recorded as no change given, other income, and in the
/// shift's expected cash), and the like-for-like comparison period of reports and the dashboard.
/// </summary>
public class KeepChangeAndComparisonTests
{
    private static readonly CurrentUserContext Cashier = PosHarness.Staff("portal-cashier-7", "Dina Cruz", "Cashier", 8);

    // Manila month boundaries, in UTC.
    private static readonly DateTime MarStart = new(2025, 2, 28, 16, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime AprStart = new(2025, 3, 31, 16, 0, 0, DateTimeKind.Utc);

    private sealed class NoXendit : IXenditService
    {
        public Task<string> CreateInvoiceAsync(string orderNumber, decimal amount, string description, string? successRedirectUrl = null, string? failureRedirectUrl = null) =>
            throw new NotSupportedException();
        public Task<string?> GetInvoiceStatusByOrderNumberAsync(string orderNumber) => Task.FromResult<string?>(null);
    }

    private static OrderEntryService Register(PosHarness pos)
    {
        pos.Db.Locations.Add(new Location { LocationId = 8, LocationName = "Antipolo Store Branch", CreatedAt = DateTime.UtcNow });
        pos.Db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya", ProductCategory = "Spreads" });
        pos.Db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "UH-11|Jar|110g" });
        pos.Db.ProductPrices.Add(new ProductPrice { VariationId = 11, Price = 450m, IsActive = true, EffectiveFrom = DateTime.UtcNow.AddDays(-1), CreatedAt = DateTime.UtcNow });
        pos.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = Cashier.PortalUserId!, LocationId = 8, IsPrimary = true });
        pos.Db.SaveChanges();
        pos.SignIn(Cashier);
        return new OrderEntryService(pos.Db, new NoopInventory(), pos.Accessor, new NoXendit(), pos.Audit,
            new FakeStaffIdentity(pos.Accessor), new SeniorPwdDiscountService(pos.Db, pos.Accessor, pos.Audit));
    }

    private static CreateOrderDto Sale(decimal tendered, bool keepChange, string method = "Cash") => new()
    {
        OrderType = "Store", LocationId = 8, PaymentMethod = method, AmountTendered = tendered, KeepChange = keepChange,
        Items = [new CartItemDto { VariationId = 11, Quantity = 1 }],
    };

    // ── Keep change ──────────────────────────────────────────────────

    [Fact]
    public async Task Keeping_the_change_records_no_change_given_and_the_amount_kept()
    {
        using var pos = new PosHarness();
        var register = Register(pos);

        var kept = await register.CreateOrderAsync(Sale(500m, keepChange: true));
        var given = await register.CreateOrderAsync(Sale(500m, keepChange: false));

        Assert.Equal((450m, 500m, 0m, 50m), (kept.TotalAmount, kept.AmountTendered, kept.ChangeAmount, kept.KeptChange));
        Assert.Equal((50m, (decimal?)null), (given.ChangeAmount, given.KeptChange));
    }

    [Fact]
    public async Task Keep_change_does_nothing_for_exact_cash_or_GCash()
    {
        using var pos = new PosHarness();
        var register = Register(pos);

        var exact = await register.CreateOrderAsync(Sale(450m, keepChange: true));
        var gcash = await register.CreateOrderAsync(Sale(500m, keepChange: true, method: "GCash"));

        Assert.Equal((0m, (decimal?)null), (exact.ChangeAmount, exact.KeptChange));
        Assert.Null(gcash.KeptChange);
    }

    [Fact]
    public void Kept_change_stays_in_the_drawer_so_the_expected_cash_includes_it()
    {
        // ₱450 sale paid with ₱500, change kept: ₱500 tendered, ₱0 given back.
        var totals = new ShiftCashTotals(CashSales: 450m, CashRefunds: 0m, NonCashSales: 0m, CashTendered: 500m, ChangeGiven: 0m, KeptChange: 50m);

        Assert.Equal(300m + 500m, totals.ExpectedCash(300m));
        Assert.Equal(300m + totals.CashSales + totals.KeptChange, totals.ExpectedCash(300m));
    }

    [Fact]
    public async Task Kept_change_is_other_income_and_collections_but_never_net_sales()
    {
        using var pos = new PosHarness();
        var register = Register(pos);
        await register.CreateOrderAsync(Sale(500m, keepChange: true));
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8));
        var dayStart = DateTime.SpecifyKind(today.ToDateTime(TimeOnly.MinValue).AddHours(-8), DateTimeKind.Utc);

        var analytics = new AnalyticsService(pos.Db, pos.Accessor);
        var report = (await analytics.GetSalesReportAsync(new AnalyticsFilterDto { DateFrom = dayStart, DateTo = dayStart.AddDays(1).AddMilliseconds(-1) })).Current;
        var board = await new DashboardService(pos.Db, analytics).GetOwnerDashboardAsync(today, today, null);

        Assert.Equal((450m, 450m), (report.GrossSales, report.NetSales));
        Assert.Equal((50m, 0m, 50m), (report.KeptChange, report.ForfeitedDeposits, report.OtherIncome));
        Assert.Equal(500m, report.NetSalesAndOtherIncome);
        Assert.Equal((1, 450m), (report.Transactions, report.AverageTransaction));
        Assert.Equal((50m, 50m), (board.KeptChange, board.OtherIncome.Current));
        Assert.Equal(500m, board.Collections.Current); // the ₱450 payment and the ₱50 kept
        Assert.Equal(450m, board.NetSales.Current);
    }

    // ── Comparison period ────────────────────────────────────────────

    [Theory]
    [InlineData("2026-12-01", "2026-12-04", "2026-11-01", "2026-11-04")] // month to date
    [InlineData("2026-11-01", "2026-11-30", "2026-10-01", "2026-10-31")] // last month
    [InlineData("2026-03-01", "2026-03-31", "2026-02-01", "2026-02-28")] // a full month after a short one
    [InlineData("2026-10-01", "2026-12-04", "2026-07-01", "2026-09-04")] // quarter to date
    [InlineData("2026-01-01", "2026-12-04", "2025-01-01", "2025-12-04")] // year to date
    [InlineData("2026-12-04", "2026-12-04", "2026-12-03", "2026-12-03")] // a single day: the day before
    [InlineData("2026-12-01", "2026-12-01", "2026-11-30", "2026-11-30")] // the 1st alone: still the day before
    [InlineData("2026-12-05", "2026-12-10", "2026-11-29", "2026-12-04")] // any other range: the days just before
    public void Periods_are_compared_like_for_like(string from, string to, string previousFrom, string previousTo)
    {
        var (pf, pt) = ComparisonPeriod.Of(DateOnly.Parse(from), DateOnly.Parse(to));
        Assert.Equal((DateOnly.Parse(previousFrom), DateOnly.Parse(previousTo)), (pf, pt));
    }

    [Fact]
    public async Task The_sales_report_compares_a_month_with_the_whole_month_before()
    {
        using var pos = new PosHarness();

        var report = await new AnalyticsService(pos.Db, pos.Accessor).GetSalesReportAsync(new AnalyticsFilterDto
        {
            DateFrom = MarStart,
            DateTo = AprStart.AddMilliseconds(-1),
        });

        Assert.Equal(new DateTime(2025, 1, 31, 16, 0, 0, DateTimeKind.Utc), report.PreviousFrom); // Feb 1, Manila
        Assert.Equal(MarStart.AddMilliseconds(-1), report.PreviousTo);                             // end of Feb 28
    }

    [Fact]
    public async Task The_dashboard_compares_month_to_date_with_the_same_days_of_last_month()
    {
        using var pos = new PosHarness();

        var board = await new DashboardService(pos.Db, new AnalyticsService(pos.Db, pos.Accessor))
            .GetOwnerDashboardAsync(new DateOnly(2025, 3, 1), new DateOnly(2025, 3, 10), null);

        Assert.Equal((new DateOnly(2025, 2, 1), new DateOnly(2025, 2, 10)), (board.PreviousDateFrom, board.PreviousDateTo));
    }

    [Fact]
    public async Task A_month_still_in_progress_names_the_matching_days_it_is_compared_with()
    {
        using var pos = new PosHarness();
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8));
        var from = new DateOnly(today.Year, today.Month, 1);
        var to = from.AddMonths(1).AddDays(-1);

        var board = await new DashboardService(pos.Db, new AnalyticsService(pos.Db, pos.Accessor)).GetOwnerDashboardAsync(from, to, null);

        Assert.True(board.IsInProgress);
        Assert.Equal(from.AddMonths(-1), board.PreviousDateFrom);
        Assert.Equal(ComparisonPeriod.Match(today, from, to), board.PreviousDateTo); // e.g. Nov 4 for Dec 1-31 on Dec 4
        Assert.Equal(from.AddDays(-1), board.PreviousPeriodTo);                     // the chart still draws all of last month
        Assert.Equal(ComparisonPeriod.Match(from, from, to).ToString("MMM d"), board.Trend[0].PreviousLabel);
    }

    [Fact]
    public async Task Collections_break_down_into_payments_kept_change_and_refunds()
    {
        using var pos = new PosHarness();
        var register = Register(pos);
        await register.CreateOrderAsync(Sale(500m, keepChange: true));
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8));

        var board = await new DashboardService(pos.Db, new AnalyticsService(pos.Db, pos.Accessor)).GetOwnerDashboardAsync(today, today, null);
        var parts = board.CollectionsBreakdown;

        Assert.Equal(parts.Payments + parts.KeptChange - parts.Refunds, board.Collections.Current);
        Assert.Equal((450m, 50m, 0m), (parts.Payments, parts.KeptChange, parts.Refunds));
    }
}
