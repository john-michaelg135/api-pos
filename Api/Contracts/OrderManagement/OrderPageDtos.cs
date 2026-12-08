namespace Api.Contracts.OrderManagement;

/// <summary>
/// Issue #80: one page of the Order Management screen. Branch scope, the tab, its status filter,
/// the channel and the search are applied in the database before the page is cut, so every tab can
/// reach orders past page one. GET orders still returns the whole list for other callers.
/// </summary>
public class OrderPageQueryDto
{
    /// <summary>active (default), paid, completed, refunds, voids or cancelled.</summary>
    public string? Tab { get; set; }

    /// <summary>
    /// The tab's status filter. Active: processing, shipped. Refunds: requested, refunded, rejected.
    /// Voids: requested, voided, rejected. Empty or "all" lists the whole tab.
    /// </summary>
    public string? Status { get; set; }

    /// <summary>walk-in or institutional. Empty or "all" lists every channel.</summary>
    public string? Channel { get; set; }

    /// <summary>Order number, order ID, or customer (Senior/PWD name or contact person).</summary>
    public string? Search { get; set; }

    public int? LocationId { get; set; }

    /// <summary>From 1. A page past the end answers with the last page.</summary>
    public int Page { get; set; } = 1;

    /// <summary>1 to <see cref="OrderPageResponseDto.MaxPageSize"/>.</summary>
    public int PageSize { get; set; } = 20;
}

public class OrderPageResponseDto
{
    public const int MaxPageSize = 100;

    /// <summary>Newest first; orders created at the same moment are ordered by ID, highest first.</summary>
    public List<OrderManagementResponseDto> Items { get; set; } = new();

    /// <summary>The page returned, which is the last page when the one asked for no longer exists.</summary>
    public int Page { get; set; }
    public int PageSize { get; set; }

    /// <summary>Orders in the selected tab and status filter, across all pages.</summary>
    public int Total { get; set; }

    /// <summary>Badge counts for the whole scope (branch, channel and search), not just this page.</summary>
    public OrderTabCountsDto Counts { get; set; } = new();
}

public class OrderTabCountsDto
{
    public int Active { get; set; }
    public int Processing { get; set; }
    public int Shipped { get; set; }
    public int Paid { get; set; }
    public int Completed { get; set; }
    public int Refunds { get; set; }
    public int RefundRequested { get; set; }
    public int Refunded { get; set; }
    public int RefundRejected { get; set; }
    public int Voids { get; set; }
    public int VoidRequested { get; set; }
    public int Voided { get; set; }
    public int VoidRejected { get; set; }
    public int Cancelled { get; set; }
}
