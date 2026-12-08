using Api.Controllers;
using Api.Contracts.Hrms;
using Api.Middlewares;
using Applications.Services;
using Domains.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace ApiPos.Tests;

/// <summary>HRMS cashier sales (net-sales-v1, HRMS-INTEGRATION-ANSWERS.md Part 5) and its key-only access.</summary>
public class HrmsCashierSalesTests
{
    private const string Key = "hrms-test-key-0123456789abcdef0123456789";
    private static readonly DateOnly Nov20 = new(2026, 11, 20);

    // Manila local time → UTC (Manila is UTC+8).
    private static DateTime Manila(int day, int hour, int minute = 0) =>
        new DateTime(2026, 11, day, hour, minute, 0, DateTimeKind.Utc).AddHours(-8);

    private static PosHarness Seeded()
    {
        var pos = new PosHarness();
        pos.Db.Locations.AddRange(
            new Location { LocationId = 8, LocationName = "Main Branch", LocationType = "Store" },
            new Location { LocationId = 9, LocationName = "Mall Bazaar", LocationType = "Bazaar" });
        pos.Db.PosStaffUsers.AddRange(
            new PosStaffUser { Id = 1001, AuthUserId = "portal-user-42", Username = "cashier-a" },
            new PosStaffUser { Id = 1002, AuthUserId = "portal-user-77", Username = "cashier-b" });
        pos.Db.SaveChanges();
        return pos;
    }

    private static void AddOrder(PosHarness pos, int id, string status, decimal total, DateTime createdUtc,
        int? staff = 1001, int? branch = 8, string type = "Store", string source = "POS", DateTime? approvedUtc = null,
        bool withItems = true)
    {
        pos.Db.Orders.Add(new Order
        {
            OrderId = id, OrderNumber = $"ORD-T-{id}", OrderType = type, OrderSource = source, LocationId = branch,
            OrderStatus = status, TotalAmount = total, SubmittedBy = staff, ApprovedAt = approvedUtc,
            CreatedAt = createdUtc, UpdatedAt = createdUtc,
        });
        if (withItems)
            pos.Db.OrderItems.Add(new OrderItem { OrderId = id, VariationId = 11, Quantity = 2, UnitPrice = total / 2, Subtotal = total });
        pos.Db.SaveChanges();
    }

    private static Task<CashierSalesResponseDto> Run(PosHarness pos, DateOnly from, DateOnly to) =>
        new HrmsCashierSalesService(pos.Db).GetAsync(from, to);

    [Fact]
    public async Task Counts_the_three_sale_statuses_and_subtracts_a_refund_on_its_approval_day()
    {
        using var pos = Seeded();
        AddOrder(pos, 1, "Completed", 640m, Manila(20, 10));
        AddOrder(pos, 2, "Refunded", 320m, Manila(20, 11));
        AddOrder(pos, 3, "Refund Requested", 100m, Manila(20, 12));
        AddOrder(pos, 4, "Voided", 999m, Manila(20, 13));
        AddOrder(pos, 5, "Cancelled", 999m, Manila(20, 14));
        // Order 2 was fully refunded the next day: one approved request for both units.
        pos.Db.RefundRequests.Add(new RefundRequest
        {
            OrderId = 2, VariationId = 11, LocationId = 8, QuantityToReturn = 2, Status = "Approved", ApprovedAt = Manila(21, 9),
        });
        pos.Db.SaveChanges();

        var result = await Run(pos, Nov20, Nov20.AddDays(1));

        Assert.Equal(2, result.Rows.Count);
        var sold = result.Rows[0];
        Assert.Equal(("2026-11-20", 1001, "portal-user-42", 8, "Main Branch", "Store"),
            (sold.BusinessDate, sold.StaffId, sold.PortalUserId, sold.BranchId, sold.BranchName, sold.BranchType));
        Assert.Equal((3, 1060m, 0m, 1060m), (sold.Orders, sold.GrossSales, sold.RefundAmount, sold.NetSales));
        var refunded = result.Rows[1];
        Assert.Equal(("2026-11-21", 0, 0m, 320m, -320m),
            (refunded.BusinessDate, refunded.Orders, refunded.GrossSales, refunded.RefundAmount, refunded.NetSales));
        Assert.Equal("net-sales-v1", result.Definition);
    }

