using System.Globalization;
using System.Text.Json;
using Api.Controllers;
using Applications.Probe;
using Applications.Probe.Anomaly;
using Domains.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ApiPos.Tests;

/// <summary>
/// Probe anomaly alerts (issue #49). The fixtures in Fixtures/ProbeAnomaly were made once during the migration by
/// ml/probe_anomaly/reference: reproducible POS records, an artifact trained by the POS trainer, and what the
/// ms-pos-probe engine raised for those records with that artifact. These tests need neither ms-pos-probe nor Python.
/// </summary>
public class ProbeAnomalyTests
{
    private static readonly string FixtureDir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProbeAnomaly");
    private const int Antipolo = 1;
    private const int Cainta = 2;

    private static JsonElement Fixture(string name) => JsonDocument.Parse(File.ReadAllText(Path.Combine(FixtureDir, name))).RootElement;

    private static DateTime Utc(string value) => DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    private static int? Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>The scenario's records as POS rows.</summary>
    private static void Seed(PosHarness pos, JsonElement scenario)
    {
        foreach (var l in scenario.GetProperty("locations").EnumerateArray())
            pos.Db.Locations.Add(new Location { LocationId = l.GetProperty("id").GetInt32(), LocationName = l.GetProperty("name").GetString()!, CreatedAt = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        foreach (var s in scenario.GetProperty("staff").EnumerateArray())
        {
            var id = s.GetProperty("id").GetInt32();
            pos.Db.PosStaffUsers.Add(new PosStaffUser { Id = id, AuthUserId = $"auth-{id}", Username = $"user{id}", DisplayName = s.GetProperty("name").GetString() });
        }
        var products = new Dictionary<string, int>();
        foreach (var v in scenario.GetProperty("variations").EnumerateArray())
        {
            var product = v.GetProperty("product").GetString()!;
            if (!products.TryGetValue(product, out var productId))
            {
                products[product] = productId = products.Count + 1;
                pos.Db.Products.Add(new Product { ProductId = productId, ProductName = product, ProductCategory = "Spreads" });
            }
            pos.Db.ProductVariations.Add(new ProductVariation { VariationId = v.GetProperty("id").GetInt32(), ProductId = productId, VariationName = v.GetProperty("name").GetString()! });
        }
        foreach (var o in scenario.GetProperty("orders").EnumerateArray())
        {
            var id = o.GetProperty("id").GetInt32();
            var created = Utc(o.GetProperty("created_utc").GetString()!);
            pos.Db.Orders.Add(new Order
            {
                OrderId = id, OrderNumber = o.GetProperty("number").GetString()!, OrderType = o.GetProperty("type").GetString()!,
                OrderSource = o.GetProperty("source").GetString()!, LocationId = Int(o, "location_id"), SubmittedBy = Int(o, "submitted_by"),
                CreatedAt = created, UpdatedAt = Utc(o.GetProperty("updated_utc").GetString()!), TotalAmount = o.GetProperty("total").GetDecimal(),
                PaymentStatus = o.GetProperty("payment_status").GetString()!, OrderStatus = o.GetProperty("order_status").GetString()!,
                SeniorPwdId = Str(o, "senior_id"),
            });
            foreach (var i in o.GetProperty("items").EnumerateArray())
                pos.Db.OrderItems.Add(new OrderItem
                {
                    OrderId = id, VariationId = i.GetProperty("variation_id").GetInt32(), Quantity = i.GetProperty("qty").GetInt32(),
                    UnitPrice = i.GetProperty("unit_price").GetDecimal(), Subtotal = i.GetProperty("unit_price").GetDecimal() * i.GetProperty("qty").GetInt32(), CreatedAt = created,
                });
            foreach (var p in o.GetProperty("payments").EnumerateArray())
                pos.Db.Payments.Add(new Payment { OrderId = id, AmountPaid = p.GetProperty("amount").GetDecimal(), PaymentStatus = p.GetProperty("status").GetString()!, PaidAt = created });
            foreach (var h in o.GetProperty("history").EnumerateArray())
                pos.Db.OrderStatusHistories.Add(new OrderStatusHistory
                {
                    OrderId = id, OldStatus = "Pending", NewStatus = h.GetProperty("new_status").GetString()!, ChangedBy = Int(h, "changed_by"),
                    CreatedAt = Utc(h.GetProperty("created_utc").GetString()!),
                });
        }
        foreach (var r in scenario.GetProperty("refunds").EnumerateArray())
            pos.Db.RefundRequests.Add(new RefundRequest
            {
                RefundRequestId = r.GetProperty("id").GetInt32(), OrderId = r.GetProperty("order_id").GetInt32(), VariationId = r.GetProperty("variation_id").GetInt32(),
                LocationId = r.GetProperty("location_id").GetInt32(), QuantityToReturn = r.GetProperty("qty").GetInt32(), RefundAmount = r.GetProperty("amount").GetDecimal(),
                Reason = "Spoiled", Status = r.GetProperty("status").GetString()!, RequestedBy = r.GetProperty("requested_by").GetInt32(), ApprovedBy = Int(r, "approved_by"),
                CreatedAt = Utc(r.GetProperty("created_utc").GetString()!), UpdatedAt = Utc(r.GetProperty("updated_utc").GetString()!),
            });
        pos.Db.SaveChanges();
        pos.Db.ChangeTracker.Clear();
    }

    /// <summary>A model directory holding only the fixture artifact, as it would be deployed.</summary>
    private static ProbeAnomalyModelStore DeployedModel(bool withArtifact = true)
    {
        var dir = Path.Combine(Path.GetTempPath(), "probe-models-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        if (withArtifact) File.Copy(Path.Combine(FixtureDir, "iforest_fixture.json"), Path.Combine(dir, "iforest_fixture.json"));
        return new ProbeAnomalyModelStore(new ProbeAnomalyOptions { ModelDirectory = dir }, NullLogger.For<ProbeAnomalyModelStore>());
    }

    private static ProbeAnomalyScanner Scanner(PosHarness pos, ProbeAnomalyModelStore? models = null) =>
        new(pos.Db, models ?? DeployedModel(withArtifact: false), NullLogger.For<ProbeAnomalyScanner>());

    private static AnomalyOrder HeldOutOrder(PosHarness pos, int orderId)
    {
        var o = pos.Db.Orders.AsNoTracking().Include(x => x.OrderItems).ThenInclude(i => i.ProductVariation).Single(x => x.OrderId == orderId);
        return new AnomalyOrder
        {
            OrderId = o.OrderId, OrderNumber = o.OrderNumber, OrderType = o.OrderType, OrderSource = o.OrderSource, LocationId = o.LocationId,
            CashierId = o.SubmittedBy?.ToString(CultureInfo.InvariantCulture), CreatedUtc = o.CreatedAt, UpdatedUtc = o.UpdatedAt,
            Total = (double)o.TotalAmount, PaymentStatus = o.PaymentStatus, OrderStatus = o.OrderStatus, HasDiscount = !string.IsNullOrEmpty(o.SeniorPwdId),
            Items = o.OrderItems.Select(i => new AnomalyItem(i.ProductVariation.VariationName, i.Quantity)).ToList(),
        };
    }

    private static ProbeAnomalyDetails DetailsOf(ProbeAnomalyAlert alert) =>
        JsonSerializer.Deserialize<ProbeAnomalyDetails>(alert.Details, ProbeAnomalyDetails.Json)!;

    /// <summary>Every stored alert equals the one the source engine raised for the same records: kind, risk, branch, reason and figures.</summary>
    private static void AssertMatchesSource(List<ProbeAnomalyAlert> stored, JsonElement expected)
    {
        var want = expected.GetProperty("alerts").EnumerateArray().ToList();
        Assert.Equal(want.Select(a => a.GetProperty("dedup_key").GetString()).Order(StringComparer.Ordinal),
            stored.Select(a => a.DedupKey).Order(StringComparer.Ordinal));
        var byKey = stored.ToDictionary(a => a.DedupKey);
        foreach (var w in want)
        {
            var key = w.GetProperty("dedup_key").GetString()!;
            var got = byKey[key];
            Assert.Equal(w.GetProperty("kind").GetString(), got.Kind);
            Assert.Equal(w.GetProperty("risk").GetString(), got.Risk);
            Assert.Equal(w.GetProperty("reason").GetString(), got.Reason);
            Assert.Equal(Int(w, "location_id"), got.LocationId);
            Assert.Equal(Str(w, "location_name"), got.LocationName);
            Assert.Equal(w.GetProperty("order_number").GetString(), got.OrderNumber);
            Assert.Equal(Str(w, "segment"), got.Segment);
            Assert.Equal(Str(w, "cashier_name"), got.CashierName);
            Assert.Equal(Math.Round(w.GetProperty("amount").GetDecimal(), 2), got.Amount);
            Assert.True(Math.Abs(w.GetProperty("score").GetDouble() - got.Score) <= 1.0001e-4, $"{key}: score {got.Score}");

            var details = w.GetProperty("details");
            var mine = DetailsOf(got);
            Assert.Equal(details.GetProperty("explanation").EnumerateArray().Select(e => e.GetString()), mine.Explanation);
            Assert.Equal(details.GetProperty("codes").EnumerateArray().Select(e => e.GetString()), mine.Codes);
            if (details.GetProperty("typical_amount").ValueKind == JsonValueKind.Number)
            {
                Assert.Equal(details.GetProperty("typical_amount").GetDouble(), mine.Figures.TypicalAmount);
                Assert.Equal(details.GetProperty("typical_units").GetDouble(), mine.Figures.TypicalUnits);
                Assert.Equal(details.GetProperty("baseline_orders").GetInt32(), mine.Figures.BaselineOrders);
            }
        }
    }

    // ── Isolation Forest: trained, deployed and scored by POS ──

    [Fact]
    public void A_freshly_started_detector_loads_the_artifact_from_its_deployment_directory()
    {
        var model = DeployedModel().Current();

        Assert.NotNull(model);
        Assert.Equal("iforest_fixture", model.ArtifactId);
        Assert.Equal(["Online", "Store"], model.Channels.Keys.Order(StringComparer.Ordinal));
        Assert.All(model.Channels.Values, c => Assert.Equal(200, c.Trees.Count));
    }

    [Fact]
    public void Held_out_orders_score_as_the_source_engine_scored_them_with_their_own_channel_model()
    {
        using var pos = new PosHarness();
        Seed(pos, Fixture("model-scenario.json"));
        var expected = Fixture("model-expected.json");
        var tolerance = expected.GetProperty("tolerance").GetDouble();
        var model = DeployedModel().Current()!;

        var held = expected.GetProperty("held_out").EnumerateArray().ToList();
        Assert.Contains(held, h => h.GetProperty("risk").ValueKind == JsonValueKind.Null);   // an ordinary order
        Assert.Contains(held, h => h.GetProperty("risk").ValueKind == JsonValueKind.String); // a model-flagged order
        Assert.Equal(["Online", "Store"], held.Where(h => h.GetProperty("risk").ValueKind == JsonValueKind.String)
            .Select(h => h.GetProperty("segment").GetString()!).Distinct().Order(StringComparer.Ordinal));

        foreach (var h in held)
        {
            var label = h.GetProperty("label").GetString();
            var order = HeldOutOrder(pos, h.GetProperty("order_id").GetInt32());
            Assert.Equal(h.GetProperty("segment").GetString(), order.Segment);
            var features = order.Features();
            var want = h.GetProperty("features").EnumerateArray().Select(f => f.GetDouble()).ToArray();
            for (var i = 0; i < want.Length; i++) Assert.True(Math.Abs(want[i] - features[i]) <= 1e-12, $"{label}: feature {i}");

            var (score, risk) = model.Score(order);
            Assert.True(Math.Abs(h.GetProperty("score").GetDouble() - score) <= tolerance, $"{label}: {score} vs {h.GetProperty("score").GetDouble()}");
            Assert.Equal(Str(h, "risk"), risk);

            // The other channel's model scores the same order differently: picking the wrong model would fail above.
            var other = model.Channels[h.GetProperty("other_channel").GetString()!].Decision(features);
            Assert.True(Math.Abs(h.GetProperty("other_channel_score").GetDouble() - other) <= tolerance, $"{label}: other channel");
            Assert.True(Math.Abs(other - score) > 1e-6, $"{label}: both channels gave the same score");
        }
    }

    [Fact]
    public async Task A_history_replay_with_the_model_raises_what_the_source_engine_raised()
    {
        using var pos = new PosHarness();
        var scenario = Fixture("model-scenario.json");
        Seed(pos, scenario);
        var store = DeployedModel();

        await Scanner(pos, store).ScanHistoryAsync(Utc(scenario.GetProperty("until_utc").GetString()!), scenario.GetProperty("days").GetInt32(), store.Current());

        var stored = await pos.Db.ProbeAnomalyAlerts.AsNoTracking().ToListAsync();
        AssertMatchesSource(stored, Fixture("model-expected.json"));
        Assert.Equal(2, stored.Count(a => DetailsOf(a).Codes.Contains("model-outlier")));
    }

    /// <summary>The held-out walk-in order the model flags: its alert ID follows from its dedup key, so it can be named here.</summary>
    public const string FlaggedStoreAlertId = "ALT-1d11e1f68c4b";

    [Fact]
    public async Task The_scheduled_scan_persists_a_model_finding_that_a_manager_opens_in_Probe()
    {
        using var pos = new PosHarness();
        var scenario = Fixture("model-scenario.json");
        Seed(pos, scenario);
        var expected = Fixture("model-expected.json");
        var flagged = expected.GetProperty("held_out").EnumerateArray().Single(h => h.GetProperty("label").GetString() == "odd-store");
        // The scan picks up where training ended: the held-out orders are new to it.
        pos.Db.ProbeAnomalyScanStates.Add(new ProbeAnomalyScanState
        {
            Id = ProbeAnomalyScanner.StateId, Watermark = Utc(scenario.GetProperty("trained_until_utc").GetString()!),
            HistoryScannedAt = Utc(scenario.GetProperty("trained_until_utc").GetString()!), HistoryModelArtifactId = "iforest_fixture",
            HistoryEngineVersion = ProbeAnomalyEngine.EngineVersion,
        });
        pos.Db.SaveChanges();
        var store = DeployedModel();

        var results = await Scanner(pos, store).RunAsync(Utc(scenario.GetProperty("until_utc").GetString()!));

        Assert.Equal(["live"], results.Select(r => r.Mode));   // no history replay: the model has not changed
        Assert.Equal("iforest_fixture", results[0].ModelArtifactId);
        var alert = await pos.Db.ProbeAnomalyAlerts.AsNoTracking().SingleAsync(a => a.OrderId == flagged.GetProperty("order_id").GetInt32());
        Assert.Equal(FlaggedStoreAlertId, alert.AlertId);
        Assert.Equal(ProbeAnomalyScanner.AlertIdFor(alert.DedupKey), alert.AlertId);
        Assert.Contains("model-outlier", DetailsOf(alert).Codes);
        Assert.Equal("High", alert.Risk);

        // A Manager of the branch finds it in the panel and opens its stored explanation.
        var alerts = new ProbeAnomalyAlertService(pos.Db);
        var scope = new ProbeScope(Antipolo, "Antipolo Store Branch", [Antipolo]);
        var page = await alerts.ListAsync(scope, 1, 10, null);
        Assert.Contains(page.Alerts, a => a.AlertId == FlaggedStoreAlertId);
        var detail = await alerts.GetAsync(scope, FlaggedStoreAlertId);
        Assert.NotNull(detail);
        var finding = Assert.Single(detail.Findings, f => f.Code == "model-outlier");
        Assert.Equal("Unusual combination of amount, units, price per unit, discount and time for a walk-in store order", finding.Text);
        Assert.True(Math.Abs(flagged.GetProperty("score").GetDouble() - detail.ModelScore!.Value) <= 1e-4);
        Assert.Contains(detail.Explanation, p => p.Contains("Unusual combination", StringComparison.Ordinal));
        Assert.Equal($"/order-management?orderId={flagged.GetProperty("order_id").GetInt32()}", detail.Link!.Href);
    }

    [Fact]
    public async Task Without_an_artifact_the_same_scan_raises_no_model_finding_but_rules_still_fire()
    {
        using var pos = new PosHarness();
        var scenario = Fixture("model-scenario.json");
        Seed(pos, scenario);
        var expected = Fixture("model-expected.json");
        int Held(string label) => expected.GetProperty("held_out").EnumerateArray().Single(h => h.GetProperty("label").GetString() == label).GetProperty("order_id").GetInt32();
        // A known rule-triggering event: marked Paid with no payment recorded.
        var until = Utc(scenario.GetProperty("until_utc").GetString()!);
        pos.Db.Orders.Add(new Order
        {
            OrderId = 99001, OrderNumber = "ORD-UNPAID", OrderType = "Store", OrderSource = "POS", LocationId = Antipolo, SubmittedBy = 1001,
            CreatedAt = until.AddHours(-3), UpdatedAt = until.AddHours(-3), TotalAmount = 360m, PaymentStatus = "Paid", OrderStatus = "Completed",
        });
        pos.Db.OrderItems.Add(new OrderItem { OrderId = 99001, VariationId = 11, Quantity = 2, UnitPrice = 180m, Subtotal = 360m, CreatedAt = until.AddHours(-3) });
        pos.Db.ProbeAnomalyScanStates.Add(new ProbeAnomalyScanState { Id = ProbeAnomalyScanner.StateId, Watermark = Utc(scenario.GetProperty("trained_until_utc").GetString()!) });
        pos.Db.SaveChanges();
        var empty = DeployedModel(withArtifact: false);

        await Scanner(pos, empty).ScanIncrementalAsync(until, empty.Current());

        Assert.Null(empty.Current());
        var stored = await pos.Db.ProbeAnomalyAlerts.AsNoTracking().ToListAsync();
        Assert.DoesNotContain(stored, a => DetailsOf(a).Codes.Contains("model-outlier"));
        Assert.DoesNotContain(stored, a => a.OrderId == Held("odd-online"));             // only the model had flagged it
        var store = stored.Single(a => a.OrderId == Held("odd-store"));                  // the 2 am rule still fires
        Assert.Equal(["unusual-hour"], DetailsOf(store).Codes);
        var unpaid = stored.Single(a => a.OrderId == 99001);
        Assert.Equal("High", unpaid.Risk);
        Assert.Equal("Marked Paid, but recorded payments cover only ₱0.00 of the ₱360.00 total", unpaid.Reason);
        Assert.All(stored, a => Assert.Null(a.ModelArtifactId));
    }

    [Fact]
    public void A_corrupt_artifact_leaves_detection_running_without_a_model()
    {
        var store = DeployedModel(withArtifact: false);
        File.WriteAllText(Path.Combine(store.Directory, "iforest_20990101.json"), "{\"version\": 2, \"segments\": {}}");

        Assert.Null(store.Current());
        Assert.Contains("could not be loaded", store.Problem);
    }

    // ── Rules and statistics against the source engine ──

    [Fact]
    public async Task A_history_replay_raises_what_the_source_engine_raised_for_each_kind_of_alert()
    {
        using var pos = new PosHarness();
        var scenario = Fixture("rules-scenario.json");
        Seed(pos, scenario);

        await Scanner(pos).ScanHistoryAsync(Utc(scenario.GetProperty("until_utc").GetString()!), scenario.GetProperty("days").GetInt32(), null);

        var stored = await pos.Db.ProbeAnomalyAlerts.AsNoTracking().ToListAsync();
        AssertMatchesSource(stored, Fixture("rules-expected.json"));
        Assert.Superset(new HashSet<string> { "sale", "discount-share", "refund", "refund-burst", "void-burst", "void-rate" }, stored.Select(a => a.Kind).ToHashSet());
        Assert.Equal(["sale", "discount-share", "refund", "refund-burst", "void-burst", "void-rate"],
            new[] { "sale", "discount-share", "refund", "refund-burst", "void-burst", "void-rate" }.Where(k => stored.Any(a => a.Kind == k)));

        // A flagged sale, with the figures behind it.
        var big = stored.Single(a => a.Reason.StartsWith("₱7,200.00 is", StringComparison.Ordinal));
        Assert.Equal(("High", Antipolo), (big.Risk, big.LocationId));
        Assert.Equal(["amount-high", "units-high"], DetailsOf(big).Codes);
        Assert.Equal(180.0, DetailsOf(big).Figures.TypicalAmount);
        // Controls: ordinary sales raise nothing, and too little history falls back or stays silent.
        var ordinary = pos.Db.Orders.AsNoTracking().Where(o => o.OrderStatus == "Completed" && o.OrderType == "Store" && o.SubmittedBy == 1001).Select(o => o.OrderId).ToList();
        Assert.True(ordinary.Count(id => stored.Any(a => a.OrderId == id && a.Kind == "sale")) <= 2);
        var cainta = stored.Single(a => a.LocationId == Cainta);
        Assert.Contains("across all branches", cainta.Reason);
        var institutional = stored.Single(a => a.Segment == "Institutional");
        Assert.Equal(["institutional-under-minimum"], DetailsOf(institutional).Codes);
        Assert.Null(DetailsOf(institutional).Figures.TypicalAmount);
    }

    [Fact]
    public async Task A_page_past_the_last_answers_with_the_last_page_and_totals_follow_the_status_counts()
    {
        using var pos = new PosHarness();
        var scenario = Fixture("rules-scenario.json");
        Seed(pos, scenario);
        await Scanner(pos).ScanHistoryAsync(Utc(scenario.GetProperty("until_utc").GetString()!), scenario.GetProperty("days").GetInt32(), null);
        var everyBranch = new ProbeScope(null, "All branches", []);
        var alerts = new ProbeAnomalyAlertService(pos.Db);
        var stored = await pos.Db.ProbeAnomalyAlerts.CountAsync();
        Assert.True(stored > 2);

        // Issue #78: the last alert on the last page was reviewed, so the browser still asks for a page that is gone.
        var page = await alerts.ListAsync(everyBranch, stored + 5, 1, null);
        Assert.Equal((stored, stored, stored), (page.Page, page.TotalPages, page.Total));
        Assert.Single(page.Alerts);
        Assert.Equal(stored, page.StatusCounts.Values.Sum());

        var fresh = await alerts.ListAsync(everyBranch, 9, 10, "New");
        Assert.Equal(page.StatusCounts["New"], fresh.Total);
        Assert.Equal(fresh.TotalPages, fresh.Page);

        // Nothing under a status: page 1 of none, not page 0.
        var none = await alerts.ListAsync(everyBranch, 3, 10, "Dismissed");
        Assert.Equal((0, 0, 3), (none.Total, none.TotalPages, none.Page));
        Assert.Empty(none.Alerts);
    }

    [Fact]
    public async Task Replays_retries_and_overlapping_scans_keep_one_alert_with_its_review()
    {
        using var pos = new PosHarness();
        var scenario = Fixture("rules-scenario.json");
        Seed(pos, scenario);
        var until = Utc(scenario.GetProperty("until_utc").GetString()!);
        var days = scenario.GetProperty("days").GetInt32();

        await Scanner(pos).ScanHistoryAsync(until, days, null);
        var first = await pos.Db.ProbeAnomalyAlerts.AsNoTracking().OrderBy(a => a.AlertId).ToListAsync();
        var unpaid = first.Single(a => a.Reason.StartsWith("Marked Paid", StringComparison.Ordinal));
        var manager = new ProbeViewer("mgr-a", "Mara Manager", "Manager", [Antipolo]);
        var scope = new ProbeScope(Antipolo, "Antipolo Store Branch", [Antipolo]);
        await new ProbeAnomalyAlertService(pos.Db).SetStatusAsync(manager, scope, unpaid.AlertId, "Reviewed", until);
        pos.Db.ChangeTracker.Clear();

        // The same window again, then an incremental scan that overlaps it.
        await Scanner(pos).ScanHistoryAsync(until, days, null);
        pos.Db.ChangeTracker.Clear();
        var state = await pos.Db.ProbeAnomalyScanStates.SingleAsync();
        state.Watermark = until.AddDays(-10);
        await pos.Db.SaveChangesAsync();
        pos.Db.ChangeTracker.Clear();
        await Scanner(pos).ScanIncrementalAsync(until, null);
        pos.Db.ChangeTracker.Clear();

        var after = await pos.Db.ProbeAnomalyAlerts.AsNoTracking().ToListAsync();
        var same = Assert.Single(after, a => a.OrderId == unpaid.OrderId);
        Assert.Equal(unpaid.AlertId, same.AlertId);
        Assert.Equal("Reviewed", same.Status);
        Assert.Equal("Mara Manager", same.StatusChangedByName);
        Assert.All(first, a => Assert.Contains(after, b => b.AlertId == a.AlertId && b.DedupKey == a.DedupKey));
        Assert.Equal(after.Count, after.Select(a => a.DedupKey).Distinct().Count());

        // A later qualifying event is picked up by the next scan, after the watermark.
        pos.Db.Orders.Add(new Order
        {
            OrderId = 99002, OrderNumber = "ORD-LATER", OrderType = "Store", OrderSource = "POS", LocationId = Antipolo, SubmittedBy = 1001,
            CreatedAt = until.AddMinutes(20), UpdatedAt = until.AddMinutes(20), TotalAmount = 180m, PaymentStatus = "Paid", OrderStatus = "Completed",
        });
        pos.Db.OrderItems.Add(new OrderItem { OrderId = 99002, VariationId = 11, Quantity = 1, UnitPrice = 180m, Subtotal = 180m, CreatedAt = until.AddMinutes(20) });
        await pos.Db.SaveChangesAsync();
        pos.Db.ChangeTracker.Clear();
        await Scanner(pos).ScanIncrementalAsync(until.AddMinutes(30), null);

        Assert.Single(await pos.Db.ProbeAnomalyAlerts.AsNoTracking().Where(a => a.OrderId == 99002).ToListAsync());
        Assert.Equal(until.AddMinutes(30), (await pos.Db.ProbeAnomalyScanStates.AsNoTracking().SingleAsync()).Watermark);
    }

    /// <summary>A database whose next save fails once, as a dropped connection would.</summary>
    private sealed class FlakyDb(DbContextOptions<Infrastructures.Persistence.PosDbContext> options) : Infrastructures.Persistence.PosDbContext(options)
    {
        public bool FailNextSave { get; set; }

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (!FailNextSave) return base.SaveChangesAsync(cancellationToken);
            FailNextSave = false;
            throw new DbUpdateException("connection lost");
        }
    }

    [Fact]
    public async Task A_failed_scan_saves_nothing_and_keeps_the_watermark_so_the_next_tick_retries()
    {
        var options = new DbContextOptionsBuilder<Infrastructures.Persistence.PosDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db = new FlakyDb(options);
        var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        db.Locations.Add(new Location { LocationId = Antipolo, LocationName = "Antipolo Store Branch" });
        db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Jam", ProductCategory = "Spreads" });
        db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "UJM-SM-250|Jar|250g" });
        db.Orders.Add(new Order
        {
            OrderId = 1, OrderNumber = "ORD-UNPAID", OrderType = "Store", OrderSource = "POS", LocationId = Antipolo, SubmittedBy = 1001,
            CreatedAt = start.AddMinutes(5), UpdatedAt = start.AddMinutes(5), TotalAmount = 180m, PaymentStatus = "Paid", OrderStatus = "Completed",
        });
        db.OrderItems.Add(new OrderItem { OrderId = 1, VariationId = 11, Quantity = 1, UnitPrice = 180m, Subtotal = 180m, CreatedAt = start });
        db.ProbeAnomalyScanStates.Add(new ProbeAnomalyScanState
        {
            Id = ProbeAnomalyScanner.StateId, Watermark = start, HistoryScannedAt = start, HistoryEngineVersion = ProbeAnomalyEngine.EngineVersion,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var scanner = new ProbeAnomalyScanner(db, DeployedModel(withArtifact: false), NullLogger.For<ProbeAnomalyScanner>());

        db.FailNextSave = true;
        await Assert.ThrowsAsync<DbUpdateException>(() => scanner.RunAsync(start.AddMinutes(10)));
        db.ChangeTracker.Clear();
        var failed = await db.ProbeAnomalyScanStates.AsNoTracking().SingleAsync();
        Assert.Equal(start, failed.Watermark);
        Assert.Equal(1, failed.ConsecutiveFailures);
        Assert.Contains("connection lost", failed.LastError);
        Assert.Empty(db.ProbeAnomalyAlerts);

        await scanner.RunAsync(start.AddMinutes(20));
        db.ChangeTracker.Clear();
        var retried = await db.ProbeAnomalyScanStates.AsNoTracking().SingleAsync();
        Assert.Equal(start.AddMinutes(20), retried.Watermark);
        Assert.Equal(0, retried.ConsecutiveFailures);
        Assert.Single(db.ProbeAnomalyAlerts, a => a.OrderNumber == "ORD-UNPAID");
    }

    // ── Access: the Probe scope on every read and change ──

    private static async Task<PosHarness> AlertsInTwoBranchesAsync()
    {
        var pos = new PosHarness();
        var scenario = Fixture("rules-scenario.json");
        Seed(pos, scenario);
        await Scanner(pos).ScanHistoryAsync(Utc(scenario.GetProperty("until_utc").GetString()!), scenario.GetProperty("days").GetInt32(), null);
        pos.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = "mgr-a", LocationId = Antipolo, IsPrimary = true });
        pos.Db.SaveChanges();
        pos.Db.ChangeTracker.Clear();
        return pos;
    }

