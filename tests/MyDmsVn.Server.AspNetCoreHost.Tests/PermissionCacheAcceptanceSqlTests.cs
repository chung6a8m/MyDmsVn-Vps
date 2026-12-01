using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.HttpHost.Security.Caching;
using MyDmsVn.Server.Infrastructure.Identity;
using MyDmsVn.Server.Infrastructure.Persistence;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

// Real restricted SQL runtime, independent disposable writer. The existing
// CACHE-01A/01B gates are retained, and this suite is selected separately.
[Collection("MasterWriteSql")]
public sealed class PermissionCacheAcceptanceSqlTests(ITestOutputHelper output)
{
    private const string Key = PermissionKeys.CatalogProductsRead;
    private const string Marker = "SELECT Generation FROM dbo.SecurityAuthorizationGeneration WHERE Id=1;";

    private static string Connection(string variable, bool pooling = false)
    {
        var source = Environment.GetEnvironmentVariable(variable);
        Assert.False(string.IsNullOrEmpty(source), "Dedicated disposable SQL is required.");
        var builder = new SqlConnectionStringBuilder(source) { Pooling = pooling };
        Assert.Equal("localhost,1433", builder.DataSource, ignoreCase: true);
        Assert.Equal("MyDmsVnVps07bCiPermissionUpgrade", builder.InitialCatalog);
        Assert.False(builder.TrustServerCertificate);
        Assert.Equal("True", builder.Encrypt.ToString());
        Assert.Equal("true", Environment.GetEnvironmentVariable("CI"));
        Assert.Equal("approved-container-only", Environment.GetEnvironmentVariable("VPS07B_CI_EPHEMERAL_SQL"));
        return builder.ConnectionString;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal readonly SqlConnection Writer = new(Connection("MYDMSVN_CACHE01_UPGRADE_SQL"));
        internal readonly string Runtime = Connection("MYDMSVN_CACHE01_RUNTIME_SQL");
        internal readonly string Name = "CACHE01C-" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        internal CancellationToken Token => TestContext.Current.CancellationToken;
        internal SqlIdentityStore Raw => new(new SqlConnectionFactory(Runtime));
        internal SqlPermissionGenerationReader Reader => new(Runtime);

        internal async Task<T> Scalar<T>(string sql, params (string Name, object Value)[] parameters)
        {
            using var cmd = new SqlCommand(sql, Writer) { CommandTimeout = 15 };
            foreach (var parameter in parameters) cmd.Parameters.AddWithValue(parameter.Name, parameter.Value);
            return Assert.IsType<T>(await cmd.ExecuteScalarAsync(Token));
        }

        internal async Task<int> Execute(string sql, params (string Name, object Value)[] parameters)
        {
            using var cmd = new SqlCommand(sql, Writer) { CommandTimeout = 15 };
            foreach (var parameter in parameters) cmd.Parameters.AddWithValue(parameter.Name, parameter.Value);
            return await cmd.ExecuteNonQueryAsync(Token);
        }

        internal Task<long> Generation() => Scalar<long>(Marker);
        internal Task<int> User(string suffix) => Scalar<int>(@"
INSERT dbo.Users(Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm)
VALUES(@name,@name,@name,N'Local',N'test',N'test',N'test');
SELECT CONVERT(int,SCOPE_IDENTITY());", ("@name", Name + suffix));

        internal Task<int> Role() => Scalar<int>(@"
INSERT dbo.Roles(RoleName,NormalizedRoleName) VALUES(@name,@name);
SELECT CONVERT(int,SCOPE_IDENTITY());", ("@name", Name));

        internal Task<int> Grant(int user, bool allowed) => Execute(
            "INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES(@user,@key,@granted);",
            ("@user", user), ("@key", Key), ("@granted", allowed));

        internal Task<int> SetGrant(int user, bool allowed) => Execute(
            "UPDATE dbo.UserPermissions SET Granted=@granted WHERE UserId=@user AND PermissionKey=@key;",
            ("@user", user), ("@key", Key), ("@granted", allowed));

        // Test rows are uniquely owned; the workflow always removes the
        // entire disposable SQL container. No production cleanup commands.
        public ValueTask DisposeAsync() => Writer.DisposeAsync();
    }

    private sealed class Actor(int id, string name) : ICurrentUserAccessor
    {
        public CurrentUser Current { get; } = CurrentUser.Authenticated(id, name, name, true);
    }

    private static PermissionAuthorizationService Policy(IPermissionStore store, int id, string name) =>
        new(new Actor(id, name), store,
            PermissionRegistry.Create(new[] { new PermissionDefinition(Key, "Catalog", "Read") }),
            new SuperuserIdentityPolicy(name));

    private static async Task Check(Fixture f, CachedPermissionStore cache, int id, string name, bool allowed)
    {
        var baseline = Policy(f.Raw, id, name);
        var actual = Policy(cache, id, name);
        Assert.Equal(allowed, await baseline.IsAllowedAsync(Key, f.Token));
        Assert.Equal(allowed, await actual.IsAllowedAsync(Key, f.Token));
        Assert.Equal(allowed, await actual.IsAllowedAsync(Key, f.Token));
    }

    [Fact]
    public async Task WarmRoleFanoutMembershipDirectDenyAndAccountLifecycle()
    {
        await using var f = new Fixture();
        await f.Writer.OpenAsync(f.Token);
        var first = await f.User("-1");
        var second = await f.User("-2");
        var role = await f.Role();
        using var memory = new PermissionSnapshotMemoryCache(new(true));
        var cache = new CachedPermissionStore(f.Raw, f.Reader, memory);
        async Task Both(bool a, bool b)
        {
            await Check(f, cache, first, f.Name + "-1", a);
            await Check(f, cache, second, f.Name + "-2", b);
        }

        await f.Execute("INSERT dbo.UserRoles(UserId,RoleId) VALUES(@first,@role),(@second,@role);",
            ("@first", first), ("@second", second), ("@role", role));
        await Both(false, false);
        var revisions = await f.Scalar<long>("SELECT SUM(AssignmentRevision) FROM dbo.Users WHERE UserId IN (@first,@second);",
            ("@first", first), ("@second", second));
        await f.Execute("INSERT dbo.RolePermissions(RoleId,PermissionKey) VALUES(@role,@key);",
            ("@role", role), ("@key", Key));
        await Both(true, true);
        Assert.Equal(revisions, await f.Scalar<long>("SELECT SUM(AssignmentRevision) FROM dbo.Users WHERE UserId IN (@first,@second);",
            ("@first", first), ("@second", second)));
        await f.Grant(first, false);
        await Both(false, true);
        await f.SetGrant(first, true);
        await Both(true, true);
        await f.Execute("DELETE dbo.UserPermissions WHERE UserId=@first AND PermissionKey=@key;", ("@first", first), ("@key", Key));
        await f.Execute("UPDATE dbo.Roles SET IsActive=0 WHERE RoleId=@role;", ("@role", role));
        await Both(false, false);
        await f.Execute("UPDATE dbo.Roles SET IsActive=1 WHERE RoleId=@role;", ("@role", role));
        await Both(true, true);
        await f.Execute("DELETE dbo.UserRoles WHERE UserId=@second AND RoleId=@role;", ("@second", second), ("@role", role));
        await Both(true, false);
        await f.Execute("UPDATE dbo.Users SET IsActive=0 WHERE UserId=@first;", ("@first", first));
        await Both(false, false);
        await f.Execute("UPDATE dbo.Users SET IsActive=1 WHERE UserId=@first;", ("@first", first));
        await Both(true, false);
        await f.Execute("DELETE dbo.RolePermissions WHERE RoleId=@role AND PermissionKey=@key;", ("@role", role), ("@key", Key));
        await Both(false, false);
    }

    private sealed class CountingReader(IPermissionGenerationReader inner) : IPermissionGenerationReader
    {
        internal int Calls;
        public Task<long> ReadCurrentAsync(CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return inner.ReadCurrentAsync(token);
        }
    }

    private sealed class CountingStore(IPermissionStore inner) : IPermissionStore
    {
        internal int Calls;
        internal Func<PermissionSnapshot, CancellationToken, Task>? FirstReadCompleted;
        public async Task<PermissionSnapshot> GetSnapshotAsync(int id, string key, CancellationToken token)
        {
            var count = Interlocked.Increment(ref Calls);
            var result = await inner.GetSnapshotAsync(id, key, token);
            if (count == 1 && FirstReadCompleted != null)
                await FirstReadCompleted(result, token);
            return result;
        }
    }

    [Fact]
    public async Task OldPermissionFillAcrossCommittedRevoke()
    {
        await using var f = new Fixture();
        await f.Writer.OpenAsync(f.Token);
        var id = await f.User("-RACE");
        await f.Grant(id, true);
        using var memory = new PermissionSnapshotMemoryCache(new(true));
        var reader = new CountingReader(f.Reader);
        var raw = new CountingStore(f.Raw);
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        raw.FirstReadCompleted = async (snapshot, token) =>
        {
            Assert.True(snapshot.DirectDecision);
            // Raw serializable transaction has already committed. Pause after
            // materializing old state, before the decorator's second probe.
            loaded.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
        };
        var cache = new CachedPermissionStore(raw, reader, memory);
        var before = await f.Generation();
        var oldFill = cache.GetSnapshotAsync(id, Key, f.Token);
        try
        {
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10), f.Token);
            Assert.Equal(1, await f.SetGrant(id, false));
            Assert.True(await f.Generation() > before);
        }
        finally { release.TrySetResult(); }
        Assert.False((await oldFill.WaitAsync(TimeSpan.FromSeconds(15), f.Token)).DirectDecision);
        Assert.Equal(2, raw.Calls);
        Assert.Equal(2, reader.Calls);
        Assert.False(memory.TryGet(memory.CreateKey(await f.Generation(), id, Key), out _));
        await Check(f, cache, id, f.Name + "-RACE", false);
        Assert.Equal(3, raw.Calls);
    }

