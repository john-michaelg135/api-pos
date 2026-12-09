using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Api.Contracts.Analytics;
using Api.Middlewares;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Applications.Services;

/// <summary>
/// The specialized reports beside the Sales Summary (issue #57): Daily Sales, Product Performance,
/// Inventory, Employee Performance, Discounts/Voids/Refunds and the Retail Overview. They are built from
/// the same sales facts as the Sales Summary, so a total in one agrees with the same total in another.
/// Access is checked here, on the server, for totals, detail rows and anything exported from them.
/// </summary>
public partial class AnalyticsService
{
    // Staff numbers start at 1000; 0 and 1 are the old "unknown" placeholders (see PosStaffUser).
    private const int FirstStaffNumber = 1000;
    private const string NotRecorded = "Not recorded";
    private const string Uncategorized = "Uncategorized";

    // The POS records selling prices but no product cost (products sync from SCM without a unit cost),
    // so COGS, gross profit and margin stay null and Product Performance doesn't show them.

    // ────────────────────────────────────────────────────
    // Daily Sales: close one branch for one business day.
    // ────────────────────────────────────────────────────

    public async Task<DailySalesReportDto> GetDailySalesAsync(DateOnly? date, int? locationId, CancellationToken cancellationToken = default)
    {
        var viewer = Authorize(ReportAccess.DailySales, locationId);
        // One branch: the one asked for, else the viewer's own (assigned) branch.
        int? branch = locationId;
        if (!branch.HasValue && !viewer.SeesAllBranches && viewer.LocationIds.Length > 0) branch = viewer.LocationIds[0];
        if (!branch.HasValue) throw new ReportAccessException(400, "Daily Sales is for one branch: pick a branch.");

        var day = date ?? ManilaDate(DateTime.UtcNow);
        var (from, to) = ManilaDay(day);
        var facts = await LoadSalesFactsAsync(branch, from, to, cancellationToken);
        var saleFacts = facts.Where(f => !f.IsLoss).ToList();
        var totals = Totals(facts);

        var report = new DailySalesReportDto
        {
            Scope = await ScopeAsync(ReportAccess.DailySales, "Daily Sales", from, to, branch),
            Totals = totals,
            ByCategory = Lines(ProductFacts(saleFacts), f => CategoryLabel(f.Category), totals.NetSales),
            TopProducts = Products(saleFacts, totals.GrossSales)
                .Where(p => p.UnitsSold > 0)
                .OrderByDescending(p => p.UnitsSold)
                .ThenByDescending(p => p.NetSales)
                .ThenBy(p => p.ProductName)
                .Take(5)
                .ToList(),
            ByTender = Lines(saleFacts, f => f.Payment, totals.NetSales),
            Drawer = viewer.SeesDrawer ? await DrawerAsync(branch, day, day, cancellationToken) : null,
            Staff = await StaffActivityAsync(facts, viewer, branch, from, to, cancellationToken),
        };
        report.Scope.BusinessDate = day.ToString("yyyy-MM-dd");
        report.Scope.DateBasis = "Sales on the business day they were completed (12:00 AM to 11:59 PM, Philippine time); returns on the day their refund was approved.";
        if (report.Drawer != null)
            report.Scope.Limitations.Add("Close notes aren't recorded with a drawer count yet, so none are shown.");
        return Seal(report, report.Scope, branch);
    }

    // ────────────────────────────────────────────────────
    // Product Performance
    // ────────────────────────────────────────────────────

