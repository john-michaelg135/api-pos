using Applications.Audit;
using Applications.Interfaces;
using Api.Contracts.Inventory;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;
using Api.Middlewares;
using Infrastructures.Externals;

namespace Applications.Services;

public class InventoryService : IInventoryService
{
    private readonly PosDbContext _db;
    private readonly IHttpContextAccessor _httpContextAccessor;
private readonly ScmsApiClient _scmsClient;
private readonly IAuditLogService _auditLogService;

    public InventoryService(PosDbContext db, IHttpContextAccessor httpContextAccessor, ScmsApiClient scmsClient, IAuditLogService auditLogService)
    {
        _db = db;
        _httpContextAccessor = httpContextAccessor;
        _scmsClient = scmsClient;
        _auditLogService = auditLogService;
    }


    // ────────────────────────────────────────────────────
    // POS-010: Stock receiving from SCMS
    // ────────────────────────────────────────────────────

    public async Task<StockResponseDto> ReceiveStockAsync(StockReceivingDto dto)
    {
        // Validate variation exists
        var variation = await _db.ProductVariations
            .Include(v => v.Product)
            .FirstOrDefaultAsync(v => v.VariationId == dto.VariationId);

        if (variation == null)
            throw new InvalidOperationException($"Product variation with ID {dto.VariationId} not found.");

        // Validate location exists
        var location = await _db.Locations.FindAsync(dto.LocationId);
        if (location == null)
            throw new InvalidOperationException($"Location with ID {dto.LocationId} not found.");

        // Record the receiving event (link to the SCM transfer for reconciliation)
        var receiving = new StockReceiving
        {
            VariationId = dto.VariationId,
            LocationId = dto.LocationId,
            QuantityReceived = dto.QuantityReceived,
            Notes = dto.Notes,
            ReceivedBy = dto.ReceivedBy,
            ReceivedAt = DateTime.UtcNow,
            TransferId = dto.TransferId?.ToString()
        };

        await _db.StockReceivings.AddAsync(receiving);

        // Update or create the stock record
        var stock = await _db.Stocks
            .FirstOrDefaultAsync(s => s.VariationId == dto.VariationId && s.LocationId == dto.LocationId);

        var now = DateTime.UtcNow;

        var quantityBefore = stock?.Quantity ?? 0;
        if (stock == null)
        {
            // First time receiving this variation at this location
            stock = new Stock
            {
                VariationId = dto.VariationId,
                LocationId = dto.LocationId,
                Quantity = dto.QuantityReceived,
                UpdatedAt = now
            };
            await _db.Stocks.AddAsync(stock);
        }
        else
        {
            // Add to existing stock
            stock.Quantity += dto.QuantityReceived;
            stock.UpdatedAt = now;
            _db.Stocks.Update(stock);
        }

        await AddMovementAsync(
            dto.VariationId,
            dto.LocationId,
            dto.QuantityReceived,
            "Receipt",
            dto.TransferId.HasValue && dto.TransferId.Value > 0 ? $"Transfer #{dto.TransferId.Value}" : "Manual receipt",
            null,
            dto.Notes);
        await _db.SaveChangesAsync();


        // Only SCM-linked receipts (a real, positive TransferId) touch the SCM
        // reconciliation + status callback. Manual entries send TransferId 0 and
        // must NOT reach out to the SCM service (which may be unset/unreachable
        // in some environments) — otherwise a manual receive fails there.
        if (dto.TransferId.HasValue && dto.TransferId.Value > 0)
        {
            // Reconciliation bookkeeping: stamp receipt on the linked transfer + its matched line.
            var transferId = dto.TransferId.Value.ToString();
            var transfer = await _db.StockTransfers
                .Include(t => t.Items)
                .FirstOrDefaultAsync(t => t.TransferId == transferId);

            if (transfer != null)
            {
                transfer.ReceivedAt = now;

                // Record the received quantity against the matched line (by resolved variation,
                // falling back to the first not-yet-received line for this variation).
                var line = transfer.Items.FirstOrDefault(i => i.ResolvedVariationId == dto.VariationId)
                    ?? transfer.Items.FirstOrDefault(i => i.ReceivedQuantity == null);
                if (line != null)
                {
                    line.ResolvedVariationId = dto.VariationId;
                    line.ReceivedQuantity = (line.ReceivedQuantity ?? 0) + dto.QuantityReceived;
                }
            }

            try
            {
                await _scmsClient.UpdateTransferStatusAsync(transferId, "Completed");
                if (transfer != null)
                {
                    transfer.StatusSyncState = "Acknowledged";
                    transfer.StatusSyncedAt = DateTime.UtcNow;
                }
            }
            catch (System.Exception ex)
            {
                // Best-effort: POS stock is already updated. Mark the callback failed so
                // reconciliation can detect and re-attempt it later.
                if (transfer != null) transfer.StatusSyncState = "Failed";
                System.Console.WriteLine($"Error updating SCM transfer status for Transfer {dto.TransferId}: {ex.Message}");
            }

            if (transfer != null) await _db.SaveChangesAsync();
        }

        var response = new StockResponseDto
        {
            StockId = stock.StockId,
            VariationId = stock.VariationId,
            VariationName = variation.VariationName,
            ProductName = variation.Product?.ProductName ?? string.Empty,
            LocationId = stock.LocationId,
            LocationName = location.LocationName,
            Quantity = stock.Quantity,
            LowStockThreshold = LowStockThreshold.For(stock.MinThreshold),
            UpdatedAt = stock.UpdatedAt
        };

        // Staff receive through the page; the SCMS pull job has no request and acts as itself.
        var actor = _httpContextAccessor.HttpContext is null
            ? AuditActor.Process("pos-scms-delivery-sync", "POS SCMS delivery sync")
            : null;
        await _auditLogService.RecordAsync(
            StockAudit.ReceiptRecorded(receiving, StockAudit.ItemLabel(variation), location.LocationName, actor));

        return response;
    }