    private sealed class NoModel : IProbeLanguageModel
    {
        public Task<ProbeModelReply?> AskAsync(string system, string prompt, int maxOutputTokens, TimeSpan timeout, CancellationToken ct = default) =>
            Task.FromResult<ProbeModelReply?>(null);
    }

    private static ProbeController Controller(PosHarness pos, string id, string role, params int[] branches)
    {
        pos.SignIn(PosHarness.Staff(id, id == "mgr-a" ? "Mara Manager" : $"Staff {id}", role, branches));
        var insights = new ProbeInsightService(pos.Db, new ProbeFactsLoader(pos.Db), new NoModel(), pos.Audit, NullLogger.For<ProbeInsightService>());
        var http = pos.Accessor.HttpContext!;
        http.Request.Headers["x-pos-probe-alert"] = "1";
        return new ProbeController(insights, new ProbeAnomalyAlertService(pos.Db), pos.Db) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    private static T Value<T>(IActionResult result) => (T)Assert.IsType<OkObjectResult>(result).Value!;

    private static (int Status, string Body) Refusal(IActionResult result)
    {
        var o = Assert.IsAssignableFrom<ObjectResult>(result);
        return (o.StatusCode ?? 200, JsonSerializer.Serialize(o.Value));
    }

    [Fact]
    public async Task A_branch_manager_lists_explains_and_reviews_only_their_branchs_alerts()
    {
        using var pos = await AlertsInTwoBranchesAsync();
        var cainta = pos.Db.ProbeAnomalyAlerts.AsNoTracking().Single(a => a.LocationId == Cainta);
        var antipolo = pos.Db.ProbeAnomalyAlerts.AsNoTracking().First(a => a.LocationId == Antipolo);
        var controller = Controller(pos, "mgr-a", "Manager", Antipolo);

        var page = Value<ProbeAnomalyAlertPage>(await controller.GetAnomalyAlerts(pageSize: 50));
        Assert.NotEmpty(page.Alerts);
        Assert.All(page.Alerts, a => Assert.Equal(Antipolo, a.LocationId));
        Assert.Equal(StatusCodes.Status403Forbidden, Refusal(await controller.GetAnomalyAlerts(locationId: Cainta)).Status);

        Assert.NotNull(Value<ProbeAnomalyAlertDetailDto>(await controller.GetAnomalyAlert(antipolo.AlertId)));
        var unknown = Refusal(await controller.GetAnomalyAlert("ALT-000000000000"));
        var hidden = Refusal(await controller.GetAnomalyAlert(cainta.AlertId));
        Assert.Equal(StatusCodes.Status404NotFound, unknown.Status);
        Assert.Equal(unknown, hidden);

        var dto = new ProbeAlertStatusDto(null, "Dismissed");
        Assert.Equal(unknown, Refusal(await controller.SetAnomalyAlertStatus("ALT-000000000000", dto)));
        Assert.Equal(unknown, Refusal(await controller.SetAnomalyAlertStatus(cainta.AlertId, dto)));
        Assert.Equal("New", pos.Db.ProbeAnomalyAlerts.AsNoTracking().Single(a => a.AlertId == cainta.AlertId).Status);
        Assert.Equal("Dismissed", Value<ProbeAnomalyAlertDto>(await controller.SetAnomalyAlertStatus(antipolo.AlertId, dto)).Status);
        Assert.Equal(StatusCodes.Status400BadRequest, Refusal(await controller.SetAnomalyAlertStatus(antipolo.AlertId, new ProbeAlertStatusDto(null, "Deleted"))).Status);
    }

    [Theory]
    [InlineData("General Manager")]
    [InlineData("CEO")]
    public async Task General_managers_and_the_owner_see_every_branch_or_pick_one(string role)
    {
        using var pos = await AlertsInTwoBranchesAsync();
        var total = pos.Db.ProbeAnomalyAlerts.Count();
        var controller = Controller(pos, "gm-1", role);

        var all = Value<ProbeAnomalyAlertPage>(await controller.GetAnomalyAlerts(pageSize: 50));
        Assert.Equal(total, all.Total);
        Assert.Contains(all.Alerts, a => a.LocationId == Cainta);
        var cainta = Value<ProbeAnomalyAlertPage>(await controller.GetAnomalyAlerts(locationId: Cainta, pageSize: 50));
        Assert.All(cainta.Alerts, a => Assert.Equal(Cainta, a.LocationId));
        // Picking a branch narrows direct requests too.
        var antipolo = pos.Db.ProbeAnomalyAlerts.AsNoTracking().First(a => a.LocationId == Antipolo);
        Assert.Equal(StatusCodes.Status404NotFound, Refusal(await controller.GetAnomalyAlert(antipolo.AlertId, Cainta)).Status);
        Assert.NotNull(Value<ProbeAnomalyAlertDetailDto>(await controller.GetAnomalyAlert(antipolo.AlertId)));
    }

    [Fact]
    public async Task A_review_decision_is_shared_and_listed_newest_first_with_pages()
    {
        using var pos = await AlertsInTwoBranchesAsync();
        var controller = Controller(pos, "mgr-a", "Manager", Antipolo);
        var firstPage = Value<ProbeAnomalyAlertPage>(await controller.GetAnomalyAlerts(page: 1, pageSize: 3));
        var secondPage = Value<ProbeAnomalyAlertPage>(await controller.GetAnomalyAlerts(page: 2, pageSize: 3));
        var listed = firstPage.Alerts.Concat(secondPage.Alerts).ToList();
        Assert.Equal(listed.OrderByDescending(a => a.OccurredAt).Select(a => a.AlertId), listed.Select(a => a.AlertId));
        Assert.Empty(firstPage.Alerts.Select(a => a.AlertId).Intersect(secondPage.Alerts.Select(a => a.AlertId)));

        var target = firstPage.Alerts[0].AlertId;
        await controller.SetAnomalyAlertStatus(target, new ProbeAlertStatusDto(Antipolo, "Reviewed"));

        // Another authorised session sees the same decision, and reviewed alerts stay in the history.
        var gm = Controller(pos, "gm-1", "General Manager");
        var detail = Value<ProbeAnomalyAlertDetailDto>(await gm.GetAnomalyAlert(target));
        Assert.Equal("Reviewed", detail.Alert.Status);
        Assert.Equal("Mara Manager", detail.Alert.StatusChangedByName);
        var reviewed = Value<ProbeAnomalyAlertPage>(await gm.GetAnomalyAlerts(status: "Reviewed"));
        Assert.Equal(target, Assert.Single(reviewed.Alerts).AlertId);
        Assert.Equal(1, reviewed.StatusCounts["Reviewed"]);
    }

    [Fact]
    public async Task The_model_report_shows_the_deployed_models_training_accuracy_and_how_its_alerts_were_reviewed()
    {
        using var pos = new PosHarness();
        var scenario = Fixture("model-scenario.json");
        Seed(pos, scenario);
        pos.Db.ProbeAnomalyScanStates.Add(new ProbeAnomalyScanState
        {
            Id = ProbeAnomalyScanner.StateId, Watermark = Utc(scenario.GetProperty("trained_until_utc").GetString()!),
            HistoryScannedAt = Utc(scenario.GetProperty("trained_until_utc").GetString()!), HistoryModelArtifactId = "iforest_fixture",
            HistoryEngineVersion = ProbeAnomalyEngine.EngineVersion,
        });
        pos.Db.SaveChanges();
        var store = DeployedModel();
        await Scanner(pos, store).RunAsync(Utc(scenario.GetProperty("until_utc").GetString()!));
        pos.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = "mgr-c", LocationId = Cainta, IsPrimary = true });
        pos.Db.SaveChanges();
        var modelAlerts = pos.Db.ProbeAnomalyAlerts.AsNoTracking()
            .Where(a => a.ModelArtifactId == "iforest_fixture" && a.DedupKey.Contains("model-outlier")).ToList();
        Assert.Contains(modelAlerts, a => a.AlertId == FlaggedStoreAlertId);
        var gm = Controller(pos, "gm-1", "General Manager");
        Assert.Equal("Reviewed", Value<ProbeAnomalyAlertDto>(await gm.SetAnomalyAlertStatus(FlaggedStoreAlertId, new ProbeAlertStatusDto(null, "Reviewed"))).Status);

