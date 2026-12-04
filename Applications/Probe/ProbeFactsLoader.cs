using Applications.Services;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Applications.Probe;

/// <summary>
/// Reads what Probe's rules need for one scope and period. Sales follow the Sales Report: an order counts as a
/// completed sale once it is Completed (or later refunded), on the day it was first marked Completed.
/// </summary>
public sealed class ProbeFactsLoader
{
    private static readonly string[] SaleStatuses = ["Completed", "Refund Requested", "Refunded"];
    private static readonly string[] ClosedStatuses = ["Cancelled", "Voided"];
    private static readonly string[] UnpaidMethods = ["GCash", "BankTransfer"];
    private static readonly string[] LossTypes = [InventoryService.StockLossType, "Damage", "Loss"];
    private static readonly TimeSpan Manila = TimeSpan.FromHours(8);

    private readonly PosDbContext _db;

    public ProbeFactsLoader(PosDbContext db) => _db = db;

    public sealed record Span(DateTime Start, DateTime End, DateTime PreviousStart);

    /// <summary>The last <paramref name="days"/> whole Philippine days before today, and the same length before that.</summary>
    public static Span PeriodSpan(int days, DateTime nowUtc)
    {
        var manila = nowUtc + Manila;
        var end = DateTime.SpecifyKind(manila.Date - Manila, DateTimeKind.Utc);
        var start = end.AddDays(-days);
        return new Span(start, end, start.AddDays(-days));
    }

    /// <summary>A Philippine calendar date.</summary>
    public static DateOnly ManilaDay(DateTime nowUtc) => DateOnly.FromDateTime(nowUtc + Manila);

