using System.Globalization;
using Api.Contracts.Analytics;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Applications.SalesReportSubmissions;

/// <summary>What goes on the signed PDF besides the report's own figures.</summary>
public sealed record SalesReportPdfInput(
    SalesReportDto Report,
    string PeriodLabel,
    string ScopeLabel,
    bool ShowBranches,
    string SignerName,
    string SignerRole,
    DateTime SignedAtUtc,
    byte[] SignaturePng,
    string Reference,
    DateTime? AutomaticCutoffUtc = null)
{
    /// <summary>
    /// The 10 PM scheduled Sales Summary (issue #64): submitted by the POS, so the PDF names the
    /// cutoff and "Automatically submitted by POS" and has no signer or signature.
    /// </summary>
    public bool IsAutomatic => AutomaticCutoffUtc.HasValue;

    public string ReportName => IsAutomatic ? "Sales Summary" : "Sales Report";
}

/// <summary>
/// The signed Sales Report as a PDF, laid out like the printed report in web-pos
/// (components/module-pos/SalesReport.tsx): running header, details strip, key figures, the
/// numbered sections, then the notes and the sign-off with the signature, name and signed time.
/// Tables repeat their header row when they run onto the next page.
/// </summary>
public static class SalesReportPdf
{
    public const string CompanyName = "Bren Raphael's";
    public const string ContentType = "application/pdf";

    private const string Primary = "#5b2a86";
    private const string Ink = "#18181b";
    private const string Muted = "#71717a";
    private const string Rule = "#e4e4e7";
    private const string Tint = "#f4f4f5";
    private const string PrimaryTint = "#f3eef8";

    private static readonly CultureInfo Ph = CultureInfo.InvariantCulture;
    private static readonly TimeZoneInfo Manila = FindManila();

    /// <summary>
    /// Printed under "Notes to the report". Keep in step with SALES_REPORT_NOTES in
    /// web-pos components/module-pos/SalesReport.tsx, which shows the same notes on screen and on paper.
    /// </summary>
    public static readonly string[] Notes =
    [
        "All amounts are in Philippine pesos (₱). Amounts in parentheses are deductions or decreases.",
        "Net sales are gross sales less sales discounts and sales returns.",
        "Sales are recognised on the date the order was completed (the goods handed over or delivered), including orders later refunded. Pending, cancelled and voided orders are excluded.",
        "Sales returns are recognised on the date the refund was approved. A refund approved in this period for a sale made in an earlier period is shown on its own line under returns.",
        "Company policy: a refund request reduces sales only once a manager approves it. Requests still waiting for a decision are disclosed under Refund requests pending and are not deducted; a rejected request never changes sales.",
        "Sales discounts are what the configured Senior Citizen / PWD rule took off one item per sale, against the regular selling price. For Senior/PWD sales made before that rule, the regular price and discount are reconstructed from the price charged (20% discount and 12% VAT exemption).",
        "Other income is not a sale, so it is not part of gross or net sales, transactions or the average sale value. It is downpayments kept when a client cancelled an institutional order (non-refundable), on the date it was cancelled, and change customers let the store keep at the counter (misc.), on the date of the sale.",
        "The comparison period matches this one: a period starting on the 1st of a month is compared with the same days of the months before it (for example, December 1 – 4 with November 1 – 4, or a full month with the full month before); other ranges with the same number of days just before them. A period still in progress is compared up to the same moment.",
        "Stock losses are stock that can no longer be sold, valued at the selling price: stock a manager wrote off (expired, damaged, mishandled or spoiled) on the date recorded; refunded goods that were unsellable, on the date the refund was approved; and units reported damaged when a delivery was received. They are disclosed only and never deducted from sales; an unsellable return reduces sales once, as a sales return.",
        $"{CompanyName} is not VAT-registered; no output VAT is included in these amounts.",
    ];

    static SalesReportPdf()
    {
        // Free for organisations under the Community licence's revenue threshold.
        QuestPDF.Settings.License = LicenseType.Community;
    }

    public static byte[] Render(SalesReportPdfInput input) =>
        Document.Create(document => document.Page(page => Page(page, input)))
            .WithMetadata(new DocumentMetadata
            {
                Title = $"{input.ReportName} | {input.ScopeLabel} | {input.PeriodLabel}",
                Author = input.IsAutomatic ? $"{CompanyName} POS" : input.SignerName,
                Subject = input.IsAutomatic
                    ? $"{AutomaticLabel}: POS Sales Summary {input.Reference}"
                    : $"Signed POS Sales Report {input.Reference}",
                Creator = $"{CompanyName} POS",
                Producer = $"{CompanyName} POS",
            })
            .GeneratePdf();

