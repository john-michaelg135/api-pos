using Api.Contracts.Scms;
using Api.Middlewares;
using Applications.Audit;
using Applications.Interfaces;
using Domains.Entities;
using Infrastructures.Externals;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Applications.Services;

/// <summary>
/// Receive Stock for SCMS deliveries: lists the deliveries waiting at the caller's branches and
/// books a branch's count into stock. Lines are matched to POS variations by SKU; only the good
/// units go into stock, and SCMS is told the expected, received and damaged counts.
/// </summary>
public class TransferReceivingService
{
    private readonly PosDbContext _db;
    private readonly ScmsApiClient _scms;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<TransferReceivingService> _logger;
    private readonly IAuditLogService _audit;
    private readonly IPortalUserDirectory _directory;

    public TransferReceivingService(PosDbContext db, ScmsApiClient scms, IHttpContextAccessor httpContextAccessor, ILogger<TransferReceivingService> logger, IAuditLogService audit, IPortalUserDirectory directory)
    {
        _db = db;
        _scms = scms;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
        _audit = audit;
        _directory = directory;
    }

    /// <summary>
    /// Who can be named as having taken this delivery: active POS employees assigned to its
    /// destination branch (not the page's branch filter). The signed-in manager is the default
    /// only when they are on that roster. Throws KeyNotFoundException like <see cref="ReceiveAsync"/>,
    /// <see cref="ReceiverDirectoryUnavailableException"/> when the staff list can't be read.
    /// </summary>
    public async Task<TransferReceiversDto> GetReceiversAsync(string transferId, CancellationToken cancellationToken = default)
    {
        var transfer = await _db.StockTransfers.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TransferId == transferId, cancellationToken)
            ?? throw new KeyNotFoundException("Delivery not found.");
        var user = _httpContextAccessor.HttpContext?.GetCurrentUser();
        if (!int.TryParse(transfer.DestinationBranchId, out var locationId)
            || (user is { IsSuperUser: false } && !user.LocationIds.Contains(locationId)))
            throw new KeyNotFoundException("Delivery not found.");