    public async Task<ProductPerformanceReportDto> GetProductPerformanceAsync(AnalyticsFilterDto filter, CancellationToken cancellationToken = default)
    {
        Authorize(ReportAccess.ProductPerformance, filter.LocationId);
        var facts = await LoadSalesFactsAsync(filter.LocationId, filter.DateFrom, filter.DateTo, cancellationToken);
        var report = new ProductPerformanceReportDto
        {
            Scope = await ScopeAsync(ReportAccess.ProductPerformance, "Product Performance", filter.DateFrom, filter.DateTo, filter.LocationId),
        };
        report.Scope.DateBasis = "Units and sales when the sale was completed; returns when the refund was approved. On hand is the live balance.";
        report.Scope.SnapshotAt = DateTime.UtcNow;

        var onHand = await StockOnHandAsync(filter.LocationId, cancellationToken);
        var sold = ProductFacts(facts.Where(f => !f.IsLoss))
            .GroupBy(f => f.VariationId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var rows = new List<ProductPerformanceRowDto>();
        foreach (var (variationId, lines) in sold)
        {
            var first = lines[0];
            var gross = lines.Sum(f => f.Gross);
            var discounts = lines.Sum(f => f.Discount);
            var returns = lines.Sum(f => f.Returns);
            onHand.TryGetValue(variationId, out var stock);
            rows.Add(ProductRow(variationId, first.Sku, first.ProductName, first.VariationName, first.Category,
                lines.Sum(f => f.Units), lines.Sum(f => f.UnitsReturned), gross, discounts, returns, stock?.OnHand));
        }

        // Stocked products with no sales in the period, so idle stock can be found.
        foreach (var stock in onHand.Values.Where(s => s.OnHand > 0 && !sold.ContainsKey(s.VariationId)))
        {
            rows.Add(ProductRow(stock.VariationId, stock.Sku, stock.ProductName, stock.VariationName, stock.Category,
                0, 0, 0, 0, 0, stock.OnHand));
        }

        report.Rows = rows
            .OrderByDescending(r => r.NetSales)
            .ThenByDescending(r => r.UnitsSold)
            .ThenBy(r => r.ProductName)
            .ToList();
        report.TopSellers = rows.Where(r => r.UnitsSold > 0)
            .OrderByDescending(r => r.UnitsSold).ThenByDescending(r => r.NetSales).ThenBy(r => r.ProductName)
            .Take(10).ToList();
        report.SlowMovers = rows.Where(r => r.OnHand > 0)
            .OrderBy(r => r.UnitsSold).ThenBy(r => r.NetSales).ThenByDescending(r => r.OnHand).ThenBy(r => r.ProductName)
            .Take(10).ToList();
        // Unavailable margins are left out of the margin rankings.
        var withMargin = rows.Where(r => r.GrossMarginPercent.HasValue).ToList();
        report.HighMargin = withMargin.OrderByDescending(r => r.GrossMarginPercent).Take(10).ToList();
        report.LowMargin = withMargin.OrderBy(r => r.GrossMarginPercent).Take(10).ToList();
        report.Totals = ProductTotals(rows);
        return Seal(report, report.Scope, filter.LocationId);
    }

    private static ProductPerformanceRowDto ProductRow(
        int variationId, string sku, string product, string variation, string category,
        int unitsSold, int unitsReturned, decimal gross, decimal discounts, decimal returns, int? onHand)
    {
        var net = gross - discounts - returns;
        return new ProductPerformanceRowDto
        {
            VariationId = variationId,
            Sku = sku,
            ProductName = product,
            VariationName = variation,
            Category = CategoryLabel(category),
            UnitsSold = unitsSold,
            UnitsReturned = unitsReturned,
            GrossSales = gross,
            Discounts = discounts,
            Returns = returns,
            NetSales = net,
            // No product cost is recorded, so there is no COGS.
            Cogs = null,
            GrossProfit = null,
            GrossMarginPercent = null,
            MarginNote = net == 0 ? "Unavailable: no net sales" : "Unavailable: no historical cost recorded",
            OnHand = onHand,
            StockedNoSales = onHand > 0 && unitsSold == 0,
        };
    }

    private static ProductPerformanceTotalsDto ProductTotals(List<ProductPerformanceRowDto> rows)
    {
        var netSales = rows.Sum(r => r.NetSales);
        var costed = rows.Where(r => r.Cogs.HasValue).ToList();
        var cogs = costed.Count > 0 ? costed.Sum(r => r.Cogs!.Value) : (decimal?)null;
        var costedNet = costed.Sum(r => r.NetSales);
        var profit = cogs.HasValue ? costedNet - cogs.Value : (decimal?)null;
        return new ProductPerformanceTotalsDto
        {
            Products = rows.Count,
            UnitsSold = rows.Sum(r => r.UnitsSold),
            UnitsReturned = rows.Sum(r => r.UnitsReturned),
            NetSales = netSales,
            Cogs = cogs,
            GrossProfit = profit,
            GrossMarginPercent = profit.HasValue && costedNet != 0 ? Math.Round(profit.Value / costedNet * 100, 1) : null,
            CostCoveragePercent = netSales != 0 ? Math.Round(costedNet / netSales * 100, 1) : 0,
            ProductsMissingCost = rows.Count(r => !r.Cogs.HasValue && (r.UnitsSold > 0 || r.UnitsReturned > 0)),
            StockedNoSales = rows.Count(r => r.StockedNoSales),
        };
    }

    // ────────────────────────────────────────────────────
    // Inventory
    // ────────────────────────────────────────────────────

    public async Task<InventoryReportDto> GetInventoryAsync(AnalyticsFilterDto filter, CancellationToken cancellationToken = default)
    {
        Authorize(ReportAccess.Inventory, filter.LocationId);
        var snapshotAt = DateTime.UtcNow;
        var allowed = AllowedLocations(filter.LocationId);

        var stockQuery = _db.Stocks.AsNoTracking();
        if (allowed != null) stockQuery = stockQuery.Where(s => allowed.Contains(s.LocationId));
        var stocks = await stockQuery
            .Select(s => new { s.LocationId, s.VariationId, s.Quantity, s.MinThreshold })
            .ToListAsync(cancellationToken);

        var facts = await LoadSalesFactsAsync(filter.LocationId, filter.DateFrom, filter.DateTo, cancellationToken);

        // Stock movements in the period, by kind. Losses come from the loss facts (as in the Sales Summary),
        // so a transfer or a delivery can never show up as shrinkage.
        var movementQuery = _db.StockMovements.AsNoTracking()
            .Where(m => m.MovementType == "Receipt" || m.MovementType == "Refund" || m.MovementType == "Adjustment");
        if (allowed != null) movementQuery = movementQuery.Where(m => allowed.Contains(m.LocationId));
        if (filter.DateFrom.HasValue) movementQuery = movementQuery.Where(m => m.OccurredAt >= filter.DateFrom.Value);
        if (filter.DateTo.HasValue) movementQuery = movementQuery.Where(m => m.OccurredAt <= filter.DateTo.Value);
        var movements = await movementQuery
            .Select(m => new { m.LocationId, m.VariationId, m.MovementType, m.Reference, m.QuantityDelta })
            .ToListAsync(cancellationToken);

        var keys = stocks.Select(s => (s.LocationId, s.VariationId))
            .Concat(facts.Where(f => f.LocationId.HasValue && f.VariationId > 0 && !f.IsOtherIncome).Select(f => (f.LocationId!.Value, f.VariationId)))
            .Concat(movements.Select(m => (m.LocationId, m.VariationId)))
            .Distinct()
            .ToList();

        var variationIds = keys.Select(k => k.Item2).Distinct().ToList();
        var locationIds = keys.Select(k => k.Item1).Distinct().ToList();
        var variations = await _db.ProductVariations.AsNoTracking()
            .Where(v => variationIds.Contains(v.VariationId))
            .Select(v => new { v.VariationId, v.Sku, v.VariationName, v.Product.ProductName, v.Product.ProductCategory })
            .ToDictionaryAsync(v => v.VariationId, cancellationToken);
        var places = await _db.Locations.AsNoTracking()
            .Where(l => locationIds.Contains(l.LocationId))
            .ToDictionaryAsync(l => l.LocationId, cancellationToken);

        var stockByKey = stocks.GroupBy(s => (s.LocationId, s.VariationId))
            .ToDictionary(g => g.Key, g => (OnHand: g.Sum(s => s.Quantity), Min: g.Max(s => LowStockThreshold.For(s.MinThreshold))));
        var factsByKey = facts.Where(f => f.LocationId.HasValue && !f.IsOtherIncome)
            .GroupBy(f => (f.LocationId!.Value, f.VariationId))
            .ToDictionary(g => g.Key, g => g.ToList());
        var movesByKey = movements.GroupBy(m => (m.LocationId, m.VariationId))
            .ToDictionary(g => g.Key, g => g.ToList());

        var rows = new List<InventoryRowDto>();
        foreach (var key in keys)
        {
            variations.TryGetValue(key.Item2, out var v);
            places.TryGetValue(key.Item1, out var place);
            var stock = stockByKey.GetValueOrDefault(key);
            var keyFacts = factsByKey.GetValueOrDefault(key) ?? [];
            var keyMoves = movesByKey.GetValueOrDefault(key) ?? [];
            var losses = keyFacts.Where(f => f.IsLoss).ToList();
            var lossValue = losses.Sum(f => f.LossValue);

            rows.Add(new InventoryRowDto
            {
                LocationId = key.Item1,
                Branch = BranchLabel(place),
                VariationId = key.Item2,
                Sku = v?.Sku ?? string.Empty,
                ProductName = v?.ProductName ?? "Unknown",
                VariationName = v?.VariationName ?? "Unknown",
                Category = CategoryLabel(v?.ProductCategory),
                OnHand = stock.OnHand,
                MinThreshold = stock.Min,
                StockStatus = stock.OnHand <= 0 ? "Out of stock"
                    : stock.Min > 0 && stock.OnHand < stock.Min ? "Low stock"
                    : "In stock",
                UnitsSold = keyFacts.Sum(f => f.Units),
                TransfersIn = keyMoves.Where(m => m.MovementType == "Receipt" && IsTransferReference(m.Reference)).Sum(m => m.QuantityDelta),
                DeliveriesIn = keyMoves.Where(m => m.MovementType == "Receipt" && !IsTransferReference(m.Reference)).Sum(m => m.QuantityDelta),
                ReturnsToStock = keyMoves.Where(m => m.MovementType == "Refund").Sum(m => m.QuantityDelta),
                Adjustments = keyMoves.Where(m => m.MovementType == "Adjustment").Sum(m => m.QuantityDelta),
                UnitsLost = losses.Sum(f => f.UnitsLost),
                LossValue = lossValue,
                LossesByReason = LossLines(losses, lossValue),
            });
        }

        var allLosses = facts.Where(f => f.IsLoss).ToList();
        var report = new InventoryReportDto
        {
            Scope = await ScopeAsync(ReportAccess.Inventory, "Inventory", filter.DateFrom, filter.DateTo, filter.LocationId),
            Rows = rows
                .OrderBy(r => r.StockStatus == "Out of stock" ? 0 : r.StockStatus == "Low stock" ? 1 : 2)
                .ThenBy(r => r.Branch)
                .ThenBy(r => r.ProductName)
                .ThenBy(r => r.VariationName)
                .ToList(),
            LossesByReason = LossLines(allLosses, allLosses.Sum(f => f.LossValue)),
        };
        report.Scope.SnapshotAt = snapshotAt;
        report.Scope.DateBasis = "On hand is the live balance at the snapshot time; sold, received, returned and lost units are for the period.";
        report.Scope.Limitations.Add("Historical closing stock and stockout duration aren't shown: the POS keeps the live balance, and its movement history doesn't cover every past correction well enough to rebuild an earlier balance.");
        report.Scope.Limitations.Add("Loss values are at selling price (the same basis as the Sales Summary's system losses): the POS records no product cost.");
        report.Totals = InventoryTotals(report.Rows, report.LossesByReason);
        return Seal(report, report.Scope, filter.LocationId);
    }

    private static InventoryTotalsDto InventoryTotals(List<InventoryRowDto> rows, List<SalesReportLossLineDto> losses) => new()
    {
        Skus = rows.Count,
        OnHand = rows.Sum(r => r.OnHand),
        OutOfStock = rows.Count(r => r.StockStatus == "Out of stock"),
        LowStock = rows.Count(r => r.StockStatus == "Low stock"),
        UnitsSold = rows.Sum(r => r.UnitsSold),
        TransfersIn = rows.Sum(r => r.TransfersIn),
        DeliveriesIn = rows.Sum(r => r.DeliveriesIn),
        ReturnsToStock = rows.Sum(r => r.ReturnsToStock),
        UnitsLost = losses.Sum(l => l.UnitsLost),
        LossValue = losses.Sum(l => l.SystemLosses),
        PeriodCogs = null,
    };

    private static bool IsTransferReference(string? reference) =>
        reference != null && reference.StartsWith("Transfer", StringComparison.OrdinalIgnoreCase);

    private static List<SalesReportLossLineDto> LossLines(List<SalesFact> losses, decimal total) =>
        losses
            .GroupBy(f => new { Source = f.LossSource ?? LossSources.Recorded, Reason = f.LossReason ?? "Other" })
            .Select(g => new SalesReportLossLineDto
            {
                Source = g.Key.Source,
                Label = g.Key.Reason,
                LossCount = g.Select(f => f.LossKey).Distinct().Count(),
                UnitsLost = g.Sum(f => f.UnitsLost),
                SystemLosses = g.Sum(f => f.LossValue),
                Share = SharePercent(g.Sum(f => f.LossValue), total),
            })
            .OrderBy(l => Array.IndexOf(LossSources.Order, l.Source))
            .ThenByDescending(l => l.SystemLosses)
            .ThenBy(l => l.Label)
            .ToList();

    // ────────────────────────────────────────────────────
    // Employee Performance (General Manager and Owner)
    // ────────────────────────────────────────────────────

    public async Task<EmployeePerformanceReportDto> GetEmployeePerformanceAsync(AnalyticsFilterDto filter, CancellationToken cancellationToken = default)
    {
        Authorize(ReportAccess.EmployeePerformance, filter.LocationId);
        var facts = await LoadSalesFactsAsync(filter.LocationId, filter.DateFrom, filter.DateTo, cancellationToken);
        var (rows, unattributed) = await EmployeeRowsAsync(facts, filter.LocationId, filter.DateFrom, filter.DateTo, cancellationToken);
        var report = new EmployeePerformanceReportDto
        {
            Scope = await ScopeAsync(ReportAccess.EmployeePerformance, "Employee Performance", filter.DateFrom, filter.DateTo, filter.LocationId),
            Rows = rows,
            Unattributed = unattributed,
            TotalNetSales = rows.Sum(r => r.NetSales) + unattributed.NetSales,
            TotalTransactions = rows.Sum(r => r.Transactions) + unattributed.Transactions,
        };
        report.Scope.DateBasis = "Sales when completed, credited to the employee recorded on the sale; a return lowers that same employee's sales on the day it was approved.";
        report.Scope.Limitations.Add("Hours worked come from drawer shifts the employee both opened and counted; other employees' hours aren't recorded, so they show as unavailable.");
        report.Scope.Limitations.Add("A refund's approver appears in Discounts, Voids & Refunds, not here: approving a refund earns no credit for the sale.");
        return Seal(report, report.Scope, filter.LocationId);
    }

    private async Task<(List<EmployeePerformanceRowDto> Rows, UnattributedSalesDto Unattributed)> EmployeeRowsAsync(
        List<SalesFact> facts, int? locationId, DateTime? from, DateTime? to, CancellationToken cancellationToken)
    {
        // Sales and returns only: other income and system losses aren't anyone's sale.
        var selling = ProductFacts(facts.Where(f => !f.IsLoss));
        var attributed = selling.Where(f => f.StaffId >= FirstStaffNumber).ToList();
        var rest = selling.Where(f => !(f.StaffId >= FirstStaffNumber)).ToList();

        var names = await StaffNamesAsync(attributed.Select(f => f.StaffId!.Value), cancellationToken);
        var hours = await HoursWorkedAsync(locationId, from, to, cancellationToken);

        var rows = attributed
            .GroupBy(f => new { Staff = f.StaffId!.Value, f.Branch })
            .Select(g =>
            {
                var sales = g.Sum(f => f.Gross - f.Discount);
                var returns = g.Sum(f => f.Returns);
                var transactions = g.Where(f => f.OrderId.HasValue).Select(f => f.OrderId).Distinct().Count();
                return new EmployeePerformanceRowDto
                {
                    StaffId = g.Key.Staff,
                    Employee = names.GetValueOrDefault(g.Key.Staff, $"Staff #{g.Key.Staff}"),
                    Branch = g.Key.Branch,
                    Sales = sales,
                    Returns = returns,
                    NetSales = sales - returns,
                    Transactions = transactions,
                    AverageTransaction = transactions > 0 ? Math.Round(sales / transactions, 2) : null,
                    HoursWorked = hours.TryGetValue((g.Key.Staff, g.Key.Branch), out var h) ? h : null,
                };
            })
            .OrderByDescending(r => r.NetSales)
            .ThenByDescending(r => r.Transactions)
            .ThenBy(r => r.Employee)
            .ToList();
        for (var i = 0; i < rows.Count; i++) rows[i].Rank = i + 1;

        var restSales = rest.Sum(f => f.Gross - f.Discount);
        var restReturns = rest.Sum(f => f.Returns);
        return (rows, new UnattributedSalesDto
        {
            Sales = restSales,
            Returns = restReturns,
            NetSales = restSales - restReturns,
            Transactions = rest.Where(f => f.OrderId.HasValue).Select(f => f.OrderId).Distinct().Count(),
        });
    }

    // Hours from drawer shifts one person both opened and counted (by staff number and branch label).
    private async Task<Dictionary<(int, string), decimal>> HoursWorkedAsync(int? locationId, DateTime? from, DateTime? to, CancellationToken cancellationToken)
    {
        var allowed = AllowedLocations(locationId);
        var query = _db.StartingCashEntries.AsNoTracking()
            .Where(e => e.EndShiftAt != null && !e.AutoClosed && e.EndShiftAuthUserId == e.AuthUserId);
        if (allowed != null) query = query.Where(e => allowed.Contains(e.LocationId));
        if (from.HasValue)
        {
            var first = ManilaDate(from.Value);
            query = query.Where(e => e.BusinessDate >= first);
        }
        if (to.HasValue)
        {
            var last = ManilaDate(to.Value);
            query = query.Where(e => e.BusinessDate <= last);
        }
        var shifts = await query
            .Select(e => new { e.AuthUserId, e.CreatedAt, EndShiftAt = e.EndShiftAt!.Value, e.Location })
            .ToListAsync(cancellationToken);
        if (shifts.Count == 0) return new();

        var authIds = shifts.Select(s => s.AuthUserId).Distinct().ToList();
        var numbers = await _db.PosStaffUsers.AsNoTracking()
            .Where(u => authIds.Contains(u.AuthUserId))
            .ToDictionaryAsync(u => u.AuthUserId, u => u.Id, cancellationToken);

        return shifts
            .Where(s => numbers.ContainsKey(s.AuthUserId) && s.EndShiftAt > s.CreatedAt)
            .GroupBy(s => (numbers[s.AuthUserId], BranchLabel(s.Location)))
            .ToDictionary(g => g.Key, g => Math.Round((decimal)g.Sum(s => (s.EndShiftAt - s.CreatedAt).TotalHours), 1));
    }

    private async Task<StaffActivityDto> StaffActivityAsync(
        List<SalesFact> facts, ReportViewer viewer, int? locationId, DateTime? from, DateTime? to, CancellationToken cancellationToken)
    {
        var selling = ProductFacts(facts.Where(f => !f.IsLoss));
        var activity = new StaffActivityDto
        {
            StaffWithSales = selling.Where(f => f.OrderId.HasValue && f.StaffId >= FirstStaffNumber).Select(f => f.StaffId).Distinct().Count(),
            Transactions = selling.Where(f => f.OrderId.HasValue).Select(f => f.OrderId).Distinct().Count(),
        };
        // A branch Manager closes the day with the summary; employee figures are the General Manager's.
        if (viewer.SeesEmployees)
        {
            var (rows, unattributed) = await EmployeeRowsAsync(facts, locationId, from, to, cancellationToken);
            activity.Detail = "employee";
            activity.Employees = rows;
            activity.Unattributed = unattributed;
        }
        return activity;
    }

    // ────────────────────────────────────────────────────
    // Discounts, Voids & Refunds
    // ────────────────────────────────────────────────────

    public async Task<ExceptionsReportDto> GetExceptionsAsync(
        AnalyticsFilterDto filter, string? eventType, string? status, CancellationToken cancellationToken = default)
    {
        Authorize(ReportAccess.Exceptions, filter.LocationId);
        var events = await ExceptionEventsAsync(filter.LocationId, filter.DateFrom, filter.DateTo, cancellationToken);

        var report = new ExceptionsReportDto
        {
            Scope = await ScopeAsync(ReportAccess.Exceptions, "Discounts, Voids & Refunds", filter.DateFrom, filter.DateTo, filter.LocationId),
            // Each approved request once, on its approval date: the Sales Summary's returns.
            ApprovedReturns = events.Where(e => e.EventType == "Refund" && e.Status == "Approved").Sum(e => e.Amount),
            EventType = string.IsNullOrWhiteSpace(eventType) ? null : eventType.Trim(),
            Status = string.IsNullOrWhiteSpace(status) ? null : status.Trim(),
        };
        report.Scope.DateBasis = "Discounts by sale date; voids, cancellations and refunds by the date they were decided; requests still pending by the date they were filed.";
        report.Scope.Limitations.Add("Price overrides and comps aren't recorded by the POS, so they aren't listed.");

        var filtered = events
            .Where(e => string.IsNullOrWhiteSpace(eventType) || string.Equals(e.EventType, eventType, StringComparison.OrdinalIgnoreCase))
            .Where(e => string.IsNullOrWhiteSpace(status) || string.Equals(e.Status, status, StringComparison.OrdinalIgnoreCase))
            .ToList();
        report.Events = filtered.OrderByDescending(e => e.OccurredAt).ThenBy(e => e.Key).ToList();
        report.Summary = ExceptionSummary(filtered);
        return Seal(report, report.Scope, filter.LocationId);
    }

    private static readonly string[] ExceptionTypes = ["Discount", "Void", "Cancellation", "Refund"];

    private static List<ExceptionSummaryDto> ExceptionSummary(IEnumerable<ExceptionEventDto> events) =>
        events
            .GroupBy(e => new { e.EventType, e.Status })
            .Select(g => new ExceptionSummaryDto { EventType = g.Key.EventType, Status = g.Key.Status, Count = g.Count(), Amount = g.Sum(e => e.Amount) })
            .OrderBy(s => Array.IndexOf(ExceptionTypes, s.EventType))
            .ThenBy(s => s.Status)
            .ToList();

    private async Task<List<ExceptionEventDto>> ExceptionEventsAsync(int? locationId, DateTime? from, DateTime? to, CancellationToken cancellationToken)
    {
        bool InPeriod(DateTime at) => (!from.HasValue || at >= from.Value) && (!to.HasValue || at <= to.Value);
        var events = new List<ExceptionEventDto>();
        var staffIds = new List<int?>();
        var scoped = ScopeToLocations(_db.Orders.AsNoTracking(), locationId);

        // Discounts (Senior Citizen / PWD), on the day of the sale, from the same facts as the Sales Summary.
        var facts = await LoadSalesFactsAsync(locationId, from, to, cancellationToken);
        var discounted = facts.Where(f => f.Discount != 0 && f.OrderId.HasValue)
            .GroupBy(f => f.OrderId!.Value)
            .ToList();
        var discountIds = discounted.Select(g => g.Key).ToList();
        var discountOrders = await _db.Orders.AsNoTracking()
            .Where(o => discountIds.Contains(o.OrderId))
            .Select(o => new { o.OrderId, o.OrderNumber, o.SeniorPwdType, o.SeniorPwdName })
            .ToDictionaryAsync(o => o.OrderId, cancellationToken);
        foreach (var g in discounted)
        {
            var first = g.First();
            discountOrders.TryGetValue(g.Key, out var order);
            staffIds.Add(first.StaffId);
            events.Add(new ExceptionEventDto
            {
                Key = $"discount-{g.Key}",
                EventType = "Discount",
                OrderId = g.Key,
                OrderNumber = order?.OrderNumber ?? $"#{g.Key}",
                Branch = first.Branch,
                LocationId = first.LocationId,
                OccurredAt = first.At,
                Amount = g.Sum(f => f.Discount),
                Reason = order?.SeniorPwdType is { Length: > 0 } kind ? $"{(kind == "PWD" ? "PWD" : "Senior Citizen")} discount" : "Sales discount",
                Status = "Applied",
                InitiatedBy = StaffKey(first.StaffId),
                ApprovedBy = null,
                Detail = "Applied at checkout; no approval is recorded for a discount.",
            });
        }

        // Voids: each "Void Requested" status change is one request, decided by the next change.
        var voidOrders = await scoped
            .Where(o => o.StatusHistory.Any(h => h.NewStatus == "Void Requested"))
            .Select(o => new
            {
                o.OrderId,
                o.OrderNumber,
                o.Location,
                o.TotalAmount,
                History = o.StatusHistory.Select(h => new { h.Id, h.NewStatus, h.ChangedBy, h.Remarks, h.CreatedAt }).ToList(),
            })
            .ToListAsync(cancellationToken);
        foreach (var order in voidOrders)
        {
            var history = order.History.OrderBy(h => h.CreatedAt).ThenBy(h => h.Id).ToList();
            for (var i = 0; i < history.Count; i++)
            {
                var request = history[i];
                if (request.NewStatus != "Void Requested") continue;
                var decision = i + 1 < history.Count ? history[i + 1] : null;
                var outcome = decision == null ? "Pending"
                    : decision.NewStatus == "Voided" ? "Approved"
                    : "Rejected";
                var at = decision?.CreatedAt ?? request.CreatedAt;
                if (!InPeriod(at)) continue;
                staffIds.Add(request.ChangedBy);
                staffIds.Add(decision?.ChangedBy);
                events.Add(new ExceptionEventDto
                {
                    Key = $"void-{request.Id}",
                    EventType = "Void",
                    OrderId = order.OrderId,
                    OrderNumber = order.OrderNumber,
                    Branch = BranchLabel(order.Location),
                    LocationId = order.Location?.LocationId,
                    OccurredAt = at,
                    RequestedAt = request.CreatedAt,
                    DecidedAt = decision?.CreatedAt,
                    Amount = order.TotalAmount,
                    Reason = request.Remarks ?? string.Empty,
                    Status = outcome,
                    InitiatedBy = StaffKey(request.ChangedBy),
                    ApprovedBy = decision == null ? null : StaffKey(decision.ChangedBy),
                    Detail = outcome == "Rejected" ? decision?.Remarks : outcome == "Approved" ? "Sale cancelled on the day it was made; never counted as a sale." : null,
                });
            }
        }

        // Cancellations: an institutional order the client backed out of (not a void); its downpayment is kept.
        var cancelled = await scoped
            .Where(o => o.OrderStatus == "Cancelled")
            .Select(o => new
            {
                o.OrderId,
                o.OrderNumber,
                o.Location,
                o.TotalAmount,
                o.ApprovedBy,
                At = o.ApprovedAt ?? o.UpdatedAt,
                o.RejectionRemarks,
                o.PaymentStatus,
                Kept = o.Payments.Where(p => p.PaymentStatus == "Success").Sum(p => (decimal?)p.AmountPaid) ?? 0,
            })
            .ToListAsync(cancellationToken);
        foreach (var order in cancelled.Where(o => InPeriod(o.At)))
        {
            staffIds.Add(order.ApprovedBy);
            events.Add(new ExceptionEventDto
            {
                Key = $"cancel-{order.OrderId}",
                EventType = "Cancellation",
                OrderId = order.OrderId,
                OrderNumber = order.OrderNumber,
                Branch = BranchLabel(order.Location),
                LocationId = order.Location?.LocationId,
                OccurredAt = order.At,
                DecidedAt = order.At,
                Amount = order.TotalAmount,
                Reason = order.RejectionRemarks ?? "Cancelled by client",
                Status = "Cancelled",
                InitiatedBy = StaffKey(order.ApprovedBy),
                ApprovedBy = null,
                Detail = order.PaymentStatus == "Forfeited" && order.Kept > 0
                    ? $"Downpayment of ₱{order.Kept:N2} kept as other income."
                    : null,
            });
        }

        // Refund requests: the lines filed together are one request, counted once.
        var refundLines = await (
            from refund in _db.RefundRequests.AsNoTracking()
            join order in scoped on refund.OrderId equals order.OrderId
            where refund.Status == "Pending" || refund.Status == "Approved" || refund.Status == "Rejected"
            select new
            {
                refund.OrderId,
                order.OrderNumber,
                order.Location,
                refund.CreatedAt,
                refund.Status,
                refund.Reason,
                refund.RefundAmount,
                refund.QuantityToReturn,
                refund.RequestedBy,
                refund.ApprovedBy,
                DecidedAt = refund.Status == "Pending" ? null : (refund.DecidedAt ?? refund.ApprovedAt ?? (DateTime?)refund.UpdatedAt),
                OrderUnits = order.OrderItems.Sum(i => i.Quantity),
            }).ToListAsync(cancellationToken);
        foreach (var request in refundLines.GroupBy(r => new { r.OrderId, r.CreatedAt }))
        {
            var first = request.First();
            var at = first.DecidedAt ?? first.CreatedAt;
            if (!InPeriod(at)) continue;
            staffIds.Add(first.RequestedBy);
            staffIds.Add(first.ApprovedBy);
            events.Add(new ExceptionEventDto
            {
                Key = $"refund-{first.OrderId}-{first.CreatedAt.Ticks}",
                EventType = "Refund",
                OrderId = first.OrderId,
                OrderNumber = first.OrderNumber ?? $"#{first.OrderId}",
                Branch = BranchLabel(first.Location),
                LocationId = first.Location?.LocationId,
                OccurredAt = at,
                RequestedAt = first.CreatedAt,
                DecidedAt = first.DecidedAt,
                Amount = request.Sum(r => r.RefundAmount),
                Reason = first.Reason,
                Status = first.Status,
                InitiatedBy = StaffKey(first.RequestedBy),
                ApprovedBy = first.Status == "Pending" ? null : StaffKey(first.ApprovedBy),
                Partial = request.Sum(r => r.QuantityToReturn) < first.OrderUnits,
            });
        }

        // Whole-order refunds (marked Refunded without item requests), on their approval date.
        var wholeRefunds = await scoped
            .Where(o => o.OrderStatus == "Refunded" && o.ApprovedAt.HasValue
                && !_db.RefundRequests.Any(r => r.OrderId == o.OrderId && r.Status == "Approved"))
            .Select(o => new
            {
                o.OrderId,
                o.OrderNumber,
                o.Location,
                At = o.ApprovedAt!.Value,
                o.ApprovedBy,
                o.SubmittedBy,
                Amount = o.OrderItems.Sum(i => i.Subtotal),
            })
            .ToListAsync(cancellationToken);
        foreach (var order in wholeRefunds.Where(o => InPeriod(o.At)))
        {
            staffIds.Add(order.ApprovedBy);
            events.Add(new ExceptionEventDto
            {
                Key = $"refund-order-{order.OrderId}",
                EventType = "Refund",
                OrderId = order.OrderId,
                OrderNumber = order.OrderNumber,
                Branch = BranchLabel(order.Location),
                LocationId = order.Location?.LocationId,
                OccurredAt = order.At,
                DecidedAt = order.At,
                Amount = order.Amount,
                Reason = "Whole order refunded",
                Status = "Approved",
                InitiatedBy = NotRecorded,
                ApprovedBy = StaffKey(order.ApprovedBy),
                Partial = false,
            });
        }

        // Staff numbers to names, once for every event.
        var names = await StaffNamesAsync(staffIds.Where(id => id >= FirstStaffNumber).Select(id => id!.Value), cancellationToken);
        foreach (var e in events)
        {
            e.InitiatedBy = ResolveStaff(e.InitiatedBy, names);
            if (e.ApprovedBy != null) e.ApprovedBy = ResolveStaff(e.ApprovedBy, names);
        }
        return events;
    }

    // Events carry "staff:1042" until the names are looked up once for the whole report.
    private static string StaffKey(int? staffId) => staffId >= FirstStaffNumber ? $"staff:{staffId}" : NotRecorded;

    private static string ResolveStaff(string key, Dictionary<int, string> names) =>
        key.StartsWith("staff:", StringComparison.Ordinal) && int.TryParse(key["staff:".Length..], out var id)
            ? names.GetValueOrDefault(id, $"Staff #{id}")
            : key;

    // ────────────────────────────────────────────────────
    // Retail Overview
    // ────────────────────────────────────────────────────

    public async Task<RetailOverviewReportDto> GetRetailOverviewAsync(AnalyticsFilterDto filter, CancellationToken cancellationToken = default)
    {
        // Its sections reuse the specialized reports, which ask for the same period's sales: read it once.
        var outer = _factsRead;
        _factsRead ??= new();
        try { return await BuildRetailOverviewAsync(filter, cancellationToken); }
        finally { _factsRead = outer; }
    }

    private async Task<RetailOverviewReportDto> BuildRetailOverviewAsync(AnalyticsFilterDto filter, CancellationToken cancellationToken)
    {
        // Turned off for now (slow to build): refused before any figure is read.
        if (!_settings.RetailOverviewEnabled)
            throw new ReportAccessException(503, "The Retail Overview is turned off for now. Open the other reports instead.");
        var viewer = Authorize(ReportAccess.Overview, filter.LocationId);
        var scope = new AnalyticsFilterDto { DateFrom = filter.DateFrom, DateTo = filter.DateTo, LocationId = filter.LocationId };

        // Each section is the specialized report's own figures, so a drill-down reproduces them.
        var summary = await GetSalesReportAsync(scope, cancellationToken);
        var facts = await LoadSalesFactsAsync(filter.LocationId, filter.DateFrom, filter.DateTo, cancellationToken);
        var products = await GetProductPerformanceAsync(scope, cancellationToken);
        var inventory = await GetInventoryAsync(scope, cancellationToken);
        var exceptions = await GetExceptionsAsync(scope, null, null, cancellationToken);

        DrawerSectionDto? drawer = null;
        if (viewer.SeesDrawer)
        {
            var last = ManilaDate(filter.DateTo ?? DateTime.UtcNow);
            var first = filter.DateFrom.HasValue ? ManilaDate(filter.DateFrom.Value) : last.AddDays(-30);
            drawer = await DrawerAsync(filter.LocationId, first, last, cancellationToken);
        }

        var report = new RetailOverviewReportDto
        {
            Scope = await ScopeAsync(ReportAccess.Overview, "Retail Overview", filter.DateFrom, filter.DateTo, filter.LocationId),
            Current = summary.Current,
            Previous = summary.Previous,
            ByChannel = summary.ByChannel,
            ByPaymentMethod = summary.ByPaymentMethod,
            ByCategory = Lines(ProductFacts(facts.Where(f => !f.IsLoss)), f => CategoryLabel(f.Category), summary.Current.NetSales),
            PendingRefunds = summary.PendingRefunds.Closing,
            Profit = products.Totals,
            Inventory = inventory.Totals,
            Exceptions = exceptions.Summary,
            Drawer = drawer,
            Staff = await StaffActivityAsync(facts, viewer, filter.LocationId, filter.DateFrom, filter.DateTo, cancellationToken),
        };
        report.Scope.SnapshotAt = inventory.Scope.SnapshotAt;
        report.Scope.Limitations.AddRange(products.Scope.Limitations.Concat(inventory.Scope.Limitations).Distinct());
        if (drawer != null && !filter.DateFrom.HasValue)
            report.Scope.Limitations.Add("Drawer counts cover the last 31 days when the period has no start date.");

        var actions = new List<OverviewActionDto>();
        var today = ManilaDate(DateTime.UtcNow).ToString("yyyy-MM-dd");
        if (drawer != null)
        {
            actions.AddRange(drawer.Shifts
                .Where(s => s.Variance is { } v && v != 0)
                .OrderBy(s => s.Variance)
                .Take(5)
                .Select(s => new OverviewActionDto
                {
                    Kind = "drawer-variance",
                    Title = s.Variance < 0 ? "Review the drawer shortage" : "Review the drawer overage",
                    Branch = s.Branch,
                    Reference = $"Shift of {s.BusinessDate}, opened by {s.OpenedBy}",
                    Value = s.Variance,
                    ValueLabel = s.Variance < 0 ? "Short" : "Over",
                    Report = ReportAccess.DailySales,
                    BusinessDate = s.BusinessDate,
                    LocationId = s.LocationId,
                }));
            actions.AddRange(drawer.Shifts
                .Where(s => s.CountedCash == null && s.BusinessDate != today)
                .Take(5)
                .Select(s => new OverviewActionDto
                {
                    Kind = "drawer-uncounted",
                    Title = "Count the drawer: no closing count was recorded",
                    Branch = s.Branch,
                    Reference = $"Shift of {s.BusinessDate}, opened by {s.OpenedBy}",
                    Value = s.ExpectedCash,
                    ValueLabel = "Expected cash",
                    Report = ReportAccess.DailySales,
                    BusinessDate = s.BusinessDate,
                    LocationId = s.LocationId,
                }));
        }
        actions.AddRange(summary.PendingRefunds.OpenRequests
            .Where(r => r.DaysOpen >= 3)
            .Take(5)
            .Select(r => new OverviewActionDto
            {
                Kind = "refund-waiting",
                Title = $"Decide the refund request waiting {r.DaysOpen} days",
                Branch = r.Branch,
                Reference = r.OrderNumber,
                Value = r.Amount,
                ValueLabel = "Requested",
                Report = ReportAccess.Exceptions,
            }));
        actions.AddRange(inventory.Rows
            .Where(r => r.StockStatus == "Out of stock" && r.UnitsSold > 0)
            .OrderByDescending(r => r.UnitsSold)
            .Take(5)
            .Select(r => new OverviewActionDto
            {
                Kind = "out-of-stock",
                Title = "Restock a selling item that is out of stock",
                Branch = r.Branch,
                Reference = $"{r.Sku} {r.ProductName} ({r.VariationName})".Trim(),
                Value = r.UnitsSold,
                ValueLabel = "Units sold in the period",
                Report = ReportAccess.Inventory,
                LocationId = r.LocationId,
            }));
        actions.AddRange(inventory.Rows
            .Where(r => r.OnHand > 0 && r.UnitsSold == 0)
            .OrderByDescending(r => r.OnHand)
            .Take(5)
            .Select(r => new OverviewActionDto
            {
                Kind = "stocked-no-sales",
                Title = "Inspect a stocked item with no sales",
                Branch = r.Branch,
                Reference = $"{r.Sku} {r.ProductName} ({r.VariationName})".Trim(),
                Value = r.OnHand,
                ValueLabel = "Units on hand",
                Report = ReportAccess.ProductPerformance,
                LocationId = r.LocationId,
            }));
        report.Actions = actions;
        return Seal(report, report.Scope, filter.LocationId);
    }

    // ────────────────────────────────────────────────────
    // Filter choices
    // ────────────────────────────────────────────────────

    public async Task<ReportFilterOptionsDto> GetReportFilterOptionsAsync(int? locationId, CancellationToken cancellationToken = default)
    {
        var viewer = Authorize(ReportAccess.SalesSummary, locationId);
        var options = new ReportFilterOptionsDto
        {
            Reports = ReportAccess.All
                .Where(viewer.MayOpen)
                .Where(r => r != ReportAccess.Overview || _settings.RetailOverviewEnabled)
                .ToList(),
            Categories = (await _db.Products.AsNoTracking()
                    .Select(p => p.ProductCategory)
                    .Distinct()
                    .ToListAsync(cancellationToken))
                .Select(CategoryLabel)
                .Distinct()
                .OrderBy(c => c)
                .ToList(),
        };
        var scoped = ScopeToLocations(_db.Orders.AsNoTracking(), locationId);
        options.PaymentMethods = (await scoped.Select(o => o.PaymentMethod).Distinct().ToListAsync(cancellationToken))
            .Select(PaymentLabel)
            .Distinct()
            .OrderBy(m => m)
            .ToList();
        if (viewer.SeesEmployees)
        {
            var ids = await scoped
                .Where(o => o.SubmittedBy >= FirstStaffNumber)
                .Select(o => o.SubmittedBy!.Value)
                .Distinct()
                .ToListAsync(cancellationToken);
            var names = await StaffNamesAsync(ids, cancellationToken);
            options.Cashiers = ids
                .Select(id => new ReportStaffOptionDto { StaffId = id, Name = names.GetValueOrDefault(id, $"Staff #{id}") })
                .OrderBy(c => c.Name)
                .ToList();
        }
        return options;
    }

    // ────────────────────────────────────────────────────
    // Shared pieces
    // ────────────────────────────────────────────────────

    // A report's fingerprint: every figure and its scope, but not when it was read (GeneratedAt, SnapshotAt)
    // or how long a refund request has waited, so two loads of the same figures agree.
    private T Seal<T>(T report, ReportScopeDto scope, int? locationId)
    {
        scope.Fingerprint = string.Empty;
        var node = JsonSerializer.SerializeToNode(report, FingerprintJson)!.AsObject();
        if (node["Scope"] is JsonObject s)
        {
            s.Remove("GeneratedAt");
            s.Remove("SnapshotAt");
            s.Remove("Fingerprint");
            s["Locations"] = JsonSerializer.SerializeToNode(AllowedLocations(locationId)?.Distinct().OrderBy(id => id).ToArray());
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(node.ToJsonString(FingerprintJson)));
        scope.Fingerprint = Convert.ToHexStringLower(hash.AsSpan(0, 16));
        return report;
    }

    private static readonly JsonSerializerOptions FingerprintJson = new() { WriteIndented = false };

    // Drawer shifts for business days in [first, last], reconciled by the Money Audit's rules.
    private async Task<DrawerSectionDto> DrawerAsync(int? locationId, DateOnly first, DateOnly last, CancellationToken cancellationToken)
    {
        var allowed = AllowedLocations(locationId);
        var query = _db.StartingCashEntries.AsNoTracking()
            .Include(e => e.Location)
            .Where(e => e.BusinessDate >= first && e.BusinessDate <= last);
        if (allowed != null) query = query.Where(e => allowed.Contains(e.LocationId));
        var entries = await query.OrderBy(e => e.BusinessDate).ThenBy(e => e.LocationId).Take(500).ToListAsync(cancellationToken);

        var totals = entries.Count == 0
            ? new Dictionary<int, ShiftCashTotals>()
            : await _shiftTotals(entries.Select(e => e.Id).ToArray(), DateTime.UtcNow, cancellationToken);

        var shifts = entries.Select(e =>
        {
            var t = totals.GetValueOrDefault(e.Id, ShiftCashTotals.Zero);
            var expected = t.ExpectedCash(e.Amount);
            var counted = e.EndShiftAmount;
            return new DrawerShiftDto
            {
                EntryId = e.Id,
                LocationId = e.LocationId,
                Branch = BranchLabel(e.Location),
                BusinessDate = e.BusinessDate.ToString("yyyy-MM-dd"),
                OpenedBy = e.CashierName,
                OpenedAt = e.CreatedAt,
                OpeningCash = e.Amount,
                CashTendered = t.CashTendered,
                ChangeGiven = t.ChangeGiven,
                KeptChange = t.KeptChange,
                CashSales = t.CashSales,
                CashRefunds = t.CashRefunds,
                NonCashReceipts = t.NonCashSales,
                ExpectedCash = expected,
                CountedCash = counted,
                Variance = counted.HasValue ? counted.Value - expected : null,
                Status = counted.HasValue ? "Counted" : "Awaiting count",
                AutoClosed = e.AutoClosed,
                CountedBy = counted.HasValue ? e.EndShiftCashierName : null,
                CountedAt = counted.HasValue ? e.EndShiftAt : null,
                CloseNotes = null,
            };
        }).ToList();

        var counted = shifts.Where(s => s.Variance.HasValue).ToList();
        return new DrawerSectionDto
        {
            Shifts = shifts,
            TotalVariance = counted.Count > 0 ? counted.Sum(s => s.Variance!.Value) : null,
            AwaitingCount = shifts.Count(s => !s.CountedCash.HasValue),
        };
    }

    // Stock on hand per variation across the scope's branches.
    private sealed record StockLine(int VariationId, string Sku, string ProductName, string VariationName, string Category, int OnHand);

    private async Task<Dictionary<int, StockLine>> StockOnHandAsync(int? locationId, CancellationToken cancellationToken)
    {
        var allowed = AllowedLocations(locationId);
        var query = _db.Stocks.AsNoTracking();
        if (allowed != null) query = query.Where(s => allowed.Contains(s.LocationId));
        var rows = await query
            .Select(s => new
            {
                s.VariationId,
                s.Quantity,
                s.Variation!.Sku,
                s.Variation.VariationName,
                s.Variation.Product.ProductName,
                s.Variation.Product.ProductCategory,
            })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(r => r.VariationId).ToDictionary(g => g.Key, g =>
        {
            var first = g.First();
            return new StockLine(g.Key, first.Sku ?? string.Empty, first.ProductName ?? "Unknown",
                first.VariationName ?? "Unknown", first.ProductCategory ?? string.Empty, g.Sum(r => r.Quantity));
        });
    }

    private async Task<Dictionary<int, string>> StaffNamesAsync(IEnumerable<int> staffIds, CancellationToken cancellationToken)
    {
        var ids = staffIds.Distinct().ToArray();
        if (ids.Length == 0) return new();
        var rows = await _db.PosStaffUsers.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.DisplayName, u.Username })
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(u => u.Id, u => string.IsNullOrWhiteSpace(u.DisplayName) ? u.Username : u.DisplayName!);
    }

    private async Task<ReportScopeDto> ScopeAsync(string report, string title, DateTime? from, DateTime? to, int? locationId)
    {
        var scope = new ReportScopeDto
        {
            Report = report,
            Title = title,
            PeriodFrom = from,
            PeriodTo = to,
            GeneratedAt = DateTime.UtcNow,
            LocationId = locationId,
        };
        if (locationId.HasValue)
        {
            var place = await _db.Locations.AsNoTracking().FirstOrDefaultAsync(l => l.LocationId == locationId.Value);
            scope.BranchLabel = BranchLabel(place);
        }
        else if (AllowedLocations(null) is { } mine)
        {
            scope.BranchLabel = mine.Length == 1 ? "Your branch" : "Your branches";
        }
        return scope;
    }

    // Sold and returned lines only: other income (forfeits, kept change) isn't a product.
    private static List<SalesFact> ProductFacts(IEnumerable<SalesFact> facts) => facts.Where(f => !f.IsOtherIncome).ToList();

    private static string CategoryLabel(string? category) => string.IsNullOrWhiteSpace(category) ? Uncategorized : category.Trim();

    // [start of the Philippine business day, its last tick], in UTC.
    private static (DateTime From, DateTime To) ManilaDay(DateOnly day) =>
        (ManilaMidnight(day), ManilaMidnight(day.AddDays(1)).AddTicks(-1));

    // Sales Summary filters (category, payment method, cashier).
    private void EnsureSummaryFilters(AnalyticsFilterDto filter)
    {
        if (filter.CashierId.HasValue && !ReportAccess.For(_httpContextAccessor.HttpContext?.GetCurrentUser()).SeesEmployees)
            throw new ReportAccessException(403, "Only the General Manager and the Owner can filter sales by employee.");
    }

    private static List<SalesFact> ApplyFilters(List<SalesFact> facts, AnalyticsFilterDto filter)
    {
        if (string.IsNullOrWhiteSpace(filter.Category) && string.IsNullOrWhiteSpace(filter.PaymentMethod) && !filter.CashierId.HasValue)
            return facts;
        return facts
            .Where(f => string.IsNullOrWhiteSpace(filter.Category)
                || (!f.IsOtherIncome && string.Equals(CategoryLabel(f.Category), filter.Category.Trim(), StringComparison.OrdinalIgnoreCase)))
            .Where(f => string.IsNullOrWhiteSpace(filter.PaymentMethod)
                || (!f.IsLoss && string.Equals(f.Payment, filter.PaymentMethod.Trim(), StringComparison.OrdinalIgnoreCase)))
            .Where(f => !filter.CashierId.HasValue || (!f.IsLoss && f.StaffId == filter.CashierId))
            .ToList();
    }

    private ReportViewer Authorize(string report, int? locationId)
    {
        var user = _httpContextAccessor.HttpContext?.GetCurrentUser();
        if (user == null) throw new ReportAccessException(401, "A valid POS session is required.");
        var viewer = ReportAccess.For(user);
        if (!viewer.MayOpen(report))
            throw new ReportAccessException(403, $"Your role can't open the {ReportAccess.Title(report)} report.");
        if (!viewer.SeesAllBranches)
        {
            if (viewer.LocationIds.Length == 0)
                throw new ReportAccessException(403, "You aren't assigned to a branch yet.");
            if (locationId.HasValue && !viewer.LocationIds.Contains(locationId.Value))
                throw new ReportAccessException(403, "You do not have access to this location.");
        }
        return viewer;
    }
}

