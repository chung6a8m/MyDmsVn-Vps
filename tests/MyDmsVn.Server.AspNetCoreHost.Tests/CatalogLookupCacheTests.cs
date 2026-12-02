using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Infrastructure.Catalog.Caching;
using MyDmsVn.Server.HttpHost;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

public sealed class CatalogLookupCacheTests
{
    private const CatalogLookupFamily Products = CatalogLookupFamily.Products;
    private static readonly CatalogLookupRequest Request = new(null, 25);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static IReadOnlyList<CatalogLookupDto> Rows(int id = 1) =>
        new[] { new CatalogLookupDto(id, "P" + id, "Product", true) };
    private static TaskCompletionSource<bool> Barrier() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Reader : ICatalogLookupGenerationReader
    {
        internal long Generation = 1;
        internal int Calls;
        internal bool Fail;
        internal List<CancellationToken> Tokens { get; } = new();
        public Task<long> ReadCurrentAsync(CatalogLookupFamily family, CancellationToken token)
        {
            Assert.Equal(Products, family);
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Calls);
            lock (Tokens) Tokens.Add(token);
            if (Fail) throw new InvalidOperationException("probe failed");
            return Task.FromResult(Interlocked.Read(ref Generation));
        }
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly Reader Reader = new();
        internal readonly CatalogLookupMemoryCache Memory;
        internal readonly CatalogLookupQueryCache Cache;
        internal int Loads;

        internal Fixture(bool enabled = true, int ttl = 120, int sizeMiB = 16, TimeSpan? budget = null)
        {
            var options = new CatalogLookupCacheOptions(enabled, ttl, sizeMiB);
            Memory = new(options, new NativeCatalogLookupCacheStorage(options));
            Cache = new(new(options), Reader, Memory, budget ?? CatalogLookupQueryCache.DefaultBudget);
        }

