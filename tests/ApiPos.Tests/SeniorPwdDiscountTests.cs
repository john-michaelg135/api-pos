using System.Text.Json;
using Api.Contracts.OrderEntry;
using Api.Contracts.OrderManagement;
using Api.Contracts.SeniorPwd;
using Api.Controllers;
using Api.Middlewares;
using Applications.Interfaces;
using Applications.SeniorPwd;
using Applications.Services;
using Domains.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace ApiPos.Tests;

/// <summary>Issue #17: the configured Senior/PWD rule on Pricing Configuration, applied to one unit at checkout.</summary>
public class SeniorPwdDiscountTests
{
    private static readonly CurrentUserContext Manager = PosHarness.Staff("portal-user-42", "Ana Reyes", "Manager", 8);
    private static readonly CurrentUserContext Cashier = PosHarness.Staff("portal-cashier-7", "Dina Cruz", "Cashier", 8);
    private const string IdNumber = "12-3456-789-0123456";
    private static readonly JsonSerializerOptions Readable = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private sealed class NoXendit : IXenditService
    {
        public Task<string> CreateInvoiceAsync(string orderNumber, decimal amount, string description, string? successRedirectUrl = null, string? failureRedirectUrl = null) =>
            throw new NotSupportedException();
        public Task<string?> GetInvoiceStatusByOrderNumberAsync(string orderNumber) => Task.FromResult<string?>(null);
    }

    private sealed class Pos : IDisposable
    {
        public PosHarness H { get; } = new();
        public SeniorPwdDiscountService Rules { get; }
        public OrderEntryService Orders { get; }

