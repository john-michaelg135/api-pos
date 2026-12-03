using Api.Contracts.Analytics;
using Applications.Interfaces;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;
using Api.Middlewares;

namespace Applications.Services;

public class AnalyticsService : IAnalyticsService
{
    private readonly PosDbContext _db;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public AnalyticsService(PosDbContext db, IHttpContextAccessor httpContextAccessor)
    {
        _db = db;
        _httpContextAccessor = httpContextAccessor;
    }

    // ────────────────────────────────────────────────────
    // POS-021: Revenue aggregated by Day / Week / Month
    // Only "Completed" orders are counted.
    // ────────────────────────────────────────────────────

    public async Task<List<RevenueSummaryDto>> GetRevenueSummaryAsync(AnalyticsFilterDto filter)
    {
        var query = _db.Orders
            .AsNoTracking()
            .Where(o => o.OrderStatus == "Completed" || o.OrderStatus == "Refund Requested")
            .AsQueryable();

        query = ApplyCommonFilters(query, filter);

        var orders = await query
            .Include(o => o.OrderItems)
            .ToListAsync();

        var groupBy = filter.GroupBy?.ToLower() ?? "day";

        // Group by the Philippine calendar (UTC+8), not UTC, so an evening sale lands on its own day.
        var grouped = orders
            .GroupBy(o =>
            {
                var local = ToManila(o.CreatedAt);
                return groupBy switch
                {
                    "week"  => $"{System.Globalization.ISOWeek.GetYear(local)}-W{System.Globalization.ISOWeek.GetWeekOfYear(local):D2}",
                    "month" => local.ToString("yyyy-MM"),
                    _       => local.ToString("yyyy-MM-dd")   // default: day
                };
            })
            .OrderBy(g => g.Key)
            .Select(g => new RevenueSummaryDto
            {
                Period         = g.Key,
                TotalRevenue   = g.Sum(o => o.TotalAmount),
                TotalOrders    = g.Count(),
                TotalUnitsSold = g.SelectMany(o => o.OrderItems).Sum(i => i.Quantity)
            })
            .ToList();

        return grouped;
    }

    // ────────────────────────────────────────────────────
    // POS-022: Sales breakdown by location
    // ────────────────────────────────────────────────────

    public async Task<List<SalesBreakdownDto>> GetSalesByLocationAsync(AnalyticsFilterDto filter)
    {
        var query = _db.Orders
            .AsNoTracking()
            .Where(o => o.OrderStatus == "Completed" || o.OrderStatus == "Refund Requested")
            .AsQueryable();

        query = ApplyCommonFilters(query, filter);

        var orders = await query
            .Include(o => o.Location)
            .Include(o => o.OrderItems)
            .ToListAsync();

        return orders
            .GroupBy(o => o.Location == null ? "Unknown"
                : o.Location.LocationType == "Commissary" ? $"{o.Location.LocationName} (online orders)"
                : o.Location.LocationName)
            .OrderByDescending(g => g.Sum(o => o.TotalAmount))
            .Select(g => new SalesBreakdownDto
            {
                Label          = g.Key,
                TotalRevenue   = g.Sum(o => o.TotalAmount),
                TotalOrders    = g.Count(),
                TotalUnitsSold = g.SelectMany(o => o.OrderItems).Sum(i => i.Quantity)
            })
            .ToList();
    }

    // ────────────────────────────────────────────────────
    // POS-022: Sales breakdown by product variation
    // ────────────────────────────────────────────────────