    // The SKU column, or for variations made before it, the first segment of the name ("SKU|Pouch|250g").
    private static string? VariationSku(ProductVariation? variation)
    {
        if (variation is null) return null;
        if (!string.IsNullOrWhiteSpace(variation.Sku)) return variation.Sku.Trim();
        var parts = variation.VariationName.Split('|');
        return parts.Length > 1 && parts[0].Trim().Length > 0 ? parts[0].Trim() : null;
    }

    private static string? DeliveryHistoryNotes(StockReceiving receipt)
    {
        if (receipt.TransferId is null || receipt.Notes is null) return receipt.Notes;
        var legacyPrefix = $"SCMS delivery {receipt.TransferId}";
        if (receipt.Notes == legacyPrefix) return "IMS Delivery";
        return receipt.Notes.StartsWith(legacyPrefix + " ", StringComparison.Ordinal)
            ? "IMS Delivery" + receipt.Notes[legacyPrefix.Length..]
            : receipt.Notes;
    }

    public async Task<List<StockReceivingResponseDto>> GetStockReceivingHistoryAsync(IReadOnlyCollection<int>? allowedLocationIds = null)
    {
        var rows = await ProjectReceipts(ScopedReceipts(null, allowedLocationIds)
                .OrderByDescending(sr => sr.ReceivedAt)
                .ThenByDescending(sr => sr.ReceivingId))
            .ToListAsync();
        return rows.Select(ToReceiptDto).ToList();
    }

    /// <summary>
    /// Issue #82: one page of the Stock History Log. Scope, search, count and page are all done in the database.
    /// </summary>
    public async Task<StockReceivingPageDto> GetStockReceivingPageAsync(StockReceivingPageQueryDto query, IReadOnlyCollection<int>? allowedLocationIds)
    {
        var pageSize = Math.Clamp(query.PageSize, 1, StockReceivingPageDto.MaxPageSize);
        var receipts = SearchReceipts(ScopedReceipts(query.LocationId, allowedLocationIds), query.Search);

        var total = await receipts.CountAsync();
        // A page past the end (its last receipts no longer match) answers with the last page.
        var lastPage = Math.Max(1, (total + pageSize - 1) / pageSize);
        var page = Math.Clamp(query.Page, 1, lastPage);

        var rows = await ProjectReceipts(receipts
                .OrderByDescending(sr => sr.ReceivedAt)
                .ThenByDescending(sr => sr.ReceivingId)
                .Skip((page - 1) * pageSize)
                .Take(pageSize))
            .ToListAsync();

        return new StockReceivingPageDto
        {
            Items = rows.Select(ToReceiptDto).ToList(),
            Page = page,
            PageSize = pageSize,
            Total = total,
        };
    }

    private IQueryable<StockReceiving> ScopedReceipts(int? locationId, IReadOnlyCollection<int>? allowedLocationIds)
    {
        var receipts = _db.StockReceivings.AsNoTracking();
        if (allowedLocationIds is not null)
        {
            var allowed = allowedLocationIds.ToArray();
            receipts = receipts.Where(sr => allowed.Contains(sr.LocationId));
        }
        if (locationId.HasValue) receipts = receipts.Where(sr => sr.LocationId == locationId.Value);
        return receipts;
    }

    private static readonly string[] ReceiptDateFormats =
        ["M/d/yyyy", "MM/dd/yyyy", "yyyy-MM-dd", "MMM d, yyyy", "MMMM d, yyyy", "MMM d yyyy", "MMMM d yyyy", "MMM d", "MMMM d"];

    private static readonly TimeSpan ManilaOffset = TimeSpan.FromHours(8);