    [Fact]
    public async Task Leaves_out_non_store_unattributed_branchless_and_empty_orders()
    {
        using var pos = Seeded();
        AddOrder(pos, 1, "Completed", 100m, Manila(20, 10));
        AddOrder(pos, 2, "Completed", 200m, Manila(20, 10), type: "Institutional");
        AddOrder(pos, 3, "Completed", 300m, Manila(20, 10), source: "Ecommerce");
        AddOrder(pos, 4, "Completed", 400m, Manila(20, 10), staff: 1);
        AddOrder(pos, 5, "Completed", 500m, Manila(20, 10), branch: null);
        AddOrder(pos, 6, "Completed", 600m, Manila(20, 10), withItems: false);

        var row = Assert.Single((await Run(pos, Nov20, Nov20)).Rows);
        Assert.Equal((1, 100m), (row.Orders, row.GrossSales));
    }

    [Fact]
    public async Task Uses_the_Manila_business_day()
    {
        using var pos = Seeded();
        AddOrder(pos, 1, "Completed", 100m, Manila(20, 0, 5));   // 16:05 UTC on the 19th
        AddOrder(pos, 2, "Completed", 200m, Manila(20, 23, 55)); // 15:55 UTC on the 20th
        AddOrder(pos, 3, "Completed", 400m, Manila(21, 0, 5));   // the next Manila day

        var row = Assert.Single((await Run(pos, Nov20, Nov20)).Rows);
        Assert.Equal(("2026-11-20", 2, 300m), (row.BusinessDate, row.Orders, row.GrossSales));
    }

    [Fact]
    public async Task Splits_rows_by_cashier_and_branch()
    {
        using var pos = Seeded();
        AddOrder(pos, 1, "Completed", 100m, Manila(20, 10), staff: 1001, branch: 8);
        AddOrder(pos, 2, "Completed", 200m, Manila(20, 10), staff: 1002, branch: 8);
        AddOrder(pos, 3, "Completed", 400m, Manila(20, 10), staff: 1001, branch: 9);

        var rows = (await Run(pos, Nov20, Nov20)).Rows;
        Assert.Equal(new[] { (8, 1001, 100m), (8, 1002, 200m), (9, 1001, 400m) },
            rows.Select(r => (r.BranchId, r.StaffId, r.GrossSales)));
        Assert.Equal("Bazaar", rows[2].BranchType);
    }

    [Fact]
    public async Task Takes_one_unit_price_when_a_variation_is_on_two_lines()
    {
        using var pos = Seeded();
        AddOrder(pos, 1, "Refund Requested", 300m, Manila(20, 10), withItems: false);
        pos.Db.OrderItems.AddRange(
            new OrderItem { OrderId = 1, VariationId = 11, Quantity = 1, UnitPrice = 150m, Subtotal = 150m },
            new OrderItem { OrderId = 1, VariationId = 11, Quantity = 1, UnitPrice = 150m, Subtotal = 150m });
        pos.Db.RefundRequests.Add(new RefundRequest
        {
            OrderId = 1, VariationId = 11, LocationId = 8, QuantityToReturn = 1, Status = "Approved", ApprovedAt = Manila(20, 15),
        });
        pos.Db.RefundRequests.Add(new RefundRequest
        {
            OrderId = 1, VariationId = 11, LocationId = 8, QuantityToReturn = 1, Status = "Pending",
        });
        pos.Db.SaveChanges();

        var row = Assert.Single((await Run(pos, Nov20, Nov20)).Rows);
        Assert.Equal((300m, 150m, 150m), (row.GrossSales, row.RefundAmount, row.NetSales));
    }

    [Fact]
    public async Task Counts_an_older_whole_order_refund_on_its_approval_day()
    {
        using var pos = Seeded();
        AddOrder(pos, 1, "Refunded", 250m, Manila(19, 10), approvedUtc: Manila(20, 9));

        var row = Assert.Single((await Run(pos, Nov20, Nov20)).Rows);
        Assert.Equal((0, 0m, 250m, -250m), (row.Orders, row.GrossSales, row.RefundAmount, row.NetSales));
    }

    // ── Access ──