    public async Task<List<SalesBreakdownDto>> GetSalesByVariationAsync(AnalyticsFilterDto filter)
    {
        var query = _db.Orders
            .AsNoTracking()
            .Where(o => o.OrderStatus == "Completed" || o.OrderStatus == "Refund Requested")
            .AsQueryable();

        query = ApplyCommonFilters(query, filter);

        var orders = await query
            .Include(o => o.OrderItems)
                .ThenInclude(oi => oi.ProductVariation)
                    .ThenInclude(v => v!.Product)
            .ToListAsync();

        return orders
            .SelectMany(o => o.OrderItems)
            .GroupBy(oi => $"{oi.ProductVariation?.Product?.ProductName ?? "Unknown"} — {oi.ProductVariation?.VariationName ?? "Unknown"}")
            .OrderByDescending(g => g.Sum(oi => oi.Subtotal))
            .Select(g => new SalesBreakdownDto
            {
                Label          = g.Key,
                TotalRevenue   = g.Sum(oi => oi.Subtotal),
                TotalOrders    = g.Select(oi => oi.OrderId).Distinct().Count(),
                TotalUnitsSold = g.Sum(oi => oi.Quantity)
            })
            .ToList();
    }

    // ────────────────────────────────────────────────────
    // POS-022: Sales breakdown by order channel (Type + Source)
    // ────────────────────────────────────────────────────

    public async Task<List<SalesBreakdownDto>> GetSalesByChannelAsync(AnalyticsFilterDto filter)
    {
        var query = _db.Orders
            .AsNoTracking()
            .Where(o => o.OrderStatus == "Completed" || o.OrderStatus == "Refund Requested")
            .AsQueryable();

        query = ApplyCommonFilters(query, filter);

        var orders = await query
            .Include(o => o.OrderItems)
            .ToListAsync();

        return orders
            .GroupBy(o => $"{o.OrderType} ({o.OrderSource})")
            .OrderByDescending(g => g.Sum(o => o.TotalAmount))
            .Select(g => new SalesBreakdownDto
            {
                Label          = g.Key,
                TotalRevenue   = g.Sum(o => o.TotalAmount),
                TotalOrders    = g.Count(),
                TotalUnitsSold = g.SelectMany(o => o.OrderItems).Sum(i => i.Quantity)
            })
            .ToList();
    }

