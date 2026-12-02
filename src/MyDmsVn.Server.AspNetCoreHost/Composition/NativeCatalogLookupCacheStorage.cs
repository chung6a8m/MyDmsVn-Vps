using System;
using Microsoft.Extensions.Caching.Memory;
using MyDmsVn.Server.Infrastructure.Catalog.Caching;

namespace MyDmsVn.Server.HttpHost;

// Host owns the existing ASP.NET Core framework dependency. Infrastructure
// owns the cache protocol and disposes this dedicated storage with its singleton.
internal sealed class NativeCatalogLookupCacheStorage : ICatalogLookupCacheStorage
{
    private readonly MemoryCache _cache;

    internal NativeCatalogLookupCacheStorage(CatalogLookupCacheOptions options)
        => _cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = options.SizeBytes });

    public bool TryGet(CatalogLookupMemoryCache.Key key, out CatalogLookupSnapshot snapshot)
    {
        if (_cache.TryGetValue<CatalogLookupSnapshot>(key, out var found) && found != null)
        {
            snapshot = found;
            return true;
        }
        snapshot = null!;
        return false;
    }

    public void Set(CatalogLookupMemoryCache.Key key, CatalogLookupSnapshot snapshot, long size, TimeSpan expiration)
        => _cache.Set(key, snapshot, new MemoryCacheEntryOptions
        {
            Size = size,
            AbsoluteExpirationRelativeToNow = expiration
        });

    public void Dispose() => _cache.Dispose();
}