        public Pos(bool seedRule = true)
        {
            if (seedRule) H.Db.Database.EnsureCreated(); // applies the HasData default rule (5%, ₱125 per week)
            H.Db.Locations.Add(new Location { LocationId = 8, LocationName = "Makati Branch", CreatedAt = DateTime.UtcNow });
            H.Db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya", ProductCategory = "Spreads" });
            AddItem(11, 200m);
            AddItem(12, 20m);
            AddItem(13, 350m);
            H.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = Cashier.PortalUserId!, LocationId = 8, IsPrimary = true });
            H.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = Manager.PortalUserId!, LocationId = 8, IsPrimary = true });
            // web-pos#164: the General Manager granted this Manager Settings → Pricing.
            H.Db.ManageAccessGrants.Add(new ManageAccessGrant { PortalUserId = Manager.PortalUserId!, StaffName = "Ana Reyes", Subtabs = "pricing", GrantedById = "portal-gm", GrantedByName = "Gina Mendoza", UpdatedAt = DateTime.UtcNow });
            H.Db.SaveChanges();
            Rules = new SeniorPwdDiscountService(H.Db, H.Accessor, H.Audit);
            Orders = new OrderEntryService(H.Db, new NoopInventory(), H.Accessor, new NoXendit(), H.Audit, new FakeStaffIdentity(H.Accessor), Rules);
            H.SignIn(Cashier);
        }

        private void AddItem(int variationId, decimal price)
        {
            H.Db.ProductVariations.Add(new ProductVariation { VariationId = variationId, ProductId = 1, VariationName = $"UH-{variationId}|Jar|{variationId}0g" });
            H.Db.ProductPrices.Add(new ProductPrice { VariationId = variationId, Price = price, IsActive = true, EffectiveFrom = DateTime.UtcNow, CreatedAt = DateTime.UtcNow });
        }

        public async Task SetRuleAsync(string kind, string amount, string limit, string per)
        {
            H.SignIn(Manager);
            var result = await Rules.SaveAsync(Form(kind, amount, limit, per));
            Assert.True(result.Saved is not null, result.Reason);
            H.SignIn(Cashier);
        }

        /// <summary>An earlier Senior/PWD sale for the same ID that used <paramref name="amount"/> of the allowance.</summary>
        public void PriorDiscount(decimal amount, DateTime at, string status = "Completed")
        {
            H.Db.Orders.Add(new Order
            {
                OrderNumber = $"ORD-PRIOR-{Guid.NewGuid():N}"[..20], OrderType = "Store", OrderSource = "POS", LocationId = 8,
                PaymentMethod = "Cash", PaymentStatus = "Paid", OrderStatus = status, TotalAmount = 100m,
                CreatedAt = at, UpdatedAt = at, SeniorPwdId = IdNumber, SeniorPwdIdKey = SeniorPwdIds.Key(IdNumber),
                SeniorPwdDiscountKind = "percent", SeniorPwdDiscountHundredths = 500, SeniorPwdLimitInCentavos = 12500,
                SeniorPwdLimitPer = "week", SeniorPwdDiscountAmount = amount,
            });
            H.Db.SaveChanges();
        }

        public void Dispose() => H.Dispose();
    }

    private static SaveSeniorPwdDiscountDto Form(string? kind, string? amount, string? limit, string? per) => new()
    {
        Kind = Json(kind), Amount = Json(amount), Limit = Json(limit), Per = Json(per),
    };

    private static JsonElement? Json(string? value) => value is null ? null : JsonSerializer.SerializeToElement(value);

    private static CreateOrderDto Sale(params (int VariationId, int Quantity)[] items) => new()
    {
        OrderType = "Store", LocationId = 8, PaymentMethod = "Cash",
        ApplyPwdDiscount = true, SeniorPwdType = "Senior", SeniorPwdId = IdNumber, SeniorPwdName = "Lola Basyang",
        Items = items.Select(i => new CartItemDto { VariationId = i.VariationId, Quantity = i.Quantity }).ToList(),
    };

    private static DateTime ThisWeek => SeniorPwdPeriods.Containing("week", DateTime.UtcNow).Start;

    // ── The rule (CRMS port) ─────────────────────────────────────────

    [Theory]
    [InlineData("percent", "5", "125", "week", "5% off, up to ₱125 per week")]
    [InlineData("percent", "7.5", "1,500", "month", "7.5% off, up to ₱1,500 per month")]
    [InlineData("pesos", "₱30", "1,500", "day", "₱30 off, up to ₱1,500 per day")]
    public void Valid_rules_parse_and_describe_like_CRMS(string kind, string amount, string limit, string per, string summary)
    {
        var parsed = SeniorPwdDiscountRule.Parse(Json(kind), Json(amount), Json(limit), Json(per));
        Assert.True(parsed.IsOk, parsed.Reason);
        Assert.Equal(summary, parsed.Rule!.Describe());
    }

    [Theory]
    [InlineData("percent", "5.123", "125", "week", "Enter the discount as a percentage such as 5 or 7.5.")]
    [InlineData("percent", "100.01", "125", "week", "A percentage discount can be at most 100%.")]
    [InlineData("percent", "0", "125", "week", "The discount must be more than zero.")]
    [InlineData("pesos", "200", "125", "week", "A discount of ₱200 is over the limit of ₱125 per week.")]
    [InlineData("pesos", "20", "0", "week", "The limit must be more than ₱0.")]
    [InlineData("pesos", "20", "1,000,001", "week", "The limit can be at most ₱1,000,000.")]
    [InlineData("pesos", "12.50", "125", "week", "Enter the discount in whole pesos such as 30.")]
    [InlineData("percent", "5", "125.50", "week", "Enter the limit in whole pesos such as 1500.")]
    [InlineData("free", "5", "125", "week", "Choose whether the discount is a percentage or an amount in pesos.")]
    [InlineData("percent", "5", "125", "year", "Choose whether the limit is per day, week or month.")]
    public void Invalid_rules_are_refused_in_plain_words(string kind, string amount, string limit, string per, string reason)
    {
        var parsed = SeniorPwdDiscountRule.Parse(Json(kind), Json(amount), Json(limit), Json(per));
        Assert.False(parsed.IsOk);
        Assert.Equal(reason, parsed.Reason);
    }

    [Fact]
    public async Task A_manager_saves_each_type_and_the_saved_rule_reads_back_with_its_summary()
    {
        using var pos = new Pos();
        await pos.SetRuleAsync("pesos", "30", "200", "month");
        var saved = (await pos.Rules.LoadAsync())!;
        Assert.Equal(("pesos", 3000L, 20000L, "month", "Ana Reyes"),
            (saved.DiscountKind, saved.DiscountHundredths, saved.LimitInCentavos, saved.LimitPer, saved.ChangedByName));
        Assert.Equal("₱30 off, up to ₱200 per month", SeniorPwdDiscountService.ToDto(saved).Summary);

        await pos.SetRuleAsync("percent", "7.5", "125", "week");
        Assert.Equal("7.5% off, up to ₱125 per week", SeniorPwdDiscountService.ToDto((await pos.Rules.LoadAsync())!).Summary);

        // Audited with the previous and new rule; nothing about any customer.
        var audit = pos.H.Writer.Entries.Last();
        var json = JsonSerializer.Serialize(audit, Readable);
        Assert.Contains("from ₱30 off, up to ₱200 per month to 7.5% off, up to ₱125 per week", json);
    }

    [Fact]
    public async Task A_cashier_cannot_change_the_rule_and_a_refused_or_invalid_save_leaves_it_unchanged()
    {
        using var pos = new Pos();
        pos.H.SignIn(Cashier);
        var refused = await pos.Rules.SaveAsync(Form("percent", "50", "1000", "week"));
        Assert.Equal(StatusCodes.Status403Forbidden, refused.Status);

        var controller = new SeniorPwdDiscountController(pos.Rules) { ControllerContext = new() { HttpContext = pos.H.Accessor.HttpContext! } };
        var direct = Assert.IsType<ObjectResult>(await controller.Save(Form("percent", "50", "1000", "week")));
        Assert.Equal(StatusCodes.Status403Forbidden, direct.StatusCode);

        // web-pos#164: a Manager without the Pricing grant, and the Owner, are refused too.
        pos.H.SignIn(PosHarness.Staff("portal-other-manager", "Leo Santos", "Manager", 8));
        Assert.Equal(StatusCodes.Status403Forbidden, (await pos.Rules.SaveAsync(Form("percent", "50", "1000", "week"))).Status);
        Assert.Equal(StatusCodes.Status403Forbidden,
            Assert.IsType<ObjectResult>(await controller.Save(Form("percent", "50", "1000", "week"))).StatusCode);
        pos.H.SignIn(PosHarness.Staff("portal-ceo", "Olivia Tan", "CEO"));
        Assert.Equal(StatusCodes.Status403Forbidden, (await pos.Rules.SaveAsync(Form("percent", "50", "1000", "week"))).Status);

        pos.H.SignIn(Manager);
        var invalid = await pos.Rules.SaveAsync(Form("pesos", "500", "125", "week"));
        Assert.Equal(StatusCodes.Status400BadRequest, invalid.Status);

        var rule = (await pos.Rules.LoadAsync())!;
        Assert.Equal("5% off, up to ₱125 per week", SeniorPwdDiscountService.RuleOf(rule).Describe());
    }

    [Fact]
    public async Task A_missing_rule_is_a_read_failure_not_the_default()
    {
        using var pos = new Pos(seedRule: false);
        var controller = new SeniorPwdDiscountController(pos.Rules) { ControllerContext = new() { HttpContext = pos.H.Accessor.HttpContext! } };
        var read = Assert.IsType<ObjectResult>(await controller.Get());
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, read.StatusCode);

        await Assert.ThrowsAsync<SeniorPwdRuleUnavailableException>(() => pos.Orders.CreateOrderAsync(Sale((11, 1))));
        Assert.Empty(pos.H.Db.Orders);
    }

    // ── Whole-peso discounts (cashier money audit) ──────────────────

    [Theory]
    [InlineData(199, 125, 10, null)]          // 5% = ₱9.95 → ₱10, customer pays ₱189
    [InlineData(150, 125, 8, null)]           // 5% = ₱7.50 → ₱8 (.50 goes to the customer)
    [InlineData(89, 125, 4, null)]            // 5% = ₱4.45 → ₱4
    [InlineData(99.50, 125, 4.50, null)]      // 5% = ₱4.98; pays ₱95, a whole peso
    [InlineData(199, 5.40, 5, "allowance")]   // only ₱5.40 left: rounds down, never over the limit
    [InlineData(199, 0.50, 0, "allowance")]   // less than a peso left: nothing
    [InlineData(199, 0, 0, "exhausted")]
    public void The_discount_leaves_a_whole_peso_to_pay(double price, double remaining, double discount, string? reason)
    {
        var (got, _, why) = SeniorPwdDiscountRule.Default.Apply((decimal)price, (decimal)remaining);
        Assert.Equal(((decimal)discount, reason), (got, why));
        Assert.Equal(0m, ((decimal)price - got) % 1m);
    }

    // ── Checkout ─────────────────────────────────────────────────────

    [Fact]
    public async Task Five_percent_with_120_of_125_used_gives_one_unit_of_two_only_5_pesos_then_nothing()
    {
        using var pos = new Pos();
        pos.PriorDiscount(120m, ThisWeek);

        var quote = await pos.Orders.QuoteSeniorPwdAsync(new SeniorPwdQuoteRequestDto
        {
            LocationId = 8, SeniorPwdId = IdNumber, SeniorPwdType = "Senior", SeniorPwdVariationId = 11,
            Items = [new CartItemDto { VariationId = 11, Quantity = 2 }],
        });
        Assert.Equal((10m, 5m, SeniorPwdReductionReasons.Allowance, 395m, 0m),
            (quote.NominalDiscount, quote.Discount, quote.ReductionReason, quote.Total, quote.AllowanceRemainingAfter));

        var sale = await pos.Orders.CreateOrderAsync(Sale((11, 2)).WithExpected(395m));
        Assert.Equal(395m, sale.TotalAmount);
        var line = Assert.Single(sale.Items);
        Assert.Equal((200m, 5m, 395m), (line.UnitPrice, line.SeniorPwdDiscount, line.Subtotal)); // the other unit pays ₱200
        Assert.Equal((5m, 125m, 0m), (sale.SeniorPwdDiscount!.DiscountAmount, sale.SeniorPwdDiscount.AllowanceUsed, sale.SeniorPwdDiscount.AllowanceRemaining));
        Assert.Equal("••••3456", sale.SeniorPwdIdMasked);
        Assert.Equal(395m, pos.H.Db.Payments.Single(p => p.OrderId == sale.OrderId).AmountPaid);

        // The next qualifying sale this week gets nothing, and says why.
        var next = await pos.Orders.CreateOrderAsync(Sale((11, 1)));
        Assert.Equal((200m, 0m, SeniorPwdReductionReasons.Exhausted),
            (next.TotalAmount, next.SeniorPwdDiscount!.DiscountAmount, next.SeniorPwdDiscount.ReductionReason));
    }

    [Fact]
    public async Task A_fixed_30_peso_rule_on_a_20_peso_item_takes_20_and_cash_change_matches()
    {
        using var pos = new Pos();
        await pos.SetRuleAsync("pesos", "30", "125", "week");

        var withDiscount = await pos.Orders.CreateOrderAsync(Sale((12, 1), (13, 1)).WithTender(500m, 12));
        // ₱20 + ₱350 = ₱370; the ₱20 item is chosen and becomes free; change from ₱500 is ₱150.
        Assert.Equal((350m, 500m, 150m), (withDiscount.TotalAmount, withDiscount.AmountTendered, withDiscount.ChangeAmount));
        Assert.Equal((20m, SeniorPwdReductionReasons.Price), (withDiscount.SeniorPwdDiscount!.DiscountAmount, withDiscount.SeniorPwdDiscount.ReductionReason));

        // Without the benefit the same cart is full price.
        var plain = Sale((12, 1), (13, 1));
        plain.ApplyPwdDiscount = false;
        var full = await pos.Orders.CreateOrderAsync(plain);
        Assert.Equal(370m, full.TotalAmount);
        Assert.Null(full.SeniorPwdDiscount);
    }

    [Fact]
    public async Task Without_a_chosen_line_the_highest_priced_unit_gets_the_discount()
    {
        using var pos = new Pos();
        var sale = await pos.Orders.CreateOrderAsync(Sale((12, 3), (13, 1), (11, 2)));
        Assert.Equal(13, sale.SeniorPwdDiscount!.VariationId);
        Assert.Equal(18m, sale.SeniorPwdDiscount.DiscountAmount); // 5% of ₱350 is ₱17.50, rounded to ₱18
        Assert.Equal(60m + 350m + 400m - 18m, sale.TotalAmount);
    }

    [Fact]
    public async Task Last_weeks_discounts_and_voided_sales_do_not_use_this_weeks_allowance()
    {
        using var pos = new Pos();
        pos.PriorDiscount(125m, ThisWeek.AddMinutes(-1));                 // last week (Sunday night, Manila)
        pos.PriorDiscount(125m, ThisWeek.AddMinutes(1), status: "Voided"); // voided gives it back

        var sale = await pos.Orders.CreateOrderAsync(Sale((11, 1)));
        Assert.Equal(10m, sale.SeniorPwdDiscount!.DiscountAmount);
    }

    [Theory]
    [InlineData("2026-12-06T15:59:59Z", "2026-11-29T16:00:00Z")] // Sunday 11:59 PM Manila: still the week from Mon Nov 30
    [InlineData("2026-12-06T16:00:00Z", "2026-12-06T16:00:00Z")] // Monday 12:00 AM Manila: a new week
    public void Weeks_run_Monday_to_Sunday_in_Manila_time(string now, string expectedStart)
    {
        var (start, end) = SeniorPwdPeriods.Containing("week", DateTime.Parse(now).ToUniversalTime());
        Assert.Equal(DateTime.Parse(expectedStart).ToUniversalTime(), start);
        Assert.Equal(start.AddDays(7), end);
    }

    [Fact]
    public async Task Senior_and_PWD_IDs_both_redeem_but_a_sale_needs_the_ID_type_number_and_name()
    {
        using var pos = new Pos();
        var pwd = Sale((11, 1));
        pwd.SeniorPwdType = "PWD";
        pwd.SeniorPwdId = "PWD-0001-777";
        Assert.Equal("PWD", (await pos.Orders.CreateOrderAsync(pwd)).SeniorPwdType);
        Assert.Equal("Senior", (await pos.Orders.CreateOrderAsync(Sale((11, 1)))).SeniorPwdType);

        var noType = Sale((11, 1)); noType.SeniorPwdType = null;
        var noId = Sale((11, 1)); noId.SeniorPwdId = " ";
        var noName = Sale((11, 1)); noName.SeniorPwdName = null;
        var tooShort = Sale((11, 1)); tooShort.SeniorPwdId = "12-";
        var symbols = Sale((11, 1)); symbols.SeniorPwdId = "12/3456#789";
        foreach (var bad in new[] { noType, noId, noName, tooShort, symbols })
            await Assert.ThrowsAsync<InvalidOperationException>(() => pos.Orders.CreateOrderAsync(bad));
    }

    // ── web-pos#168: the verification link from the ID's QR code ─────

    [Fact]
    public async Task A_sale_keeps_the_verification_link_from_the_IDs_QR_code()
    {
        using var pos = new Pos();
        var withLink = Sale((11, 1));
        withLink.SeniorPwdVerificationUrl = "  https://registry.example.test/verify?id=TEST-0001  ";
        var sale = await pos.Orders.CreateOrderAsync(withLink);
        Assert.Equal("https://registry.example.test/verify?id=TEST-0001",
            pos.H.Db.Orders.Single(o => o.OrderId == sale.OrderId).SeniorPwdVerificationUrl);

        var withoutLink = Sale((11, 1));
        withoutLink.SeniorPwdId = "SC-0002-555";
        withoutLink.SeniorPwdVerificationUrl = " ";
        var plain = await pos.Orders.CreateOrderAsync(withoutLink);
        Assert.Null(pos.H.Db.Orders.Single(o => o.OrderId == plain.OrderId).SeniorPwdVerificationUrl);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("ftp://registry.example.test/file")]
    [InlineData("registry.example.test/verify")]
    [InlineData("https://user:secret@registry.example.test/")]
    [InlineData("https://registry.example.test/a b")]
    public async Task A_verification_link_that_is_not_a_plain_web_address_is_refused(string url)
    {
        using var pos = new Pos();
        var bad = Sale((11, 1));
        bad.SeniorPwdVerificationUrl = url;
        await Assert.ThrowsAsync<InvalidOperationException>(() => pos.Orders.CreateOrderAsync(bad));
        Assert.Empty(pos.H.Db.Orders);
    }

    [Fact]
    public void A_verification_link_over_2048_characters_is_refused()
    {
        Assert.Throws<InvalidOperationException>(() =>
            SeniorPwdIds.NormalizeVerificationUrl("https://registry.example.test/" + new string('a', 2048)));
        Assert.Null(SeniorPwdIds.NormalizeVerificationUrl(null));
    }

    [Fact]
    public async Task A_changed_total_is_refused_with_the_new_quote_before_any_money_is_taken()
    {
        using var pos = new Pos();
        var confirmedAt10Off = Sale((11, 1)).WithExpected(190m);
        await pos.SetRuleAsync("percent", "10", "125", "week"); // a manager changes the rule meanwhile

        var changed = await Assert.ThrowsAsync<SeniorPwdQuoteChangedException>(() => pos.Orders.CreateOrderAsync(confirmedAt10Off));
        Assert.Equal(180m, changed.Quote.Total);
        Assert.Empty(pos.H.Db.Orders);
    }

    [Fact]
    public async Task A_retried_sale_returns_the_first_one_and_uses_the_allowance_once()
    {
        using var pos = new Pos();
        var first = Sale((11, 1)); first.ClientRequestId = "register-1-attempt-abc";
        var retry = Sale((11, 1)); retry.ClientRequestId = "register-1-attempt-abc";

        var a = await pos.Orders.CreateOrderAsync(first);
        var b = await pos.Orders.CreateOrderAsync(retry);
        Assert.Equal(a.OrderId, b.OrderId);
        Assert.Single(pos.H.Db.Orders);
        Assert.Equal(10m, await pos.Rules.UsedInPeriodAsync(SeniorPwdIds.Key(IdNumber), ThisWeek, ThisWeek.AddDays(7)));
    }

    [Fact]
    public async Task Online_orders_cannot_take_the_in_store_discount()
    {
        using var pos = new Pos();
        var online = new CreateEcommerceOrderDto { ApplyPwdDiscount = true, Items = [new CartItemDto { VariationId = 11, Quantity = 1 }] };
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => pos.Orders.CreateEcommerceOrderAsync(online));
        Assert.Contains("in-store", refused.Message);
    }

    [Fact]
    public async Task The_ID_number_never_reaches_the_sale_audit_event()
    {
        using var pos = new Pos();
        await pos.Orders.CreateOrderAsync(Sale((11, 1)));
        var json = JsonSerializer.Serialize(pos.H.Writer.Entries, Readable);
        Assert.Contains("Senior/PWD discount", json);
        Assert.DoesNotContain("3456", json);
        Assert.DoesNotContain("Lola Basyang", json);
    }

    // ── After the sale ───────────────────────────────────────────────

    [Fact]
    public async Task A_rule_change_leaves_the_sale_and_its_refund_on_the_original_amounts()
    {
        using var pos = new Pos();
        var sale = await pos.Orders.CreateOrderAsync(Sale((11, 2))); // 5% of ₱200 → ₱10 off, total ₱390
        await pos.SetRuleAsync("pesos", "50", "500", "day");

        // Reprint: the saved rule and amounts, not today's.
        var reprint = (await pos.Orders.GetOrderByIdAsync(sale.OrderId))!;
        Assert.Equal(("5% off, up to ₱125 per week", 10m, 390m),
            (reprint.SeniorPwdDiscount!.RuleSummary, reprint.SeniorPwdDiscount.DiscountAmount, reprint.TotalAmount));

        // Refund one unit, then the other: the discounted unit comes back first, then a full-price one.
        var order = pos.H.Db.Orders.Single(o => o.OrderId == sale.OrderId);
        order.CreatedAt = DateTime.UtcNow; // inside the refund window
        pos.H.Db.SaveChanges();
        var orders = new OrderManagementService(pos.H.Db, new NoopInventory(), pos.H.Accessor, pos.H.Audit, new FakeStaffIdentity(pos.H.Accessor));
        await orders.RequestRefundAsync(sale.OrderId, "Return (Sealed/Sellable Condition)", null, [new RefundItemDto { VariationId = 11, Quantity = 1 }]);
        Assert.Equal(190m, pos.H.Db.RefundRequests.Single().RefundAmount);

        // A new checkout uses the new rule.
        var later = await pos.Orders.CreateOrderAsync(Sale((11, 1)));
        Assert.Equal(50m, later.SeniorPwdDiscount!.DiscountAmount);
    }

    [Fact]
    public void Refund_amounts_follow_the_discounted_unit_first_and_leave_older_lines_unchanged()
    {
        var line = new OrderItem { UnitPrice = 200m, Quantity = 3, SeniorPwdDiscount = 5m, Subtotal = 595m };
        Assert.Equal(195m, SeniorPwdRefunds.For(line, 0, 1));
        Assert.Equal(200m, SeniorPwdRefunds.For(line, 1, 1));
        Assert.Equal(595m, SeniorPwdRefunds.For(line, 0, 3));

        var older = new OrderItem { UnitPrice = 142.86m, Quantity = 2, Subtotal = 285.72m }; // a 20%-era line
        Assert.Equal(285.72m, SeniorPwdRefunds.For(older, 0, 2));
    }
}

internal static class SaleExtensions
{
    // Small helpers so the tests read like the checkout steps.
    public static CreateOrderDto WithExpected(this CreateOrderDto dto, decimal total) { dto.ExpectedTotal = total; return dto; }
    public static CreateOrderDto WithTender(this CreateOrderDto dto, decimal cash, int chosenVariation)
    {
        dto.AmountTendered = cash;
        dto.SeniorPwdVariationId = chosenVariation;
        return dto;
    }
}