    // ────────────────────────────────────────────────────
    // Company sales report (accrual basis)
    // • A sale is recognised on the day the order was placed.
    // • A return is recognised on the day the refund was REQUESTED, in the same books as the
    //   sale it reverses, and the money owed back is a refund payable until a manager decides.
    // • A request rejected later is added back ("reversal of rejected refunds") on the day it was
    //   rejected, so a period that has been reported never changes afterwards.
    // • Cash paid back is shown in the refunds-payable roll-forward, not as a second return.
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
        // A rejected refund request added back to sales on the day it was rejected.
        decimal ReturnsReversed = 0,
        // Misc. sales: a cancelled order's forfeited (non-refundable) downpayment.
        decimal MiscSales = 0,
        // System losses only: where the loss came from (see LossSources).
        string? LossSource = null)
    {
        public bool IsLoss => LossKey != null;
        public bool IsMisc => MiscSales != 0;
    }

    // Where a system loss came from, in the order the report lists them.
    private static class LossSources
    {
        public const string Recorded = "Recorded by a manager";
        public const string Refunded = "Refunded as unsellable";
        public const string Delivery = "Damaged on delivery";
        public static readonly string[] Order = [Recorded, Refunded, Delivery];
    }

    // One refund request line as the refunds-payable roll-forward needs it.
    private sealed record PayableLine(
        int OrderId, string OrderNumber, int? LocationId, string Branch, string Reason,
        DateTime RequestedAt, DateTime? DecidedAt, string Status, decimal Amount);

    public async Task<SalesReportDto> GetSalesReportAsync(AnalyticsFilterDto filter)
    {
        var report = new SalesReportDto
        {
            PeriodFrom = filter.DateFrom,
            PeriodTo = filter.DateTo,
            GeneratedAt = DateTime.UtcNow,
        };

        var facts = await LoadSalesFactsAsync(filter.LocationId, filter.DateFrom, filter.DateTo);
        report.Current = Totals(facts);

        if (filter.DateFrom.HasValue)
        {
            // The previous period has the same length and ends just before this one starts.
            var length = (filter.DateTo ?? DateTime.UtcNow) - filter.DateFrom.Value;
            report.PreviousTo = filter.DateFrom.Value.AddMilliseconds(-1);
            report.PreviousFrom = report.PreviousTo.Value - length;
            report.Previous = Totals(await LoadSalesFactsAsync(filter.LocationId, report.PreviousFrom, report.PreviousTo));
        }

        var payables = await LoadPayableLinesAsync(filter.LocationId, filter.DateTo ?? report.GeneratedAt);
        report.RefundsPayable = RollForward(payables, filter.DateFrom, filter.DateTo ?? report.GeneratedAt);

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

        // Products only: a forfeited downpayment is a misc. sale, not a product sold.
        report.ByProduct = facts
            .Where(f => !f.IsMisc)
            .GroupBy(f => f.VariationId)
            .Select(g =>
            {
                var first = g.First();
                var gross = g.Sum(f => f.Gross);
                var discounts = g.Sum(f => f.Discount);
                var returns = g.Sum(f => f.Returns);
                var reversed = g.Sum(f => f.ReturnsReversed);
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
                    ReturnsReversed = reversed,
                    NetSales = gross - discounts - returns + reversed,
                    UnitsLost = g.Sum(f => f.UnitsLost),
                    SystemLosses = g.Sum(f => f.LossValue),
                    AverageUnitPrice = units > 0 ? Math.Round((gross - discounts) / units, 2) : 0,
                    // Sales mix: share of gross sales, which can't go negative or past 100%
                    // when a refund of an older sale lands in this period.
                    Share = SharePercent(gross, report.Current.GrossSales),
                };
            })
            .OrderByDescending(p => p.NetSales)
            .ThenByDescending(p => p.SystemLosses)
            .ThenBy(p => p.ProductName)
            .ToList();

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

        return report;
    }

    private async Task<List<SalesFact>> LoadSalesFactsAsync(int? locationId, DateTime? from, DateTime? to)
    {
        var scoped = ScopeToLocations(_db.Orders.AsNoTracking(), locationId);

        var salesQuery = scoped.Where(o => SaleStatuses.Contains(o.OrderStatus));
        if (from.HasValue) salesQuery = salesQuery.Where(o => o.CreatedAt >= from.Value);
        if (to.HasValue) salesQuery = salesQuery.Where(o => o.CreatedAt <= to.Value);

        var sales = await salesQuery
            .Include(o => o.Location)
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ProductVariation)
                    .ThenInclude(v => v!.Product)
            .ToListAsync();

        // Whole-order refunds (the order was marked Refunded without per-item refund requests).
        var orderRefundQuery = scoped.Where(o => o.OrderStatus == "Refunded"
            && o.ApprovedAt.HasValue
            && !_db.RefundRequests.Any(r => r.OrderId == o.OrderId && r.Status == "Approved"));
        if (from.HasValue) orderRefundQuery = orderRefundQuery.Where(o => o.ApprovedAt >= from.Value);
        if (to.HasValue) orderRefundQuery = orderRefundQuery.Where(o => o.ApprovedAt <= to.Value);

        var orderRefunds = await orderRefundQuery
            .Include(o => o.Location)
            .Include(o => o.OrderItems)
                .ThenInclude(i => i.ProductVariation)
                    .ThenInclude(v => v!.Product)
            .ToListAsync();

        // Refund requests: each one is a return on the day it was filed, whatever its outcome.
        var refundLines =
            from refund in _db.RefundRequests.AsNoTracking()
            join order in scoped on refund.OrderId equals order.OrderId
            where refund.Status == "Pending" || refund.Status == "Approved" || refund.Status == "Rejected"
            select new
            {
                refund.RefundRequestId,
                refund.OrderId,
                refund.CreatedAt,
                refund.DecidedAt,
                refund.Status,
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
            };

        var filedQuery = refundLines;
        if (from.HasValue) filedQuery = filedQuery.Where(r => r.CreatedAt >= from.Value);
        if (to.HasValue) filedQuery = filedQuery.Where(r => r.CreatedAt <= to.Value);
        var itemRefunds = await filedQuery.ToListAsync();

        // Requests turned down: added back on the day of the decision.
        var rejectedQuery = refundLines.Where(r => r.Status == "Rejected" && r.DecidedAt.HasValue);
        if (from.HasValue) rejectedQuery = rejectedQuery.Where(r => r.DecidedAt >= from.Value);
        if (to.HasValue) rejectedQuery = rejectedQuery.Where(r => r.DecidedAt <= to.Value);
        var rejectedRefunds = await rejectedQuery.ToListAsync();

        // Cancelled institutional orders whose GCash downpayment was kept (non-refundable).
        // No goods were sold (stock went back), so they count as revenue on the day of
        // cancellation, under one "Forfeited downpayment" line instead of a product.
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
            .ToListAsync();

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
                a.Quantity,
                a.UnitPrice,
                a.LossReason,
            })
            .ToListAsync();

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
                LossSource: LossSources.Recorded));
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
                m.QuantityDelta,
                m.Notes,
                UnitPrice = _db.OrderItems
                    .Where(i => i.OrderId == m.OrderId && i.VariationId == m.VariationId)
                    .Select(i => (decimal?)i.UnitPrice)
                    .FirstOrDefault(),
            })
            .ToListAsync();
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
                LossSource: LossSources.Refunded));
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
            .ToListAsync())
            .Select(i => new { Item = i, LocationId = int.TryParse(i.DestinationBranchId, out var id) ? id : (int?)null })
            .Where(i => i.LocationId.HasValue && (allowed == null || allowed.Contains(i.LocationId.Value)))
            .ToList();
        if (damaged.Count > 0)
        {
            var variationIds = damaged.Select(d => d.Item.VariationId).Distinct().ToList();
            var locationIds = damaged.Select(d => d.LocationId!.Value).Distinct().ToList();
            var variations = await _db.ProductVariations.AsNoTracking()
                .Where(v => variationIds.Contains(v.VariationId))
                .Select(v => new { v.VariationId, v.Sku, v.VariationName, v.Product.ProductName })
                .ToDictionaryAsync(v => v.VariationId);
            var prices = await _db.ProductPrices.AsNoTracking()
                .Where(p => variationIds.Contains(p.VariationId) && p.Price > 0)
                .Select(p => new { p.VariationId, p.Price, p.EffectiveFrom, p.IsActive })
                .ToListAsync();
            var places = await _db.Locations.AsNoTracking()
                .Where(l => locationIds.Contains(l.LocationId))
                .ToDictionaryAsync(l => l.LocationId);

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
                    LossSource: LossSources.Delivery));
            }
        }

        foreach (var forfeit in forfeits.Where(f => f.Kept > 0))
        {
            facts.Add(new SalesFact(
                forfeit.At, BranchLabel(forfeit.Location), ChannelLabel(forfeit.OrderSource, forfeit.OrderType),
                PaymentLabel(forfeit.PaymentMethod), 0, string.Empty, "Forfeited downpayment", "Cancelled order",
                forfeit.OrderId, null, 0, 0, 0, 0, 0,
                LocationId: forfeit.Location?.LocationId,
                MiscSales: forfeit.Kept));
        }

        foreach (var order in sales)
        {
            var discounted = !string.IsNullOrWhiteSpace(order.SeniorPwdId);
            foreach (var item in order.OrderItems)
            {
                // Senior/PWD lines store the discounted price; recover the list price
                // (price ÷ 1.12 × 0.80 at checkout) so the discount shows as its own line.
                var gross = discounted
                    ? Math.Round(item.UnitPrice * 1.12m / 0.80m, 2) * item.Quantity
                    : item.Subtotal;
                facts.Add(new SalesFact(
                    order.CreatedAt, BranchLabel(order.Location), ChannelLabel(order.OrderSource, order.OrderType),
                    PaymentLabel(order.PaymentMethod), item.VariationId,
                    item.ProductVariation?.Sku ?? string.Empty,
                    item.ProductVariation?.Product?.ProductName ?? "Unknown",
                    item.ProductVariation?.VariationName ?? "Unknown",
                    order.OrderId, null, item.Quantity, 0, gross, gross - item.Subtotal, 0,
                    LocationId: order.LocationId));
            }
        }

        foreach (var order in orderRefunds)
        {
            foreach (var item in order.OrderItems)
            {
                facts.Add(new SalesFact(
                    order.ApprovedAt!.Value, BranchLabel(order.Location), ChannelLabel(order.OrderSource, order.OrderType),
                    PaymentLabel(order.PaymentMethod), item.VariationId,
                    item.ProductVariation?.Sku ?? string.Empty,
                    item.ProductVariation?.Product?.ProductName ?? "Unknown",
                    item.ProductVariation?.VariationName ?? "Unknown",
                    null, $"order-{order.OrderId}", 0, item.Quantity, 0, 0, item.Subtotal,
                    LocationId: order.LocationId));
            }
        }

        foreach (var refund in itemRefunds)
        {
            facts.Add(new SalesFact(
                refund.CreatedAt, BranchLabel(refund.Location), ChannelLabel(refund.OrderSource, refund.OrderType),
                PaymentLabel(refund.PaymentMethod), refund.VariationId,
                refund.Sku ?? string.Empty, refund.ProductName ?? "Unknown", refund.VariationName ?? "Unknown",
                // Lines filed together are one request.
                null, $"refund-{refund.OrderId}-{refund.CreatedAt.Ticks}", 0, refund.QuantityToReturn, 0, 0,
                refund.RefundAmount,
                LocationId: refund.Location?.LocationId));
        }

        foreach (var refund in rejectedRefunds)
        {
            facts.Add(new SalesFact(
                refund.DecidedAt!.Value, BranchLabel(refund.Location), ChannelLabel(refund.OrderSource, refund.OrderType),
                PaymentLabel(refund.PaymentMethod), refund.VariationId,
                refund.Sku ?? string.Empty, refund.ProductName ?? "Unknown", refund.VariationName ?? "Unknown",
                null, null, 0, -refund.QuantityToReturn, 0, 0, 0,
                LocationId: refund.Location?.LocationId,
                ReturnsReversed: refund.RefundAmount));
        }

        return facts;
    }

    // Refund requests that were still owed at some point up to `asOf`, for the roll-forward.
    private async Task<List<PayableLine>> LoadPayableLinesAsync(int? locationId, DateTime asOf)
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
            }).ToListAsync();

        return rows.Select(r => new PayableLine(
                r.OrderId, r.OrderNumber ?? $"#{r.OrderId}", r.Location?.LocationId, BranchLabel(r.Location), r.Reason,
                r.CreatedAt, r.DecidedAt, r.Status, r.RefundAmount))
            .ToList();
    }

    // Refunds payable for a period: owed at the start + filed − paid out − rejected = owed at the end.
    private static SalesReportRefundsPayableDto RollForward(List<PayableLine> lines, DateTime? from, DateTime to)
    {
        bool OwedAt(PayableLine l, DateTime at, bool inclusive) =>
            (inclusive ? l.RequestedAt <= at : l.RequestedAt < at) &&
            (l.DecidedAt == null || (inclusive ? l.DecidedAt > at : l.DecidedAt >= at));
        bool DecidedIn(PayableLine l) => l.DecidedAt.HasValue && (!from.HasValue || l.DecidedAt >= from) && l.DecidedAt <= to;

        var open = lines.Where(l => OwedAt(l, to, inclusive: true)).ToList();
        return new SalesReportRefundsPayableDto
        {
            AsOf = to,
            Opening = from.HasValue ? lines.Where(l => OwedAt(l, from.Value, inclusive: false)).Sum(l => l.Amount) : 0,
            NewRequests = lines.Where(l => (!from.HasValue || l.RequestedAt >= from) && l.RequestedAt <= to).Sum(l => l.Amount),
            PaidOut = lines.Where(l => l.Status == "Approved" && DecidedIn(l)).Sum(l => l.Amount),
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

    // Net sales (accrual) and refunds still owed, per branch, for the owner's dashboard.
    // Same rules as the Sales Report, so the two always agree.
    public async Task<NetSalesSummaryDto> GetNetSalesSummaryAsync(DateTime from, DateTime to, int? locationId)
    {
        var facts = (await LoadSalesFactsAsync(locationId, from, to)).Where(f => !f.IsLoss).ToList();
        var payables = await LoadPayableLinesAsync(locationId, to);
        var owed = payables.Where(l => l.RequestedAt <= to && (l.DecidedAt == null || l.DecidedAt > to)).ToList();

        static decimal Net(IEnumerable<SalesFact> f) =>
            f.Sum(x => x.Gross - x.Discount - x.Returns + x.ReturnsReversed + x.MiscSales);

        return new NetSalesSummaryDto
        {
            NetSales = Net(facts),
            RefundsOwed = owed.Sum(l => l.Amount),
            RefundsOwedCount = owed.Select(l => (l.OrderId, l.RequestedAt)).Distinct().Count(),
            NetSalesByLocation = facts
                .Where(f => f.LocationId.HasValue)
                .GroupBy(f => f.LocationId!.Value)
                .ToDictionary(g => g.Key, g => Net(g)),
            RefundsOwedByLocation = owed
                .Where(l => l.LocationId.HasValue)
                .GroupBy(l => l.LocationId!.Value)
                .ToDictionary(g => g.Key, g => g.Sum(l => l.Amount)),
        };
    }

    private static SalesReportTotalsDto Totals(IEnumerable<SalesFact> facts) => Fill(new SalesReportTotalsDto(), facts.ToList());

    private static T Fill<T>(T totals, List<SalesFact> facts) where T : SalesReportTotalsDto
    {
        totals.GrossSales = facts.Sum(f => f.Gross);
        totals.Discounts = facts.Sum(f => f.Discount);
        totals.Returns = facts.Sum(f => f.Returns);
        totals.ReturnsReversed = facts.Sum(f => f.ReturnsReversed);
        totals.MiscSales = facts.Sum(f => f.MiscSales);
        totals.NetSales = totals.GrossSales - totals.Returns + totals.ReturnsReversed - totals.Discounts + totals.MiscSales;
        totals.Transactions = facts.Where(f => f.OrderId.HasValue).Select(f => f.OrderId).Distinct().Count();
        totals.UnitsSold = facts.Sum(f => f.Units);
        totals.RefundCount = facts.Where(f => f.RefundKey != null).Select(f => f.RefundKey).Distinct().Count();
        totals.AverageTransaction = totals.Transactions > 0
            ? Math.Round((totals.GrossSales - totals.Discounts + totals.MiscSales) / totals.Transactions, 2)
            : 0;
        totals.SystemLosses = facts.Sum(f => f.LossValue);
        totals.UnitsLost = facts.Sum(f => f.UnitsLost);
        totals.LossCount = facts.Where(f => f.IsLoss).Select(f => f.LossKey).Distinct().Count();
        totals.NetAfterLosses = totals.NetSales - totals.SystemLosses;
        return totals;
    }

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
    private static string ChannelLabel(string? orderSource, string? orderType) =>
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

    private IQueryable<Domains.Entities.Order> ApplyCommonFilters(
        IQueryable<Domains.Entities.Order> query,
        AnalyticsFilterDto filter)
    {
        query = ScopeToLocations(query, filter.LocationId);

        if (filter.DateFrom.HasValue)
            query = query.Where(o => o.CreatedAt >= filter.DateFrom.Value);

        if (filter.DateTo.HasValue)
            query = query.Where(o => o.CreatedAt <= filter.DateTo.Value);

        if (!string.IsNullOrWhiteSpace(filter.OrderType))
            query = query.Where(o => o.OrderType == filter.OrderType);

        if (!string.IsNullOrWhiteSpace(filter.OrderSource))
            query = query.Where(o => o.OrderSource == filter.OrderSource);

        return query;
    }
}
