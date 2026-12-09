using Api.Contracts.Analytics;
using Applications.Services;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ApiPos.Tests;

/// <summary>
/// Issue #83: the Sales Report reads each period's orders in one projected command, narrowing the
/// orders by indexed dates before working out when each sale was completed. The figures must stay
/// exactly as before: a sale counts in the Manila period it was completed in, a refund in the period
/// it was approved in, and the comparison period is read the same way.
/// </summary>
public class SalesReportFactReadsTests
{
    // Noon on a Manila day, in UTC.
    private static DateTime Manila(int month, int day, int hour = 12) =>
        new DateTime(2026, month, day, hour, 0, 0, DateTimeKind.Utc).AddHours(-8);

    // [Manila midnight of the first day, last tick of the last day], in UTC.
    private static (DateTime From, DateTime To) Days(int month, int firstDay, int lastMonth, int lastDay) =>
        (new DateTime(2026, month, firstDay, 0, 0, 0, DateTimeKind.Utc).AddHours(-8),
         new DateTime(2026, lastMonth, lastDay, 0, 0, 0, DateTimeKind.Utc).AddHours(-8).AddDays(1).AddTicks(-1));

    private static void Order(PosDbContext db, int id, DateTime createdAt, string status, int units, decimal unitPrice,
        DateTime? approvedAt = null, decimal? keptChange = null, params DateTime[] completedAt)
    {
        db.Orders.Add(new Order
        {
            OrderId = id, OrderNumber = $"ORD-83-{id}", OrderType = "Walk-in", OrderSource = "POS", LocationId = 8,
            PaymentMethod = "Cash", PaymentStatus = "Paid", OrderStatus = status, TotalAmount = units * unitPrice,
            KeptChange = keptChange, ApprovedAt = approvedAt, CreatedAt = createdAt, UpdatedAt = createdAt,
        });
        db.OrderItems.Add(new OrderItem { OrderId = id, VariationId = 11, Quantity = units, UnitPrice = unitPrice, Subtotal = units * unitPrice });
        foreach (var at in completedAt)
            db.OrderStatusHistories.Add(new OrderStatusHistory { OrderId = id, OldStatus = "Processing", NewStatus = "Completed", CreatedAt = at });
    }

