using Api.Contracts.Analytics;
using Applications.Interfaces;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;
using Api.Middlewares;

namespace Applications.Services;

/// <summary>Drawer totals per starting-cash entry, by the Money Audit's rules (see ShiftCashCalculator).</summary>
public delegate Task<Dictionary<int, ShiftCashTotals>> ShiftTotalsLoader(
    IReadOnlyCollection<int> entryIds, DateTime asOf, CancellationToken cancellationToken);

public partial class AnalyticsService : IAnalyticsService
{
    private readonly PosDbContext _db;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ShiftTotalsLoader _shiftTotals;
    private readonly ReportSettings _settings;

    public AnalyticsService(
        PosDbContext db,
        IHttpContextAccessor httpContextAccessor,
        ShiftTotalsLoader? shiftTotals = null,
        ReportSettings? settings = null)
    {
        _db = db;
        _httpContextAccessor = httpContextAccessor;
        _settings = settings ?? ReportSettings.Default;
        _shiftTotals = shiftTotals ?? ((ids, asOf, ct) => ShiftCashCalculator.CalculateAsync(db, ids, asOf, ct));
    }

    // ────────────────────────────────────────────────────
    // Company sales report: gross sales − sales discounts − sales returns = net sales.
    // • A sale is recognised when it was completed (the goods handed over or delivered),
    //   not when the order was placed.
    // • A return is recognised on the day the refund was approved. A refund of a sale from an
    //   earlier period lowers the period it was approved in, and is shown as such.
    // • Company policy: a refund request reduces sales only once approved. Requests still
    //   waiting for a decision are shown as a note (pending refunds) and never deducted;
    //   a rejected request never touches sales.
    // • Other income, below net sales: a downpayment kept on a cancelled order, and change a
    //   customer let the store keep.
    // • Stock losses are a separate disclosure at selling price, never deducted from sales.
    // ────────────────────────────────────────────────────

    // A sale stays a sale once refunded; the refund is reported as a return.
    private static readonly string[] SaleStatuses = { "Completed", "Refund Requested", "Refunded" };

    // Periods longer than this are trended by month instead of by day.
    private const int MaxDailyTrendDays = 62;

    // One sold or returned order line, already labelled for every breakdown.
    private sealed record SalesFact(
        DateTime At,
        string Branch,
        string Channel,
        string Payment,
        int VariationId,
        string Sku,
        string ProductName,
        string VariationName,
        int? OrderId,
        string? RefundKey,
        int Units,
        int UnitsReturned,
        decimal Gross,
        decimal Discount,
        decimal Returns,
        // System loss facts only: units written off, their value and why.
        int UnitsLost = 0,
        decimal LossValue = 0,
        string? LossKey = null,
        string? LossReason = null,
        int? LocationId = null,
        // Returns only: when the refunded sale was made (to spot refunds of earlier periods' sales).
        DateTime? SaleAt = null,
        // Other income: a cancelled order's forfeited (non-refundable) downpayment, or change a
        // customer let the store keep (see OtherIncomeSources).
        decimal OtherIncome = 0,
        string? OtherIncomeSource = null,
        // System losses only: where the loss came from (see LossSources).
        string? LossSource = null,
        // The product's category ("" for other income).
        string Category = "",
        // Who rang up the sale (Order.SubmittedBy); a return keeps the original sale's employee.
        int? StaffId = null)
    {
        public bool IsLoss => LossKey != null;
        public bool IsOtherIncome => OtherIncome != 0;
    }

    // What other income came from.
    private static class OtherIncomeSources
    {
        public const string ForfeitedDeposit = "Forfeited deposit";
        public const string KeptChange = "Kept change";
    }

    // Where a system loss came from, in the order the report lists them.
    private static class LossSources
    {
        public const string Recorded = "Recorded by a manager";
        public const string Refunded = "Refunded as unsellable";
        public const string Delivery = "Damaged on delivery";
        public static readonly string[] Order = [Recorded, Refunded, Delivery];
    }

    // One refund request line as the pending-refunds roll-forward needs it.
    private sealed record PendingLine(
        int OrderId, string OrderNumber, int? LocationId, string Branch, string Reason,
        DateTime RequestedAt, DateTime? DecidedAt, string Status, decimal Amount);

