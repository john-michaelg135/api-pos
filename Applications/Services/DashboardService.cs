using Api.Contracts.Analytics;
using Api.Contracts.Dashboard;
using Applications.Interfaces;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Applications.Services;

/// <summary>
/// Builds the owner's dashboard. Every sales figure (net sales, other income, transactions,
/// average sale value, units sold, stock losses, best sellers, per branch and channel) comes from
/// the Sales Report's rules, so the dashboard and the report always agree. "Collections" is money
/// received: successful payments (cash, GCash, downpayments, settled balances) and change customers
/// let the store keep, minus approved refunds, with the same refund amounts and dates as the report's sales returns.
/// Days and hours are Philippine time (UTC+8).
/// </summary>
public class DashboardService : IDashboardService
{
    private static readonly TimeSpan ManilaOffset = TimeSpan.FromHours(8);
    private static readonly string[] ExcludedOrderStatuses = { "Voided", "Cancelled" };
    // Channels always listed, even with nothing in the period; Bazaar shows when it has activity.
    private static readonly string[] Channels = { "Store/Walk-in", "Bazaar", "Institutional", "Online" };

    private readonly PosDbContext _db;
    private readonly IAnalyticsService _analytics;

    public DashboardService(PosDbContext db, IAnalyticsService analytics)
    {
        _db = db;
        _analytics = analytics;
    }

    // A single money movement: a payment received (+) or an approved refund (−).
    private enum MoneyKind { Payment, KeptChange, Refund }
    private sealed record MoneyEvent(DateTime At, decimal Amount, int? LocationId, string Channel, MoneyKind Kind);

