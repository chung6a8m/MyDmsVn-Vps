using System;
using System.Globalization;

namespace MyDmsVn.Server.Infrastructure.Catalog.Caching;

// Only Product, Warehouse and Customer empty-search are implemented. Native
// composition independently requires exact schema21/22 for Warehouse and schema22 for Customer.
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
        CatalogLookupFamily.Products => Families is "products" or "products,warehouses" or "products,customers" or "products,warehouses,customers",
        CatalogLookupFamily.Warehouses => Families is "warehouses" or "products,warehouses" or "warehouses,customers" or "products,warehouses,customers",
        CatalogLookupFamily.Customers => Families is "customers" or "products,customers" or "warehouses,customers" or "products,warehouses,customers",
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
        var customers = false;
        foreach (var raw in value.Split(','))
        {
            switch (raw.Trim())
            {
                case "products" when !products: products = true; break;
                case "warehouses" when !warehouses: warehouses = true; break;
                case "customers" when !customers: customers = true; break;
                default: throw new InvalidOperationException("Unsupported Catalog lookup cache family selection.");
            }
        }
        var canonical = new System.Collections.Generic.List<string>(3);
        if (products) canonical.Add("products");
        if (warehouses) canonical.Add("warehouses");
        if (customers) canonical.Add("customers");
        return string.Join(",", canonical);
    }
}
