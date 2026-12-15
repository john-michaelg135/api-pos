using System.Globalization;
using System.Text.RegularExpressions;

namespace Applications.Probe.Anomaly;

/// <summary>
/// Business-aware anomaly detection for POS transactions (issue #49), ported from ms-pos-probe
/// ai-service/app/services/anomaly_engine.py. The checks, thresholds, wording and dedup keys are the same,
/// so the alerts match the ones the standalone POS Probe raised.
///
/// Each order is compared only with recent orders from its own channel (walk-in store, bazaar, institutional,
/// online) and the same branch when there is enough history. Three kinds of check produce alerts:
/// process rules (institutional minimum, downpayment, payments vs. "Paid", self-approved refunds, bursts,
/// frequent Senior/PWD discounts, cashier void and refund rates), robust statistics (median and MAD on a log
/// scale), and a per-channel Isolation Forest. Every alert says in plain words why it was raised.
/// All times are Philippine time.
/// </summary>
public static class ProbeAnomalyEngine
{
    /// <summary>Bump when a change to the checks should re-check the past on the next scan.</summary>
    public const int EngineVersion = 1;

    // ── Business constants (keep in step with OrderEntryService) ──
    // The minimum Sales Processing enforces now (web-pos#164: set on Manage → Settings → Orders).
    public static double InstitutionalMinKg => Applications.Services.InstitutionalMinimumWeight.Kg;
    public const double DownpaymentShare = 0.5;
    public const double PesoTolerance = 1.0;

    // ── Detection settings ──
    public const int HistoryDays = 90;
    public const int FirstScanDays = 7;
    public const int MinSegmentBaseline = 20;
    public const int MinLocationBaseline = 30;
    public const int MinHourHistory = 100;
    public const double RareHourShare = 0.005;
    public const double ZMedium = 3.5;
    public const double ZHigh = 6.0;
    public const double MadFloor = 0.05;
    public const double SizeMediumMultiple = 3.0;
    public const double SizeHighMultiple = 5.0;
    public const int BurstCount = 3;
    public const int DiscountWindowDays = 30;
    public const int DiscountMinCount = 8;
    public const double DiscountMinShare = 0.30;
    public const double DiscountBranchMultiple = 3.0;
    public const int RateWindowDays = 30;
    public const int RateMinSales = 10;
    public const int RateMinCount = 3;
    public const double RateMinShare = 0.10;
    public const double RateBranchMultiple = 3.0;
    public const int HistoryScanDays = 365;

    public static readonly TimeSpan ManilaOffset = TimeSpan.FromHours(8);

    public static readonly string[] Segments = ["Store", "Bazaar", "Institutional", "Online"];

    public static readonly IReadOnlyDictionary<string, string> SegmentLabel = new Dictionary<string, string>
    {
        ["Store"] = "walk-in store",
        ["Bazaar"] = "bazaar",
        ["Institutional"] = "institutional",
        ["Online"] = "online",
    };

    private static readonly HashSet<string> HourCheckSegments = ["Store", "Bazaar"];
    private static readonly HashSet<string> DiscountSegments = ["Store", "Bazaar"];

    public static readonly string[] ModelFeatures = ["log_total", "log_units", "log_unit_price", "has_discount", "hour_sin", "hour_cos"];

    public static int RiskRank(string risk) => risk switch { "High" => 3, "Medium" => 2, "Low" => 1, _ => 0 };

    /// <summary>0 = online customer / unknown and 1 = the placeholder the POS stored before it recorded who rang up a sale.</summary>
    public static bool IsPerson(string? value) => value is not null && value is not ("0" or "1" or "None" or "nan" or "");

