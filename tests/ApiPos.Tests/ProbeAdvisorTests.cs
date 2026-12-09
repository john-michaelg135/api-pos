using System.Net;
using System.Text;
using System.Text.Json;
using Api.Controllers;
using Applications.Probe;
using Domains.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace ApiPos.Tests;

/// <summary>Issue #46: Copilot on the Probe page, Predictive restocking (AI forecast checked by code), the daily cap and the stream.</summary>
public class ProbeAdvisorTests
{
    // Noon in Manila on 5 Dec 2026.
    private static readonly DateTime Now = new(2026, 12, 5, 4, 0, 0, DateTimeKind.Utc);
    private const int Antipolo = 1;
    private const int Cainta = 2;
    private const int UbeJar = 11;
    private const int UbeTub = 12;

    private static ProbeScope Branch(int id = Antipolo) => new(id, id == Antipolo ? "Antipolo Store Branch" : "Cainta Store Branch", [id]);
    private static ProbeViewer Manager(params int[] branches) => new("mgr-1", "Mara Manager", "Manager", branches.Length == 0 ? [Antipolo] : branches);
    private static ProbeViewer GeneralManager() => new("gm-1", "Gina GM", "General Manager", []);

    private static ProbeRestockFact Fact(int variation = UbeJar, int available = 12, int open = 0, decimal pace = 4m, int location = Antipolo, string name = "Ube Jam (250g jar)") =>
        new(location, location == Antipolo ? "Antipolo Store Branch" : "Cainta Store Branch", variation, name,
            Enumerable.Repeat(4, ProbeRestockForecast.HistoryDays).ToArray(), available, open, pace);

    // ── The forecast checks ──

    [Fact]
    public void A_forecast_inside_the_range_is_kept_and_sets_the_request()
    {
        var fact = Fact(available: 12, pace: 4m); // plain pace: 40 over 10 days, so 20 to 80 is accepted
        var list = ProbeRestockForecast.Build([fact], [fact], [new(1, 60, "Sales rose each week.")], Branch(), withLinks: true);

        var item = Assert.Single(list.Items);
        Assert.Equal(ProbeRestockForecast.AiSource, item.Source);
        Assert.Equal(60, item.Predicted);
        Assert.Equal(48, item.Suggested);                 // 60 − 12 on hand
        Assert.Equal(2, item.DaysLeft);                   // 12 ÷ 6 a day
        Assert.Equal("high", item.Priority);
        Assert.Equal("Sales rose each week.", item.Reason);
        Assert.Equal("/stock-management?tab=levels&locationId=1&variationId=11&request=48", item.Href);
    }

    [Theory]
    [InlineData(19)]  // below half the plain pace
    [InlineData(81)]  // above twice the plain pace
    public void A_forecast_outside_the_range_falls_back_to_the_plain_pace(int units)
    {
        var fact = Fact(available: 12, pace: 4m);
        var list = ProbeRestockForecast.Build([fact], [fact], [new(1, units, "Odd.")], Branch(), withLinks: true);

        var item = Assert.Single(list.Items);
        Assert.Equal(ProbeRestockForecast.PaceSource, item.Source);
        Assert.Equal(40, item.Predicted);
        Assert.Equal(28, item.Suggested);
        Assert.Null(item.Reason);
    }

    [Fact]
    public void An_item_answered_twice_or_never_sent_uses_the_plain_pace()
    {
        var sent = Fact(UbeJar);
        var other = Fact(UbeTub, name: "Ube Tub (500g)");
        var list = ProbeRestockForecast.Build([sent, other], [sent], [new(1, 60, null), new(1, 50, null), new(2, 70, null)], Branch(), withLinks: true);

        Assert.All(list.Items, i => Assert.Equal(ProbeRestockForecast.PaceSource, i.Source));
    }

    [Fact]
    public void A_reason_that_quotes_a_number_not_in_the_facts_is_dropped_but_the_forecast_stays()
    {
        var fact = Fact(available: 12, pace: 4m);
        var list = ProbeRestockForecast.Build([fact], [fact], [new(1, 60, "Sales jump 75% on paydays; see https://x.test")], Branch(), withLinks: true);

        var item = Assert.Single(list.Items);
        Assert.Equal(ProbeRestockForecast.AiSource, item.Source);
        Assert.Null(item.Reason);
    }

    [Fact]
    public void Open_requests_are_subtracted_and_fully_covered_items_are_counted_not_listed()
    {
        var partly = Fact(UbeJar, available: 10, open: 10, pace: 4m);   // needs 40: 20 more
        var covered = Fact(UbeTub, available: 10, open: 40, pace: 4m, name: "Ube Tub (500g)");
        var list = ProbeRestockForecast.Build([partly, covered], [], [], Branch(), withLinks: true);

        var item = Assert.Single(list.Items);
        Assert.Equal(20, item.Suggested);
        Assert.Equal(1, list.Covered);
    }

    [Fact]
    public void Only_a_Manager_gets_the_request_link()
    {
        var fact = Fact();
        Assert.NotNull(ProbeRestockForecast.Build([fact], [], [], Branch(), withLinks: true).Items[0].Href);
        Assert.Null(ProbeRestockForecast.Build([fact], [], [], Branch(), withLinks: false).Items[0].Href);

        Assert.True(ProbeAdvisorService.MayRequestStock("Manager"));
        Assert.True(ProbeAdvisorService.MayRequestStock("POS Manager"));
        Assert.False(ProbeAdvisorService.MayRequestStock("General Manager"));
        Assert.False(ProbeAdvisorService.MayRequestStock("CEO"));
    }

    [Fact]
    public void The_request_is_capped_and_the_list_shows_five_most_urgent_first()
    {
        var facts = Enumerable.Range(0, 7).Select(i => Fact(100 + i, available: i, pace: 1m + i, name: $"Item {i}")).ToList();
        facts.Add(Fact(200, available: 0, pace: 5000m, name: "Huge"));
        var list = ProbeRestockForecast.Build(facts, [], [], Branch(), withLinks: true);

        Assert.Equal(5, list.Items.Count);
        Assert.Equal(3, list.More);
        Assert.Equal(ProbeRestockForecast.MaxRequest, list.Items.Single(i => i.Name == "Huge").Suggested);
        Assert.True(list.Items.Zip(list.Items.Skip(1)).All(p => p.First.DaysLeft <= p.Second.DaysLeft));
    }

