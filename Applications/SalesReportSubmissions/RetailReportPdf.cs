using System.Globalization;
using Api.Contracts.Analytics;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Applications.SalesReportSubmissions;

/// <summary>One table on a signed report: real headers, rows of formatted text, an optional total row.</summary>
public sealed record ReportPdfTable(
    string Title,
    string Subtitle,
    string[] Headers,
    bool[] Right,
    List<string[]> Rows,
    string[]? Total = null,
    string Empty = "Nothing to show for this scope.");

/// <summary>A specialized report laid out for signing: key figures, numbered tables, notes.</summary>
public sealed record ReportPdfDocument(
    string Title,
    List<(string Label, string Value)> Details,
    List<(string Label, string Value)> Figures,
    List<ReportPdfTable> Tables,
    List<string> Notes,
    bool Landscape);

public sealed record RetailReportPdfInput(
    ReportPdfDocument Document,
    string PeriodLabel,
    string ScopeLabel,
    string SignerName,
    string SignerRole,
    DateTime SignedAtUtc,
    byte[] SignaturePng,
    string Reference);

/// <summary>
/// The signed PDF for the specialized reports (issue #57), in the Sales Report PDF's style:
/// running header, details strip, key figures, numbered tables, then the notes and the sign-off.
/// </summary>
public static class RetailReportPdf
{
    private const string Primary = "#5b2a86";
    private const string Ink = "#18181b";
    private const string Muted = "#71717a";
    private const string Rule = "#e4e4e7";
    private const string Tint = "#f4f4f5";
    private static readonly CultureInfo Ph = CultureInfo.InvariantCulture;

    static RetailReportPdf()
    {
        QuestPDF.Settings.License = LicenseType.Community;
    }

    public static byte[] Render(RetailReportPdfInput input) =>
        Document.Create(document => document.Page(page => Page(page, input)))
            .WithMetadata(new DocumentMetadata
            {
                Title = $"{input.Document.Title} | {input.ScopeLabel} | {input.PeriodLabel}",
                Author = input.SignerName,
                Subject = $"Signed POS {input.Document.Title} {input.Reference}",
                Creator = $"{SalesReportPdf.CompanyName} POS",
                Producer = $"{SalesReportPdf.CompanyName} POS",
            })
            .GeneratePdf();

    private static void Page(PageDescriptor page, RetailReportPdfInput input)
    {
        page.Size(input.Document.Landscape ? PageSizes.A4.Landscape() : PageSizes.A4);
        page.Margin(12, Unit.Millimetre);
        page.MarginBottom(14, Unit.Millimetre);
        page.PageColor(Colors.White);
        page.DefaultTextStyle(style => style.FontSize(8.5f).FontColor(Ink));

        page.Header().BorderBottom(2).BorderColor(Primary).PaddingBottom(8).Row(row =>
        {
            row.RelativeItem().Column(brand =>
            {
                brand.Item().Text(SalesReportPdf.CompanyName).FontSize(15).Bold().FontColor(Primary);
                brand.Item().PaddingTop(2).Text("Point of Sale").FontSize(7.5f).FontColor(Muted);
            });
            row.RelativeItem().AlignRight().Column(title =>
            {
                title.Item().AlignRight().Text(input.Document.Title).FontSize(11).Bold();
                title.Item().AlignRight().Text(input.PeriodLabel).FontSize(7.5f).FontColor(Muted);
                title.Item().AlignRight().Text(input.ScopeLabel).FontSize(7.5f).FontColor(Muted);
            });
        });

        page.Content().PaddingTop(10).Column(column =>
        {
            column.Spacing(14);
            column.Item().Border(0.75f).BorderColor(Rule).Background(Tint).Padding(8).Row(row =>
            {
                foreach (var (label, value) in input.Document.Details)
                    row.RelativeItem().PaddingRight(6).Column(c =>
                    {
                        c.Item().Text(label.ToUpperInvariant()).FontSize(6.5f).Bold().FontColor(Muted);
                        c.Item().PaddingTop(2).Text(value).FontSize(8.5f).SemiBold();
                    });
            });

            if (input.Document.Figures.Count > 0)
                column.Item().Row(row =>
                {
                    row.Spacing(8);
                    foreach (var (label, value) in input.Document.Figures)
                        row.RelativeItem().Border(0.75f).BorderColor(Rule).Background(Tint).Padding(8).Column(c =>
                        {
                            c.Item().Text(label.ToUpperInvariant()).FontSize(6.5f).Bold().FontColor(Muted);
                            c.Item().PaddingTop(3).Text(value).FontSize(13).Bold();
                        });
                });

            var number = 0;
            foreach (var table in input.Document.Tables)
                column.Item().Element(c => Table(c, ++number, table));

            column.Item().Element(c => NotesAndSignOff(c, input));
        });

        page.Footer().Row(row =>
        {
            row.RelativeItem().Text($"{SalesReportPdf.CompanyName} · {input.Document.Title} · For internal use · {input.Reference}").FontSize(7.5f).FontColor(Muted);
            row.ConstantItem(80).AlignRight().Text(text =>
            {
                text.DefaultTextStyle(style => style.FontSize(7.5f).FontColor(Muted));
                text.Span("Page ");
                text.CurrentPageNumber();
                text.Span(" of ");
                text.TotalPages();
            });
        });
    }