    /// <summary>
    /// A search that reads as a date lists that Manila day. Otherwise every word must appear in the product,
    /// variation, branch, transfer ID or notes ("IMS" also finds IMS deliveries, as the log labels them).
    /// </summary>
    private static IQueryable<StockReceiving> SearchReceipts(IQueryable<StockReceiving> receipts, string? search)
    {
        var text = search?.Trim();
        if (string.IsNullOrEmpty(text)) return receipts;

        if (DateTime.TryParseExact(text, ReceiptDateFormats, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AllowWhiteSpaces, out var day))
        {
            var start = DateTime.SpecifyKind(day.Date - ManilaOffset, DateTimeKind.Utc);
            var end = start.AddDays(1);
            return receipts.Where(sr => sr.ReceivedAt >= start && sr.ReceivedAt < end);
        }

        foreach (var word in text.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var term = word;
            receipts = receipts.Where(sr =>
                sr.Variation!.Product!.ProductName.ToLower().Contains(term)
                || sr.Variation!.VariationName.ToLower().Contains(term)
                || sr.Location!.LocationName.ToLower().Contains(term)
                || (sr.TransferId ?? "").ToLower().Contains(term)
                || (sr.Notes ?? "").ToLower().Contains(term)
                || (sr.TransferId != null && "ims delivery".Contains(term)));
        }
        return receipts;
    }

    private sealed record ReceiptRow(
        int ReceivingId, int VariationId, string? VariationName, string? ProductName, int LocationId, string? LocationName,
        int QuantityReceived, string? TransferId, string? Notes, int? ReceivedBy, DateTime ReceivedAt);

    /// <summary>Only the columns the log shows, in one query (no tracked entities or joined rows).</summary>
    private static IQueryable<ReceiptRow> ProjectReceipts(IQueryable<StockReceiving> receipts) =>
        receipts.Select(sr => new ReceiptRow(
            sr.ReceivingId, sr.VariationId, sr.Variation!.VariationName, sr.Variation!.Product!.ProductName,
            sr.LocationId, sr.Location!.LocationName, sr.QuantityReceived, sr.TransferId, sr.Notes, sr.ReceivedBy, sr.ReceivedAt));

    private static StockReceivingResponseDto ToReceiptDto(ReceiptRow row) => new()
    {
        ReceivingId = row.ReceivingId,
        VariationId = row.VariationId,
        VariationName = row.VariationName ?? string.Empty,
        ProductName = row.ProductName ?? string.Empty,
        LocationId = row.LocationId,
        LocationName = row.LocationName ?? string.Empty,
        QuantityReceived = row.QuantityReceived,
        TransferId = row.TransferId,
        Notes = DeliveryHistoryNotes(new StockReceiving { TransferId = row.TransferId, Notes = row.Notes }),
        ReceivedBy = row.ReceivedBy,
        ReceivedAt = row.ReceivedAt,
    };

    // ────────────────────────────────────────────────────
    // POS-012: View current stock per location
    // ────────────────────────────────────────────────────

    public async Task<List<StockResponseDto>> GetStockByLocationAsync(int locationId)
    {
        var currentUser = _httpContextAccessor.HttpContext?.GetCurrentUser();
        if (currentUser?.SubRole == "Cashier" && currentUser.LocationId != locationId)
        {
            throw new InvalidOperationException("You are not authorized to view stocks for other locations.");
        }

        var stocks = await _db.Stocks
            .Include(s => s.Variation)
                .ThenInclude(v => v!.Product)
            .Include(s => s.Location)
            .Where(s => s.LocationId == locationId)
            .OrderBy(s => s.Variation!.Product!.ProductName)
            .ToListAsync();

        return stocks.Select(s => new StockResponseDto
        {
            StockId = s.StockId,
            VariationId = s.VariationId,
            VariationName = s.Variation?.VariationName ?? string.Empty,
            Sku = VariationSku(s.Variation),
            ProductName = s.Variation?.Product?.ProductName ?? string.Empty,
            LocationId = s.LocationId,
            LocationName = s.Location?.LocationName ?? string.Empty,
            Quantity = s.Quantity,
            LowStockThreshold = LowStockThreshold.For(s.MinThreshold),
            UpdatedAt = s.UpdatedAt
        }).ToList();
    }

    // ────────────────────────────────────────────────────
    // POS-012 (extended): View all stock across all locations
    // ────────────────────────────────────────────────────

    public async Task<List<StockResponseDto>> GetAllStockAsync()
    {
        var currentUser = _httpContextAccessor.HttpContext?.GetCurrentUser();
        var query = _db.Stocks.AsQueryable();

        if (currentUser?.SubRole == "Cashier")
        {
            var locationId = currentUser.LocationId ?? 0;
            query = query.Where(s => s.LocationId == locationId);
        }

        var stocks = await query
            .Include(s => s.Variation)
                .ThenInclude(v => v!.Product)
            .Include(s => s.Location)
            .OrderBy(s => s.Variation!.Product!.ProductName)
            .ThenBy(s => s.Variation!.VariationName)
            .ToListAsync();

        return stocks.Select(s => new StockResponseDto
        {
            StockId = s.StockId,
            VariationId = s.VariationId,
            VariationName = s.Variation?.VariationName ?? string.Empty,
            Sku = VariationSku(s.Variation),
            ProductName = s.Variation?.Product?.ProductName ?? string.Empty,
            LocationId = s.LocationId,
            LocationName = s.Location?.LocationName ?? string.Empty,
            Quantity = s.Quantity,
            LowStockThreshold = LowStockThreshold.For(s.MinThreshold),
            UpdatedAt = s.UpdatedAt
        }).ToList();
    }