    public async Task<SalesReportDto> GetSalesReportAsync(AnalyticsFilterDto filter, CancellationToken cancellationToken = default)
    {
        var report = new SalesReportDto
        {
            PeriodFrom = filter.DateFrom,
            PeriodTo = filter.DateTo,
            GeneratedAt = DateTime.UtcNow,
        };

        EnsureSummaryFilters(filter);
        var facts = ApplyFilters(await LoadSalesFactsAsync(filter.LocationId, filter.DateFrom, filter.DateTo, cancellationToken), filter);
        report.Current = Totals(facts);

        if (filter.DateFrom.HasValue)
        {
            report.Current.ReturnsOfEarlierSales = ReturnsOfEarlierSales(facts, filter.DateFrom.Value);

            // Compared like for like (see ComparisonPeriod): month-to-date with the same days of
            // last month, other ranges with the days just before them.
            var now = DateTime.UtcNow;
            var from = ManilaDate(filter.DateFrom.Value);
            var to = ManilaDate(filter.DateTo ?? now);
            var (previousFrom, previousTo) = ComparisonPeriod.Of(from, to);
            report.PreviousFrom = ManilaMidnight(previousFrom);
            report.PreviousTo = ManilaMidnight(previousTo.AddDays(1)).AddMilliseconds(-1);
            // A period still in progress is compared up to the matching moment, as on the dashboard.
            var today = ManilaDate(now);
            if ((filter.DateTo ?? now) >= now && filter.DateFrom.Value <= now)
            {
                var matchingNow = ManilaMidnight(ComparisonPeriod.Match(today, from, to)) + (now - ManilaMidnight(today));
                if (matchingNow < report.PreviousTo) report.PreviousTo = matchingNow;
            }
            var previousFacts = ApplyFilters(await LoadSalesFactsAsync(filter.LocationId, report.PreviousFrom, report.PreviousTo, cancellationToken), filter);
            report.Previous = Totals(previousFacts);
            report.Previous.ReturnsOfEarlierSales = ReturnsOfEarlierSales(previousFacts, report.PreviousFrom.Value);
        }

        var requests = await LoadPendingLinesAsync(filter.LocationId, filter.DateTo ?? report.GeneratedAt, cancellationToken);
        report.PendingRefunds = RollForward(requests, filter.DateFrom, filter.DateTo ?? report.GeneratedAt);

        var net = report.Current.NetSales;
        report.ByBranch = Lines(facts, f => f.Branch, net);
        // A write-off has no sales channel or payment, so it stays out of those breakdowns.
        var saleFacts = facts.Where(f => !f.IsLoss).ToList();
        report.ByChannel = Lines(saleFacts, f => f.Channel, net);
        report.ByPaymentMethod = Lines(saleFacts, f => f.Payment, net);

        var lossFacts = facts.Where(f => f.IsLoss).ToList();
        report.ByLossReason = lossFacts
            .GroupBy(f => new { Source = f.LossSource ?? LossSources.Recorded, Reason = f.LossReason ?? "Other" })
            .Select(g => new SalesReportLossLineDto
            {
                Source = g.Key.Source,
                Label = g.Key.Reason,
                LossCount = g.Select(f => f.LossKey).Distinct().Count(),
                UnitsLost = g.Sum(f => f.UnitsLost),
                SystemLosses = g.Sum(f => f.LossValue),
                Share = SharePercent(g.Sum(f => f.LossValue), report.Current.SystemLosses),
            })
            .OrderBy(l => Array.IndexOf(LossSources.Order, l.Source))
            .ThenByDescending(l => l.SystemLosses)
            .ThenBy(l => l.Label)
            .ToList();

        report.ByProduct = Products(facts, report.Current.GrossSales);

        // Trend: every day (or month) of the period, including ones with no sales.
        var trendTo = filter.DateTo ?? DateTime.UtcNow;
        var daily = filter.DateFrom.HasValue && (trendTo - filter.DateFrom.Value).TotalDays <= MaxDailyTrendDays;
        report.TrendGranularity = daily ? "day" : "month";
        string PeriodKey(DateTime utc) => ToManila(utc).ToString(daily ? "yyyy-MM-dd" : "yyyy-MM");

        var trend = Lines(facts, f => PeriodKey(f.At), net).ToDictionary(l => l.Label);
        if (filter.DateFrom.HasValue)
        {
            var cursor = ToManila(filter.DateFrom.Value).Date;
            var last = ToManila(trendTo).Date;
            while (cursor <= last)
            {
                var key = cursor.ToString(daily ? "yyyy-MM-dd" : "yyyy-MM");
                trend.TryAdd(key, new SalesReportLineDto { Label = key });
                cursor = daily ? cursor.AddDays(1) : cursor.AddMonths(1);
            }
        }
        report.Trend = trend.Values.OrderBy(l => l.Label).ToList();

        report.Fingerprint = Applications.SalesReportSubmissions.SalesReportFingerprint.Of(
            report, AllowedLocations(filter.LocationId));
        return report;
    }

    // While one report is being built from others (the Retail Overview), the sales facts each of
    // them reads, by branch and period, so the same period is read once. Null otherwise: every
    // other load reads afresh, so a report loaded again after a change shows the change.
    private Dictionary<(int?, DateTime?, DateTime?), List<SalesFact>>? _factsRead;

    // Callers filter or group the list but never change it, so one build can share a read.
    private async Task<List<SalesFact>> LoadSalesFactsAsync(int? locationId, DateTime? from, DateTime? to, CancellationToken cancellationToken = default)
    {
        if (_factsRead == null) return await ReadSalesFactsAsync(locationId, from, to, cancellationToken);
        if (_factsRead.TryGetValue((locationId, from, to), out var read)) return read;
        read = await ReadSalesFactsAsync(locationId, from, to, cancellationToken);
        _factsRead[(locationId, from, to)] = read;
        return read;
    }

    // One order line as the report needs it: no tracked entities, only the columns used.
    private sealed class OrderLine
    {
        public int VariationId { get; init; }
        public int Quantity { get; init; }
        public decimal UnitPrice { get; init; }
        public decimal Subtotal { get; init; }
        public decimal? SeniorPwdDiscount { get; init; }
        public string? Sku { get; init; }
        public string? VariationName { get; init; }
        public string? ProductName { get; init; }
        public string? ProductCategory { get; init; }
    }

