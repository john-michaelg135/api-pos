namespace Api.Contracts.Inventory;

/// <summary>
/// Issue #82: one page of the Stock History Log. The branch scope, the search and the page are applied in the
/// database. GET stock-receiving still returns the whole (scoped) list for other callers.
/// </summary>
public class StockReceivingPageQueryDto
{
    public int? LocationId { get; set; }

    /// <summary>
    /// Product, variation, branch, transfer ID or notes. A search that reads as a date ("12/5/2026",
    /// "2026-12-05", "Dec 5, 2026") lists that day's receipts, in Manila time.
    /// </summary>
    public string? Search { get; set; }

    /// <summary>From 1. A page past the end answers with the last page.</summary>
    public int Page { get; set; } = 1;

    /// <summary>1 to <see cref="StockReceivingPageDto.MaxPageSize"/>.</summary>
    public int PageSize { get; set; } = 20;
}

public class StockReceivingPageDto
{
    public const int MaxPageSize = 100;

    /// <summary>Newest first; receipts recorded at the same moment are ordered by ID, highest first.</summary>
    public List<StockReceivingResponseDto> Items { get; set; } = new();

    /// <summary>The page returned, which is the last page when the one asked for no longer exists.</summary>
    public int Page { get; set; }
    public int PageSize { get; set; }

    /// <summary>Receipts matching the scope and search, across all pages.</summary>
    public int Total { get; set; }
}
