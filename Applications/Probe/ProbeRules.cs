using System.Globalization;
using System.Text.RegularExpressions;

namespace Applications.Probe;

/// <summary>
/// Probe (issue #39): what changed at a branch in the period and what to look at next. Every card, figure,
/// priority and confidence is worked out here from fixed rules. A model only words the "why and what to do"
/// afterwards, and nothing here changes the shop: each action only opens a POS screen.
/// Ported from CREOMS AI insights (features/ai-insights/insights.ts), with rules for POS data.
/// </summary>
public static class ProbeRules
{
    public static readonly int[] PeriodDays = [7, 30];

    /// <summary>Below this many completed sales in the period there are no insights at all, and no model is asked.</summary>
    public const int MinOrders = 30;

    // Stock: a variation runs out within this many days at the last 14 days' pace.
    public const int StockLookbackDays = 14;
    public const int StockDaysLeft = 5;
    public const int StockHighDays = 2;
    public const int StockMaxCards = 3;

    // Sales: a variation's units fell this share, from at least this many units.
    public const decimal SalesDropShare = 0.30m;
    public const decimal SalesDropHighShare = 0.50m;
    public const int SalesDropMinUnits = 10;
    public const int SalesMaxCards = 2;
    // A branch's completed sales fell this share (all-branches view), from at least MinOrders sales before.
    public const decimal BranchDropShare = 0.20m;

    // Refunds: at least this many units, this rate, and this many times the scope's rate.
    public const int RefundMinUnits = 3;
    public const decimal RefundFloorShare = 0.05m;
    public const decimal RefundFactor = 2m;
    public const decimal RefundHighFactor = 3m;
    public const int RefundMaxCards = 2;

    // Payments: GCash or bank transfer orders still unpaid after this many hours.
    public const int UnpaidHours = 24;
    public const int UnpaidHighOrders = 3;

    // Losses: up this share on the period before, and at least this many pesos.
    public const decimal LossRiseShare = 0.50m;
    public const decimal LossMinPesos = 500m;

    // Discounts: the Senior/PWD share of gross sales rose this many points.
    public const int DiscountRisePoints = 5;
    public const int DiscountWatchPoints = 10;

    // Confidence by sample size: High from this many, Medium from that many, Low below.
    public const int SampleHigh = 30;
    public const int SampleMedium = 10;

    public const int MaxRecords = 10;

    public static bool EnoughData(ProbeFacts facts, int minOrders = MinOrders) => facts.Orders >= minOrders;

    public static (string Confidence, string Reason) ConfidenceFor(int sample)
    {
        if (sample >= SampleHigh) return ("high", $"High because it rests on {sample}, enough for the pattern to hold.");
        if (sample >= SampleMedium) return ("medium", $"Medium because it rests on {sample}.");
        return ("low", $"Low because it rests on only {sample}; a few more or fewer would change it.");
    }

