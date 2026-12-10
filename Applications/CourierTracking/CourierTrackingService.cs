using Api.Contracts.OrderManagement;
using Api.Middlewares;
using Applications.Interfaces;
using Applications.StaffAlerts;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Applications.CourierTracking;

/// <summary>Refused with a status other than 400: 409 (already linked elsewhere) or 503 (tracking unavailable).</summary>
public sealed class CourierTrackingException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// Lalamove courier progress for institutional shipments (issue #31).
///
/// Rules:
/// • Courier progress is information beside the order. Nothing here changes the POS order's status,
///   payment or stock: staff still confirm delivery (recipient, time, proof, paid balance), and a
///   canceled, rejected or expired booking only flags the shipment for review.
/// • With LALAMOVE_INTEGRATION off nothing calls Lalamove and webhooks change nothing; saved bookings,
///   links and history stay and are still shown.
/// • A webhook is applied once (unique event ID). One older than the newest applied webhook can't
///   rewind progress, and a final status (delivered, canceled, rejected, expired) is not overwritten.
///   Events for a replaced booking ID are recorded, not applied. Unknown bookings change nothing.
/// • A lookup (when linking, on refresh, by the reconciler) only moves progress forward; rewinds
///   (a driver dropping the job) come from webhooks, which carry the provider's time.
/// </summary>
public sealed class CourierTrackingService
{
    private const int HistoryShown = 20;
    private const int ReconcileBatch = 10;
    private static readonly TimeSpan ReconcileAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RefreshCooldown = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ReconcileGap = TimeSpan.FromMilliseconds(500);

    private readonly PosDbContext _db;
    private readonly ILalamoveClient _client;
    private readonly LalamoveOptions _options;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IPosStaffIdentity _staff;
    private readonly ILogger<CourierTrackingService> _logger;
    private readonly TimeProvider _clock;