        var report = Value<ProbeModelReport>(await gm.GetAnomalyModel(store));

        Assert.True(report.Deployed);
        Assert.Null(report.Problem);
        Assert.Equal("iforest_fixture", report.ArtifactId);
        Assert.Equal(180, report.TrainingDays);
        Assert.Equal(0.01, report.Contamination);
        Assert.Equal(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), report.TrainedUntil);
        Assert.NotNull(report.TrainedAt);
        // The trainer's own figures, as saved in the artifact.
        var metrics = Assert.IsType<ProbeModelMetrics>(report.Metrics);
        Assert.Equal(0.8571428571428571, metrics.Precision, 12);
        Assert.Equal(0.017142857142857144, metrics.Recall, 12);
        Assert.Equal(0.03361344537815126, metrics.F1, 12);
        Assert.Equal([[260, 1], [344, 6]], metrics.ConfusionMatrix);
        Assert.StartsWith("proxy:", metrics.LabelSource);
        // Every channel, trained or not, in the detector's order.
        Assert.Equal(
            [("Store", true, 516), ("Bazaar", false, 0), ("Institutional", false, 0), ("Online", true, 95)],
            report.Channels.Select(c => (c.Segment, c.Trained, c.TrainingOrders)));
        Assert.Equal(40, report.MinTrainingOrders);
        Assert.Equal(new ProbeModelReviews(modelAlerts.Count - 1, 1, 0), report.Reviews);
        // The scanner already used this model and replayed history with it (issue #53).
        Assert.Equal("iforest_fixture", report.Scan.ScannedWithArtifactId);
        Assert.True(report.Scan.HistoryReplayed);
        Assert.False(report.Scan.Failing);

        // Review counts follow the viewer's branches; the training figures don't change.
        var cainta = Value<ProbeModelReport>(await Controller(pos, "mgr-c", "Manager", Cainta).GetAnomalyModel(store));
        Assert.Equal(modelAlerts.Count(a => a.LocationId == Cainta), cainta.Reviews.New + cainta.Reviews.Reviewed + cainta.Reviews.Dismissed);
        Assert.Equal(report.Metrics, cainta.Metrics);
        Assert.Equal(StatusCodes.Status403Forbidden, Refusal(await Controller(pos, "mgr-c", "Manager", Cainta).GetAnomalyModel(store, Antipolo)).Status);
    }

    [Fact]
    public async Task The_model_report_says_when_no_model_is_deployed()
    {
        using var pos = new PosHarness();
        var report = Value<ProbeModelReport>(await Controller(pos, "gm-1", "General Manager").GetAnomalyModel(DeployedModel(withArtifact: false)));

        Assert.False(report.Deployed);
        Assert.Contains("No model artifact is deployed", report.Problem);
        Assert.Null(report.Metrics);
        Assert.Empty(report.Channels);
    }

    [Fact]
    public async Task A_new_model_reports_that_its_history_replay_is_still_to_come()
    {
        using var pos = new PosHarness();
        // The last replay used an older model; the newly deployed one hasn't been scanned yet.
        pos.Db.ProbeAnomalyScanStates.Add(new ProbeAnomalyScanState
        {
            Id = ProbeAnomalyScanner.StateId, HistoryScannedAt = DateTime.UtcNow, HistoryModelArtifactId = "iforest_older",
            HistoryEngineVersion = ProbeAnomalyEngine.EngineVersion, ModelArtifactId = "iforest_older", LastSuccessAt = DateTime.UtcNow,
        });
        pos.Db.SaveChanges();

        var report = Value<ProbeModelReport>(await Controller(pos, "gm-1", "General Manager").GetAnomalyModel(DeployedModel()));

        Assert.Equal("iforest_fixture", report.ArtifactId);
        Assert.Equal("iforest_older", report.Scan.ScannedWithArtifactId);
        Assert.False(report.Scan.HistoryReplayed);
    }

    [Fact]
    public async Task The_retraining_workflow_checks_the_model_with_the_scheduler_secret_only()
    {
        using var pos = new PosHarness();
        var store = DeployedModel();
        ProbeModelCheckController Check(string? authorization)
        {
            var http = new DefaultHttpContext();
            if (authorization is not null) http.Request.Headers.Authorization = authorization;
            return new ProbeModelCheckController(new ProbeAnomalyAlertService(pos.Db), store, new ProbeOptions { CronSecret = "s3cret" })
            {
                ControllerContext = new ControllerContext { HttpContext = http },
            };
        }

        Assert.IsType<UnauthorizedResult>(await Check(null).Get());
        Assert.IsType<UnauthorizedResult>(await Check("Bearer wrong").Get());

        var report = Value<ProbeModelReport>(await Check("Bearer s3cret").Get());
        Assert.True(report.Deployed);
        Assert.Equal("iforest_fixture", report.ArtifactId);
        Assert.Equal(["Store", "Online"], report.Channels.Where(c => c.Trained).Select(c => c.Segment));
    }

    [Fact]
    public void An_artifact_without_metrics_still_loads_and_reports_none()
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(FixtureDir, "iforest_fixture.json")))!.AsObject();
        json.Remove("metrics");
        json["metrics"] = new System.Text.Json.Nodes.JsonObject { ["precision"] = 0.5 };   // incomplete

        var model = ProbeIsolationForest.Parse(json.ToJsonString(), "iforest_old");

        Assert.Null(model.Metrics);
        Assert.Equal(["Store", "Online"], model.Channels.Keys.Order(StringComparer.Ordinal).Reverse());
    }

    [Fact]
    public async Task Reading_the_panel_never_starts_a_scan()
    {
        using var pos = new PosHarness();
        Seed(pos, Fixture("rules-scenario.json"));
        var controller = Controller(pos, "gm-1", "General Manager");

        var page = Value<ProbeAnomalyAlertPage>(await controller.GetAnomalyAlerts());

        Assert.Equal(0, page.Total);
        Assert.Null(page.Scan.LastSuccessAt);
        Assert.Empty(pos.Db.ProbeAnomalyAlerts);
        Assert.Empty(pos.Db.ProbeAnomalyScanStates);
    }

    [Fact]
    public async Task A_status_change_needs_the_request_header()
    {
        using var pos = await AlertsInTwoBranchesAsync();
        var controller = Controller(pos, "mgr-a", "Manager", Antipolo);
        controller.HttpContext.Request.Headers.Remove("x-pos-probe-alert");
        var alert = pos.Db.ProbeAnomalyAlerts.AsNoTracking().First(a => a.LocationId == Antipolo);

        Assert.Equal(StatusCodes.Status403Forbidden, Refusal(await controller.SetAnomalyAlertStatus(alert.AlertId, new ProbeAlertStatusDto(null, "Reviewed"))).Status);
    }

    // ── Copilot ──

    private sealed class BrokenAlerts(Infrastructures.Persistence.PosDbContext db) : ProbeAnomalyAlertService(db)
    {
        public override Task<ProbeAnomalyFeed> FeedAsync(ProbeScope scope, int take, CancellationToken ct = default) =>
            throw new InvalidOperationException("alert store unavailable");
    }

    private static ProbeAdvisorService Advisor(PosHarness pos, ProbeAnomalyAlertService alerts)
    {
        var model = new NoModel();
        var insights = new ProbeInsightService(pos.Db, new ProbeFactsLoader(pos.Db), model, pos.Audit, NullLogger.For<ProbeInsightService>());
        return new ProbeAdvisorService(pos.Db, insights, alerts, new ProbeFactsLoader(pos.Db), new ProbeRestockForecast(pos.Db, model), pos.Audit);
    }

    [Fact]
    public async Task The_copilot_reads_the_scoped_alert_feed_and_never_claims_none_when_it_is_unavailable()
    {
        using var pos = await AlertsInTwoBranchesAsync();
        var scenario = Fixture("rules-scenario.json");
        var now = Utc(scenario.GetProperty("until_utc").GetString()!);
        var viewer = new ProbeViewer("mgr-a", "Mara Manager", "Manager", [Antipolo]);
        var scope = new ProbeScope(Antipolo, "Antipolo Store Branch", [Antipolo]);
        var newCount = pos.Db.ProbeAnomalyAlerts.Count(a => a.LocationId == Antipolo && a.Status == "New");

        var snapshot = await Advisor(pos, new ProbeAnomalyAlertService(pos.Db)).SnapshotAsync(viewer, scope, null, now);
        Assert.Contains($"Anomaly alerts waiting for review: {newCount}.", snapshot);
        Assert.DoesNotContain("Cainta", snapshot);

        var broken = await Advisor(pos, new BrokenAlerts(pos.Db)).SnapshotAsync(viewer, scope, null, now);
        Assert.DoesNotContain("Anomaly alerts", broken);
        Assert.DoesNotContain("No anomaly alerts", broken);

        foreach (var a in pos.Db.ProbeAnomalyAlerts.Where(a => a.LocationId == Antipolo)) a.Status = "Reviewed";
        pos.Db.SaveChanges();
        var clear = await Advisor(pos, new ProbeAnomalyAlertService(pos.Db)).SnapshotAsync(viewer, scope, null, now);
        Assert.Contains("No anomaly alerts are waiting for review.", clear);
    }
}
