using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Api.Controllers;
using Api.Middlewares;
using Applications.Probe;
using Applications.StaffAlerts;
using Domains.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace ApiPos.Tests;

/// <summary>Issue #39: Probe's rules, morning run, model wording checks, per-person dismissals, scope and access.</summary>
public class ProbeTests
{
    // Noon in Manila on 4 Dec 2026. The 7-day period is 26 Nov 16:00Z – 3 Dec 16:00Z.
    private static readonly DateTime Now = new(2026, 12, 4, 4, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime InPeriod = new(2026, 12, 1, 2, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime BeforePeriod = new(2026, 11, 22, 2, 0, 0, DateTimeKind.Utc);

    private const int Antipolo = 1;
    private const int Cainta = 2;
    private const int UbeJar = 11;
    private const int UbeTub = 12;

    private sealed class FakeModel(Func<string, string?>? reply = null) : IProbeLanguageModel
    {
        public List<string> Prompts { get; } = [];

        public Task<ProbeModelReply?> AskAsync(string system, string prompt, int maxOutputTokens, TimeSpan timeout, CancellationToken ct = default)
        {
            Prompts.Add(prompt);
            var json = reply?.Invoke(prompt);
            return Task.FromResult(json is null ? null : new ProbeModelReply("fake-model", json));
        }
    }

    private static ProbeViewer Manager(string id = "mgr-1", params int[] branches) =>
        new(id, $"Manager {id}", "Manager", branches.Length == 0 ? [Antipolo] : branches);

    private static ProbeViewer GeneralManager() => new("gm-1", "Gina GM", "General Manager", []);

    private static ProbeViewer Owner() => new("ceo-1", "Owner", "CEO", []);

    private static ProbeScope Branch(int id) => new(id, id == Antipolo ? "Antipolo Store Branch" : "Cainta Store Branch", [id]);

    private static void SeedCatalog(PosHarness pos)
    {
        pos.Db.Locations.Add(new Location { LocationId = Antipolo, LocationName = "Antipolo Store Branch", CreatedAt = Now.AddYears(-1) });
        pos.Db.Locations.Add(new Location { LocationId = Cainta, LocationName = "Cainta Store Branch", CreatedAt = Now.AddYears(-1) });
        pos.Db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Jam", ProductCategory = "Spreads" });
        pos.Db.ProductVariations.Add(new ProductVariation { VariationId = UbeJar, ProductId = 1, VariationName = "Smooth 250g" });
        pos.Db.ProductVariations.Add(new ProductVariation { VariationId = UbeTub, ProductId = 1, VariationName = "Tidbits 500g" });
        pos.Db.SaveChanges();
    }

    private static int _nextOrder;

    private static int AddSale(PosHarness pos, int location, int variation, int quantity, DateTime at, decimal price = 100m,
        string status = "Completed", string number = "", string? seniorName = null, string? seniorId = null, decimal? seniorDiscount = null,
        string method = "Cash", string paymentStatus = "Paid")
    {
        var id = Interlocked.Increment(ref _nextOrder) + 1000;
        var gross = price * quantity;
        var subtotal = gross - (seniorDiscount ?? 0);
        pos.Db.Orders.Add(new Order
        {
            OrderId = id, OrderNumber = string.IsNullOrEmpty(number) ? $"ORD-{id}" : number, LocationId = location,
            OrderStatus = status, PaymentMethod = method, PaymentStatus = paymentStatus, TotalAmount = subtotal,
            SeniorPwdName = seniorName, SeniorPwdId = seniorId, SubmittedBy = 1001, CreatedAt = at, UpdatedAt = at,
        });
        pos.Db.OrderItems.Add(new OrderItem
        {
            OrderId = id, VariationId = variation, Quantity = quantity, UnitPrice = price, Subtotal = subtotal,
            SeniorPwdDiscount = seniorDiscount, CreatedAt = at,
        });
        return id;
    }

    /// <summary>30 completed one-jar sales at Antipolo in the period: just enough for insights.</summary>
    private static List<int> SeedEnoughSales(PosHarness pos, int count = 30)
    {
        var ids = new List<int>();
        for (var i = 0; i < count; i++) ids.Add(AddSale(pos, Antipolo, UbeJar, 1, InPeriod.AddHours(-i)));
        pos.Db.SaveChanges();
        return ids;
    }

    private static ProbeInsightService Insights(PosHarness pos, IProbeLanguageModel? model = null, ProbeOptions? options = null) =>
        new(pos.Db, new ProbeFactsLoader(pos.Db), model ?? new FakeModel(), pos.Audit, NullLogger.For<ProbeInsightService>(), options);

    private static ProbeFacts Facts(int orders = 30, Action<ProbeFactsBuilder>? build = null)
    {
        var b = new ProbeFactsBuilder { Orders = orders };
        build?.Invoke(b);
        return b.Build();
    }

    private sealed class ProbeFactsBuilder
    {
        public int Orders { get; set; }
        public List<ProbeStockFacts> Stock { get; } = [];
        public ProbeRefundFacts Refunds { get; set; } = new();
        public List<ProbeVariationSales> Variations { get; } = [];

        public ProbeFacts Build() => new()
        {
            Scope = Branch(Antipolo), Days = 7, Orders = Orders, PreviousOrders = Orders,
            Stock = Stock, Refunds = Refunds, Variations = Variations,
        };
    }

    // ── Rules ──

    [Fact]
    public void Fewer_than_30_completed_sales_make_no_insight()
    {
        var facts = Facts(orders: 29, b => b.Stock.Add(new ProbeStockFacts(Antipolo, "Antipolo", UbeJar, "Ube Jam Smooth", 1, 30, 2m, 0, [1])));

        Assert.Empty(ProbeRules.BuildInsights(facts));
        Assert.NotEmpty(ProbeRules.BuildInsights(Facts(orders: 30, b => b.Stock.Add(new ProbeStockFacts(Antipolo, "Antipolo", UbeJar, "Ube Jam Smooth", 1, 30, 2m, 0, [1])))));
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public void Stock_fires_at_five_days_left_or_fewer(int daysLeft, bool fires)
    {
        var facts = Facts(build: b => b.Stock.Add(new ProbeStockFacts(Antipolo, "Antipolo", UbeJar, "Ube Jam Smooth", 10, 28, 2m, daysLeft, [1])));

        var stock = ProbeRules.BuildInsights(facts).Where(i => i.Category == "stock").ToList();

        Assert.Equal(fires, stock.Count == 1);
    }

    [Theory]
    [InlineData(2, "high")]
    [InlineData(3, "watch")]
    public void Stock_is_high_priority_at_two_days_or_fewer(int daysLeft, string priority)
    {
        var facts = Facts(build: b => b.Stock.Add(new ProbeStockFacts(Antipolo, "Antipolo", UbeJar, "Ube Jam Smooth", 4, 28, 2m, daysLeft, [1])));

        Assert.Equal(priority, ProbeRules.BuildInsights(facts).Single().Priority);
    }

    // Another product sold 100 with some returned; this product's rate must be at least 5% and twice the overall rate.
    [Theory]
    [InlineData(3, 30, 3, true)]    // 10%, overall 6 of 130 (4.6%)
    [InlineData(2, 20, 2, false)]   // only 2 units: below the 3-unit floor
    [InlineData(3, 70, 3, false)]   // 4.3%: below the 5% floor
    public void Refund_card_needs_three_units_five_percent_and_twice_the_average(int refunded, int sold, int otherRefunded, bool fires)
    {
        var facts = Facts(build: b => b.Refunds = new ProbeRefundFacts
        {
            Sold = sold + 100,
            Refunded = refunded + otherRefunded,
            Requests = refunded + otherRefunded,
            Variations =
            [
                new ProbeRefundVariation(UbeJar, "Ube Jam Smooth", sold, refunded, [1, 2, 3]),
                new ProbeRefundVariation(UbeTub, "Ube Jam Tidbits", 100, otherRefunded, [4]),
            ],
        });

        var refunds = ProbeRules.BuildInsights(facts).Where(i => i.Category == "refunds" && i.Key.EndsWith($":{UbeJar}")).ToList();

        Assert.Equal(fires, refunds.Count == 1);
    }

    [Fact]
    public void Refund_card_needs_twice_the_average()
    {
        // 3 of 30 (10%) when the whole branch returned 6% → 1.7×: no card.
        var facts = Facts(build: b => b.Refunds = new ProbeRefundFacts
        {
            Sold = 100, Refunded = 6, Requests = 6,
            Variations = [new ProbeRefundVariation(UbeJar, "Ube Jam Smooth", 30, 3, [1]), new ProbeRefundVariation(UbeTub, "Ube Jam Tidbits", 70, 3, [2])],
        });

        Assert.DoesNotContain(ProbeRules.BuildInsights(facts), i => i.Category == "refunds");
    }

    [Theory]
    [InlineData(10, 7, true)]   // 30% fewer, from 10
    [InlineData(10, 8, false)]  // 20% fewer
    [InlineData(9, 1, false)]   // under 10 units before
    public void Sales_drop_needs_thirty_percent_from_ten_units(int before, int now, bool fires)
    {
        var facts = Facts(build: b => b.Variations.Add(new ProbeVariationSales(UbeJar, "Ube Jam Smooth", now, before, [1])));

        Assert.Equal(fires, ProbeRules.BuildInsights(facts).Any(i => i.Category == "sales"));
    }

    [Fact]
    public void A_dismissed_card_returns_only_when_a_number_grows()
    {
        var seen = new Dictionary<string, int> { ["count"] = 7, ["days"] = 7 };

        Assert.False(ProbeRules.Worsened(new Dictionary<string, int> { ["count"] = 7, ["days"] = 7 }, seen));
        Assert.False(ProbeRules.Worsened(new Dictionary<string, int> { ["count"] = 5, ["days"] = 7 }, seen));
        Assert.True(ProbeRules.Worsened(new Dictionary<string, int> { ["count"] = 8, ["days"] = 7 }, seen));
    }

    // ── Model wording ──

    [Theory]
    [InlineData("Ube Jam Smooth may run out in about 2 days; ask for stock.", true)]
    [InlineData("It sold 99 jars, so ask for stock.", false)]
    [InlineData("Ninety jars sold.", false)]
    [InlineData("See https://example.test for details.", false)]
    [InlineData("Open /stock-management to check.", false)]
    public void A_note_may_quote_only_the_cards_numbers_and_no_link(string note, bool kept)
    {
        Assert.Equal(kept, ProbeText.QuotesOnlyFacts(note, "Ube Jam Smooth may run out in about 2 days. 4 left.", new Dictionary<string, int> { ["daysShort"] = 3 }));
    }

    [Fact]
    public void Masking_hides_emails_phone_numbers_and_named_values()
    {
        var masked = ProbeText.Mask("Call 0917 123 4567 or ana@example.test about Juan Cruz", ["Juan Cruz"]);

        Assert.Equal("Call [number] or [email] about [private]", masked);
    }

    // ── Morning run ──

    [Fact]
    public async Task The_run_stores_a_worded_card_and_drops_a_note_with_an_invented_number()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        SeedEnoughSales(pos);
        pos.Db.Stocks.Add(new Stock { LocationId = Antipolo, VariationId = UbeJar, Quantity = 4, UpdatedAt = Now });
        pos.Db.SaveChanges();
        var model = new FakeModel(_ => JsonSerializer.Serialize(new
        {
            summary = "Ube Jam Smooth is close to running out at Antipolo; ask for stock first.",
            notes = new object[] { new { n = 1, note = "At this pace it lasts about 1 day, so request stock today." }, new { n = 1, note = "duplicate" } },
        }));

        var summary = await Insights(pos, model).RunScopeAsync(Branch(Antipolo), 7, Now);

        Assert.True(summary.EnoughData);
        Assert.True(summary.Worded);
        var run = pos.Db.ProbeInsightRuns.Single();
        Assert.Equal("fake-model", run.Model);
        Assert.Equal(ProbeInsightService.System, run.SystemPrompt);
        var cards = JsonSerializer.Deserialize<List<ProbeInsight>>(run.Insights, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var stock = Assert.Single(cards, c => c.Category == "stock");
        Assert.Equal("high", stock.Priority);
        Assert.Equal("At this pace it lasts about 1 day, so request stock today.", stock.Ai);
        Assert.NotNull(run.Summary);
    }

    [Fact]
    public async Task A_note_quoting_a_number_not_in_the_facts_falls_back_to_the_rules_next_step()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        SeedEnoughSales(pos);
        pos.Db.Stocks.Add(new Stock { LocationId = Antipolo, VariationId = UbeJar, Quantity = 4, UpdatedAt = Now });
        pos.Db.SaveChanges();
        var model = new FakeModel(_ => """{"summary":"Sales rose 731% this week.","notes":[{"n":1,"note":"It will be gone in 37 hours."}]}""");

        await Insights(pos, model).RunScopeAsync(Branch(Antipolo), 7, Now);

        var run = pos.Db.ProbeInsightRuns.Single();
        Assert.Null(run.Summary);
        var cards = JsonSerializer.Deserialize<List<ProbeInsight>>(run.Insights, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.All(cards, c => Assert.Null(c.Ai));
    }

    [Fact]
    public async Task With_too_few_sales_no_model_is_asked()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        SeedEnoughSales(pos, count: 29);
        var model = new FakeModel(_ => "{}");

        var summary = await Insights(pos, model).RunScopeAsync(Branch(Antipolo), 7, Now);

        Assert.False(summary.EnoughData);
        Assert.Empty(model.Prompts);
        var run = pos.Db.ProbeInsightRuns.Single();
        Assert.Null(run.Model);
        Assert.Null(run.SentText);
        Assert.Equal("[]", run.Insights);
    }

    [Fact]
    public async Task PROBE_MIN_ORDERS_lowers_the_minimum_for_a_demo()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        SeedEnoughSales(pos, count: 29);
        pos.Db.Stocks.Add(new Stock { LocationId = Antipolo, VariationId = UbeJar, Quantity = 4, UpdatedAt = Now });
        pos.Db.SaveChanges();
        var options = new ProbeOptions { MinOrders = 10 };

        var summary = await Insights(pos, new FakeModel(_ => null), options).RunScopeAsync(Branch(Antipolo), 7, Now);
        var latest = await Insights(pos, options: options).LatestAsync(GeneralManager(), Branch(Antipolo), 7);

        Assert.True(summary.EnoughData);
        Assert.Equal(10, latest.MinOrders);
    }

    [Fact]
    public void A_count_of_zero_says_out_of_stock_not_about_0_days()
    {
        var facts = Facts(orders: 30, b => b.Stock.Add(new ProbeStockFacts(Antipolo, "Antipolo", UbeJar, "Ube Jam Smooth", 0, 34, 2.4m, 0, [1])));

        var card = ProbeRules.BuildInsights(facts).Single(i => i.Category == "stock");

        Assert.Equal("Ube Jam Smooth is out of stock", card.Headline);
        Assert.Equal("high", card.Priority);
        Assert.DoesNotContain("0 days", string.Join(" ", card.Steps));
        Assert.Equal("Ube Jam Smooth is out", ProbeRules.BuildStats(facts).StockWatch.Note);
    }

    [Theory]
    [InlineData("Ube Halaya Smooth", "UBH-SM-250|Pouch|250g", "Ube Halaya Smooth (250g pouch)")]
    [InlineData("120 Mesh Ube Powder", "UHJ-250G-CONTAINER|Container|250 G", "120 Mesh Ube Powder (250g container)")]
    [InlineData("Ube Halaya Tidbit", "UHT-SM-199|Pouch|99g", "Ube Halaya Tidbit (99g pouch)")]
    [InlineData("Ube Jam", "Smooth 250g", "Ube Jam (smooth 250g)")]
    [InlineData("Ube Jam", "", "Ube Jam")]
    [InlineData("Ube Jam", "UBJ-01", "Ube Jam")]
    [InlineData("Ube Jam", "Ube Jam", "Ube Jam")]
    [InlineData("Ube Jam", "PET Jar", "Ube Jam (PET Jar)")]
    public void Product_names_read_like_a_person_wrote_them(string product, string variation, string expected)
    {
        Assert.Equal(expected, ProbeText.ProductName(product, variation));
    }

    [Fact]
    public void Runs_stored_before_names_were_cleaned_up_read_by_name_and_size()
    {
        var stored = "{\"stockWatch\":{\"value\":2,\"note\":\"120 Mesh Ube Powder UHJ-250G-CONTAINER|Container|250 G in ~0 days\",\"tone\":\"warn\"}}";
        Assert.Equal("{\"stockWatch\":{\"value\":2,\"note\":\"120 Mesh Ube Powder (250g container) in ~0 days\",\"tone\":\"warn\"}}",
            ProbeText.TidyStoredNames(stored));
        Assert.Equal("Ube Halaya Smooth (250g pouch) is out", ProbeText.TidyStoredNames("Ube Halaya Smooth (250g pouch) is out"));
    }

    [Theory]
    [InlineData("10 sold in the last 30 days, against 30 the 30 days before", "10 sold in the last 30 days, down from 30 in the previous 30 days")]
    [InlineData("₱1,200 in completed sales this week, against ₱4,000 the week before", "₱1,200 in completed sales this week, down from ₱4,000 in the previous week")]
    [InlineData("That is 9% of gross sales, against 4% the 30 days before.", "That is 9% of gross sales, up from 4% in the previous 30 days.")]
    [InlineData("₱800 off ₱9,000 gross sales, up from 4% the week before", "₱800 off ₱9,000 gross sales, up from 4% in the previous week")]
    [InlineData("From ₱500 the 30 days before; most were damaged", "From ₱500 in the previous 30 days; most were damaged")]
    [InlineData("None the week before", "None in the previous week")]
    [InlineData("+12% vs the 30 days before", "+12% vs the previous 30 days")]
    [InlineData("Counted the same for the week before: 30.", "Counted the same for the previous week: 30.")]
    [InlineData("Added up the 30 days before: ₱4,000 from 12 sales.", "Added up the previous 30 days: ₱4,000 from 12 sales.")]
    [InlineData("10 sold in the last 30 days, down from 30 in the previous 30 days", "10 sold in the last 30 days, down from 30 in the previous 30 days")]
    public void Runs_stored_before_the_wording_changed_read_the_new_way(string stored, string expected)
    {
        Assert.Equal(expected, ProbeText.TidyStoredWording(stored));
    }

    [Theory]
    [InlineData(null, 30)]
    [InlineData("", 30)]
    [InlineData("10", 10)]
    [InlineData(" 5 ", 5)]
    [InlineData("0", 30)]
    [InlineData("-3", 30)]
    [InlineData("1001", 30)]
    [InlineData("ten", 30)]
    public void PROBE_MIN_ORDERS_accepts_only_1_to_1000(string? value, int expected)
    {
        Assert.Equal(expected, ProbeOptions.MinOrdersFrom(value));
    }

    [Fact]
    public async Task Without_model_keys_the_run_still_stores_its_cards()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        SeedEnoughSales(pos);
        pos.Db.Stocks.Add(new Stock { LocationId = Antipolo, VariationId = UbeJar, Quantity = 4, UpdatedAt = Now });
        pos.Db.SaveChanges();

        var summary = await Insights(pos, new FakeModel(_ => null)).RunScopeAsync(Branch(Antipolo), 7, Now);

        Assert.True(summary.EnoughData);
        Assert.False(summary.Worded);
        var run = pos.Db.ProbeInsightRuns.Single();
        Assert.Null(run.Model);
        Assert.Contains("\"nextStep\"", run.Insights);
    }

