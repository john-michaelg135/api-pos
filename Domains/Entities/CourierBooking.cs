using System;
using System.Collections.Generic;

namespace Domains.Entities;

/// <summary>
/// A Lalamove booking linked to an institutional shipment (issue #31). One row per POS order; the
/// order's tracking link (<see cref="Order.ShipmentCourierReference"/>) stays the staff-facing link.
///
/// Courier progress is shown next to the order and never changes the POS order itself: staff still
/// confirm delivery with recipient, time and proof, and a canceled booking only flags the order
/// for review. Rows are kept when LALAMOVE_INTEGRATION is switched off.
/// </summary>
public class CourierBooking
{
    public int Id { get; set; }
    public int OrderId { get; set; }

    /// <summary>"Lalamove". Room for other couriers without a schema change.</summary>
    public string Provider { get; set; } = CourierProviders.Lalamove;

    /// <summary>The provider's current order ID (text: Lalamove IDs exceed 64-bit integers).</summary>
    public string ProviderOrderId { get; set; } = string.Empty;

    /// <summary>Last applied provider status (ASSIGNING_DRIVER, ON_GOING, PICKED_UP, COMPLETED, CANCELED, REJECTED, EXPIRED).</summary>
    public string? Status { get; set; }

    /// <summary>When that status took effect: the provider's time for a webhook, the check time for a lookup.</summary>
    public DateTime? StatusAt { get; set; }

    /// <summary>Provider time of the newest webhook applied; older webhooks can't rewind progress.</summary>
    public DateTime? LastEventAt { get; set; }

    public DateTime? DriverAssignedAt { get; set; }

    /// <summary>Canceled, rejected or expired: staff decide whether to rebook or follow failed delivery.</summary>
    public bool NeedsReview { get; set; }

    public DateTime? LastCheckedAt { get; set; }

    /// <summary>Why the last lookup failed (a short category, never provider text), or null after a good one.</summary>
    public string? LastSyncError { get; set; }

    public DateTime LinkedAt { get; set; }
    public int? LinkedBy { get; set; }
    public string? LinkedByName { get; set; }
    public DateTime UpdatedAt { get; set; }

    /// <summary>Bumped on every change, so two concurrent updates can't both win.</summary>
    public int Version { get; set; }

    public Order? Order { get; set; }
    public ICollection<CourierBookingReference> References { get; set; } = new List<CourierBookingReference>();
    public ICollection<CourierBookingEvent> Events { get; set; } = new List<CourierBookingEvent>();
}

/// <summary>
/// Every provider order ID a booking has had. Unique across POS, so one Lalamove booking can't be
/// attached to two orders, and a replaced ID still resolves to its shipment (late events for it are
/// recorded but don't overwrite current progress).
/// </summary>
public class CourierBookingReference
{
    public int Id { get; set; }
    public int BookingId { get; set; }
    public string ProviderOrderId { get; set; } = string.Empty;
    public DateTime AddedAt { get; set; }
    /// <summary>Set when the provider replaced it or staff relinked the shipment.</summary>
    public DateTime? ReplacedAt { get; set; }

    public CourierBooking? Booking { get; set; }
}

/// <summary>History of a booking: links, lookups and webhook events, applied or not.</summary>
public class CourierBookingEvent
{
    public int Id { get; set; }
    public int BookingId { get; set; }

    /// <summary>Provider event ID for webhooks (unique: a retry is applied once); null for lookups and links.</summary>
    public string? EventId { get; set; }

    /// <summary>webhook | lookup | link</summary>
    public string Source { get; set; } = CourierEventSources.Webhook;

    /// <summary>ORDER_STATUS_CHANGED, DRIVER_ASSIGNED, ORDER_REPLACED, LINKED, RELINKED, LOOKUP…</summary>
    public string EventType { get; set; } = string.Empty;

    public string ProviderOrderId { get; set; } = string.Empty;
    public string? Status { get; set; }
    public DateTime? ProviderTimestamp { get; set; }
    public DateTime ReceivedAt { get; set; }

    /// <summary>False when the event was a stale, out-of-order or replaced-booking update.</summary>
    public bool Applied { get; set; }

    public string? Note { get; set; }

    public CourierBooking? Booking { get; set; }
}

public static class CourierProviders
{
    public const string Lalamove = "Lalamove";
}

public static class CourierEventSources
{
    public const string Webhook = "webhook";
    public const string Lookup = "lookup";
    public const string Link = "link";
}