    private static void Page(PageDescriptor page, SalesReportPdfInput input)
    {
        page.Size(PageSizes.A4);
        page.Margin(12, Unit.Millimetre);
        page.MarginBottom(14, Unit.Millimetre);
        page.PageColor(Colors.White);
        page.DefaultTextStyle(style => style.FontSize(8.5f).FontColor(Ink));

        page.Header().Element(header => Header(header, input));
        page.Content().PaddingTop(10).Element(content => Content(content, input));
        page.Footer().Row(row =>
        {
            row.RelativeItem().Text($"{CompanyName} · {input.ReportName} · For internal use · {input.Reference}").FontSize(7.5f).FontColor(Muted);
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

    private static void Header(IContainer container, SalesReportPdfInput input)
    {
        container.BorderBottom(2).BorderColor(Primary).PaddingBottom(8).Row(row =>
        {
            row.RelativeItem().Column(brand =>
            {
                brand.Item().Text(CompanyName).FontSize(15).Bold().FontColor(Primary);
                brand.Item().PaddingTop(2).Row(badge =>
                {
                    badge.AutoItem().Background(Primary).PaddingHorizontal(5).PaddingVertical(1.5f)
                        .Text("POS").FontSize(7).Bold().FontColor(Colors.White);
                    badge.AutoItem().PaddingLeft(5).AlignMiddle().Text("Point of Sale").FontSize(7.5f).FontColor(Muted);
                });
            });
            row.RelativeItem().AlignRight().Column(title =>
            {
                title.Item().AlignRight().Text(input.ReportName).FontSize(11).Bold();
                title.Item().AlignRight().Text(input.AutomaticCutoffUtc is { } cutoff
                    ? $"{input.PeriodLabel} · through the {CutoffTime(cutoff)} cutoff"
                    : input.PeriodLabel).FontSize(7.5f).FontColor(Muted);
                title.Item().AlignRight().Text(input.ScopeLabel).FontSize(7.5f).FontColor(Muted);
                if (input.IsAutomatic)
                    title.Item().AlignRight().Text(AutomaticLabel).FontSize(7.5f).SemiBold().FontColor(Primary);
            });
        });
    }

    private static void Content(IContainer container, SalesReportPdfInput input)
    {
        var data = input.Report;
        var cur = data.Current;
        var prev = data.Previous;
        var number = 0;

        container.Column(column =>
        {
            column.Spacing(14);

            // Details strip
            column.Item().Border(0.75f).BorderColor(Rule).Background(Tint).Padding(8).Row(row =>
            {
                Detail(row.RelativeItem(), input.IsAutomatic ? "Scope" : "Branch", input.ScopeLabel);
                if (input.AutomaticCutoffUtc is { } cutoff)
                    Detail(row.RelativeItem(), "Reporting window", $"{input.PeriodLabel}, 12:00 AM up to {CutoffTime(cutoff)} (Asia/Manila)");
                Detail(row.RelativeItem(), "Compared with",
                    data.PreviousFrom.HasValue ? Period(data.PreviousFrom, data.PreviousTo) : "—");
                Detail(row.RelativeItem(), input.IsAutomatic ? "Submitted by" : "Prepared by", input.IsAutomatic ? AutomaticLabel : input.SignerName);
                Detail(row.RelativeItem(), "Generated", ManilaTime(data.GeneratedAt));
            });

            // Key figures
            column.Item().Row(row =>
            {
                row.Spacing(8);
                Figure(row.RelativeItem(), "Net sales", Peso(cur.NetSales), cur.NetSales, prev?.NetSales, true);
                Figure(row.RelativeItem(), "Transactions", Count(cur.Transactions), cur.Transactions, prev?.Transactions, false);
                Figure(row.RelativeItem(), "Average sale value", Peso(cur.AverageTransaction), cur.AverageTransaction, prev?.AverageTransaction, true);
                Figure(row.RelativeItem(), "Units sold", Count(cur.UnitsSold), cur.UnitsSold, prev?.UnitsSold, false);
            });

            column.Item().Element(c => Section(c, ++number, "Sales summary",
                data.PreviousFrom.HasValue
                    ? $"This period against {Period(data.PreviousFrom, data.PreviousTo)}"
                    : "This period; there is no earlier period to compare with",
                body => Summary(body, cur, prev)));

            var payable = data.PendingRefunds;
            column.Item().Element(c => Section(c, ++number, "Refund requests pending",
                $"Requests waiting for a manager's decision as of {ManilaDate(payable.AsOf, "MMMM d, yyyy")}. Not deducted from sales until approved.",
                body => PendingRefunds(body, payable)));

            if (input.ShowBranches)
            {
                column.Item().Element(c => Section(c, ++number, "Sales by branch", "Where the period's sales were made",
                    body => Breakdown(body, "Branch", data.ByBranch, cur, detailed: true)));
            }

            column.Item().Element(c => Section(c, ++number, "Sales by channel", "Store/Walk-in, Bazaar and Institutional orders",
                body => Breakdown(body, "Channel", data.ByChannel, cur, detailed: false)));
            column.Item().Element(c => Section(c, ++number, "Sales by payment method", "How customers paid",
                body => Breakdown(body, "Payment method", data.ByPaymentMethod, cur, detailed: false)));

            column.Item().Element(c => Section(c, ++number, "Sales by product",
                "Each product variation, ranked by net sales; sales mix is its share of gross sales",
                body => Products(body, data)));

            column.Item().Element(c => Section(c, ++number, "Stock losses (at selling price)",
                "Stock that can no longer be sold, by where the loss came from. Disclosed only: not deducted from sales",
                body => Losses(body, data)));

            column.Item().Element(c => Section(c, ++number, data.TrendGranularity == "day" ? "Daily sales" : "Monthly sales",
                "Sales by completion date; returns by the date the refund was approved",
                body => Trend(body, data)));

            column.Item().Element(c => NotesAndSignOff(c, input));
        });
    }

    // ── Sections ──

    private static void Section(IContainer container, int number, string title, string subtitle, Action<IContainer> body)
    {
        container.Column(column =>
        {
            // Keep a heading with the start of its table.
            column.Item().ShowEntire().Column(heading =>
            {
                heading.Item().Text(text =>
                {
                    text.Span($"{number}. ").FontColor(Primary).Bold().FontSize(10.5f);
                    text.Span(title).Bold().FontSize(10.5f);
                });
                heading.Item().PaddingTop(1).PaddingBottom(5).Text(subtitle).FontSize(7.5f).FontColor(Muted);
            });
            column.Item().Element(body);
        });
    }

    private static void Summary(IContainer container, SalesReportTotalsDto cur, SalesReportTotalsDto? prev)
    {
        var rows = new List<(string Label, decimal Current, decimal? Previous, bool Deduction, bool Strong, bool Subtotal, bool Indent, bool Detail)>
        {
            ("Gross sales", cur.GrossSales, prev?.GrossSales, false, false, false, false, false),
            ("Less: Sales discounts (Senior Citizen / PWD)", cur.Discounts, prev?.Discounts, true, false, false, true, false),
            ("Less: Sales returns (approved refunds)", cur.Returns, prev?.Returns, true, false, false, true, false),
        };
        if (cur.ReturnsOfEarlierSales != 0 || (prev?.ReturnsOfEarlierSales ?? 0) != 0)
            rows.Add(("Includes: refunds of sales from earlier periods", cur.ReturnsOfEarlierSales, prev?.ReturnsOfEarlierSales, true, false, false, false, true));
        rows.Add(("Net sales", cur.NetSales, prev?.NetSales, false, true, false, false, false));
        rows.Add(("Other income: forfeited deposits", cur.ForfeitedDeposits, prev?.ForfeitedDeposits, false, false, false, true, false));
        rows.Add(("Other income: kept change (misc.)", cur.KeptChange, prev?.KeptChange, false, false, false, true, false));
        rows.Add(("Net sales and other income", cur.NetSalesAndOtherIncome, prev?.NetSalesAndOtherIncome, false, false, true, false, false));

        var stats = new List<(string Label, decimal Current, decimal? Previous, bool Money)>
        {
            ("Number of transactions", cur.Transactions, prev?.Transactions, false),
            ("Units sold", cur.UnitsSold, prev?.UnitsSold, false),
            ("Refunds approved", cur.RefundCount, prev?.RefundCount, false),
            ("Units lost (stock losses)", cur.UnitsLost, prev?.UnitsLost, false),
            ("Average sale value", cur.AverageTransaction, prev?.AverageTransaction, true),
        };

        container.Table(table =>
        {
            table.ColumnsDefinition(c =>
            {
                c.RelativeColumn(3.2f);
                c.RelativeColumn(1.4f);
                c.RelativeColumn(1.4f);
                c.RelativeColumn(1.4f);
                c.RelativeColumn(0.9f);
            });
            table.Header(h =>
            {
                Th(h.Cell(), "Particulars");
                Th(h.Cell(), "This period", right: true);
                Th(h.Cell(), "Previous period", right: true);
                Th(h.Cell(), "Change", right: true);
                Th(h.Cell(), "% Change", right: true);
            });

            foreach (var r in rows)
            {
                string Fmt(decimal? v) => v is null ? "—" : r.Deduction ? Deduction(v.Value) : Peso(v.Value);
                var background = r.Strong ? PrimaryTint : null;
                var bold = r.Strong || r.Subtotal;
                Td(table.Cell(), r.Label, background: background, bold: bold, muted: !bold, indent: r.Indent ? 12 : r.Detail ? 24 : 0, small: r.Detail, topRule: r.Strong || r.Subtotal);
                Td(table.Cell(), Fmt(r.Current), right: true, background: background, bold: bold, small: r.Detail, topRule: r.Strong || r.Subtotal);
                Td(table.Cell(), Fmt(r.Previous), right: true, background: background, muted: true, small: r.Detail, topRule: r.Strong || r.Subtotal);
                Td(table.Cell(), r.Detail ? "—" : ChangeText(r.Current, r.Previous, money: true), right: true, background: background, bold: bold, small: r.Detail, topRule: r.Strong || r.Subtotal);
                Td(table.Cell(), r.Detail ? "—" : PercentChange(r.Current, r.Previous), right: true, background: background, bold: bold, small: r.Detail, topRule: r.Strong || r.Subtotal);
            }

            table.Cell().ColumnSpan(5).BorderTop(0.75f).BorderColor(Rule).PaddingTop(8).PaddingBottom(3).PaddingHorizontal(6)
                .Text("SALES STATISTICS").FontSize(7).Bold().FontColor(Muted).LetterSpacing(0.05f);
            foreach (var r in stats)
            {
                string Fmt(decimal? v) => v is null ? "—" : r.Money ? Peso(v.Value) : Count(v.Value);
                Td(table.Cell(), r.Label, muted: true);
                Td(table.Cell(), Fmt(r.Current), right: true);
                Td(table.Cell(), Fmt(r.Previous), right: true, muted: true);
                Td(table.Cell(), ChangeText(r.Current, r.Previous, r.Money), right: true);
                Td(table.Cell(), PercentChange(r.Current, r.Previous), right: true);
            }
        });
    }

    private static void PendingRefunds(IContainer container, SalesReportPendingRefundsDto payable)
    {
        container.Column(column =>
        {
            column.Spacing(8);
            column.Item().Table(table =>
            {
                table.ColumnsDefinition(c =>
                {
                    c.RelativeColumn(3);
                    c.RelativeColumn(1);
                });
                void Line(string label, string value, bool indent = false, bool strong = false)
                {
                    Td(table.Cell(), label, indent: indent ? 12 : 0, bold: strong, muted: !strong, background: strong ? PrimaryTint : null, topRule: strong);
                    Td(table.Cell(), value, right: true, bold: strong, background: strong ? PrimaryTint : null, topRule: strong);
                }
                Line("Pending at the start of the period", Peso(payable.Opening));
                Line("Add: Refund requests filed", Peso(payable.NewRequests), indent: true);
                Line("Less: Approved (recorded as sales returns)", Deduction(payable.Approved), indent: true);
                Line("Less: Rejected (sale stands)", Deduction(payable.Rejected), indent: true);
                Line("Pending at the end of the period", Peso(payable.Closing), strong: true);
            });

            if (payable.OpenRequests.Count == 0)
            {
                column.Item().Element(c => Empty(c, "No refund requests were waiting for a decision at the end of the period."));
                return;
            }

            column.Item().Table(table =>
            {
                table.ColumnsDefinition(c =>
                {
                    c.RelativeColumn(1.4f);
                    c.RelativeColumn(1.4f);
                    c.RelativeColumn(1.1f);
                    c.RelativeColumn(0.8f);
                    c.RelativeColumn(2);
                    c.RelativeColumn(1.2f);
                });
                table.Header(h =>
                {
                    Th(h.Cell(), "Order");
                    Th(h.Cell(), "Branch");
                    Th(h.Cell(), "Requested");
                    Th(h.Cell(), "Days open", right: true);
                    Th(h.Cell(), "Reason");
                    Th(h.Cell(), "Amount", right: true);
                });
                foreach (var r in payable.OpenRequests)
                {
                    Td(table.Cell(), r.OrderNumber, small: true);
                    Td(table.Cell(), r.Branch, muted: true);
                    Td(table.Cell(), ManilaDate(r.RequestedAt, "MMM d, yyyy"), muted: true);
                    Td(table.Cell(), Count(r.DaysOpen), right: true);
                    Td(table.Cell(), r.Reason, muted: true);
                    Td(table.Cell(), Peso(r.Amount), right: true, bold: true);
                }
            });
        });
    }

    private static void Breakdown(IContainer container, string heading, List<SalesReportLineDto> lines, SalesReportTotalsDto total, bool detailed)
    {
        if (lines.Count == 0)
        {
            Empty(container, "No sales in this period.");
            return;
        }

        var losses = detailed && total.SystemLosses > 0;
        var other = detailed && total.OtherIncome != 0;
        container.Table(table =>
        {
            table.ColumnsDefinition(c =>
            {
                c.RelativeColumn(detailed ? 1.3f : 2.4f);
                c.RelativeColumn(1.2f);
                if (detailed) { c.RelativeColumn(1.45f); c.RelativeColumn(1.2f); c.RelativeColumn(1.2f); }
                c.RelativeColumn(1.45f);
                c.RelativeColumn(0.8f);
                if (other) c.RelativeColumn(1.2f);
                if (losses) c.RelativeColumn(1.2f);
            });
            table.Header(h =>
            {
                Th(h.Cell(), heading);
                Th(h.Cell(), "Transactions", right: true);
                if (detailed)
                {
                    Th(h.Cell(), "Gross sales", right: true);
                    Th(h.Cell(), "Discounts", right: true);
                    Th(h.Cell(), "Returns", right: true);
                }
                Th(h.Cell(), "Net sales", right: true);
                Th(h.Cell(), "% of net", right: true);
                if (other) Th(h.Cell(), "Other income", right: true);
                if (losses) Th(h.Cell(), "Stock losses", right: true);
            });

            foreach (var l in lines)
            {
                Td(table.Cell(), l.Label, muted: true);
                Td(table.Cell(), Count(l.Transactions), right: true);
                if (detailed)
                {
                    Td(table.Cell(), Peso(l.GrossSales), right: true);
                    Td(table.Cell(), Deduction(l.Discounts), right: true);
                    Td(table.Cell(), Deduction(l.Returns), right: true);
                }
                Td(table.Cell(), Peso(l.NetSales), right: true, bold: true);
                Td(table.Cell(), Pct(l.Share), right: true, muted: true);
                if (other) Td(table.Cell(), l.OtherIncome != 0 ? Peso(l.OtherIncome) : "—", right: true, muted: true);
                if (losses) Td(table.Cell(), l.SystemLosses != 0 ? Peso(l.SystemLosses) : "—", right: true, muted: true);
            }

            TotalCell(table.Cell(), "Total");
            TotalCell(table.Cell(), Count(total.Transactions), right: true);
            if (detailed)
            {
                TotalCell(table.Cell(), Peso(total.GrossSales), right: true);
                TotalCell(table.Cell(), Deduction(total.Discounts), right: true);
                TotalCell(table.Cell(), Deduction(total.Returns), right: true);
            }
            TotalCell(table.Cell(), Peso(total.NetSales), right: true);
            TotalCell(table.Cell(), total.NetSales != 0 ? "100.0%" : "—", right: true);
            if (other) TotalCell(table.Cell(), Peso(total.OtherIncome), right: true);
            if (losses) TotalCell(table.Cell(), Peso(total.SystemLosses), right: true);
        });
    }

    private static void Products(IContainer container, SalesReportDto data)
    {
        var cur = data.Current;
        if (data.ByProduct.Count == 0)
        {
            Empty(container, "No products sold in this period.");
            return;
        }

        var hasLosses = cur.SystemLosses > 0;
        container.Table(table =>
        {
            table.ColumnsDefinition(c =>
            {
                c.RelativeColumn(1.1f);
                c.RelativeColumn(2.4f);
                c.RelativeColumn(0.9f);
                c.RelativeColumn(0.95f);
                if (hasLosses) c.RelativeColumn(0.95f);
                c.RelativeColumn(1.1f);
                c.RelativeColumn(1.4f);
                c.RelativeColumn(0.85f);
            });
            table.Header(h =>
            {
                Th(h.Cell(), "SKU");
                Th(h.Cell(), "Product");
                Th(h.Cell(), "Units sold", right: true);
                Th(h.Cell(), "Returned", right: true);
                if (hasLosses) Th(h.Cell(), "Written off", right: true);
                Th(h.Cell(), "Avg price", right: true);
                Th(h.Cell(), "Net sales", right: true);
                Th(h.Cell(), "Sales mix", right: true);
            });

            foreach (var p in data.ByProduct)
            {
                var (sku, packaging, size) = ParseVariation(p.VariationName);
                var variant = string.Join(" · ", new[] { packaging, size }.Where(s => !string.IsNullOrWhiteSpace(s)));
                Td(table.Cell(), string.IsNullOrWhiteSpace(p.Sku) ? (string.IsNullOrWhiteSpace(sku) ? "—" : sku) : p.Sku, small: true, muted: true);
                table.Cell().BorderBottom(0.5f).BorderColor(Rule).PaddingVertical(4).PaddingHorizontal(4).Column(name =>
                {
                    name.Item().Text(p.ProductName).SemiBold();
                    if (variant.Length > 0) name.Item().Text(variant).FontSize(7).FontColor(Muted);
                });
                Td(table.Cell(), Count(p.UnitsSold), right: true);
                Td(table.Cell(), p.UnitsReturned != 0 ? Count(p.UnitsReturned) : "—", right: true, muted: true);
                if (hasLosses) Td(table.Cell(), p.UnitsLost != 0 ? Count(p.UnitsLost) : "—", right: true, muted: true);
                Td(table.Cell(), p.UnitsSold != 0 ? Peso(p.AverageUnitPrice) : "—", right: true, muted: true);
                Td(table.Cell(), Peso(p.NetSales), right: true, bold: true);
                Td(table.Cell(), Pct(p.Share), right: true, muted: true);
            }

            var unitsSold = data.ByProduct.Sum(p => p.UnitsSold);
            var unitsReturned = data.ByProduct.Sum(p => p.UnitsReturned);
            var unitsLost = data.ByProduct.Sum(p => p.UnitsLost);
            TotalCell(table.Cell().ColumnSpan(2), "Total");
            TotalCell(table.Cell(), Count(unitsSold), right: true);
            TotalCell(table.Cell(), unitsReturned != 0 ? Count(unitsReturned) : "—", right: true);
            if (hasLosses) TotalCell(table.Cell(), unitsLost != 0 ? Count(unitsLost) : "—", right: true);
            TotalCell(table.Cell(), cur.UnitsSold != 0 ? Peso((cur.GrossSales - cur.Discounts) / cur.UnitsSold) : "—", right: true);
            TotalCell(table.Cell(), Peso(data.ByProduct.Sum(p => p.NetSales)), right: true);
            TotalCell(table.Cell(), cur.GrossSales != 0 ? "100.0%" : "—", right: true);
        });
    }

    private static void Losses(IContainer container, SalesReportDto data)
    {
        var cur = data.Current;
        if (data.ByLossReason.Count == 0)
        {
            Empty(container, "No stock was written off in this period.");
            return;
        }

        container.Table(table =>
        {
            table.ColumnsDefinition(c =>
            {
                c.RelativeColumn(2.6f);
                c.RelativeColumn(1);
                c.RelativeColumn(1);
                c.RelativeColumn(1.3f);
                c.RelativeColumn(0.9f);
            });
            table.Header(h =>
            {
                Th(h.Cell(), "Source / reason");
                Th(h.Cell(), "Losses recorded", right: true);
                Th(h.Cell(), "Units written off", right: true);
                Th(h.Cell(), "Value at selling price", right: true);
                Th(h.Cell(), "% of losses", right: true);
            });

            foreach (var group in data.ByLossReason.GroupBy(l => string.IsNullOrWhiteSpace(l.Source) ? "Recorded by a manager" : l.Source))
            {
                Td(table.Cell(), group.Key, bold: true, background: Tint);
                Td(table.Cell(), Count(group.Sum(l => l.LossCount)), right: true, bold: true, background: Tint);
                Td(table.Cell(), Count(group.Sum(l => l.UnitsLost)), right: true, bold: true, background: Tint);
                Td(table.Cell(), Peso(group.Sum(l => l.SystemLosses)), right: true, bold: true, background: Tint);
                Td(table.Cell(), Pct(group.Sum(l => l.Share)), right: true, bold: true, background: Tint);
                foreach (var l in group)
                {
                    Td(table.Cell(), l.Label, indent: 12, muted: true);
                    Td(table.Cell(), Count(l.LossCount), right: true, muted: true);
                    Td(table.Cell(), Count(l.UnitsLost), right: true, muted: true);
                    Td(table.Cell(), Peso(l.SystemLosses), right: true, muted: true);
                    Td(table.Cell(), Pct(l.Share), right: true, muted: true);
                }
            }

            TotalCell(table.Cell(), "Total");
            TotalCell(table.Cell(), Count(cur.LossCount), right: true);
            TotalCell(table.Cell(), Count(cur.UnitsLost), right: true);
            TotalCell(table.Cell(), Peso(cur.SystemLosses), right: true);
            TotalCell(table.Cell(), "100.0%", right: true);
        });
    }

    private static void Trend(IContainer container, SalesReportDto data)
    {
        var cur = data.Current;
        if (data.Trend.Count == 0)
        {
            Empty(container, "No sales in this period.");
            return;
        }

        var hasLosses = cur.SystemLosses > 0;
        var hasOther = cur.OtherIncome != 0;
        container.Table(table =>
        {
            table.ColumnsDefinition(c =>
            {
                c.RelativeColumn(1.4f);
                c.RelativeColumn(1.2f);
                c.RelativeColumn(0.8f);
                c.RelativeColumn(1.45f);
                c.RelativeColumn(1.2f);
                c.RelativeColumn(1.2f);
                c.RelativeColumn(1.45f);
                if (hasOther) c.RelativeColumn(1.2f);
                if (hasLosses) c.RelativeColumn(1.2f);
            });
            table.Header(h =>
            {
                Th(h.Cell(), data.TrendGranularity == "day" ? "Date" : "Month");
                Th(h.Cell(), "Transactions", right: true);
                Th(h.Cell(), "Units", right: true);
                Th(h.Cell(), "Gross sales", right: true);
                Th(h.Cell(), "Discounts", right: true);
                Th(h.Cell(), "Returns", right: true);
                Th(h.Cell(), "Net sales", right: true);
                if (hasOther) Th(h.Cell(), "Other income", right: true);
                if (hasLosses) Th(h.Cell(), "Stock losses", right: true);
            });

            foreach (var d in data.Trend)
            {
                var idle = d.GrossSales == 0 && d.Returns == 0 && d.OtherIncome == 0;
                Td(table.Cell(), TrendLabel(d.Label, data.TrendGranularity), muted: true);
                Td(table.Cell(), d.Transactions != 0 ? Count(d.Transactions) : "—", right: true, muted: idle);
                Td(table.Cell(), d.UnitsSold != 0 ? Count(d.UnitsSold) : "—", right: true, muted: idle);
                Td(table.Cell(), d.GrossSales != 0 ? Peso(d.GrossSales) : "—", right: true, muted: idle);
                Td(table.Cell(), d.Discounts != 0 ? Deduction(d.Discounts) : "—", right: true, muted: idle);
                Td(table.Cell(), d.Returns != 0 ? Deduction(d.Returns) : "—", right: true, muted: idle);
                Td(table.Cell(), idle ? "—" : Peso(d.NetSales), right: true, bold: !idle, muted: idle);
                if (hasOther) Td(table.Cell(), d.OtherIncome != 0 ? Peso(d.OtherIncome) : "—", right: true, muted: idle);
                if (hasLosses) Td(table.Cell(), d.SystemLosses != 0 ? Peso(d.SystemLosses) : "—", right: true, muted: idle);
            }

            TotalCell(table.Cell(), "Total");
            TotalCell(table.Cell(), Count(cur.Transactions), right: true);
            TotalCell(table.Cell(), Count(cur.UnitsSold), right: true);
            TotalCell(table.Cell(), Peso(cur.GrossSales), right: true);
            TotalCell(table.Cell(), Deduction(cur.Discounts), right: true);
            TotalCell(table.Cell(), Deduction(cur.Returns), right: true);
            TotalCell(table.Cell(), Peso(cur.NetSales), right: true);
            if (hasOther) TotalCell(table.Cell(), Peso(cur.OtherIncome), right: true);
            if (hasLosses) TotalCell(table.Cell(), Peso(cur.SystemLosses), right: true);
        });
    }

    private static void NotesAndSignOff(IContainer container, SalesReportPdfInput input)
    {
        container.ShowEntire().Column(column =>
        {
            column.Item().Text("Notes to the report").Bold().FontSize(10.5f);
            column.Item().PaddingTop(4).Column(notes =>
            {
                notes.Spacing(2.5f);
                for (var i = 0; i < Notes.Length; i++)
                {
                    var n = i + 1;
                    notes.Item().Row(row =>
                    {
                        row.ConstantItem(14).Text($"{n}.").FontColor(Muted);
                        row.RelativeItem().Text(Notes[i]).FontColor(Muted).FontSize(8);
                    });
                }
            });

            if (input.AutomaticCutoffUtc is { } cutoff)
            {
                // No signer and no signature: the POS scheduler issued it.
                column.Item().PaddingTop(22).Border(0.75f).BorderColor(Rule).Background(PrimaryTint).Padding(8).Column(auto =>
                {
                    auto.Item().Text(AutomaticLabel).SemiBold().FontSize(9.5f).FontColor(Primary);
                    auto.Item().PaddingTop(3).Text(
                        $"The POS scheduler generated and submitted this Sales Summary for {input.ScopeLabel.ToLowerInvariant()} " +
                        $"covering {input.PeriodLabel} from 12:00 AM up to, but excluding, the {CutoffTime(cutoff)} cutoff (Asia/Manila). " +
                        "It was not reviewed or signed by a person. Activity after the cutoff belongs to the same day in the full-day Sales Summary.")
                        .FontSize(8).FontColor(Muted);
                    auto.Item().PaddingTop(3).Text($"Generated {ManilaTime(input.SignedAtUtc)} (Asia/Manila)").FontSize(7.5f).FontColor(Muted);
                });
                column.Item().PaddingTop(8).Text($"Submission reference {input.Reference}").FontSize(7.5f).FontColor(Muted);
                return;
            }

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
                    signed.Item().PaddingTop(3).Text($"Signature · Signed {ManilaTime(input.SignedAtUtc)} (Asia/Manila)").FontSize(7.5f).FontColor(Muted);
                });
            });
            column.Item().PaddingTop(8).Text($"Submission reference {input.Reference}").FontSize(7.5f).FontColor(Muted);
        });
    }

    // ── Cells ──

    private static void Detail(IContainer container, string label, string value)
    {
        container.PaddingRight(6).Column(column =>
        {
            column.Item().Text(label.ToUpperInvariant()).FontSize(6.5f).Bold().FontColor(Muted).LetterSpacing(0.05f);
            column.Item().PaddingTop(2).Text(value).FontSize(8.5f).SemiBold();
        });
    }

    private static void Figure(IContainer container, string label, string value, decimal current, decimal? previous, bool money)
    {
        container.Border(0.75f).BorderColor(Rule).Background(Tint).Padding(8).Column(column =>
        {
            column.Item().Text(label.ToUpperInvariant()).FontSize(6.5f).Bold().FontColor(Muted).LetterSpacing(0.05f);
            column.Item().PaddingTop(3).Text(value).FontSize(13).Bold();
            var before = previous is null ? null : money ? Peso(previous.Value) : Count(previous.Value);
            var percent = previous is null ? "—" : PercentChange(current, previous);
            column.Item().PaddingTop(1).Text(previous is null ? "No earlier period"
                    : percent == "—" ? $"Previous period: {before}"
                    : $"{percent} vs previous period ({before})")
                .FontSize(6.5f).FontColor(Muted);
        });
    }

    private static void Th(IContainer cell, string text, bool right = false)
    {
        var box = cell.Background(Tint).BorderBottom(0.75f).BorderColor(Rule).PaddingVertical(4).PaddingHorizontal(4);
        (right ? box.AlignRight() : box).Text(text.ToUpperInvariant()).FontSize(6.2f).Bold().FontColor(Muted);
    }

    private static void Td(IContainer cell, string text, bool right = false, bool bold = false, bool muted = false,
        int indent = 0, bool small = false, string? background = null, bool topRule = false)
    {
        var box = cell;
        if (background is not null) box = box.Background(background);
        if (topRule) box = box.BorderTop(1).BorderColor(Rule);
        box = box.BorderBottom(0.5f).BorderColor(Rule).PaddingVertical(4).PaddingLeft(4 + indent).PaddingRight(4);
        var span = (right ? box.AlignRight() : box).Text(text).FontSize(small ? 7f : 8f);
        if (bold) span.SemiBold();
        if (muted && !bold) span.FontColor(Muted);
    }

    private static void TotalCell(IContainer cell, string text, bool right = false)
    {
        var box = cell.Background(Tint).BorderTop(1.25f).BorderColor(Muted).PaddingVertical(4).PaddingHorizontal(4);
        (right ? box.AlignRight() : box).Text(text).FontSize(8).SemiBold();
    }

    private static void Empty(IContainer container, string text) =>
        container.PaddingVertical(10).AlignCenter().Text(text).FontColor(Muted);

    // ── Formatting (same conventions as the web report) ──

    /// <summary>Accounting style: negatives in parentheses.</summary>
    public static string Peso(decimal n) =>
        n < 0 ? $"(₱{(-n).ToString("#,##0.00", Ph)})" : $"₱{n.ToString("#,##0.00", Ph)}";

    /// <summary>A deduction line (discounts, returns) shown as a negative.</summary>
    public static string Deduction(decimal n) => n == 0 ? Peso(0) : $"(₱{n.ToString("#,##0.00", Ph)})";

    public static string Count(decimal n) => n.ToString("#,##0", Ph);
    private static string Pct(decimal n) => $"{n.ToString("0.0", Ph)}%";

    private static string ChangeText(decimal current, decimal? previous, bool money)
    {
        if (previous is null) return "—";
        var diff = current - previous.Value;
        var sign = diff > 0 ? "+" : "";
        return money ? (diff < 0 ? Peso(diff) : $"{sign}{Peso(diff)}") : $"{sign}{Count(diff)}";
    }

    private static string PercentChange(decimal current, decimal? previous)
    {
        if (previous is null || previous.Value == 0) return "—";
        var percent = (current - previous.Value) / Math.Abs(previous.Value) * 100;
        var sign = percent > 0 ? "+" : percent < 0 ? "-" : "";
        return $"{sign}{Math.Abs(percent).ToString("0.0", Ph)}%";
    }

    private static (string Sku, string Packaging, string Size) ParseVariation(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return ("", "", "");
        var parts = name.Split('|');
        return parts.Length switch
        {
            3 => (parts[0].Trim(), parts[1].Trim(), parts[2].Trim()),
            2 => (parts[0].Trim(), "", parts[1].Trim()),
            _ => (name.Trim(), "", ""),
        };
    }

    // ── Dates (Asia/Manila) ──

    public static DateTime ToManila(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Manila);

    private static string ManilaDate(DateTime utc, string format) => ToManila(utc).ToString(format, Ph);

    /// <summary>Shown wherever the POS, not a person, submitted the report.</summary>
    public const string AutomaticLabel = "Automatically submitted by POS";

    /// <summary>"10:00 PM", the cutoff's Manila time of day.</summary>
    public static string CutoffTime(DateTime utc) => ToManila(utc).ToString("h:mm tt", Ph);

    public static string ManilaTime(DateTime utc) => ToManila(utc).ToString("MMM d, yyyy, h:mm tt", Ph);

    private static string Period(DateTime? from, DateTime? to)
    {
        string Fmt(DateTime d) => ManilaDate(d, "MMM d, yyyy");
        if (from is null && to is null) return "All dates";
        return $"{(from is null ? "Earliest" : Fmt(from.Value))} – {(to is null ? "Today" : Fmt(to.Value))}";
    }

    private static string TrendLabel(string key, string granularity)
    {
        if (granularity == "day" && DateTime.TryParseExact(key, "yyyy-MM-dd", Ph, DateTimeStyles.None, out var day))
            return day.ToString("ddd, MMM d", Ph);
        if (DateTime.TryParseExact(key, "yyyy-MM", Ph, DateTimeStyles.None, out var month))
            return month.ToString("MMMM yyyy", Ph);
        return key;
    }

    private static TimeZoneInfo FindManila()
    {
        foreach (var id in new[] { "Asia/Manila", "Singapore Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("Asia/Manila", TimeSpan.FromHours(8), "Asia/Manila", "PHT");
    }
}