    public async Task<OwnerDashboardDto> GetOwnerDashboardAsync(DateOnly? dateFrom, DateOnly? dateTo, int? locationId, CancellationToken cancellationToken = default)
    {
        var nowUtc = DateTime.UtcNow;
        var nowManila = nowUtc + ManilaOffset;
        var today = DateOnly.FromDateTime(nowManila);

        // Same periods as the Sales Report. No start date means "all dates": from the first sale, with nothing to compare to.
        var hasComparison = dateFrom.HasValue;
        var to = dateTo ?? today;
        var from = dateFrom ?? await FirstSaleDateAsync(locationId, cancellationToken) ?? to;
        if (from > to) (from, to) = (to, from);

        // Compared like for like, as in the Sales Report: month-to-date with the same days of last
        // month, other ranges with the days just before them (see ComparisonPeriod).
        var lengthDays = to.DayNumber - from.DayNumber + 1;
        var (previousFrom, previousTo) = ComparisonPeriod.Of(from, to);

        var currentStart = ToUtc(from);
        var currentEnd = ToUtc(to.AddDays(1));
        var previousStart = ToUtc(previousFrom);
        var previousEnd = ToUtc(previousTo.AddDays(1));
        // A period still in progress is compared up to the matching moment of the previous one
        // (Dec 1 – today 3 PM vs. Nov 1 – Nov 4, 3 PM), so the comparison isn't lopsided.
        var inProgress = currentEnd > nowUtc && nowUtc > currentStart;
        var comparedTo = previousTo;
        if (inProgress)
        {
            var matchingNow = ToUtc(ComparisonPeriod.Match(today, from, to)) + (nowUtc - ToUtc(today));
            if (matchingNow < previousEnd)
            {
                previousEnd = matchingNow;
                comparedTo = DateOnly.FromDateTime(matchingNow.AddTicks(-1) + ManilaOffset);
            }
        }

        var money = await LoadMoneyEventsAsync(hasComparison ? previousStart : currentStart, currentEnd, locationId, cancellationToken);
        var currentMoney = money.Where(e => e.At >= currentStart && e.At < currentEnd).ToList();
        var previousMoney = hasComparison ? money.Where(e => e.At >= previousStart && e.At < previousEnd).ToList() : new List<MoneyEvent>();

        var locations = await _db.Locations
            .AsNoTracking()
            .Where(l => l.IsActive || (locationId.HasValue && l.LocationId == locationId))
            .Where(l => !locationId.HasValue || l.LocationId == locationId)
            .OrderBy(l => l.LocationName)
            .Select(l => new { l.LocationId, l.LocationName, IsCommissary = l.LocationType == "Commissary" })
            .ToListAsync(cancellationToken);
        // The Commissary fulfils online orders and never opens a shift, so it is not a branch for "today".
        var branchNames = locations.Where(l => !l.IsCommissary).ToDictionary(l => l.LocationId, l => l.LocationName);

        // Sales Report figures, on its rules (both ends inclusive).
        var sales = await _analytics.GetNetSalesSummaryAsync(currentStart, currentEnd.AddTicks(-1), locationId);
        var previous = hasComparison
            ? await _analytics.GetNetSalesSummaryAsync(previousStart, previousEnd.AddTicks(-1), locationId)
            : new NetSalesSummaryDto();

        static DashboardKpiDto Kpi(decimal current, decimal previous) => new() { Current = current, Previous = previous };

        var dto = new OwnerDashboardDto
        {
            DateFrom = from,
            DateTo = to,
            PreviousDateFrom = hasComparison ? previousFrom : null,
            PreviousDateTo = hasComparison ? comparedTo : null,
            PreviousPeriodTo = hasComparison ? previousTo : null,
            IsInProgress = inProgress,
            LocationId = locationId,
            GeneratedAt = nowUtc,
            NetSales = Kpi(sales.NetSales, previous.NetSales),
            GrossSales = sales.GrossSales,
            Discounts = sales.Discounts,
            Returns = sales.Returns,
            OtherIncome = Kpi(sales.OtherIncome, previous.OtherIncome),
            ForfeitedDeposits = sales.ForfeitedDeposits,
            KeptChange = sales.KeptChange,
            Collections = Kpi(currentMoney.Sum(e => e.Amount), previousMoney.Sum(e => e.Amount)),
            CollectionsBreakdown = new DashboardCollectionsBreakdownDto
            {
                Payments = currentMoney.Where(e => e.Kind == MoneyKind.Payment).Sum(e => e.Amount),
                KeptChange = currentMoney.Where(e => e.Kind == MoneyKind.KeptChange).Sum(e => e.Amount),
                Refunds = -currentMoney.Where(e => e.Kind == MoneyKind.Refund).Sum(e => e.Amount),
            },
            RefundsPending = new DashboardRefundsPendingDto
            {
                Amount = sales.RefundsPending,
                Count = sales.RefundsPendingCount,
                AsOf = currentEnd > nowUtc ? nowUtc : currentEnd,
            },
            Transactions = Kpi(sales.Transactions, previous.Transactions),
            AverageSaleValue = Kpi(sales.AverageTransaction, previous.AverageTransaction),
            UnitsSold = Kpi(sales.UnitsSold, previous.UnitsSold),
            StockLosses = Kpi(sales.SystemLosses, previous.SystemLosses),
            UnitsLost = sales.UnitsLost,
        };

        // ── Trend: by hour for a single day, by day up to two months, by month beyond that ──
        // Each comparison point is the matching slot of the comparison period.
        DateTime Back(DateTime utc)
        {
            var date = DateOnly.FromDateTime(utc + ManilaOffset);
            return ToUtc(ComparisonPeriod.Match(date, from, to)) + (utc - ToUtc(date));
        }
        // Labels name the slot's own dates; the previous label names the matching slot of the comparison period.
        var buckets = new List<(DateTime Start, DateTime End, string Label, string PreviousLabel)>();
        if (lengthDays == 1)
        {
            dto.Granularity = "hour";
            for (var hour = 0; hour < 24; hour++)
            {
                var label = new DateTime(2000, 1, 1, hour, 0, 0).ToString("h tt");
                buckets.Add((currentStart.AddHours(hour), currentStart.AddHours(hour + 1), label, $"{previousFrom:MMM d}, {label}"));
            }
        }
        else if (lengthDays <= 62)
        {
            dto.Granularity = "day";
            for (var date = from; date <= to; date = date.AddDays(1))
                buckets.Add((ToUtc(date), ToUtc(date.AddDays(1)), date.ToString("MMM d"), ComparisonPeriod.Match(date, from, to).ToString("MMM d")));
        }
        else
        {
            dto.Granularity = "month";
            for (var month = new DateOnly(from.Year, from.Month, 1); month <= to; month = month.AddMonths(1))
            {
                var start = month < from ? from : month;
                var end = month.AddMonths(1) > to ? to.AddDays(1) : month.AddMonths(1);
                var earlier = ComparisonPeriod.Match(start, from, to);
                buckets.Add((ToUtc(start), ToUtc(end), month.ToString(month.Year == today.Year ? "MMM" : "MMM yyyy"),
                    earlier.ToString(earlier.Year == today.Year ? "MMM" : "MMM yyyy")));
            }
        }

        foreach (var (start, end, label, previousLabel) in buckets)
        {
            dto.Trend.Add(new DashboardTrendPointDto
            {
                Label = label,
                PreviousLabel = hasComparison ? previousLabel : null,
                Collections = currentMoney.Where(e => e.At >= start && e.At < end).Sum(e => e.Amount),
                // The chart shows the whole previous period, not only the part the totals compare against.
                PreviousCollections = hasComparison
                    ? money.Where(e => e.At >= Back(start) && e.At < Back(end) && e.At < currentStart).Sum(e => e.Amount)
                    : 0,
                IsFuture = start > nowUtc,
            });
        }

        // ── Sales by branch and by channel, best net sales first ──
        dto.SalesByBranch = locations
            .Select(l =>
            {
                var branch = sales.ByLocation.GetValueOrDefault(l.LocationId);
                return new DashboardBranchSalesDto
                {
                    LocationId = l.LocationId,
                    Name = l.IsCommissary ? $"{l.LocationName} (online orders)" : l.LocationName,
                    NetSales = branch?.NetSales ?? 0,
                    OtherIncome = branch?.OtherIncome ?? 0,
                    Collections = currentMoney.Where(e => e.LocationId == l.LocationId).Sum(e => e.Amount),
                    RefundsPending = sales.RefundsPendingByLocation.GetValueOrDefault(l.LocationId),
                    Transactions = branch?.Transactions ?? 0,
                };
            })
            .Where(b => b.NetSales != 0 || b.OtherIncome != 0 || b.Collections != 0 || b.RefundsPending != 0 || b.Transactions > 0
                || !locations.First(l => l.LocationId == b.LocationId).IsCommissary)
            .OrderByDescending(b => b.NetSales)
            .ThenBy(b => b.Name)
            .ToList();

        dto.SalesByChannel = Channels
            .Select(channel =>
            {
                var line = sales.ByChannel.GetValueOrDefault(channel);
                return new DashboardChannelSalesDto
                {
                    Channel = channel,
                    NetSales = line?.NetSales ?? 0,
                    OtherIncome = line?.OtherIncome ?? 0,
                    Collections = currentMoney.Where(e => e.Channel == channel).Sum(e => e.Amount),
                    Transactions = line?.Transactions ?? 0,
                };
            })
            .Where(c => c.Channel != "Bazaar" || c.NetSales != 0 || c.OtherIncome != 0 || c.Collections != 0 || c.Transactions > 0)
            .OrderByDescending(c => c.NetSales)
            .ToList();

        // ── Best sellers by net sales ──
        dto.TopProducts = sales.TopProducts
            .Select(p => new DashboardTopProductDto
            {
                ProductName = p.ProductName,
                VariationName = p.VariationName,
                UnitsSold = p.UnitsSold,
                NetSales = p.NetSales,
            })
            .ToList();

        dto.BranchesToday = await LoadBranchesTodayAsync(today, branchNames, money, nowUtc, cancellationToken);

        return dto;
    }

