using Applications.Interfaces;
using Api.Contracts.OrderEntry;
using Api.Contracts.Shared;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;
using Api.Middlewares;
using Applications.Audit;
using Applications.SeniorPwd;
using Applications.GcashPayments;
using Api.Contracts.SeniorPwd;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Applications.Services;

public class OrderEntryService : IOrderEntryService
{
    // web-pos#164: the minimum saved on Manage → Settings → Orders, else the environment's.
    private static int MinimumInstitutionalWeightKg => InstitutionalMinimumWeight.Kg;

    private readonly PosDbContext _db;
    private readonly IInventoryService _inventoryService;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IXenditService _xenditService;
    private readonly IAuditLogService _auditLogService;

    private readonly IPosStaffIdentity _staff;
    private readonly SeniorPwdDiscountService _seniorPwd;
    private readonly IGcashEvidenceService? _gcash;

    public OrderEntryService(
        PosDbContext db,
        IInventoryService inventoryService,
        IHttpContextAccessor httpContextAccessor,
        IXenditService xenditService,
        IAuditLogService auditLogService,
        IPosStaffIdentity staff,
        SeniorPwdDiscountService seniorPwd,
        IGcashEvidenceService? gcash = null)
    {
        _db = db;
        _gcash = gcash;
        _seniorPwd = seniorPwd;
        _staff = staff;
        _inventoryService = inventoryService;
        _httpContextAccessor = httpContextAccessor;
        _xenditService = xenditService;
        _auditLogService = auditLogService;
    }

    // ────────────────────────────────────────────────────
    // POS-005: Product grid for POS order screen
    // ────────────────────────────────────────────────────

    public async Task<List<ProductGridItemDto>> GetProductGridAsync(int? locationId = null, bool includeUnpriced = false)
    {
        var currentUser = _httpContextAccessor.HttpContext?.GetCurrentUser();
        if (currentUser?.SubRole == "Cashier")
        {
            // Issue #79: a cashier sells at the register they picked, as long as it is one of
            // theirs; anything else falls back to their current branch. Cashiers never see
            // unpriced items, so they are not read for them.
            if (!locationId.HasValue || !currentUser.LocationIds.Contains(locationId.Value))
                locationId = currentUser.LocationId;
            includeUnpriced = false;
        }

        if (!locationId.HasValue)
            return await CatalogGridAsync(includeUnpriced);

        // Issue #79: for a branch, one read from that branch's stock rows. Only what the branch
        // carries (a stock record there, received or adjusted at some point), with its quantity,
        // product and selling price in the same query, instead of a membership check followed
        // by a second read for quantities. Stock has one row per variation and branch.
        var branchId = locationId.Value;
        var rows = await _db.Stocks
            .AsNoTracking()
            .Where(s => s.LocationId == branchId && s.Variation!.IsActive && s.Variation.Product.IsActive)
            .Select(s => new
            {
                s.Quantity,
                s.Variation!.VariationId,
                s.Variation.VariationName,
                s.Variation.Product.ProductId,
                s.Variation.Product.ProductName,
                ProductImage = s.Variation.Product.PosImage ?? s.Variation.Product.ProductImage,
                s.Variation.Product.ProductCategory,
                Price = s.Variation.ProductPrices
                    .Where(pp => pp.IsActive && pp.Price > 0)
                    .Select(pp => (decimal?)pp.Price)
                    .FirstOrDefault(),
            })
            // Unpriced variations (e.g. just synced from SCMS) can't be sold until a manager prices
            // them; managers ask for them anyway so the sales screen can show them as "No price set".
            .Where(r => includeUnpriced || r.Price != null)
            .OrderBy(r => r.ProductName)
            .ThenBy(r => r.VariationName)
            .ToListAsync();

        return rows.Select(r => new ProductGridItemDto
        {
            ProductId       = r.ProductId,
            ProductName     = r.ProductName,
            ProductImage    = r.ProductImage,
            ProductCategory = r.ProductCategory,
            VariationId     = r.VariationId,
            VariationName   = r.VariationName,
            Price           = r.Price ?? 0,
            HasPrice        = r.Price != null,
            // EC-004: stock availability at the branch
            StockQuantity   = r.Quantity,
            IsInStock       = r.Quantity > 0,
        }).ToList();
    }

    /// <summary>The whole active catalog, for callers with no branch. No stock overlay.</summary>
    private async Task<List<ProductGridItemDto>> CatalogGridAsync(bool includeUnpriced)
    {
        var query = _db.ProductVariations
            .AsNoTracking()
            .Where(v => v.IsActive && v.Product.IsActive);

        if (!includeUnpriced)
            query = query.Where(v => v.ProductPrices.Any(pp => pp.IsActive && pp.Price > 0));

        return await query
            .Select(v => new ProductGridItemDto
            {
                ProductId       = v.Product.ProductId,
                ProductName     = v.Product.ProductName,
                ProductImage    = v.Product.PosImage ?? v.Product.ProductImage,
                ProductCategory = v.Product.ProductCategory,
                VariationId     = v.VariationId,
                VariationName   = v.VariationName,
                Price           = v.ProductPrices
                    .Where(pp => pp.IsActive && pp.Price > 0)
                    .Select(pp => pp.Price)
                    .FirstOrDefault(),
                HasPrice        = v.ProductPrices.Any(pp => pp.IsActive && pp.Price > 0)
            })
            .OrderBy(g => g.ProductName)
            .ThenBy(g => g.VariationName)
            .ToListAsync();
    }

    // ────────────────────────────────────────────────────
    // POS-006: Order creation (with price snapshot — POS-004)
    // ────────────────────────────────────────────────────

    // Store and institutional sales are paid in full by Cash or GCash (COD is no longer
    // offered; older COD orders stay as they are). Also fixes the casing for reports.
    private static string RequireCashOrGcash(string? paymentMethod) =>
        string.Equals(paymentMethod?.Trim(), "Cash", StringComparison.OrdinalIgnoreCase) ? "Cash"
        : string.Equals(paymentMethod?.Trim(), "GCash", StringComparison.OrdinalIgnoreCase) ? "GCash"
        : throw new InvalidOperationException("Payment must be Cash or GCash.");