    // November and December sales whose order date and completion date fall in different periods.
    private static void Seed(PosDbContext db)
    {
        db.Locations.Add(new Location { LocationId = 8, LocationName = "Antipolo Store Branch", CreatedAt = Manila(1, 1) });
        db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya Smooth", ProductCategory = "Spreads" });
        db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, Sku = "UHS-301", VariationName = "Jar" });

        Order(db, 1, Manila(12, 3), "Completed", 2, 100m);                                   // walk-in, no history: Dec 3
        Order(db, 2, Manila(11, 28), "Completed", 1, 100m, completedAt: Manila(12, 2));       // ordered Nov 28, completed Dec 2
        Order(db, 3, Manila(12, 5), "Completed", 1, 100m, completedAt: Manila(12, 12));       // ordered Dec 5, completed Dec 12
        Order(db, 4, Manila(11, 10), "Completed", 1, 100m, completedAt: [Manila(11, 10), Manila(12, 4)]); // first completed Nov 10
        Order(db, 5, Manila(11, 20), "Refunded", 1, 100m, approvedAt: Manila(12, 6));         // Nov sale, refunded Dec 6
        Order(db, 6, Manila(12, 2), "Pending", 1, 100m);                                      // never a sale
        Order(db, 7, Manila(12, 3), "Completed", 1, 100m, keptChange: 5m);                    // ₱5 change kept
        // Completed in the last minute of Dec 10 (Manila) and in the first minute of Dec 11.
        Order(db, 8, Manila(12, 1), "Completed", 1, 100m, completedAt: Manila(12, 10, 23).AddMinutes(59));
        Order(db, 9, Manila(12, 1), "Completed", 1, 100m, completedAt: Manila(12, 11, 0).AddMinutes(1));
        db.SaveChanges();
    }

    private static Task<SalesReportDto> Report(PosDbContext db, (DateTime From, DateTime To) period, CancellationToken cancellationToken = default) =>
        new AnalyticsService(db, new HttpContextAccessor()).GetSalesReportAsync(
            new AnalyticsFilterDto { DateFrom = period.From, DateTo = period.To }, cancellationToken);

    private static async Task AssertFigures(PosDbContext db)
    {
        // December 1–10: orders 1, 2, 7 and 8 sold; order 5 (a November sale) refunded.
        var dec = await Report(db, Days(12, 1, 12, 10));
        Assert.Equal((500m, 0m, 100m, 400m), (dec.Current.GrossSales, dec.Current.Discounts, dec.Current.Returns, dec.Current.NetSales));
        Assert.Equal((4, 5, 1), (dec.Current.Transactions, dec.Current.UnitsSold, dec.Current.RefundCount));
        Assert.Equal((5m, 5m), (dec.Current.OtherIncome, dec.Current.KeptChange));
        Assert.Equal(100m, dec.Current.ReturnsOfEarlierSales);
        Assert.Equal(new[] { 0, 1, 2, 0, 0, 0, 0, 0, 0, 1 }, dec.Trend.Select(l => l.Transactions));

        // The comparison period is read on the same rules as a report of its own.
        var previous = await Report(db, (dec.PreviousFrom!.Value, dec.PreviousTo!.Value));
        Assert.Equal(
            (previous.Current.GrossSales, previous.Current.Returns, previous.Current.NetSales, previous.Current.Transactions, previous.Current.ReturnsOfEarlierSales),
            (dec.Previous!.GrossSales, dec.Previous.Returns, dec.Previous.NetSales, dec.Previous.Transactions, dec.Previous.ReturnsOfEarlierSales));

        // November: orders 4 and 5 sold; order 2 was ordered in November but completed in December.
        var nov = await Report(db, Days(11, 1, 11, 30));
        Assert.Equal((200m, 0m, 200m, 2), (nov.Current.GrossSales, nov.Current.Returns, nov.Current.NetSales, nov.Current.Transactions));

        // An empty period (and a single day) still answers, with every day listed.
        var empty = await Report(db, Days(10, 1, 10, 3));
        Assert.Equal((0m, 0, 3), (empty.Current.NetSales, empty.Current.Transactions, empty.Trend.Count));
        var day = await Report(db, Days(12, 11, 12, 11));
        Assert.Equal((100m, 1), (day.Current.GrossSales, day.Current.Transactions));

        // Product lines keep their names from the one projected read.
        var product = Assert.Single(dec.ByProduct);
        Assert.Equal(("UHS-301", "Ube Halaya Smooth", "Jar", 5, 1), (product.Sku, product.ProductName, product.VariationName, product.UnitsSold, product.UnitsReturned));
    }

    [Fact]
    public async Task Sales_count_in_the_Manila_period_they_were_completed_in_and_refunds_when_approved()
    {
        using var pos = new PosHarness();
        Seed(pos.Db);
        await AssertFigures(pos.Db);
    }

    [Fact]
    public async Task A_superseded_request_stops_reading()
    {
        using var pos = new PosHarness();
        Seed(pos.Db);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Report(pos.Db, Days(12, 1, 12, 10), cancelled.Token));
    }

    [Fact]
    public async Task A_report_loaded_again_after_a_sale_shows_the_sale()
    {
        using var pos = new PosHarness();
        Seed(pos.Db);
        var reports = new AnalyticsService(pos.Db, new HttpContextAccessor());
        var filter = new AnalyticsFilterDto { DateFrom = Days(12, 1, 12, 10).From, DateTo = Days(12, 1, 12, 10).To };
        var before = await reports.GetSalesReportAsync(filter);

        Order(pos.Db, 10, Manila(12, 9), "Completed", 3, 100m);
        pos.Db.SaveChanges();

        var after = await reports.GetSalesReportAsync(filter);
        Assert.Equal(before.Current.GrossSales + 300m, after.Current.GrossSales);
    }

    /// <summary>
    /// The same figures from real Postgres, where the narrowing and the projection run as SQL.
    /// Set POS_TEST_POSTGRES (e.g. <c>Host=localhost;Port=5432;Username=postgres;Password=...</c>);
    /// without it this test returns immediately.
    /// </summary>
    [Fact]
    public async Task Postgres_gives_the_same_figures()
    {
        var server = Environment.GetEnvironmentVariable("POS_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(server)) return;
        var name = $"pos_report_test_{Guid.NewGuid():N}";
        var connection = new NpgsqlConnectionStringBuilder(server) { Database = name, Pooling = false }.ConnectionString;
        PosDbContext Context() => new(new DbContextOptionsBuilder<PosDbContext>().UseNpgsql(connection).Options);
        try
        {
            await using (var setup = Context()) await setup.Database.MigrateAsync();
            await using (var db = Context()) Seed(db);
            await using (var db = Context()) await AssertFigures(db);
        }
        finally
        {
            await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(server) { Database = "postgres", Pooling = false }.ConnectionString);
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
