using Api.Contracts.Hrms;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Applications.Services;

/// <summary>
/// Cashier sales for HRMS, one row per cashier, branch and Manila business day
/// (HRMS-INTEGRATION-ANSWERS.md Part 5, net-sales-v1):
/// <list type="bullet">
/// <item>Scope: POS Store orders with a branch and a staff number (SubmittedBy 1000 and up).</item>
/// <item>Sale: Completed, Refund Requested or Refunded with at least one item, on the day it was placed; gross = TotalAmount.</item>
/// <item>Refund: approved refund requests (one unit price per order and variation) and older whole-order
/// refunds, on the day they were approved, credited to the original order's cashier and branch.</item>
/// </list>
/// </summary>
public sealed class HrmsCashierSalesService
{
    public const int MaxDays = 62; // the current and the previous month always fit
    private const int FirstStaffId = 1000;
    private static readonly string[] SaleStatuses = { "Completed", "Refund Requested", "Refunded" };
    private static readonly TimeSpan ManilaOffset = TimeSpan.FromHours(8); // the Philippines has no daylight saving

    private readonly PosDbContext _db;

    public HrmsCashierSalesService(PosDbContext db) => _db = db;

    public async Task<CashierSalesResponseDto> GetAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        // Manila midnight to Manila midnight, as UTC.
        var startUtc = DateTime.SpecifyKind(from.ToDateTime(TimeOnly.MinValue) - ManilaOffset, DateTimeKind.Utc);
        var endUtc = DateTime.SpecifyKind(to.AddDays(1).ToDateTime(TimeOnly.MinValue) - ManilaOffset, DateTimeKind.Utc);

        var scope = _db.Orders.AsNoTracking().Where(o =>
            o.OrderSource == "POS" && o.OrderType == "Store" &&
            o.LocationId != null && o.SubmittedBy >= FirstStaffId);

        var sales = await scope
            .Where(o => SaleStatuses.Contains(o.OrderStatus) && o.OrderItems.Any()
                && o.CreatedAt >= startUtc && o.CreatedAt < endUtc)
            .Select(o => new { StaffId = o.SubmittedBy!.Value, BranchId = o.LocationId!.Value, At = o.CreatedAt, o.TotalAmount })
            .ToListAsync(ct);

        var itemRefunds = await (
            from refund in _db.RefundRequests.AsNoTracking()
            join order in scope on refund.OrderId equals order.OrderId
            where refund.Status == "Approved" && refund.ApprovedAt >= startUtc && refund.ApprovedAt < endUtc
            select new
            {
                StaffId = order.SubmittedBy!.Value,
                BranchId = order.LocationId!.Value,
                At = refund.ApprovedAt!.Value,
                // One unit price per (order, variation), so a variation on two lines isn't refunded twice.
                Amount = refund.QuantityToReturn * _db.OrderItems
                    .Where(i => i.OrderId == refund.OrderId && i.VariationId == refund.VariationId)
                    .OrderBy(i => i.ItemId)
                    .Select(i => i.UnitPrice)
                    .FirstOrDefault(),
            }).ToListAsync(ct);

        // Older refunds of a whole order, made without per-item refund requests.
        var orderRefunds = await scope
            .Where(o => o.OrderStatus == "Refunded" && o.ApprovedAt >= startUtc && o.ApprovedAt < endUtc
                && !_db.RefundRequests.Any(r => r.OrderId == o.OrderId && r.Status == "Approved"))
            .Select(o => new
            {
                StaffId = o.SubmittedBy!.Value,
                BranchId = o.LocationId!.Value,
                At = o.ApprovedAt!.Value,
                Amount = o.OrderItems.Sum(i => i.Subtotal),
            })
            .ToListAsync(ct);

        var refunds = itemRefunds.Select(r => (r.StaffId, r.BranchId, r.At, r.Amount))
            .Concat(orderRefunds.Select(r => (r.StaffId, r.BranchId, r.At, r.Amount)));

        var rows = new Dictionary<(string Day, int StaffId, int BranchId), CashierSalesRowDto>();
        CashierSalesRowDto Row(DateTime at, int staffId, int branchId)
        {
            var key = (Day(at), staffId, branchId);
            if (!rows.TryGetValue(key, out var row))
                rows[key] = row = new CashierSalesRowDto { BusinessDate = key.Item1, StaffId = staffId, BranchId = branchId };
            return row;
        }

        foreach (var sale in sales)
        {
            var row = Row(sale.At, sale.StaffId, sale.BranchId);
            row.Orders++;
            row.GrossSales += sale.TotalAmount;
        }
        foreach (var refund in refunds)
            Row(refund.At, refund.StaffId, refund.BranchId).RefundAmount += refund.Amount;

        var staffIds = rows.Keys.Select(k => k.StaffId).Distinct().ToList();
        var portalIds = await _db.PosStaffUsers.AsNoTracking()
            .Where(s => staffIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, s => s.AuthUserId, ct);
        var branchIds = rows.Keys.Select(k => k.BranchId).Distinct().ToList();
        var branches = await _db.Locations.AsNoTracking()
            .Where(l => branchIds.Contains(l.LocationId))
            .ToDictionaryAsync(l => l.LocationId, l => new { l.LocationName, l.LocationType }, ct);

        foreach (var row in rows.Values)
        {
            row.PortalUserId = portalIds.GetValueOrDefault(row.StaffId);
            if (branches.TryGetValue(row.BranchId, out var branch))
            {
                row.BranchName = branch.LocationName;
                row.BranchType = branch.LocationType;
            }
            row.NetSales = row.GrossSales - row.RefundAmount;
        }

        return new CashierSalesResponseDto
        {
            From = from.ToString("yyyy-MM-dd"),
            To = to.ToString("yyyy-MM-dd"),
            GeneratedAt = DateTime.UtcNow,
            Rows = rows.Values
                .OrderBy(r => r.BusinessDate, StringComparer.Ordinal)
                .ThenBy(r => r.BranchId)
                .ThenBy(r => r.StaffId)
                .ToList(),
        };
    }

    private static string Day(DateTime utc) => (utc + ManilaOffset).ToString("yyyy-MM-dd");
}
