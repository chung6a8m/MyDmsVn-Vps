using System;
using System.Globalization;

namespace MyDmsVn.Server.Infrastructure.Catalog.Caching;

// B3 supports only Product and Warehouse empty-search. Configuration can
// narrow that matrix; native composition independently requires exact schema21/22 for Warehouse.
public sealed class CatalogLookupCacheOptions
{
    public CatalogLookupCacheOptions(bool enabled, int ttlSeconds = 120, int sizeMiB = 16, string families = "products")
    {
        if (ttlSeconds is < 1 or > 3600 || sizeMiB is < 1 or > 256)
            throw new InvalidOperationException("Invalid Catalog lookup cache limits.");
        Families = ParseFamilies(families);
        Enabled = enabled;
        AbsoluteExpiration = TimeSpan.FromSeconds(ttlSeconds);
        SizeBytes = sizeMiB * 1024L * 1024L;
    }

    public bool Enabled { get; }
    public TimeSpan AbsoluteExpiration { get; }
    public long SizeBytes { get; }
    public string Families { get; }
    internal bool Includes(CatalogLookupFamily family) => family switch
    {
        CatalogLookupFamily.Products => Families is "products" or "products,warehouses",
        CatalogLookupFamily.Warehouses => Families is "warehouses" or "products,warehouses",
        _ => false
    };
    public bool SearchEnabled => false;

    public static CatalogLookupCacheOptions Read(Func<string, string?> read)
    {
        var mode = read("MYDMSVN_CATALOG_LOOKUP_CACHE");
        if (mode is not (null or "disabled" or "enabled"))
            throw new InvalidOperationException("Invalid Catalog lookup cache mode.");
        var families = read("MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES") ?? "products";
        if (read("MYDMSVN_CATALOG_LOOKUP_CACHE_SEARCH") is not (null or "disabled"))
            throw new InvalidOperationException("Unsupported Catalog lookup cache search mode.");
        return new CatalogLookupCacheOptions(mode == "enabled",
            Number("MYDMSVN_CATALOG_LOOKUP_CACHE_TTL_SECONDS", 120),
            Number("MYDMSVN_CATALOG_LOOKUP_CACHE_SIZE_MIB", 16), families);

        int Number(string name, int fallback)
        {
            var value = read(name);
            if (value == null) return fallback;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                throw new InvalidOperationException("Invalid Catalog lookup cache numeric setting.");
            return parsed;
        }
    }
    private static string ParseFamilies(string value)
    {
        var products = false;
        var warehouses = false;
        foreach (var raw in value.Split(','))
        {
            switch (raw.Trim())
            {
                case "products" when !products: products = true; break;
                case "warehouses" when !warehouses: warehouses = true; break;
                default: throw new InvalidOperationException("Unsupported Catalog lookup cache family selection.");
            }
        }
        return products ? (warehouses ? "products,warehouses" : "products") : "warehouses";
    }
}
