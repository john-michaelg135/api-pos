using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Api.Contracts.OrderManagement;
using Api.Middlewares;
using Applications.Audit;
using Applications.Interfaces;
using Applications.SeniorPwd;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Applications.TransactionSummaries;

public enum TransactionSummaryOutcome
{
    Ok,
    NotFound,
    NotFinalized,
}

public sealed record TransactionSummaryResult(TransactionSummaryOutcome Outcome, TransactionSummaryDto? Summary = null, string? Message = null)
{
    public static TransactionSummaryResult Missing { get; } = new(TransactionSummaryOutcome.NotFound);
}

public interface ITransactionSummaryService
{
    /// <summary>
    /// The summary as of the sale's current state: the latest stored version when nothing changed, otherwise
    /// a new version. Never changes the sale, its payments or its number.
    /// </summary>
    Task<TransactionSummaryResult> IssueAsync(int orderId, CancellationToken cancellationToken = default);

    /// <summary>One stored version, exactly as issued.</summary>
    Task<TransactionSummaryResult> GetVersionAsync(int orderId, int version, CancellationToken cancellationToken = default);
}

/// <summary>
/// Provisional Transaction Summaries (issue #98). Not BIR sales invoices: for transaction reference only.
/// Reads the recorded sale (items, totals, payments, refunds, void) and keeps each issued version, so a
/// reprint shows what was issued even after product names, branch details or business settings change.
/// Callers see only orders in their branches; any other order answers as not found.
/// </summary>
public sealed class TransactionSummaryService : ITransactionSummaryService
{
    /// <summary>Statuses of sales that are not confirmed yet (storefront orders awaiting approval).</summary>
    private static readonly HashSet<string> NotFinalizedStatuses = new(StringComparer.OrdinalIgnoreCase) { "Pending", "Awaiting Stock" };

    /// <summary>Details first captured more than this long after the sale are flagged as captured later.</summary>
    private static readonly TimeSpan LateCapture = TimeSpan.FromHours(12);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly PosDbContext _db;
    private readonly IHttpContextAccessor _http;
    private readonly TransactionSummaryOptions _options;
    private readonly IAuditLogService? _audit;
    private readonly ILogger<TransactionSummaryService> _logger;
    private readonly Func<DateTime> _clock;

    public TransactionSummaryService(PosDbContext db, IHttpContextAccessor http, TransactionSummaryOptions options,
        IAuditLogService? audit = null, ILogger<TransactionSummaryService>? logger = null, Func<DateTime>? clock = null)
    {
        _db = db;
        _http = http;
        _options = options;
        _audit = audit;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<TransactionSummaryService>.Instance;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public async Task<TransactionSummaryResult> IssueAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var order = await LoadOrderAsync(orderId, cancellationToken);
        if (order is null || !CanAccess(order)) return TransactionSummaryResult.Missing;
        if (NotFinalizedStatuses.Contains(order.OrderStatus))
            return new(TransactionSummaryOutcome.NotFinalized,
                Message: "This order isn't confirmed yet. A transaction summary is available once the sale is confirmed.");

        var refunded = await RefundedAmountAsync(order, cancellationToken);
        var fingerprint = Fingerprint(order, refunded);

        // Two attempts: if another terminal saves the same version first, the second pass picks it up.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var latest = await _db.TransactionSummarySnapshots.AsNoTracking()
                .Where(s => s.OrderId == orderId)
                .OrderByDescending(s => s.Version)
                .FirstOrDefaultAsync(cancellationToken);

            if (latest is not null && latest.StateFingerprint == fingerprint)
                return new(TransactionSummaryOutcome.Ok, await WithVersionsAsync(latest, cancellationToken));

            var previous = latest is null ? null : Deserialize(latest);
            var now = _clock();
            var document = Build(order, refunded, previous, now);
            document.Version = (latest?.Version ?? 0) + 1;

            var user = _http.HttpContext?.GetCurrentUser();
            document.GeneratedByName = user?.DisplayName ?? user?.Username;

            var snapshot = new TransactionSummarySnapshot
            {
                OrderId = order.OrderId,
                Version = document.Version,
                StateFingerprint = fingerprint,
                Document = JsonSerializer.Serialize(document, Json),
                LocationId = order.LocationId,
                GeneratedAt = now,
                GeneratedByPortalUserId = user?.PortalUserId,
                GeneratedByName = document.GeneratedByName,
            };
            _db.TransactionSummarySnapshots.Add(snapshot);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException) when (attempt == 0)
            {
                _db.Entry(snapshot).State = EntityState.Detached;
                continue;
            }