    // Payments received and approved refunds, mirroring the end-of-shift sales rule. Refunds use the
    // Sales Report's amounts, dates and branch, so this deduction equals the report's sales returns.
    private async Task<List<MoneyEvent>> LoadMoneyEventsAsync(DateTime start, DateTime end, int? locationId, CancellationToken cancellationToken)
    {
        var payments = await _db.Payments
            .AsNoTracking()
            .Where(p => (p.PaymentStatus == "Success" || p.PaymentStatus == "Paid")
                && p.PaidAt >= start && p.PaidAt < end
                && p.Order != null
                // A cancelled order's forfeited (non-refundable) downpayment was still received.
                && (!ExcludedOrderStatuses.Contains(p.Order.OrderStatus) || p.Order.PaymentStatus == "Forfeited")
                && (!locationId.HasValue || p.Order.LocationId == locationId))
            .Select(p => new
            {
                p.PaidAt,
                p.AmountPaid,
                p.Order!.LocationId,
                p.Order.OrderSource,
                p.Order.OrderType,
            })
            .ToListAsync(cancellationToken);

        // Older Paid orders without a payment row were given one by the
        // BackfillLegacyPaidOrderPayments migration, so payments alone cover every sale.

        var itemRefunds = await (
            from refund in _db.RefundRequests.AsNoTracking()
            join order in _db.Orders.AsNoTracking() on refund.OrderId equals order.OrderId
            where refund.Status == "Approved"
                && (!locationId.HasValue || order.LocationId == locationId)
            select new
            {
                // Older approvals without a decision time use their approval time.
                At = refund.DecidedAt ?? refund.ApprovedAt ?? refund.UpdatedAt,
                refund.RefundAmount,
                order.LocationId,
                order.OrderSource,
                order.OrderType,
            })
            .Where(r => r.At >= start && r.At < end)
            .ToListAsync(cancellationToken);

        // Change customers let the store keep stayed in the drawer: money received at the sale.
        var keptChange = await _db.Orders
            .AsNoTracking()
            .Where(o => o.KeptChange > 0
                && o.CreatedAt >= start && o.CreatedAt < end
                && !ExcludedOrderStatuses.Contains(o.OrderStatus)
                && (!locationId.HasValue || o.LocationId == locationId))
            .Select(o => new { o.CreatedAt, Amount = o.KeptChange!.Value, o.LocationId, o.OrderSource, o.OrderType })
            .ToListAsync(cancellationToken);

        var wholeOrderRefunds = await _db.Orders
            .AsNoTracking()
            .Where(o => o.OrderStatus == "Refunded"
                && o.ApprovedAt.HasValue
                && o.ApprovedAt.Value >= start && o.ApprovedAt.Value < end
                && (!locationId.HasValue || o.LocationId == locationId)
                && !_db.RefundRequests.Any(r => r.OrderId == o.OrderId && r.Status == "Approved"))
            .Select(o => new
            {
                At = o.ApprovedAt!.Value,
                Amount = o.OrderItems.Sum(i => (decimal?)i.Subtotal) ?? 0,
                o.LocationId,
                o.OrderSource,
                o.OrderType,
            })
            .ToListAsync(cancellationToken);

        return payments.Select(p => new MoneyEvent(p.PaidAt, p.AmountPaid, p.LocationId, AnalyticsService.ChannelLabel(p.OrderSource, p.OrderType), MoneyKind.Payment))
            .Concat(keptChange.Select(k => new MoneyEvent(k.CreatedAt, k.Amount, k.LocationId, AnalyticsService.ChannelLabel(k.OrderSource, k.OrderType), MoneyKind.KeptChange)))
            .Concat(itemRefunds.Select(r => new MoneyEvent(r.At, -r.RefundAmount, r.LocationId, AnalyticsService.ChannelLabel(r.OrderSource, r.OrderType), MoneyKind.Refund)))
            .Concat(wholeOrderRefunds.Select(o => new MoneyEvent(o.At, -o.Amount, o.LocationId, AnalyticsService.ChannelLabel(o.OrderSource, o.OrderType), MoneyKind.Refund)))
            .ToList();
    }