    public static List<ProbeInsight> BuildInsights(ProbeFacts facts, int minOrders = MinOrders)
    {
        var output = new List<ProbeInsight>();
        if (!EnoughData(facts, minOrders)) return output;
        var when = facts.Days == 7 ? "this week" : "in the last 30 days";
        var before = Before(facts.Days);
        var scope = facts.Scope;

        foreach (var item in facts.Stock.Where(s => s.UnitsSold > 0 && s.DaysLeft <= StockDaysLeft)
                     .OrderBy(s => s.DaysLeft).ThenByDescending(s => s.UnitsSold).ThenBy(s => s.Key, StringComparer.Ordinal)
                     .Take(StockMaxCards))
        {
            var at = scope.IsAll ? $" at {item.Branch}" : string.Empty;
            output.Add(new ProbeInsight
            {
                Key = $"stock:{item.LocationId}:{item.VariationId}",
                Category = "stock",
                Priority = item.DaysLeft <= StockHighDays ? "high" : "watch",
                Confidence = "high",
                ConfidenceReason = "High because it comes from the branch's current stock count.",
                Headline = item.Available <= 0
                    ? $"{item.Name}{at} is out of stock"
                    : $"{item.Name}{at} may run out in about {Plural(item.DaysLeft, "day")}",
                BasedOn = $"{item.Available} left, selling about {Num(item.SoldPerDay)} a day over the last {StockLookbackDays} days",
                Steps =
                [
                    $"Counted the units of {item.Name} sold{at} in the last {StockLookbackDays} days: {item.UnitsSold}.",
                    $"That is about {Num(item.SoldPerDay)} a day.",
                    item.Available <= 0
                        ? "The stock count shows none left, so it can't be sold until stock arrives."
                        : $"The stock count shows {item.Available} left, which lasts about {Plural(item.DaysLeft, "day")} at that pace.",
                ],
                Numbers = new() { ["daysShort"] = StockDaysLeft - item.DaysLeft },
                Records = item.OrderIds.Take(MaxRecords).Select(id => new ProbeRecordRef("order", id)).ToList(),
                Action = new ProbeAction("Open Stock Management", $"/stock-management?tab=levels&locationId={item.LocationId}&variationId={item.VariationId}"),
                NextStep = "Request stock for this branch now, and check the count in Stock Management.",
                LocationId = item.LocationId,
            });
        }

        foreach (var v in facts.Variations
                     .Where(v => v.PreviousUnits >= SalesDropMinUnits && Drop(v.Units, v.PreviousUnits) >= SalesDropShare)
                     .OrderByDescending(v => Drop(v.Units, v.PreviousUnits)).ThenBy(v => v.Name, StringComparer.Ordinal)
                     .Take(SalesMaxCards))
        {
            var drop = Drop(v.Units, v.PreviousUnits);
            var (confidence, reason) = ConfidenceFor(v.PreviousUnits);
            output.Add(new ProbeInsight
            {
                Key = $"sales:{scope.Key}:{v.VariationId}",
                Category = "sales",
                Priority = drop >= SalesDropHighShare ? "high" : "watch",
                Confidence = confidence,
                ConfidenceReason = reason,
                Headline = $"{v.Name} sales fell {Pct(drop)}%",
                BasedOn = $"{v.Units} sold {when}, down from {v.PreviousUnits} in {before}",
                Steps =
                [
                    $"Counted the units of {v.Name} in completed sales {when}: {v.Units}.",
                    $"Counted the same for {before}: {v.PreviousUnits}.",
                    $"That is {Pct(drop)}% fewer, at or above the {Pct(SalesDropShare)}% this card needs.",
                ],
                Numbers = new() { ["percent"] = Pct(drop) },
                Records = v.OrderIds.Take(MaxRecords).Select(id => new ProbeRecordRef("order", id)).ToList(),
                Action = new ProbeAction("Open Sales Reports", "/manager/reports"),
                NextStep = $"Check whether {v.Name} was out of stock or priced differently, and ask the branch what customers said.",
                LocationId = scope.LocationId,
            });
        }

        if (scope.IsAll)
        {
            foreach (var b in facts.Branches
                         .Where(b => b.PreviousOrders >= minOrders && b.PreviousSales > 0 && Drop(b.Sales, b.PreviousSales) >= BranchDropShare)
                         .OrderByDescending(b => Drop(b.Sales, b.PreviousSales)).ThenBy(b => b.Name, StringComparer.Ordinal))
            {
                var drop = Drop(b.Sales, b.PreviousSales);
                var (confidence, reason) = ConfidenceFor(b.PreviousOrders);
                output.Add(new ProbeInsight
                {
                    Key = $"sales:branch:{b.LocationId}",
                    Category = "sales",
                    Priority = "watch",
                    Confidence = confidence,
                    ConfidenceReason = reason,
                    Headline = $"{b.Name} sales fell {Pct(drop)}%",
                    BasedOn = $"{Peso(b.Sales)} in completed sales {when}, down from {Peso(b.PreviousSales)} in {before}",
                    Steps =
                    [
                        $"Added up {b.Name}'s completed sales {when}: {Peso(b.Sales)} from {Plural(b.Orders, "sale")}.",
                        $"Added up {before}: {Peso(b.PreviousSales)} from {Plural(b.PreviousOrders, "sale")}.",
                        $"That is {Pct(drop)}% less, at or above the {Pct(BranchDropShare)}% this card needs.",
                    ],
                    Numbers = new() { ["percent"] = Pct(drop) },
                    Records = [],
                    Action = new ProbeAction("Open Sales Reports", "/manager/reports"),
                    NextStep = $"Open the Sales Report for {b.Name} and compare its days and products with {before}.",
                    LocationId = b.LocationId,
                });
            }
        }

        var refunds = facts.Refunds;
        if (refunds.Sold > 0)
        {
            var average = (decimal)refunds.Refunded / refunds.Sold;
            var worst = refunds.Variations
                .Where(p => p.Sold > 0 && p.Refunded >= RefundMinUnits)
                .Select(p => (p, share: (decimal)p.Refunded / p.Sold))
                .Where(x => x.share >= RefundFloorShare && x.share >= average * RefundFactor)
                .OrderByDescending(x => x.share).ThenByDescending(x => x.p.Refunded).ThenBy(x => x.p.Name, StringComparer.Ordinal)
                .Take(RefundMaxCards);
            foreach (var (p, share) in worst)
            {
                var (confidence, reason) = ConfidenceFor(p.Sold);
                int? times = average > 0 ? (int)Math.Round(share / average, MidpointRounding.AwayFromZero) : null;
                output.Add(new ProbeInsight
                {
                    Key = $"refunds:{scope.Key}:{p.VariationId}",
                    Category = "refunds",
                    Priority = average > 0 && share >= average * RefundHighFactor ? "high" : "watch",
                    Confidence = confidence,
                    ConfidenceReason = reason,
                    Headline = $"{p.Name} has a high refund rate: {Pct(share)}%",
                    BasedOn = $"{p.Refunded} of {p.Sold} sold came back; the {(scope.IsAll ? "company" : "branch")} average is {Pct(average)}%",
                    Steps =
                    [
                        $"Counted the units sold and the units in refund requests for each product {when}.",
                        $"Overall, {Pct(average)}% came back.",
                        $"{p.Name} had {p.Refunded} of {p.Sold} come back ({Pct(share)}%){(times is { } t ? $", about {t} times the average" : string.Empty)}.",
                    ],
                    Numbers = new() { ["percent"] = Pct(share), ["refunded"] = p.Refunded },
                    Records = p.RefundIds.Take(MaxRecords).Select(id => new ProbeRecordRef("refund", id)).ToList(),
                    Action = new ProbeAction("Open Order Management", "/order-management"),
                    NextStep = $"Read the refund reasons for {p.Name}, and check its batch, storage and packing.",
                    LocationId = scope.LocationId,
                });
            }
        }

        var unpaid = facts.Unpaid;
        if (unpaid.Orders > 0)
        {
            output.Add(new ProbeInsight
            {
                Key = $"payments:unpaid:{scope.Key}",
                Category = "payments",
                Priority = unpaid.Orders >= UnpaidHighOrders ? "high" : "watch",
                Confidence = "high",
                ConfidenceReason = "High because it comes from each order's own payment status.",
                Headline = $"{Plural(unpaid.Orders, "GCash or bank transfer order")} still unpaid after {UnpaidHours} hours",
                BasedOn = $"Worth {Peso(unpaid.Value)}, placed more than {UnpaidHours} hours ago and not cancelled",
                Steps =
                [
                    "Listed the GCash and bank transfer orders whose payment is still pending.",
                    $"Kept the {Plural(unpaid.Orders, "order")} placed more than {UnpaidHours} hours ago that are not cancelled or voided.",
                ],
                Numbers = new() { ["orders"] = unpaid.Orders },
                Records = unpaid.OrderIds.Take(MaxRecords).Select(id => new ProbeRecordRef("order", id)).ToList(),
                Action = new ProbeAction("Open Order Management", "/order-management"),
                NextStep = "Check each payment against the GCash wallet or bank, and follow up with the customer before releasing goods.",
                LocationId = scope.LocationId,
            });
        }

        var losses = facts.Losses;
        if (losses.Value >= LossMinPesos && losses.PreviousValue >= 0 &&
            (losses.PreviousValue == 0 || (losses.Value - losses.PreviousValue) / losses.PreviousValue >= LossRiseShare))
        {
            var high = losses.PreviousValue > 0 && losses.Value >= losses.PreviousValue * 2;
            var (confidence, reason) = ConfidenceFor(losses.Count);
            output.Add(new ProbeInsight
            {
                Key = $"losses:{scope.Key}",
                Category = "losses",
                Priority = high ? "high" : "watch",
                Confidence = confidence,
                ConfidenceReason = reason,
                Headline = $"Stock losses rose to {Peso(losses.Value)}",
                BasedOn = $"From {Peso(losses.PreviousValue)} in {before}; most were {losses.TopReason.ToLowerInvariant()}",
                Steps =
                [
                    $"Added up the stock losses and damage recorded {when}, at selling price: {Peso(losses.Value)} from {Plural(losses.Count, "record")}.",
                    $"Added up {before}: {Peso(losses.PreviousValue)}.",
                    $"The most common reason was {losses.TopReason.ToLowerInvariant()}.",
                ],
                Numbers = new() { ["pesos"] = (int)Math.Round(losses.Value, MidpointRounding.AwayFromZero) },
                Records = losses.AdjustmentIds.Take(MaxRecords).Select(id => new ProbeRecordRef("adjustment", id)).ToList(),
                Action = new ProbeAction("Open Stock Management", "/stock-management?tab=losses"),
                NextStep = losses.TopReason is "Expired" or "Spoiled"
                    ? "Check how much each branch orders against what it sells, and sell the oldest stock first."
                    : "Check how stock is handled and stored, and talk to the team about the damaged items.",
                LocationId = scope.LocationId,
            });
        }

        if (facts.GrossSales > 0 && facts.PreviousGrossSales > 0)
        {
            var share = facts.SeniorPwdDiscount / facts.GrossSales;
            var previous = facts.PreviousSeniorPwdDiscount / facts.PreviousGrossSales;
            var rise = Pct(share) - Pct(previous);
            if (rise >= DiscountRisePoints)
            {
                var (confidence, reason) = ConfidenceFor(facts.Orders);
                output.Add(new ProbeInsight
                {
                    Key = $"discounts:{scope.Key}",
                    Category = "discounts",
                    Priority = rise >= DiscountWatchPoints ? "watch" : "info",
                    Confidence = confidence,
                    ConfidenceReason = reason,
                    Headline = $"Senior/PWD discounts are {Pct(share)}% of sales",
                    BasedOn = $"{Peso(facts.SeniorPwdDiscount)} off {Peso(facts.GrossSales)} gross sales, up from {Pct(previous)}% in {before}",
                    Steps =
                    [
                        $"Added up the Senior/PWD discounts given in completed sales {when}: {Peso(facts.SeniorPwdDiscount)}.",
                        $"That is {Pct(share)}% of gross sales, up from {Pct(previous)}% in {before}.",
                        $"It rose {rise} points, at or above the {DiscountRisePoints} this card needs.",
                    ],
                    Numbers = new() { ["points"] = rise },
                    Records = facts.DiscountOrderIds.Take(MaxRecords).Select(id => new ProbeRecordRef("order", id)).ToList(),
                    Action = new ProbeAction("Open Sales Reports", "/manager/reports"),
                    NextStep = "Check that each discounted sale has its Senior/PWD ID recorded, and that the allowance rules were followed.",
                    LocationId = scope.LocationId,
                });
            }
        }

        var rank = new Dictionary<string, int> { ["high"] = 0, ["watch"] = 1, ["info"] = 2 };
        return output.OrderBy(i => rank[i.Priority]).ThenBy(i => i.Key, StringComparer.Ordinal).ToList();
    }

