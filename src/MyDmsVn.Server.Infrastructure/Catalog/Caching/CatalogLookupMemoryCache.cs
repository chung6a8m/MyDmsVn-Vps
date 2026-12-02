using System;
using System.Threading;

namespace MyDmsVn.Server.Infrastructure.Catalog.Caching;

// Dedicated Host-local cache protocol; native Host supplies the framework storage.
internal interface ICatalogLookupCacheStorage : IDisposable
{
    bool TryGet(CatalogLookupMemoryCache.Key key, out CatalogLookupSnapshot snapshot);
    void Set(CatalogLookupMemoryCache.Key key, CatalogLookupSnapshot snapshot, long size, TimeSpan expiration);
}

// Never set a size limit on framework IMemoryCache.
internal sealed class CatalogLookupMemoryCache : IDisposable
{
    internal readonly record struct Key(Guid Scope, CatalogLookupFamily Family, long Generation,
        string? Search, int Limit, int ProjectionVersion);
    internal const int MaxEntryBytes = 64 * 1024;
    internal const int StripeCount = 64;
    private readonly Guid _scope = Guid.NewGuid();
    private readonly ICatalogLookupCacheStorage _cache;
    private readonly TimeSpan _expiration;
    private readonly SemaphoreSlim[] _stripes = new SemaphoreSlim[StripeCount];

    internal CatalogLookupMemoryCache(CatalogLookupCacheOptions options, ICatalogLookupCacheStorage storage)
    {
        _cache = storage;
        _expiration = options.AbsoluteExpiration;
        for (var i = 0; i < _stripes.Length; i++) _stripes[i] = new SemaphoreSlim(1, 1);
    }

    internal Key CreateKey(CatalogLookupFamily family, long generation, string? search, int limit) =>
        new(_scope, family, generation, search, limit, 1);

    internal SemaphoreSlim Gate(Key key) =>
        _stripes[(int)((uint)key.GetHashCode() % StripeCount)];

    internal bool TryGet(Key key, out CatalogLookupSnapshot snapshot)
    {
        return _cache.TryGet(key, out snapshot);
    }

    internal static long AccountedSize(Key key, CatalogLookupSnapshot snapshot) =>
        snapshot.SizeBytes + 128L + 2L * (key.Search?.Length ?? 0);

    internal string Publish(Key key, CatalogLookupSnapshot snapshot)
    {
        var size = AccountedSize(key, snapshot);
        if (size > MaxEntryBytes) return "oversize";
        _cache.Set(key, snapshot, size, _expiration);
        return TryGet(key, out _) ? "published" : "capacity";
    }

    public void Dispose()
    {
        _cache.Dispose();
        foreach (var gate in _stripes) gate.Dispose();
    }
}