        var roster = await BranchRosterAsync(locationId, cancellationToken);
        var locationName = await _db.Locations.AsNoTracking()
            .Where(l => l.LocationId == locationId).Select(l => l.LocationName).FirstOrDefaultAsync(cancellationToken);
        var me = user?.PortalUserId;
        return new TransferReceiversDto
        {
            TransferId = transfer.TransferId,
            LocationId = locationId,
            LocationName = locationName ?? transfer.DestinationBranchName,
            DefaultUserId = me is not null && roster.Any(u => u.Id == me) ? me : null,
            Employees = roster.Select(u => new TransferReceiverDto
            {
                UserId = u.Id,
                Name = FullName(u),
                Username = u.Username,
                Role = u.Role,
            }).ToList(),
        };
    }

    /// <summary>
    /// A received delivery as Stock History shows it: who took it, who logged it, when, and every
    /// line (zero-received lines included, with their reason). Null when there's no such received
    /// delivery; the caller checks branch access against <see cref="TransferReceiptDto.LocationId"/>.
    /// </summary>
    public async Task<TransferReceiptDto?> GetReceiptAsync(string transferId, CancellationToken cancellationToken = default)
    {
        var transfer = await _db.StockTransfers.AsNoTracking()
            .Include(t => t.Items)
            .FirstOrDefaultAsync(t => t.TransferId == transferId, cancellationToken);
        if (transfer is null || !int.TryParse(transfer.DestinationBranchId, out var locationId)) return null;

        var receipts = await _db.StockReceivings.AsNoTracking()
            .Where(r => r.TransferId == transferId)
            .ToListAsync(cancellationToken);
        if (transfer.ReceivedAt is null && receipts.Count == 0) return null;

        var variationIds = transfer.Items.Where(i => i.ResolvedVariationId.HasValue).Select(i => i.ResolvedVariationId!.Value)
            .Concat(receipts.Select(r => r.VariationId)).Distinct().ToArray();
        var variations = await _db.ProductVariations.AsNoTracking()
            .Include(v => v.Product)
            .Where(v => variationIds.Contains(v.VariationId))
            .ToDictionaryAsync(v => v.VariationId, cancellationToken);
        var locationName = await _db.Locations.AsNoTracking()
            .Where(l => l.LocationId == locationId).Select(l => l.LocationName).FirstOrDefaultAsync(cancellationToken);

        // Older receipts kept the receiver on the stock rows only, if at all; never guess it
        // from who logged the delivery.
        var legacyReceiver = receipts.Select(r => r.ReceivedByName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));

        return new TransferReceiptDto
        {
            TransferId = transfer.TransferId,
            LocationId = locationId,
            LocationName = locationName ?? transfer.DestinationBranchName,
            SourceLocationName = transfer.SourceLocationName,
            StockRequestId = transfer.StockRequestId,
            ReceivedByUserId = transfer.ReceivedByUserId,
            ReceivedByName = transfer.ReceivedByName ?? legacyReceiver,
            LoggedByName = transfer.LoggedByName,
            ReceivedAt = transfer.ReceivedAt ?? receipts.Select(r => (DateTime?)r.ReceivedAt).Min(),
            Notes = transfer.ReceiptNotes,
            ReconciliationState = transfer.ReconciliationState,
            Lines = transfer.Items.OrderBy(i => i.Id).Select(i =>
            {
                var variation = i.ResolvedVariationId is { } id ? variations.GetValueOrDefault(id) : null;
                // Lines received before the count was kept on the line: sum the stock rows.
                var received = i.ReceivedQuantity
                    ?? (i.ResolvedVariationId is { } vid ? receipts.Where(r => r.VariationId == vid).Sum(r => r.QuantityReceived) : 0);
                return new TransferReceiptLineDto
                {
                    LineId = i.Id,
                    Sku = i.Sku,
                    ProductName = variation?.Product?.ProductName ?? i.ProductName,
                    VariationId = i.ResolvedVariationId,
                    VariationName = variation?.VariationName,
                    ExpectedQuantity = i.Quantity,
                    ReceivedQuantity = received,
                    DamagedQuantity = i.DamagedQuantity,
                    DiscrepancyReason = i.DiscrepancyReason,
                };
            }).ToList(),
        };
    }

    public async Task<List<PendingTransferDto>> GetPendingAsync()
    {
        var query = _db.StockTransfers.AsNoTracking().Include(t => t.Items).Where(t => t.Status != "Completed");

        // Branch staff see deliveries for their own branches only; super users see all.
        var user = _httpContextAccessor.HttpContext?.GetCurrentUser();
        if (user is { IsSuperUser: false })
        {
            var allowed = user.LocationIds.Select(id => id.ToString()).ToArray();
            query = query.Where(t => allowed.Contains(t.DestinationBranchId));
        }

        var transfers = await query.OrderBy(t => t.TransferDate).ToListAsync();
        var bySku = await LoadVariationsBySkuAsync();
        var locationNames = await _db.Locations.AsNoTracking().ToDictionaryAsync(l => l.LocationId, l => l.LocationName);

        return transfers.Select(t =>
        {
            int.TryParse(t.DestinationBranchId, out var locationId);
            return new PendingTransferDto
            {
                TransferId = t.TransferId,
                SourceLocationName = t.SourceLocationName,
                DestinationLocationId = locationId,
                DestinationLocationName = locationNames.GetValueOrDefault(locationId, t.DestinationBranchName),
                TransferDate = t.TransferDate,
                Status = t.Status,
                Lines = t.Items.OrderBy(i => i.Id).Select(i =>
                {
                    var match = Match(i, bySku);
                    return new PendingTransferLineDto
                    {
                        LineId = i.Id,
                        Sku = i.Sku,
                        ProductName = i.ProductName,
                        ExpectedQuantity = i.Quantity,
                        VariationId = match?.VariationId,
                        VariationName = match?.VariationName,
                        PosProductName = match?.Product?.ProductName,
                    };
                }).ToList(),
            };
        }).ToList();
    }

    /// <summary>
    /// Books a delivery into the branch's stock. Throws KeyNotFoundException when the delivery
    /// doesn't exist (or isn't the caller's), InvalidOperationException for a bad count.
    /// </summary>
    public async Task<string> ReceiveAsync(string transferId, ReceiveTransferRequest request)
    {
        var transfer = await _db.StockTransfers
            .Include(t => t.Items)
            .FirstOrDefaultAsync(t => t.TransferId == transferId)
            ?? throw new KeyNotFoundException("Delivery not found.");

        var user = _httpContextAccessor.HttpContext?.GetCurrentUser();
        if (!int.TryParse(transfer.DestinationBranchId, out var locationId))
            throw new InvalidOperationException("This delivery's branch is not a POS branch.");
        if (user is { IsSuperUser: false } && !user.LocationIds.Contains(locationId))
            throw new KeyNotFoundException("Delivery not found.");
        if (transfer.Status == "Completed")
            throw new InvalidOperationException("This delivery was already received.");

        var counts = request.Lines.ToDictionary(l => l.LineId);
        var bySku = await LoadVariationsBySkuAsync();
        var notes = request.Notes?.Trim() ?? string.Empty;
        if (notes.Length > 500) throw new InvalidOperationException("Notes must be 500 characters or fewer.");

        // Check every line before touching stock, so a bad count changes nothing.
        var plan = new List<(StockTransferItem Item, ProductVariation Variation, ReceiveTransferLineRequest Count)>();
        foreach (var item in transfer.Items.OrderBy(i => i.Id))
        {
            var label = string.IsNullOrWhiteSpace(item.Sku) ? item.ProductName : item.Sku;
            if (!counts.TryGetValue(item.Id, out var count))
                throw new InvalidOperationException($"Enter the count for {label}.");
            var variation = Match(item, bySku)
                ?? throw new InvalidOperationException($"{label} is not in the POS catalog yet, so it can't be received.");
            if (count.ReceivedQuantity < 0 || count.DamagedQuantity < 0)
                throw new InvalidOperationException($"Counts for {label} can't be negative.");
            if (count.ReceivedQuantity + count.DamagedQuantity > item.Quantity)
                throw new InvalidOperationException($"{label}: received plus damaged is more than the {item.Quantity} sent.");
            var reason = count.DiscrepancyReason?.Trim();
            if (reason is { Length: > 300 })
                throw new InvalidOperationException($"{label}: the reason must be 300 characters or fewer.");
            if (count.ReceivedQuantity != item.Quantity && string.IsNullOrEmpty(reason))
                throw new InvalidOperationException($"{label}: give a reason for the {item.Quantity - count.ReceivedQuantity} units not received.");
            count.DiscrepancyReason = string.IsNullOrEmpty(reason) ? null : reason;
            plan.Add((item, variation, count));
        }

        // Who took delivery: checked before any stock changes. Naming someone doesn't give them
        // the right to confirm deliveries; the caller's own access was checked above.
        var receiver = await EligibleReceiverAsync(request.ReceivedByUserId, locationId);
        var receiverName = FullName(receiver);
        var receiverStaffId = await StaffNumberAsync(receiver, receiverName);

        var now = DateTime.UtcNow;
        transfer.ReceivedByUserId = receiver.Id;
        transfer.ReceivedByName = receiverName;
        transfer.LoggedByUserId = user?.PortalUserId ?? user?.Username;
        transfer.LoggedByName = user?.DisplayName ?? user?.Username;
        transfer.ReceiptNotes = notes.Length > 0 ? notes : null;
        foreach (var (item, variation, count) in plan)
        {
            item.ResolvedVariationId = variation.VariationId;
            item.ReceivedQuantity = count.ReceivedQuantity;
            item.DamagedQuantity = count.DamagedQuantity;
            item.DiscrepancyReason = count.DiscrepancyReason;
            if (count.ReceivedQuantity == 0) continue;

            var lineNote = "IMS Delivery";
            if (count.DamagedQuantity > 0) lineNote += $" · {count.DamagedQuantity} damaged";
            if (count.DiscrepancyReason is not null) lineNote += $" · {count.DiscrepancyReason}";

            _db.StockReceivings.Add(new StockReceiving
            {
                VariationId = variation.VariationId,
                LocationId = locationId,
                QuantityReceived = count.ReceivedQuantity,
                Notes = lineNote,
                ReceivedAt = now,
                ReceivedBy = receiverStaffId,
                ReceivedByName = receiverName,
                TransferId = transfer.TransferId,
            });

            var stock = await _db.Stocks.FirstOrDefaultAsync(s => s.VariationId == variation.VariationId && s.LocationId == locationId);
            if (stock is null)
            {
                _db.Stocks.Add(new Stock { VariationId = variation.VariationId, LocationId = locationId, Quantity = count.ReceivedQuantity, UpdatedAt = now });
            }
            else
            {
                stock.Quantity += count.ReceivedQuantity;
                stock.UpdatedAt = now;
            }
        }

        transfer.Status = "Completed";
        transfer.ReceivedAt = now;
        transfer.ReconciliationState = plan.All(p => p.Count.ReceivedQuantity == p.Item.Quantity) ? "Matched" : "Discrepancy";
        transfer.ReconciledAt = now;

        // A delivery for a branch's stock request closes it, in the same save as the stock.
        if (!string.IsNullOrWhiteSpace(transfer.StockRequestId))
        {
            var stockRequest = await _db.StockRequests.FirstOrDefaultAsync(r => r.RequestId == transfer.StockRequestId);
            if (stockRequest is { Status: StockRequestStatuses.InTransit })
            {
                stockRequest.Status = StockRequestStatuses.Fulfilled;
                stockRequest.ReceivedQuantity = plan
                    .Where(p => string.Equals(p.Item.Sku?.Trim(), stockRequest.Sku, StringComparison.OrdinalIgnoreCase))
                    .Sum(p => p.Count.ReceivedQuantity);
                stockRequest.FulfilledAt = now;
            }
        }
        await _db.SaveChangesAsync();

        // One receipt per delivery, when the branch stock is saved. The SCMS confirmation below
        // (and any retry by the reconciliation sweep) is delivery bookkeeping, not a new change.
        var receivedUnits = plan.Sum(p => p.Count.ReceivedQuantity);
        var branchName = await _db.Locations.AsNoTracking()
            .Where(l => l.LocationId == locationId).Select(l => l.LocationName).FirstOrDefaultAsync();
        await _audit.RecordAsync(new AuditEvent
        {
            Module = PosModules.StockManagement,
            Action = AuditActions.Updated,
            Target = new AuditTarget("stock_transfer", transfer.TransferId, $"Delivery {transfer.TransferId}"),
            Describe = who => $"{who} received delivery {transfer.TransferId} ({receivedUnits} units){OrderAudit.AtBranch(branchName, locationId)}.",
            OccurredAt = now,
            OperationId = $"transfer-received:{transfer.TransferId}",
            Metadata = new Dictionary<string, object?>
            {
                ["operation"] = "transfer_received",
                ["location_id"] = locationId,
                ["quantity"] = receivedUnits,
                ["new_status"] = transfer.Status,
                ["reconciliation"] = transfer.ReconciliationState,
                ["received_by"] = receiver.Id,
                ["received_by_name"] = receiverName,
            },
        });

        // Stock is saved; telling SCMS is best effort. A failure is marked so the
        // reconciliation sweep re-sends the status later.
        var confirmation = BuildConfirmation(transfer);

        try
        {
            await _scms.SendReceiveConfirmationAsync(transfer.TransferId, confirmation);
            transfer.StatusSyncState = "Acknowledged";
            transfer.StatusSyncedAt = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            transfer.StatusSyncState = "Failed";
            _logger.LogWarning("Receive confirmation for {TransferId} didn't reach SCMS: {Reason}", transfer.TransferId, ex.Message);
        }
        await _db.SaveChangesAsync();

        var total = plan.Sum(p => p.Count.ReceivedQuantity);
        return transfer.StatusSyncState == "Acknowledged"
            ? $"Received {total} units into stock. IMS was notified."
            : $"Received {total} units into stock. IMS will be notified automatically.";
    }

    /// <summary>
    /// The IMS receive confirmation for a received delivery, from what was saved: the receiver and
    /// receipt time stay the original ones when the reconciliation sweep re-sends it.
    /// </summary>
    public static ReceiveConfirmationDto BuildConfirmation(StockTransfer transfer) => new()
    {
        TransferId = transfer.TransferId,
        BranchId = transfer.DestinationBranchId,
        ReceivedAt = transfer.ReceivedAt ?? DateTime.UtcNow,
        ReceivedBy = transfer.ReceivedByUserId ?? string.Empty,
        ReceivedByName = transfer.ReceivedByName ?? string.Empty,
        Status = "Completed",
        Notes = transfer.ReceiptNotes ?? string.Empty,
        StockRequestId = transfer.StockRequestId,
        ReceivedProducts = transfer.Items.OrderBy(i => i.Id).Select(i => new ReceivedProductDto
        {
            ProductId = i.ProductId,
            Sku = i.Sku,
            ExpectedQuantity = i.Quantity,
            ReceivedQuantity = i.ReceivedQuantity ?? 0,
            DamagedQuantity = i.DamagedQuantity,
            DiscrepancyReason = i.DiscrepancyReason,
        }).ToList(),
    };

    // Active POS employees (per the Portal directory) assigned to the branch.
    private async Task<List<PortalPosUser>> BranchRosterAsync(int locationId, CancellationToken cancellationToken)
    {
        var assigned = (await _db.PosUserLocations.AsNoTracking()
            .Where(a => a.LocationId == locationId)
            .Select(a => a.AuthUserId)
            .ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<PortalPosUser> staff;
        try
        {
            staff = await _directory.ListEligiblePosUsersAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Branch roster for location {LocationId} couldn't be read: {Reason}", locationId, ex.Message);
            throw new ReceiverDirectoryUnavailableException();
        }
        return staff.Where(u => assigned.Contains(u.Id)).ToList();
    }

    private async Task<PortalPosUser> EligibleReceiverAsync(string? userId, int locationId)
    {
        userId = userId?.Trim();
        if (string.IsNullOrEmpty(userId))
            throw new ReceiverNotEligibleException("Choose who received this delivery.");

        var assigned = await _db.PosUserLocations.AsNoTracking()
            .AnyAsync(a => a.AuthUserId == userId && a.LocationId == locationId);
        PortalPosUser? employee = null;
        if (assigned)
        {
            try
            {
                employee = await _directory.FindEligiblePosUserAsync(userId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Receiver {UserId} couldn't be checked: {Reason}", userId, ex.Message);
                throw new ReceiverDirectoryUnavailableException();
            }
        }
        return employee ?? throw new ReceiverNotEligibleException(
            "The selected employee is no longer an active employee of this delivery's branch. Choose someone from the updated list and confirm again.");
    }

    // The PosStaffUsers number for the receiver (StockReceiving.ReceivedBy is an int). Saved on
    // its own first: it's only an identity mapping, so it's harmless if the receipt then fails.
    private async Task<int> StaffNumberAsync(PortalPosUser employee, string name)
    {
        var existing = await _db.PosStaffUsers.FirstOrDefaultAsync(s => s.AuthUserId == employee.Id);
        if (existing is not null) return existing.Id;

        var now = DateTime.UtcNow;
        var staff = new PosStaffUser { AuthUserId = employee.Id, Username = employee.Username, DisplayName = name, FirstSeenAt = now, LastSeenAt = now };
        _db.PosStaffUsers.Add(staff);
        try
        {
            await _db.SaveChangesAsync();
            return staff.Id;
        }
        catch (DbUpdateException)
        {
            // Someone else added them at the same moment.
            _db.Entry(staff).State = EntityState.Detached;
            return await _db.PosStaffUsers.AsNoTracking().Where(s => s.AuthUserId == employee.Id).Select(s => s.Id).FirstAsync();
        }
    }

    private static string FullName(PortalPosUser user)
    {
        var name = $"{user.FirstName} {user.LastName}".Trim();
        return name.Length > 0 ? name : user.Username;
    }

    // Active variations keyed by SKU: the SKU column, or, for variations made before the
    // integration, the first segment of the name ("SKU|Pouch|250g").
    private async Task<Dictionary<string, ProductVariation>> LoadVariationsBySkuAsync()
    {
        var variations = await _db.ProductVariations.AsNoTracking()
            .Include(v => v.Product)
            .Where(v => v.IsActive)
            .ToListAsync();

        var bySku = new Dictionary<string, ProductVariation>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in variations)
        {
            var sku = !string.IsNullOrWhiteSpace(v.Sku) ? v.Sku.Trim() : v.VariationName.Split('|')[0].Trim();
            if (sku.Length > 0) bySku.TryAdd(sku, v);
        }
        return bySku;
    }

    private static ProductVariation? Match(StockTransferItem item, Dictionary<string, ProductVariation> bySku) =>
        !string.IsNullOrWhiteSpace(item.Sku) && bySku.TryGetValue(item.Sku.Trim(), out var v) ? v : null;
}

/// <summary>The chosen receiver is missing, inactive or not on the delivery's branch roster.</summary>
public sealed class ReceiverNotEligibleException(string message) : InvalidOperationException(message);

/// <summary>The Portal staff directory couldn't be read, so receivers can't be listed or checked.</summary>
public sealed class ReceiverDirectoryUnavailableException()
    : Exception("The employee list couldn't be loaded. Your counts are kept; try again in a moment.");