    private static async Task<(int Status, bool ReachedNext)> CallMiddleware(string path, string? authorization, string? configuredKey = Key)
    {
        var settings = new Dictionary<string, string?> { [HrmsServiceAuth.KeySetting] = configuredKey };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var reached = false;
        var middleware = new PortalSessionMiddleware(
            _ => { reached = true; return Task.CompletedTask; },
            new NoHttpClients(), configuration, NullLogger.For<PortalSessionMiddleware>());
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        if (authorization is not null) context.Request.Headers.Authorization = authorization;
        await middleware.InvokeAsync(context);
        return (context.Response.StatusCode, reached);
    }

    private sealed class NoHttpClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("HRMS routes must not call the Portal.");
    }

    [Fact]
    public async Task The_HRMS_key_gets_in()
    {
        var (status, reached) = await CallMiddleware(HrmsServiceAuth.CashierSalesPath, $"Bearer {Key}");
        Assert.True(reached);
        Assert.Equal(200, status);
    }

    [Theory]
    [InlineData(null)]                                  // nothing sent (a staff cookie doesn't count here)
    [InlineData("Bearer wrong-key-0123456789abcdef0123456789")]
    [InlineData("Basic aHJtczpzZWNyZXQ=")]
    public async Task Anything_else_is_refused(string? authorization)
    {
        var (status, reached) = await CallMiddleware(HrmsServiceAuth.CashierSalesPath, authorization);
        Assert.False(reached);
        Assert.Equal(401, status);
    }

    [Fact]
    public async Task A_staff_session_cookie_is_refused()
    {
        var settings = new Dictionary<string, string?> { [HrmsServiceAuth.KeySetting] = Key };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var reached = false;
        var middleware = new PortalSessionMiddleware(_ => { reached = true; return Task.CompletedTask; },
            new NoHttpClients(), configuration, NullLogger.For<PortalSessionMiddleware>());
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = HrmsServiceAuth.CashierSalesPath;
        context.Request.Headers.Cookie = "pos_session=staff-handle";
        context.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(context);
        Assert.False(reached);
        Assert.Equal(401, context.Response.StatusCode);
    }

    [Fact]
    public async Task With_no_key_configured_the_route_is_closed()
    {
        var (status, reached) = await CallMiddleware(HrmsServiceAuth.CashierSalesPath, $"Bearer {Key}", configuredKey: null);
        Assert.False(reached);
        Assert.Equal(401, status);
    }

    [Fact]
    public async Task The_HRMS_key_does_not_open_other_routes()
    {
        // A non-HRMS route falls through to the staff-session check, which wants a cookie.
        var (status, reached) = await CallMiddleware("/api-pos/analytics/sales-report", $"Bearer {Key}");
        Assert.False(reached);
        Assert.Equal(401, status);
    }

    [Theory]
    [InlineData(null, "2026-11-30")]
    [InlineData("2026-11-01", "30/11/2026")]
    [InlineData("2026-11-30", "2026-11-01")]
    [InlineData("2026-09-01", "2026-11-30")]            // 91 days, over the 62-day limit
    public async Task The_controller_rejects_bad_dates(string? from, string? to)
    {
        using var pos = Seeded();
        var controller = new HrmsIntegrationController(new HrmsCashierSalesService(pos.Db), new HrmsBranchListService(pos.Db))
        {
            ControllerContext = new ControllerContext { HttpContext = HrmsContext() },
        };
        Assert.IsType<BadRequestObjectResult>(await controller.GetCashierSales(from, to, default));
    }

    [Fact]
    public async Task The_controller_refuses_a_caller_that_is_not_HRMS()
    {
        using var pos = Seeded();
        var http = new DefaultHttpContext();
        http.Items["CurrentUser"] = PosHarness.Staff("portal-user-42", "Mira Reyes", "Manager", 8);
        var controller = new HrmsIntegrationController(new HrmsCashierSalesService(pos.Db), new HrmsBranchListService(pos.Db))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
        Assert.IsType<UnauthorizedObjectResult>(await controller.GetCashierSales("2026-11-01", "2026-11-30", default));
    }

    private static DefaultHttpContext HrmsContext()
    {
        var http = new DefaultHttpContext();
        http.Items["CurrentUser"] = new CurrentUserContext { Username = "hrms-service", Role = HrmsServiceAuth.ServiceRole, IsSuperUser = true };
        return http;
    }
}