    [Fact]
    public void All_branches_keeps_one_row_per_branch()
    {
        var list = ProbeRestockForecast.Build([Fact(location: Antipolo), Fact(location: Cainta)], [], [],
            new ProbeScope(null, "All branches", [Antipolo, Cainta]), withLinks: false);

        Assert.Equal(2, list.Items.Count);
        Assert.Equal([Antipolo, Cainta], list.Items.Select(i => i.LocationId).Order());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"items\": 3}")]
    [InlineData("{\"items\": [{\"n\": 1, \"next10Days\": 4.5}]}")]
    [InlineData("{\"items\": [{\"n\": \"1\", \"next10Days\": 4}]}")]
    public void Malformed_AI_answers_are_skipped(string json) =>
        Assert.Empty(ProbeRestockForecast.ParseForecast(json));

    // ── The facts from pos_db ──

    private static void Seed(PosHarness pos)
    {
        pos.Db.Locations.Add(new Location { LocationId = Antipolo, LocationName = "Antipolo Store Branch", CreatedAt = Now.AddYears(-1) });
        pos.Db.Locations.Add(new Location { LocationId = Cainta, LocationName = "Cainta Store Branch", CreatedAt = Now.AddYears(-1) });
        pos.Db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Jam", ProductCategory = "Spreads" });
        pos.Db.ProductVariations.Add(new ProductVariation { VariationId = UbeJar, ProductId = 1, VariationName = "Smooth 250g" });
        pos.Db.ProductVariations.Add(new ProductVariation { VariationId = UbeTub, ProductId = 1, VariationName = "Tidbits 500g" });
        pos.Db.Stocks.Add(new Stock { LocationId = Antipolo, VariationId = UbeJar, Quantity = 12, UpdatedAt = Now });
        pos.Db.Stocks.Add(new Stock { LocationId = Antipolo, VariationId = UbeTub, Quantity = 500, UpdatedAt = Now });
        pos.Db.Stocks.Add(new Stock { LocationId = Cainta, VariationId = UbeJar, Quantity = 1, UpdatedAt = Now });
        var id = 5000;
        // Four jars a day at Antipolo for the last 28 whole days; a voided sale that must not count.
        for (var day = 1; day <= 28; day++) AddSale(pos, ++id, Antipolo, UbeJar, 4, Now.AddDays(-day));
        AddSale(pos, ++id, Antipolo, UbeJar, 50, Now.AddDays(-2), "Voided");
        AddSale(pos, ++id, Cainta, UbeJar, 9, Now.AddDays(-3));
        // The Manager works at Antipolo only (GetCurrentUser reloads this, as in a real request).
        pos.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = "mgr-1", LocationId = Antipolo, IsPrimary = true });
        pos.Db.StockRequests.Add(new StockRequest { RequestId = "SR-1", LocationId = Antipolo, VariationId = UbeJar, Quantity = 10, Status = StockRequestStatuses.Submitted, RequestedAt = Now });
        pos.Db.StockRequests.Add(new StockRequest { RequestId = "SR-2", LocationId = Antipolo, VariationId = UbeJar, Quantity = 99, Status = StockRequestStatuses.Rejected, RequestedAt = Now });
        pos.Db.SaveChanges();
    }

    private static void AddSale(PosHarness pos, int id, int location, int variation, int quantity, DateTime at, string status = "Completed")
    {
        pos.Db.Orders.Add(new Order { OrderId = id, OrderNumber = $"ORD-{id}", LocationId = location, OrderStatus = status, PaymentMethod = "Cash", PaymentStatus = "Paid", TotalAmount = 100 * quantity, CreatedAt = at, UpdatedAt = at });
        pos.Db.OrderItems.Add(new OrderItem { OrderId = id, VariationId = variation, Quantity = quantity, UnitPrice = 100, Subtotal = 100 * quantity, CreatedAt = at });
    }

    private sealed class FakeModel(string? json) : IProbeLanguageModel
    {
        public string? Prompt { get; private set; }

        public Task<ProbeModelReply?> AskAsync(string system, string prompt, int maxOutputTokens, TimeSpan timeout, CancellationToken ct = default)
        {
            Prompt = prompt;
            return Task.FromResult(json is null ? null : new ProbeModelReply("fake-model", json));
        }
    }

    [Fact]
    public async Task The_facts_count_daily_sales_open_requests_and_only_the_branch_asked_for()
    {
        using var pos = new PosHarness();
        Seed(pos);

        var facts = await new ProbeRestockForecast(pos.Db, new FakeModel(null)).LoadFactsAsync(Branch(), Now);

        var jar = Assert.Single(facts); // the tub never sold; Cainta isn't in scope
        Assert.Equal(UbeJar, jar.VariationId);
        Assert.Equal(ProbeRestockForecast.HistoryDays, jar.Daily.Length);
        Assert.All(jar.Daily, units => Assert.Equal(4, units));
        Assert.Equal(4m, jar.Pace);
        Assert.Equal(10, jar.OpenRequested);  // the rejected request doesn't count
        Assert.Equal(12, jar.Available);
    }

    [Fact]
    public async Task The_AI_forecast_is_used_when_it_passes_and_nothing_private_is_sent()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var model = new FakeModel("{\"items\":[{\"n\":1,\"next10Days\":56,\"reason\":\"Steady at 4 a day.\"}]}");

        var list = await new ProbeRestockForecast(pos.Db, model).ForecastAsync(Branch(), withLinks: true, Now);

        var item = Assert.Single(list.Items);
        Assert.Equal(ProbeRestockForecast.AiSource, item.Source);
        Assert.Equal(34, item.Suggested); // 56 − 12 on hand − 10 requested
        Assert.Contains("daily [4,4,4", model.Prompt);
        Assert.DoesNotContain("ORD-", model.Prompt);
    }

    [Fact]
    public async Task Without_an_AI_answer_every_item_uses_the_plain_pace()
    {
        using var pos = new PosHarness();
        Seed(pos);

        var list = await new ProbeRestockForecast(pos.Db, new FakeModel(null)).ForecastAsync(Branch(), withLinks: true, Now);

        var item = Assert.Single(list.Items);
        Assert.Equal(ProbeRestockForecast.PaceSource, item.Source);
        Assert.Equal(18, item.Suggested); // 40 − 12 − 10
    }

    // ── Daily cap ──

    private static ProbeAdvisorService Advisor(PosHarness pos, IProbeLanguageModel? model = null)
    {
        var languageModel = model ?? new FakeModel(null);
        var insights = new ProbeInsightService(pos.Db, new ProbeFactsLoader(pos.Db), languageModel, pos.Audit, NullLogger.For<ProbeInsightService>());
        return new ProbeAdvisorService(pos.Db, insights, new Applications.Probe.Anomaly.ProbeAnomalyAlertService(pos.Db), new ProbeFactsLoader(pos.Db),
            new ProbeRestockForecast(pos.Db, languageModel), pos.Audit);
    }

    [Fact]
    public async Task Forty_questions_a_day_then_none_and_a_released_question_is_given_back()
    {
        using var pos = new PosHarness();
        var advisor = Advisor(pos);
        ProbeAdvisorReservation? last = null;
        for (var i = 0; i < ProbeAdvisorService.DailyCap; i++)
            last = await advisor.ReserveAsync(Manager(), Branch(), $"q{i}", null, Now);

        Assert.Equal(0, last!.Left);
        Assert.Null(await advisor.ReserveAsync(Manager(), Branch(), "one more", null, Now));

        await advisor.ReleaseAsync(last);
        Assert.Equal(1, await advisor.LeftTodayAsync("mgr-1", Now));
        Assert.Equal(ProbeAdvisorService.DailyCap, await advisor.LeftTodayAsync("mgr-1", Now.AddDays(1))); // a new Manila day
    }

    [Fact]
    public async Task An_answered_question_is_kept_and_audited()
    {
        using var pos = new PosHarness();
        pos.SignIn(PosHarness.Staff("mgr-1", "Mara Manager", "Manager", Antipolo));
        var advisor = Advisor(pos);
        var reservation = await advisor.ReserveAsync(Manager(), Branch(), "Best seller?", null, Now);

        await advisor.FinishAsync(Manager(), Branch(), reservation!, [new { name = "productSales" }], null, "Ube Jam.", "fake", Now);
        await advisor.ReleaseAsync(reservation!); // an answered question is never given back

        var row = Assert.Single(pos.Db.ProbeAdvisorMessages);
        Assert.Equal(ProbeAdvisorStatuses.Answered, row.Status);
        Assert.Equal("Ube Jam.", row.Answer);
        Assert.Contains("productSales", row.Tools);
    }

    [Fact]
    public void Questions_are_masked_before_they_are_cut()
    {
        var text = ProbeAdvisorService.MaskedTurnText("Call 0917 123 4567 or mara@shop.test " + new string('x', 3000));

        Assert.DoesNotContain("0917", text);
        Assert.DoesNotContain("mara@shop.test", text);
        Assert.Equal(ProbeAdvisorService.MaxMessageChars, text.Length);
    }

    [Fact]
    public async Task A_bad_look_up_returns_an_error_the_model_can_read()
    {
        using var pos = new PosHarness();
        var advisor = Advisor(pos);
        Task None(ProbeRestockList _) => Task.CompletedTask;

        Assert.Contains("error", await advisor.RunToolAsync(Manager(), Branch(), new("1", "periodFigures", "{\"days\": 400}"), None, Now));
        Assert.Contains("error", await advisor.RunToolAsync(Manager(), Branch(), new("2", "deleteEverything", "{}"), None, Now));
        Assert.Contains("error", await advisor.RunToolAsync(Manager(), Branch(), new("3", "productSales", "nope"), None, Now));
    }

    [Fact]
    public async Task The_restock_look_up_shows_the_cards()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var advisor = Advisor(pos);
        ProbeRestockList? shown = null;

        var json = await advisor.RunToolAsync(Manager(), Branch(), new("1", "restockForecast", "{}"), l => { shown = l; return Task.CompletedTask; }, Now);

        Assert.NotNull(shown);
        Assert.Single(shown!.Items);
        Assert.Contains("\"suggested\":18", json);
    }

    // ── The streaming model client ──

    private static string Sse(params object[] chunks) =>
        string.Concat(chunks.Select(c => $"data: {JsonSerializer.Serialize(c)}\n\n")) + "data: [DONE]\n\n";

    private static object TextChunk(string text) => new { choices = new[] { new { delta = new { content = text } } } };

    private static object CallChunk(string id, string name, string args) =>
        new { choices = new[] { new { delta = new { tool_calls = new[] { new { index = 0, id, function = new { name, arguments = args } } } } } } };

    private static ProbeOptions BothProviders() => new() { GroqApiKey = "g", GroqModel = "llama", GeminiApiKey = "m", GeminiModel = "gemini" };

    private static async Task<string> ReadAll(ProbeChatAnswer answer)
    {
        var text = new StringBuilder(answer.First);
        await foreach (var delta in answer.Rest) text.Append(delta);
        return text.ToString();
    }

    [Fact]
    public async Task A_provider_that_fails_before_text_falls_through_to_the_next()
    {
        var urls = new List<string>();
        var handler = new StubHandler((req, _) =>
        {
            urls.Add(req.RequestUri!.ToString());
            return Task.FromResult(req.RequestUri!.Host.Contains("groq")
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{\"error\":\"secret detail\"}") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Sse(TextChunk("Ube "), TextChunk("Jam."))) });
        });
        var logger = new ListLogger<ProbeChatModelClient>();
        var client = new ProbeChatModelClient(new StubHttpClientFactory(handler), BothProviders(), logger);

        var answer = await client.StartAsync(new ProbeChatRequest { System = "s", Turns = [new("user", "hi")] });

        Assert.Equal("gemini", answer!.Model);
        Assert.Equal("Ube Jam.", await ReadAll(answer));
        Assert.Equal(2, urls.Count);
        Assert.DoesNotContain(logger.Messages, m => m.Contains("secret detail"));
    }

    [Fact]
    public async Task A_look_up_runs_and_its_result_goes_back_to_the_model()
    {
        var round = 0;
        string? secondBody = null;
        var handler = new StubHandler(async (req, ct) =>
        {
            round++;
            if (round == 2) secondBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(round == 1
                    ? Sse(CallChunk("call-1", "restockForecast", "{\"productName\":"), CallChunk("", "", "\"Ube\"}"))
                    : Sse(TextChunk("Request the jar.")))
            };
        });
        var ran = new List<ProbeToolCall>();
        var client = new ProbeChatModelClient(new StubHttpClientFactory(handler), new ProbeOptions { GroqApiKey = "g", GroqModel = "llama" }, NullLogger.For<ProbeChatModelClient>());

        var answer = await client.StartAsync(new ProbeChatRequest
        {
            System = "s",
            Turns = [new("user", "restock?")],
            Tools = ProbeAdvisorService.Tools,
            RunTool = (call, _) => { ran.Add(call); return Task.FromResult("{\"items\":[]}"); },
        });

        Assert.Equal("Request the jar.", await ReadAll(answer!));
        var call = Assert.Single(ran);
        Assert.Equal("restockForecast", call.Name);
        Assert.Equal("{\"productName\":\"Ube\"}", call.Arguments);
        Assert.Contains("\"tool_call_id\":\"call-1\"", secondBody);
    }

    [Fact]
    public async Task A_thinking_model_gets_room_to_think_and_an_answer_that_runs_out_ends_as_cut_off()
    {
        string? body = null;
        var handler = new StubHandler(async (req, ct) =>
        {
            body = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Sse(TextChunk("Request 4 jars"), new { choices = new[] { new { delta = new { }, finish_reason = "length" } } })),
            };
        });
        var client = new ProbeChatModelClient(new StubHttpClientFactory(handler), new ProbeOptions { GroqApiKey = "g", GroqModel = "openai/gpt-oss-120b" }, NullLogger.For<ProbeChatModelClient>());

        var answer = await client.StartAsync(new ProbeChatRequest { System = "s", Turns = [new("user", "restock?")] });

        Assert.Contains("\"reasoning_effort\":\"low\"", body);
        Assert.Contains($"\"max_tokens\":{ProbeChatModelClient.MaxOutputTokens + ProbeModelClient.ThinkingAllowance}", body);
        Assert.Equal("Request 4 jars", answer!.First);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAll(answer));
    }

    [Fact]
    public async Task Only_gpt_oss_on_Groq_is_asked_to_think_briefly()
    {
        string? body = null;
        var handler = new StubHandler(async (req, ct) =>
        {
            body = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Sse(TextChunk("Hi."))) };
        });
        var client = new ProbeChatModelClient(new StubHttpClientFactory(handler), new ProbeOptions { GroqApiKey = "g", GroqModel = "qwen/qwen3.8-27b" }, NullLogger.For<ProbeChatModelClient>());

        Assert.Equal("Hi.", await ReadAll((await client.StartAsync(new ProbeChatRequest { System = "s", Turns = [new("user", "hi")] }))!));
        Assert.DoesNotContain("reasoning_effort", body);
    }

    [Fact]
    public async Task A_refused_model_is_logged_with_its_status_and_a_hint_but_never_the_body()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"error\":\"model secret-echo\"}") }));
        var logger = new ListLogger<ProbeChatModelClient>();
        var client = new ProbeChatModelClient(new StubHttpClientFactory(handler), new ProbeOptions { GroqApiKey = "g", GroqModel = "typo" }, logger);

        Assert.Null(await client.StartAsync(new ProbeChatRequest { System = "s", Turns = [new("user", "hi")] }));

        var line = Assert.Single(logger.Messages);
        Assert.Contains("HTTP 404", line);
        Assert.Contains("GROQ_MODEL", line);
        Assert.DoesNotContain("secret-echo", line);
    }

    [Fact]
    public async Task No_keys_means_not_configured_and_no_answer()
    {
        var client = new ProbeChatModelClient(new StubHttpClientFactory(StubHandler.Status(HttpStatusCode.OK)), new ProbeOptions(), NullLogger.For<ProbeChatModelClient>());

        Assert.False(client.Configured);
        Assert.Null(await client.StartAsync(new ProbeChatRequest { System = "s", Turns = [new("user", "hi")] }));
    }

    // ── The endpoint ──

    private sealed class FakeChat(Func<ProbeChatRequest, Task<ProbeChatAnswer?>>? start) : IProbeChatModel
    {
        public bool Configured => start is not null;
        public Task<ProbeChatAnswer?> StartAsync(ProbeChatRequest request, CancellationToken ct = default) => start!(request);
    }

    private static async IAsyncEnumerable<string> Pieces(params string[] pieces)
    {
        foreach (var p in pieces)
        {
            await Task.Yield();
            yield return p;
        }
    }

    private static async IAsyncEnumerable<string> Breaks()
    {
        await Task.Yield();
        yield return " and";
        throw new HttpRequestException("dropped");
    }

    private static ProbeAdvisorController Controller(PosHarness pos, IProbeChatModel chat, string role = "Manager", int[]? branches = null, bool header = true,
        IProbeGenerationCapacity? capacity = null)
    {
        pos.SignIn(PosHarness.Staff("mgr-1", "Mara Manager", role, branches ?? [Antipolo]));
        var http = (DefaultHttpContext)pos.Accessor.HttpContext!;
        http.Response.Body = new MemoryStream();
        if (header) http.Request.Headers[ProbeAdvisorController.AskHeader] = "1";
        var languageModel = new FakeModel(null);
        var insights = new ProbeInsightService(pos.Db, new ProbeFactsLoader(pos.Db), languageModel, pos.Audit, NullLogger.For<ProbeInsightService>());
        return new ProbeAdvisorController(insights, Advisor(pos), chat, NullLogger.For<ProbeAdvisorController>(),
            capacity ?? new ProbeGenerationCapacity(null, new ProbeCapacityOptions(), NullLogger.For<ProbeGenerationCapacity>()), new ProbeCapacityOptions())
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    private static List<JsonElement> Events(ProbeAdvisorController controller)
    {
        var body = (MemoryStream)controller.HttpContext.Response.Body;
        return Encoding.UTF8.GetString(body.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
    }

    private static ProbeAdvisorAskDto Ask(string text = "Best seller?", string? intent = null, int? locationId = null) =>
        new([new ProbeAdvisorTurnDto("user", text)], locationId, intent);

    [Fact]
    public async Task Without_the_header_the_request_is_refused()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var result = await Controller(pos, new FakeChat(null), header: false).Ask(Ask());

        Assert.Equal(403, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Theory]
    [InlineData("system", "hi", null)]
    [InlineData("user", "  ", null)]
    [InlineData("user", "hi", "delete")]
    public async Task A_bad_body_is_refused(string role, string text, string? intent)
    {
        using var pos = new PosHarness();
        Seed(pos);
        var result = await Controller(pos, new FakeChat(null)).Ask(new([new ProbeAdvisorTurnDto(role, text)], null, intent));

        Assert.Equal(400, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public async Task A_Manager_cannot_ask_about_another_branch()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var result = await Controller(pos, new FakeChat(null)).Ask(Ask(intent: "restock", locationId: Cainta));

        Assert.Equal(403, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public async Task Restocking_sends_the_cards_first_then_the_answer_and_logs_it()
    {
        using var pos = new PosHarness();
        Seed(pos);
        ProbeChatRequest? sent = null;
        var controller = Controller(pos, new FakeChat(r => { sent = r; return Task.FromResult<ProbeChatAnswer?>(new() { Model = "llama", First = "Request ", Rest = Pieces("the jar.") }); }));

        await controller.Ask(Ask("Predictive restocking", "restock"));

        var events = Events(controller);
        Assert.Equal(["restock", "text", "text", "done"], events.Select(e => e.GetProperty("type").GetString()));
        var card = events[0].GetProperty("items")[0];
        // The endpoint reads the clock while the sales are seeded around a fixed day, so the pace (and with it the
        // request) depends on today: check the rule, predicted − 12 on hand − 10 requested, not one number.
        Assert.Equal(card.GetProperty("predicted").GetInt32() - 12 - 10, card.GetProperty("suggested").GetInt32());
        Assert.StartsWith("/stock-management?", card.GetProperty("href").GetString());
        Assert.Equal(39, events[^1].GetProperty("left").GetInt32());
        Assert.Contains("Restock list", sent!.System);
        var row = Assert.Single(pos.Db.ProbeAdvisorMessages);
        Assert.Equal("Request the jar.", row.Answer);
        Assert.Equal("restock", row.Intent);
    }

    [Fact]
    public async Task A_General_Manager_sees_the_list_without_the_request_button()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var controller = Controller(pos, new FakeChat(_ => Task.FromResult<ProbeChatAnswer?>(new() { Model = "llama", First = "Ok.", Rest = Pieces() })), role: "General Manager", branches: []);

        await controller.Ask(Ask("Predictive restocking", "restock", Antipolo));

        var card = Events(controller)[0].GetProperty("items")[0];
        Assert.Equal(JsonValueKind.Null, card.GetProperty("href").ValueKind);
    }

    [Fact]
    public async Task With_no_model_restocking_still_shows_the_list_and_gives_the_question_back()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var controller = Controller(pos, new FakeChat(null));

        await controller.Ask(Ask("Predictive restocking", "restock"));

        var events = Events(controller);
        Assert.Equal(["restock", "text", "done"], events.Select(e => e.GetProperty("type").GetString()));
        Assert.Equal(ProbeAdvisorController.RestockFallback, events[1].GetProperty("delta").GetString());
        Assert.Empty(pos.Db.ProbeAdvisorMessages);
    }

    [Fact]
    public async Task With_no_model_a_typed_question_is_refused_without_using_one()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var result = await Controller(pos, new FakeChat(null)).Ask(Ask());

        Assert.Equal(503, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Empty(pos.Db.ProbeAdvisorMessages);
    }

    [Fact]
    public async Task An_answer_that_breaks_partway_is_cut_off_and_the_question_given_back()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var controller = Controller(pos, new FakeChat(_ => Task.FromResult<ProbeChatAnswer?>(new() { Model = "llama", First = "Sales", Rest = Breaks() })));

        await controller.Ask(Ask());

        Assert.Equal(["text", "text", "cutoff"], Events(controller).Select(e => e.GetProperty("type").GetString()));
        Assert.Empty(pos.Db.ProbeAdvisorMessages);
    }

    [Fact]
    public async Task The_forty_first_question_gets_429()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var advisor = Advisor(pos);
        for (var i = 0; i < ProbeAdvisorService.DailyCap; i++) await advisor.ReserveAsync(Manager(), Branch(), "q", null, DateTime.UtcNow);

        var result = await Controller(pos, new FakeChat(_ => Task.FromResult<ProbeChatAnswer?>(null))).Ask(Ask());

        Assert.Equal(429, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    // ── Scope (issue #55) ──

    private static string AnswerText(ProbeAdvisorController controller) =>
        string.Concat(Events(controller).Where(e => e.GetProperty("type").GetString() == "text").Select(e => e.GetProperty("delta").GetString()));

    [Theory]
    [InlineData("give me 10 lines of python code")]
    [InlineData("give me 20 lines of python code")]
    [InlineData("write Python to fetch the restock forecast")]
    public async Task Code_requests_get_the_same_redirect_every_time_without_the_model_or_the_cap(string text)
    {
        using var pos = new PosHarness();
        Seed(pos);
        var calls = 0;
        var chat = new FakeChat(_ => { calls++; return Task.FromResult<ProbeChatAnswer?>(new() { Model = "llama", First = "def f():", Rest = Pieces() }); });

        var answers = new List<string>();
        for (var run = 0; run < 3; run++)
        {
            var controller = Controller(pos, chat);
            await controller.Ask(Ask(text));
            Assert.Equal(["text", "done"], Events(controller).Select(e => e.GetProperty("type").GetString()));
            Assert.Equal(40, Events(controller)[^1].GetProperty("left").GetInt32());
            answers.Add(AnswerText(controller));
        }

        Assert.Equal(0, calls);
        Assert.Single(answers.Distinct());
        Assert.Contains("don't write code", answers[0]);
        Assert.DoesNotContain("`", answers[0]);
        Assert.Empty(pos.Db.ProbeAdvisorMessages);
    }

    [Fact]
    public async Task A_product_code_question_still_reaches_the_model()
    {
        using var pos = new PosHarness();
        Seed(pos);
        ProbeChatRequest? sent = null;
        var controller = Controller(pos, new FakeChat(r => { sent = r; return Task.FromResult<ProbeChatAnswer?>(new() { Model = "llama", First = "The jar.", Rest = Pieces() }); }));

        await controller.Ask(Ask("Which product code is running low?"));

        Assert.NotNull(sent);
        Assert.DoesNotContain(ProbeAdvisorScope.MixedNote, sent!.System);
        Assert.Equal("The jar.", AnswerText(controller));
    }

    [Fact]
    public async Task A_mixed_request_is_answered_for_the_branch_part_only()
    {
        using var pos = new PosHarness();
        Seed(pos);
        ProbeChatRequest? sent = null;
        var controller = Controller(pos, new FakeChat(r => { sent = r; return Task.FromResult<ProbeChatAnswer?>(new() { Model = "llama", First = "It was flagged.", Rest = Pieces() }); }));

        await controller.Ask(Ask("Explain this alert and give me SQL to find similar sales"));

        Assert.Contains(ProbeAdvisorScope.MixedNote, sent!.System);
        Assert.Contains("## Scope", sent.System);
        Assert.Single(pos.Db.ProbeAdvisorMessages);
    }

    [Fact]
    public async Task Code_in_a_model_answer_is_left_out_of_the_stream_and_the_log()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var controller = Controller(pos, new FakeChat(_ => Task.FromResult<ProbeChatAnswer?>(new() { Model = "llama", First = "Sure:\n``", Rest = Pieces("`python\nprint(1)\n```", "\nAsk about stock instead.") })));

        await controller.Ask(Ask("Best seller?"));

        var shown = AnswerText(controller);
        Assert.DoesNotContain("print(1)", shown);
        Assert.Equal("Sure:\n" + ProbeAdvisorScope.CodeLeftOut + "\nAsk about stock instead.", shown);
        Assert.Equal(shown, Assert.Single(pos.Db.ProbeAdvisorMessages).Answer);
    }

    // ── Generation capacity (issue #66) ──

    private static ProbeGenerationCapacity Capacity(int slots) =>
        new(null, new ProbeCapacityOptions { Capacity = slots, RetryAfterSeconds = 15 }, NullLogger.For<ProbeGenerationCapacity>());

    [Fact]
    public async Task At_capacity_Copilot_answers_busy_without_using_a_question()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var capacity = Capacity(1);
        await using var held = await capacity.TryAcquireAsync(ProbeGenerationPurposes.Insights, "morning-run");
        var calls = 0;
        var chat = new FakeChat(_ => { calls++; return Task.FromResult<ProbeChatAnswer?>(new() { Model = "llama", First = "Ok.", Rest = Pieces() }); });
        var controller = Controller(pos, chat, capacity: capacity);

        var result = Assert.IsType<ObjectResult>(await controller.Ask(Ask()));

        Assert.Equal(503, result.StatusCode);
        Assert.Equal("15", controller.Response.Headers.RetryAfter.ToString());
        var body = JsonSerializer.SerializeToElement(result.Value);
        Assert.Equal("busy", body.GetProperty("limit").GetString());
        Assert.Equal(15, body.GetProperty("retryAfterSeconds").GetInt32());
        Assert.Equal(0, calls);
        Assert.Equal(ProbeAdvisorService.DailyCap, await Advisor(pos).LeftTodayAsync("mgr-1", DateTime.UtcNow));
        Assert.Empty(pos.Db.ProbeAdvisorMessages);
    }

    [Fact]
    public async Task The_daily_cap_answer_is_told_apart_from_busy()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var advisor = Advisor(pos);
        for (var i = 0; i < ProbeAdvisorService.DailyCap; i++) await advisor.ReserveAsync(Manager(), Branch(), "q", null, DateTime.UtcNow);
        var capacity = Capacity(1);

        var result = Assert.IsType<ObjectResult>(await Controller(pos, new FakeChat(_ => Task.FromResult<ProbeChatAnswer?>(null)), capacity: capacity).Ask(Ask()));

        Assert.Equal(429, result.StatusCode);
        Assert.Equal("daily", JsonSerializer.SerializeToElement(result.Value).GetProperty("limit").GetString());
        await using var free = await capacity.TryAcquireAsync(ProbeGenerationPurposes.Advisor, "x");
        Assert.NotNull(free); // refused before generating: the slot was given back
    }

    public static TheoryData<string> Endings => new() { "answer", "model-error", "cut-off", "stopped" };

    [Theory]
    [MemberData(nameof(Endings))]
    public async Task The_slot_is_given_back_however_the_answer_ends(string ending)
    {
        using var pos = new PosHarness();
        Seed(pos);
        var capacity = Capacity(1);
        using var stop = new CancellationTokenSource();
        var chat = new FakeChat(_ => ending switch
        {
            "answer" => Task.FromResult<ProbeChatAnswer?>(new() { Model = "llama", First = "Ok.", Rest = Pieces(" Done.") }),
            "model-error" => throw new HttpRequestException("model down"),
            "cut-off" => Task.FromResult<ProbeChatAnswer?>(new() { Model = "llama", First = "Sure", Rest = Breaks() }),
            _ => Task.FromResult<ProbeChatAnswer?>(new() { Model = "llama", First = "Sure", Rest = Stopped(stop) }),
        });
        var controller = Controller(pos, chat, capacity: capacity);
        controller.HttpContext.RequestAborted = stop.Token;

        await controller.Ask(Ask());

        await using var again = await capacity.TryAcquireAsync(ProbeGenerationPurposes.Advisor, "next");
        Assert.NotNull(again);
    }

    private static async IAsyncEnumerable<string> Stopped(CancellationTokenSource stop)
    {
        await Task.Yield();
        yield return " and";
        stop.Cancel();
        stop.Token.ThrowIfCancellationRequested();
    }

    // ── Follow-ups about the restock list (issue #96) ──

    private static ProbeChatAnswer Reply(string first) => new() { Model = "llama", First = first, Rest = Pieces() };

    private static long? RestockRef(ProbeAdvisorController controller)
    {
        var done = Events(controller).Last(e => e.GetProperty("type").GetString() == "done");
        return done.TryGetProperty("restockRef", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetInt64() : null;
    }

    /// <summary>
    /// The restock pick, answered: its reference, as the drawer keeps it for the next question, and the first card.
    /// (The endpoint reads the clock, so the card's figures are read from the stream rather than assumed.)
    /// </summary>
    private static async Task<(long Ref, JsonElement Card)> PickRestock(PosHarness pos, string role = "Manager", int[]? branches = null, int? locationId = null)
    {
        var controller = Controller(pos, new FakeChat(_ => Task.FromResult<ProbeChatAnswer?>(Reply("Request the jar."))), role, branches);
        await controller.Ask(Ask("Predictive restocking", "restock", locationId));
        var card = Events(controller)[0].GetProperty("items")[0];
        return (RestockRef(controller) ?? throw new InvalidOperationException("no restockRef"), card);
    }

    private const string EarlierHead = "## Restock list shown earlier in this chat";

    private const string HowQuestion = "How did you calculate the predicted demand and the suggested request? How confident are you with the accuracy of your basis?";

    private static ProbeAdvisorAskDto FollowUp(string question, long? restockRef, int? locationId = null) =>
        new([new ProbeAdvisorTurnDto("user", "Predictive restocking"), new ProbeAdvisorTurnDto("assistant", "Request the jar."), new ProbeAdvisorTurnDto("user", question)],
            locationId, null, restockRef);

    [Fact]
    public void An_item_line_gives_every_input_and_step_behind_its_figures()
    {
        var fact = Fact(available: 12, open: 10, pace: 4m);
        var item = Assert.Single(ProbeRestockForecast.Build([fact], [fact], [new(1, 56, "Steady at 4 a day.")], Branch(), withLinks: true).Items);

        var line = ProbeAdvisorService.ItemLine(item, withBranch: false);

        Assert.Contains("on hand 12; already requested 10", line);
        Assert.Contains("112 units sold in the last 28 days; average pace 4 a day (over the last 14 days), so 40 over 10 days", line);
        Assert.Contains("Predicted sales, next 10 days: 56, from the AI forecast", line);
        Assert.Contains("accepted from 20 to 80", line);
        Assert.Contains("56 predicted − 12 on hand − 10 already requested = 34", line);
        Assert.Contains("12 ÷ (56 ÷ 10 a day), rounded down = 2; priority High", line);
    }

    [Fact]
    public void An_average_pace_item_says_why_the_AI_forecast_was_not_used()
    {
        var sent = Fact(UbeJar);
        var rejected = Fact(UbeTub, name: "Ube Tub (500g)");
        var notSent = Fact(13, name: "Ube Halaya (tub)");
        var list = ProbeRestockForecast.Build([sent, rejected, notSent], [sent, rejected], [new(2, 500, null)], Branch(), withLinks: true);

        string Line(int variation) => ProbeAdvisorService.ItemLine(list.Items.Single(i => i.VariationId == variation), false);
        Assert.Contains("gave no usable forecast", Line(UbeJar));
        Assert.Contains("outside the accepted range", Line(UbeTub));
        Assert.Contains("not among the 15 items", Line(13));
    }

    [Fact]
    public void The_method_names_the_actual_rules_and_has_no_accuracy_figure()
    {
        var method = ProbeAdvisorService.RestockMethod;

        Assert.Contains("units sold in the last 14 days ÷ 14", method);
        Assert.Contains("3 days for a request to arrive", method);
        Assert.Contains("predicted sales − on hand − already requested, at most 10,000", method);
        Assert.Contains("No accuracy measure is kept", method);
        Assert.Contains("not this forecast", method);
        Assert.DoesNotContain("%", method);
    }

    [Fact]
    public void Earlier_turns_keep_their_meaning_for_the_model()
    {
        var turns = ProbeAdvisorService.TrimTurns([new("user", "Predictive restocking"), new("assistant", ""), new("user", "Why the jar?")]);

        Assert.Equal(ProbeAdvisorService.RestockAsk, turns[0].Text);
        Assert.Equal(ProbeAdvisorService.CardsOnly, turns[1].Text);
        Assert.Equal("Why the jar?", turns[2].Text);
    }

    [Fact]
    public async Task A_follow_up_is_answered_from_the_list_that_was_shown_without_showing_the_cards_again()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var (reference, card) = await PickRestock(pos);
        int Shown(string name) => card.GetProperty(name).GetInt32();
        // The stock changes after the cards were shown: the explanation still follows the cards.
        pos.Db.Stocks.Single(s => s.LocationId == Antipolo && s.VariationId == UbeJar).Quantity = 5;
        pos.Db.SaveChanges();

        ProbeChatRequest? sent = null;
        var controller = Controller(pos, new FakeChat(r => { sent = r; return Task.FromResult<ProbeChatAnswer?>(Reply("The jar sells about 4 a day.")); }));
        await controller.Ask(FollowUp(HowQuestion, reference));

        var events = Events(controller);
        Assert.DoesNotContain(events, e => e.GetProperty("type").GetString() == "restock");
        Assert.Equal("The jar sells about 4 a day.", AnswerText(controller));
        Assert.Null(RestockRef(controller));
        Assert.Contains(EarlierHead, sent!.System);
        Assert.Equal(12, Shown("available"));
        Assert.Contains("on hand 12; already requested 10", sent.System); // as shown, not the 5 counted since
        Assert.Contains($"{Shown("predicted")} predicted − 12 on hand − 10 already requested = {Shown("suggested")}", sent.System);
        Assert.Contains("## How the restock list is worked out", sent.System);
        Assert.Contains("## Forecast accuracy", sent.System);
        Assert.Contains("## Restock follow-ups", sent.System);
        Assert.Equal(ProbeAdvisorService.RestockAsk, sent.Turns[0].Text);
        Assert.Equal(HowQuestion, sent.Turns[^1].Text);
    }

    [Fact]
    public async Task A_look_up_on_a_follow_up_labels_fresh_figures_and_shows_cards_only_when_asked()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var (reference, _) = await PickRestock(pos);
        pos.Db.Stocks.Single(s => s.LocationId == Antipolo && s.VariationId == UbeJar).Quantity = 5;
        pos.Db.SaveChanges();

        string? quiet = null;
        var explain = Controller(pos, new FakeChat(async r =>
        {
            quiet = await r.RunTool!(new ProbeToolCall("1", "restockForecast", "{}"), default);
            return Reply("Since the cards, the count fell.");
        }));
        await explain.Ask(FollowUp("Why is the jar urgent?", reference));

        Assert.DoesNotContain(Events(explain), e => e.GetProperty("type").GetString() == "restock");
        Assert.Equal("Since the cards, the count fell.", AnswerText(explain));
        using var result = JsonDocument.Parse(quiet!);
        Assert.Contains("on hand 12 → 5", result.RootElement.GetProperty("changesFromEarlierList")[0].GetString());
        Assert.Contains("worked out now", result.RootElement.GetProperty("note").GetString());

        var refresh = Controller(pos, new FakeChat(async r =>
        {
            await r.RunTool!(new ProbeToolCall("1", "restockForecast", "{\"showCards\":true}"), default);
            return Reply("Here is the list again.");
        }));
        await refresh.Ask(FollowUp("Show me the list again", reference));

        var events = Events(refresh);
        Assert.Equal(["restock", "text", "done"], events.Select(e => e.GetProperty("type").GetString()));
        Assert.Equal(5, events[0].GetProperty("items")[0].GetProperty("available").GetInt32());
        Assert.NotNull(RestockRef(refresh)); // the next follow-up refers to these cards
    }

    [Fact]
    public async Task Without_an_earlier_list_the_look_up_still_shows_its_cards()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var controller = Controller(pos, new FakeChat(async r =>
        {
            await r.RunTool!(new ProbeToolCall("1", "restockForecast", "{}"), default);
            return Reply("Request the jar.");
        }));

        await controller.Ask(Ask("What should I restock?"));

        Assert.Equal("restock", Events(controller)[0].GetProperty("type").GetString());
        Assert.NotNull(RestockRef(controller));
    }

    [Fact]
    public async Task Another_branch_or_person_never_reads_back_the_list()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var (reference, _) = await PickRestock(pos, "General Manager", [], Antipolo);

        ProbeChatRequest? sent = null;
        var other = Controller(pos, new FakeChat(r => { sent = r; return Task.FromResult<ProbeChatAnswer?>(Reply("Ok.")); }), "General Manager", []);
        await other.Ask(FollowUp(HowQuestion, reference, Cainta));
        Assert.DoesNotContain(EarlierHead, sent!.System);
        Assert.Contains("can't be read back now", sent.System);

        pos.Db.ProbeAdvisorMessages.Single(m => m.Id == reference).StaffId = "someone-else";
        pos.Db.SaveChanges();
        var same = Controller(pos, new FakeChat(r => { sent = r; return Task.FromResult<ProbeChatAnswer?>(Reply("Ok.")); }), "General Manager", []);
        await same.Ask(FollowUp(HowQuestion, reference, Antipolo));
        Assert.DoesNotContain(EarlierHead, sent.System);
        Assert.Contains("can't be read back now", sent.System);
    }

    [Fact]
    public void A_list_from_an_earlier_day_says_its_figures_may_have_changed()
    {
        var fact = Fact();
        var list = ProbeRestockForecast.Build([fact], [], [], Branch(), withLinks: true);
        var earlier = ProbeAdvisorService.ReadEarlier(1, Now.AddDays(-1), ProbeRestockForecast.ReviewJson(list), "Antipolo Store Branch")!;

        Assert.Contains("from an earlier day", ProbeAdvisorService.EarlierLines(earlier, false, Now));
        var today = ProbeAdvisorService.ReadEarlier(1, Now.AddHours(-1), ProbeRestockForecast.ReviewJson(list), "Antipolo Store Branch")!;
        Assert.DoesNotContain("from an earlier day", ProbeAdvisorService.EarlierLines(today, false, Now));
        Assert.Null(ProbeAdvisorService.ReadEarlier(1, Now, ProbeRestockForecast.ReviewJson(list, shown: false), "x"));
        Assert.Null(ProbeAdvisorService.ReadEarlier(1, Now, "[]", "x"));
    }

    [Fact]
    public async Task Cards_never_stand_in_for_an_empty_answer()
    {
        using var pos = new PosHarness();
        Seed(pos);
        var controller = Controller(pos, new FakeChat(async r =>
        {
            await r.RunTool!(new ProbeToolCall("1", "restockForecast", "{}"), default);
            return Reply("   ");
        }));

        await controller.Ask(Ask("What should I restock?"));

        Assert.Contains(ProbeAdvisorController.NoText, AnswerText(controller));
    }
}