    /// <summary>
    /// Issue #82: the Stock Levels grid. One branch, or every branch the caller may see, filtered in SQL and
    /// read as one projection.
    /// </summary>
    public async Task<List<StockResponseDto>> GetStockLevelsAsync(int? locationId, IReadOnlyCollection<int>? allowedLocationIds)
    {
        var currentUser = _httpContextAccessor.HttpContext?.GetCurrentUser();
        var query = _db.Stocks.AsNoTracking();

        if (currentUser?.SubRole == "Cashier")
        {
            var cashierLocationId = currentUser.LocationId ?? 0;
            query = query.Where(s => s.LocationId == cashierLocationId);
        }
        if (allowedLocationIds is not null)
        {
            var allowed = allowedLocationIds.ToArray();
            query = query.Where(s => allowed.Contains(s.LocationId));
        }
        if (locationId.HasValue) query = query.Where(s => s.LocationId == locationId.Value);

        var rows = await query
            .OrderBy(s => s.Variation!.Product!.ProductName)
            .ThenBy(s => s.Variation!.VariationName)
            .Select(s => new
            {
                s.StockId,
                s.VariationId,
                VariationName = s.Variation!.VariationName,
                VariationSku = s.Variation!.Sku,
                ProductName = s.Variation!.Product!.ProductName,
                s.LocationId,
                LocationName = s.Location!.LocationName,
                s.Quantity,
                s.MinThreshold,
                s.UpdatedAt,
            })
            .ToListAsync();

        return rows.Select(s => new StockResponseDto
        {
            StockId = s.StockId,
            VariationId = s.VariationId,
            VariationName = s.VariationName ?? string.Empty,
            Sku = VariationSku(new ProductVariation { Sku = s.VariationSku, VariationName = s.VariationName ?? string.Empty }),
            ProductName = s.ProductName ?? string.Empty,
            LocationId = s.LocationId,
            LocationName = s.LocationName ?? string.Empty,
            Quantity = s.Quantity,
            LowStockThreshold = LowStockThreshold.For(s.MinThreshold),
            UpdatedAt = s.UpdatedAt
        }).ToList();
    }

    // ────────────────────────────────────────────────────
    // POS-018: Low-stock threshold alerts
    // ────────────────────────────────────────────────────

    public async Task<List<LowStockAlertDto>> GetLowStockAlertsAsync()
    {
        var currentUser = _httpContextAccessor.HttpContext?.GetCurrentUser();
        var query = _db.Stocks.AsQueryable();

        if (currentUser?.SubRole == "Cashier")
        {
            var locationId = currentUser.LocationId ?? 0;
            query = query.Where(s => s.LocationId == locationId);
        }

        var defaultLevel = LowStockThreshold.Default;
        var lowStocks = await query
            .Include(s => s.Variation)
                .ThenInclude(v => v!.Product)
            .Include(s => s.Location)
            .Where(s => s.MinThreshold > 0 ? s.Quantity < s.MinThreshold : defaultLevel > 0 && s.Quantity < defaultLevel)
            .OrderBy(s => s.Variation!.Product!.ProductName)
            .ToListAsync();

        return lowStocks.Select(s => new LowStockAlertDto
        {
            StockId = s.StockId,
            VariationId = s.VariationId,
            VariationName = s.Variation?.VariationName ?? string.Empty,
            ProductName = s.Variation?.Product?.ProductName ?? string.Empty,
            LocationId = s.LocationId,
            LocationName = s.Location?.LocationName ?? string.Empty,
            Quantity = s.Quantity,
            MinThreshold = LowStockThreshold.For(s.MinThreshold)
        }).ToList();
    }

    // ────────────────────────────────────────────────────
    // POS-011: Auto deduct stock when order is confirmed
    // ────────────────────────────────────────────────────

    public async Task DeductStockAsync(
        int variationId,
        int locationId,
        int quantity,
        int? orderId = null,
        string movementType = "Sale",
        string? reference = null,
        string? notes = null)
    {
        var stock = await _db.Stocks
            .FirstOrDefaultAsync(s => s.VariationId == variationId && s.LocationId == locationId);

        if (stock == null)
            throw new InvalidOperationException($"No stock record found for variation {variationId} at location {locationId}.");

        if (stock.Quantity < quantity)
            throw new InvalidOperationException($"Insufficient stock. Available: {stock.Quantity}, Requested: {quantity}.");

        stock.Quantity -= quantity;
        stock.UpdatedAt = DateTime.UtcNow;

        _db.Stocks.Update(stock);
        await AddMovementAsync(
            variationId,
            locationId,
            -quantity,
            movementType,
            reference ?? (orderId.HasValue ? $"Order #{orderId.Value}" : null),
            orderId,
            notes);
        await _db.SaveChangesAsync();
    }

    // ────────────────────────────────────────────────────
    // POS-017: Restore stock when a refund is approved
    // ────────────────────────────────────────────────────

