namespace Api.Contracts.ProductCatalog;

/// <summary>
/// What the Pricing screen needs on first load (issue #81): the products and variations the viewer may
/// price, each with its current price, and how many price changes their history holds. Branch staff get
/// only the variations their branches carry; the owner gets the whole catalog, so an item can be priced
/// before its first delivery. The detailed history is a separate read.
/// </summary>
public class PricingCatalogDto
{
    public List<ProductResponseDto> Products { get; set; } = [];

    /// <summary>
    /// Saved prices that replaced an earlier one, across the same variations: the Price History rows
    /// that are not a variation's first price.
    /// </summary>
    public int PriceChanges { get; set; }
}