    public static ProbeStats BuildStats(ProbeFacts facts)
    {
        var before = Before(facts.Days);
        int? change = facts.PreviousSales > 0 ? (int)Math.Round((facts.Sales - facts.PreviousSales) / facts.PreviousSales * 100, MidpointRounding.AwayFromZero) : null;
        int? orderChange = facts.PreviousOrders > 0 ? (int)Math.Round((decimal)(facts.Orders - facts.PreviousOrders) / facts.PreviousOrders * 100, MidpointRounding.AwayFromZero) : null;
        var firstStock = facts.Stock.Where(s => s.UnitsSold > 0 && s.DaysLeft <= StockDaysLeft).OrderBy(s => s.DaysLeft).FirstOrDefault();
        var stockWatch = facts.Stock.Count(s => s.UnitsSold > 0 && s.DaysLeft <= StockDaysLeft);
        return new ProbeStats
        {
            Sales = new ProbeStat(facts.Sales, change is null ? $"None in {before}" : $"{Signed(change.Value)}% vs {before}", Tone(change)),
            Orders = new ProbeStat(facts.Orders, orderChange is null ? $"None in {before}" : $"{Signed(orderChange.Value)}% vs {before}", Tone(orderChange)),
            Refunds = new ProbeStat(facts.Refunds.Requests, facts.Refunds.Sold > 0 ? $"{Pct((decimal)facts.Refunds.Refunded / facts.Refunds.Sold)}% of units sold" : "No sales yet", null),
            Losses = new ProbeStat(facts.Losses.Value, facts.Losses.PreviousValue > 0 || facts.Losses.Value > 0 ? $"{Peso(facts.Losses.PreviousValue)} in {before}" : "None recorded",
                facts.Losses.Value > facts.Losses.PreviousValue && facts.Losses.Value >= LossMinPesos ? "warn" : null),
            StockWatch = new ProbeStat(stockWatch, firstStock is null ? "Nothing running low" : firstStock.Available <= 0 ? $"{firstStock.Name} is out" : $"{firstStock.Name} in ~{Plural(firstStock.DaysLeft, "day")}", stockWatch > 0 ? "warn" : null),
        };
    }