    private static readonly Regex WeightPattern = new(@"(?<value>\d+(?:[.,]\d+)?)\s*(?<unit>kg|g)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string SegmentOf(string? orderType, string? orderSource)
    {
        if (string.Equals(orderSource, "ecommerce", StringComparison.OrdinalIgnoreCase) || string.Equals(orderType, "online", StringComparison.OrdinalIgnoreCase))
            return "Online";
        if (string.Equals(orderType, "institutional", StringComparison.OrdinalIgnoreCase)) return "Institutional";
        if (string.Equals(orderType, "bazaar", StringComparison.OrdinalIgnoreCase)) return "Bazaar";
        return "Store";
    }

    public static double? ParseWeightKg(string? variationName)
    {
        var match = WeightPattern.Match(variationName ?? string.Empty);
        if (!match.Success) return null;
        var value = double.Parse(match.Groups["value"].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
        if (value <= 0) return null;
        return string.Equals(match.Groups["unit"].Value, "kg", StringComparison.OrdinalIgnoreCase) ? value : value / 1000.0;
    }

    public static double? OrderWeightKg(IReadOnlyList<AnomalyItem> items)
    {
        if (items.Count == 0) return null;
        var total = 0.0;
        foreach (var item in items)
        {
            var kg = ParseWeightKg(item.Name);
            if (kg is null) return null;
            total += kg.Value * item.Quantity;
        }
        return total;
    }

    /// <summary>log(1 + x), accurate for small x like numpy's log1p.</summary>
    public static double Log1p(double x)
    {
        var u = 1.0 + x;
        return u == 1.0 ? x : Math.Log(u) * x / (u - 1.0);
    }

    public static double Expm1(double x) => Math.Abs(x) < 1e-5 ? x + x * x / 2 + x * x * x / 6 : Math.Exp(x) - 1.0;

    // ── Python-compatible wording ──

    /// <summary>Like Python's f"{value:.{digits}f}": ties go to the even digit.</summary>
    public static string Fixed(double value, int digits) =>
        Math.Round(value, digits, MidpointRounding.ToEven).ToString("F" + digits, CultureInfo.InvariantCulture);

    public static string Peso(double value) => "₱" + Math.Round(value, 2, MidpointRounding.ToEven).ToString("N2", CultureInfo.InvariantCulture);

    public static string Percent(double share) => Fixed(share * 100, 0) + "%";

    public static string HourLabel(int hour) => $"{(hour % 12 == 0 ? 12 : hour % 12)} {(hour < 12 ? "AM" : "PM")}";

    public static string IsoWeek(DateOnly day)
    {
        var date = day.ToDateTime(TimeOnly.MinValue);
        return $"{ISOWeek.GetYear(date)}-W{ISOWeek.GetWeekOfYear(date)}";
    }

    public static DateTime ToLocal(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Unspecified) + ManilaOffset;

    public static DateTime ToUtc(DateTime local) => DateTime.SpecifyKind(local - ManilaOffset, DateTimeKind.Utc);

    // ── Robust statistics ──

    public static double Median(IReadOnlyList<double> values)
    {
        var sorted = values.ToArray();
        Array.Sort(sorted);
        var n = sorted.Length;
        if (n == 0) return double.NaN;
        return n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2.0;
    }

    public static RobustStats Robust(IReadOnlyList<double> values)
    {
        var median = Median(values);
        var mad = Median(values.Select(v => Math.Abs(v - median)).ToList());
        return new RobustStats(median, Math.Max(mad, MadFloor), values.Count);
    }

    public static double RobustZ(double value, RobustStats stats) => 0.6745 * (value - stats.Median) / stats.Mad;

    /// <summary>Medium/High when a value is both statistically unusual and clearly bigger than typical.</summary>
    public static string? SizeRisk(double z, double value, double typical)
    {
        var multiple = value / Math.Max(typical, 1e-9);
        if (z >= ZHigh && multiple >= SizeHighMultiple) return "High";
        if (z >= ZMedium && multiple >= SizeMediumMultiple) return "Medium";
        return null;
    }

    // ── Baselines ──

    public static AnomalyBaselines BuildBaselines(IReadOnlyList<AnomalyOrder> history, DateTime nowLocal)
    {
        var b = new AnomalyBaselines();
        if (history.Count == 0) return b;

        foreach (var g in history.GroupBy(o => o.Segment))
            if (g.Count() >= MinSegmentBaseline)
                b.Segment[g.Key] = new SegmentBaseline(Robust(g.Select(o => o.LogTotal).ToList()), Robust(g.Select(o => o.LogUnits).ToList()));
        foreach (var g in history.Where(o => o.LocationId.HasValue).GroupBy(o => (o.Segment, o.LocationId!.Value)))
            if (g.Count() >= MinLocationBaseline)
                b.Location[g.Key] = new SegmentBaseline(Robust(g.Select(o => o.LogTotal).ToList()), Robust(g.Select(o => o.LogUnits).ToList()));

        var counter = history.Where(o => HourCheckSegments.Contains(o.Segment) && o.LocationId.HasValue).ToList();
        foreach (var g in counter.GroupBy(o => o.LocationId!.Value))
            b.Hours[g.Key] = new HourBaseline(g.GroupBy(o => o.Hour).ToDictionary(h => h.Key, h => h.Count()), g.Count());

        var since = DateOnly.FromDateTime(nowLocal.AddDays(-DiscountWindowDays));
        var recent = counter.Where(o => o.LocalDate >= since).ToList();
        foreach (var g in recent.GroupBy(o => o.LocationId!.Value))
            b.BranchDiscountRate[g.Key] = g.Count() == 0 ? 0.0 : (double)g.Count(o => o.HasDiscount) / g.Count();
        foreach (var g in recent.Where(o => IsPerson(o.CashierId)).GroupBy(o => o.CashierId!))
        {
            // pandas mode(): the most common branch, the lowest ID on a tie.
            var mode = g.GroupBy(o => o.LocationId!.Value).OrderByDescending(x => x.Count()).ThenBy(x => x.Key).First().Key;
            b.Discount[g.Key] = new DiscountBaseline(g.Count(), g.Count(o => o.HasDiscount), mode);
        }
        return b;
    }

    private static (SegmentBaseline? Baseline, string Scope) BaselineFor(AnomalyBaselines b, string segment, int? locationId)
    {
        if (locationId.HasValue && b.Location.TryGetValue((segment, locationId.Value), out var branch)) return (branch, "branch");
        return (b.Segment.GetValueOrDefault(segment), "channel");
    }

    // ── Checks ──

    /// <summary>Newly saved or updated orders against their channel's normal pattern and the POS rules.</summary>
    public static List<AnomalyAlertDraft> EvaluateOrders(IReadOnlyList<AnomalyOrder> orders, AnomalyBaselines b, ProbeIsolationForest? models)
    {
        var alerts = new List<AnomalyAlertDraft>();
        foreach (var row in orders)
        {
            var seg = row.Segment;
            var label = SegmentLabel[seg];
            var status = row.OrderStatus ?? string.Empty;
            if (status is "Cancelled" or "Rejected") continue;
            var findings = new List<AnomalyFinding>();
            var total = row.Total;
            var paid = row.Paid;

            // 1. Process rules
            if (seg == "Institutional" && row.WeightKg is { } weight && weight < InstitutionalMinKg)
                findings.Add(new("institutional-under-minimum", "High",
                    $"Institutional order weighs {Fixed(weight, 2)} kg, under the {Fixed(InstitutionalMinKg, 0)} kg minimum the POS enforces"));
            if (row.PaymentStatus == "Paid" && status != "Voided" && paid + PesoTolerance < total)
                findings.Add(new("paid-without-payment", paid <= 0 ? "High" : "Medium",
                    $"Marked Paid, but recorded payments cover only {Peso(paid)} of the {Peso(total)} total"));
            if (row.PaymentStatus == "Partial" && paid + PesoTolerance < total * DownpaymentShare)
                findings.Add(new("downpayment-short", "Medium",
                    $"Downpayment of {Peso(paid)} is below the required {Percent(DownpaymentShare)} ({Peso(total * DownpaymentShare)})"));

            // 2. Amount and units against this channel's usual range
            var (baseline, scope) = BaselineFor(b, seg, row.LocationId);
            var context = new AnomalyContext { Segment = seg };
            if (baseline is not null)
            {
                var typicalTotal = Expm1(baseline.Total.Median);
                var typicalUnits = Expm1(baseline.Units.Median);
                var zTotal = RobustZ(row.LogTotal, baseline.Total);
                var zUnits = RobustZ(row.LogUnits, baseline.Units);
                var where = scope == "branch" && !string.IsNullOrEmpty(row.LocationName) ? $"at {row.LocationName}" : "across all branches";
                context.TypicalAmount = Math.Round(typicalTotal, 2, MidpointRounding.ToEven);
                context.TypicalUnits = Math.Round(typicalUnits, 1, MidpointRounding.ToEven);
                context.BaselineOrders = baseline.Total.Count;
                context.BaselineScope = where;
                context.ZAmount = Math.Round(zTotal, 2, MidpointRounding.ToEven);
                context.ZUnits = Math.Round(zUnits, 2, MidpointRounding.ToEven);
                if (SizeRisk(zTotal, total, typicalTotal) is { } amountRisk)
                    findings.Add(new("amount-high", amountRisk,
                        $"{Peso(total)} is {Fixed(total / Math.Max(typicalTotal, 1), 1)}× a typical {label} order {where} ({Peso(typicalTotal)})"));
                if (SizeRisk(zUnits, row.Units, typicalUnits) is { } unitsRisk)
                    findings.Add(new("units-high", unitsRisk,
                        $"{Fixed(row.Units, 0)} units, against a typical {Fixed(typicalUnits, 0)} for a {label} order {where}"));
            }

            // 3. Hour of a counter sale, against this branch's own trading hours
            if (HourCheckSegments.Contains(seg) && row.LocationId is { } loc && b.Hours.TryGetValue(loc, out var hours))
            {
                var atHour = hours.Counts.GetValueOrDefault(row.Hour);
                if (hours.Count >= MinHourHistory && (double)atHour / hours.Count < RareHourShare)
                    findings.Add(new("unusual-hour", "Medium",
                        $"Rung up at {HourLabel(row.Hour)}, when {(string.IsNullOrEmpty(row.LocationName) ? "this branch" : row.LocationName)} rarely sells ({atHour} of its last {hours.Count} sales)"));
            }

            // 4. Isolation Forest: an unusual combination for this channel
            var (score, flag) = models?.Score(row) ?? (0.0, null);
            if (flag is not null && !findings.Any(f => f.Code is "amount-high" or "units-high"))
                findings.Add(new("model-outlier", flag,
                    $"Unusual combination of amount, units, price per unit, discount and time for a {label} order"));

            if (findings.Count == 0) continue;
            alerts.Add(new AnomalyAlertDraft
            {
                Kind = "sale",
                DedupKey = $"sale:{row.OrderId}:{Codes(findings)}",
                OrderNumber = row.Reference,
                OrderId = row.OrderId,
                Amount = total,
                Score = score,
                Findings = findings,
                Segment = seg,
                CashierId = row.CashierId,
                LocationId = row.LocationId,
                LocationName = row.LocationName,
                Context = context,
                OccurredAt = row.CreatedUtc,
            });
        }
        return alerts;
    }

    /// <summary>Cashiers granting Senior/PWD discounts far more often than their branch does.</summary>
    public static List<AnomalyAlertDraft> EvaluateDiscountShare(IReadOnlyList<AnomalyOrder> orders, AnomalyBaselines b, DateOnly todayLocal)
    {
        var alerts = new List<AnomalyAlertDraft>();
        var active = orders.Where(o => DiscountSegments.Contains(o.Segment) && o.HasDiscount && IsPerson(o.CashierId)).ToList();
        var week = IsoWeek(todayLocal);
        foreach (var cashier in active.Select(o => o.CashierId!).Distinct().OrderBy(c => c, StringComparer.Ordinal))
        {
            if (!b.Discount.TryGetValue(cashier, out var stats) || stats.Discounted < DiscountMinCount) continue;
            var share = (double)stats.Discounted / Math.Max(stats.Orders, 1);
            var branchRate = b.BranchDiscountRate.GetValueOrDefault(stats.LocationId, 0.0);
            if (share < Math.Max(DiscountMinShare, DiscountBranchMultiple * branchRate)) continue;
            var last = active.Last(o => o.CashierId == cashier);
            alerts.Add(new AnomalyAlertDraft
            {
                Kind = "discount-share",
                DedupKey = $"discount-share:{cashier}:{week}",
                OrderNumber = last.Reference,
                OrderId = last.OrderId,
                Amount = last.Total,
                Findings = [new("discount-share", "Medium",
                    $"Senior/PWD discount on {stats.Discounted} of this cashier's {stats.Orders} sales in the last {DiscountWindowDays} days " +
                    $"({Percent(share)}), against {Percent(branchRate)} for the branch")],
                Segment = last.Segment,
                CashierId = cashier,
                LocationId = last.LocationId,
                LocationName = last.LocationName,
                Aggregate = true,
                Context = new AnomalyContext { Count = stats.Discounted, Total = stats.Orders, Share = share, BranchShare = branchRate, WindowDays = DiscountWindowDays },
            });
        }
        return alerts;
    }

    /// <summary>Refund requests: self-approval and refunds far larger than the channel's usual sale.</summary>
    public static List<AnomalyAlertDraft> EvaluateRefunds(IReadOnlyList<AnomalyRefund> refunds, AnomalyBaselines b)
    {
        var alerts = new List<AnomalyAlertDraft>();
        foreach (var row in refunds)
        {
            var findings = new List<AnomalyFinding>();
            var seg = SegmentOf(row.OrderType, row.OrderSource);
            var amount = row.Amount;
            if (row.Status == "Approved" && row.ApprovedBy is not null && row.RequestedBy is not ("0" or "1" or "None") && row.ApprovedBy == row.RequestedBy)
                findings.Add(new("refund-self-approved", "High", "Refund approved by the same person who requested it"));
            var (baseline, _) = BaselineFor(b, seg, row.LocationId);
            var context = new AnomalyContext { Segment = seg };
            if (baseline is not null && amount > 0)
            {
                var z = RobustZ(Log1p(amount), baseline.Total);
                var typical = Expm1(baseline.Total.Median);
                context.TypicalAmount = Math.Round(typical, 2, MidpointRounding.ToEven);
                context.BaselineOrders = baseline.Total.Count;
                context.ZAmount = Math.Round(z, 2, MidpointRounding.ToEven);
                if (SizeRisk(z, amount, typical) is { } risk)
                    findings.Add(new("refund-large", risk,
                        $"Refund of {Peso(amount)} is {Fixed(amount / Math.Max(typical, 1), 1)}× a typical {SegmentLabel[seg]} sale ({Peso(typical)})"));
            }
            if (findings.Count == 0) continue;
            alerts.Add(new AnomalyAlertDraft
            {
                Kind = "refund",
                DedupKey = $"refund:{row.RefundId}:{Codes(findings)}",
                OrderNumber = row.Reference,
                OrderId = row.OrderId,
                RefundRequestId = row.RefundId,
                Amount = amount,
                Findings = findings,
                Segment = seg,
                CashierId = row.RequestedBy,
                LocationId = row.LocationId,
                LocationName = row.LocationName,
                Context = context,
                OccurredAt = row.CreatedUtc,
            });
        }
        return alerts;
    }

    /// <summary>Several refunds (or voids) by one person on one day.</summary>
    public static List<AnomalyAlertDraft> EvaluateBursts(IReadOnlyList<AnomalyEvent> events, string kind, string noun)
    {
        var alerts = new List<AnomalyAlertDraft>();
        var groups = events.Where(e => IsPerson(e.PersonId))
            .GroupBy(e => (e.PersonId!, e.LocalDate))
            .OrderBy(g => g.Key.Item1, StringComparer.Ordinal).ThenBy(g => g.Key.LocalDate);
        foreach (var g in groups)
        {
            var rows = g.ToList();
            if (rows.Count < BurstCount) continue;
            var last = rows[^1];
            var sum = rows.Sum(r => r.Amount);
            var day = g.Key.LocalDate;
            alerts.Add(new AnomalyAlertDraft
            {
                Kind = kind,
                DedupKey = $"{kind}:{g.Key.Item1}:{day:yyyy-MM-dd}:{rows.Count / BurstCount}",
                OrderNumber = last.Reference,
                OrderId = last.OrderId,
                Amount = sum,
                Findings = [new(kind, "Medium", $"{rows.Count} {noun} by the same person on {day.ToString("MMM dd", CultureInfo.InvariantCulture)}, totalling {Peso(sum)}")],
                CashierId = g.Key.Item1,
                LocationId = last.LocationId,
                LocationName = last.LocationName,
                Aggregate = true,
                Context = new AnomalyContext { Count = rows.Count, Day = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
            });
        }
        return alerts;
    }

    /// <summary>Cashiers who void or refund a much larger share of their sales than their branch does. One alert per cashier, kind and week.</summary>
    public static List<AnomalyAlertDraft> EvaluateCashierRates(AnomalyCashierActivity activity, DateOnly todayLocal)
    {
        var alerts = new List<AnomalyAlertDraft>();
        if (activity.Sales.Count == 0) return alerts;
        var branchSales = activity.Sales.GroupBy(s => s.LocationId).ToDictionary(g => g.Key, g => g.Sum(s => s.Count));
        var sales = activity.Sales.Where(s => IsPerson(s.PersonId)).ToList();
        var week = IsoWeek(todayLocal);

        foreach (var (kind, noun, events) in new[] { ("void-rate", "void requests", activity.Voids), ("refund-rate", "refund requests", activity.Refunds) })
        {
            if (events.Count == 0) continue;
            var branchEvents = events.GroupBy(e => e.LocationId).ToDictionary(g => g.Key, g => g.Sum(e => e.Count));
            var mine = events.Where(e => IsPerson(e.PersonId))
                .GroupBy(e => (e.PersonId!, e.LocationId))
                .OrderBy(g => g.Key.Item1, StringComparer.Ordinal).ThenBy(g => g.Key.LocationId);
            foreach (var g in mine)
            {
                var rows = g.ToList();
                var count = rows.Sum(r => r.Count);
                var sold = sales.Where(s => s.PersonId == g.Key.Item1 && s.LocationId == g.Key.LocationId).Sum(s => s.Count);
                if (count < RateMinCount || sold < RateMinSales) continue;
                var share = (double)count / sold;
                var branchTotal = branchSales.GetValueOrDefault(g.Key.LocationId);
                var branchRate = branchTotal > 0 ? (double)branchEvents.GetValueOrDefault(g.Key.LocationId) / branchTotal : 0.0;
                if (share < Math.Max(RateMinShare, RateBranchMultiple * branchRate)) continue;
                var last = rows[^1];
                alerts.Add(new AnomalyAlertDraft
                {
                    Kind = kind,
                    DedupKey = $"{kind}:{g.Key.Item1}:{g.Key.LocationId}:{week}",
                    OrderNumber = last.LastOrder,
                    OrderId = last.LastOrderId,
                    Amount = rows.Sum(r => r.Amount),
                    Findings = [new(kind, "Medium",
                        $"{count} {noun} against {sold} sales by this cashier in the last {RateWindowDays} days " +
                        $"({Percent(share)}), against {Percent(branchRate)} for the branch")],
                    CashierId = g.Key.Item1,
                    LocationId = g.Key.LocationId,
                    LocationName = last.LocationName,
                    Aggregate = true,
                    Context = new AnomalyContext { Count = count, Total = sold, Share = share, BranchShare = branchRate, WindowDays = RateWindowDays },
                });
            }
        }
        return alerts;
    }

    /// <summary>Per-cashier counts for orders and requests made in [start, end) (Manila times), from rows already loaded.</summary>
    public static AnomalyCashierActivity ActivityWindow(IReadOnlyList<AnomalyOrder> orders, IReadOnlyList<AnomalyRequest> voidRequests,
        IReadOnlyList<AnomalyRequest> refunds, DateTime startLocal, DateTime endLocal)
    {
        bool In(DateTime t) => t >= startLocal && t < endLocal;
        var sales = orders.Where(o => In(o.CreatedLocal) && o.OrderSource == "POS" && o.CashierId is not null && o.LocationId.HasValue)
            .GroupBy(o => (o.CashierId!, o.LocationId!.Value))
            .Select(g => new AnomalySalesCount(g.Key.Item1, g.Key.Value, g.Count()))
            .ToList();

        static List<AnomalyRequestCount> PerPerson(IEnumerable<AnomalyRequest> rows) => rows
            .GroupBy(r => (r.PersonId, r.LocationId))
            .OrderBy(g => g.Key.PersonId, StringComparer.Ordinal).ThenBy(g => g.Key.LocationId)
            .Select(g =>
            {
                var lastOrder = g.OrderBy(r => r.Reference, StringComparer.Ordinal).Last();
                return new AnomalyRequestCount(g.Key.PersonId, g.Key.LocationId, g.Select(r => r.OrderId).Distinct().Count(),
                    g.Sum(r => r.Amount), lastOrder.Reference, lastOrder.OrderId, g.Max(r => r.LocationName));
            })
            .ToList();

        return new AnomalyCashierActivity(sales, PerPerson(voidRequests.Where(r => In(r.CreatedLocal))), PerPerson(refunds.Where(r => In(r.CreatedLocal))));
    }

    private static string Codes(IEnumerable<AnomalyFinding> findings) =>
        string.Join("+", findings.Select(f => f.Code).OrderBy(c => c, StringComparer.Ordinal));

    /// <summary>Plain-language explanation stored with the alert, compared with the transaction's own channel.</summary>
    public static List<string> Explanation(AnomalyAlertDraft alert)
    {
        var parts = new List<string>();
        var ctx = alert.Context;
        if (alert.Segment is not null)
            parts.Add($"This is a {SegmentLabel[alert.Segment]} transaction, so it was compared only with other {SegmentLabel[alert.Segment]} orders.");
        if (ctx.TypicalAmount is { } typical && ctx.TypicalUnits is { } units && alert.Segment is not null)
            parts.Add($"A typical {SegmentLabel[alert.Segment]} order {ctx.BaselineScope} is {Peso(typical)} and {Fixed(units, 0)} units, " +
                      $"based on {ctx.BaselineOrders} orders from the last {HistoryDays} days.");
        parts.Add("Why it was flagged: " + string.Join("; ", alert.Findings.Select(f => f.Text)) + ".");
        parts.Add("A flag means the transaction needs a second look; it is not proof of wrongdoing.");
        return parts;
    }
}

public sealed record RobustStats(double Median, double Mad, int Count);

public sealed record SegmentBaseline(RobustStats Total, RobustStats Units);

public sealed record HourBaseline(Dictionary<int, int> Counts, int Count);

public sealed record DiscountBaseline(int Orders, int Discounted, int LocationId);

public sealed class AnomalyBaselines
{
    public Dictionary<string, SegmentBaseline> Segment { get; } = new(StringComparer.Ordinal);
    public Dictionary<(string Segment, int LocationId), SegmentBaseline> Location { get; } = new();
    public Dictionary<int, HourBaseline> Hours { get; } = new();
    public Dictionary<string, DiscountBaseline> Discount { get; } = new(StringComparer.Ordinal);
    public Dictionary<int, double> BranchDiscountRate { get; } = new();
}

public sealed record AnomalyItem(string? Name, int Quantity);

/// <summary>One order as the checks read it: the same columns the source engine read from PostgreSQL.</summary>
public sealed class AnomalyOrder
{
    public int OrderId { get; init; }
    public string? OrderNumber { get; init; }
    public string? OrderType { get; init; }
    public string? OrderSource { get; init; }
    public int? LocationId { get; init; }
    public string? LocationName { get; init; }
    /// <summary>The staff number that rang it up, as text ("1001"); null when none was stored.</summary>
    public string? CashierId { get; init; }
    public DateTime CreatedUtc { get; init; }
    public DateTime UpdatedUtc { get; init; }
    public double Total { get; init; }
    public string? PaymentStatus { get; init; }
    public string? OrderStatus { get; init; }
    public bool HasDiscount { get; init; }
    public IReadOnlyList<AnomalyItem> Items { get; init; } = [];
    public double Paid { get; init; }

    public string Reference => string.IsNullOrEmpty(OrderNumber) ? OrderId.ToString(CultureInfo.InvariantCulture) : OrderNumber;
    public string Segment => ProbeAnomalyEngine.SegmentOf(OrderType, OrderSource);
    public DateTime CreatedLocal => ProbeAnomalyEngine.ToLocal(CreatedUtc);
    public int Hour => CreatedLocal.Hour;
    public DateOnly LocalDate => DateOnly.FromDateTime(CreatedLocal);
    public double Units => Items.Sum(i => (double)i.Quantity);
    public double? WeightKg => ProbeAnomalyEngine.OrderWeightKg(Items);
    public bool IsSale => OrderStatus is not ("Cancelled" or "Rejected" or "Voided");

    public double LogTotal => ProbeAnomalyEngine.Log1p(Math.Max(Total, 0));
    public double LogUnits => ProbeAnomalyEngine.Log1p(Math.Max(Units, 0));

    /// <summary>The model's features, in <see cref="ProbeAnomalyEngine.ModelFeatures"/> order.</summary>
    public double[] Features()
    {
        var total = Math.Max(Total, 0);
        var units = Math.Max(Units, 0);
        var hour = (double)Hour;
        return
        [
            ProbeAnomalyEngine.Log1p(total),
            ProbeAnomalyEngine.Log1p(units),
            ProbeAnomalyEngine.Log1p(units > 0 ? total / units : 0.0),
            HasDiscount ? 1.0 : 0.0,
            Math.Sin(2 * Math.PI * hour / 24),
            Math.Cos(2 * Math.PI * hour / 24),
        ];
    }
}

public sealed class AnomalyRefund
{
    public int RefundId { get; init; }
    public int OrderId { get; init; }
    public string? OrderNumber { get; init; }
    public string? OrderType { get; init; }
    public string? OrderSource { get; init; }
    public int LocationId { get; init; }
    public string? LocationName { get; init; }
    public string? Status { get; init; }
    public string RequestedBy { get; init; } = string.Empty;
    public string? ApprovedBy { get; init; }
    public DateTime CreatedUtc { get; init; }
    public double Amount { get; init; }

    public string Reference => string.IsNullOrEmpty(OrderNumber) ? OrderId.ToString(CultureInfo.InvariantCulture) : OrderNumber;
    public DateTime CreatedLocal => ProbeAnomalyEngine.ToLocal(CreatedUtc);
    public DateOnly LocalDate => DateOnly.FromDateTime(CreatedLocal);
}

/// <summary>One refund or void, for bursts by one person on one day.</summary>
public sealed record AnomalyEvent(string? PersonId, DateOnly LocalDate, int OrderId, string Reference, double Amount, int? LocationId, string? LocationName);

/// <summary>One void or refund request filed, for per-cashier rates.</summary>
public sealed record AnomalyRequest(string PersonId, int LocationId, int OrderId, string Reference, double Amount, string? LocationName, DateTime CreatedLocal);

public sealed record AnomalySalesCount(string PersonId, int LocationId, int Count);

public sealed record AnomalyRequestCount(string PersonId, int LocationId, int Count, double Amount, string LastOrder, int LastOrderId, string? LocationName);

public sealed record AnomalyCashierActivity(List<AnomalySalesCount> Sales, List<AnomalyRequestCount> Voids, List<AnomalyRequestCount> Refunds);

public sealed record AnomalyFinding(string Code, string Risk, string Text);

/// <summary>The figures behind an alert, kept with it and shown as its evidence.</summary>
public sealed class AnomalyContext
{
    public string? Segment { get; set; }
    public double? TypicalAmount { get; set; }
    public double? TypicalUnits { get; set; }
    public int? BaselineOrders { get; set; }
    public string? BaselineScope { get; set; }
    public double? ZAmount { get; set; }
    public double? ZUnits { get; set; }
    public int? Count { get; set; }
    public int? Total { get; set; }
    public double? Share { get; set; }
    public double? BranchShare { get; set; }
    public int? WindowDays { get; set; }
    public string? Day { get; set; }
}

/// <summary>An alert as the checks raise it, before it is stored.</summary>
public sealed class AnomalyAlertDraft
{
    public string Kind { get; init; } = string.Empty;
    public string DedupKey { get; init; } = string.Empty;
    public string OrderNumber { get; init; } = string.Empty;
    public int? OrderId { get; init; }
    public int? RefundRequestId { get; init; }
    public double Amount { get; init; }
    public double Score { get; init; }
    public List<AnomalyFinding> Findings { get; init; } = [];
    public string? Segment { get; init; }
    public string? CashierId { get; init; }
    public string? CashierName { get; set; }
    public int? LocationId { get; init; }
    public string? LocationName { get; init; }
    public AnomalyContext Context { get; init; } = new();
    /// <summary>Several records together (a burst, a rate, a discount pattern) rather than one order.</summary>
    public bool Aggregate { get; init; }
    /// <summary>When it happened (UTC); the scan sets it when the checks could not.</summary>
    public DateTime? OccurredAt { get; set; }

    public string Risk => Findings.Select(f => f.Risk).MaxBy(ProbeAnomalyEngine.RiskRank) ?? "Low";
    public string Reason => string.Join("; ", Findings.Select(f => f.Text));
}
