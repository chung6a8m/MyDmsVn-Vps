namespace MyDmsVn.Server.Infrastructure.Catalog.Caching;

internal sealed class CatalogLookupCacheEligibility(CatalogLookupCacheOptions options)
{
    // Explicit per-family and query-mode implementation matrix. A3 will
    // qualify this candidate on real SQL; A2 adds no searched lookup support.
    internal bool IsEligible(CatalogLookupFamily family, string? normalizedSearch, int limit) =>
        options.Enabled && family == CatalogLookupFamily.Products &&
        normalizedSearch == null && limit is >= 1 and <= 200;
}