    public CourierTrackingService(PosDbContext db, ILalamoveClient client, LalamoveOptions options, IHttpContextAccessor httpContextAccessor,
        IPosStaffIdentity staff, ILogger<CourierTrackingService> logger, TimeProvider? clock = null)
    {
        _db = db;
        _client = client;
        _options = options;
        _httpContextAccessor = httpContextAccessor;
        _staff = staff;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    // ────────────────────────────────────────────────────
    // Capability
    // ────────────────────────────────────────────────────

    public CourierCapabilityDto Capability() => new()
    {
        Mode = _options.Mode,
        Provider = CourierProviders.Lalamove,
        Message = _options.Mode switch
        {
            CourierTrackingModes.Manual => null,
            CourierTrackingModes.Unavailable => "Courier tracking is on but not set up yet. Use the tracking link and confirm delivery as usual.",
            _ => null,
        },
    };

    // ────────────────────────────────────────────────────
    // Linking a staff-made booking
    // ────────────────────────────────────────────────────

    public async Task<CourierBookingPreviewDto?> PreviewAsync(int orderId, string? rawBookingId, CancellationToken cancellationToken = default)
    {
        var order = await LinkableOrderAsync(orderId, cancellationToken);
        if (order is null) return null;
        var bookingId = RequireBookingId(rawBookingId);
        var current = await _db.CourierBookings.AsNoTracking().FirstOrDefaultAsync(b => b.OrderId == orderId, cancellationToken);
        await EnsureNotLinkedElsewhereAsync(bookingId, orderId, cancellationToken);

        var found = await LookupForLinkAsync(bookingId, cancellationToken);
        return new CourierBookingPreviewDto
        {
            BookingId = found.OrderId,
            Status = found.Status,
            ShareLink = found.ShareLink,
            DriverAssigned = found.DriverAssigned,
            Stops = found.Stops.Select(s => new CourierStopDto { Name = s.Name, Address = s.Address }).ToList(),
            AlreadyLinkedToThisOrder = current?.ProviderOrderId == bookingId,
            ReplacesBookingId = current is not null && current.ProviderOrderId != bookingId ? current.ProviderOrderId : null,
        };
    }

    public async Task<OrderCourierTrackingDto?> LinkAsync(int orderId, string? rawBookingId, CancellationToken cancellationToken = default)
    {
        var order = await LinkableOrderAsync(orderId, cancellationToken);
        if (order is null) return null;
        var bookingId = RequireBookingId(rawBookingId);
        await EnsureNotLinkedElsewhereAsync(bookingId, orderId, cancellationToken);

        // Verify against Lalamove again: the preview may be minutes old.
        var found = await LookupForLinkAsync(bookingId, cancellationToken);
        var now = Now;
        var user = _httpContextAccessor.HttpContext?.GetCurrentUser();
        var linkedBy = await _staff.CurrentStaffIdAsync(cancellationToken);
        var linkedByName = user?.DisplayName ?? user?.Username;

        var booking = await _db.CourierBookings.Include(b => b.References)
            .FirstOrDefaultAsync(b => b.OrderId == orderId, cancellationToken);
        if (booking is not null && booking.ProviderOrderId == bookingId)
        {
            // Linking the same booking again just refreshes it.
            ApplyLookup(booking, found, now);
            booking.Version++;
            await SaveLinkAsync(cancellationToken);
            return await TrackingForAsync(orderId, cancellationToken);
        }

        string eventType;
        string? note = null;
        if (booking is null)
        {
            booking = new CourierBooking
            {
                OrderId = orderId,
                Provider = CourierProviders.Lalamove,
                ProviderOrderId = bookingId,
                LinkedAt = now,
                LinkedBy = linkedBy,
                LinkedByName = Trim(linkedByName, 200),
                UpdatedAt = now,
            };
            _db.CourierBookings.Add(booking);
            eventType = "LINKED";
        }
        else
        {
            // Staff rebooked (or fixed a wrong ID): the old ID stays in history and can't move this shipment.
            foreach (var reference in booking.References.Where(r => r.ReplacedAt is null)) reference.ReplacedAt = now;
            note = $"Replaces booking {booking.ProviderOrderId}.";
            booking.ProviderOrderId = bookingId;
            booking.Status = null;
            booking.StatusAt = null;
            booking.LastEventAt = null;
            booking.DriverAssignedAt = null;
            booking.NeedsReview = false;
            booking.LinkedAt = now;
            booking.LinkedBy = linkedBy;
            booking.LinkedByName = Trim(linkedByName, 200);
            booking.Version++;
            eventType = "RELINKED";
        }
        booking.References.Add(new CourierBookingReference { ProviderOrderId = bookingId, AddedAt = now });
        booking.Events.Add(new CourierBookingEvent
        {
            Source = CourierEventSources.Link,
            EventType = eventType,
            ProviderOrderId = bookingId,
            Status = found.Status,
            ReceivedAt = now,
            Applied = true,
            Note = Trim($"{note} Linked by {linkedByName ?? "staff"}.".Trim(), 300),
        });
        // The status at link time, so a pickup that happened before linking is already shown.
        ApplyLookup(booking, found, now, recordEvent: false);

        if (string.IsNullOrWhiteSpace(order.ShipmentCourierReference) && !string.IsNullOrWhiteSpace(found.ShareLink) && found.ShareLink.Length <= 500)
            order.ShipmentCourierReference = found.ShareLink;

        await SaveLinkAsync(cancellationToken);
        _logger.LogInformation("Lalamove booking {BookingId} linked to order {OrderId}.", bookingId, orderId);
        return await TrackingForAsync(orderId, cancellationToken);
    }

    public async Task<OrderCourierTrackingDto?> RefreshAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.OrderId == orderId, cancellationToken);
        if (order is null) return null;
        EnsureLocationAccess(order);
        var booking = await _db.CourierBookings.FirstOrDefaultAsync(b => b.OrderId == orderId, cancellationToken)
            ?? throw new InvalidOperationException($"Order {order.OrderNumber} has no linked Lalamove booking.");
        if (!_options.Enabled)
            throw new CourierTrackingException(503, UnavailableMessage);

        if (booking.LastCheckedAt is { } last && Now - last < RefreshCooldown)
            return await TrackingForAsync(orderId, cancellationToken);