    public async Task<ProbeFacts> LoadAsync(ProbeScope scope, int days, DateTime nowUtc, CancellationToken ct = default)
    {
        var span = PeriodSpan(days, nowUtc);
        var ids = scope.LocationIds;
        var all = scope.IsAll;

        var names = await _db.ProductVariations.AsNoTracking()
            .Select(v => new { v.VariationId, v.VariationName, v.Product.ProductName })
            .ToDictionaryAsync(v => v.VariationId, v => ProbeText.ProductName(v.ProductName, v.VariationName), ct);
        string Name(int id) => names.TryGetValue(id, out var n) ? n : $"Variation {id}";

        var branches = await _db.Locations.AsNoTracking()
            .Where(l => all || ids.Contains(l.LocationId))
            .ToDictionaryAsync(l => l.LocationId, l => l.LocationName, ct);

        // Completed sales in the period and the one before, dated when they were first completed.
        var sales = await _db.Orders.AsNoTracking()
            .Where(o => (all || (o.LocationId.HasValue && ids.Contains(o.LocationId.Value))) && SaleStatuses.Contains(o.OrderStatus))
            .Select(o => new
            {
                o.OrderId,
                o.LocationId,
                o.TotalAmount,
                At = o.StatusHistory.Where(h => h.NewStatus == "Completed").Min(h => (DateTime?)h.CreatedAt) ?? o.CreatedAt,
            })
            .Where(o => o.At >= span.PreviousStart && o.At < span.End)
            .ToListAsync(ct);
        var saleIds = sales.Select(s => s.OrderId).ToList();
        var items = await _db.OrderItems.AsNoTracking()
            .Where(i => saleIds.Contains(i.OrderId))
            .Select(i => new { i.OrderId, i.VariationId, i.Quantity, i.UnitPrice, i.Subtotal, i.SeniorPwdDiscount })
            .ToListAsync(ct);
        var current = sales.Where(s => s.At >= span.Start).ToList();
        var previous = sales.Where(s => s.At < span.Start).ToList();
        var currentIds = current.Select(s => s.OrderId).ToHashSet();
        var previousIds = previous.Select(s => s.OrderId).ToHashSet();
        var saleAt = sales.ToDictionary(s => s.OrderId, s => s.At);
        var nowItems = items.Where(i => currentIds.Contains(i.OrderId)).ToList();
        var beforeItems = items.Where(i => previousIds.Contains(i.OrderId)).ToList();

        var gross = nowItems.Sum(i => i.UnitPrice * i.Quantity);
        var previousGross = beforeItems.Sum(i => i.UnitPrice * i.Quantity);
        var discount = nowItems.Where(i => i.SeniorPwdDiscount.HasValue).Sum(i => Math.Max(0, i.UnitPrice * i.Quantity - i.Subtotal));
        var previousDiscount = beforeItems.Where(i => i.SeniorPwdDiscount.HasValue).Sum(i => Math.Max(0, i.UnitPrice * i.Quantity - i.Subtotal));
        var discountOrders = nowItems.Where(i => i.SeniorPwdDiscount.HasValue).Select(i => i.OrderId).Distinct()
            .OrderByDescending(id => saleAt[id]).ToList();

        var unitsNow = nowItems.GroupBy(i => i.VariationId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var unitsBefore = beforeItems.GroupBy(i => i.VariationId).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var variations = unitsNow.Keys.Union(unitsBefore.Keys)
            .Select(v => new ProbeVariationSales(
                v, Name(v),
                unitsNow.GetValueOrDefault(v), unitsBefore.GetValueOrDefault(v),
                items.Where(i => i.VariationId == v).Select(i => i.OrderId).Distinct().OrderByDescending(id => saleAt[id]).Take(ProbeRules.MaxRecords).ToList()))
            .ToList();

        var branchSales = all
            ? branches.Select(b => new ProbeBranchSales(
                    b.Key, b.Value,
                    current.Count(s => s.LocationId == b.Key), previous.Count(s => s.LocationId == b.Key),
                    current.Where(s => s.LocationId == b.Key).Sum(s => s.TotalAmount), previous.Where(s => s.LocationId == b.Key).Sum(s => s.TotalAmount)))
                .ToList()
            : [];

        // Refund requests filed in the period that were not rejected.
        var refunds = await _db.RefundRequests.AsNoTracking()
            .Where(r => (all || ids.Contains(r.LocationId)) && r.Status != "Rejected" && r.CreatedAt >= span.Start && r.CreatedAt < span.End)
            .Select(r => new { r.RefundRequestId, r.VariationId, r.QuantityToReturn, r.CreatedAt })
            .ToListAsync(ct);
        var refundVariations = refunds.GroupBy(r => r.VariationId)
            .Select(g => new ProbeRefundVariation(
                g.Key, Name(g.Key), unitsNow.GetValueOrDefault(g.Key), g.Sum(r => r.QuantityToReturn),
                g.OrderByDescending(r => r.CreatedAt).Select(r => r.RefundRequestId).Take(ProbeRules.MaxRecords).ToList()))
            .ToList();

        // Stock: the current count against the last 14 days' pace (every sale that took stock, completed or not).
        var since = nowUtc.AddDays(-ProbeRules.StockLookbackDays);
        var recent = await _db.OrderItems.AsNoTracking()
            .Where(i => i.Order.CreatedAt >= since && i.Order.CreatedAt < nowUtc && !ClosedStatuses.Contains(i.Order.OrderStatus) &&
                        i.Order.LocationId.HasValue && (all || ids.Contains(i.Order.LocationId.Value)))
            .Select(i => new { LocationId = i.Order.LocationId!.Value, i.VariationId, i.Quantity, i.OrderId, i.Order.CreatedAt })
            .ToListAsync(ct);
        var paces = recent.GroupBy(r => (r.LocationId, r.VariationId)).ToDictionary(g => g.Key, g => g.ToList());
        var stockRows = await _db.Stocks.AsNoTracking()
            .Where(s => (all || ids.Contains(s.LocationId)) && s.Variation!.IsActive)
            .Select(s => new { s.LocationId, s.VariationId, s.Quantity })
            .ToListAsync(ct);
        var stock = stockRows
            .Where(s => paces.ContainsKey((s.LocationId, s.VariationId)))
            .Select(s =>
            {
                var sold = paces[(s.LocationId, s.VariationId)];
                var units = sold.Sum(r => r.Quantity);
                var perDay = (decimal)units / ProbeRules.StockLookbackDays;
                var left = Math.Max(0, s.Quantity);
                var daysLeft = perDay > 0 ? (int)Math.Floor(left / perDay) : int.MaxValue;
                return new ProbeStockFacts(
                    s.LocationId, branches.GetValueOrDefault(s.LocationId, $"Branch {s.LocationId}"), s.VariationId, Name(s.VariationId),
                    left, units, perDay, daysLeft,
                    sold.OrderByDescending(r => r.CreatedAt).Select(r => r.OrderId).Distinct().Take(ProbeRules.MaxRecords).ToList());
            })
            .ToList();

        // GCash or bank transfer orders still unpaid a day after they were placed.
        var unpaidBefore = nowUtc.AddHours(-ProbeRules.UnpaidHours);
        var unpaid = await _db.Orders.AsNoTracking()
            .Where(o => (all || (o.LocationId.HasValue && ids.Contains(o.LocationId.Value))) &&
                        UnpaidMethods.Contains(o.PaymentMethod) && o.PaymentStatus == "Pending" && o.CreatedAt < unpaidBefore &&
                        !ClosedStatuses.Contains(o.OrderStatus) && !SaleStatuses.Contains(o.OrderStatus))
            .OrderBy(o => o.CreatedAt)
            .Select(o => new { o.OrderId, o.TotalAmount })
            .ToListAsync(ct);

        // Stock losses and damage, approved, valued at the selling price saved with them (or the current price).
        var losses = await _db.StockAdjustments.AsNoTracking()
            .Where(a => (all || ids.Contains(a.LocationId)) && LossTypes.Contains(a.AdjustmentType) && a.Status == "Approved" &&
                        a.CreatedAt >= span.PreviousStart && a.CreatedAt < span.End)
            .Select(a => new { a.AdjustmentId, a.VariationId, a.Quantity, a.UnitPrice, a.LossReason, a.AdjustmentType, a.CreatedAt })
            .ToListAsync(ct);
        var lossVariations = losses.Select(l => l.VariationId).Distinct().ToList();
        var prices = await _db.ProductPrices.AsNoTracking()
            .Where(p => lossVariations.Contains(p.VariationId) && p.IsActive)
            .GroupBy(p => p.VariationId)
            .Select(g => new { VariationId = g.Key, Price = g.Max(p => p.Price) })
            .ToDictionaryAsync(p => p.VariationId, p => p.Price, ct);
        decimal Value(int quantity, decimal? unitPrice, int variationId) => Math.Abs(quantity) * (unitPrice ?? prices.GetValueOrDefault(variationId));
        string Reason(string? lossReason, string type) => !string.IsNullOrWhiteSpace(lossReason) ? lossReason! : type == "Loss" ? "Lost" : "Damaged";
        var lossesNow = losses.Where(l => l.CreatedAt >= span.Start).ToList();

        return new ProbeFacts
        {
            Scope = scope,
            Days = days,
            Orders = current.Count,
            PreviousOrders = previous.Count,
            Sales = current.Sum(s => s.TotalAmount),
            PreviousSales = previous.Sum(s => s.TotalAmount),
            GrossSales = gross,
            PreviousGrossSales = previousGross,
            SeniorPwdDiscount = discount,
            PreviousSeniorPwdDiscount = previousDiscount,
            DiscountOrderIds = discountOrders,
            Variations = variations,
            Branches = branchSales,
            Refunds = new ProbeRefundFacts
            {
                Sold = nowItems.Sum(i => i.Quantity),
                Refunded = refunds.Sum(r => r.QuantityToReturn),
                Requests = refunds.Count,
                Variations = refundVariations,
            },
            Stock = stock,
            Unpaid = new ProbeUnpaidFacts
            {
                Orders = unpaid.Count,
                Value = unpaid.Sum(o => o.TotalAmount),
                OrderIds = unpaid.Select(o => o.OrderId).ToList(),
            },
            Losses = new ProbeLossFacts
            {
                Value = lossesNow.Sum(l => Value(l.Quantity, l.UnitPrice, l.VariationId)),
                PreviousValue = losses.Where(l => l.CreatedAt < span.Start).Sum(l => Value(l.Quantity, l.UnitPrice, l.VariationId)),
                Count = lossesNow.Count,
                TopReason = lossesNow.GroupBy(l => Reason(l.LossReason, l.AdjustmentType))
                    .OrderByDescending(g => g.Sum(l => Value(l.Quantity, l.UnitPrice, l.VariationId))).ThenBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => g.Key).FirstOrDefault() ?? "Damaged",
                AdjustmentIds = lossesNow.OrderByDescending(l => l.CreatedAt).Select(l => l.AdjustmentId).Take(ProbeRules.MaxRecords).ToList(),
            },
        };
    }
}