            await AuditIssuedAsync(order, snapshot, document.Status.PaymentState);
            return new(TransactionSummaryOutcome.Ok, await WithVersionsAsync(snapshot, cancellationToken));
        }

        return TransactionSummaryResult.Missing;
    }

    public async Task<TransactionSummaryResult> GetVersionAsync(int orderId, int version, CancellationToken cancellationToken = default)
    {
        var order = await _db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.OrderId == orderId, cancellationToken);
        if (order is null || !CanAccess(order)) return TransactionSummaryResult.Missing;

        var snapshot = await _db.TransactionSummarySnapshots.AsNoTracking()
            .FirstOrDefaultAsync(s => s.OrderId == orderId && s.Version == version, cancellationToken);
        return snapshot is null
            ? TransactionSummaryResult.Missing
            : new(TransactionSummaryOutcome.Ok, await WithVersionsAsync(snapshot, cancellationToken));
    }

    // ── Access ──

    private bool CanAccess(Order order)
    {
        var user = _http.HttpContext?.GetCurrentUser();
        if (user is null) return false;
        if (PosRoleAuthorization.IsAdministrator(user)) return true;
        return order.LocationId.HasValue && user.LocationIds.Contains(order.LocationId.Value);
    }

    // ── Loading ──

    private Task<Order?> LoadOrderAsync(int orderId, CancellationToken cancellationToken) =>
        _db.Orders.AsNoTracking()
            .Include(o => o.OrderItems).ThenInclude(i => i.ProductVariation).ThenInclude(v => v.Product)
            .Include(o => o.Payments)
            .Include(o => o.Location)
            .AsSplitQuery()
            .FirstOrDefaultAsync(o => o.OrderId == orderId, cancellationToken);

    private async Task<decimal> RefundedAmountAsync(Order order, CancellationToken cancellationToken)
    {
        var amounts = await _db.RefundRequests.AsNoTracking()
            .Where(r => r.OrderId == order.OrderId && r.Status == "Approved")
            .Select(r => r.RefundAmount)
            .ToListAsync(cancellationToken);
        return amounts.Sum();
    }

    private async Task<TransactionSummaryDto> WithVersionsAsync(TransactionSummarySnapshot snapshot, CancellationToken cancellationToken)
    {
        var document = Deserialize(snapshot);
        var all = await _db.TransactionSummarySnapshots.AsNoTracking()
            .Where(s => s.OrderId == snapshot.OrderId)
            .OrderBy(s => s.Version)
            .Select(s => new { s.Version, s.GeneratedAt, s.Document })
            .ToListAsync(cancellationToken);
        document.Versions = all.Select(s => new TransactionSummaryVersionDto
        {
            Version = s.Version,
            GeneratedAtUtc = DateTime.SpecifyKind(s.GeneratedAt, DateTimeKind.Utc),
            PaymentState = JsonSerializer.Deserialize<TransactionSummaryDto>(s.Document, Json)?.Status.PaymentState ?? string.Empty,
        }).ToList();
        document.IsLatest = all.Count == 0 || all[^1].Version == snapshot.Version;
        return document;
    }

    private static TransactionSummaryDto Deserialize(TransactionSummarySnapshot snapshot) =>
        JsonSerializer.Deserialize<TransactionSummaryDto>(snapshot.Document, Json)
        ?? throw new InvalidOperationException($"Transaction summary {snapshot.SnapshotId} could not be read.");

    // ── Building ──

    /// <summary>
    /// The document for the sale as recorded now. A revision keeps the item names and business and branch
    /// details of the first version; only amounts paid, refunds and status are read again.
    /// </summary>
    internal TransactionSummaryDto Build(Order order, decimal refunded, TransactionSummaryDto? previous, DateTime now)
    {
        var saleDate = DateTime.SpecifyKind(order.CreatedAt, DateTimeKind.Utc);
        var doc = new TransactionSummaryDto
        {
            OrderId = order.OrderId,
            TransactionReference = order.OrderNumber,
            OrderType = order.OrderType,
            OrderSource = order.OrderSource,
            SaleDateUtc = saleDate,
            GeneratedAtUtc = now,
        };

        if (previous is not null)
        {
            doc.Business = previous.Business;
            doc.Branch = previous.Branch;
            doc.Customer = previous.Customer;
            doc.DiscountBeneficiary = previous.DiscountBeneficiary;
            doc.Items = previous.Items;
            doc.Notices = previous.Notices;
            doc.DetailsCapturedAtUtc = previous.DetailsCapturedAtUtc;
            doc.DetailsCapturedAfterSale = previous.DetailsCapturedAfterSale;
            doc.Unavailable = previous.Unavailable.Where(u => !u.StartsWith("Payment", StringComparison.Ordinal)).ToList();
        }
        else
        {
            doc.DetailsCapturedAtUtc = now;
            doc.DetailsCapturedAfterSale = now - saleDate > LateCapture;
            doc.Business = BusinessDetails();
            doc.Notices = Notices(doc.Business);
            doc.Branch = BranchDetails(order, doc.Unavailable);
            doc.Customer = CustomerDetails(order);
            doc.DiscountBeneficiary = BeneficiaryDetails(order);
            doc.Items = Lines(order, doc.Unavailable);
        }

        doc.Totals = Totals(order, doc.Items, refunded, doc.DiscountBeneficiary is not null, doc.Unavailable);
        doc.Payments = order.Payments
            .Where(p => !string.Equals(p.PaymentStatus, "Failed", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.PaidAt)
            .Select(p => new TransactionSummaryPaymentDto
            {
                Channel = p.PaymentChannel,
                Amount = p.AmountPaid,
                Status = IsSuccess(p) ? "Received" : "Pending",
                PaidAtUtc = DateTime.SpecifyKind(p.PaidAt, DateTimeKind.Utc),
                ReferenceMasked = IsSuccess(p) ? MaskReference(p.GatewayReferenceNumber) : null,
            })
            .ToList();
        doc.Cash = CashDetails(order);
        doc.Status = StatusDetails(order, doc.Totals);
        return doc;
    }

    private TransactionSummaryBusinessDto BusinessDetails() => new()
    {
        TradeName = _options.TradeName,
        RegisteredName = _options.RegisteredName,
        Tin = _options.Tin,
        Address = _options.BusinessAddress,
        TaxStatus = _options.NonVatVerified ? "NON-VAT" : null,
    };

    private static List<string> Notices(TransactionSummaryBusinessDto business)
    {
        var notices = new List<string> { TransactionSummaryDto.NotInvoiceNotice, TransactionSummaryDto.ReferenceOnlyNotice };
        if (business.TaxStatus is not null) notices.Add(TransactionSummaryDto.NoInputTaxNotice);
        return notices;
    }

    private TransactionSummaryBranchDto BranchDetails(Order order, List<string> unavailable)
    {
        var branch = new TransactionSummaryBranchDto
        {
            LocationId = order.LocationId,
            Name = order.Location?.LocationName,
            Type = order.Location?.LocationType,
            Address = order.LocationId is { } id && _options.BranchAddresses.TryGetValue(id, out var address) ? address : null,
        };
        if (string.IsNullOrWhiteSpace(branch.Name)) unavailable.Add("Branch name");
        if (branch.Address is null) unavailable.Add("Branch address");
        return branch;
    }

    private static TransactionSummaryCustomerDto CustomerDetails(Order order)
    {
        if (string.Equals(order.OrderType, "Institutional", StringComparison.OrdinalIgnoreCase))
        {
            var parts = new[] { order.InstitutionalStreet, order.InstitutionalCity, order.InstitutionalProvince, order.InstitutionalZipCode }
                .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()).ToList();
            return new TransactionSummaryCustomerDto
            {
                Kind = "institutional",
                Name = string.IsNullOrWhiteSpace(order.ContactPerson) ? null : order.ContactPerson.Trim(),
                Address = parts.Count > 0 ? string.Join(", ", parts) : null,
            };
        }
        if (string.Equals(order.OrderSource, "Ecommerce", StringComparison.OrdinalIgnoreCase))
            return new TransactionSummaryCustomerDto { Kind = "online" };
        return new TransactionSummaryCustomerDto { Kind = "walk-in" };
    }

    private static TransactionSummaryBeneficiaryDto? BeneficiaryDetails(Order order)
    {
        if (string.IsNullOrWhiteSpace(order.SeniorPwdId) && string.IsNullOrWhiteSpace(order.SeniorPwdType)) return null;
        return new TransactionSummaryBeneficiaryDto
        {
            Type = order.SeniorPwdType,
            IdMasked = SeniorPwdIds.Masked(order.SeniorPwdId),
        };
    }

    private static List<TransactionSummaryLineDto> Lines(Order order, List<string> unavailable)
    {
        var lines = new List<TransactionSummaryLineDto>();
        var missingName = false;
        foreach (var item in order.OrderItems.OrderBy(i => i.ItemId))
        {
            var name = item.ProductVariation?.Product?.ProductName;
            if (string.IsNullOrWhiteSpace(name)) missingName = true;
            var gross = item.UnitPrice * item.Quantity;
            lines.Add(new TransactionSummaryLineDto
            {
                Description = string.IsNullOrWhiteSpace(name) ? $"Item #{item.VariationId} (name unavailable)" : name.Trim(),
                Variation = VariationLabel(item.ProductVariation?.VariationName),
                Quantity = item.Quantity,
                UnitPrice = item.UnitPrice,
                GrossAmount = gross,
                Discount = Math.Max(0m, gross - item.Subtotal),
                Amount = item.Subtotal,
            });
        }
        if (missingName) unavailable.Add("Some item names");
        return lines;
    }

    /// <summary>Variation names are stored as "SKU|Size|Pack"; the summary shows the part after the SKU.</summary>
    internal static string? VariationLabel(string? variationName)
    {
        if (string.IsNullOrWhiteSpace(variationName)) return null;
        var parts = variationName.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 1 ? string.Join(" · ", parts.Skip(1)) : parts.FirstOrDefault();
    }

    private static TransactionSummaryTotalsDto Totals(Order order, List<TransactionSummaryLineDto> items, decimal refunded,
        bool seniorPwd, List<string> unavailable)
    {
        var totals = new TransactionSummaryTotalsDto
        {
            ItemsGross = items.Sum(i => i.GrossAmount),
            TotalDue = order.TotalAmount,
            Refunded = refunded,
        };

        var lineDiscounts = items.Sum(i => i.Discount);
        if (lineDiscounts > 0)
            totals.Discounts.Add(new TransactionSummaryAmountDto { Label = seniorPwd ? "Senior/PWD discount" : "Discount", Amount = lineDiscounts });

        // Whatever the line amounts don't explain is shown as recorded, so the summary adds up to the sale.
        var difference = order.TotalAmount - items.Sum(i => i.Amount);
        if (difference != 0)
        {
            totals.Adjustment = new TransactionSummaryAmountDto
            {
                Label = difference > 0 ? "Other recorded charges" : "Other recorded adjustments",
                Amount = difference,
            };
        }

        var successful = order.Payments.Where(IsSuccess).ToList();
        if (successful.Count == 0 && string.Equals(order.PaymentStatus, "Paid", StringComparison.OrdinalIgnoreCase))
        {
            // Marked paid without a payment record: say so instead of assuming the amount.
            totals.AmountPaid = null;
            totals.Balance = null;
            unavailable.Add("Payment records");
        }
        else
        {
            totals.AmountPaid = successful.Sum(p => p.AmountPaid);
            totals.Balance = Math.Max(0m, order.TotalAmount - totals.AmountPaid.Value);
        }
        return totals;
    }

    private static TransactionSummaryCashDto? CashDetails(Order order)
    {
        if (!string.Equals(order.PaymentMethod, "Cash", StringComparison.OrdinalIgnoreCase)) return null;
        if (order.AmountTendered is null && order.ChangeAmount is null && order.KeptChange is null) return null;
        return new TransactionSummaryCashDto
        {
            Tendered = order.AmountTendered,
            Change = order.ChangeAmount,
            KeptChange = order.KeptChange is > 0 ? order.KeptChange : null,
        };
    }

    internal static TransactionSummaryStatusDto StatusDetails(Order order, TransactionSummaryTotalsDto totals)
    {
        var status = new TransactionSummaryStatusDto { OrderStatus = order.OrderStatus };
        var paid = totals.AmountPaid;
        var refunded = totals.Refunded;
        if (string.Equals(order.OrderStatus, "Refunded", StringComparison.OrdinalIgnoreCase) && refunded == 0 && paid is > 0)
            refunded = paid.Value;

        status.PaymentState = order.OrderStatus switch
        {
            "Voided" => "Voided",
            "Cancelled" or "Rejected" => "Cancelled",
            _ when refunded > 0 && paid is { } p && refunded >= p => "Refunded",
            _ when refunded > 0 => "Partially refunded",
            _ when paid is null => "Paid",
            _ when paid >= order.TotalAmount && order.TotalAmount > 0 => "Paid",
            _ when order.TotalAmount == 0 && string.Equals(order.PaymentStatus, "Paid", StringComparison.OrdinalIgnoreCase) => "Paid",
            _ when paid > 0 => "Partially paid",
            _ when order.Payments.Any(p => string.Equals(p.PaymentStatus, "Pending", StringComparison.OrdinalIgnoreCase)) => "Payment pending",
            _ => "Unpaid",
        };

        switch (status.PaymentState)
        {
            case "Voided":
                status.Notes.Add("This sale was voided. It is not a completed payment.");
                break;
            case "Cancelled":
                status.Notes.Add("This order was cancelled.");
                break;
            case "Refunded":
                status.Notes.Add("The amount paid on this sale was refunded.");
                break;
            case "Partially refunded":
                status.Notes.Add("Part of this sale was refunded; see the refunded amount.");
                break;
            case "Partially paid":
            case "Unpaid":
            case "Payment pending":
                status.Notes.Add("A balance remains on this sale.");
                break;
        }
        if (string.Equals(order.OrderStatus, "Void Requested", StringComparison.OrdinalIgnoreCase))
            status.Notes.Add("A void has been requested and is awaiting a manager's decision.");
        if (string.Equals(order.OrderStatus, "Refund Requested", StringComparison.OrdinalIgnoreCase))
            status.Notes.Add("A refund has been requested and is awaiting a manager's decision.");
        return status;
    }

    private static bool IsSuccess(Payment payment) =>
        string.Equals(payment.PaymentStatus, "Success", StringComparison.OrdinalIgnoreCase);

    /// <summary>"••••1234": never the full reference. Links and short values are not shown.</summary>
    internal static string? MaskReference(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        var value = reference.Trim();
        if (value.Contains("://", StringComparison.Ordinal)) return null;
        var visible = new string(value.Where(char.IsLetterOrDigit).ToArray());
        return visible.Length <= 4 ? "••••" : "••••" + visible[^4..];
    }

    /// <summary>The recorded state a version shows. A change to any of it makes the next version.</summary>
    internal static string Fingerprint(Order order, decimal refunded)
    {
        var builder = new StringBuilder();
        builder.Append(order.OrderStatus).Append('|').Append(order.PaymentStatus).Append('|')
            .Append(order.TotalAmount.ToString(CultureInfo.InvariantCulture)).Append('|')
            .Append(order.AmountTendered?.ToString(CultureInfo.InvariantCulture)).Append('|')
            .Append(order.ChangeAmount?.ToString(CultureInfo.InvariantCulture)).Append('|')
            .Append(refunded.ToString(CultureInfo.InvariantCulture));
        foreach (var payment in order.Payments.OrderBy(p => p.PaymentId))
        {
            builder.Append('|').Append(payment.PaymentId).Append(':').Append(payment.PaymentStatus).Append(':')
                .Append(payment.AmountPaid.ToString(CultureInfo.InvariantCulture));
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    private async Task AuditIssuedAsync(Order order, TransactionSummarySnapshot snapshot, string paymentState)
    {
        if (_audit is null) return;
        try
        {
            var target = OrderAudit.Target(order.OrderId, order.OrderNumber);
            await _audit.RecordAsync(new AuditEvent
            {
                Module = PosModules.OrderManagement,
                Action = AuditActions.Created,
                Target = target,
                Describe = who => $"{who} issued transaction summary v{snapshot.Version} for {target.DisplayName}" +
                                  $"{OrderAudit.AtBranch(order.Location?.LocationName, order.LocationId)}.",
                OccurredAt = snapshot.GeneratedAt,
                OperationId = $"transaction-summary:{snapshot.SnapshotId}",
                Metadata = new Dictionary<string, object?>
                {
                    ["operation"] = "transaction_summary_issued",
                    ["order_id"] = order.OrderId,
                    ["location_id"] = order.LocationId,
                    ["payment_status"] = paymentState,
                },
            });
        }
        catch (Exception ex)
        {
            // The summary is already saved; a missed audit line must not fail the cashier's request.
            _logger.LogWarning(ex, "Audit for transaction summary {SnapshotId} was not recorded.", snapshot.SnapshotId);
        }
    }
}
