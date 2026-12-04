using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Catalog;
using MyDmsVn.Server.HttpHost;
using MyDmsVn.Server.Infrastructure;
using MyDmsVn.Server.Infrastructure.Catalog.Caching;
using Xunit;
using Admission = MyDmsVn.Server.AspNetCoreHost.Tests.CatalogLookupCacheGenerationSqlTests;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

// Real primary SQL reader, raw Customer LINQ service, production cache protocol
// and native storage. Test barriers are outside production code. The existing
// isolated SQL fixture owns the database; no customer SQL target is accepted.
[Collection("MasterWriteSql")]
public sealed class CatalogLookupCacheC3SqlTests
{
    private const CatalogLookupFamily Family = CatalogLookupFamily.Customers;
    private static readonly CatalogLookupRequest Request = new(null, 25);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static TaskCompletionSource<bool> Barrier() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class CountedReader(string connection) : ICatalogLookupGenerationReader
    {
        private readonly SqlCatalogLookupGenerationReader _inner = new(connection);
        internal int Calls;
        public Task<long> ReadCurrentAsync(CatalogLookupFamily family, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return _inner.ReadCurrentAsync(family, token);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal readonly string Runtime = Admission.Connection("MYDMSVN_CACHE02C2_UPGRADE_RUNTIME_SQL", "MyDmsVnVps07bCiCache02C2Upgrade", "cache02c2_runtime");
        internal readonly SqlConnection Db = new(Admission.Connection("MYDMSVN_CACHE02C2_UPGRADE_SQL", "MyDmsVnVps07bCiCache02C2Upgrade", "sa"));
        internal readonly CountedReader Reader;
        internal readonly ServiceProvider Services;
        internal readonly CatalogLookupCacheOptions Options = new(true, families: "customers");
        internal CatalogLookupMemoryCache Memory;
        internal CatalogLookupQueryCache Cache;
        internal int Loads;
        internal Fixture()
        {
            var services = new ServiceCollection();
            services.AddSqlPersistence(Runtime, catalogRowVersion: true);
            Services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            Reader = new(Runtime);
            Memory = new(Options, new NativeCatalogLookupCacheStorage(Options));
            Cache = new(new(Options), Reader, Memory);
        }
        internal static async Task<Fixture> Open()
        {
            var f = new Fixture();
            try
            {
                await f.Db.OpenAsync(Token);
                Assert.Equal(22, await Admission.Scalar<int>(f.Db, "SELECT COUNT(*) FROM dbo.SchemaVersions;", Token));
                Assert.Equal(22, await Admission.Scalar<int>(f.Db, "SELECT COUNT(*) FROM dbo.FluentMigratorVersionInfo;", Token));
                return f;
            }
            catch { await f.DisposeAsync(); throw; }
        }
        internal Task<long> Generation() => Admission.Scalar<long>(Db,
            "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='customers';", Token);
        internal Task<int> Sql(string sql, SqlTransaction? tx = null) => Admission.Execute(Db, sql, Token, tx);
        internal async Task<IReadOnlyList<CatalogLookupDto>> Raw(CatalogLookupRequest request, CancellationToken token)
        {
            using var scope = Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<ICustomerQueryService>().LookupAsync(request, token);
        }
        internal Task<IReadOnlyList<CatalogLookupDto>> Get(CatalogLookupRequest? request = null,
            Func<CancellationToken, Task<IReadOnlyList<CatalogLookupDto>>>? load = null, CancellationToken? token = null)
        {
            var actual = request ?? Request;
            return Cache.GetOrLoadAsync(Family, actual, ct =>
            {
                Interlocked.Increment(ref Loads);
                return load == null ? Raw(actual, ct) : load(ct);
            }, token ?? Token);
        }
        internal async Task<(int Id, string Code, string Name, bool Active)[]> Oracle(int limit, string? search = null)
        {
            // SQL collation and literal Contains semantics; not the production LINQ query.
            using var command = new SqlCommand(@"SELECT TOP (@limit) CustomerId,Code,Name,IsActive
FROM dbo.Customers WHERE IsActive=1 AND (@search IS NULL OR CHARINDEX(@search,Code)>0 OR CHARINDEX(@search,Name)>0)
ORDER BY Code,CustomerId;", Db) { CommandTimeout = 15 };
            command.Parameters.Add("@limit", System.Data.SqlDbType.Int).Value = limit;
            command.Parameters.Add("@search", System.Data.SqlDbType.NVarChar, 256).Value = (object?)search ?? DBNull.Value;
            using var reader = await command.ExecuteReaderAsync(Token);
            var rows = new List<(int,string,string,bool)>();
            while (await reader.ReadAsync(Token)) rows.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3)));
            return rows.ToArray();
        }
        internal async Task Match(IReadOnlyList<CatalogLookupDto> rows, int limit = 25, string? search = null)
            => Assert.Equal(await Oracle(limit, search), rows.Select(x => (x.Id, x.Code, x.Name, x.IsActive)).ToArray());
        internal void Restart()
        {
            Memory.Dispose();
            Memory = new(Options, new NativeCatalogLookupCacheStorage(Options));
            Cache = new(new(Options), Reader, Memory);
        }
        public async ValueTask DisposeAsync()
        {
            Memory.Dispose();
            Services.Dispose();
            await Db.DisposeAsync();
        }
    }

    [Fact]
    public async Task CommittedCustomerChangesAreVisibleToNewLookups()
    {
        await using var f = await Fixture.Open();
        const string code = "A-CACHE02C3-MATRIX";
        var first = await f.Get();
        await f.Match(first);
        Assert.Same(first, await f.Get());
        var before = await f.Generation();
        try
        {
            var mutations = new[]
            {
                "INSERT dbo.Customers(Code,Name) VALUES(N'A-CACHE02C3-MATRIX',N'Created'),(N'A-CACHE02C3-MATRIX2',N'Second');",
                "UPDATE dbo.Customers SET Name=N'Renamed',Address=N'Synthetic address',Phone=N'001',TaxCode=N'TAX' WHERE Code IN(N'A-CACHE02C3-MATRIX',N'A-CACHE02C3-MATRIX2');",
                "UPDATE dbo.Customers SET IsActive=0 WHERE Code=N'A-CACHE02C3-MATRIX';",
                "UPDATE dbo.Customers SET IsActive=1 WHERE Code=N'A-CACHE02C3-MATRIX';",
                "DELETE dbo.Customers WHERE Code IN(N'A-CACHE02C3-MATRIX',N'A-CACHE02C3-MATRIX2');"
            };
            for (var i = 0; i < mutations.Length; i++)
            {
                // Restricted writer for supported insert/update; administrative DELETE
                // uses a separate elevated connection, never broadens runtime grants.
                await using var writer = new SqlConnection(i == 4 ? Admission.Connection("MYDMSVN_CACHE02C2_UPGRADE_SQL", "MyDmsVnVps07bCiCache02C2Upgrade", "sa") : f.Runtime);
                await writer.OpenAsync(Token);
                Assert.True(await Admission.Execute(writer, mutations[i], Token) > 0);
                Assert.Equal(before + i + 1, await f.Generation());
                var fresh = await f.Get();
                await f.Match(fresh);
                Assert.Same(fresh, await f.Get());
                if (i == 0) Assert.Contains(fresh, row => row.Code == code && row.Name == "Created");
                if (i == 1) Assert.Contains(fresh, row => row.Code == code && row.Name == "Renamed");
                if (i == 2 || i == 4) Assert.DoesNotContain(fresh, row => row.Code == code);
                if (i == 3) Assert.Contains(fresh, row => row.Code == code && row.Name == "Renamed");
            }
            Assert.Equal(6, f.Loads);
            Assert.Equal(18, f.Reader.Calls);
        }
        finally { await Admission.Execute(f.Db, "DELETE dbo.Customers WHERE Code IN(N'A-CACHE02C3-MATRIX',N'A-CACHE02C3-MATRIX2');", CancellationToken.None); }
    }

    [Fact]
    public async Task EmptyLookupSeesMatchingCreate()
    {
        await using var f = await Fixture.Open();
        // Remember active IDs in this disposable DB only. Restore exactly
        // those flags in finally; no delete/reset of existing business rows.
        await f.Sql("SELECT CustomerId INTO #c3_active FROM dbo.Customers WHERE IsActive=1; UPDATE dbo.Customers SET IsActive=0 WHERE IsActive=1;");
        try
        {
            var empty = await f.Get();
            Assert.Empty(empty);
            Assert.Same(empty, await f.Get());
            var g = await f.Generation();
            await f.Sql("INSERT dbo.Customers(Code,Name) VALUES(N'A-CACHE02C3-EMPTY',N'New active');");
            Assert.Equal(g + 1, await f.Generation());
            var rows = await f.Get();
            Assert.Equal("A-CACHE02C3-EMPTY", Assert.Single(rows).Code);
            await f.Match(rows);
            Assert.Same(rows, await f.Get());
        }
        finally
        {
            await Admission.Execute(f.Db, @"DELETE dbo.Customers WHERE Code=N'A-CACHE02C3-EMPTY';
UPDATE w SET IsActive=1 FROM dbo.Customers w JOIN #c3_active a ON a.CustomerId=w.CustomerId; DROP TABLE #c3_active;", CancellationToken.None);
        }
    }

    [Fact]
    public async Task LateOldFillCannotRestoreOldLookup()
    {
        await using var f = await Fixture.Open();
        var g = await f.Generation();
        var entered = Barrier();
        var release = Barrier();
        var pending = f.Get(load: async ct =>
        {
            var rows = await f.Raw(Request, ct);
            if (f.Loads == 1)
            {
                entered.SetResult(true);
                await release.Task.WaitAsync(ct);
            }
            return rows;
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(20), Token);
            await f.Sql("INSERT dbo.Customers(Code,Name) VALUES(N'A-CACHE02C3-LATE',N'Committed during fill');");
            Assert.Equal(g + 1, await f.Generation());
            release.SetResult(true);
            var observed = await pending;
            await f.Match(observed);
            Assert.Contains(observed, r => r.Code == "A-CACHE02C3-LATE");
            Assert.Equal(2, f.Reader.Calls);
            Assert.Equal(2, f.Loads);
            Assert.False(f.Memory.TryGet(f.Memory.CreateKey(Family, g, null, 25), out _));
            Assert.False(f.Memory.TryGet(f.Memory.CreateKey(Family, g + 1, null, 25), out _));
            var newRead = await f.Get();
            await f.Match(newRead);
            Assert.Same(newRead, await f.Get());
        }
        finally
        {
            release.TrySetResult(true);
            try { await pending; }
            finally { await Admission.Execute(f.Db, "DELETE dbo.Customers WHERE Code=N'A-CACHE02C3-LATE';", CancellationToken.None); }
        }
    }

    [Fact]
    public async Task WaiterReprobesAfterCommit()
    {
        await using var f = await Fixture.Open();
        var g = await f.Generation();
        var key = f.Memory.CreateKey(Family, g, null, 25);
        var old = await f.Raw(Request, Token);
        var gate = f.Memory.Gate(key);
        var waiting = Barrier();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == "MyDmsVn.CatalogLookupCache" && instrument.Name == "catalog_lookup_cache.operations")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "outcome" && Equals(tag.Value, "gate_waited")) waiting.TrySetResult(true);
        });
        listener.Start();
        await gate.WaitAsync(Token);
        Task<IReadOnlyList<CatalogLookupDto>>? pending = null;
        try
        {
            try
            {
                pending = f.Get();
                await waiting.Task.WaitAsync(TimeSpan.FromSeconds(20), Token);
                Assert.Equal(1, f.Reader.Calls);
                await f.Sql("INSERT dbo.Customers(Code,Name) VALUES(N'A-CACHE02C3-WAITER',N'Committed while waiting');");
                Assert.Equal(g + 1, await f.Generation());
                Assert.Equal("published", f.Memory.Publish(key, new CatalogLookupSnapshot(old)));
            }
            finally { gate.Release(); }
            var rows = await pending!;
            await f.Match(rows);
            Assert.Contains(rows, r => r.Code == "A-CACHE02C3-WAITER");
            Assert.Equal(2, f.Reader.Calls);
            Assert.Equal(1, f.Loads);
            Assert.False(f.Memory.TryGet(f.Memory.CreateKey(Family, g + 1, null, 25), out _));
        }
        finally
        {
            try { if (pending != null) await pending; }
            finally { await Admission.Execute(f.Db, "DELETE dbo.Customers WHERE Code=N'A-CACHE02C3-WAITER';", CancellationToken.None); }
        }
    }

    private static async Task WaitForBlockedProbe(Fixture f, int writerSpid, Task pending)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        while (!pending.IsCompleted)
        {
            using var command = new SqlCommand(@"SELECT COUNT(*) FROM sys.dm_exec_requests r
JOIN sys.dm_exec_sessions s ON s.session_id=r.session_id
WHERE r.blocking_session_id=@writer AND r.database_id=DB_ID() AND s.login_name=N'cache02c2_runtime'
AND r.wait_type LIKE N'LCK_M_%';", f.Db) { CommandTimeout = 5 };
            command.Parameters.AddWithValue("@writer", writerSpid);
            if (Assert.IsType<int>(await command.ExecuteScalarAsync(deadline.Token)) > 0) return;
            await Task.Delay(20, deadline.Token); // poll observed DMV, never infer ordering from elapsed time
        }
        throw new InvalidOperationException("Generation probe completed before the required SQL lock wait was observed.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RollbackLeavesWarmGenerationValidAndBlockedProbeCanCancel(bool cancel)
    {
        await using var f = await Fixture.Open();
        var warm = await f.Get();
        var g = await f.Generation();
        await using var writer = new SqlConnection(f.Runtime);
        await writer.OpenAsync(Token);
        using var transaction = writer.BeginTransaction();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task<IReadOnlyList<CatalogLookupDto>>? pending = null;
        try
        {
            Assert.Equal(1, await Admission.Execute(writer, "UPDATE dbo.Customers SET Name=N'Uncommitted C3' WHERE Code=N'C2-RACE-A';", Token, transaction));
            pending = f.Get(token: cancellation.Token);
            await WaitForBlockedProbe(f, writer.ServerProcessId, pending);
            if (cancel)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            }
        }
        finally { transaction.Rollback(); }
        if (!cancel) Assert.Same(warm, await pending!);
        Assert.Equal(g, await f.Generation());
        Assert.Same(warm, await f.Get());
        await f.Match(warm);
        Assert.Equal(1, f.Loads);
    }

    [Fact]
    public async Task WarmProbeGrantFailureDoesNotReturnCachedRows()
    {
        await using var f = await Fixture.Open();
        var warm = await f.Get();
        try
        {
            await f.Sql("REVOKE SELECT ON OBJECT::dbo.CatalogLookupGeneration FROM MyDmsVnWebRuntimeRole;");
            await Assert.ThrowsAsync<SqlException>(() => f.Get());
            Assert.Equal(1, f.Loads);
        }
        finally { await Admission.Execute(f.Db, "GRANT SELECT ON OBJECT::dbo.CatalogLookupGeneration TO MyDmsVnWebRuntimeRole;", CancellationToken.None); }
        Assert.Same(warm, await f.Get());
    }

    [Fact]
    public async Task DatabaseHistoryChangeRequiresNewLookupScope()
    {
        await using var f = await Fixture.Open();
        var oldGeneration = await f.Generation();
        var old = await f.Get();
        var oldKey = f.Memory.CreateKey(Family, oldGeneration, null, 25);
        // Simulate an offline history replacement using a numeric marker that
        // was previously seen. The old scope is disposed BEFORE the rewind;
        // this is deliberately not a live reset or a backup/restore rehearsal.
        f.Restart();
        try
        {
            await f.Sql("INSERT dbo.Customers(Code,Name) VALUES(N'A-CACHE02C3-HISTORY',N'Restored history');");
            await f.Sql("UPDATE dbo.CatalogLookupGeneration SET Generation=" + oldGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture) + " WHERE Family='customers';");
            Assert.Equal(oldGeneration, await f.Generation());
            var newKey = f.Memory.CreateKey(Family, oldGeneration, null, 25);
            Assert.NotEqual(oldKey, newKey);
            var rows = await f.Get();
            Assert.NotSame(old, rows);
            await f.Match(rows);
            Assert.Contains(rows, r => r.Code == "A-CACHE02C3-HISTORY");
        }
        finally
        {
            f.Restart();
            await Admission.Execute(f.Db, "DELETE dbo.Customers WHERE Code=N'A-CACHE02C3-HISTORY';", CancellationToken.None);
        }
    }

    [Fact]
    public async Task SearchAndLimitParityUsesSqlForEveryNonemptySearch()
    {
        await using var f = await Fixture.Open();
        foreach (var limit in new[] { 1, 25, 200 })
        {
            await f.Match(await f.Get(new(null, limit)), limit);
            await f.Match(await f.Get(new("  ", limit)), limit);
        }
        var probes = f.Reader.Calls;
        var loads = f.Loads;
        foreach (var search in new[] { "C2-RACE", "b2-w00", "NotFound", "%", "_", "[", "Á" })
            await f.Match(await f.Get(new(search, 25)), 25, search);
        Assert.Equal(probes, f.Reader.Calls);
        Assert.Equal(loads + 7, f.Loads);
    }

    [Fact]
    public async Task ThreeNativeDecoratorsUseIndependentCommittedFamilyMarkers()
    {
        await using var f = await Fixture.Open();
        var services = new ServiceCollection();
        services.AddSqlPersistence(f.Runtime, catalogRowVersion: true);
        services.AddCatalogLookupMemoryCache(new(true, families: "products,warehouses,customers"), f.Runtime,
            options => new NativeCatalogLookupCacheStorage(options));
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var products = scope.ServiceProvider.GetRequiredService<IProductQueryService>();
        var warehouses = scope.ServiceProvider.GetRequiredService<IWarehouseQueryService>();
        var customers = scope.ServiceProvider.GetRequiredService<ICustomerQueryService>();
        Assert.IsType<CachedProductQueryService>(products);
        Assert.IsType<CachedWarehouseQueryService>(warehouses);
        Assert.IsType<CachedCustomerQueryService>(customers);
        Func<Task<IReadOnlyList<CatalogLookupDto>>>[] reads = [
            () => products.LookupAsync(Request, Token), () => warehouses.LookupAsync(Request, Token),
            () => customers.LookupAsync(Request, Token)];
        string[] markers = ["products", "warehouses", "customers"];
        string[] inserts = [
            "INSERT dbo.Products(Code,Name,Unit) VALUES(N'A-CACHE02C3-CROSS',N'Product added',N'EA');",
            "INSERT dbo.Warehouses(Code,Name) VALUES(N'A-CACHE02C3-CROSS',N'Warehouse added');",
            "INSERT dbo.Customers(Code,Name) VALUES(N'A-CACHE02C3-CROSS',N'Customer added');"];
        async Task<long> Marker(int i) => await Admission.Scalar<long>(f.Db,
            "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='" + markers[i] + "';", Token);
        var cached = new IReadOnlyList<CatalogLookupDto>[3];
        var generations = new long[3];
        for (var i = 0; i < 3; i++)
        {
            generations[i] = await Marker(i);
            cached[i] = await reads[i]();
            Assert.Same(cached[i], await reads[i]());
        }
        await using var writer = new SqlConnection(f.Runtime);
        await writer.OpenAsync(Token);
        try
        {
            for (var changed = 0; changed < 3; changed++)
            {
                Assert.Equal(1, await Admission.Execute(writer, inserts[changed], Token));
                generations[changed]++;
                for (var i = 0; i < 3; i++)
                {
                    Assert.Equal(generations[i], await Marker(i));
                    var fresh = await reads[i]();
                    if (i == changed)
                    {
                        Assert.NotSame(cached[i], fresh);
                        Assert.Contains(fresh, x => x.Code == "A-CACHE02C3-CROSS");
                    }
                    else Assert.Same(cached[i], fresh);
                    Assert.Same(fresh, await reads[i]());
                    cached[i] = fresh;
                }
                await f.Match(cached[2]);
            }
        }
        finally
        {
            await Admission.Execute(f.Db, "DELETE dbo.Customers WHERE Code=N'A-CACHE02C3-CROSS'; DELETE dbo.Warehouses WHERE Code=N'A-CACHE02C3-CROSS'; DELETE dbo.Products WHERE Code=N'A-CACHE02C3-CROSS';", CancellationToken.None);
        }
    }

    [Fact]
    public async Task ActualCustomerJournalRecoveryAndLostAckKeepLookupFresh() =>
        await MasterWriteCatalogRuntimeSqlTests.RunCatalogMutationMatrix(
            "customers", "Customers", "CustomerId", "Customers", productGeneration: false,
            customerCandidate: true, customerCache: true);
}
