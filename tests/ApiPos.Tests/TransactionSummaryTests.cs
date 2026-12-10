using Api.Contracts.OrderManagement;
using Api.Middlewares;
using Applications.TransactionSummaries;
using Domains.Entities;
using Microsoft.EntityFrameworkCore;

namespace ApiPos.Tests;

/// <summary>
/// Issue #98: provisional Transaction Summaries. Totals come from the recorded sale; reprints reuse the
/// issued version; payment, refund and void changes make a new version without rewriting the old one;
/// branch scope is enforced; notices are always present and nothing unverified is shown.
/// </summary>
public class TransactionSummaryTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 1, 2, 0, 0, DateTimeKind.Utc);
    private static readonly CurrentUserContext Cashier = PosHarness.Staff("portal-cashier-8", "Cara Cruz", "Cashier", 8);
    private static readonly CurrentUserContext OtherBranch = PosHarness.Staff("portal-cashier-9", "Paolo Diaz", "Cashier", 9);

    private readonly PosHarness _pos = new();
    private DateTime _now = T0.AddMinutes(5);

    public TransactionSummaryTests()
    {
        var db = _pos.Db;
        db.Locations.Add(new Location { LocationId = 8, LocationName = "Makati Branch", LocationType = "Store", CreatedAt = T0 });
        db.Locations.Add(new Location { LocationId = 9, LocationName = "Pasig Branch", LocationType = "Store", CreatedAt = T0 });
        db.PosUserLocations.Add(new PosUserLocation { AuthUserId = Cashier.PortalUserId!, LocationId = 8, IsPrimary = true });
        db.PosUserLocations.Add(new PosUserLocation { AuthUserId = OtherBranch.PortalUserId!, LocationId = 9, IsPrimary = true });
        db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya", ProductCategory = "Spreads" });
        db.Products.Add(new Product { ProductId = 2, ProductName = "Ube Jam", ProductCategory = "Spreads" });
        db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "UH-1|Jar|250g" });
        db.ProductVariations.Add(new ProductVariation { VariationId = 21, ProductId = 2, VariationName = "UJ-1|Jar|350g" });
        db.SaveChanges();
        _pos.SignIn(Cashier);
    }

    public void Dispose() => _pos.Dispose();

    private TransactionSummaryService Service(TransactionSummaryOptions? options = null) =>
        new(_pos.Db, _pos.Accessor, options ?? new TransactionSummaryOptions(), _pos.Audit, clock: () => _now);

    private Order AddOrder(int id, decimal total, string orderStatus = "Completed", string paymentStatus = "Paid",
        string method = "Cash", int location = 8, params (int variation, int qty, decimal unit, decimal subtotal)[] lines)
    {
        var order = new Order
        {
            OrderId = id, OrderNumber = $"ORD-{id:0000}", OrderType = "Store", OrderSource = "POS", LocationId = location,
            PaymentMethod = method, PaymentStatus = paymentStatus, OrderStatus = orderStatus, TotalAmount = total,
            CreatedAt = T0, UpdatedAt = T0,
        };
        _pos.Db.Orders.Add(order);
        foreach (var (variation, qty, unit, subtotal) in lines)
            _pos.Db.OrderItems.Add(new OrderItem { OrderId = id, VariationId = variation, Quantity = qty, UnitPrice = unit, Subtotal = subtotal, CreatedAt = T0 });
        _pos.Db.SaveChanges();
        return order;
    }

    private void Pay(int orderId, decimal amount, string channel = "Cash", string status = "Success", string? reference = null)
    {
        _pos.Db.Payments.Add(new Payment { OrderId = orderId, AmountPaid = amount, PaymentChannel = channel, PaymentStatus = status, GatewayReferenceNumber = reference, PaidAt = T0 });
        _pos.Db.SaveChanges();
    }

    private void Update(int orderId, Action<Order> change)
    {
        var order = _pos.Db.Orders.Single(o => o.OrderId == orderId);
        change(order);
        _pos.Db.SaveChanges();
        _pos.Db.ChangeTracker.Clear();
    }

    private async Task<TransactionSummaryDto> Issue(int orderId, TransactionSummaryOptions? options = null)
    {
        _pos.Db.ChangeTracker.Clear();
        var result = await Service(options).IssueAsync(orderId);
        Assert.Equal(TransactionSummaryOutcome.Ok, result.Outcome);
        return result.Summary!;
    }

    [Fact]
    public async Task Cash_sale_shows_recorded_lines_totals_tendered_change_and_notices()
    {
        AddOrder(1, 330m, lines: [(11, 2, 100m, 200m), (21, 1, 130m, 130m)]);
        Update(1, o => { o.AmountTendered = 500m; o.ChangeAmount = 170m; });
        Pay(1, 330m);

        var summary = await Issue(1);

        Assert.Equal("TRANSACTION SUMMARY", summary.DocumentTitle);
        Assert.Equal("ORD-0001", summary.TransactionReference);
        Assert.Contains(TransactionSummaryDto.NotInvoiceNotice, summary.Notices);
        Assert.Contains(TransactionSummaryDto.ReferenceOnlyNotice, summary.Notices);
        Assert.DoesNotContain(TransactionSummaryDto.NoInputTaxNotice, summary.Notices);
        Assert.Null(summary.Business.TaxStatus);
        Assert.Null(summary.Business.Tin);
        Assert.Equal("Makati Branch", summary.Branch.Name);
        Assert.Contains("Branch address", summary.Unavailable);
        Assert.Equal(["Ube Halaya", "Ube Jam"], summary.Items.Select(i => i.Description));
        Assert.Equal("Jar · 250g", summary.Items[0].Variation);
        Assert.Equal(330m, summary.Totals.TotalDue);
        Assert.Equal(330m, summary.Totals.AmountPaid);
        Assert.Equal(0m, summary.Totals.Balance);
        Assert.Null(summary.Totals.Adjustment);
        Assert.Equal("Paid", summary.Status.PaymentState);
        Assert.Equal(500m, summary.Cash!.Tendered);
        Assert.Equal(170m, summary.Cash.Change);
        Assert.Equal(1, summary.Version);
        Assert.Equal("Cara Cruz", summary.GeneratedByName);
    }

    [Fact]
    public async Task Senior_pwd_discount_reconciles_and_id_is_masked()
    {
        AddOrder(2, 180m, lines: [(11, 2, 100m, 180m)]);
        Update(2, o => { o.SeniorPwdType = "Senior"; o.SeniorPwdId = "SC-2024-123456"; o.SeniorPwdName = "Lola Basyang"; });
        Pay(2, 180m);

        var summary = await Issue(2);

        Assert.Equal(200m, summary.Totals.ItemsGross);
        var discount = Assert.Single(summary.Totals.Discounts);
        Assert.Equal("Senior/PWD discount", discount.Label);
        Assert.Equal(20m, discount.Amount);
        Assert.Equal(summary.Totals.ItemsGross - discount.Amount, summary.Totals.TotalDue);
        Assert.Equal("••••3456", summary.DiscountBeneficiary!.IdMasked);
        var json = System.Text.Json.JsonSerializer.Serialize(summary);
        Assert.DoesNotContain("123456", json.Replace("••••3456", string.Empty));
        Assert.DoesNotContain("Lola Basyang", json);
    }

    [Fact]
    public async Task Unexplained_total_difference_is_shown_so_the_summary_adds_up()
    {
        AddOrder(3, 250m, lines: [(11, 2, 100m, 200m)]);
        Pay(3, 250m);

        var summary = await Issue(3);

        Assert.Equal(50m, summary.Totals.Adjustment!.Amount);
        Assert.Equal(summary.Items.Sum(i => i.Amount) + summary.Totals.Adjustment.Amount, summary.Totals.TotalDue);
    }

    [Fact]
    public async Task Reprint_reuses_the_issued_version_and_changes_nothing_on_the_sale()
    {
        AddOrder(4, 100m, lines: [(11, 1, 100m, 100m)]);
        Pay(4, 100m);

        var first = await Issue(4);
        _now = _now.AddHours(3);
        var again = await Issue(4);

        Assert.Equal(1, again.Version);
        Assert.Equal(first.GeneratedAtUtc, again.GeneratedAtUtc);
        Assert.Equal(1, await _pos.Db.TransactionSummarySnapshots.CountAsync());
        Assert.Equal(1, await _pos.Db.Payments.CountAsync());
        Assert.Equal(1, await _pos.Db.Orders.CountAsync());
        Assert.Single(_pos.Writer.Entries);
    }

    [Fact]
    public async Task Later_settlement_adds_a_version_keeps_the_first_and_its_item_names()
    {
        AddOrder(5, 1000m, orderStatus: "Processing", paymentStatus: "Partial", lines: [(11, 10, 100m, 1000m)]);
        Pay(5, 400m);

        var first = await Issue(5);
        Assert.Equal("Partially paid", first.Status.PaymentState);
        Assert.Equal(600m, first.Totals.Balance);

        // Product renamed and branch renamed after issue; the balance is then paid.
        _pos.Db.Products.Single(p => p.ProductId == 1).ProductName = "Ube Halaya (new label)";
        _pos.Db.Locations.Single(l => l.LocationId == 8).LocationName = "Makati Flagship";
        _pos.Db.SaveChanges();
        Pay(5, 600m);
        Update(5, o => { o.PaymentStatus = "Paid"; o.OrderStatus = "Completed"; });
        _now = _now.AddDays(2);

        var second = await Issue(5);
        Assert.Equal(2, second.Version);
        Assert.Equal("Paid", second.Status.PaymentState);
        Assert.Equal(0m, second.Totals.Balance);
        Assert.Equal("Ube Halaya", second.Items[0].Description);
        Assert.Equal("Makati Branch", second.Branch.Name);
        Assert.Equal([1, 2], second.Versions.Select(v => v.Version));

        var original = await Service().GetVersionAsync(5, 1);
        Assert.Equal("Partially paid", original.Summary!.Status.PaymentState);
        Assert.Equal(400m, original.Summary.Totals.AmountPaid);
        Assert.False(original.Summary.IsLatest);
    }

    [Fact]
    public async Task Charge_sale_without_payment_is_unpaid_not_paid()
    {
        AddOrder(6, 500m, orderStatus: "Processing", paymentStatus: "Pending", method: "Charge", lines: [(11, 5, 100m, 500m)]);

        var summary = await Issue(6);

        Assert.Equal("Unpaid", summary.Status.PaymentState);
        Assert.Equal(0m, summary.Totals.AmountPaid);
        Assert.Equal(500m, summary.Totals.Balance);
        Assert.Null(summary.Cash);
    }

    [Fact]
    public async Task Voided_and_refunded_sales_are_never_shown_as_completed_payments()
    {
        AddOrder(7, 100m, orderStatus: "Voided", lines: [(11, 1, 100m, 100m)]);
        Pay(7, 100m);
        AddOrder(8, 200m, lines: [(11, 2, 100m, 200m)]);
        Pay(8, 200m);
        _pos.Db.RefundRequests.Add(new RefundRequest
        {
            OrderId = 8, VariationId = 11, LocationId = 8, QuantityToReturn = 1, Reason = "Damaged", Status = "Approved",
            RefundAmount = 100m, CreatedAt = T0, UpdatedAt = T0,
        });
        AddOrder(9, 100m, orderStatus: "Refunded", lines: [(11, 1, 100m, 100m)]);
        Pay(9, 100m);
        _pos.Db.SaveChanges();

        Assert.Equal("Voided", (await Issue(7)).Status.PaymentState);
        var partial = await Issue(8);
        Assert.Equal("Partially refunded", partial.Status.PaymentState);
        Assert.Equal(100m, partial.Totals.Refunded);
        Assert.Equal("Refunded", (await Issue(9)).Status.PaymentState);
    }

    [Fact]
    public async Task Gcash_reference_is_masked()
    {
        AddOrder(10, 100m, method: "GCash", lines: [(11, 1, 100m, 100m)]);
        Pay(10, 100m, channel: "GCash", reference: "1029384756123");

        var summary = await Issue(10);

        Assert.Equal("••••6123", Assert.Single(summary.Payments).ReferenceMasked);
        Assert.DoesNotContain("1029384756123", System.Text.Json.JsonSerializer.Serialize(summary));
    }

    [Fact]
    public async Task Marked_paid_without_a_payment_record_says_the_amount_is_unavailable()
    {
        AddOrder(11, 100m, lines: [(11, 1, 100m, 100m)]);

        var summary = await Issue(11);

        Assert.Null(summary.Totals.AmountPaid);
        Assert.Contains("Payment records", summary.Unavailable);
    }

    [Fact]
    public async Task Other_branches_and_unconfirmed_orders_are_refused()
    {
        AddOrder(12, 100m, location: 9, lines: [(11, 1, 100m, 100m)]);
        AddOrder(13, 100m, orderStatus: "Pending", paymentStatus: "Pending", lines: [(11, 1, 100m, 100m)]);

        Assert.Equal(TransactionSummaryOutcome.NotFound, (await Service().IssueAsync(12)).Outcome);
        Assert.Equal(TransactionSummaryOutcome.NotFinalized, (await Service().IssueAsync(13)).Outcome);
        Assert.Equal(TransactionSummaryOutcome.NotFound, (await Service().IssueAsync(999)).Outcome);

        _pos.SignIn(OtherBranch);
        await Service().IssueAsync(12);
        _pos.SignIn(Cashier);
        Assert.Equal(TransactionSummaryOutcome.NotFound, (await Service().GetVersionAsync(12, 1)).Outcome);

        _pos.SignIn(null);
        Assert.Equal(TransactionSummaryOutcome.NotFound, (await Service().IssueAsync(12)).Outcome);
    }

    [Fact]
    public async Task Non_vat_status_and_registration_details_appear_only_when_configured()
    {
        AddOrder(14, 100m, lines: [(11, 1, 100m, 100m)]);
        Pay(14, 100m);
        var options = new TransactionSummaryOptions
        {
            NonVatVerified = true, Tin = "123-456-789-00000", RegisteredName = "Bren Raphael's Food Products",
            BranchAddresses = new Dictionary<int, string> { [8] = "1 Ayala Ave, Makati City" },
        };

        var summary = await Issue(14, options);

        Assert.Equal("NON-VAT", summary.Business.TaxStatus);
        Assert.Contains(TransactionSummaryDto.NoInputTaxNotice, summary.Notices);
        Assert.Equal("123-456-789-00000", summary.Business.Tin);
        Assert.Equal("1 Ayala Ave, Makati City", summary.Branch.Address);
        Assert.DoesNotContain("Branch address", summary.Unavailable);
    }

    [Fact]
    public void Branch_addresses_parse_from_json_and_ignore_bad_input()
    {
        Assert.Equal("A St", TransactionSummaryOptions.ParseBranchAddresses("{\"8\":\"A St\",\"x\":\"B\",\"9\":3}")[8]);
        Assert.Single(TransactionSummaryOptions.ParseBranchAddresses("{\"8\":\"A St\",\"x\":\"B\",\"9\":3}"));
        Assert.Empty(TransactionSummaryOptions.ParseBranchAddresses("not json"));
    }
}