    private static void Table(IContainer container, int number, ReportPdfTable table)
    {
        container.Column(column =>
        {
            column.Item().ShowEntire().Column(heading =>
            {
                heading.Item().Text(text =>
                {
                    text.Span($"{number}. ").FontColor(Primary).Bold().FontSize(10.5f);
                    text.Span(table.Title).Bold().FontSize(10.5f);
                });
                if (!string.IsNullOrWhiteSpace(table.Subtitle))
                    heading.Item().PaddingTop(1).PaddingBottom(5).Text(table.Subtitle).FontSize(7.5f).FontColor(Muted);
            });

            if (table.Rows.Count == 0 && table.Total is null)
            {
                column.Item().PaddingVertical(10).AlignCenter().Text(table.Empty).FontColor(Muted);
                return;
            }

            column.Item().Table(grid =>
            {
                grid.ColumnsDefinition(cols =>
                {
                    for (var i = 0; i < table.Headers.Length; i++)
                        if (i == 0) cols.RelativeColumn(2.2f); else cols.RelativeColumn();
                });
                grid.Header(h =>
                {
                    for (var i = 0; i < table.Headers.Length; i++)
                    {
                        var box = h.Cell().Background(Tint).BorderBottom(0.75f).BorderColor(Rule).PaddingVertical(4).PaddingHorizontal(4);
                        (Right(table, i) ? box.AlignRight() : box).Text(table.Headers[i].ToUpperInvariant()).FontSize(6.2f).Bold().FontColor(Muted);
                    }
                });
                foreach (var row in table.Rows)
                    for (var i = 0; i < table.Headers.Length; i++)
                    {
                        var box = grid.Cell().BorderBottom(0.5f).BorderColor(Rule).PaddingVertical(4).PaddingHorizontal(4);
                        (Right(table, i) ? box.AlignRight() : box).Text(i < row.Length ? row[i] : string.Empty).FontSize(8f);
                    }
                if (table.Total is { } total)
                    for (var i = 0; i < table.Headers.Length; i++)
                    {
                        var box = grid.Cell().Background(Tint).BorderTop(1.25f).BorderColor(Muted).PaddingVertical(4).PaddingHorizontal(4);
                        (Right(table, i) ? box.AlignRight() : box).Text(i < total.Length ? total[i] : string.Empty).FontSize(8).SemiBold();
                    }
            });
        });
    }

    private static bool Right(ReportPdfTable table, int i) => i < table.Right.Length && table.Right[i];

    private static void NotesAndSignOff(IContainer container, RetailReportPdfInput input)
    {
        container.ShowEntire().Column(column =>
        {
            column.Item().Text("Notes to the report").Bold().FontSize(10.5f);
            column.Item().PaddingTop(4).Column(notes =>
            {
                notes.Spacing(2.5f);
                for (var i = 0; i < input.Document.Notes.Count; i++)
                {
                    var n = i + 1;
                    var note = input.Document.Notes[i];
                    notes.Item().Row(row =>
                    {
                        row.ConstantItem(14).Text($"{n}.").FontColor(Muted);
                        row.RelativeItem().Text(note).FontColor(Muted).FontSize(8);
                    });
                }
            });
            column.Item().PaddingTop(22).Row(row =>
            {
                row.Spacing(20);
                row.RelativeItem(1).Column(prepared =>
                {
                    prepared.Item().Height(44).BorderBottom(0.75f).BorderColor(Muted).AlignBottom().PaddingBottom(2)
                        .Text(input.SignerName).SemiBold().FontSize(9.5f);
                    prepared.Item().PaddingTop(3).Text($"Prepared by · {input.SignerRole}").FontSize(7.5f).FontColor(Muted);
                });
                row.RelativeItem(2).Column(signed =>
                {
                    signed.Item().Height(44).BorderBottom(0.75f).BorderColor(Muted).AlignBottom().AlignLeft()
                        .Height(42).Image(input.SignaturePng).FitArea();
                    signed.Item().PaddingTop(3).Text($"Signature · Signed {SalesReportPdf.ManilaTime(input.SignedAtUtc)} (Asia/Manila)").FontSize(7.5f).FontColor(Muted);
                });
            });
            column.Item().PaddingTop(8).Text($"Submission reference {input.Reference}").FontSize(7.5f).FontColor(Muted);
        });
    }