    // One sold or refunded order with its lines; SaleAt is when its sale was recognised.
    private sealed class OrderRow
    {
        public int OrderId { get; init; }
        public DateTime SaleAt { get; init; }
        public DateTime? ApprovedAt { get; init; }
        public Domains.Entities.Location? Location { get; init; }
        public int? LocationId { get; init; }
        public string? OrderSource { get; init; }
        public string? OrderType { get; init; }
        public string? PaymentMethod { get; init; }
        public int? SubmittedBy { get; init; }
        public decimal? KeptChange { get; init; }
        public string? SeniorPwdId { get; init; }
        public string? SeniorPwdDiscountKind { get; init; }
        public List<OrderLine> Lines { get; init; } = new();
    }

    // Orders with their lines in one command, kept to those whose sale was recognised in
    // [saleFrom, saleTo] when either bound is given.
    private static IQueryable<OrderRow> OrderRows(IQueryable<Domains.Entities.Order> orders, DateTime? saleFrom = null, DateTime? saleTo = null)
    {
        var timed = orders.Select(o => new
        {
            Order = o,
            // When the sale is recognised: the first time the order became Completed (the goods
            // handed over or delivered). Orders created already completed (walk-in checkout) have no
            // history row, so their creation time. Not Order.ApprovedAt: approving a refund overwrites it.
            SaleAt = o.StatusHistory.Where(h => h.NewStatus == "Completed").Min(h => (DateTime?)h.CreatedAt) ?? o.CreatedAt,
        });
        if (saleFrom.HasValue) timed = timed.Where(x => x.SaleAt >= saleFrom.Value);
        if (saleTo.HasValue) timed = timed.Where(x => x.SaleAt <= saleTo.Value);
        return timed.Select(x => new OrderRow
        {
            OrderId = x.Order.OrderId,
            SaleAt = x.SaleAt,
            ApprovedAt = x.Order.ApprovedAt,
            Location = x.Order.Location,
            LocationId = x.Order.LocationId,
            OrderSource = x.Order.OrderSource,
            OrderType = x.Order.OrderType,
            PaymentMethod = x.Order.PaymentMethod,
            SubmittedBy = x.Order.SubmittedBy,
            KeptChange = x.Order.KeptChange,
            SeniorPwdId = x.Order.SeniorPwdId,
            SeniorPwdDiscountKind = x.Order.SeniorPwdDiscountKind,
            Lines = x.Order.OrderItems.Select(i => new OrderLine
            {
                VariationId = i.VariationId,
                Quantity = i.Quantity,
                UnitPrice = i.UnitPrice,
                Subtotal = i.Subtotal,
                SeniorPwdDiscount = i.SeniorPwdDiscount,
                Sku = i.ProductVariation!.Sku,
                VariationName = i.ProductVariation.VariationName,
                ProductName = i.ProductVariation.Product!.ProductName,
                ProductCategory = i.ProductVariation.Product.ProductCategory,
            }).ToList(),
        });
    }