    private async Task<List<DashboardBranchTodayDto>> LoadBranchesTodayAsync(
        DateOnly today,
        Dictionary<int, string> locationNames,
        List<MoneyEvent> money,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        var ids = locationNames.Keys.ToList();
        var shifts = await _db.StartingCashEntries
            .AsNoTracking()
            .Where(s => s.BusinessDate == today && ids.Contains(s.LocationId))
            .Select(s => new { s.LocationId, s.EndShiftAt, s.EndShiftAmount, s.ExpectedCash })
            .ToListAsync(cancellationToken);

        var todayStart = ToUtc(today);
        return locationNames
            .Select(l =>
            {
                var branchShifts = shifts.Where(s => s.LocationId == l.Key).ToList();
                var closed = branchShifts.Where(s => s.EndShiftAt.HasValue && s.EndShiftAmount.HasValue && s.ExpectedCash.HasValue).ToList();
                return new DashboardBranchTodayDto
                {
                    LocationId = l.Key,
                    Name = l.Value,
                    ShiftStatus = branchShifts.Count == 0 ? "Not opened"
                        : branchShifts.Any(s => !s.EndShiftAt.HasValue) ? "Open"
                        : "Closed",
                    CollectionsToday = money.Where(e => e.LocationId == l.Key && e.At >= todayStart && e.At <= nowUtc).Sum(e => e.Amount),
                    CashOverShort = closed.Count == 0 ? null : closed.Sum(s => s.EndShiftAmount!.Value - s.ExpectedCash!.Value),
                };
            })
            .OrderBy(b => b.Name)
            .ToList();
    }

    // Philippine date of the first order, the start of "All dates".
    private async Task<DateOnly?> FirstSaleDateAsync(int? locationId, CancellationToken cancellationToken)
    {
        var first = await _db.Orders
            .AsNoTracking()
            .Where(o => !locationId.HasValue || o.LocationId == locationId)
            .MinAsync(o => (DateTime?)o.CreatedAt, cancellationToken);
        return first.HasValue ? DateOnly.FromDateTime(first.Value + ManilaOffset) : null;
    }

    private static DateTime ToUtc(DateOnly manilaDate) =>
        DateTime.SpecifyKind(manilaDate.ToDateTime(TimeOnly.MinValue) - ManilaOffset, DateTimeKind.Utc);
}