    public async Task RestoreStockAsync(
        int variationId,
        int locationId,
        int quantity,
        int? orderId = null,
        string movementType = "Refund",
        string? reference = null)
    {
        var stock = await _db.Stocks
            .FirstOrDefaultAsync(s => s.VariationId == variationId && s.LocationId == locationId);

        var now = DateTime.UtcNow;

        if (stock == null)
        {
            // No stock record yet — create one with the returned quantity
            stock = new Stock
            {
                VariationId = variationId,
                LocationId  = locationId,
                Quantity    = quantity,
                UpdatedAt   = now
            };
            await _db.Stocks.AddAsync(stock);
            await AddMovementAsync(
                variationId,
                locationId,
                quantity,
                movementType,
                reference ?? (orderId.HasValue ? $"Order #{orderId.Value}" : null),
                orderId);
        }
        else
        {
            stock.Quantity  += quantity;
            stock.UpdatedAt  = now;
            _db.Stocks.Update(stock);
            await AddMovementAsync(
                variationId,
                locationId,
                quantity,
                movementType,
                reference ?? (orderId.HasValue ? $"Order #{orderId.Value}" : null),
                orderId);
        }

        await _db.SaveChangesAsync();
    }

    public async Task RecordStockLossAsync(
        int variationId,
        int locationId,
        int quantity,
        int? orderId = null,
        string? reference = null,
        string? notes = null)
    {
        if (quantity <= 0)
            throw new InvalidOperationException("Stock loss quantity must be greater than zero.");

        // The sale deduction already removed these units from stock. Keep the loss
        // as a separate negative ledger movement without changing the stock row.
        await AddMovementAsync(
            variationId,
            locationId,
            -quantity,
            "Loss",
            reference ?? (orderId.HasValue ? $"Order #{orderId.Value}" : null),
            orderId,
            notes ?? $"System loss: {quantity} unsellable unit(s).");
        await _db.SaveChangesAsync();
    }

    private const int LedgerMovementLimit = 1000;
    private const int LegacyOrderLimit = 500;