        await LookupAndApplyAsync(booking, cancellationToken);
        return await TrackingForAsync(orderId, cancellationToken);
    }

    /// <summary>
    /// The order's saved courier status, as webhooks and the reconciler last left it. Never calls
    /// Lalamove, so Order Management can poll it while an order is open. Found is false for an unknown
    /// order; Tracking is null when the order has no linked booking.
    /// </summary>
    public async Task<(bool Found, OrderCourierTrackingDto? Tracking)> CurrentAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var order = await _db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.OrderId == orderId, cancellationToken);
        if (order is null) return (false, null);
        EnsureLocationAccess(order);
        return (true, await TrackingForAsync(orderId, cancellationToken));
    }

    private const string UnavailableMessage =
        "Courier tracking is unavailable right now. Keep using the tracking link and confirm delivery as usual.";

    private async Task<Order?> LinkableOrderAsync(int orderId, CancellationToken cancellationToken)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.OrderId == orderId, cancellationToken);
        if (order is null) return null;
        EnsureLocationAccess(order);
        if (!_options.Enabled)
            throw new CourierTrackingException(503, _options.Requested
                ? UnavailableMessage
                : "Courier tracking is off. Use the tracking link and confirm delivery as usual.");
        if (order.OrderType != "Institutional")
            throw new InvalidOperationException($"Order {order.OrderNumber} is not an institutional order. Only institutional shipments can be linked to a Lalamove booking.");
        if (order.OrderStatus != "Shipped")
            throw new InvalidOperationException($"Order {order.OrderNumber} is {order.OrderStatus}. Link a booking after the order is shipped.");
        return order;
    }

    private static string RequireBookingId(string? raw) =>
        CourierBookingIds.Normalize(raw)
        ?? throw new InvalidOperationException("Enter the Lalamove order ID from the booking (numbers only), not the tracking link.");

    private async Task EnsureNotLinkedElsewhereAsync(string bookingId, int orderId, CancellationToken cancellationToken)
    {
        var owner = await _db.CourierBookingReferences.AsNoTracking()
            .Where(r => r.ProviderOrderId == bookingId)
            .Select(r => new { r.Booking!.OrderId, r.Booking.Order!.OrderNumber, r.ReplacedAt })
            .FirstOrDefaultAsync(cancellationToken);
        if (owner is null) return;
        if (owner.OrderId != orderId)
            throw new CourierTrackingException(409, $"Lalamove booking {bookingId} is already linked to Order {owner.OrderNumber}.");
        if (owner.ReplacedAt is not null)
            throw new CourierTrackingException(409, $"Lalamove booking {bookingId} was replaced on this order and can't be linked again.");
    }

    private async Task<LalamoveOrder> LookupForLinkAsync(string bookingId, CancellationToken cancellationToken)
    {
        var lookup = await _client.GetOrderAsync(bookingId, cancellationToken);
        return lookup.Outcome switch
        {
            LalamoveLookupOutcome.Found when lookup.Order!.OrderId == bookingId => lookup.Order,
            LalamoveLookupOutcome.Found or LalamoveLookupOutcome.NotFound =>
                throw new InvalidOperationException($"Lalamove has no booking {bookingId} for the company account. Check the order ID in the booking."),
            LalamoveLookupOutcome.Inaccessible =>
                throw new InvalidOperationException($"Booking {bookingId} can't be read with the company Lalamove account (another account's booking, or older than 60 days). Keep using the tracking link."),
            _ => throw new CourierTrackingException(503, UnavailableMessage),
        };
    }

    private async Task SaveLinkAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RaiseCourierDeliveredAlertsAsync(cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" } clash)
        {
            _db.ChangeTracker.Clear();
            throw clash.ConstraintName switch
            {
                CourierBookingIndexes.Reference => new CourierTrackingException(409, "That Lalamove booking was just linked to another order."),
                CourierBookingIndexes.Order => new CourierTrackingException(409, "Another booking was just linked to this order. Reopen it and try again."),
                _ => ex,
            };
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            throw new CourierTrackingException(409, "The courier status changed while you were linking. Reopen the order and try again.");
        }
    }

    /// <summary>
    /// A booking about to be saved as delivered (COMPLETED) while its institutional order is still
    /// Shipped raises one staff alert, in the same commit: the courier's word doesn't complete the
    /// order, so a manager is told to confirm delivery. A repeat (same order and booking) is skipped.
    /// </summary>
    private async Task RaiseCourierDeliveredAlertsAsync(CancellationToken cancellationToken)
    {
        var delivered = _db.ChangeTracker.Entries<CourierBooking>()
            .Where(e => e.Entity.Status == LalamoveStatuses.Completed && (e.State == EntityState.Added ||
                (e.State == EntityState.Modified && (e.Property(b => b.Status).OriginalValue != LalamoveStatuses.Completed ||
                    e.Property(b => b.ProviderOrderId).IsModified))))
            .Select(e => e.Entity)
            .ToList();
        if (delivered.Count == 0) return;

        var orderIds = delivered.Select(b => b.OrderId).Distinct().ToList();
        var orders = await _db.Orders.AsNoTracking()
            .Where(o => orderIds.Contains(o.OrderId) && o.OrderType == "Institutional" && o.OrderStatus == "Shipped")
            .Select(o => new { o.OrderId, o.OrderNumber, o.LocationId })
            .ToDictionaryAsync(o => o.OrderId, cancellationToken);
        foreach (var booking in delivered)
        {
            if (!orders.TryGetValue(booking.OrderId, out var order)) continue;
            _db.RaiseStaffAlert(new StaffAlertIntent
            {
                Kind = StaffAlertKinds.CourierDelivered,
                OccurrenceKey = StaffAlertIntent.CourierDeliveredKey(order.OrderId, booking.ProviderOrderId),
                LocationId = order.LocationId,
                OrderId = order.OrderId,
                OrderNumber = order.OrderNumber,
            });
        }
    }

    // ────────────────────────────────────────────────────
    // Webhooks
    // ────────────────────────────────────────────────────

    public enum WebhookResult { Applied, NotApplied, Duplicate, UnknownBooking, Ignored, Disabled }

    public async Task<WebhookResult> HandleWebhookAsync(LalamoveWebhookEvent ev, CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled) return WebhookResult.Disabled;
        if (ev.EventType is not (LalamoveWebhook.StatusChanged or LalamoveWebhook.DriverAssigned or LalamoveWebhook.OrderReplaced))
            return WebhookResult.Ignored;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await ApplyWebhookOnceAsync(ev, cancellationToken);
            }
            catch (DbUpdateConcurrencyException) when (attempt < 3)
            {
                // Another event for the same booking committed first; re-read and decide again.
                _db.ChangeTracker.Clear();
            }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505", ConstraintName: CourierBookingIndexes.Event })
            {
                // The same event delivered concurrently: the other delivery applied it.
                _db.ChangeTracker.Clear();
                return WebhookResult.Duplicate;
            }
        }
    }

    private async Task<WebhookResult> ApplyWebhookOnceAsync(LalamoveWebhookEvent ev, CancellationToken cancellationToken)
    {
        if (await _db.CourierBookingEvents.AnyAsync(e => e.EventId == ev.EventId, cancellationToken))
            return WebhookResult.Duplicate;

        // A replacement is filed under the booking it replaces.
        var lookupId = ev.EventType == LalamoveWebhook.OrderReplaced && ev.PreviousOrderId is not null ? ev.PreviousOrderId : ev.ProviderOrderId;
        if (!CourierBookingIds.IsValid(lookupId)) return WebhookResult.UnknownBooking;
        var reference = await _db.CourierBookingReferences
            .Include(r => r.Booking!).ThenInclude(b => b.References)
            .FirstOrDefaultAsync(r => r.ProviderOrderId == lookupId, cancellationToken);
        if (reference?.Booking is null)
        {
            _logger.LogInformation("Lalamove event {EventId} ({EventType}) is for a booking POS doesn't track; ignored.", ev.EventId, ev.EventType);
            return WebhookResult.UnknownBooking;
        }

        var booking = reference.Booking;
        var now = Now;
        var record = new CourierBookingEvent
        {
            EventId = ev.EventId,
            Source = CourierEventSources.Webhook,
            EventType = ev.EventType,
            ProviderOrderId = ev.ProviderOrderId.Length is > 0 and <= 64 ? ev.ProviderOrderId : lookupId,
            Status = ev.Status is { Length: <= 30 } ? ev.Status : null,
            ProviderTimestamp = ev.OccurredAt,
            ReceivedAt = now,
        };

        if (reference.ReplacedAt is not null && ev.EventType != LalamoveWebhook.OrderReplaced)
        {
            record.Note = $"Booking {lookupId} was replaced; current progress kept.";
        }
        else
        {
            switch (ev.EventType)
            {
                case LalamoveWebhook.StatusChanged:
                    ApplyWebhookStatus(booking, ev, record);
                    break;
                case LalamoveWebhook.DriverAssigned:
                    if (booking.DriverAssignedAt is null || booking.DriverAssignedAt < ev.OccurredAt)
                    {
                        booking.DriverAssignedAt = ev.OccurredAt;
                        record.Applied = true;
                    }
                    else record.Note = "Older than the last driver assignment.";
                    break;
                case LalamoveWebhook.OrderReplaced:
                    await ApplyReplacementAsync(booking, reference, ev, record, now, cancellationToken);
                    break;
            }
        }

        booking.Events.Add(record);
        if (record.Applied) booking.UpdatedAt = now;
        // Bumped even when nothing applied: two events that read this booking must not both decide on it.
        booking.Version++;
        await RaiseCourierDeliveredAlertsAsync(cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        return record.Applied ? WebhookResult.Applied : WebhookResult.NotApplied;
    }

    private static void ApplyWebhookStatus(CourierBooking booking, LalamoveWebhookEvent ev, CourierBookingEvent record)
    {
        var status = ev.Status;
        if (status is null || !LalamoveStatuses.Known.Contains(status))
        {
            record.Note = "Unrecognised status.";
            return;
        }
        if (booking.LastEventAt is { } last && (ev.OccurredAt < last ||
            (ev.OccurredAt == last && LalamoveStatuses.Rank(status) <= LalamoveStatuses.Rank(booking.Status))))
        {
            record.Note = "Arrived after a newer update; current progress kept.";
            return;
        }
        if (LalamoveStatuses.IsFinal(booking.Status) && status != booking.Status)
        {
            record.Note = $"The booking already ended as {booking.Status}; not changed.";
            return;
        }

        booking.LastEventAt = ev.OccurredAt;
        record.Applied = true;
        if (status == booking.Status) return;
        booking.Status = status;
        booking.StatusAt = ev.OccurredAt;
        booking.NeedsReview = LalamoveStatuses.NeedsReview(status);
    }

    private async Task ApplyReplacementAsync(CourierBooking booking, CourierBookingReference previous, LalamoveWebhookEvent ev,
        CourierBookingEvent record, DateTime now, CancellationToken cancellationToken)
    {
        var replacement = ev.ProviderOrderId;
        if (!CourierBookingIds.IsValid(replacement) || ev.PreviousOrderId is null)
        {
            record.Note = "Replacement without a usable booking ID.";
            return;
        }
        if (booking.ProviderOrderId != previous.ProviderOrderId || previous.ReplacedAt is not null)
        {
            record.Note = booking.References.Any(r => r.ProviderOrderId == replacement)
                ? "Replacement already recorded."
                : $"Booking {previous.ProviderOrderId} is no longer the current booking; not changed.";
            return;
        }
        var taken = await _db.CourierBookingReferences.AsNoTracking()
            .AnyAsync(r => r.ProviderOrderId == replacement && r.BookingId != booking.Id, cancellationToken);
        if (taken)
        {
            booking.NeedsReview = true;
            record.Note = $"Replacement booking {replacement} is linked to another order; flagged for review.";
            record.Applied = true;
            return;
        }

        previous.ReplacedAt = ev.OccurredAt;
        booking.References.Add(new CourierBookingReference { ProviderOrderId = replacement, AddedAt = now });
        booking.ProviderOrderId = replacement;
        // The new booking starts its own progress; the reconciler looks it up on its next run.
        booking.Status = null;
        booking.StatusAt = ev.OccurredAt;
        booking.LastEventAt = ev.OccurredAt;
        booking.DriverAssignedAt = null;
        booking.NeedsReview = false;
        booking.LastCheckedAt = null;
        record.Note = $"Replaces booking {previous.ProviderOrderId}.";
        record.Applied = true;
    }

    // ────────────────────────────────────────────────────
    // Lookups and reconciliation
    // ────────────────────────────────────────────────────

    /// <summary>Applies a lookup result: forward progress only; a final status stays.</summary>
    private static bool ApplyLookup(CourierBooking booking, LalamoveOrder found, DateTime now, bool recordEvent = true)
    {
        booking.LastCheckedAt = now;
        booking.LastSyncError = null;
        if (found.DriverAssigned && booking.DriverAssignedAt is null) booking.DriverAssignedAt = now;
        if (found.Status == booking.Status || !LalamoveStatuses.Known.Contains(found.Status)) return false;

        var applied = booking.Status is null ||
                      (!LalamoveStatuses.IsFinal(booking.Status) && LalamoveStatuses.Rank(found.Status) > LalamoveStatuses.Rank(booking.Status));
        if (recordEvent)
        {
            booking.Events.Add(new CourierBookingEvent
            {
                Source = CourierEventSources.Lookup,
                EventType = "LOOKUP",
                ProviderOrderId = booking.ProviderOrderId,
                Status = found.Status,
                ReceivedAt = now,
                Applied = applied,
                Note = applied ? null : "Lalamove reports an earlier stage; waiting for its update.",
            });
        }
        if (!applied) return false;
        booking.Status = found.Status;
        booking.StatusAt = now;
        booking.NeedsReview = LalamoveStatuses.NeedsReview(found.Status);
        booking.UpdatedAt = now;
        return true;
    }

    private async Task<LalamoveLookupOutcome> LookupAndApplyAsync(CourierBooking booking, CancellationToken cancellationToken)
    {
        var lookup = await _client.GetOrderAsync(booking.ProviderOrderId, cancellationToken);
        var now = Now;
        if (lookup.Outcome == LalamoveLookupOutcome.Found && lookup.Order!.OrderId == booking.ProviderOrderId)
        {
            ApplyLookup(booking, lookup.Order, now);
        }
        else
        {
            // Keep the last known status and when it was seen; say tracking is unavailable.
            booking.LastCheckedAt = now;
            booking.LastSyncError = lookup.Outcome == LalamoveLookupOutcome.Found ? "mismatch" : lookup.Category ?? lookup.Outcome.ToString();
        }
        booking.Version++;
        try
        {
            await RaiseCourierDeliveredAlertsAsync(cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A webhook updated it meanwhile; that update stands, and the next run looks again.
            _db.ChangeTracker.Clear();
        }
        return lookup.Outcome;
    }

    /// <summary>
    /// One bounded pass over shipped orders whose booking isn't final and wasn't checked recently,
    /// for missed webhooks and after the flag is turned back on. Stops at Lalamove's rate limit or
    /// when it is unreachable. Does nothing while the flag is off.
    /// </summary>
    public async Task<int> ReconcileAsync(CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled) return 0;
        var cutoff = Now - ReconcileAfter;
        var finals = new[] { LalamoveStatuses.Completed, LalamoveStatuses.Canceled, LalamoveStatuses.Rejected, LalamoveStatuses.Expired };
        var due = await _db.CourierBookings
            .Where(b => b.Order!.OrderStatus == "Shipped" &&
                        (b.Status == null || !finals.Contains(b.Status)) &&
                        (b.LastCheckedAt == null || b.LastCheckedAt < cutoff))
            .OrderBy(b => b.LastCheckedAt.HasValue).ThenBy(b => b.LastCheckedAt).ThenBy(b => b.Id)
            .Take(ReconcileBatch)
            .ToListAsync(cancellationToken);

        var checkedCount = 0;
        var failures = 0;
        foreach (var booking in due)
        {
            if (checkedCount > 0) await Task.Delay(ReconcileGap, _clock, cancellationToken);
            var outcome = await LookupAndApplyAsync(booking, cancellationToken);
            checkedCount++;
            if (outcome == LalamoveLookupOutcome.RateLimited) break;
            failures = outcome == LalamoveLookupOutcome.Unavailable ? failures + 1 : 0;
            if (failures >= 2) break;
        }
        return checkedCount;
    }

    // ────────────────────────────────────────────────────
    // Reading
    // ────────────────────────────────────────────────────

    public async Task<OrderCourierTrackingDto?> TrackingForAsync(int orderId, CancellationToken cancellationToken = default) =>
        (await LoadAsync(_db, [orderId], cancellationToken)).GetValueOrDefault(orderId);

    /// <summary>Courier tracking for a page of orders in two queries (bookings with references, then recent events).</summary>
    public static async Task<Dictionary<int, OrderCourierTrackingDto>> LoadAsync(PosDbContext db, IReadOnlyCollection<int> orderIds,
        CancellationToken cancellationToken = default)
    {
        if (orderIds.Count == 0) return new();
        var bookings = await db.CourierBookings.AsNoTracking()
            .Where(b => orderIds.Contains(b.OrderId))
            .Select(b => new
            {
                Booking = b,
                OrderStatus = b.Order!.OrderStatus,
                References = b.References.OrderBy(r => r.AddedAt).Select(r => new { r.ProviderOrderId, r.ReplacedAt }).ToList(),
            })
            .ToListAsync(cancellationToken);
        if (bookings.Count == 0) return new();

        var bookingIds = bookings.Select(b => b.Booking.Id).ToList();
        var events = await db.CourierBookingEvents.AsNoTracking()
            .Where(e => bookingIds.Contains(e.BookingId))
            .OrderByDescending(e => e.ReceivedAt).ThenByDescending(e => e.Id)
            .Select(e => new { e.BookingId, e.ReceivedAt, e.ProviderTimestamp, e.Source, e.EventType, e.ProviderOrderId, e.Status, e.Applied, e.Note })
            .ToListAsync(cancellationToken);
        var eventsByBooking = events.GroupBy(e => e.BookingId).ToDictionary(g => g.Key, g => g.Take(HistoryShown).ToList());

        return bookings.ToDictionary(b => b.Booking.OrderId, b => new OrderCourierTrackingDto
        {
            Provider = b.Booking.Provider,
            BookingId = b.Booking.ProviderOrderId,
            Status = b.Booking.Status,
            StatusAt = Utc(b.Booking.StatusAt),
            DriverAssignedAt = Utc(b.Booking.DriverAssignedAt),
            NeedsReview = b.Booking.NeedsReview,
            AwaitingPosConfirmation = b.Booking.Status == LalamoveStatuses.Completed && b.OrderStatus == "Shipped",
            LastCheckedAt = Utc(b.Booking.LastCheckedAt),
            TrackingUnavailable = b.Booking.LastSyncError is not null,
            LinkedAt = Utc(b.Booking.LinkedAt)!.Value,
            LinkedByName = b.Booking.LinkedByName,
            PreviousBookingIds = b.References.Where(r => r.ReplacedAt != null).Select(r => r.ProviderOrderId).ToList(),
            History = (eventsByBooking.GetValueOrDefault(b.Booking.Id) ?? []).Select(e => new CourierEventDto
            {
                At = Utc(e.ProviderTimestamp ?? e.ReceivedAt)!.Value,
                Source = e.Source,
                EventType = e.EventType,
                BookingId = e.ProviderOrderId,
                Status = e.Status,
                Applied = e.Applied,
                Note = e.Note,
            }).ToList(),
        });
    }

    private static DateTime? Utc(DateTime? value) =>
        value is { } v ? (v.Kind == DateTimeKind.Utc ? v : DateTime.SpecifyKind(v, DateTimeKind.Utc)) : null;

    private void EnsureLocationAccess(Order order)
    {
        var user = _httpContextAccessor.HttpContext?.GetCurrentUser();
        if (user is null || PosRoleAuthorization.IsAdministrator(user)) return;
        if (!order.LocationId.HasValue || !user.LocationIds.Contains(order.LocationId.Value))
            throw new InvalidOperationException("You are not authorized to access orders outside your assigned location.");
    }

    private static string? Trim(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Length <= max ? value : value[..max];
}

/// <summary>Runs <see cref="CourierTrackingService.ReconcileAsync"/> every two minutes while tracking is enabled.</summary>
public sealed class CourierReconciliationBackgroundService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(2);

    private readonly IServiceProvider _services;
    private readonly LalamoveOptions _options;
    private readonly ILogger<CourierReconciliationBackgroundService> _logger;

    public CourierReconciliationBackgroundService(IServiceProvider services, LalamoveOptions options, ILogger<CourierReconciliationBackgroundService> logger)
    {
        _services = services;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Off (or not set up): no background provider calls at all.
        if (!_options.Enabled) return;
        try { await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _services.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<CourierTrackingService>();
                var checkedCount = await service.ReconcileAsync(stoppingToken);
                if (checkedCount > 0) _logger.LogInformation("Courier tracking: checked {Count} Lalamove booking(s).", checkedCount);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Courier tracking reconciliation failed.");
            }

            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