    /// <summary>
    /// Cash handed over and change handed back for a cash sale. Without a tender the customer paid
    /// the exact amount. A tender below the total is refused.
    /// </summary>
    public static (decimal? Tendered, decimal? Change) CashTender(decimal? amountTendered, decimal totalAmount)
    {
        var tendered = Math.Round(amountTendered ?? totalAmount, 2);
        if (tendered < totalAmount)
            throw new InvalidOperationException("Amount paid is not enough. Cash payments must cover the full order total.");
        if (tendered > MaxCashTendered)
            throw new InvalidOperationException("Amount paid is unrealistically large. Please check the amount.");
        return (tendered, tendered - totalAmount);
    }

    private const decimal MaxCashTendered = 10_000_000m;

    /// <summary>
    /// Issue #28: a manual GCash sale needs the transfer's reference and its uploaded receipt, both
    /// tied to this checkout attempt. Checked before anything is written.
    /// </summary>
    private async Task<GcashEvidenceInput> RequireGcashEvidenceAsync(string? clientRequestId, string? reference, string? receiptReference)
    {
        if (clientRequestId == null)
            throw new GcashEvidenceException(StatusCodes.Status400BadRequest, "payment", "The checkout attempt is missing. Close checkout and open it again.");
        if (_gcash == null)
            throw new GcashEvidenceException(StatusCodes.Status503ServiceUnavailable, "receipt", "GCash receipts can't be saved right now. Take the payment in cash or try again later.");
        return await _gcash.RequireAsync(0, reference, receiptReference, clientRequestId);
    }

    private static string? CleanClientRequestId(string? raw)
    {
        var id = string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
        if (id?.Length > 64)
            throw new InvalidOperationException("Client request id must not exceed 64 characters.");
        return id;
    }