    /// <summary>A larger number is worse; only a worse one brings back a dismissed card.</summary>
    public static bool Worsened(IReadOnlyDictionary<string, int> current, IReadOnlyDictionary<string, int> seen) =>
        current.Any(kv => kv.Value > (seen.TryGetValue(kv.Key, out var s) ? s : kv.Value));

    public static string Before(int days) => days == 7 ? "the previous week" : "the previous 30 days";

    public static int Pct(decimal share) => (int)Math.Round(share * 100, MidpointRounding.AwayFromZero);

    public static string Peso(decimal pesos) => "₱" + Math.Round(pesos, MidpointRounding.AwayFromZero).ToString("N0", CultureInfo.GetCultureInfo("en-PH"));

    public static string Plural(int n, string one) => $"{n} {(n == 1 ? one : PluralWord(one))}";

    private static string PluralWord(string one) => one.EndsWith("y", StringComparison.Ordinal) && !one.EndsWith("ay", StringComparison.Ordinal) ? one[..^1] + "ies" : one + "s";

    private static string Num(decimal value) => value >= 10 ? Math.Round(value).ToString(CultureInfo.InvariantCulture) : Math.Round(value, 1).ToString("0.#", CultureInfo.InvariantCulture);

    private static decimal Drop(decimal now, decimal before) => before > 0 ? (before - now) / before : 0;

    private static string Signed(int value) => value >= 0 ? $"+{value}" : value.ToString(CultureInfo.InvariantCulture);

    private static string? Tone(int? change) => change is null or 0 ? null : change > 0 ? "up" : "down";

    public static string Slug(string text) => Regex.Replace(text.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
}
