namespace MyDmsVn.Server.Infrastructure.Catalog.Caching;

internal sealed class CatalogLookupCacheEligibility(CatalogLookupCacheOptions options)
{
    // Explicit family selection; searched mode and Employee remain NO-GO.
    internal bool IsEligible(CatalogLookupFamily family, string? normalizedSearch, int limit) =>
        options.Enabled && options.Includes(family) &&
        normalizedSearch == null && limit is >= 1 and <= 200;
}