    public async Task<OrderResponseDto> CreateOrderAsync(CreateOrderDto dto)
    {
        var now = DateTime.UtcNow;
        dto.PaymentMethod = RequireCashOrGcash(dto.PaymentMethod);
        var currentUser = _httpContextAccessor.HttpContext?.GetCurrentUser();
        if (currentUser != null && !PosRoleAuthorization.IsAdministrator(currentUser))
        {
            if (!dto.LocationId.HasValue || !currentUser.LocationIds.Contains(dto.LocationId.Value))
                throw new InvalidOperationException("You are not authorized to create orders for other locations.");
        }

        // A retried submit (same register request id) returns the sale already made, so a lost
        // response never charges the customer or their Senior/PWD allowance twice.
        var clientRequestId = CleanClientRequestId(dto.ClientRequestId);
        if (clientRequestId != null && await ExistingSaleAsync(clientRequestId, dto.LocationId) is { } repeated)
            return repeated;

        // In-store GCash is paid to the company wallet and checked by the cashier before
        // confirming, like cash, so the sale completes immediately; no Xendit invoice is created.
        var isGcash = string.Equals(dto.PaymentMethod, "GCash", StringComparison.OrdinalIgnoreCase);
        var gcash = isGcash ? await RequireGcashEvidenceAsync(clientRequestId, dto.GcashReference, dto.GcashReceiptReference) : null;

        await EnsureShiftIsOpenAsync(dto.LocationId, now);

        // Validate location exists (if provided)
        if (dto.LocationId.HasValue)
        {
            var locationExists = await _db.Locations.AnyAsync(l => l.LocationId == dto.LocationId.Value);
            if (!locationExists)
                throw new InvalidOperationException($"Location with ID {dto.LocationId.Value} not found. Create a location first.");
        }

        // Validate all variation IDs exist before creating the order
        foreach (var cartItem in dto.Items)
        {
            var variationExists = await _db.ProductVariations.AnyAsync(v => v.VariationId == cartItem.VariationId);
            if (!variationExists)
                throw new InvalidOperationException($"Product variation with ID {cartItem.VariationId} not found.");
        }

        var seniorPwd = dto.ApplyPwdDiscount ? RequireSeniorPwdCustomer(dto) : null;
        var verificationUrl = dto.ApplyPwdDiscount ? SeniorPwdIds.NormalizeVerificationUrl(dto.SeniorPwdVerificationUrl) : null;

        // Generate order number: ORD-YYYYMMDD-####
        var orderNumber = await GenerateOrderNumberAsync(now);

        // Shelf prices for the cart (price snapshot, POS-004). Client-sent prices are ignored.
        var lines = await PriceCartAsync(dto.Items);

        // The order, its items and its payment are saved together; with the Senior/PWD discount the
        // per-ID lock is held until then, so two registers can't both spend the last of an allowance.
        await using var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync() : null;

        SeniorPwdQuoteDto? quote = null;
        SeniorPwdDiscountRule? rule = null;
        if (seniorPwd is { } customer)
        {
            var setting = await _seniorPwd.LoadAsync() ?? throw new SeniorPwdRuleUnavailableException();
            rule = SeniorPwdDiscountService.RuleOf(setting);
            await _seniorPwd.LockAllowanceAsync(customer.IdKey);
            quote = await _seniorPwd.QuoteAsync(rule, SeniorPwdDiscountService.ToDto(setting), customer.IdKey,
                lines, dto.SeniorPwdVariationId, now);
        }

        var totalAmount = quote?.Total ?? lines.Sum(l => l.UnitPrice * l.Quantity);

        // The cashier confirmed a total from the preview; if the rule or allowance moved since, stop
        // before any money changes hands so the new total can be confirmed first.
        if (dto.ExpectedTotal.HasValue && Math.Round(dto.ExpectedTotal.Value, 2) != totalAmount)
        {
            if (quote != null) throw new SeniorPwdQuoteChangedException(quote);
            throw new InvalidOperationException($"The order total changed to ₱{totalAmount:N2}. Review the cart before taking payment.");
        }

        // The server works out the change from its own total, so the Money Audit's change
        // figure always matches what left the drawer. No tender recorded means exact cash.
        var (amountTendered, changeAmount) = isGcash ? ((decimal?)null, (decimal?)null) : CashTender(dto.AmountTendered, totalAmount);
        // The customer let the store keep the change: none is handed back, and the amount stays in
        // the drawer as other income (counted in the shift's expected cash).
        decimal? keptChange = null;
        if (dto.KeepChange && !isGcash && changeAmount > 0)
        {
            keptChange = changeAmount;
            changeAmount = 0m;
        }

        // Create the order
        var order = new Order
        {
            OrderNumber = orderNumber,
            OrderType = dto.OrderType,
            OrderSource = "POS",
            LocationId = dto.LocationId,
            SubmittedBy = await _staff.CurrentStaffIdAsync() ?? dto.SubmittedBy,
            PaymentMethod = dto.PaymentMethod,
            PaymentStatus = "Paid",
            OrderStatus = "Completed",
            TotalAmount = totalAmount,
            AmountTendered = amountTendered,
            ChangeAmount = changeAmount,
            KeptChange = keptChange,
            CreatedAt = now,
            UpdatedAt = now,
            ClientRequestId = clientRequestId,
            ContactPerson = dto.ContactPerson,
            DeliveryAddress = dto.DeliveryAddress,
            InstitutionalStreet = dto.InstitutionalStreet,
            InstitutionalCity = dto.InstitutionalCity,
            InstitutionalProvince = dto.InstitutionalProvince,
            InstitutionalZipCode = dto.InstitutionalZipCode,
            CustomVariationNotes = dto.CustomVariationNotes,
        };
        if (seniorPwd is { } who && quote != null && rule != null)
        {
            order.SeniorPwdId = dto.SeniorPwdId!.Trim();
            order.SeniorPwdName = dto.SeniorPwdName?.Trim();
            order.SeniorPwdStreet = dto.SeniorPwdStreet;
            order.SeniorPwdBarangay = dto.SeniorPwdBarangay;
            order.SeniorPwdCity = dto.SeniorPwdCity;
            order.SeniorPwdProvince = dto.SeniorPwdProvince;
            order.SeniorPwdZipCode = dto.SeniorPwdZipCode;
            order.SeniorPwdVerificationUrl = verificationUrl;
            order.SeniorPwdType = who.Type;
            order.SeniorPwdIdKey = who.IdKey;
            order.SeniorPwdDiscountKind = rule.Kind;
            order.SeniorPwdDiscountHundredths = rule.Hundredths;
            order.SeniorPwdLimitInCentavos = rule.LimitInCentavos;
            order.SeniorPwdLimitPer = rule.Per;
            order.SeniorPwdDiscountAmount = quote.Discount;
            order.SeniorPwdPeriodStart = quote.PeriodStart;
            order.SeniorPwdAllowanceUsed = quote.AllowanceUsedBefore + quote.Discount;
            order.SeniorPwdReductionReason = quote.ReductionReason;
        }

        ProofFileTask? receiptTask = null;
        try
        {
            await InsertOrderWithUniqueNumberAsync(order, now);

            // Order items carry the price snapshot taken above (POS-004). The discounted line keeps its
            // shelf UnitPrice and records the reduction on one unit, so the other units stay full price.
            var discountedLine = quote?.VariationId;
            var orderItems = lines.Select(p =>
            {
                var discount = p.VariationId == discountedLine ? quote!.Discount : (decimal?)null;
                discountedLine = p.VariationId == discountedLine ? null : discountedLine; // one line only
                return new OrderItem
                {
                    OrderId = order.OrderId,
                    VariationId = p.VariationId,
                    Quantity = p.Quantity,
                    UnitPrice = p.UnitPrice,
                    SeniorPwdDiscount = discount,
                    Subtotal = p.UnitPrice * p.Quantity - (discount ?? 0m),
                    CreatedAt = now
                };
            }).ToList();

            await _db.OrderItems.AddRangeAsync(orderItems);
            var payment = new Payment
            {
                OrderId = order.OrderId,
                AmountPaid = order.TotalAmount,
                PaymentChannel = dto.PaymentMethod,
                PaymentStatus = "Success",
                PaidAt = now
            };
            await _db.Payments.AddAsync(payment);
            // The reference, the receipt and the sale are committed together, or not at all.
            if (gcash != null)
                receiptTask = await _gcash!.AddAsync(order, payment, GcashPaymentStages.Full, gcash, now);
            await _db.SaveChangesAsync();
            if (tx != null) await tx.CommitAsync();

            await AuditOrderCreatedAsync(order, downpayment: false);

            // POS-011: Auto deduct stock per item at this location
            if (order.LocationId.HasValue)
            {
                foreach (var item in orderItems)
                {
                    try
                    {
                        await _inventoryService.DeductStockAsync(item.VariationId, order.LocationId.Value, item.Quantity, order.OrderId, "Sale", order.OrderNumber);
                    }
                    catch (InvalidOperationException)
                    {
                        // Stock may not be tracked for this item/location — log and continue
                    }
                }
            }
        }
        catch (DbUpdateException ex) when (clientRequestId != null
            && ex.InnerException is Npgsql.PostgresException { SqlState: "23505", ConstraintName: "IX_Orders_ClientRequestId" })
        {
            // The same request finished on another connection first: hand back that sale.
            if (tx != null) await tx.RollbackAsync();
            _db.ChangeTracker.Clear();
            return await ExistingSaleAsync(clientRequestId, dto.LocationId)
                ?? throw new InvalidOperationException("This sale is already being saved. Check Order Management before trying again.");
        }
        catch (DbUpdateException ex) when (_gcash?.Explain(ex) is { } refusal)
        {
            // Another register claimed the reference or receipt first: nothing from this sale is kept.
            if (tx != null) await tx.RollbackAsync();
            _db.ChangeTracker.Clear();
            if (clientRequestId != null && await ExistingSaleAsync(clientRequestId, dto.LocationId) is { } same)
                return same;
            throw refusal;
        }

        if (receiptTask != null) await _gcash!.FinalizeAsync(receiptTask);

        // Return response with full details (order was just created, so it will always exist)
        return (await BuildOrderResponse(order.OrderId))!;
    }

    /// <summary>Checkout's Senior/PWD preview, priced by the same routine as <see cref="CreateOrderAsync"/>.</summary>
    public async Task<SeniorPwdQuoteDto> QuoteSeniorPwdAsync(SeniorPwdQuoteRequestDto dto)
    {
        var currentUser = _httpContextAccessor.HttpContext?.GetCurrentUser();
        if (currentUser != null && !PosRoleAuthorization.IsAdministrator(currentUser) &&
            (!dto.LocationId.HasValue || !currentUser.LocationIds.Contains(dto.LocationId.Value)))
            throw new InvalidOperationException("You are not authorized to price orders for other locations.");
        if (dto.Items == null || dto.Items.Count == 0)
            throw new InvalidOperationException("Order must have at least one item.");

        var customer = RequireSeniorPwdCustomer(new CreateOrderDto
        {
            SeniorPwdId = dto.SeniorPwdId,
            SeniorPwdType = dto.SeniorPwdType,
            SeniorPwdName = "quote",
        });
        var setting = await _seniorPwd.LoadAsync() ?? throw new SeniorPwdRuleUnavailableException();
        var lines = await PriceCartAsync(dto.Items);
        return await _seniorPwd.QuoteAsync(SeniorPwdDiscountService.RuleOf(setting), SeniorPwdDiscountService.ToDto(setting),
            customer.IdKey, lines, dto.SeniorPwdVariationId, DateTime.UtcNow);
    }