    /// <summary>
    /// The movement history, newest first, with the balance before and after each row. Issue #82: the item dialog
    /// passes <paramref name="variationId"/> and <paramref name="locationId"/>, and every source (the ledger and
    /// the legacy orders, receipts, adjustments and refunds it reconciles) is filtered to them in SQL.
    /// Balances are worked back from the current stock, so the rows returned always run unbroken up to now: when
    /// the ledger or the legacy orders reach their limit, older rows from every source are left out together.
    /// </summary>
    public async Task<List<StockMovementResponseDto>> GetStockMovementsAsync(
        int? locationId,
        DateTime? from,
        DateTime? to,
        int? variationId = null)
    {
        var query = _db.StockMovements
            .AsNoTracking()
            .Include(m => m.Variation)
                .ThenInclude(v => v!.Product)
            .Include(m => m.Location)
            .AsQueryable();

        if (locationId.HasValue) query = query.Where(m => m.LocationId == locationId.Value);
        if (variationId.HasValue) query = query.Where(m => m.VariationId == variationId.Value);
        if (from.HasValue) query = query.Where(m => m.OccurredAt >= from.Value);
        if (to.HasValue) query = query.Where(m => m.OccurredAt < to.Value);

        var movements = await query
            .OrderByDescending(m => m.OccurredAt)
            .ThenByDescending(m => m.StockMovementId)
            .Take(LedgerMovementLimit)
            .ToListAsync();

        // Rows at or before this moment may be missing from a source that reached its limit.
        DateTime? cutoff = movements.Count == LedgerMovementLimit ? movements[^1].OccurredAt : null;

        var existingKeys = movements
            .Where(m => m.OrderId.HasValue)
            .Select(m => (m.OrderId!.Value, m.VariationId, m.QuantityDelta))
            .ToHashSet();

        var legacyOrders = await _db.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
                .ThenInclude(item => item.ProductVariation)
            .Include(o => o.Location)
            .Where(o =>
                o.LocationId.HasValue
                && (!locationId.HasValue || o.LocationId == locationId.Value)
                && (!variationId.HasValue || o.OrderItems.Any(item => item.VariationId == variationId.Value))
                && o.PaymentStatus == "Paid"
                && o.OrderStatus != "Cancelled"
                && o.OrderStatus != "Voided"
                && (!from.HasValue || o.CreatedAt >= from.Value)
                && (!to.HasValue || o.CreatedAt < to.Value))
            .OrderByDescending(o => o.CreatedAt)
            .Take(LegacyOrderLimit)
            .ToListAsync();
        if (legacyOrders.Count == LegacyOrderLimit && (cutoff is null || legacyOrders[^1].CreatedAt > cutoff))
            cutoff = legacyOrders[^1].CreatedAt;

        foreach (var order in legacyOrders)
        {
            foreach (var item in order.OrderItems)
            {
                if (variationId.HasValue && item.VariationId != variationId.Value) continue;
                var key = (order.OrderId, item.VariationId, -item.Quantity);
                if (!existingKeys.Contains(key))
                {
                    movements.Add(new StockMovement
                    {
                        StockMovementId = -order.OrderId,
                        VariationId = item.VariationId,
                        LocationId = order.LocationId!.Value,
                        QuantityDelta = -item.Quantity,
                        MovementType = "Sale",
                        Reference = order.OrderNumber,
                        OrderId = order.OrderId,
                        OccurredAt = order.CreatedAt,
                        Variation = item.ProductVariation,
                        Location = order.Location,
                    });
                }
            }
        }

        var legacyReceivings = await _db.StockReceivings
            .AsNoTracking()
            .Include(receiving => receiving.Variation)
                .ThenInclude(variation => variation!.Product)
            .Include(receiving => receiving.Location)
            .Where(receiving =>
                (!locationId.HasValue || receiving.LocationId == locationId.Value)
                && (!variationId.HasValue || receiving.VariationId == variationId.Value)
                && (!from.HasValue || receiving.ReceivedAt >= from.Value)
                && (!to.HasValue || receiving.ReceivedAt < to.Value))
            .ToListAsync();

        // Receipts from an IMS delivery link to it, so Stock History can open the receipt.
        var transferByMovementId = legacyReceivings
            .Where(receiving => receiving.TransferId is { Length: > 0 })
            .ToDictionary(receiving => -1_000_000_000L - receiving.ReceivingId, receiving => receiving.TransferId!);
        movements.AddRange(legacyReceivings
            .Where(receiving => !movements.Any(m =>
                m.MovementType == "Receipt"
                && m.LocationId == receiving.LocationId
                && m.VariationId == receiving.VariationId
                && m.QuantityDelta == receiving.QuantityReceived
                && Math.Abs((m.OccurredAt - receiving.ReceivedAt).TotalSeconds) <= 5))
            .Select(receiving => new StockMovement
            {
                StockMovementId = -1_000_000_000L - receiving.ReceivingId,
                VariationId = receiving.VariationId,
                LocationId = receiving.LocationId,
                QuantityDelta = receiving.QuantityReceived,
                MovementType = "Receipt",
                Reference = receiving.TransferId is { Length: > 0 } ? $"Transfer #{receiving.TransferId}" : "Manual receipt",
                Notes = receiving.Notes,
                OccurredAt = receiving.ReceivedAt,
                Variation = receiving.Variation,
                Location = receiving.Location,
            }));

        var legacyAdjustments = await _db.StockAdjustments
            .AsNoTracking()
            .Include(adjustment => adjustment.Variation)
                .ThenInclude(variation => variation!.Product)
            .Include(adjustment => adjustment.Location)
            .Where(adjustment =>
                adjustment.Status == "Approved"
                && adjustment.ApprovedAt.HasValue
                && (!locationId.HasValue || adjustment.LocationId == locationId.Value)
                && (!variationId.HasValue || adjustment.VariationId == variationId.Value)
                && (!from.HasValue || adjustment.ApprovedAt >= from.Value)
                && (!to.HasValue || adjustment.ApprovedAt < to.Value))
            .ToListAsync();

        movements.AddRange(legacyAdjustments
            // A recorded system loss has its own StockLoss movement.
            .Where(adjustment => adjustment.AdjustmentType != StockLossType)
            .Where(adjustment => !movements.Any(m =>
                m.MovementType == "Adjustment"
                && m.LocationId == adjustment.LocationId
                && m.VariationId == adjustment.VariationId
                && m.QuantityDelta == adjustment.Quantity
                && Math.Abs((m.OccurredAt - adjustment.ApprovedAt!.Value).TotalSeconds) <= 5))
            .Select(adjustment => new StockMovement
            {
                StockMovementId = -2_000_000_000L - adjustment.AdjustmentId,
                VariationId = adjustment.VariationId,
                LocationId = adjustment.LocationId,
                QuantityDelta = adjustment.Quantity,
                MovementType = "Adjustment",
                Reference = $"Adjustment #{adjustment.AdjustmentId}",
                Notes = adjustment.Reason,
                OccurredAt = adjustment.ApprovedAt!.Value,
                Variation = adjustment.Variation,
                Location = adjustment.Location,
            }));

        var legacyRefunds = await _db.RefundRequests
            .AsNoTracking()
            .Include(refund => refund.Variation)
                .ThenInclude(variation => variation!.Product)
            .Where(refund =>
                refund.Status == "Approved"
                && refund.ApprovedAt.HasValue
                && (!locationId.HasValue || refund.LocationId == locationId.Value)
                && (!variationId.HasValue || refund.VariationId == variationId.Value)
                && (!from.HasValue || refund.ApprovedAt >= from.Value)
                && (!to.HasValue || refund.ApprovedAt < to.Value))
            .ToListAsync();

        // Refunds approved before restocks were logged as movements get a stand-in row. Not for
        // unsellable refunds: those units were written off (a Loss row), never put back in stock.
        movements.AddRange(legacyRefunds
            .Where(refund =>
                !refund.Reason.Contains("(Unsellable)", StringComparison.OrdinalIgnoreCase)
                && !refund.Reason.StartsWith("Damaged/Expired", StringComparison.OrdinalIgnoreCase)
                && !movements.Any(m =>
                    m.MovementType == "Loss"
                    && m.OrderId == refund.OrderId
                    && m.VariationId == refund.VariationId)
                && !movements.Any(m =>
                    m.MovementType == "Refund"
                    && m.OrderId == refund.OrderId
                    && m.VariationId == refund.VariationId
                    && m.QuantityDelta == refund.QuantityToReturn
                    && Math.Abs((m.OccurredAt - refund.ApprovedAt!.Value).TotalSeconds) <= 5))
            .Select(refund => new StockMovement
            {
                StockMovementId = -3_000_000_000L - refund.RefundRequestId,
                VariationId = refund.VariationId,
                LocationId = refund.LocationId,
                QuantityDelta = refund.QuantityToReturn,
                MovementType = "Refund",
                Reference = $"Refund #{refund.RefundRequestId}",
                OrderId = refund.OrderId,
                OccurredAt = refund.ApprovedAt!.Value,
                Variation = refund.Variation,
                Location = null,
            }));

        // Keep only the unbroken stretch up to now, so the balances worked back from current stock stay right and
        // a legacy stand-in is never added for a ledger row that was merely past the limit.
        if (cutoff is { } since) movements.RemoveAll(m => m.OccurredAt <= since);

        var variationIds = movements.Select(m => m.VariationId).Distinct().ToArray();
        var currentStocks = await _db.Stocks
            .AsNoTracking()
            .Where(s => (!locationId.HasValue || s.LocationId == locationId.Value)
                && variationIds.Contains(s.VariationId))
            .ToDictionaryAsync(s => (s.LocationId, s.VariationId), s => s.Quantity);
        var locationIds = movements.Select(m => m.LocationId).Distinct().ToArray();
        var locationNames = await _db.Locations
            .AsNoTracking()
            .Where(location => locationIds.Contains(location.LocationId))
            .ToDictionaryAsync(location => location.LocationId, location => location.LocationName);

        // Older system-loss rows were initially recorded with a zero delta. Recover
        // their displayed quantity from the originating order item.
        var legacyLosses = movements
            .Where(m => m.MovementType == "Loss" && m.QuantityDelta == 0 && m.OrderId.HasValue)
            .Select(m => m.OrderId!.Value)
            .Distinct()
            .ToArray();
        if (legacyLosses.Length > 0)
        {
            var lossQuantities = await _db.OrderItems
                .AsNoTracking()
                .Where(item => legacyLosses.Contains(item.OrderId))
                .GroupBy(item => new { item.OrderId, item.VariationId })
                .Select(group => new { group.Key.OrderId, group.Key.VariationId, Quantity = group.Sum(item => item.Quantity) })
                .ToListAsync();

            foreach (var movement in movements.Where(m => m.MovementType == "Loss" && m.QuantityDelta == 0 && m.OrderId.HasValue))
            {
                var quantity = lossQuantities
                    .FirstOrDefault(item => item.OrderId == movement.OrderId!.Value && item.VariationId == movement.VariationId)
                    ?.Quantity;
                if (quantity.HasValue)
                    movement.QuantityDelta = -quantity.Value;
            }
        }

        return movements
            .GroupBy(m => (m.LocationId, m.VariationId))
            .SelectMany(group =>
            {
                var ordered = group
                    .OrderBy(m => m.OccurredAt)
                    .ThenBy(m => m.StockMovementId)
                    .ToList();
                // A Loss writes off units the sale already took out of stock, so it shows how
                // many were lost but doesn't move the balance.
                static int StockEffect(StockMovement m) => m.MovementType == "Loss" ? 0 : m.QuantityDelta;
                var quantityAfterAll = currentStocks.GetValueOrDefault(group.Key);
                    var quantityBeforeAll = quantityAfterAll - ordered.Sum(StockEffect);
                    var running = quantityBeforeAll;
                    return ordered.Select(m =>
                    {
                        var before = running;
                        running += StockEffect(m);
                    return new StockMovementResponseDto
                    {
                        StockMovementId = m.StockMovementId,
                        VariationId = m.VariationId,
                        VariationName = m.Variation?.VariationName ?? string.Empty,
                        ProductName = m.Variation?.Product?.ProductName ?? string.Empty,
                        LocationId = m.LocationId,
                        LocationName = m.Location?.LocationName
                            ?? locationNames.GetValueOrDefault(m.LocationId, string.Empty),
                        QuantityDelta = m.QuantityDelta,
                        MovementType = m.MovementType,
                        Reference = m.Reference,
                        Notes = m.Notes,
                        OrderId = m.OrderId,
                        TransferId = transferByMovementId.GetValueOrDefault(m.StockMovementId),
                        OccurredAt = m.OccurredAt,
                        QuantityBefore = before,
                        QuantityAfter = running,
                    };
                });
            })
            .OrderByDescending(m => m.OccurredAt)
            .ThenByDescending(m => m.StockMovementId)
            .ToList();
    }

