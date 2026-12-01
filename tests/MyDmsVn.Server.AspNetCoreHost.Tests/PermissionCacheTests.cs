using System;
using System.Threading;
using System.Threading.Tasks;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.HttpHost.Security.Caching;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

public sealed class PermissionCacheTests
{
    private sealed class Reader : IPermissionGenerationReader
    {
        internal int Calls;
        internal long Generation;
        internal Exception? Failure;
        public Task<long> ReadCurrentAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Calls);
            if (Failure != null) throw Failure;
            return Task.FromResult(Interlocked.Read(ref Generation));
        }
    }

    private sealed class Raw : IPermissionStore
    {
        internal int Calls;
        internal PermissionSnapshot Snapshot = new(true, false);
        internal Func<int, CancellationToken, Task<PermissionSnapshot>>? OnRead;
        public Task<PermissionSnapshot> GetSnapshotAsync(int userId, string permissionKey, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var call = Interlocked.Increment(ref Calls);
            return OnRead != null ? OnRead(call, token) : Task.FromResult(Snapshot);
        }
    }

    private static Task<PermissionSnapshot> Check(CachedPermissionStore store, CancellationToken token = default,
        int userId = 11, string key = "Catalog.Products.Read") =>
        store.GetSnapshotAsync(userId, key, token);

    [Fact]
    public async Task WarmHitReadsCurrentGenerationAndSkipsRawSnapshot()
    {
        using var cache = new PermissionSnapshotMemoryCache(new(true));
        var reader = new Reader();
        var raw = new Raw();
        var store = new CachedPermissionStore(raw, reader, cache);
        Assert.Same(raw.Snapshot, await Check(store));
        Assert.Equal(2, reader.Calls);
        for (var i = 0; i < 200; i++) Assert.Same(raw.Snapshot, await Check(store));
        Assert.Equal(202, reader.Calls);
        Assert.Equal(1, raw.Calls);
        await Check(store, userId: 12);
        await Check(store, key: "catalog.products.read");
        Assert.Equal(3, raw.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedGenerationInvalidatesAllowAndDeny(bool before)
    {
        using var cache = new PermissionSnapshotMemoryCache(new(true));
        var reader = new Reader();
        var raw = new Raw { Snapshot = new(before, false) };
        var store = new CachedPermissionStore(raw, reader, cache);
        Assert.Equal(before, (await Check(store)).DirectDecision);
        raw.Snapshot = new(!before, false);
        Interlocked.Increment(ref reader.Generation);
        Assert.Equal(!before, (await Check(store)).DirectDecision);
        Assert.Equal(!before, (await Check(store)).DirectDecision);
        Assert.Equal(2, raw.Calls);
    }

    [Fact]
    public async Task OldFillNeverPublishesUnderNewGeneration()
    {
        using var cache = new PermissionSnapshotMemoryCache(new(true));
        var reader = new Reader();
        var raw = new Raw();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        raw.OnRead = async (call, token) =>
        {
            if (call != 1) return new(false, false);
            entered.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            return new(true, false);
        };
        var store = new CachedPermissionStore(raw, reader, cache);
        var fill = Check(store);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Interlocked.Increment(ref reader.Generation);
        release.SetResult();
        Assert.False((await fill.WaitAsync(TimeSpan.FromSeconds(10))).DirectDecision);
        Assert.Equal(2, raw.Calls); // exactly one fresh uncached read
        Assert.False((await Check(store)).DirectDecision);
        Assert.Equal(3, raw.Calls); // mismatch was not published
        Assert.False((await Check(store)).DirectDecision);
        Assert.Equal(3, raw.Calls);
    }

    [Fact]
    public async Task WaiterCrossingCommitReprobesAndBypassesOldGeneration()
    {
        using var cache = new PermissionSnapshotMemoryCache(new(true));
        var reader = new Reader();
        var raw = new Raw();
        var store = new CachedPermissionStore(raw, reader, cache);
        var key = cache.CreateKey(0, 11, "Catalog.Products.Read");
        var gate = cache.Gate(key);
        await gate.WaitAsync();
        Task<PermissionSnapshot> waiting;
        try
        {
            waiting = Check(store);
            Assert.Equal(1, reader.Calls);
            Assert.False(waiting.IsCompleted);
            raw.Snapshot = new(false, false);
            Interlocked.Increment(ref reader.Generation);
            cache.Publish(key, new(true, false));
        }
        finally { gate.Release(); }
        Assert.False((await waiting.WaitAsync(TimeSpan.FromSeconds(10))).DirectDecision);
        Assert.Equal(2, reader.Calls);
        Assert.Equal(1, raw.Calls);
        Assert.False(cache.TryGet(cache.CreateKey(1, 11, "Catalog.Products.Read"), out _));
    }

    [Fact]
    public async Task ProbeFailureNeverReturnsWarmSnapshot()
    {
        using var cache = new PermissionSnapshotMemoryCache(new(true));
        var reader = new Reader();
        var raw = new Raw();
        var store = new CachedPermissionStore(raw, reader, cache);
        await Check(store);
        reader.Failure = new InvalidOperationException("synthetic probe failure");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Check(store));
        Assert.Equal(1, raw.Calls);
        reader.Failure = null;
        reader.Generation = -1;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Check(store));
        Assert.Equal(1, raw.Calls);
    }

    [Fact]
    public async Task CancelledWaiterDoesNotPoisonOtherChecks()
    {
        using var cache = new PermissionSnapshotMemoryCache(new(true));
        var reader = new Reader();
        var raw = new Raw();
        var store = new CachedPermissionStore(raw, reader, cache);
        var gate = cache.Gate(cache.CreateKey(0, 11, "Catalog.Products.Read"));
        await gate.WaitAsync();
        using var cts = new CancellationTokenSource();
        var ownsGate = true;
        try
        {
            var cancelled = Check(store, cts.Token);
            var other = Check(store);
            Assert.False(cancelled.IsCompleted);
            Assert.False(other.IsCompleted);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            Assert.False(other.IsCompleted);
            gate.Release();
            ownsGate = false;
            Assert.True((await other.WaitAsync(TimeSpan.FromSeconds(10))).DirectDecision);
        }
        finally
        {
            if (ownsGate) gate.Release();
        }
        Assert.True((await Check(store)).DirectDecision);
        Assert.Equal(1, raw.Calls);
    }

    [Fact]
    public async Task OversizeOrFullCacheReturnsFreshSqlSnapshot()
    {
        using var cache = new PermissionSnapshotMemoryCache(new(true, sizeMiB: 1));
        var reader = new Reader();
        var raw = new Raw { Snapshot = new(true, false, databaseUsername: new string('x', 9000)) };
        var store = new CachedPermissionStore(raw, reader, cache);
        Assert.Same(raw.Snapshot, await Check(store));
        Assert.Same(raw.Snapshot, await Check(store));
        Assert.Equal(2, raw.Calls);
        raw.Snapshot = new(false, true, databaseUsername: new string('x', 7000));
        for (var i = 100; i < 250; i++)
            Assert.Same(raw.Snapshot, await Check(store, userId: i));
        // A 1 MiB cache cannot retain 150 entries of >=14KB each.
        var retained = 0;
        for (var i = 100; i < 250; i++)
            if (cache.TryGet(cache.CreateKey(0, i, "Catalog.Products.Read"), out _)) retained++;
        Assert.True(retained < 75);
    }

    [Fact]
    public async Task FailedFillIsNotCachedAndDoesNotHoldGate()
    {
        using var cache = new PermissionSnapshotMemoryCache(new(true));
        var reader = new Reader();
        var raw = new Raw
        {
            OnRead = (call, token) => call == 1
                ? Task.FromException<PermissionSnapshot>(new InvalidOperationException("synthetic failure"))
                : Task.FromResult(new PermissionSnapshot(true, false))
        };
        var store = new CachedPermissionStore(raw, reader, cache);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Check(store));
        Assert.True((await Check(store).WaitAsync(TimeSpan.FromSeconds(10))).DirectDecision);
        Assert.True((await Check(store)).DirectDecision);
        Assert.Equal(2, raw.Calls);
    }

    [Fact]
    public async Task ExpiredEntriesAndMissCoordinationAreBounded()
    {
        using var cache = new PermissionSnapshotMemoryCache(new(true, ttlSeconds: 1));
        var reader = new Reader();
        var raw = new Raw();
        var store = new CachedPermissionStore(raw, reader, cache);
        await Check(store);
        var gates = new System.Collections.Generic.HashSet<SemaphoreSlim>();
        for (var i = 0; i < 10000; i++)
            gates.Add(cache.Gate(cache.CreateKey(i, i, "Catalog.Products.Read")));
        Assert.InRange(gates.Count, 1, 64);
        // This delay exercises actual wall-clock expiration, not race ordering.
        await Task.Delay(TimeSpan.FromMilliseconds(1200));
        Assert.False(cache.TryGet(cache.CreateKey(0, 11, "Catalog.Products.Read"), out _));
        await Check(store);
        Assert.Equal(2, raw.Calls);
    }

    [Fact]
    public void HostDatabaseScopesAreSeparate()
    {
        using var first = new PermissionSnapshotMemoryCache(new(true));
        using var second = new PermissionSnapshotMemoryCache(new(true));
        var a = first.CreateKey(1, 11, "Catalog.Products.Read");
        var b = second.CreateKey(1, 11, "Catalog.Products.Read");
        first.Publish(a, new(true, false));
        Assert.NotEqual(a, b);
        Assert.False(second.TryGet(b, out _));
    }

    private sealed class UserAccessor : ICurrentUserAccessor
    {
        public CurrentUser Current { get; set; } = CurrentUser.Authenticated(11, "ROOT", "Root", true);
    }

    [Fact]
    public async Task WarmPolicyMatrixMatchesRawAndRejectsInvalidActorOrRegistryBeforeStore()
    {
        using var cache = new PermissionSnapshotMemoryCache(new(true));
        var reader = new Reader();
        var baselineRaw = new Raw();
        var cacheRaw = new Raw();
        var user = new UserAccessor();
        const string key = "Catalog.Products.Read";
        const string retired = "Catalog.Products.Retired";
        var registry = PermissionRegistry.Create(new[]
        {
            new PermissionDefinition(key, "Catalog", "Read"),
            new PermissionDefinition(retired, "Catalog", "Retired", PermissionLifecycleStatus.Deprecated)
        });
        var superuser = new SuperuserIdentityPolicy("ROOT");
        var baseline = new PermissionAuthorizationService(user, baselineRaw, registry, superuser);
        var cached = new PermissionAuthorizationService(user, new CachedPermissionStore(cacheRaw, reader, cache), registry, superuser);
        var cases = new (PermissionSnapshot Snapshot, bool Allowed)[]
        {
            (new(false, true), false),
            (new(true, false), true),
            (new(null, true), true),
            (new(null, false), false),
            (new(true, true, isAccountActive: false), false),
            (new(false, false, databaseUsername: "ROOT", boundSuperuserUserId: 11, boundNormalizedUsername: "ROOT"), true),
            (new(null, false, databaseUsername: "ROOT", boundSuperuserUserId: 12, boundNormalizedUsername: "ROOT"), false),
            (new(null, false, databaseUsername: "OTHER", boundSuperuserUserId: 11, boundNormalizedUsername: "ROOT"), false),
            (new(null, false, databaseUsername: "ROOT", boundSuperuserUserId: 11, boundNormalizedUsername: "OTHER"), false),
            (new(true, true, isAccountActive: false, databaseUsername: "ROOT", boundSuperuserUserId: 11, boundNormalizedUsername: "ROOT"), false),
            (new(true, false), true)
        };
        var token = TestContext.Current.CancellationToken;
        foreach (var (snapshot, expected) in cases)
        {
            Interlocked.Increment(ref reader.Generation);
            baselineRaw.Snapshot = cacheRaw.Snapshot = snapshot;
            var before = cacheRaw.Calls;
            Assert.Equal(expected, await baseline.IsAllowedAsync(key, token));
            Assert.Equal(expected, await cached.IsAllowedAsync(key, token));
            Assert.Equal(expected, await cached.IsAllowedAsync(key, token));
            Assert.Equal(before + 1, cacheRaw.Calls);
        }

        var probes = reader.Calls;
        var reads = cacheRaw.Calls;
        Assert.False(await cached.IsAllowedAsync(12, key, token));
        Assert.False(await cached.IsAllowedAsync("catalog.products.read", token));
        Assert.False(await cached.IsAllowedAsync(retired, token));
        Assert.False(await cached.IsAllowedAsync("Catalog.Products.Unknown", token));
        user.Current = CurrentUser.Authenticated(11, "ROOT", "Root", false);
        Assert.False(await cached.IsAllowedAsync(key, token));
        user.Current = CurrentUser.Anonymous;
        Assert.False(await cached.IsAllowedAsync(key, token));
        Assert.Equal(probes, reader.Calls);
        Assert.Equal(reads, cacheRaw.Calls);
    }

    [Fact]
    public async Task CancelledLeaderReleasesMissGateWithoutPoisoningWaiter()
    {
        using var cache = new PermissionSnapshotMemoryCache(new(true));
        using var cancellation = new CancellationTokenSource();
        var reader = new Reader();
        var raw = new Raw();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        raw.OnRead = async (call, token) =>
        {
            if (call != 1) return new(true, false);
            entered.SetResult();
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            return new(false, false);
        };
        var store = new CachedPermissionStore(raw, reader, cache);
        var leader = Check(store, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var waiter = Check(store);
        Assert.False(waiter.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leader);
        Assert.True((await waiter.WaitAsync(TimeSpan.FromSeconds(10))).DirectDecision);
        Assert.True((await Check(store)).DirectDecision);
        Assert.Equal(2, raw.Calls);
    }
}
