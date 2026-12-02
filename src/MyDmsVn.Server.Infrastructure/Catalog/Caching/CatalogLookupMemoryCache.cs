using System;
using System.Threading;
using Microsoft.Extensions.Caching.Memory;

namespace MyDmsVn.Server.Infrastructure.Catalog.Caching;

// Dedicated Host-local cache. Never set a size limit on framework IMemoryCache.
internal sealed class CatalogLookupMemoryCache : IDisposable
{
    internal readonly record struct Key(Guid Scope, CatalogLookupFamily Family, long Generation,
        string? Search, int Limit, int ProjectionVersion);
    internal const int MaxEntryBytes = 64 * 1024;
    internal const int StripeCount = 64;
    private readonly Guid _scope = Guid.NewGuid();
    private readonly MemoryCache _cache;
    private readonly TimeSpan _expiration;
    private readonly SemaphoreSlim[] _stripes = new SemaphoreSlim[StripeCount];

    public CatalogLookupMemoryCache(CatalogLookupCacheOptions options)
    {
        _cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = options.SizeBytes });
        _expiration = options.AbsoluteExpiration;
        for (var i = 0; i < _stripes.Length; i++) _stripes[i] = new SemaphoreSlim(1, 1);
    }

    internal Key CreateKey(CatalogLookupFamily family, long generation, string? search, int limit) =>
        new(_scope, family, generation, search, limit, 1);

    internal SemaphoreSlim Gate(Key key) =>
        _stripes[(int)((uint)key.GetHashCode() % StripeCount)];

    internal bool TryGet(Key key, out CatalogLookupSnapshot snapshot)
    {
        if (_cache.TryGetValue<CatalogLookupSnapshot>(key, out var found) && found != null)
        {
            snapshot = found;
            return true;
        }
        snapshot = null!;
        return false;
    }

    internal static long AccountedSize(Key key, CatalogLookupSnapshot snapshot) =>
        snapshot.SizeBytes + 128L + 2L * (key.Search?.Length ?? 0);

    internal string Publish(Key key, CatalogLookupSnapshot snapshot)
    {
        var size = AccountedSize(key, snapshot);
        if (size > MaxEntryBytes) return "oversize";
        _cache.Set(key, snapshot, new MemoryCacheEntryOptions
        {
            Size = size,
            AbsoluteExpirationRelativeToNow = _expiration
        });
        return TryGet(key, out _) ? "published" : "capacity";
    }

    public void Dispose()
    {
        _cache.Dispose();
        foreach (var gate in _stripes) gate.Dispose();
    }
}