    private sealed record SeniorPwdCustomer(string Type, string IdKey);

    /// <summary>The cashier checks the physical ID; the API needs its type, number and the holder's name.</summary>
    private static SeniorPwdCustomer RequireSeniorPwdCustomer(CreateOrderDto dto)
    {
        var type = SeniorPwdIds.NormalizeType(dto.SeniorPwdType)
            ?? throw new InvalidOperationException("Choose whether the customer's ID is a Senior Citizen ID or a PWD ID.");
        var idNumber = dto.SeniorPwdId?.Trim();
        if (string.IsNullOrEmpty(idNumber))
            throw new InvalidOperationException("Enter the Senior Citizen or PWD ID number.");
        // The storefront's rule for both ID types (ecommerce lib/senior-pwd/id-fields.ts).
        if (idNumber.Length < 4 || idNumber.Length > 30)
            throw new InvalidOperationException("The ID number must be 4 to 30 characters.");
        if (!SeniorPwdIds.IsValidNumber(idNumber))
            throw new InvalidOperationException("Enter the letters, digits and hyphens from the ID number.");
        var key = SeniorPwdIds.Key(idNumber);
        if (string.IsNullOrWhiteSpace(dto.SeniorPwdName))
            throw new InvalidOperationException("Enter the name on the Senior Citizen or PWD ID.");
        return new SeniorPwdCustomer(type, key);
    }

    private async Task<List<SeniorPwdLine>> PriceCartAsync(IEnumerable<CartItemDto> items)
    {
        var lines = new List<SeniorPwdLine>();
        foreach (var cartItem in items)
        {
            if (cartItem.Quantity <= 0)
                throw new InvalidOperationException("Each item needs a quantity of at least 1.");
            var activePrice = await _db.ProductPrices
                .AsNoTracking()
                .Where(pp => pp.VariationId == cartItem.VariationId && pp.IsActive && pp.Price > 0)
                .FirstOrDefaultAsync();

            if (activePrice == null)
                throw new InvalidOperationException(
                    $"No active price found for variation ID {cartItem.VariationId}");

            lines.Add(new SeniorPwdLine(cartItem.VariationId, cartItem.Quantity, activePrice.Price));
        }
        return lines;
    }

    private async Task<OrderResponseDto?> ExistingSaleAsync(string clientRequestId, int? locationId)
    {
        var id = await _db.Orders.AsNoTracking()
            .Where(o => o.ClientRequestId == clientRequestId && o.LocationId == locationId)
            .Select(o => (int?)o.OrderId)
            .FirstOrDefaultAsync();
        return id.HasValue ? await BuildOrderResponse(id.Value) : null;
    }

    // ────────────────────────────────────────────────────
    // POS-006: Order retrieval
    // ────────────────────────────────────────────────────

    public async Task<List<OrderResponseDto>> GetAllOrdersAsync()
    {
        var currentUser = _httpContextAccessor.HttpContext?.GetCurrentUser();
        var query = _db.Orders.AsQueryable();

        if (currentUser != null && !PosRoleAuthorization.IsAdministrator(currentUser))
        {
            var allowedLocations = currentUser.LocationIds;
            query = query.Where(order =>
                order.LocationId.HasValue && allowedLocations.Contains(order.LocationId.Value));
        }

        var orders = await query
            .AsNoTracking()
            .Include(o => o.Location)
            .Include(o => o.OrderItems)
                .ThenInclude(oi => oi.ProductVariation)
                    .ThenInclude(v => v.Product)
            .OrderByDescending(o => o.CreatedAt)
            .ToListAsync();

        return orders.Select(MapToOrderResponse).ToList();
    }

    public async Task<OrderResponseDto?> GetOrderByIdAsync(int orderId)
    {
        var orderDto = await BuildOrderResponse(orderId);
        if (orderDto == null) return null;

        var currentUser = _httpContextAccessor.HttpContext?.GetCurrentUser();
        if (currentUser != null && !PosRoleAuthorization.IsAdministrator(currentUser) &&
            (!orderDto.LocationId.HasValue || !currentUser.LocationIds.Contains(orderDto.LocationId.Value)))
        {
            throw new InvalidOperationException("You are not authorized to view orders from other locations.");
        }

        return orderDto;
    }

    private void EnsureCurrentUserCanAccessOrderLocation(int? locationId)
    {
        var user = _httpContextAccessor.HttpContext?.GetCurrentUser();
        if (user != null && !PosRoleAuthorization.IsAdministrator(user) &&
            (!locationId.HasValue || !user.LocationIds.Contains(locationId.Value)))
        {
            throw new InvalidOperationException("You are not authorized to access orders outside your assigned location.");
        }
    }

    // ────────────────────────────────────────────────────
    // Private helpers
    // ────────────────────────────────────────────────────

    // Two sales saved at the same instant (any branch) can pick the same next number; the unique
    // index refuses the second. Only the order row is pending at this point, so on that clash
    // take the next number and save again.
    private async Task InsertOrderWithUniqueNumberAsync(Order order, DateTime now)
    {
        const int attempts = 5;
        await _db.Orders.AddAsync(order);
        // Inside a transaction a failed insert aborts it, so each try gets a savepoint to return to.
        var tx = _db.Database.CurrentTransaction;
        for (var attempt = 1; ; attempt++)
        {
            if (tx != null) await tx.CreateSavepointAsync("order_number");
            try
            {
                await _db.SaveChangesAsync();
                return;
            }
            catch (DbUpdateException ex) when (
                attempt < attempts
                && ex.InnerException is Npgsql.PostgresException { SqlState: "23505", ConstraintName: "IX_Orders_OrderNumber" })
            {
                if (tx != null) await tx.RollbackToSavepointAsync("order_number");
                order.OrderNumber = await GenerateOrderNumberAsync(now);
            }
        }
    }