    private async Task<List<SalesFact>> ReadSalesFactsAsync(int? locationId, DateTime? from, DateTime? to, CancellationToken cancellationToken)
    {
        var scoped = ScopeToLocations(_db.Orders.AsNoTracking(), locationId);

        // A sale counts in the period it was completed in: its first Completed status, else its
        // creation time (see OrderRows). That time is worked out per order, so the orders are first
        // narrowed to those that could qualify: created in the period, or with a Completed status
        // in it. The exact time is then checked on that short list.
        var saleQuery = scoped.Where(o => SaleStatuses.Contains(o.OrderStatus));
        if (from.HasValue && to.HasValue)
        {
            var (start, end) = (from.Value, to.Value);
            saleQuery = saleQuery.Where(o => (o.CreatedAt >= start && o.CreatedAt <= end)
                || o.StatusHistory.Any(h => h.NewStatus == "Completed" && h.CreatedAt >= start && h.CreatedAt <= end));
        }
        else if (from.HasValue)
        {
            var start = from.Value;
            saleQuery = saleQuery.Where(o => o.CreatedAt >= start
                || o.StatusHistory.Any(h => h.NewStatus == "Completed" && h.CreatedAt >= start));
        }
        else if (to.HasValue)
        {
            var end = to.Value;
            saleQuery = saleQuery.Where(o => o.CreatedAt <= end
                || o.StatusHistory.Any(h => h.NewStatus == "Completed" && h.CreatedAt <= end));
        }
        // One command: each order with its lines, item names and branch.
        var sales = await OrderRows(saleQuery, from, to).ToListAsync(cancellationToken);

        // Whole-order refunds (the order was marked Refunded without per-item refund requests).
        var orderRefundQuery = scoped.Where(o => o.OrderStatus == "Refunded"
            && o.ApprovedAt.HasValue
            && !_db.RefundRequests.Any(r => r.OrderId == o.OrderId && r.Status == "Approved"));
        if (from.HasValue) orderRefundQuery = orderRefundQuery.Where(o => o.ApprovedAt >= from.Value);
        if (to.HasValue) orderRefundQuery = orderRefundQuery.Where(o => o.ApprovedAt <= to.Value);
        var orderRefunds = await OrderRows(orderRefundQuery).ToListAsync(cancellationToken);

        // Approved refund requests: a return on the day the refund was approved.
        var refundLines =
            from refund in _db.RefundRequests.AsNoTracking()
            join order in scoped on refund.OrderId equals order.OrderId
            where refund.Status == "Approved"
            select new
            {
                refund.RefundRequestId,
                refund.OrderId,
                refund.CreatedAt,
                // Older approvals without a decision time use their approval time.
                At = refund.DecidedAt ?? refund.ApprovedAt ?? refund.UpdatedAt,
                // When the refunded sale was recognised (as in OrderRows).
                SaleAt = order.StatusHistory.Where(h => h.NewStatus == "Completed").Min(h => (DateTime?)h.CreatedAt) ?? order.CreatedAt,
                refund.QuantityToReturn,
                refund.RefundAmount,
                order.OrderType,
                order.OrderSource,
                order.PaymentMethod,
                order.Location,
                refund.VariationId,
                Sku = refund.Variation!.Sku,
                refund.Variation.VariationName,
                refund.Variation.Product.ProductName,
                refund.Variation.Product.ProductCategory,
                order.SubmittedBy,
            };

        if (from.HasValue) refundLines = refundLines.Where(r => r.At >= from.Value);
        if (to.HasValue) refundLines = refundLines.Where(r => r.At <= to.Value);
        var itemRefunds = await refundLines.ToListAsync(cancellationToken);

        // Cancelled institutional orders whose GCash downpayment was kept (non-refundable).
        // No goods were sold (stock went back), so the amount is other income on the day of
        // cancellation: never gross sales, net sales, a transaction or a product.
        var forfeitQuery = scoped.Where(o => o.OrderStatus == "Cancelled"
            && o.PaymentStatus == "Forfeited"
            && o.ApprovedAt.HasValue);
        if (from.HasValue) forfeitQuery = forfeitQuery.Where(o => o.ApprovedAt >= from.Value);
        if (to.HasValue) forfeitQuery = forfeitQuery.Where(o => o.ApprovedAt <= to.Value);
        var forfeits = await forfeitQuery
            .Select(o => new
            {
                o.OrderId,
                At = o.ApprovedAt!.Value,
                o.Location,
                o.OrderSource,
                o.OrderType,
                o.PaymentMethod,
                Kept = o.Payments.Where(p => p.PaymentStatus == "Success").Sum(p => (decimal?)p.AmountPaid) ?? 0,
            })
            .ToListAsync(cancellationToken);

        // System losses: stock a manager wrote off as unsellable, on the day it was recorded,
        // valued at the selling price kept with the loss.
        var lossQuery = ScopeToLocations(_db.StockAdjustments.AsNoTracking(), locationId)
            .Where(a => a.AdjustmentType == InventoryService.StockLossType && a.Status == "Approved");
        if (from.HasValue) lossQuery = lossQuery.Where(a => a.CreatedAt >= from.Value);
        if (to.HasValue) lossQuery = lossQuery.Where(a => a.CreatedAt <= to.Value);
        var losses = await lossQuery
            .Select(a => new
            {
                a.AdjustmentId,
                a.CreatedAt,
                a.Location,
                a.VariationId,
                a.Variation!.Sku,
                a.Variation.VariationName,
                a.Variation.Product.ProductName,
                a.Variation.Product.ProductCategory,
                a.Quantity,
                a.UnitPrice,
                a.LossReason,
            })
            .ToListAsync(cancellationToken);

        var facts = new List<SalesFact>();

        foreach (var loss in losses)
        {
            var units = Math.Abs(loss.Quantity);
            facts.Add(new SalesFact(
                loss.CreatedAt, BranchLabel(loss.Location), string.Empty, string.Empty, loss.VariationId,
                loss.Sku ?? string.Empty, loss.ProductName ?? "Unknown", loss.VariationName ?? "Unknown",
                null, null, 0, 0, 0, 0, 0,
                UnitsLost: units,
                LossValue: (loss.UnitPrice ?? 0) * units,
                LossKey: $"loss-{loss.AdjustmentId}",
                LossReason: loss.LossReason ?? "Other",
                LocationId: loss.Location?.LocationId,
                LossSource: LossSources.Recorded,
                Category: loss.ProductCategory ?? string.Empty));
        }

        // Refunded goods that couldn't be resold: written off when the refund was approved,
        // valued at the price the customer paid for them.
        var allowed = AllowedLocations(locationId);
        var refundLossQuery = _db.StockMovements.AsNoTracking()
            .Where(m => m.MovementType == "Loss" && m.OrderId.HasValue);
        if (allowed != null) refundLossQuery = refundLossQuery.Where(m => allowed.Contains(m.LocationId));
        if (from.HasValue) refundLossQuery = refundLossQuery.Where(m => m.OccurredAt >= from.Value);
        if (to.HasValue) refundLossQuery = refundLossQuery.Where(m => m.OccurredAt <= to.Value);
        var refundLosses = await refundLossQuery
            .Select(m => new
            {
                m.StockMovementId,
                m.OccurredAt,
                m.Location,
                m.VariationId,
                m.Variation!.Sku,
                m.Variation.VariationName,
                m.Variation.Product.ProductName,
                m.Variation.Product.ProductCategory,
                m.QuantityDelta,
                m.Notes,
                UnitPrice = _db.OrderItems
                    .Where(i => i.OrderId == m.OrderId && i.VariationId == m.VariationId)
                    .Select(i => (decimal?)i.UnitPrice)
                    .FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);
        foreach (var loss in refundLosses)
        {
            var units = Math.Abs(loss.QuantityDelta);
            facts.Add(new SalesFact(
                loss.OccurredAt, BranchLabel(loss.Location), string.Empty, string.Empty, loss.VariationId,
                loss.Sku ?? string.Empty, loss.ProductName ?? "Unknown", loss.VariationName ?? "Unknown",
                null, null, 0, 0, 0, 0, 0,
                UnitsLost: units,
                LossValue: (loss.UnitPrice ?? 0) * units,
                LossKey: $"refund-loss-{loss.StockMovementId}",
                LossReason: RefundLossReason(loss.Notes),
                LocationId: loss.Location?.LocationId,
                LossSource: LossSources.Refunded,
                Category: loss.ProductCategory ?? string.Empty));
        }

        // Units reported damaged when a delivery was received: they never went into stock.
        // Valued at the selling price in effect on the day the delivery was received.
        var deliveryQuery = _db.StockTransferItems.AsNoTracking()
            .Where(i => i.DamagedQuantity > 0 && i.ResolvedVariationId.HasValue
                && i.Transfer!.Status == "Completed" && i.Transfer.ReceivedAt.HasValue);
        if (from.HasValue) deliveryQuery = deliveryQuery.Where(i => i.Transfer!.ReceivedAt >= from.Value);
        if (to.HasValue) deliveryQuery = deliveryQuery.Where(i => i.Transfer!.ReceivedAt <= to.Value);
        var damaged = (await deliveryQuery
            .Select(i => new
            {
                i.Id,
                i.TransferId,
                ReceivedAt = i.Transfer!.ReceivedAt!.Value,
                i.Transfer.DestinationBranchId,
                VariationId = i.ResolvedVariationId!.Value,
                i.DamagedQuantity,
            })
            .ToListAsync(cancellationToken))
            .Select(i => new { Item = i, LocationId = int.TryParse(i.DestinationBranchId, out var id) ? id : (int?)null })
            .Where(i => i.LocationId.HasValue && (allowed == null || allowed.Contains(i.LocationId.Value)))
            .ToList();
        if (damaged.Count > 0)
        {
            var variationIds = damaged.Select(d => d.Item.VariationId).Distinct().ToList();
            var locationIds = damaged.Select(d => d.LocationId!.Value).Distinct().ToList();
            var variations = await _db.ProductVariations.AsNoTracking()
                .Where(v => variationIds.Contains(v.VariationId))
                .Select(v => new { v.VariationId, v.Sku, v.VariationName, v.Product.ProductName, v.Product.ProductCategory })
                .ToDictionaryAsync(v => v.VariationId, cancellationToken);
            var prices = await _db.ProductPrices.AsNoTracking()
                .Where(p => variationIds.Contains(p.VariationId) && p.Price > 0)
                .Select(p => new { p.VariationId, p.Price, p.EffectiveFrom, p.IsActive })
                .ToListAsync(cancellationToken);
            var places = await _db.Locations.AsNoTracking()
                .Where(l => locationIds.Contains(l.LocationId))
                .ToDictionaryAsync(l => l.LocationId, cancellationToken);

            foreach (var d in damaged)
            {
                var price = prices
                    .Where(p => p.VariationId == d.Item.VariationId && p.EffectiveFrom <= d.Item.ReceivedAt)
                    .OrderByDescending(p => p.EffectiveFrom)
                    .Select(p => (decimal?)p.Price)
                    .FirstOrDefault()
                    ?? prices.Where(p => p.VariationId == d.Item.VariationId && p.IsActive)
                        .OrderByDescending(p => p.EffectiveFrom)
                        .Select(p => (decimal?)p.Price)
                        .FirstOrDefault()
                    ?? 0m;
                variations.TryGetValue(d.Item.VariationId, out var v);
                places.TryGetValue(d.LocationId!.Value, out var place);
                facts.Add(new SalesFact(
                    d.Item.ReceivedAt, BranchLabel(place), string.Empty, string.Empty, d.Item.VariationId,
                    v?.Sku ?? string.Empty, v?.ProductName ?? "Unknown", v?.VariationName ?? "Unknown",
                    null, null, 0, 0, 0, 0, 0,
                    UnitsLost: d.Item.DamagedQuantity,
                    LossValue: price * d.Item.DamagedQuantity,
                    LossKey: $"delivery-{d.Item.Id}",
                    LossReason: $"Delivery {d.Item.TransferId}",
                    LocationId: d.LocationId,
                    LossSource: LossSources.Delivery,
                    Category: v?.ProductCategory ?? string.Empty));
            }
        }

        foreach (var forfeit in forfeits.Where(f => f.Kept > 0))
        {
            facts.Add(new SalesFact(
                forfeit.At, BranchLabel(forfeit.Location), ChannelLabel(forfeit.OrderSource, forfeit.OrderType),
                PaymentLabel(forfeit.PaymentMethod), 0, string.Empty, "Forfeited downpayment", "Cancelled order",
                null, null, 0, 0, 0, 0, 0,
                LocationId: forfeit.Location?.LocationId,
                OtherIncome: forfeit.Kept,
                OtherIncomeSource: OtherIncomeSources.ForfeitedDeposit));
        }

        foreach (var order in sales)
        {
            // Change the customer let the store keep: other income on the day of the sale.
            if (order.KeptChange is > 0 and var kept)
                facts.Add(new SalesFact(
                    order.SaleAt, BranchLabel(order.Location), ChannelLabel(order.OrderSource, order.OrderType),
                    PaymentLabel(order.PaymentMethod), 0, string.Empty, "Kept change", "Change kept",
                    null, null, 0, 0, 0, 0, 0,
                    LocationId: order.LocationId,
                    OtherIncome: kept,
                    OtherIncomeSource: OtherIncomeSources.KeptChange,
                    StaffId: order.SubmittedBy));

            // Older Senior/PWD sales (before issue #17) stored the discounted price on every unit;
            // newer ones keep the shelf price and save the one-unit reduction, which is added back for gross.
            var legacyDiscounted = !string.IsNullOrWhiteSpace(order.SeniorPwdId) && order.SeniorPwdDiscountKind == null;
            foreach (var item in order.Lines)
            {
                // Legacy lines: recover the list price (price ÷ 1.12 × 0.80 at checkout) so the
                // discount shows as its own line.
                var gross = legacyDiscounted
                    ? Math.Round(item.UnitPrice * 1.12m / 0.80m, 2) * item.Quantity
                    : item.Subtotal + (item.SeniorPwdDiscount ?? 0m);
                facts.Add(new SalesFact(
                    order.SaleAt, BranchLabel(order.Location), ChannelLabel(order.OrderSource, order.OrderType),
                    PaymentLabel(order.PaymentMethod), item.VariationId,
                    item.Sku ?? string.Empty,
                    item.ProductName ?? "Unknown",
                    item.VariationName ?? "Unknown",
                    order.OrderId, null, item.Quantity, 0, gross, gross - item.Subtotal, 0,
                    LocationId: order.LocationId,
                    Category: item.ProductCategory ?? string.Empty,
                    StaffId: order.SubmittedBy));
            }
        }

        foreach (var order in orderRefunds)
        {
            foreach (var item in order.Lines)
            {
                facts.Add(new SalesFact(
                    order.ApprovedAt!.Value, BranchLabel(order.Location), ChannelLabel(order.OrderSource, order.OrderType),
                    PaymentLabel(order.PaymentMethod), item.VariationId,
                    item.Sku ?? string.Empty,
                    item.ProductName ?? "Unknown",
                    item.VariationName ?? "Unknown",
                    null, $"order-{order.OrderId}", 0, item.Quantity, 0, 0, item.Subtotal,
                    LocationId: order.LocationId,
                    SaleAt: order.SaleAt,
                    Category: item.ProductCategory ?? string.Empty,
                    StaffId: order.SubmittedBy));
            }
        }

        foreach (var refund in itemRefunds)
        {
            facts.Add(new SalesFact(
                refund.At, BranchLabel(refund.Location), ChannelLabel(refund.OrderSource, refund.OrderType),
                PaymentLabel(refund.PaymentMethod), refund.VariationId,
                refund.Sku ?? string.Empty, refund.ProductName ?? "Unknown", refund.VariationName ?? "Unknown",
                // Lines filed together are one refund.
                null, $"refund-{refund.OrderId}-{refund.CreatedAt.Ticks}", 0, refund.QuantityToReturn, 0, 0,
                refund.RefundAmount,
                LocationId: refund.Location?.LocationId,
                SaleAt: refund.SaleAt,
                Category: refund.ProductCategory ?? string.Empty,
                StaffId: refund.SubmittedBy));
        }

        return facts;
    }

    // Refunds approved in the period for sales made before it started.
    private static decimal ReturnsOfEarlierSales(IEnumerable<SalesFact> facts, DateTime periodFrom) =>
        facts.Where(f => f.Returns != 0 && f.SaleAt < periodFrom).Sum(f => f.Returns);

    // Refund requests filed up to `asOf`, with when (and how) they were decided, for the roll-forward.
    private async Task<List<PendingLine>> LoadPendingLinesAsync(int? locationId, DateTime asOf, CancellationToken cancellationToken = default)
    {
        var scoped = ScopeToLocations(_db.Orders.AsNoTracking(), locationId);
        var rows = await (
            from refund in _db.RefundRequests.AsNoTracking()
            join order in scoped on refund.OrderId equals order.OrderId
            where (refund.Status == "Pending" || refund.Status == "Approved" || refund.Status == "Rejected")
                && refund.CreatedAt <= asOf
            select new
            {
                refund.OrderId,
                order.OrderNumber,
                order.Location,
                refund.Reason,
                refund.CreatedAt,
                // Older decided rows without a decision time fall back to their last update.
                DecidedAt = refund.Status == "Pending" ? null : (refund.DecidedAt ?? refund.ApprovedAt ?? (DateTime?)refund.UpdatedAt),
                refund.Status,
                refund.RefundAmount,
            }).ToListAsync(cancellationToken);

        return rows.Select(r => new PendingLine(
                r.OrderId, r.OrderNumber ?? $"#{r.OrderId}", r.Location?.LocationId, BranchLabel(r.Location), r.Reason,
                r.CreatedAt, r.DecidedAt, r.Status, r.RefundAmount))
            .ToList();
    }

    // Refund requests waiting for a decision: pending at the start + filed − approved − rejected = pending at the end.
    private static SalesReportPendingRefundsDto RollForward(List<PendingLine> lines, DateTime? from, DateTime to)
    {
        bool OwedAt(PendingLine l, DateTime at, bool inclusive) =>
            (inclusive ? l.RequestedAt <= at : l.RequestedAt < at) &&
            (l.DecidedAt == null || (inclusive ? l.DecidedAt > at : l.DecidedAt >= at));
        bool DecidedIn(PendingLine l) => l.DecidedAt.HasValue && (!from.HasValue || l.DecidedAt >= from) && l.DecidedAt <= to;

        var open = lines.Where(l => OwedAt(l, to, inclusive: true)).ToList();
        return new SalesReportPendingRefundsDto
        {
            AsOf = to,
            Opening = from.HasValue ? lines.Where(l => OwedAt(l, from.Value, inclusive: false)).Sum(l => l.Amount) : 0,
            NewRequests = lines.Where(l => (!from.HasValue || l.RequestedAt >= from) && l.RequestedAt <= to).Sum(l => l.Amount),
            Approved = lines.Where(l => l.Status == "Approved" && DecidedIn(l)).Sum(l => l.Amount),
            Rejected = lines.Where(l => l.Status == "Rejected" && DecidedIn(l)).Sum(l => l.Amount),
            Closing = open.Sum(l => l.Amount),
            OpenRequests = open
                .GroupBy(l => new { l.OrderId, l.RequestedAt })
                .Select(g => new SalesReportOpenRefundDto
                {
                    OrderId = g.Key.OrderId,
                    OrderNumber = g.First().OrderNumber,
                    Branch = g.First().Branch,
                    Reason = g.First().Reason,
                    RequestedAt = g.Key.RequestedAt,
                    DaysOpen = Math.Max(0, (int)(ToManila(to).Date - ToManila(g.Key.RequestedAt).Date).TotalDays),
                    Amount = g.Sum(l => l.Amount),
                })
                .OrderBy(r => r.RequestedAt)
                .ToList(),
        };
    }

    // Everything the owner's dashboard shows about sales, on the Sales Report's rules,
    // so the two always agree.
    public async Task<NetSalesSummaryDto> GetNetSalesSummaryAsync(DateTime from, DateTime to, int? locationId, int topProducts = 5)
    {
        var facts = await LoadSalesFactsAsync(locationId, from, to);
        var saleFacts = facts.Where(f => !f.IsLoss).ToList();
        var requests = await LoadPendingLinesAsync(locationId, to);
        var pending = requests.Where(l => l.RequestedAt <= to && (l.DecidedAt == null || l.DecidedAt > to)).ToList();

        var summary = Fill(new NetSalesSummaryDto(), facts);
        summary.RefundsPending = pending.Sum(l => l.Amount);
        summary.RefundsPendingCount = pending.Select(l => (l.OrderId, l.RequestedAt)).Distinct().Count();
        summary.ByLocation = facts
            .Where(f => f.LocationId.HasValue)
            .GroupBy(f => f.LocationId!.Value)
            .ToDictionary(g => g.Key, g => Fill(new SalesReportTotalsDto(), g.ToList()));
        summary.ByChannel = saleFacts
            .GroupBy(f => f.Channel)
            .ToDictionary(g => g.Key, g => Fill(new SalesReportTotalsDto(), g.ToList()));
        summary.RefundsPendingByLocation = pending
            .Where(l => l.LocationId.HasValue)
            .GroupBy(l => l.LocationId!.Value)
            .ToDictionary(g => g.Key, g => g.Sum(l => l.Amount));
        summary.TopProducts = Products(saleFacts, summary.GrossSales)
            .Where(p => p.UnitsSold > 0)
            .Take(topProducts)
            .ToList();
        return summary;
    }

    private static SalesReportTotalsDto Totals(IEnumerable<SalesFact> facts) => Fill(new SalesReportTotalsDto(), facts.ToList());

    private static T Fill<T>(T totals, List<SalesFact> facts) where T : SalesReportTotalsDto
    {
        totals.GrossSales = facts.Sum(f => f.Gross);
        totals.Discounts = facts.Sum(f => f.Discount);
        totals.Returns = facts.Sum(f => f.Returns);
        totals.NetSales = totals.GrossSales - totals.Discounts - totals.Returns;
        totals.OtherIncome = facts.Sum(f => f.OtherIncome);
        totals.ForfeitedDeposits = facts.Where(f => f.OtherIncomeSource == OtherIncomeSources.ForfeitedDeposit).Sum(f => f.OtherIncome);
        totals.KeptChange = facts.Where(f => f.OtherIncomeSource == OtherIncomeSources.KeptChange).Sum(f => f.OtherIncome);
        totals.NetSalesAndOtherIncome = totals.NetSales + totals.OtherIncome;
        totals.Transactions = facts.Where(f => f.OrderId.HasValue).Select(f => f.OrderId).Distinct().Count();
        totals.UnitsSold = facts.Sum(f => f.Units);
        totals.RefundCount = facts.Where(f => f.RefundKey != null).Select(f => f.RefundKey).Distinct().Count();
        // What a sale was worth when it was made: later returns and other income are left out.
        totals.AverageTransaction = totals.Transactions > 0
            ? Math.Round((totals.GrossSales - totals.Discounts) / totals.Transactions, 2)
            : 0;
        // Unavailable (null), not zero, when there is no transaction to divide by.
        totals.AverageUnitsPerTransaction = totals.Transactions > 0
            ? Math.Round((decimal)totals.UnitsSold / totals.Transactions, 2)
            : null;
        totals.SystemLosses = facts.Sum(f => f.LossValue);
        totals.UnitsLost = facts.Sum(f => f.UnitsLost);
        totals.LossCount = facts.Where(f => f.IsLoss).Select(f => f.LossKey).Distinct().Count();
        return totals;
    }

    // Per product variation, best net sales first. Other income is not a product.
    private static List<SalesReportProductDto> Products(IEnumerable<SalesFact> facts, decimal grossTotal) =>
        facts
            .Where(f => !f.IsOtherIncome)
            .GroupBy(f => f.VariationId)
            .Select(g =>
            {
                var first = g.First();
                var gross = g.Sum(f => f.Gross);
                var discounts = g.Sum(f => f.Discount);
                var returns = g.Sum(f => f.Returns);
                var units = g.Sum(f => f.Units);
                return new SalesReportProductDto
                {
                    Sku = first.Sku,
                    ProductName = first.ProductName,
                    VariationName = first.VariationName,
                    UnitsSold = units,
                    UnitsReturned = g.Sum(f => f.UnitsReturned),
                    GrossSales = gross,
                    Discounts = discounts,
                    Returns = returns,
                    NetSales = gross - discounts - returns,
                    UnitsLost = g.Sum(f => f.UnitsLost),
                    SystemLosses = g.Sum(f => f.LossValue),
                    AverageUnitPrice = units > 0 ? Math.Round((gross - discounts) / units, 2) : 0,
                    // Sales mix: share of gross sales, which can't go negative or past 100%
                    // when a refund of an older sale lands in this period.
                    Share = SharePercent(gross, grossTotal),
                };
            })
            .OrderByDescending(p => p.NetSales)
            .ThenByDescending(p => p.SystemLosses)
            .ThenBy(p => p.ProductName)
            .ToList();

    private static List<SalesReportLineDto> Lines(List<SalesFact> facts, Func<SalesFact, string> key, decimal netTotal) =>
        facts
            .GroupBy(key)
            .Select(g =>
            {
                var line = Fill(new SalesReportLineDto { Label = g.Key }, g.ToList());
                line.Share = SharePercent(line.NetSales, netTotal);
                return line;
            })
            .OrderByDescending(l => l.NetSales)
            .ThenBy(l => l.Label)
            .ToList();

    private static decimal SharePercent(decimal part, decimal total) =>
        total != 0 ? Math.Round(part / total * 100, 1) : 0;

    // "Damaged/Expired (Unsellable)" from the refund reason saved on the loss movement.
    private static string RefundLossReason(string? notes) =>
        string.IsNullOrWhiteSpace(notes) || notes.StartsWith("System loss:", StringComparison.OrdinalIgnoreCase)
            ? "Unsellable return"
            : notes.Trim();

    // The branches the caller may see, narrowed to the requested one; null means every branch.
    private int[]? AllowedLocations(int? locationId)
    {
        var currentUser = _httpContextAccessor.HttpContext?.GetCurrentUser();
        if (currentUser is { IsSuperUser: false })
        {
            var mine = currentUser.LocationIds;
            return locationId.HasValue ? mine.Where(l => l == locationId.Value).ToArray() : mine;
        }
        return locationId.HasValue ? [locationId.Value] : null;
    }

    private static string BranchLabel(Domains.Entities.Location? location) =>
        location == null ? "Unassigned"
        : location.LocationType == "Commissary" ? $"{location.LocationName} (online orders)"
        : location.LocationName;

    // POS channels are Store/Walk-in, Bazaar and Institutional; Online only appears for
    // older e-commerce orders, if any are in the period.
    internal static string ChannelLabel(string? orderSource, string? orderType) =>
        orderSource == "Ecommerce" || orderType == "Online" ? "Online"
        : orderType == "Institutional" ? "Institutional"
        : orderType == "Bazaar" ? "Bazaar"
        : "Store/Walk-in";

    private static string PaymentLabel(string? method) => method switch
    {
        "BankTransfer" => "Bank transfer",
        "COD" => "Cash on delivery",
        null or "" => "Unspecified",
        _ => method,
    };

    // ────────────────────────────────────────────────────
    // Private helpers
    // ────────────────────────────────────────────────────

    private static DateTime ToManila(DateTime utc) => utc.AddHours(8);
    private static DateOnly ManilaDate(DateTime utc) => DateOnly.FromDateTime(ToManila(utc));
    private static DateTime ManilaMidnight(DateOnly date) =>
        DateTime.SpecifyKind(date.ToDateTime(TimeOnly.MinValue).AddHours(-8), DateTimeKind.Utc);

    // Limits orders to the caller's branches (super users see all), then to the requested branch.
    private IQueryable<Domains.Entities.Order> ScopeToLocations(
        IQueryable<Domains.Entities.Order> query,
        int? locationId)
    {
        var currentUser = _httpContextAccessor.HttpContext?.GetCurrentUser();

        if (currentUser is { IsSuperUser: false })
        {
            var allowedLocations = currentUser.LocationIds;
            if (allowedLocations.Length == 0 ||
                (locationId.HasValue && !allowedLocations.Contains(locationId.Value)))
            {
                return query.Where(_ => false);
            }

            query = query.Where(o =>
                o.LocationId.HasValue && allowedLocations.Contains(o.LocationId.Value));
        }

        if (locationId.HasValue)
            query = query.Where(o => o.LocationId == locationId.Value);

        return query;
    }

    // Same branch rules as ScopeToLocations, for system losses.
    private IQueryable<Domains.Entities.StockAdjustment> ScopeToLocations(
        IQueryable<Domains.Entities.StockAdjustment> query,
        int? locationId)
    {
        var currentUser = _httpContextAccessor.HttpContext?.GetCurrentUser();

        if (currentUser is { IsSuperUser: false })
        {
            var allowedLocations = currentUser.LocationIds;
            if (allowedLocations.Length == 0 ||
                (locationId.HasValue && !allowedLocations.Contains(locationId.Value)))
            {
                return query.Where(_ => false);
            }

            query = query.Where(a => allowedLocations.Contains(a.LocationId));
        }

        if (locationId.HasValue)
            query = query.Where(a => a.LocationId == locationId.Value);

        return query;
    }
}