    // ── The specialized reports as documents ──

    private static string P(decimal n) => SalesReportPdf.Peso(n);
    private static string P(decimal? n) => n is { } v ? SalesReportPdf.Peso(v) : "Unavailable";
    private static string D(decimal n) => SalesReportPdf.Deduction(n);
    private static string C(decimal n) => SalesReportPdf.Count(n);
    private static string Pct(decimal? n) => n is { } v ? $"{v.ToString("0.0", Ph)}%" : "Unavailable";
    private static string Avg(SalesReportTotalsDto t) => t.Transactions > 0 ? P(t.AverageTransaction) : "Unavailable";
    private static string Time(DateTime? utc) => utc is { } v ? SalesReportPdf.ManilaTime(v) : "—";

    /// <summary>
    /// "Product · SKU · Packaging · Size". Variation names are stored as "SKU|Packaging|Size", so the
    /// SKU is written once, not again from the variation name.
    /// </summary>
    private static string Product(string productName, string? variationName, string? sku)
    {
        var code = sku?.Trim();
        var parts = (variationName ?? string.Empty).Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p != code);
        return string.Join(" · ", new[] { productName, code }.Concat(parts).Where(p => !string.IsNullOrWhiteSpace(p)));
    }

    private static bool[] R(int columns, params int[] left) =>
        Enumerable.Range(0, columns).Select(i => i > 0 && !left.Contains(i)).ToArray();

    private static List<string> Notes(ReportScopeDto scope)
    {
        var notes = new List<string> { scope.Units };
        if (!string.IsNullOrWhiteSpace(scope.DateBasis)) notes.Add(scope.DateBasis!);
        notes.AddRange(scope.Limitations);
        notes.Add($"{SalesReportPdf.CompanyName} is not VAT-registered; no output VAT is included in these amounts.");
        return notes;
    }

    private static List<(string, string)> Details(ReportScopeDto scope, string preparedBy)
    {
        var details = new List<(string, string)> { ("Branch", scope.BranchLabel) };
        if (scope.SnapshotAt.HasValue) details.Add(("Stock as of", Time(scope.SnapshotAt)));
        details.Add(("Prepared by", preparedBy));
        details.Add(("Generated", Time(scope.GeneratedAt)));
        return details;
    }

    private static ReportPdfTable Lines(string title, string heading, List<SalesReportLineDto> lines, SalesReportTotalsDto total) =>
        new(title, string.Empty, [heading, "Transactions", "Net sales", "% of net"], R(4),
            lines.Select(l => new[] { l.Label, C(l.Transactions), P(l.NetSales), Pct(l.Share) }).ToList(),
            ["Total", C(total.Transactions), P(total.NetSales), total.NetSales != 0 ? "100.0%" : "—"],
            "No sales in this scope.");

    private static ReportPdfTable Drawer(DrawerSectionDto drawer) =>
        new("Cash drawer", "Expected cash = opening cash + cash tendered − change given − cash refunds. Wallet receipts don't go into the drawer.",
            ["Shift", "Opening", "Tendered", "Change", "Cash refunds", "Expected", "Counted", "Variance"], R(8),
            drawer.Shifts.Select(s => new[]
            {
                $"{s.Branch}, {s.BusinessDate}, opened by {s.OpenedBy}",
                P(s.OpeningCash), P(s.CashTendered), D(s.ChangeGiven), D(s.CashRefunds), P(s.ExpectedCash),
                s.CountedCash is { } c ? P(c) : "Awaiting count",
                s.Variance is not { } v ? "Awaiting count" : v == 0 ? "Balanced" : v < 0 ? $"{P(-v)} short" : $"{P(v)} over",
            }).ToList(),
            Empty: "No cash drawer was opened for this scope.");

    private static ReportPdfTable Employees(List<EmployeePerformanceRowDto> rows, UnattributedSalesDto? un, decimal? totalNet = null, int? totalTx = null)
    {
        var lines = rows.Select(r => new[]
        {
            r.Rank.ToString(Ph), r.Employee, r.Branch, P(r.Sales), D(r.Returns), P(r.NetSales), C(r.Transactions),
            P(r.AverageTransaction), r.HoursWorked is { } h ? h.ToString("0.0", Ph) : "Unavailable", r.Upsells is { } u ? C(u) : "Unavailable",
        }).ToList();
        if (un != null)
            lines.Add(["—", "Unattributed", string.Empty, P(un.Sales), D(un.Returns), P(un.NetSales), C(un.Transactions), string.Empty, string.Empty, string.Empty]);
        var net = totalNet ?? rows.Sum(r => r.NetSales) + (un?.NetSales ?? 0);
        var tx = totalTx ?? rows.Sum(r => r.Transactions) + (un?.Transactions ?? 0);
        return new("Employees", "Ranked by net sales; the total agrees with the Sales Summary's net sales",
            ["Rank", "Employee", "Branch", "Sales", "Returns", "Net sales", "Transactions", "Avg transaction", "Hours", "Upsells"],
            R(10, 1, 2), lines, ["Total", string.Empty, string.Empty, string.Empty, string.Empty, P(net), C(tx), string.Empty, string.Empty, string.Empty],
            "No sales in this period.");
    }

    public static ReportPdfDocument Daily(DailySalesReportDto d, string preparedBy)
    {
        var t = d.Totals;
        var tables = new List<ReportPdfTable>
        {
            new("Sales", "Gross sales less discounts and approved returns", ["Particulars", "Amount"], R(2),
            [
                ["Gross sales", P(t.GrossSales)],
                ["Less: Sales discounts (Senior Citizen / PWD)", D(t.Discounts)],
                ["Less: Sales returns (approved refunds)", D(t.Returns)],
            ], ["Net sales", P(t.NetSales)]),
            Lines("Sales by category", "Category", d.ByCategory, t),
            Lines("Tender", "Payment method", d.ByTender, t),
            new("Top five products", "Best sellers by units", ["Product", "Units sold", "Net sales"], R(3),
                d.TopProducts.Select(p => new[] { Product(p.ProductName, p.VariationName, p.Sku), C(p.UnitsSold), P(p.NetSales) }).ToList(),
                Empty: "No products were sold on this business day."),
        };
        if (d.Drawer != null) tables.Add(Drawer(d.Drawer));
        tables.Add(d.Staff.Employees is { } employees
            ? Employees(employees, d.Staff.Unattributed)
            : new("Staff activity", string.Empty, ["Measure", "Value"], R(2),
                [["Staff who rang up sales", C(d.Staff.StaffWithSales)], ["Transactions", C(d.Staff.Transactions)]]));
        return new("Daily Sales", Details(d.Scope, preparedBy),
            [("Net sales", P(t.NetSales)), ("Transactions", C(t.Transactions)), ("Average sale value", Avg(t)), ("Units sold", C(t.UnitsSold))],
            tables, Notes(d.Scope), Landscape: d.Drawer != null);
    }

    public static ReportPdfDocument Products(ProductPerformanceReportDto d, string preparedBy)
    {
        string[] Row(ProductPerformanceRowDto r) =>
        [
            Product(r.ProductName, r.VariationName, r.Sku) + (r.StockedNoSales ? " (no sales)" : string.Empty),
            r.Category, C(r.UnitsSold), C(r.UnitsReturned), P(r.NetSales), r.OnHand is { } o ? C(o) : "—",
        ];
        // The POS records no product cost, so the report has no COGS, gross profit or margin.
        string[] headers = ["Product", "Category", "Sold", "Returned", "Net sales", "On hand"];
        var right = R(6, 1);
        var t = d.Totals;
        return new("Product Performance", Details(d.Scope, preparedBy),
            [("Net sales", P(t.NetSales)), ("Units sold", C(t.UnitsSold)), ("Units returned", C(t.UnitsReturned)), ("Stocked, no sales", C(t.StockedNoSales))],
            [
                new("Top sellers", "By units sold", headers, right, d.TopSellers.Select(Row).ToList(), Empty: "Nothing sold in this period."),
                new("Slow movers", "Stocked products with the fewest units sold", headers, right, d.SlowMovers.Select(Row).ToList(), Empty: "No stocked products in this scope."),
                new("All products", "Best net sales first", headers, right, d.Rows.Select(Row).ToList(),
                    ["Total", string.Empty, C(t.UnitsSold), C(t.UnitsReturned), P(t.NetSales), string.Empty]),
            ],
            Notes(d.Scope), Landscape: true);
    }

    public static ReportPdfDocument Inventory(InventoryReportDto d, string preparedBy)
    {
        var t = d.Totals;
        return new("Inventory", Details(d.Scope, preparedBy),
            [("Units on hand", C(t.OnHand)), ("Out of stock", C(t.OutOfStock)), ("Low stock", C(t.LowStock)), ("Recorded losses", P(t.LossValue))],
            [
                new("Recorded shrinkage by reason", "Transfers, deliveries and approved returns are never counted as losses",
                    ["Source", "Reason", "Records", "Units lost", "Value (selling price)"], R(5, 1),
                    d.LossesByReason.Select(l => new[] { l.Source, l.Label, C(l.LossCount), C(l.UnitsLost), P(l.SystemLosses) }).ToList(),
                    Empty: "No stock losses were recorded in this period."),
                new("Stock by branch and SKU", "Live on-hand balance, with what moved during the period",
                    ["Branch", "Product", "On hand", "Status", "Sold", "Transfers in", "Deliveries", "Returns", "Adjustments", "Lost", "Loss value"],
                    R(11, 1, 3),
                    d.Rows.Select(r => new[]
                    {
                        r.Branch, Product(r.ProductName, r.VariationName, r.Sku), C(r.OnHand), r.StockStatus, C(r.UnitsSold),
                        C(r.TransfersIn), C(r.DeliveriesIn), C(r.ReturnsToStock), C(r.Adjustments), C(r.UnitsLost), r.LossValue != 0 ? P(r.LossValue) : "—",
                    }).ToList(),
                    ["Total", string.Empty, C(t.OnHand), string.Empty, C(t.UnitsSold), C(t.TransfersIn), C(t.DeliveriesIn), C(t.ReturnsToStock), string.Empty, C(t.UnitsLost), P(t.LossValue)],
                    "No stock is recorded for this scope."),
            ],
            Notes(d.Scope), Landscape: true);
    }

    public static ReportPdfDocument EmployeePerformance(EmployeePerformanceReportDto d, string preparedBy) =>
        new("Employee Performance", Details(d.Scope, preparedBy),
            [("Net sales", P(d.TotalNetSales)), ("Transactions", C(d.TotalTransactions)),
             ("Employees with sales", C(d.Rows.Select(r => r.StaffId).Distinct().Count())), ("Unattributed net sales", P(d.Unattributed.NetSales))],
            [Employees(d.Rows, d.Unattributed, d.TotalNetSales, d.TotalTransactions)],
            Notes(d.Scope), Landscape: true);

    public static ReportPdfDocument Exceptions(ExceptionsReportDto d, string preparedBy) =>
        new("Discounts, Voids & Refunds", Details(d.Scope, preparedBy),
            new[] { "Discount", "Void", "Cancellation", "Refund" }.Select(type =>
            {
                var lines = d.Summary.Where(s => s.EventType == type).ToList();
                return (type == "Discount" ? "Discounts" : $"{type}s", $"{C(lines.Sum(l => l.Count))} · {P(lines.Sum(l => l.Amount))}");
            }).ToList(),
            [
                new("Summary", $"Approved refunds in the period: {P(d.ApprovedReturns)}, each request counted once",
                    ["Event", "Status", "Count", "Amount"], R(4, 1),
                    d.Summary.Select(s => new[] { s.EventType, s.Status, C(s.Count), P(s.Amount) }).ToList(),
                    Empty: "No discounts, voids, cancellations or refunds in this period."),
                new("Events", "Newest first",
                    ["Order", "Date", "Event", "Status", "Initiated by", "Approved by", "Reason", "Amount"], R(8, 1, 2, 3, 4, 5, 6),
                    d.Events.Select(e => new[]
                    {
                        $"{e.OrderNumber} · {e.Branch}", Time(e.OccurredAt), e.Partial == true ? $"{e.EventType} (partial)" : e.EventType,
                        e.Status, e.InitiatedBy, e.ApprovedBy ?? "—", e.Reason, P(e.Amount),
                    }).ToList(),
                    Empty: "No events match these filters."),
            ],
            Notes(d.Scope), Landscape: true);
}