    private async Task<string> GenerateOrderNumberAsync(DateTime date)
    {
        var datePrefix = date.ToString("yyyyMMdd");
        var prefix = $"ORD-{datePrefix}-";

        var lastOrder = await _db.Orders
            .Where(o => o.OrderNumber.StartsWith(prefix))
            .OrderByDescending(o => o.OrderNumber)
            .FirstOrDefaultAsync();

        int nextSequence = 1;
        if (lastOrder != null)
        {
            var parts = lastOrder.OrderNumber.Split('-');
            if (parts.Length == 3 && int.TryParse(parts[2], out int lastSequence))
            {
                nextSequence = lastSequence + 1;
            }
        }

        var sequence = nextSequence.ToString("D4");
        return $"{prefix}{sequence}";
    }

    // ────────────────────────────────────────────────────
    // POS-007: Walk-in order confirm + optional receipt
    // ────────────────────────────────────────────────────

    public async Task<OrderResponseDto?> ConfirmOrderAsync(int orderId, ConfirmOrderDto dto)
    {
        var order = await _db.Orders
            .Include(o => o.OrderItems)
            .FirstOrDefaultAsync(o => o.OrderId == orderId);
        if (order == null) return null;
        EnsureCurrentUserCanAccessOrderLocation(order.LocationId);

        if (order.OrderStatus == "Completed")
            throw new InvalidOperationException($"Order {order.OrderNumber} is already completed.");

        var oldStatus = order.OrderStatus;
        var now = DateTime.UtcNow;
        order.OrderStatus = "Completed";
        order.PaymentStatus = "Paid";
        order.ApprovedBy = await _staff.CurrentStaffIdAsync() ?? dto.SubmittedBy;
        order.ApprovedAt = now;
        order.UpdatedAt = now;

        _db.Orders.Update(order);

        // Record status history
        var history = new OrderStatusHistory
        {
            OrderId = order.OrderId,
            OldStatus = oldStatus,
            NewStatus = "Completed",
            ChangedBy = await _staff.CurrentStaffIdAsync() ?? dto.SubmittedBy,
            Remarks = "Walk-in order confirmed",
            CreatedAt = now
        };
        await _db.OrderStatusHistories.AddAsync(history);

        // POS-031: Write Payment record on confirm
        var payment = new Payment
        {
            OrderId        = order.OrderId,
            AmountPaid     = order.TotalAmount,
            PaymentChannel = order.PaymentMethod,
            PaymentStatus  = "Success",
            PaidAt         = now
        };
        await _db.Payments.AddAsync(payment);

        await _db.SaveChangesAsync();

        var target = OrderAudit.Target(order.OrderId, order.OrderNumber);
        var branch = OrderAudit.AtBranch(await LocationNameAsync(order.LocationId), order.LocationId);
        await _auditLogService.RecordAsync(new AuditEvent
        {
            Module = PosModules.SalesProcessing,
            Action = AuditActions.Updated,
            Target = target,
            Describe = who => $"{who} confirmed {target.DisplayName}{branch}.",
            OccurredAt = history.CreatedAt,
            OperationId = $"order-history:{history.Id}",
            Metadata = new Dictionary<string, object?>
            {
                ["operation"] = "order_confirmed",
                ["location_id"] = order.LocationId,
                ["previous_status"] = history.OldStatus,
                ["new_status"] = history.NewStatus,
            },
        });

        // POS-011: Auto deduct stock per item at this location
        if (order.LocationId.HasValue)
        {
            foreach (var item in order.OrderItems)
            {
                try
                {
                    await _inventoryService.DeductStockAsync(item.VariationId, order.LocationId.Value, item.Quantity, order.OrderId, "Sale", order.OrderNumber);
                }
                catch (InvalidOperationException)
                {
                    // Stock may not be tracked for this item/location — log and continue
                }
            }
        }

        return await BuildOrderResponse(orderId);
    }

    private async Task EnsureShiftIsOpenAsync(int? locationId, DateTime now)
    {
        if (!locationId.HasValue)
            return;

        var businessDate = DateOnly.FromDateTime(now.AddHours(8));
        var shiftIsClosed = await _db.StartingCashEntries
            .AsNoTracking()
            .AnyAsync(entry =>
                entry.LocationId == locationId.Value
                && entry.BusinessDate == businessDate
                && entry.EndShiftAt.HasValue);

        if (shiftIsClosed)
            throw new InvalidOperationException("This shift has ended. Sales cannot be processed until the next business day.");
    }

    // ────────────────────────────────────────────────────
    // POS-008: Institutional order creation
    // ────────────────────────────────────────────────────

