using System;
using System.Globalization;

namespace MyDmsVn.Server.Infrastructure.Catalog.Caching;

// A2 supports exactly Product empty-search. A setting cannot admit an
// unimplemented family or query mode, even when the global cache is disabled.
public sealed class CatalogLookupCacheOptions
{
    public CatalogLookupCacheOptions(bool enabled, int ttlSeconds = 120, int sizeMiB = 16)
    {
        if (ttlSeconds is < 1 or > 3600 || sizeMiB is < 1 or > 256)
            throw new InvalidOperationException("Invalid Catalog lookup cache limits.");
        Enabled = enabled;
        AbsoluteExpiration = TimeSpan.FromSeconds(ttlSeconds);
        SizeBytes = sizeMiB * 1024L * 1024L;
    }

    public bool Enabled { get; }
    public TimeSpan AbsoluteExpiration { get; }
    public long SizeBytes { get; }
    public string Families => "products";
    public bool SearchEnabled => false;

    public static CatalogLookupCacheOptions Read(Func<string, string?> read)
    {
        var mode = read("MYDMSVN_CATALOG_LOOKUP_CACHE");
        if (mode is not (null or "disabled" or "enabled"))
            throw new InvalidOperationException("Invalid Catalog lookup cache mode.");
        var families = read("MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES");
        if (families != null && !string.Equals(families.Trim(), "products", StringComparison.Ordinal))
            throw new InvalidOperationException("Unsupported Catalog lookup cache family selection.");
        if (read("MYDMSVN_CATALOG_LOOKUP_CACHE_SEARCH") is not (null or "disabled"))
            throw new InvalidOperationException("Unsupported Catalog lookup cache search mode.");
        return new CatalogLookupCacheOptions(mode == "enabled",
            Number("MYDMSVN_CATALOG_LOOKUP_CACHE_TTL_SECONDS", 120),
            Number("MYDMSVN_CATALOG_LOOKUP_CACHE_SIZE_MIB", 16));

        int Number(string name, int fallback)
        {
            var value = read(name);
            if (value == null) return fallback;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                throw new InvalidOperationException("Invalid Catalog lookup cache numeric setting.");
            return parsed;
        }
    }
}