    [Fact]
    public async Task RollbackAndPostCommitWriterErrorFollowCommittedGeneration()
    {
        await using var f = new Fixture();
        await f.Writer.OpenAsync(f.Token);
        var id = await f.User("-ACK");
        await f.Grant(id, true);
        using var memory = new PermissionSnapshotMemoryCache(new(true));
        var cache = new CachedPermissionStore(f.Raw, f.Reader, memory);
        var initial = await cache.GetSnapshotAsync(id, Key, f.Token);
        Assert.True(initial.DirectDecision);
        var before = await f.Generation();
        using (var tx = f.Writer.BeginTransaction())
        {
            using var cmd = new SqlCommand("UPDATE dbo.UserPermissions SET Granted=0 WHERE UserId=@user;", f.Writer, tx) { CommandTimeout = 15 };
            cmd.Parameters.AddWithValue("@user", id);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync(f.Token));
            tx.Rollback();
        }
        Assert.Equal(before, await f.Generation());
        Assert.Same(initial, await cache.GetSnapshotAsync(id, Key, f.Token));
        // SQL really commits before raising the client-observed error. This
        // models failure after commit; it is not a transport-disconnect test.
        var error = await Assert.ThrowsAsync<SqlException>(() => f.Execute(@"
BEGIN TRANSACTION;
UPDATE dbo.UserPermissions SET Granted=0 WHERE UserId=@user;
COMMIT TRANSACTION;
THROW 51921, 'CACHE01C injected error after commit', 1;", ("@user", id)));
        Assert.Equal(51921, error.Number);
        Assert.True(await f.Generation() > before);
        await Check(f, cache, id, f.Name + "-ACK", false);
    }

    [Fact]
    public async Task GenerationProbeFailureWithWarmAllowFailsNormally()
    {
        await using var f = new Fixture();
        await f.Writer.OpenAsync(f.Token);
        var id = await f.User("-PROBE");
        await f.Grant(id, true);
        using var memory = new PermissionSnapshotMemoryCache(new(true));
        var raw = new CountingStore(f.Raw);
        var cache = new CachedPermissionStore(raw, f.Reader, memory);
        Assert.True((await cache.GetSnapshotAsync(id, Key, f.Token)).DirectDecision);
        try
        {
            await f.Execute("DENY SELECT ON OBJECT::dbo.SecurityAuthorizationGeneration TO cache01_runtime;");
            await Assert.ThrowsAsync<SqlException>(() => cache.GetSnapshotAsync(id, Key, f.Token));
            Assert.Equal(1, raw.Calls);
        }
        finally { await f.Execute("REVOKE SELECT ON OBJECT::dbo.SecurityAuthorizationGeneration FROM cache01_runtime;"); }
        Assert.True((await cache.GetSnapshotAsync(id, Key, f.Token)).DirectDecision);
        Assert.Equal(1, raw.Calls);
    }

    [Fact]
    public async Task DatabaseHistoryChangeRequiresNewCacheScope()
    {
        await using var f = new Fixture();
        await f.Writer.OpenAsync(f.Token);
        var id = await f.User("-HISTORY");
        await f.Grant(id, true);
        var original = await f.Generation();
        using (var first = new PermissionSnapshotMemoryCache(new(true)))
        {
            var old = new CachedPermissionStore(f.Raw, f.Reader, first);
            Assert.True((await old.GetSnapshotAsync(id, Key, f.Token)).DirectDecision);
            Assert.True(first.TryGet(first.CreateKey(original, id, Key), out _));
        } // drain/dispose old scope before history change
        await f.SetGrant(id, false);
        var current = await f.Generation();
        try
        {
            // Disposable fixture only: simulate a different history with
            // the same numeric generation. Never do this in product SQL.
            await f.Execute("UPDATE dbo.SecurityAuthorizationGeneration SET Generation=@old WHERE Id=1;", ("@old", original));
            Assert.Equal(original, await f.Reader.ReadCurrentAsync(f.Token));
            using var restarted = new PermissionSnapshotMemoryCache(new(true));
            Assert.False(restarted.TryGet(restarted.CreateKey(original, id, Key), out _));
            await Check(f, new CachedPermissionStore(f.Raw, f.Reader, restarted), id, f.Name + "-HISTORY", false);
        }
        finally { await f.Execute("UPDATE dbo.SecurityAuthorizationGeneration SET Generation=@now WHERE Id=1;", ("@now", current)); }
    }

    [Fact]
    public async Task MeasureThreeRoundsOfOffColdWarmStoreChecks()
    {
        const int count = 200;
        await using var f = new Fixture();
        await f.Writer.OpenAsync(f.Token);
        var id = await f.User("-MEASURE");
        await f.Grant(id, true);
        var engine = await f.Scalar<string>("SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion'));");
        var compatibility = await f.Scalar<int>("SELECT CONVERT(int,compatibility_level) FROM sys.databases WHERE database_id=DB_ID();");
        var generation = await f.Generation();
        var connection = Connection("MYDMSVN_CACHE01_RUNTIME_SQL", pooling: true);
        var sql = new SqlIdentityStore(new SqlConnectionFactory(connection));
        var probe = new SqlPermissionGenerationReader(connection);
        for (var round = 1; round <= 3; round++)
        {
            // Rotate mode order to limit systematic warm-up bias. All modes
            // use the same actor/key, schema, pooled SQL target and HEAD.
            var modes = new[] { "off", "cold", "warm" };
            for (var offset = 0; offset < modes.Length; offset++)
            {
                var mode = modes[(round - 1 + offset) % modes.Length];
                var raw = new CountingStore(sql);
                var reader = new CountingReader(probe);
                using var warm = new PermissionSnapshotMemoryCache(new(true));
                var warmStore = new CachedPermissionStore(raw, reader, warm);
                for (var i = 0; i < 10; i++)
                {
                    Assert.True((await raw.GetSnapshotAsync(id, Key, f.Token)).DirectDecision);
                    Assert.True(await reader.ReadCurrentAsync(f.Token) >= generation);
                }
                if (mode == "warm")
                    Assert.True((await warmStore.GetSnapshotAsync(id, Key, f.Token)).DirectDecision);
                raw.Calls = reader.Calls = 0;
                var samples = new double[count];
                var memoryBefore = GC.GetTotalMemory(false);
                var gcBefore = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };
                var allocationBefore = GC.GetTotalAllocatedBytes(precise: true);
                for (var i = 0; i < count; i++)
                {
                    // Cold means an empty scope, not a forced eviction or a
                    // mutation. Scope allocation/disposal is outside timing.
                    using var cold = mode == "cold" ? new PermissionSnapshotMemoryCache(new(true)) : null;
                    IPermissionStore store = mode switch
                    {
                        "off" => raw,
                        "cold" => new CachedPermissionStore(raw, reader, cold!),
                        _ => warmStore
                    };
                    var start = Stopwatch.GetTimestamp();
                    var snapshot = await store.GetSnapshotAsync(id, Key, f.Token);
                    samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    Assert.True(snapshot.DirectDecision);
                }
                Assert.Equal(mode == "off" ? 0 : mode == "warm" ? count : 2 * count, reader.Calls);
                Assert.Equal(mode == "warm" ? 0 : count, raw.Calls);
                Assert.Equal(generation, await f.Generation());
                var sorted = samples.OrderBy(x => x).ToArray();
                double P(double p) => sorted[(int)Math.Ceiling(p * sorted.Length) - 1];
                output.WriteLine("CACHE01C_SAMPLE_JSON: " + JsonSerializer.Serialize(new
                {
                    round, mode, engine, compatibility, schema = 19, checks = count,
                    probes = reader.Calls, rawSnapshots = raw.Calls, samples,
                    p50 = P(.50), p95 = P(.95), p99 = P(.99),
                    managedMemoryDelta = GC.GetTotalMemory(false) - memoryBefore,
                    processAllocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocationBefore,
                    gcCollections = Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - gcBefore[i]).ToArray(),
                    scope = "store-only; no HTTP or session measurement"
                }));
            }
        }
        using var poolKey = new SqlConnection(connection);
        SqlConnection.ClearPool(poolKey);
    }
}