    /// <summary>AdjustmentType and MovementType of a manager-recorded system loss.</summary>
    public const string StockLossType = "StockLoss";

    private async Task AddMovementAsync(
        int variationId,
        int locationId,
        int quantityDelta,
        string movementType,
        string? reference,
        int? orderId,
        string? notes = null)
    {
        await _db.StockMovements.AddAsync(new StockMovement
        {
            VariationId = variationId,
            LocationId = locationId,
            QuantityDelta = quantityDelta,
            MovementType = movementType,
            Reference = reference,
            OrderId = orderId,
            Notes = notes,
            OccurredAt = DateTime.UtcNow,
        });
    }

    // ────────────────────────────────────────────────────
    // POS-019 & 020: Stock adjustments
    // ────────────────────────────────────────────────────

    public async Task<StockAdjustmentResponseDto> SubmitStockAdjustmentAsync(StockAdjustmentRequestDto dto)
    {
        var adjustment = new StockAdjustment
        {
            VariationId = dto.VariationId,
            LocationId = dto.LocationId,
            Quantity = dto.Quantity,
            AdjustmentType = dto.AdjustmentType,
            Reason = dto.Reason,
            Status = "PendingApproval",
            SubmittedBy = dto.SubmittedBy,
            CreatedAt = DateTime.UtcNow
        };

        await _db.StockAdjustments.AddAsync(adjustment);
        await _db.SaveChangesAsync();

        var response = new StockAdjustmentResponseDto
        {
            AdjustmentId = adjustment.AdjustmentId,
            VariationId = adjustment.VariationId,
            LocationId = adjustment.LocationId,
            Quantity = adjustment.Quantity,
            AdjustmentType = adjustment.AdjustmentType,
            Reason = adjustment.Reason,
            Status = adjustment.Status,
            SubmittedBy = adjustment.SubmittedBy,
            CreatedAt = adjustment.CreatedAt,
            UpdatedAt = DateTime.UtcNow
        };

        var (item, branch) = await AdjustmentLabelsAsync(adjustment);
        await _auditLogService.RecordAsync(StockAudit.AdjustmentSubmitted(adjustment, item, branch));

        return response;
    }

