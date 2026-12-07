using System.Text.Json;
using Applications.Probe;
using Applications.Probe.Anomaly;
using Domains.Entities;
using Microsoft.EntityFrameworkCore;

namespace ApiPos.Tests;

/// <summary>
/// Issue #55: Copilot keeps to the branch (no code, no unrelated tasks), explains a flagged order from its stored
/// evidence in the viewer's scope, and reads the Model accuracy report the Probe page shows. Fixed fixtures only:
/// nothing here depends on how a live model words a reply.
/// </summary>
public class ProbeCopilotGroundingTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 4, 0, 0, DateTimeKind.Utc);
    private const int Antipolo = 1;
    private const int Cainta = 2;
    private const string Asked = "ORD-20261205-0004";
    private static readonly string FixtureDir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProbeAnomaly");

    private static ProbeScope Branch(int id = Antipolo) => new(id, id == Antipolo ? "Antipolo Store Branch" : "Cainta Store Branch", [id]);
    private static ProbeViewer Manager(int id = Antipolo) => new("mgr-1", "Mara Manager", "Manager", [id]);

    // ── Scope ──

    [Theory]
    [InlineData("give me 10 lines of python code")]
    [InlineData("give me 20 lines of python code")]
    [InlineData("write Python to fetch the restock forecast")]
    [InlineData("Write a SQL query that lists every sale over 5000")]
    [InlineData("gawan mo ako ng javascript")]
    [InlineData("write me a poem about ube halaya")]
    [InlineData("can you give me a bash script to restart the POS")]
    public void Code_and_unrelated_tasks_are_off_topic(string text) =>
        Assert.Equal(ProbeAskKind.OffTopic, ProbeAdvisorScope.Classify(text));

    [Theory]
    [InlineData("Which product code is running low?")]
    [InlineData("should we dismiss this anomaly alert ORD-20261205-0004?")]
    [InlineData("what do you think of the current accuracy model report here in probe?")]
    [InlineData("What does that precision mean?")]
    [InlineData("Best seller right now")]
    [InlineData("What formula does the restock list use?")]
    [InlineData("Ano ang pinakamabentang paninda?")]
    public void Branch_questions_stay_with_the_model(string text) =>
        Assert.Equal(ProbeAskKind.Branch, ProbeAdvisorScope.Classify(text));

    [Theory]
    [InlineData("Explain this alert and give me SQL to find similar sales")]
    [InlineData("Which items are running low? Also write a python script for it")]
    public void A_branch_question_with_code_is_mixed(string text) =>
        Assert.Equal(ProbeAskKind.Mixed, ProbeAdvisorScope.Classify(text));

    [Fact]
    public void The_redirect_offers_a_related_question_and_no_code()
    {
        var reply = ProbeAdvisorScope.Redirect("write Python to fetch the restock forecast", "Antipolo Store Branch");

        Assert.Contains("I can help you interpret Antipolo Store Branch's restock forecast. Which product would you like to check?", reply);
        Assert.Contains("don't write code", reply);
        Assert.DoesNotContain("`", reply);
        Assert.DoesNotContain("/api", reply);
        // The same every time: the reply is fixed text, not the model's.
        Assert.Equal(reply, ProbeAdvisorScope.Redirect("write Python to fetch the restock forecast", "Antipolo Store Branch"));
    }

    [Fact]
    public void Code_a_model_writes_anyway_is_left_out_as_it_streams()
    {
        var filter = new ProbeCodeFilter();
        var shown = string.Concat(filter.Push("Here:\n``"), filter.Push("`python\nprint(1)\n``"), filter.Push("`\nDone `x`"), filter.End());

        Assert.Equal("Here:\n" + ProbeAdvisorScope.CodeLeftOut + "\nDone `x`", shown);

        var open = new ProbeCodeFilter();
        Assert.Equal("A" + ProbeAdvisorScope.CodeLeftOut, open.Push("A```sql\nSELECT 1") + open.End());
    }

    [Fact]
    public void An_earlier_answer_is_sent_back_without_its_code()
    {
        var turns = ProbeAdvisorService.TrimTurns([new("user", "give me code"), new("assistant", "Sure:\n```python\nprint(1)\n```\nok"), new("user", "more")]);

        Assert.DoesNotContain("print(1)", turns[1].Text);
        Assert.Contains(ProbeAdvisorScope.CodeLeftOut, turns[1].Text);
    }

    [Fact]
    public void Masking_keeps_an_order_reference_but_not_a_phone_number()
    {
        var masked = ProbeText.Mask("should we dismiss ord-20261205-0004? call 0917 123 4567");

        Assert.Contains(Asked, masked);
        Assert.Contains("[number]", masked);
        Assert.DoesNotContain("4567", masked);
    }

    [Fact]
    public void A_follow_up_keeps_the_order_asked_about()
    {
        List<ProbeChatTurn> turns = [new("user", $"should we dismiss this anomaly alert {Asked}?"), new("assistant", "It was flagged for its amount."), new("user", "What should I verify before dismissing it?")];

        Assert.Equal([Asked], ProbeAdvisorService.OrderReferences(turns));
        Assert.Empty(ProbeAdvisorService.OrderReferences([new("user", "Best seller?")]));
    }

    // ── Flagged orders ──

    private static string Details(bool complete = true) => JsonSerializer.Serialize(new ProbeAnomalyDetails
    {
        Explanation = ["This store sale was far above what the branch usually rings up."],
        Findings = [new AnomalyFinding("amount-high", "High", "Total ₱12,500.00 is far above the usual ₱850.00 for store sales")],
        Figures = complete ? new AnomalyContext { TypicalAmount = 850, ZAmount = 6.2, BaselineOrders = 240, BaselineScope = "store sales at the branch" } : new AnomalyContext(),
        ModelScore = complete ? 0.71 : null,
    }, ProbeAnomalyDetails.Json);

    private static ProbeAnomalyAlert Alert(string id, string order, int location = Antipolo, string status = "New", int daysAgo = 1, string kind = "sale",
        string? details = null, string? artifact = null) => new()
    {
        AlertId = id,
        DedupKey = artifact is null ? $"{kind}:{id}:amount-high" : $"{kind}:{id}:model-outlier",
        Kind = kind,
        Risk = "High",
        Reason = "Total ₱12,500.00 is far above the usual ₱850.00 for store sales",
        OrderNumber = order,
        Amount = 12_500m,
        CashierName = "Carla Cashier",
        LocationId = location,
        LocationName = location == Antipolo ? "Antipolo Store Branch" : "Cainta Store Branch",
        OccurredAt = Now.AddDays(-daysAgo),
        DetectedAt = Now.AddDays(-daysAgo).AddMinutes(10),
        Status = status,
        StatusChangedAt = status == "New" ? null : Now.AddHours(-3),
        StatusChangedBy = status == "New" ? null : "rev-1",
        StatusChangedByName = status == "New" ? null : "Rita Reviewer",
        ModelArtifactId = artifact,
        Details = details ?? Details(),
    };

    private sealed class NoModel : IProbeLanguageModel
    {
        public Task<ProbeModelReply?> AskAsync(string system, string prompt, int maxOutputTokens, TimeSpan timeout, CancellationToken ct = default) =>
            Task.FromResult<ProbeModelReply?>(null);
    }

    private sealed class BrokenReport(Infrastructures.Persistence.PosDbContext db) : ProbeAnomalyAlertService(db)
    {
        public override Task<ProbeModelReport> ModelReportAsync(ProbeScope scope, ProbeIsolationForest? model, string? problem, CancellationToken ct = default) =>
            throw new InvalidOperationException("report unavailable");
    }

    private static ProbeAnomalyModelStore Store(bool withArtifact = true)
    {
        var dir = Path.Combine(Path.GetTempPath(), "probe-models-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        if (withArtifact) File.Copy(Path.Combine(FixtureDir, "iforest_fixture.json"), Path.Combine(dir, "iforest_fixture.json"));
        return new ProbeAnomalyModelStore(new ProbeAnomalyOptions { ModelDirectory = dir }, NullLogger.For<ProbeAnomalyModelStore>());
    }

    private static ProbeAdvisorService Advisor(PosHarness pos, ProbeAnomalyAlertService? alerts = null, ProbeAnomalyModelStore? models = null)
    {
        var model = new NoModel();
        var insights = new ProbeInsightService(pos.Db, new ProbeFactsLoader(pos.Db), model, pos.Audit, NullLogger.For<ProbeInsightService>());
        return new ProbeAdvisorService(pos.Db, insights, alerts ?? new ProbeAnomalyAlertService(pos.Db), new ProbeFactsLoader(pos.Db),
            new ProbeRestockForecast(pos.Db, model), pos.Audit, models);
    }

    private static Task<string> Snapshot(PosHarness pos, string question, int branch = Antipolo, ProbeAnomalyAlertService? alerts = null, ProbeAnomalyModelStore? models = null) =>
        Advisor(pos, alerts, models).SnapshotAsync(Manager(branch), Branch(branch), null, Now, ProbeAdvisorService.TrimTurns([new("user", question)]));

    private static PosHarness WithAlerts(params ProbeAnomalyAlert[] alerts)
    {
        var pos = new PosHarness();
        pos.Db.ProbeAnomalyAlerts.AddRange(alerts);
        pos.Db.SaveChanges();
        pos.Db.ChangeTracker.Clear();
        return pos;
    }

    [Fact]
    public async Task A_reviewed_order_outside_the_newest_list_is_explained_from_its_stored_evidence()
    {
        // Six newer alerts fill the snapshot's newest list; the one asked about is older and already reviewed.
        var newer = Enumerable.Range(1, 6).Select(i => Alert($"ALT-N{i}", $"ORD-20261206-000{i}", daysAgo: 0)).ToArray();
        using var pos = WithAlerts([.. newer, Alert("ALT-0004", Asked, status: "Reviewed", daysAgo: 2)]);

        var snapshot = await Snapshot(pos, "should we dismiss this anomaly alert ord-20261205-0004?");

        Assert.Contains("## Flagged orders asked about (read just now for Antipolo Store Branch)", snapshot);
        Assert.Contains($"{Asked}: 1 alert.", snapshot);
        Assert.Contains($"Alert on {Asked}: Sale, High risk, status Reviewed (since Dec 6, 2026)", snapshot);
        Assert.Contains("Amount on the alert: ₱12,500.00", snapshot);
        Assert.Contains("[High] Total ₱12,500.00 is far above the usual ₱850.00 for store sales.", snapshot);
        Assert.Contains("typical amount ₱850.00", snapshot);
        Assert.Contains("compared with 240 past sales (store sales at the branch)", snapshot);
        Assert.Contains("[Open the alert in Probe](/probe?alert=ALT-0004)", snapshot);
        Assert.DoesNotContain("Not recorded", snapshot);
        Assert.DoesNotContain("Carla Cashier", snapshot);
        Assert.DoesNotContain("Rita Reviewer", snapshot);
        // Reading never changes the review.
        Assert.Equal("Reviewed", pos.Db.ProbeAnomalyAlerts.AsNoTracking().Single(a => a.AlertId == "ALT-0004").Status);
    }

    [Fact]
    public async Task A_follow_up_without_the_reference_reads_the_same_order_again()
    {
        using var pos = WithAlerts(Alert("ALT-0004", Asked));
        List<ProbeChatTurn> turns = [new("user", $"should we dismiss {Asked}?"), new("assistant", "It was flagged for its amount."), new("user", "What should I verify before dismissing it?")];

        var snapshot = await Advisor(pos).SnapshotAsync(Manager(), Branch(), null, Now, ProbeAdvisorService.TrimTurns(turns));

        Assert.Contains($"Alert on {Asked}: Sale, High risk, status New (waiting for review)", snapshot);
    }

    [Fact]
    public async Task Several_alerts_on_one_order_are_each_named()
    {
        using var pos = WithAlerts(Alert("ALT-A", Asked), Alert("ALT-B", Asked, kind: "refund", daysAgo: 0));

        var snapshot = await Snapshot(pos, $"Explain {Asked}");

        Assert.Contains($"{Asked}: 2 alerts match this order.", snapshot);
        Assert.Contains("/probe?alert=ALT-A", snapshot);
        Assert.Contains("/probe?alert=ALT-B", snapshot);
    }

    [Fact]
    public async Task An_alert_with_incomplete_evidence_names_what_is_missing()
    {
        using var pos = WithAlerts(Alert("ALT-0004", Asked, details: Details(complete: false)), Alert("ALT-0005", "ORD-20261205-0005", details: "not json"));

        var thin = await Snapshot(pos, $"Explain {Asked}");
        Assert.Contains("[High] Total ₱12,500.00", thin);
        Assert.Contains("Not recorded: the typical amount or units it was compared with; how many past sales the comparison used.", thin);

        var unreadable = await Snapshot(pos, "Explain ORD-20261205-0005");
        Assert.Contains("Not recorded: the stored explanation;", unreadable);
    }

    [Fact]
    public async Task An_order_at_another_branch_reads_exactly_like_an_unknown_one()
    {
        using var pos = WithAlerts(Alert("ALT-C", "ORD-20261204-0009", location: Cainta));

        var other = await Snapshot(pos, "Explain ORD-20261204-0009");
        var unknown = await Snapshot(pos, "Explain ORD-20261204-0010");

        Assert.Contains("ORD-20261204-0009: no flagged order with this reference was found for Antipolo Store Branch.", other);
        Assert.Equal(other.Replace("0009", "XXXX"), unknown.Replace("0010", "XXXX"));
        Assert.DoesNotContain("Cainta", other);
        Assert.DoesNotContain("ALT-C", other);
    }

    [Fact]
    public async Task A_branch_switch_reads_the_order_in_the_new_branch_only()
    {
        using var pos = WithAlerts(Alert("ALT-0004", Asked, location: Antipolo));

        var cainta = await Snapshot(pos, $"should we dismiss {Asked}?", branch: Cainta);

        Assert.Contains($"{Asked}: no flagged order with this reference was found for Cainta Store Branch.", cainta);
        Assert.DoesNotContain("ALT-0004", cainta);
        Assert.DoesNotContain("₱12,500", cainta);
    }

    [Fact]
    public async Task The_look_up_finds_an_order_the_snapshot_did_not_name()
    {
        using var pos = WithAlerts(Alert("ALT-0004", Asked, status: "Dismissed"));
        var advisor = Advisor(pos);

        var result = await advisor.RunToolAsync(Manager(), Branch(), new ProbeToolCall("1", "flaggedOrder", $"{{\"orderNumber\":\"{Asked.ToLowerInvariant()}\"}}"), _ => Task.CompletedTask, Now);
        Assert.Contains("status Dismissed", JsonDocument.Parse(result).RootElement.GetProperty("order").GetString());

        var bad = await advisor.RunToolAsync(Manager(), Branch(), new ProbeToolCall("2", "flaggedOrder", "{\"orderNumber\":\"0004\"}"), _ => Task.CompletedTask, Now);
        Assert.Contains("error", bad);
    }

    // ── Model accuracy report ──

    private static ProbeModelReport Deployed(ProbeModelReviews? reviews = null, bool metrics = true, bool replayed = true) => new()
    {
        Deployed = true,
        ArtifactId = "iforest_fixture",
        TrainedAt = new DateTime(2026, 12, 4, 22, 59, 6, DateTimeKind.Utc),
        TrainedUntil = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
        TrainingDays = 180,
        Contamination = 0.01,
        Metrics = metrics ? new ProbeModelMetrics(0.8571428571428571, 0.017142857142857144, 0.03361344537815126, [[260, 1], [344, 6]], "proxy") : null,
        Reviews = reviews ?? new ProbeModelReviews(3, 30, 10),
        Scan = new ProbeModelScan { HistoryReplayed = replayed, ScannedWithArtifactId = "iforest_fixture" },
    };

    [Fact]
    public void The_report_matches_the_Probe_page_and_keeps_training_apart_from_reviews()
    {
        var text = ProbeAdvisorService.ModelReportLines(Deployed(), "Antipolo Store Branch");

        // The page's own figures: "Dec 5, 2026", "180 days to Dec 1, 2026", 85.7%, 1.7%, 0.034, 1.0%.
        Assert.Contains("A model is in use: trained Dec 5, 2026. Sales it learned from: 180 days of sales to Dec 1, 2026. Expected share flagged: 1.0%.", text);
        Assert.Contains("precision 85.7%", text);
        Assert.Contains("recall 1.7%", text);
        Assert.Contains("F1 score 0.034", text);
        Assert.Contains("6 true positives, 344 false negatives, 1 false positives, 260 true negatives", text);
        Assert.Contains("proxy labels", text);
        Assert.Contains("Its alerts at Antipolo Store Branch since it was put to use: 3 waiting for review, 30 reviewed, 10 dismissed.", text);
        Assert.Contains("not its accuracy on all sales", text);
        Assert.DoesNotContain("iforest", text);
        Assert.DoesNotContain("too few", text);
        Assert.DoesNotContain("still checking past sales", text);
    }

    [Fact]
    public void Each_condition_that_limits_the_report_is_named()
    {
        var none = ProbeAdvisorService.ModelReportLines(new ProbeModelReport { Deployed = false, Problem = "No model artifact is deployed; rules and statistics still run." }, "Antipolo Store Branch");
        Assert.Contains("No anomaly model is in use: No model artifact is deployed", none);
        Assert.DoesNotContain("precision", none);

        Assert.Contains("saved without accuracy figures", ProbeAdvisorService.ModelReportLines(Deployed(metrics: false), "Antipolo Store Branch"));
        Assert.Contains("The model has raised no alerts at Antipolo Store Branch yet.", ProbeAdvisorService.ModelReportLines(Deployed(new(0, 0, 0)), "Antipolo Store Branch"));
        Assert.Contains("No alert has been reviewed or dismissed yet", ProbeAdvisorService.ModelReportLines(Deployed(new(4, 0, 0)), "Antipolo Store Branch"));
        Assert.Contains("Only 5 alerts have been reviewed or dismissed: too few to judge the model by.", ProbeAdvisorService.ModelReportLines(Deployed(new(4, 3, 2)), "Antipolo Store Branch"));
        Assert.Contains("still checking past sales with this model", ProbeAdvisorService.ModelReportLines(Deployed(replayed: false), "Antipolo Store Branch"));
    }

    [Fact]
    public async Task The_snapshot_reads_the_deployed_model_with_this_branchs_review_counts()
    {
        using var pos = WithAlerts(
            Alert("ALT-M1", "ORD-20261201-0001", status: "Reviewed", artifact: "iforest_fixture"),
            Alert("ALT-M2", "ORD-20261201-0002", status: "Dismissed", artifact: "iforest_fixture"),
            Alert("ALT-M3", "ORD-20261201-0003", location: Cainta, status: "Reviewed", artifact: "iforest_fixture"),
            Alert("ALT-M4", "ORD-20261201-0004", location: Cainta, status: "Reviewed", artifact: "iforest_fixture"));
        var store = Store();

        var antipolo = await Snapshot(pos, "what do you think of the current accuracy model report here in probe?", models: store);
        var cainta = await Snapshot(pos, "What does that precision mean?", branch: Cainta, models: store);

        Assert.Contains("trained Dec 5, 2026", antipolo);
        Assert.Contains("precision 85.7%", antipolo);
        Assert.Contains("0 waiting for review, 1 reviewed, 1 dismissed.", antipolo);
        Assert.Contains("0 waiting for review, 2 reviewed, 0 dismissed.", cainta);
    }

    [Fact]
    public async Task No_model_and_a_failed_read_are_told_apart()
    {
        using var pos = new PosHarness();

        var none = await Snapshot(pos, "How accurate is the model?", models: Store(withArtifact: false));
        Assert.Contains("No anomaly model is in use", none);

        var failed = await Snapshot(pos, "How accurate is the model?", alerts: new BrokenReport(pos.Db), models: Store());
        Assert.Contains("The report could not be loaded just now.", failed);
        Assert.DoesNotContain("precision", failed);
    }
}