    public async Task<OrderResponseDto> CreateInstitutionalOrderAsync(CreateInstitutionalOrderDto dto)
    {
        var now = DateTime.UtcNow;
        dto.PaymentMethod = RequireCashOrGcash(dto.PaymentMethod);
        var currentUser = _httpContextAccessor.HttpContext?.GetCurrentUser();
        if (currentUser?.SubRole == "Cashier")
        {
            if (dto.LocationId.HasValue && dto.LocationId.Value != currentUser.LocationId)
                throw new InvalidOperationException("You are not authorized to create orders for other locations.");
            dto.LocationId = currentUser.LocationId;
        }

        var clientRequestId = CleanClientRequestId(dto.ClientRequestId);
        if (clientRequestId != null && await ExistingSaleAsync(clientRequestId, dto.LocationId) is { } repeated)
            return repeated;

        await EnsureShiftIsOpenAsync(dto.LocationId, now);

        // Validate location if provided
        if (dto.LocationId.HasValue)
        {
            var locationExists = await _db.Locations.AnyAsync(l => l.LocationId == dto.LocationId.Value);
            if (!locationExists)
                throw new InvalidOperationException($"Location with ID {dto.LocationId.Value} not found.");
        }

        if (string.IsNullOrWhiteSpace(dto.CustomVariationNotes))
            throw new InvalidOperationException("Notes / customization is required for institutional orders.");

        // Validate all variation IDs and calculate the total product weight. Variation
        // names are the source of truth for package sizes (for example, SKU|Pouch|500g
        // or SKU|Jar|301 ML).
        var variationIds = dto.Items.Select(item => item.VariationId).Distinct().ToList();
        var variations = await _db.ProductVariations
            .Where(variation => variationIds.Contains(variation.VariationId))
            .ToDictionaryAsync(variation => variation.VariationId);

        decimal totalWeightKg = 0m;
        foreach (var cartItem in dto.Items)
        {
            if (!variations.TryGetValue(cartItem.VariationId, out var variation))
                throw new InvalidOperationException($"Product variation with ID {cartItem.VariationId} not found.");

            var packageWeightKg = ParseVariationWeightKg(variation.VariationName);
            if (!packageWeightKg.HasValue)
                throw new InvalidOperationException($"The weight for variation '{variation.VariationName}' could not be determined. Institutional orders require a weight-based variation.");

            totalWeightKg += packageWeightKg.Value * cartItem.Quantity;
        }

        if (totalWeightKg < MinimumInstitutionalWeightKg)
            throw new InvalidOperationException($"Institutional orders must contain at least {MinimumInstitutionalWeightKg:0} kg of products. This order contains {totalWeightKg:0.###} kg.");

        var isCash = string.Equals(dto.PaymentMethod, "Cash", StringComparison.OrdinalIgnoreCase);
        var isGcash = string.Equals(dto.PaymentMethod, "GCash", StringComparison.OrdinalIgnoreCase);

        if (dto.IsPartialPayment && !isGcash)
            throw new InvalidOperationException("Partial payment is only available for GCash.");

        // Issue #28: the full payment or the downpayment needs its own reference and receipt.
        var gcash = isGcash ? await RequireGcashEvidenceAsync(clientRequestId, dto.GcashReference, dto.GcashReceiptReference) : null;

        // Price the cart before creating the order so a failed payment check leaves no orphan order.
        decimal totalAmount = 0;
        var pricedItems = new List<(CartItemDto Item, decimal UnitPrice, decimal Subtotal)>();
        foreach (var cartItem in dto.Items)
        {
            var activePrice = await _db.ProductPrices
                .Where(pp => pp.VariationId == cartItem.VariationId && pp.IsActive && pp.Price > 0)
                .FirstOrDefaultAsync();

            if (activePrice == null)
                throw new InvalidOperationException($"No active price found for variation ID {cartItem.VariationId}");

            var unitPrice = activePrice.Price;
            var subtotal = unitPrice * cartItem.Quantity;
            totalAmount += subtotal;
            pricedItems.Add((cartItem, unitPrice, subtotal));
        }

        var (amountTendered, changeAmount) = isCash ? CashTender(dto.AmountTendered, totalAmount) : ((decimal?)null, (decimal?)null);

        // Cash and full GCash are settled up front and go straight to Paid (ready for shipment).
        // A GCash downpayment keeps the order in Processing until the balance is confirmed.
        // COD is collected later.
        var isPartial = isGcash && dto.IsPartialPayment;
        var amountPaidNow = isCash || isGcash
            ? (isPartial ? Math.Round(totalAmount * 0.5m, 2, MidpointRounding.AwayFromZero) : totalAmount)
            : 0m;

        var orderNumber = await GenerateOrderNumberAsync(now);

        var order = new Order
        {
            OrderNumber = orderNumber,
            OrderType = "Institutional",
            OrderSource = "POS",
            LocationId = dto.LocationId,
            DeliveryAddress = dto.DeliveryAddress,
            ContactPerson = dto.ContactPerson,
            CustomVariationNotes = dto.CustomVariationNotes,
            SubmittedBy = await _staff.CurrentStaffIdAsync() ?? dto.SubmittedBy,
            PaymentMethod = isGcash ? "GCash" : dto.PaymentMethod,
            PaymentStatus = isPartial ? "Partial" : (isCash || isGcash ? "Paid" : "Pending"),
            OrderStatus = isPartial || !(isCash || isGcash) ? "Processing" : "Paid",
            TotalAmount = totalAmount,
            AmountTendered = amountTendered,
            ChangeAmount = changeAmount,
            ClientRequestId = clientRequestId,
            CreatedAt = now,
            UpdatedAt = now
        };

        // The order, its items, its payment and any GCash evidence are saved together.
        await using var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync() : null;
        ProofFileTask? receiptTask = null;
        try
        {
            await InsertOrderWithUniqueNumberAsync(order, now);

            await _db.OrderItems.AddRangeAsync(pricedItems.Select(p => new OrderItem
            {
                OrderId = order.OrderId,
                VariationId = p.Item.VariationId,
                Quantity = p.Item.Quantity,
                UnitPrice = p.UnitPrice,
                Subtotal = p.Subtotal,
                CreatedAt = now
            }));

            if (amountPaidNow > 0)
            {
                var payment = new Payment
                {
                    OrderId = order.OrderId,
                    PaymentChannel = order.PaymentMethod,
                    AmountPaid = amountPaidNow,
                    PaymentStatus = "Success",
                    PaidAt = now
                };
                await _db.Payments.AddAsync(payment);
                if (gcash != null)
                    receiptTask = await _gcash!.AddAsync(order, payment,
                        isPartial ? GcashPaymentStages.Downpayment : GcashPaymentStages.Full, gcash, now);
            }

            await _db.OrderStatusHistories.AddAsync(new OrderStatusHistory
            {
                OrderId = order.OrderId,
                OldStatus = "New",
                NewStatus = order.OrderStatus,
                ChangedBy = await _staff.CurrentStaffIdAsync() ?? dto.SubmittedBy,
                Remarks = isPartial
                    ? $"50% GCash downpayment of ₱{amountPaidNow:N2} confirmed in wallet. Balance of ₱{totalAmount - amountPaidNow:N2} outstanding."
                    : isGcash
                        ? $"Full GCash payment of ₱{amountPaidNow:N2} confirmed in wallet."
                        : isCash ? $"Paid in full with cash (₱{amountPaidNow:N2})." : null,
                CreatedAt = now
            });

            await _db.SaveChangesAsync();
            if (tx != null) await tx.CommitAsync();
        }
        catch (DbUpdateException ex) when (clientRequestId != null
            && ex.InnerException is Npgsql.PostgresException { SqlState: "23505", ConstraintName: "IX_Orders_ClientRequestId" })
        {
            // The same request finished on another connection first: hand back that sale.
            if (tx != null) await tx.RollbackAsync();
            _db.ChangeTracker.Clear();
            return await ExistingSaleAsync(clientRequestId, dto.LocationId)
                ?? throw new InvalidOperationException("This sale is already being saved. Check Order Management before trying again.");
        }
        catch (DbUpdateException ex) when (_gcash?.Explain(ex) is { } refusal)
        {
            // Another register claimed the reference or receipt first: nothing from this sale is kept.
            if (tx != null) await tx.RollbackAsync();
            _db.ChangeTracker.Clear();
            if (clientRequestId != null && await ExistingSaleAsync(clientRequestId, dto.LocationId) is { } same)
                return same;
            throw refusal;
        }

        if (receiptTask != null) await _gcash!.FinalizeAsync(receiptTask);
        await AuditOrderCreatedAsync(order, downpayment: isPartial);

        // Institutional orders reserve/consume branch stock when placed. Delivery
        // confirmation only records fulfillment and must not restore these units.
        if (order.LocationId.HasValue)
        {
            foreach (var item in pricedItems)
            {
                try
                {
                    await _inventoryService.DeductStockAsync(
                        item.Item.VariationId,
                        order.LocationId.Value,
                        item.Item.Quantity,
                        order.OrderId,
                        "Sale",
                        order.OrderNumber);
                }
                catch (InvalidOperationException ex)
                {
                    System.Console.WriteLine(
                        $"CreateInstitutionalOrderAsync: Stock deduction skipped for VariationId {item.Item.VariationId} at Location {order.LocationId.Value}: {ex.Message}");
                }
            }
        }

        return (await BuildOrderResponse(order.OrderId))!;
    }