    public async Task<StockAdjustmentResponseDto> ApproveStockAdjustmentAsync(int adjustmentId, int approvedBy)
    {
        var adjustment = await _db.StockAdjustments.FindAsync(adjustmentId);
        if (adjustment == null)
            throw new InvalidOperationException($"Adjustment {adjustmentId} not found.");

        if (adjustment.Status != "Pending" && adjustment.Status != "PendingApproval")
            throw new InvalidOperationException($"Adjustment is already {adjustment.Status}.");

        // Apply the quantity change to stock
        var stock = await _db.Stocks
            .FirstOrDefaultAsync(s => s.VariationId == adjustment.VariationId && s.LocationId == adjustment.LocationId);

        if (stock == null)
        {
            // If it's a positive adjustment, create the stock
            if (adjustment.Quantity > 0)
            {
                stock = new Stock
                {
                    VariationId = adjustment.VariationId,
                    LocationId = adjustment.LocationId,
                    Quantity = adjustment.Quantity,
                    UpdatedAt = DateTime.UtcNow
                };
                await _db.Stocks.AddAsync(stock);
            }
            else
            {
                throw new InvalidOperationException($"No stock record found for variation {adjustment.VariationId} at location {adjustment.LocationId}. Cannot deduct.");
            }
        }
        else
        {
            if (adjustment.Quantity < 0 && stock.Quantity + adjustment.Quantity < 0)
            {
                throw new InvalidOperationException($"Insufficient stock for deduction. Available: {stock.Quantity}, Requested deduction: {Math.Abs(adjustment.Quantity)}.");
            }
            
            stock.Quantity += adjustment.Quantity;
            stock.UpdatedAt = DateTime.UtcNow;
            _db.Stocks.Update(stock);
        }

        var previousStatus = adjustment.Status;
        adjustment.Status = "Approved";
        adjustment.ApprovedBy = approvedBy;
        adjustment.ApprovedAt = DateTime.UtcNow;
        _db.StockAdjustments.Update(adjustment);

        await _db.SaveChangesAsync();

        var response = new StockAdjustmentResponseDto
        {
            AdjustmentId = adjustment.AdjustmentId,
            VariationId = adjustment.VariationId,
            LocationId = adjustment.LocationId,
            Quantity = adjustment.Quantity,
            AdjustmentType = adjustment.AdjustmentType,
            Reason = adjustment.Reason,
            Status = adjustment.Status,
            SubmittedBy = adjustment.SubmittedBy,
            ApprovedBy = adjustment.ApprovedBy,
            CreatedAt = adjustment.CreatedAt,
            UpdatedAt = DateTime.UtcNow
        };

        var (item, branch) = await AdjustmentLabelsAsync(adjustment);
        await _auditLogService.RecordAsync(StockAudit.AdjustmentApproved(adjustment, item, branch, previousStatus));

        return response;
    }

    private async Task<(string Item, string? Branch)> AdjustmentLabelsAsync(StockAdjustment adjustment)
    {
        var variation = await _db.ProductVariations.AsNoTracking().Include(v => v.Product)
            .FirstOrDefaultAsync(v => v.VariationId == adjustment.VariationId);
        var branch = await _db.Locations.AsNoTracking()
            .Where(l => l.LocationId == adjustment.LocationId).Select(l => l.LocationName).FirstOrDefaultAsync();
        return (StockAudit.ItemLabel(variation), branch);
    }
}
