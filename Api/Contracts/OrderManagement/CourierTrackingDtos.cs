namespace Api.Contracts.OrderManagement;

/// <summary>
/// Whether courier tracking is on for this deployment (issue #31). Credentials stay on the server.
/// manual: LALAMOVE_INTEGRATION is off; staff use the tracking link. unavailable: it is on but setup
/// is incomplete, so staff keep the manual controls. enabled: bookings can be linked and tracked.
/// </summary>
public class CourierCapabilityDto
{
    public string Mode { get; set; } = "manual";
    public string Provider { get; set; } = "Lalamove";
    public string? Message { get; set; }
}

public class LinkCourierBookingDto
{
    /// <summary>The Lalamove order ID from the booking (not the share link).</summary>
    public string BookingId { get; set; } = string.Empty;
}

/// <summary>What Lalamove returns for a booking, shown to staff to confirm before linking.</summary>
public class CourierBookingPreviewDto
{
    public string BookingId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? ShareLink { get; set; }
    public bool DriverAssigned { get; set; }
    public List<CourierStopDto> Stops { get; set; } = new();
    public bool AlreadyLinkedToThisOrder { get; set; }
    /// <summary>The booking this would replace on the order, if any.</summary>
    public string? ReplacesBookingId { get; set; }
}

public class CourierStopDto
{
    public string? Name { get; set; }
    public string? Address { get; set; }
}

/// <summary>Courier progress for a linked booking, attached to the order.</summary>
public class OrderCourierTrackingDto
{
    public string Provider { get; set; } = "Lalamove";
    public string BookingId { get; set; } = string.Empty;
    /// <summary>ASSIGNING_DRIVER, ON_GOING, PICKED_UP, COMPLETED, CANCELED, REJECTED, EXPIRED, or null before the first status.</summary>
    public string? Status { get; set; }
    public DateTime? StatusAt { get; set; }
    public DateTime? DriverAssignedAt { get; set; }
    /// <summary>Canceled, rejected or expired: staff decide whether to rebook or follow failed delivery.</summary>
    public bool NeedsReview { get; set; }
    /// <summary>The courier reports delivery and the order is still Shipped: staff confirm it in POS.</summary>
    public bool AwaitingPosConfirmation { get; set; }
    public DateTime? LastCheckedAt { get; set; }
    /// <summary>The last lookup failed; the status shown is the last one known.</summary>
    public bool TrackingUnavailable { get; set; }
    public DateTime LinkedAt { get; set; }
    public string? LinkedByName { get; set; }
    public List<string> PreviousBookingIds { get; set; } = new();
    public List<CourierEventDto> History { get; set; } = new();
}

public class CourierEventDto
{
    public DateTime At { get; set; }
    public string Source { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string BookingId { get; set; } = string.Empty;
    public string? Status { get; set; }
    public bool Applied { get; set; }
    public string? Note { get; set; }
}