    // A sale is created once, so the saved order id is its identity. Captures the actual initial status.
    private async Task AuditOrderCreatedAsync(Order order, bool downpayment)
    {
        var target = OrderAudit.Target(order.OrderId, order.OrderNumber);
        var branch = OrderAudit.AtBranch(await LocationNameAsync(order.LocationId), order.LocationId);
        var kind = order.OrderType == "Institutional" ? "institutional" : "walk-in";
        var paid = downpayment ? " with a GCash downpayment" : string.Empty;
        // Amount only: ID numbers never go into audit events (issue #17).
        var seniorPwd = order.SeniorPwdDiscountAmount is { } off ? $" with a ₱{off:N2} Senior/PWD discount" : string.Empty;
        await _auditLogService.RecordAsync(new AuditEvent
        {
            Module = PosModules.SalesProcessing,
            Action = AuditActions.Created,
            Target = target,
            Describe = who => $"{who} created {kind} {target.DisplayName}{branch}{paid}{seniorPwd} ({order.OrderStatus}).",
            OccurredAt = order.CreatedAt,
            OperationId = $"order-created:{order.OrderId}",
            Metadata = new Dictionary<string, object?>
            {
                ["operation"] = "order_created",
                ["location_id"] = order.LocationId,
                ["order_type"] = order.OrderType,
                ["new_status"] = order.OrderStatus,
                ["payment_status"] = order.PaymentStatus,
                ["downpayment"] = downpayment ? true : null,
                ["discount_amount"] = order.SeniorPwdDiscountAmount,
            },
        });
    }

    private async Task<string?> LocationNameAsync(int? locationId) =>
        locationId.HasValue
            ? await _db.Locations.AsNoTracking()
                .Where(l => l.LocationId == locationId.Value)
                .Select(l => l.LocationName)
                .FirstOrDefaultAsync()
            : null;

    private static decimal? ParseVariationWeightKg(string variationName)
    {
        var match = Regex.Match(
            variationName ?? string.Empty,
            @"(?<value>\d+(?:[.,]\d+)?)\s*(?<unit>kg|g|ml|l)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        if (!match.Success ||
            !decimal.TryParse(
                match.Groups["value"].Value.Replace(',', '.'),
                NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out var value) ||
            value <= 0)
        {
            return null;
        }

        // Volume-sized IMS products (for example SKU|Jar|301 ML) count 1 mL as 1 g,
        // so 1 L counts as 1 kg toward the institutional minimum.
        var unit = match.Groups["unit"].Value.ToLowerInvariant();
        return unit is "kg" or "l"
            ? value
            : value / 1000m;
    }


    // ────────────────────────────────────────────────────
    // EC-008 / EC-019: Ecommerce order submission
    // ────────────────────────────────────────────────────