    [Fact]
    public async Task Rerunning_the_same_day_replaces_the_row()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        SeedEnoughSales(pos);
        var service = Insights(pos);

        await service.RunAsync(Now);
        await service.RunAsync(Now.AddHours(1));

        // Two periods × (all branches + 2 branches).
        Assert.Equal(6, pos.Db.ProbeInsightRuns.Count());
    }

    [Fact]
    public async Task Nothing_private_is_sent_to_the_model()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        SeedEnoughSales(pos);
        pos.Db.PosStaffUsers.Add(new PosStaffUser { Id = 1001, AuthUserId = "portal-ana", Username = "ana.cruz", DisplayName = "Ana Cruz" });
        // Senior/PWD sales: a rising discount share brings a Discounts card with their orders behind it.
        for (var i = 0; i < 5; i++)
            AddSale(pos, Antipolo, UbeJar, 1, InPeriod.AddMinutes(-i), number: $"POS-SECRET-{i}", seniorName: "Lola Remedios", seniorId: "SC-778899", seniorDiscount: 40m);
        AddSale(pos, Antipolo, UbeJar, 1, BeforePeriod, number: "POS-OLD-1");
        AddSale(pos, Antipolo, UbeJar, 1, Now.AddDays(-3), status: "Pending", method: "GCash", paymentStatus: "Pending", number: "POS-GCASH-REF-1");
        pos.Db.SaveChanges();
        var model = new FakeModel(_ => "{}");

        await Insights(pos, model).RunScopeAsync(Branch(Antipolo), 7, Now);

        var sent = Assert.Single(model.Prompts);
        Assert.Contains("Insight 1", sent);
        foreach (var secret in new[] { "Lola Remedios", "SC-778899", "Ana Cruz", "ana.cruz", "POS-SECRET", "POS-GCASH-REF", "ORD-" })
            Assert.DoesNotContain(secret, sent);
        Assert.Equal(sent, pos.Db.ProbeInsightRuns.Single().SentText);
    }

    // ── Per person ──

    [Fact]
    public async Task Dismiss_for_me_hides_a_card_only_for_that_person_until_it_gets_worse()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        SeedEnoughSales(pos);
        pos.Db.Stocks.Add(new Stock { LocationId = Antipolo, VariationId = UbeJar, Quantity = 10, UpdatedAt = Now });
        pos.Db.SaveChanges();
        var service = Insights(pos);
        await service.RunScopeAsync(Branch(Antipolo), 7, Now);
        var key = (await service.LatestAsync(Manager(), Branch(Antipolo), 7)).Run!.Insights.Single(i => i.Category == "stock").Key;

        var result = await service.DismissAsync(Manager(), Branch(Antipolo), 7, key, Now);

        Assert.True(result.Ok);
        Assert.DoesNotContain((await service.LatestAsync(Manager(), Branch(Antipolo), 7)).Run!.Insights, i => i.Key == key);
        Assert.Contains((await service.LatestAsync(Manager("mgr-2"), Branch(Antipolo), 7)).Run!.Insights, i => i.Key == key);

        // Fewer left the next morning: the same card with a bigger number comes back.
        pos.Db.Stocks.Single().Quantity = 2;
        pos.Db.SaveChanges();
        await service.RunScopeAsync(Branch(Antipolo), 7, Now.AddDays(1));
        Assert.Contains((await service.LatestAsync(Manager(), Branch(Antipolo), 7)).Run!.Insights, i => i.Key == key);
    }

    [Fact]
    public async Task Was_this_useful_keeps_one_answer_per_person_card_and_run()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        SeedEnoughSales(pos);
        pos.Db.Stocks.Add(new Stock { LocationId = Antipolo, VariationId = UbeJar, Quantity = 4, UpdatedAt = Now });
        pos.Db.SaveChanges();
        var service = Insights(pos);
        await service.RunScopeAsync(Branch(Antipolo), 7, Now);
        var key = (await service.LatestAsync(Manager(), Branch(Antipolo), 7)).Run!.Insights[0].Key;

        await service.AnswerAsync(Manager(), Branch(Antipolo), 7, key, true, Now);
        await service.AnswerAsync(Manager(), Branch(Antipolo), 7, key, false, Now);

        var answer = Assert.Single(pos.Db.ProbeInsightFeedback);
        Assert.False(answer.Helpful);
        Assert.False((await service.LatestAsync(Manager(), Branch(Antipolo), 7)).Answers[key]);
        Assert.False((await service.AnswerAsync(Manager(), Branch(Antipolo), 7, "stock:gone", true, Now)).Ok);
    }

    // ── Scope ──

    [Fact]
    public async Task A_manager_sees_only_their_branch()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        var service = Insights(pos);

        Assert.Equal(ProbeScopeOutcome.Allowed, (await service.ResolveScopeAsync(Manager(), null)).Outcome);
        Assert.Equal(Antipolo, (await service.ResolveScopeAsync(Manager(), null)).Scope!.LocationId);
        Assert.Equal(ProbeScopeOutcome.Forbidden, (await service.ResolveScopeAsync(Manager(), Cainta)).Outcome);
        Assert.Equal(ProbeScopeOutcome.Unassigned, (await service.ResolveScopeAsync(new ProbeViewer("m", "M", "Manager", []), null)).Outcome);
    }

    [Fact]
    public async Task A_general_manager_picks_any_branch_or_all()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        var service = Insights(pos);

        var all = (await service.ResolveScopeAsync(GeneralManager(), null)).Scope!;
        Assert.True(all.IsAll);
        Assert.Equal([Antipolo, Cainta], all.LocationIds.Order());
        Assert.Equal(Cainta, (await service.ResolveScopeAsync(GeneralManager(), Cainta)).Scope!.LocationId);
        Assert.Equal(ProbeScopeOutcome.Forbidden, (await service.ResolveScopeAsync(new ProbeViewer("c", "C", "Cashier", [Antipolo]), Antipolo)).Outcome);
    }

    [Fact]
    public async Task A_branch_run_uses_only_that_branchs_sales()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        SeedEnoughSales(pos);
        for (var i = 0; i < 5; i++) AddSale(pos, Cainta, UbeJar, 1, InPeriod);
        pos.Db.SaveChanges();
        var loader = new ProbeFactsLoader(pos.Db);

        Assert.Equal(30, (await loader.LoadAsync(Branch(Antipolo), 7, Now)).Orders);
        Assert.Equal(5, (await loader.LoadAsync(Branch(Cainta), 7, Now)).Orders);
        Assert.Equal(35, (await loader.LoadAsync(new ProbeScope(null, "All branches", [Antipolo, Cainta]), 7, Now)).Orders);
    }

    // ── Unusual activity ──

    private static ProbeUnusualActivityService Unusual(PosHarness pos, IProbeLanguageModel? model = null) => new(pos.Db, model ?? new FakeModel());

    private static void AddRefunds(PosHarness pos, int location, int count, string status = "Pending")
    {
        for (var i = 0; i < count; i++)
        {
            var order = AddSale(pos, location, UbeJar, 1, Now.AddDays(-2));
            pos.Db.RefundRequests.Add(new RefundRequest
            {
                OrderId = order, VariationId = UbeJar, LocationId = location, QuantityToReturn = 1, RefundAmount = 100m,
                Reason = "Spoiled", Status = status, RequestedBy = 7, CreatedAt = Now.AddDays(-1).AddMinutes(i), UpdatedAt = Now,
            });
        }
        pos.Db.SaveChanges();
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(2, false)]
    public async Task Three_returns_for_one_product_in_seven_days_is_unusual(int count, bool fires)
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        AddRefunds(pos, Antipolo, count);

        var cards = (await Unusual(pos).LoadAsync(Manager(), Branch(Antipolo), Now)).Cards;

        Assert.Equal(fires, cards.Any(c => c.Key == $"refunds:{Antipolo}:{UbeJar}"));
        if (fires)
        {
            var card = cards.Single();
            Assert.Equal(new Dictionary<string, int> { ["count"] = count, ["days"] = 7 }, card.Numbers);
            Assert.StartsWith("Return #", card.Links[0].Label);
        }
    }

    [Fact]
    public async Task Rejected_returns_and_other_branches_do_not_count()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        AddRefunds(pos, Antipolo, 3, status: "Rejected");
        AddRefunds(pos, Cainta, 3);

        Assert.Empty((await Unusual(pos).LoadAsync(Manager(), Branch(Antipolo), Now)).Cards);
    }

    [Fact]
    public async Task Voids_by_one_cashier_name_them_for_the_manager_but_not_for_the_model()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        pos.Db.PosStaffUsers.Add(new PosStaffUser { Id = 1001, AuthUserId = "portal-ana", Username = "ana", DisplayName = "Ana Cruz" });
        for (var i = 0; i < 3; i++)
        {
            var order = AddSale(pos, Antipolo, UbeJar, 1, Now.AddDays(-1), status: "Void Requested");
            pos.Db.StaffAlerts.Add(new StaffAlert
            {
                OccurrenceKey = $"order-history:{order}", Kind = StaffAlertKinds.VoidRequested, Module = "Order Management",
                LocationId = Antipolo, OrderId = order, RequesterPortalUserId = "portal-ana", CreatedAt = Now.AddHours(-i - 1),
            });
        }
        pos.Db.SaveChanges();
        var model = new FakeModel(_ => """{"why":"One cashier filed 3 void requests in 7 days.","whatToDo":"Review these voids with the cashier."}""");
        var service = Unusual(pos, model);

        var card = Assert.Single((await service.LoadAsync(Manager(), Branch(Antipolo), Now)).Cards, c => c.Key.StartsWith("voids:"));
        Assert.Contains("Ana Cruz", card.Headline);

        var (_, explanation) = await service.ExplainAsync(Manager(), Branch(Antipolo), card.Key, Now);
        Assert.Equal("One cashier filed 3 void requests in 7 days.", explanation!.Why);
        Assert.DoesNotContain("Ana", Assert.Single(model.Prompts));
    }

    [Fact]
    public async Task Only_the_top_five_show_after_dismissals()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        for (var v = 20; v < 27; v++)
        {
            pos.Db.ProductVariations.Add(new ProductVariation { VariationId = v, ProductId = 1, VariationName = $"Size {v}" });
            for (var i = 0; i < 3 + (v - 20); i++)
                pos.Db.StockAdjustments.Add(new StockAdjustment
                {
                    VariationId = v, LocationId = Antipolo, AdjustmentType = "StockLoss", Quantity = -1, Reason = "Spoiled",
                    LossReason = "Spoiled", Status = "Approved", CreatedAt = Now.AddDays(-1),
                });
        }
        pos.Db.SaveChanges();
        var service = Unusual(pos);

        var cards = (await service.LoadAsync(Manager(), Branch(Antipolo), Now)).Cards;
        Assert.Equal(5, cards.Count);
        Assert.Equal($"losses:{Antipolo}:26", cards[0].Key);

        await service.DismissAsync(Manager(), Branch(Antipolo), cards[0].Key, cards[0].Numbers, Now);
        var after = (await service.LoadAsync(Manager(), Branch(Antipolo), Now)).Cards;
        Assert.Equal(5, after.Count);
        Assert.DoesNotContain(after, c => c.Key == cards[0].Key);
        Assert.Contains(after, c => c.Key == $"losses:{Antipolo}:21");
    }

    [Fact]
    public async Task Dismissing_with_stale_numbers_is_refused_and_a_bigger_count_brings_it_back()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        AddRefunds(pos, Antipolo, 3);
        var service = Unusual(pos);
        var key = $"refunds:{Antipolo}:{UbeJar}";

        var stale = await service.DismissAsync(Manager(), Branch(Antipolo), key, new Dictionary<string, int> { ["count"] = 2, ["days"] = 7 }, Now);
        Assert.False(stale.Ok);

        Assert.True((await service.DismissAsync(Manager(), Branch(Antipolo), key, new Dictionary<string, int> { ["count"] = 3, ["days"] = 7 }, Now)).Ok);
        Assert.Empty((await service.LoadAsync(Manager(), Branch(Antipolo), Now)).Cards);
        Assert.Single((await service.LoadAsync(Manager("mgr-2"), Branch(Antipolo), Now)).Cards);

        AddRefunds(pos, Antipolo, 1);
        Assert.Single((await service.LoadAsync(Manager(), Branch(Antipolo), Now)).Cards);
    }

    [Fact]
    public async Task The_owner_never_causes_a_model_call_and_kept_text_is_reused()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        AddRefunds(pos, Antipolo, 3);
        var model = new FakeModel(_ => """{"why":"There are 3 returns for one product in 7 days.","whatToDo":"Check the stock quality."}""");
        var service = Unusual(pos, model);
        var key = $"refunds:{Antipolo}:{UbeJar}";

        var (_, none) = await service.ExplainAsync(Owner(), Branch(Antipolo), key, Now);
        Assert.Null(none);
        Assert.Empty(model.Prompts);

        await service.ExplainAsync(Manager(), Branch(Antipolo), key, Now);
        await service.ExplainAsync(Manager(), Branch(Antipolo), key, Now);
        Assert.Single(model.Prompts);

        var (_, kept) = await service.ExplainAsync(Owner(), Branch(Antipolo), key, Now);
        Assert.Equal("Check the stock quality.", kept!.WhatToDo);
        Assert.Equal("Check the stock quality.", (await service.LoadAsync(Owner(), Branch(Antipolo), Now)).Cards.Single().WhatToDo);
    }

    [Fact]
    public async Task An_explanation_quoting_a_new_number_is_dropped()
    {
        using var pos = new PosHarness();
        SeedCatalog(pos);
        AddRefunds(pos, Antipolo, 3);
        var model = new FakeModel(_ => """{"why":"Returns are up 400%.","whatToDo":"Check the stock quality."}""");

        var (_, explanation) = await Unusual(pos, model).ExplainAsync(Manager(), Branch(Antipolo), $"refunds:{Antipolo}:{UbeJar}", Now);

        Assert.Null(explanation!.Why);
        Assert.Equal("Check the stock quality.", explanation.WhatToDo);
    }

    // ── Access ──

    [Theory]
    [InlineData("Manager", true)]
    [InlineData("POS Manager", true)]
    [InlineData("General Manager", true)]
    [InlineData("Admin", true)]
    [InlineData("CEO", true)]
    [InlineData("Cashier", false)]
    [InlineData("Staff", false)]
    public void Probe_opens_by_role(string role, bool opens) => Assert.Equal(opens, ProbeAccess.MayOpen(role));

    [Fact]
    public void The_morning_run_needs_the_secret()
    {
        Assert.True(ProbeRunController.Authorised("Bearer s3cret", "s3cret"));
        Assert.False(ProbeRunController.Authorised("Bearer wrong", "s3cret"));
        Assert.False(ProbeRunController.Authorised(null, "s3cret"));
        Assert.False(ProbeRunController.Authorised("Bearer anything", null));
    }

    /// <summary>A Portal that grants the session only the given Modules, for a staff member with the given Role.</summary>
    private sealed class FakePortal(string role, params string[] granted) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            var module = body.GetProperty("module").GetString()!;
            if (!granted.Contains(module)) return new HttpResponseMessage(HttpStatusCode.Forbidden);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    active = true, user_id = "portal-1", system = "POS", module,
                    staff = new { name = "Mara Manager", username = "mara", email = "mara@example.test", role },
                }),
            };
        }
    }

    private static async Task<(bool Reached, int Status)> SendAsync(FakePortal portal, string path, bool cookie = true)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PORTAL_URL"] = "https://portal.test",
            ["PORTAL_SYSTEM_SECRET"] = "secret",
        }).Build();
        var reached = false;
        var middleware = new PortalSessionMiddleware(_ => { reached = true; return Task.CompletedTask; }, portal, configuration, NullLogger.For<PortalSessionMiddleware>());
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = path;
        if (cookie) context.Request.Headers.Cookie = "pos_session=handle-1";
        context.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(context);
        return (reached, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("Manager", "Sales Processing")]
    [InlineData("General Manager", "Location Management")]
    [InlineData("CEO", "Dashboard")]
    public async Task Any_granted_Module_proves_who_opens_Probe(string role, string module)
    {
        var (reached, _) = await SendAsync(new FakePortal(role, module), "/api-pos/probe/insights");

        Assert.True(reached);
    }

    [Fact]
    public async Task A_cashier_is_refused_Probe_whatever_the_Portal_granted()
    {
        var (reached, status) = await SendAsync(new FakePortal("Cashier", "Sales Processing", "Order Management"), "/api-pos/probe/insights");

        Assert.False(reached);
        Assert.Equal(403, status);
    }

    [Fact]
    public async Task The_morning_run_skips_the_session_check()
    {
        var (reached, _) = await SendAsync(new FakePortal("Cashier"), "/api-pos/probe/insights/run", cookie: false);

        Assert.True(reached);
    }
}