/// <summary>Report switches from configuration (Reports section).</summary>
public sealed record ReportSettings(bool RetailOverviewEnabled)
{
    /// <summary>The Retail Overview is off unless Reports:RetailOverviewEnabled is true.</summary>
    public static readonly ReportSettings Default = new(RetailOverviewEnabled: false);

    public static ReportSettings From(IConfiguration configuration) =>
        new(RetailOverviewEnabled: string.Equals(configuration["Reports:RetailOverviewEnabled"], "true", StringComparison.OrdinalIgnoreCase));
}

/// <summary>A report request the viewer may not make (401/403), that is incomplete (400) or turned off (503).</summary>
public sealed class ReportAccessException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>What one signed-in person may see in the reports.</summary>
public sealed record ReportViewer(bool SeesEmployees, bool IsManagerLevel, bool SeesDrawer, bool SeesAllBranches, int[] LocationIds)
{
    public bool MayOpen(string report) => report switch
    {
        ReportAccess.DailySales or ReportAccess.SalesSummary => true,
        ReportAccess.EmployeePerformance => SeesEmployees,
        _ => IsManagerLevel,
    };
}

/// <summary>
/// Who opens which report (issue #57). Every Sales Report viewer gets Daily Sales and the Sales Summary;
/// Managers, the General Manager and the Owner get Product Performance, Inventory, Discounts/Voids/Refunds
/// and the Retail Overview; only the General Manager and the Owner get Employee Performance and employee
/// figures inside the other reports. Branches follow the existing entitlements.
/// </summary>
public static class ReportAccess
{
    public const string DailySales = "daily-sales";
    public const string SalesSummary = "sales-summary";
    public const string ProductPerformance = "product-performance";
    public const string Inventory = "inventory";
    public const string EmployeePerformance = "employee-performance";
    public const string Exceptions = "exceptions";
    public const string Overview = "overview";

    public static readonly string[] All = [DailySales, SalesSummary, ProductPerformance, Inventory, EmployeePerformance, Exceptions, Overview];

    public static string Title(string report) => report switch
    {
        DailySales => "Daily Sales",
        SalesSummary => "Sales Summary",
        ProductPerformance => "Product Performance",
        Inventory => "Inventory",
        EmployeePerformance => "Employee Performance",
        Exceptions => "Discounts, Voids & Refunds",
        Overview => "Retail Overview",
        _ => report,
    };

    public static ReportViewer For(CurrentUserContext? user)
    {
        if (user == null) return new ReportViewer(false, false, false, false, []);
        var seesEmployees = PosRoleAuthorization.IsAdministrator(user) || user.Role == "General Manager";
        var managerLevel = seesEmployees || PosRoleAuthorization.IsManager(user);
        // The Money Audit's rule (StartingCashController.RequireManager).
        var seesDrawer = managerLevel
            || user.Can(PosModules.OrderManagement, PosAction.Approve)
            || string.Equals(user.SubRole, "Manager", StringComparison.OrdinalIgnoreCase);
        return new ReportViewer(seesEmployees, managerLevel, seesDrawer, user.IsSuperUser, user.LocationIds);
    }
}