        internal Task<IReadOnlyList<CatalogLookupDto>> Get(CatalogLookupRequest? request = null,
            Func<CancellationToken, Task<IReadOnlyList<CatalogLookupDto>>>? load = null,
            CancellationToken? token = null, CatalogLookupFamily family = Products) =>
            Cache.GetOrLoadAsync(family, request ?? Request, ct =>
            {
                Interlocked.Increment(ref Loads);
                return load == null ? Task.FromResult(Rows()) : load(ct);
            }, token ?? Token);
        public void Dispose() => Memory.Dispose();
    }

    [Fact]
    public async Task WarmLookupProbesGenerationAndSkipsRawQuery()
    {
        using var f = new Fixture();
        var cold = await f.Get();
        Assert.Equal(2, f.Reader.Calls);
        Assert.Equal(1, f.Loads);
        var warm = await f.Get(new("  ", 25));
        Assert.Same(cold, warm);
        Assert.Equal(3, f.Reader.Calls);
        Assert.Equal(1, f.Loads);
        await f.Get(new(null, 200));
        Assert.Equal(5, f.Reader.Calls);
        Assert.Equal(2, f.Loads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedGenerationInvalidatesEmptyAndNonEmptyResults(bool empty)
    {
        using var f = new Fixture();
        var old = await f.Get(load: _ => Task.FromResult(empty ? Array.Empty<CatalogLookupDto>() : Rows()));
        Assert.Equal(empty ? 0 : 1, old.Count);
        Assert.Same(old, await f.Get());
        Interlocked.Increment(ref f.Reader.Generation);
        var fresh = await f.Get(load: _ => Task.FromResult(Rows(2)));
        Assert.Equal(2, Assert.Single(fresh).Id);
        Assert.Equal(5, f.Reader.Calls);
        Assert.Equal(2, f.Loads);
    }

    [Fact]
    public async Task OldFillCannotPublishUnderNewGeneration()
    {
        using var f = new Fixture();
        var started = Barrier();
        var release = Barrier();
        var pending = f.Get(load: async ct =>
        {
            if (f.Loads == 1)
            {
                started.SetResult(true);
                await release.Task.WaitAsync(ct);
                return Rows(1);
            }
            return Rows(2);
        });
        await started.Task.WaitAsync(Token);
        Interlocked.Increment(ref f.Reader.Generation);
        release.SetResult(true);
        Assert.Equal(2, Assert.Single(await pending).Id);
        Assert.False(f.Memory.TryGet(f.Memory.CreateKey(Products, 1, null, 25), out _));
        Assert.False(f.Memory.TryGet(f.Memory.CreateKey(Products, 2, null, 25), out _));
        Assert.Equal(2, f.Reader.Calls);
        Assert.Equal(2, f.Loads);
        Assert.Equal(2, Assert.Single(await f.Get(load: _ => Task.FromResult(Rows(2)))).Id);
        Assert.Equal(3, f.Loads);
    }

    [Fact]
    public async Task WaiterCrossingCommitBypassesOldKey()
    {
        using var f = new Fixture();
        var key = f.Memory.CreateKey(Products, 1, null, 25);
        var gate = f.Memory.Gate(key);
        await gate.WaitAsync(Token);
        Task<IReadOnlyList<CatalogLookupDto>> pending;
        try
        {
            pending = f.Get(load: _ => Task.FromResult(Rows(2)));
            Assert.False(pending.IsCompleted);
            Assert.Equal(1, f.Reader.Calls);
            Interlocked.Increment(ref f.Reader.Generation);
            f.Memory.Publish(key, new CatalogLookupSnapshot(Rows(1)));
        }
        finally { gate.Release(); }
        Assert.Equal(2, Assert.Single(await pending).Id);
        Assert.Equal(2, f.Reader.Calls);
        Assert.Equal(1, f.Loads);
        Assert.False(f.Memory.TryGet(f.Memory.CreateKey(Products, 2, null, 25), out _));
    }

    [Fact]
    public async Task ChangedGenerationDuringFillUsesOneUncachedRead()
    {
        using var f = new Fixture();
        var rows = await f.Get(load: _ =>
        {
            Interlocked.Increment(ref f.Reader.Generation);
            return Task.FromResult(Rows(f.Loads));
        });
        Assert.Equal(2, Assert.Single(rows).Id);
        Assert.Equal(2, f.Reader.Calls);
        Assert.Equal(2, f.Loads);
    }

    [Fact]
    public async Task ConcurrentSameKeyMissesCoalesce()
    {
        using var f = new Fixture();
        var entered = Barrier();
        var release = Barrier();
        var first = f.Get(load: async ct =>
        {
            entered.SetResult(true);
            await release.Task.WaitAsync(ct);
            return Rows();
        });
        await entered.Task.WaitAsync(Token);
        var second = f.Get();
        Assert.False(second.IsCompleted);
        Assert.Equal(2, f.Reader.Calls);
        release.SetResult(true);
        Assert.Same(await first, await second);
        Assert.Equal(4, f.Reader.Calls);
        Assert.Equal(1, f.Loads);
    }

    [Fact]
    public async Task CancelledWaiterDoesNotPoisonOthers()
    {
        using var f = new Fixture();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var gate = f.Memory.Gate(f.Memory.CreateKey(Products, 1, null, 25));
        await gate.WaitAsync(Token);
        try
        {
            var pending = f.Get(token: cancel.Token);
            Assert.False(pending.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(0, f.Loads);
        }
        finally { gate.Release(); }
        Assert.Single(await f.Get());
        Assert.Single(await f.Get());
        Assert.Equal(1, f.Loads);
    }

    [Fact]
    public async Task ProbeFailureNeverReturnsWarmRows()
    {
        using var f = new Fixture();
        await f.Get();
        f.Reader.Fail = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Get());
        Assert.Equal(1, f.Loads);
        f.Reader.Fail = false;
        Assert.Single(await f.Get());
        Assert.Equal(1, f.Loads);
    }

    [Fact]
    public async Task LoaderErrorNeverBecomesEmptyOrPublished()
    {
        using var f = new Fixture();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Get(load: _ => throw new InvalidOperationException("SQL failure")));
        Assert.Equal(1, f.Reader.Calls);
        Assert.False(f.Memory.TryGet(f.Memory.CreateKey(Products, 1, null, 25), out _));
        Assert.Single(await f.Get());
        Assert.Equal(2, f.Loads);
    }

    [Fact]
    public async Task CachedRowsCannotBeMutatedByAnotherCaller()
    {
        using var f = new Fixture();
        var source = Rows().ToArray();
        var first = await f.Get(load: _ => Task.FromResult<IReadOnlyList<CatalogLookupDto>>(source));
        source[0] = new(2, "Changed", "Changed", true);
        Assert.Throws<NotSupportedException>(() => ((IList<CatalogLookupDto>)first)[0] = source[0]);
        Assert.Equal(1, Assert.Single(await f.Get()).Id);
    }

    [Fact]
    public async Task Limit200WithLongValidNamesBypassesInsertionWithoutChangingRows()
    {
        using var f = new Fixture();
        IReadOnlyList<CatalogLookupDto> rows = Enumerable.Range(1, 200)
            .Select(i => new CatalogLookupDto(i, new string('C', 32), new string('N', 256), true)).ToArray();
        var request = new CatalogLookupRequest(null, 200);
        var first = await f.Get(request, _ => Task.FromResult(rows));
        var second = await f.Get(request, _ => Task.FromResult(rows));
        Assert.Equal(rows.Select(r => r.Id), first.Select(r => r.Id));
        Assert.Equal(rows.Select(r => r.Name), second.Select(r => r.Name));
        Assert.Equal(2, f.Loads);
        Assert.Equal(4, f.Reader.Calls);
        Assert.False(f.Memory.TryGet(f.Memory.CreateKey(Products, 1, null, 200), out _));
    }

    [Fact]
    public async Task FullCacheDoesNotChangeSqlResult()
    {
        using var f = new Fixture(sizeMiB: 1);
        var rows = Enumerable.Range(1, 80).Select(i =>
            new CatalogLookupDto(i, new string('C', 32), new string('N', 256), true)).ToArray();
        var snapshot = new CatalogLookupSnapshot(rows);
        var request = new CatalogLookupRequest(null, 80);
        var refused = false;
        for (var i = 1; i <= 100; i++)
        {
            var key = f.Memory.CreateKey(Products, i, null, 80);
            Assert.InRange(CatalogLookupMemoryCache.AccountedSize(key, snapshot), 1, CatalogLookupMemoryCache.MaxEntryBytes);
            if (f.Memory.Publish(key, snapshot) == "capacity")
            {
                refused = true;
                f.Reader.Generation = i;
                var actual = await f.Get(request, _ => Task.FromResult<IReadOnlyList<CatalogLookupDto>>(rows));
                Assert.Equal(rows.Select(r => r.Id), actual.Select(r => r.Id));
                break;
            }
        }
        Assert.True(refused);
        Assert.Equal(1, f.Loads);
    }

    [Fact]
    public async Task ExpiredCacheReturnsSqlResult()
    {
        using var f = new Fixture(ttl: 1);
        var key = f.Memory.CreateKey(Products, 1, null, 25);
        Assert.Single(await f.Get());
        for (var i = 0; i < 50 && f.Memory.TryGet(key, out _); i++)
            await Task.Delay(100, Token);
        Assert.False(f.Memory.TryGet(key, out _));
        Assert.Equal(2, Assert.Single(await f.Get(load: _ => Task.FromResult(Rows(2)))).Id);
        Assert.Equal(2, f.Loads);
    }

    [Fact]
    public void EmptyEntriesAccountMetadataAndFixedStripes()
    {
        using var f = new Fixture();
        var snapshot = new CatalogLookupSnapshot(Array.Empty<CatalogLookupDto>());
        var key = f.Memory.CreateKey(Products, 1, null, 25);
        Assert.True(CatalogLookupMemoryCache.AccountedSize(key, snapshot) > 0);
        Assert.Equal(64, CatalogLookupMemoryCache.StripeCount);
        var distinct = Enumerable.Range(1, 4096)
            .Select(i => f.Memory.Gate(f.Memory.CreateKey(Products, i, null, 25))).Distinct().Count();
        Assert.InRange(distinct, 1, 64);
        using var other = new Fixture();
        Assert.NotEqual(key, other.Memory.CreateKey(Products, 1, null, 25));
    }

    [Fact]
    public async Task AmbientTransactionBypassesCache()
    {
        using var f = new Fixture();
        await f.Get();
        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        Assert.Equal(2, Assert.Single(await f.Get(load: _ => Task.FromResult(Rows(2)))).Id);
        Assert.Equal(2, f.Reader.Calls);
        Assert.Equal(2, f.Loads);
        scope.Complete();
    }

    [Theory]
    [InlineData(true, "a", 25, false)]
    [InlineData(true, null, 0, false)]
    [InlineData(true, null, 201, false)]
    [InlineData(false, null, 25, false)]
    [InlineData(true, null, 25, true)]
    public async Task IneligibleRequestsNeverProbe(bool enabled, string? search, int limit, bool warehouse)
    {
        using var f = new Fixture(enabled);
        await f.Get(new(search, limit), family: warehouse ? CatalogLookupFamily.Warehouses : Products);
        Assert.Equal(0, f.Reader.Calls);
        Assert.Equal(1, f.Loads);
    }

    [Fact]
    public async Task CachePathSharesOneThirtySecondBudget()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), CatalogLookupQueryCache.DefaultBudget);
        using var f = new Fixture(budget: TimeSpan.FromSeconds(1));
        CancellationToken loadToken = default;
        var pending = f.Get(load: async ct =>
        {
            if (f.Loads == 1)
            {
                loadToken = ct;
                Interlocked.Increment(ref f.Reader.Generation);
                return Rows();
            }
            Assert.Equal(loadToken, ct);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Rows();
        });
        await Assert.ThrowsAsync<TimeoutException>(() => pending);
        Assert.Equal(2, f.Loads);
        Assert.Equal(2, f.Reader.Calls);
        Assert.All(f.Reader.Tokens, ct => Assert.Equal(loadToken, ct));
    }

    [Fact]
    public async Task BudgetTimeoutIsNotClientCancellation()
    {
        using var f = new Fixture(budget: TimeSpan.FromMilliseconds(200));
        var gate = f.Memory.Gate(f.Memory.CreateKey(Products, 1, null, 25));
        await gate.WaitAsync(Token);
        try
        {
            await Assert.ThrowsAsync<TimeoutException>(() => f.Get());
            Assert.False(Token.IsCancellationRequested);
            Assert.Equal(0, f.Loads);
        }
        finally { gate.Release(); }
    }

    [Fact]
    public async Task ClientCancellationIsNotBudgetTimeout()
    {
        using var f = new Fixture();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var entered = Barrier();
        var pending = f.Get(load: async ct =>
        {
            entered.SetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Rows();
        }, token: cancel.Token);
        await entered.Task.WaitAsync(Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Single(await f.Get());
    }
}
