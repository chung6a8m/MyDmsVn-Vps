using System;
using System.Threading;
using Microsoft.Extensions.Caching.Memory;
using MyDmsVn.Server.Application.Security;

namespace MyDmsVn.Server.HttpHost.Security.Caching;

// A private instance per immutable Host database configuration. Neither the
// framework's shared IMemoryCache nor a different Host can reuse these entries.
internal sealed class PermissionSnapshotMemoryCache : IDisposable
{
    internal readonly record struct Key(Guid Scope, long Generation, int UserId, string PermissionKey);
    private const int MaxEntryBytes = 16 * 1024;
    private readonly Guid _scope = Guid.NewGuid();
    private readonly MemoryCache _cache;
    private readonly TimeSpan _expiration;
    private readonly SemaphoreSlim[] _stripes = new SemaphoreSlim[64];

    internal PermissionSnapshotMemoryCache(PermissionCacheOptions options)
    {
        _cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = options.SizeBytes });
        _expiration = options.AbsoluteExpiration;
        for (var i = 0; i < _stripes.Length; i++)
            _stripes[i] = new SemaphoreSlim(1, 1);
    }

    internal Key CreateKey(long generation, int userId, string permissionKey) =>
        new(_scope, generation, userId, permissionKey);

    // Fixed stripes bound coordination memory even for unbounded distinct keys.
    // Collisions serialize only misses, never warm hits.
    internal SemaphoreSlim Gate(Key key) => _stripes[(int)((uint)key.GetHashCode() % (uint)_stripes.Length)];

    internal bool TryGet(Key key, out PermissionSnapshot snapshot)
    {
        if (_cache.TryGetValue<PermissionSnapshot>(key, out var found) && found != null)
        {
            snapshot = found;
            return true;
        }
        snapshot = null!;
        return false;
    }

    internal string Publish(Key key, PermissionSnapshot snapshot)
    {
        // Conservative accounted weight, not an assertion about process RSS.
        var size = 256L + 2L * key.PermissionKey.Length +
            2L * (snapshot.DatabaseUsername?.Length ?? 0) +
            2L * (snapshot.BoundNormalizedUsername?.Length ?? 0);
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
        // Host disposes its singleton after request scopes have drained.
        foreach (var stripe in _stripes) stripe.Dispose();
    }
}