    public async Task<OrderResponseDto> CreateEcommerceOrderAsync(CreateEcommerceOrderDto dto)
    {
        var now = DateTime.UtcNow;
        if (dto.ApplyPwdDiscount)
            throw new InvalidOperationException("The Senior/PWD discount is given on in-store orders only.");

        foreach (var cartItem in dto.Items)
        {
            var exists = await _db.ProductVariations.AnyAsync(v => v.VariationId == cartItem.VariationId);
            if (!exists)
            {
                // Fallback for mock ecommerce data (IDs 1-8) which may not exist in the real POS DB
                var fallbackVariation = await _db.ProductVariations.FirstOrDefaultAsync();
                if (fallbackVariation == null)
                    throw new InvalidOperationException("No product variations available in the database to fulfill the mock order.");
                
                cartItem.VariationId = fallbackVariation.VariationId;
            }
        }

        var orderNumber = await GenerateOrderNumberAsync(now);

        var order = new Order
        {
            OrderNumber           = orderNumber,
            OrderType             = dto.OrderType,
            OrderSource           = "Ecommerce",
            LocationId            = 999, // Commissary Location ID
            CustomerId            = dto.CustomerId,
            CustomerAuthId        = dto.CustomerAuthId,
            DeliveryAddress       = dto.DeliveryAddress,
            InstitutionalStreet   = dto.InstitutionalStreet,
            InstitutionalCity     = dto.InstitutionalCity,
            InstitutionalProvince = dto.InstitutionalProvince,
            InstitutionalZipCode  = dto.InstitutionalZipCode,
            ContactPerson         = dto.ContactPerson,
            IsPreorder            = dto.IsPreorder,
            CustomVariationNotes  = dto.CustomVariationNotes,
            PaymentMethod         = dto.PaymentMethod,
            PaymentStatus         = "Pending",
            OrderStatus           = dto.IsPreorder ? "Awaiting Stock" : "Pending",
            TotalAmount           = 0,
            CreatedAt             = now,
            UpdatedAt             = now
        };

        await _db.Orders.AddAsync(order);
        await _db.SaveChangesAsync();

        decimal totalAmount = 0;
        var orderItems = new List<OrderItem>();

        foreach (var cartItem in dto.Items)
        {
            var activePrice = await _db.ProductPrices.AsNoTracking()
                .Where(pp => pp.VariationId == cartItem.VariationId && pp.IsActive && pp.Price > 0)
                .FirstOrDefaultAsync();

            if (activePrice == null)
                throw new InvalidOperationException($"No active price found for variation ID {cartItem.VariationId}");

            // Senior/PWD is an in-store benefit (issue #17); the storefront prices its own and
            // the controller refuses the flag here.
            var finalPrice = cartItem.Price ?? activePrice.Price;

            var subtotal = finalPrice * cartItem.Quantity;
            totalAmount += subtotal;

            orderItems.Add(new OrderItem
            {
                OrderId = order.OrderId, VariationId = cartItem.VariationId,
                Quantity = cartItem.Quantity, UnitPrice = finalPrice,
                Subtotal = subtotal, CreatedAt = now
            });
        }

        await _db.OrderItems.AddRangeAsync(orderItems);

        order.TotalAmount           = totalAmount;
        _db.Orders.Update(order);
        await _db.SaveChangesAsync();

        // Only create a Xendit invoice for online payment methods (e.g. GCash, PayMaya).
        // COD orders are paid on arrival — they never go through Xendit.
        var isOnlinePayment = !string.Equals(dto.PaymentMethod, "COD", StringComparison.OrdinalIgnoreCase) &&
                              !string.Equals(dto.PaymentMethod, "Cash on Delivery", StringComparison.OrdinalIgnoreCase);
        if (isOnlinePayment)
        {
            try
            {
                // EC-020: Ecommerce orders redirect back to the ecommerce success page
                var ecommerceBaseUrl = Environment.GetEnvironmentVariable("XENDIT_ECOMMERCE_REDIRECT_URL")
                    ?? "http://localhost:3005/checkout/success";
                var successUrl = $"{ecommerceBaseUrl}?orderId={order.OrderId}&orderNumber={order.OrderNumber}";
                var failureUrl = $"{ecommerceBaseUrl}?orderId={order.OrderId}&orderNumber={order.OrderNumber}&failed=true";

                var paymentUrl = await _xenditService.CreateInvoiceAsync(
                    order.OrderNumber,
                    order.TotalAmount,
                    $"Ecommerce Order {order.OrderNumber}",
                    successUrl,
                    failureUrl);
                var payment = new Payment
                {
                    OrderId = order.OrderId,
                    AmountPaid = order.TotalAmount,
                    PaymentChannel = dto.PaymentMethod,
                    PaymentStatus = "Pending",
                    GatewayReferenceNumber = paymentUrl,
                    PaidAt = now
                };
                await _db.Payments.AddAsync(payment);
                await _db.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                _db.OrderItems.RemoveRange(orderItems);
                _db.Orders.Remove(order);
                await _db.SaveChangesAsync();
                throw new InvalidOperationException($"Failed to create Xendit payment link: {ex.Message}", ex);
            }
        }


        // Deduct stock from the Commissary location (LocationId = 999) for all items in the ecommerce order (only if not a pre-order)
        if (!order.IsPreorder)
        {
            foreach (var item in orderItems)
            {
                try
                {
                    await _inventoryService.DeductStockAsync(item.VariationId, 999, item.Quantity, order.OrderId, "Sale", order.OrderNumber);
                }
                catch (InvalidOperationException ex)
                {
                    // If stock record is not initialized for this location yet, log it and continue
                    System.Console.WriteLine($"CreateEcommerceOrderAsync: Stock deduction skipped for VariationId {item.VariationId} at Location 999: {ex.Message}");
                }
            }
        }

        return (await BuildOrderResponse(order.OrderId))!;
    }

    private async Task<OrderResponseDto?> BuildOrderResponse(int orderId)
    {
        var order = await _db.Orders
            .AsNoTracking()
            .Include(o => o.Location)
            .Include(o => o.OrderItems)
                .ThenInclude(oi => oi.ProductVariation)
                    .ThenInclude(v => v.Product)
            .Include(o => o.Payments)
            .FirstOrDefaultAsync(o => o.OrderId == orderId);

        if (order == null) return null;

        return MapToOrderResponse(order);
    }

    private static OrderResponseDto MapToOrderResponse(Order order)
    {
        return new OrderResponseDto
        {
            OrderId = order.OrderId,
            OrderNumber = order.OrderNumber,
            OrderType = order.OrderType,
            OrderSource = order.OrderSource,
            LocationName = order.Location?.LocationName,
            LocationId = order.LocationId,
            TotalAmount = order.TotalAmount,
            AmountTendered = order.AmountTendered,
            ChangeAmount = order.ChangeAmount,
            KeptChange = order.KeptChange,
            OrderStatus = order.OrderStatus,
            PaymentMethod = order.PaymentMethod,
            PaymentStatus = order.PaymentStatus,
            PaymentUrl = order.Payments.FirstOrDefault(p => p.PaymentStatus == "Pending" && p.PaymentChannel == "GCash")?.GatewayReferenceNumber,
            CreatedAt = order.CreatedAt,
            Items = order.OrderItems.Select(oi => new OrderItemResponseDto
            {
                ItemId        = oi.ItemId,
                VariationId   = oi.VariationId,
                ProductName   = oi.ProductVariation?.Product?.ProductName ?? string.Empty,
                VariationName = oi.ProductVariation?.VariationName ?? string.Empty,
                Quantity      = oi.Quantity,
                UnitPrice     = oi.UnitPrice,
                Subtotal      = oi.Subtotal,
                SeniorPwdDiscount = oi.SeniorPwdDiscount
            }).ToList(),
            SeniorPwdType = order.SeniorPwdType,
            SeniorPwdIdMasked = SeniorPwdIds.Masked(order.SeniorPwdId),
            SeniorPwdDiscount = SeniorPwdDiscountService.Snapshot(order),
            Payments = order.Payments.Select(p => new PaymentResponseDto
            {
                PaymentId              = p.PaymentId,
                OrderId                = p.OrderId,
                AmountPaid             = p.AmountPaid,
                PaymentChannel         = p.PaymentChannel,
                GatewayReferenceNumber = p.GatewayReferenceNumber,
                PaymentStatus          = p.PaymentStatus,
                PaidAt                 = p.PaidAt
            }).ToList()
        };
    }
}
