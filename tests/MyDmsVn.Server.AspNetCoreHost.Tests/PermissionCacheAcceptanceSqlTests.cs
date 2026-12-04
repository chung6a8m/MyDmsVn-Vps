using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Xml.Linq;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using MyDmsVn.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Application.Persistence;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.HttpHost.Security.Caching;
using MyDmsVn.Server.Infrastructure.Identity;
using MyDmsVn.Server.Infrastructure.Persistence;
using Xunit;
using LiveFixture = MyDmsVn.Server.AspNetCoreHost.Tests.Vps05cDesktopRouteLiveParityTests.DesktopLiveFixture;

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
        internal readonly string Name = "CACHE01C-" + Guid.NewGuid().ToString("N")[..20].ToUpperInvariant();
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
        var cache = Reused(f, memory);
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
        public Task<long> ReadCurrentAsync(CancellationToken token) => Count(() => inner.ReadCurrentAsync(token));
        internal Task<long> Count(Func<Task<long>> read)
        {
            Interlocked.Increment(ref Calls);
            return read();
        }
    }

    private sealed class CountingStore(IPermissionStore inner) : IPermissionStore
    {
        internal int Calls;
        internal Func<PermissionSnapshot, CancellationToken, Task>? FirstReadCompleted;
        public Task<PermissionSnapshot> GetSnapshotAsync(int id, string key, CancellationToken token)
            => Count(() => inner.GetSnapshotAsync(id, key, token), token);
        internal async Task<PermissionSnapshot> Count(Func<Task<PermissionSnapshot>> read, CancellationToken token)
        {
            var count = Interlocked.Increment(ref Calls);
            var result = await read();
            if (count == 1 && FirstReadCompleted != null)
                await FirstReadCompleted(result, token);
            return result;
        }
    }

    private sealed class CountedSession(IPermissionCheckSession inner, CountingStore raw, CountingReader reader)
        : IPermissionCheckSession
    {
        public int? SessionId => inner.SessionId;
        public Task<long> ReadCurrentAsync(CancellationToken token) => reader.Count(() => inner.ReadCurrentAsync(token));
        public Task<PermissionSnapshot> GetSnapshotAsync(int id, string key, CancellationToken token)
            => raw.Count(() => inner.GetSnapshotAsync(id, key, token), token);
        internal Action? Released;
        public async ValueTask ReleaseConnectionAsync()
        {
            await inner.ReleaseConnectionAsync();
            Released?.Invoke();
        }
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private static CachedPermissionStore Reused(Fixture f, PermissionSnapshotMemoryCache memory)
    {
        var raw = f.Raw;
        var reader = f.Reader;
        return new(() => reader.CreateCheckSession(raw), memory);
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
        var cache = new CachedPermissionStore(() => new CountedSession(f.Reader.CreateCheckSession(f.Raw), raw, reader), memory);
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

        // A deterministic, real-SQL waiter crossing a grant must relinquish
        // its only pool slot before waiting, reopen for the required probe,
        // bypass exactly once, and dispose on completion.
        await VerifyWaiterReleasesSqlLease(f, id);
    }

    private static async Task VerifyWaiterReleasesSqlLease(Fixture f, int id)
    {
        var connection = new SqlConnectionStringBuilder(f.Runtime)
        {
            Pooling = true, MaxPoolSize = 1, Enlist = false,
            ApplicationIntent = ApplicationIntent.ReadWrite,
            ApplicationName = "cache01-waiter-" + Guid.NewGuid().ToString("N")
        }.ConnectionString;
        var sql = new SqlIdentityStore(new SqlConnectionFactory(connection));
        var probe = new SqlPermissionGenerationReader(connection);
        var raw = new CountingStore(sql);
        var reader = new CountingReader(probe);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CountedSession? observed = null;
        using var memory = new PermissionSnapshotMemoryCache(new(true));
        var store = new CachedPermissionStore(() =>
        {
            observed = new CountedSession(probe.CreateCheckSession(sql), raw, reader)
            {
                Released = () => released.TrySetResult()
            };
            return observed;
        }, memory);
        var old = await f.Generation();
        var gate = memory.Gate(memory.CreateKey(old, id, Key));
        await gate.WaitAsync(f.Token);
        Task<PermissionSnapshot>? waiter = null;
        try
        {
            waiter = store.GetSnapshotAsync(id, Key, f.Token);
            await released.Task.WaitAsync(TimeSpan.FromSeconds(10), f.Token);
            Assert.False(waiter.IsCompleted);
            Assert.NotNull(observed);
            Assert.Null(observed!.SessionId);
            Assert.Equal(1, reader.Calls);
            Assert.Equal(0, raw.Calls);
            // This uses the same one-slot pool as the waiting check. A leaked
            // lease would make this open hit its bounded cancellation timeout.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            await using (var spare = new SqlConnection(connection))
            {
                await spare.OpenAsync(deadline.Token);
                Assert.Equal(System.Data.ConnectionState.Open, spare.State);
            }
            Assert.Equal(1, await f.SetGrant(id, true));
            Assert.True(await f.Generation() > old);
        }
        finally { gate.Release(); }
        Assert.True((await waiter!.WaitAsync(TimeSpan.FromSeconds(15), f.Token)).DirectDecision);
        Assert.Equal(2, reader.Calls);
        Assert.Equal(1, raw.Calls);
        Assert.Null(observed!.SessionId);
        Assert.False(memory.TryGet(memory.CreateKey(await f.Generation(), id, Key), out _));

        // Ambient callers retain the historical separate connection path.
        // The committed probe itself must not enlist.
        using (var ambient = new System.Transactions.TransactionScope(
            System.Transactions.TransactionScopeOption.RequiresNew,
            System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var session = probe.CreateCheckSession(sql);
            Assert.IsType<SeparatePermissionCheckSession>(session);
            Assert.Equal(await f.Generation(), await session.ReadCurrentAsync(f.Token));
            ambient.Complete();
        }
        using var poolKey = new SqlConnection(connection);
        SqlConnection.ClearPool(poolKey);
    }

    [Fact]
    public async Task RollbackAndPostCommitWriterErrorFollowCommittedGeneration()
    {
        await using var f = new Fixture();
        await f.Writer.OpenAsync(f.Token);
        var id = await f.User("-ACK");
        await f.Grant(id, true);
        using var memory = new PermissionSnapshotMemoryCache(new(true));
        var cache = Reused(f, memory);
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
        var reader = new CountingReader(f.Reader);
        var cache = new CachedPermissionStore(() => new CountedSession(f.Reader.CreateCheckSession(f.Raw), raw, reader), memory);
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
            var old = Reused(f, first);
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
            await Check(f, Reused(f, restarted), id, f.Name + "-HISTORY", false);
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
                var warmStore = new CachedPermissionStore(() => new CountedSession(probe.CreateCheckSession(sql), raw, reader), warm);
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
                        "cold" => new CachedPermissionStore(() => new CountedSession(probe.CreateCheckSession(sql), raw, reader), cold!),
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

    // Keep test instrumentation below actual native HTTP admission. The
    // wrappers delegate to the real SQL stores and count calls, not mock
    // authorization outcomes. No change to production DI or routes.
    private sealed class HttpCounts
    {
        internal int Raw;
        internal int Probes;
        internal int Sessions;
        internal void Reset() => Raw = Probes = Sessions = 0;
    }

    private sealed class ObservedRaw(IPermissionStore inner, HttpCounts counts) : IPermissionStore
    {
        public Task<PermissionSnapshot> GetSnapshotAsync(int id, string key, CancellationToken token)
        {
            Interlocked.Increment(ref counts.Raw);
            return inner.GetSnapshotAsync(id, key, token);
        }
    }

    private sealed class ObservedSession(IPermissionCheckSession inner, HttpCounts counts) : IPermissionCheckSession
    {
        public int? SessionId => inner.SessionId;
        public Task<long> ReadCurrentAsync(CancellationToken token)
        {
            Interlocked.Increment(ref counts.Probes);
            return inner.ReadCurrentAsync(token);
        }
        public Task<PermissionSnapshot> GetSnapshotAsync(int id, string key, CancellationToken token)
        {
            Interlocked.Increment(ref counts.Raw);
            return inner.GetSnapshotAsync(id, key, token);
        }
        public ValueTask ReleaseConnectionAsync() => inner.ReleaseConnectionAsync();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class ObservedSessions(IWebAuthSessionStore inner, HttpCounts counts) : IWebAuthSessionStore
    {
        public Task<WebAuthSessionToken?> IssueAsync(VerifiedCredential credential, CancellationToken token) => inner.IssueAsync(credential, token);
        public Task<WebAuthSessionToken?> RotateAsync(string refresh, CancellationToken token) => inner.RotateAsync(refresh, token);
        public Task RevokeAsync(string refresh, CancellationToken token) => inner.RevokeAsync(refresh, token);
        public Task<CurrentUser?> GetActiveUserAsync(Guid session, int id, CancellationToken token)
        {
            Interlocked.Increment(ref counts.Sessions);
            return inner.GetActiveUserAsync(session, id, token);
        }
    }

    private static Action<IServiceCollection> ObserveHttp(string connection, bool enabled, HttpCounts counts) => services =>
    {
        services.AddNativePermissionCache(new(enabled), connection);
        services.Replace(ServiceDescriptor.Scoped<IPermissionStore>(provider =>
        {
            var raw = provider.GetRequiredService<SqlIdentityStore>();
            if (!enabled) return new ObservedRaw(raw, counts);
            var reader = (SqlPermissionGenerationReader)provider.GetRequiredService<IPermissionGenerationReader>();
            return new CachedPermissionStore(
                () => new ObservedSession(reader.CreateCheckSession(raw), counts),
                provider.GetRequiredService<PermissionSnapshotMemoryCache>());
        }));
        services.Replace(ServiceDescriptor.Scoped<IWebAuthSessionStore>(provider =>
            new ObservedSessions(ActivatorUtilities.CreateInstance<SqlWebAuthSessionStore>(provider), counts)));
    };

    private static Task<int> SeedSession(Fixture f, int id, Guid session) => f.Execute(@"
INSERT dbo.WebAuthSessions(SessionId,UserId,CreatedAtUtc,AbsoluteExpiresAtUtc,IdleExpiresAtUtc)
VALUES(@session,@id,SYSUTCDATETIME(),DATEADD(hour,2,SYSUTCDATETIME()),DATEADD(hour,1,SYSUTCDATETIME()));",
        ("@id", id), ("@session", session));

    [Fact]
    public async Task NativeHttpConsumersObserveCommittedChangesAndSessionRevocation()
    {
        await using var f = new Fixture();
        await f.Writer.OpenAsync(f.Token);
        var id = await f.User("-HTTP");
        var session = Guid.NewGuid();
        await SeedSession(f, id, session);
        const string permission = PermissionKeys.InventoryBalancesRead;
        await f.Execute("INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES(@id,@key,1);", ("@id", id), ("@key", permission));
        var counts = new HttpCounts();
        var user = CurrentUser.Authenticated(id, f.Name + "-HTTP", f.Name + "-HTTP", true);
        await using var api = await LiveFixture.StartAsync(realSql: (f.Runtime, user, session),
            web45Enabled: true, catalogRowVersion: true, configureRealSql: ObserveHttp(f.Runtime, true, counts));
        const string check = "/api/v1/security/permissions/check?key=Inventory.Balances.Read";
        const string command = "/api/v1/inventory/balances?pageNumber=1&pageSize=25";
        const string capabilities = "/api/v1/auth/capabilities?feature=inventory-balances";

        async Task Consumers(bool allowed)
        {
            var paths = new[] { check, command, capabilities };
            var correlation = Guid.NewGuid().ToString("N");
            foreach (var path in paths)
            {
                using var response = await api.SendAsync("GET", path, null, correlationId: correlation);
                Assert.Equal(new[] { correlation }, response.Headers.GetValues("X-Correlation-ID"));
                Assert.Equal(path == command && !allowed ? HttpStatusCode.Forbidden : HttpStatusCode.OK, response.StatusCode);
                if (path == command) continue;
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(f.Token));
                Assert.Equal(allowed, body.RootElement.GetProperty("data").GetProperty(path == check ? "isAllowed" : "read").GetBoolean());
            }
        }

        await Consumers(true);
        await Consumers(true);
        Assert.Equal(1, counts.Raw);
        Assert.Equal(7, counts.Probes);
        Assert.Equal(6, counts.Sessions);
        await f.Execute("UPDATE dbo.UserPermissions SET Granted=0 WHERE UserId=@id AND PermissionKey=@key;", ("@id", id), ("@key", permission));
        await Consumers(false);
        await Consumers(false);
        Assert.Equal(2, counts.Raw);
        await f.Execute("UPDATE dbo.UserPermissions SET Granted=1 WHERE UserId=@id AND PermissionKey=@key;", ("@id", id), ("@key", permission));
        await Consumers(true);
        Assert.Equal(3, counts.Raw);
        var before = counts.Probes;
        await f.Execute("UPDATE dbo.WebAuthSessions SET RevokedAtUtc=SYSUTCDATETIME() WHERE SessionId=@session;", ("@session", session));
        using var revoked = await api.SendAsync("GET", check, null);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        Assert.Equal(before, counts.Probes);
    }

    [Fact]
    public async Task MeasureThreeRoundsOfNativeHttpOffAndWarmPlusFirstCold()
    {
        const int count = 200;
        await using var f = new Fixture();
        await f.Writer.OpenAsync(f.Token);
        var id = await f.User("-HTTP-MEASURE");
        await f.Grant(id, true);
        var session = Guid.NewGuid();
        await SeedSession(f, id, session);
        var user = CurrentUser.Authenticated(id, f.Name + "-HTTP-MEASURE", f.Name + "-HTTP-MEASURE", true);
        var connection = Connection("MYDMSVN_CACHE01_RUNTIME_SQL", pooling: true);
        var generation = await f.Generation();
        const string path = "/api/v1/security/permissions/check?key=Catalog.Products.Read";
        for (var round = 1; round <= 3; round++)
        {
            var enabledModes = round % 2 == 1 ? new[] { false, true } : new[] { true, false };
            foreach (var enabled in enabledModes)
            {
                var counts = new HttpCounts();
                await using var api = await LiveFixture.StartAsync(realSql: (connection, user, session), web45Enabled: true,
                    catalogRowVersion: true, configureRealSql: ObserveHttp(connection, enabled, counts));
                async Task<double> Call()
                {
                    var started = Stopwatch.GetTimestamp();
                    using var reply = await api.SendAsync("GET", path, null);
                    var content = await reply.Content.ReadAsStringAsync(f.Token);
                    var duration = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
                    using var body = JsonDocument.Parse(content);
                    Assert.True(body.RootElement.GetProperty("data").GetProperty("isAllowed").GetBoolean());
                    return duration;
                }

                void Emit(string mode, double[] samples)
                {
                    var sorted = samples.OrderBy(x => x).ToArray();
                    double P(double p) => sorted[(int)Math.Ceiling(p * sorted.Length) - 1];
                    output.WriteLine("CACHE01C_HTTP_JSON: " + JsonSerializer.Serialize(new
                    {
                        round, mode, checks = samples.Length, samples, p50 = P(.50), p95 = P(.95), p99 = P(.99),
                        probes = counts.Probes, rawSnapshots = counts.Raw, sessionValidations = counts.Sessions,
                        transport = "real Kestrel loopback HTTP with HTTPS admission rewrite; actual restricted SQL2022"
                    }));
                }

                if (enabled)
                {
                    var cold = await Call();
                    Assert.Equal(2, counts.Probes);
                    Assert.Equal(1, counts.Raw);
                    Assert.Equal(1, counts.Sessions);
                    Emit("cold-first", new[] { cold });
                }
                for (var i = 0; i < 10; i++) await Call();
                counts.Reset();
                var samples = new double[count];
                for (var i = 0; i < count; i++) samples[i] = await Call();
                Assert.Equal(enabled ? count : 0, counts.Probes);
                Assert.Equal(enabled ? 0 : count, counts.Raw);
                Assert.Equal(count, counts.Sessions);
                Assert.Equal(generation, await f.Generation());
                Emit(enabled ? "warm" : "off", samples);
            }
        }
        using var pool = new SqlConnection(connection);
        SqlConnection.ClearPool(pool);
    }

    [Fact]
    public async Task NativeSecurityWritersAndLostHttpAckInvalidateWarmMembersOnSameHost()
    {
        await using var f = new Fixture();
        await f.Writer.OpenAsync(f.Token);
        var actor = await f.User("-ADMIN");
        var first = await f.User("-U1");
        var second = await f.User("-U2");
        var role = await f.Role();
        var session = Guid.NewGuid();
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();
        await SeedSession(f, actor, session);
        await SeedSession(f, first, s1);
        await SeedSession(f, second, s2);
        await f.Execute("INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES(@id,@users,1),(@id,@roles,1);",
            ("@id", actor), ("@users", PermissionKeys.SecurityUsersManage), ("@roles", PermissionKeys.SecurityRolesManage));
        var epoch = (await f.Scalar<Guid>("SELECT DeploymentEpoch FROM dbo.WebDeploymentState WHERE Id=1;")).ToString("D");
        var counts = new HttpCounts();
        var drop = Guid.NewGuid().ToString("N");
        var lostOperation = Guid.NewGuid();
        var lostProof = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var audit = Guid.NewGuid();
        await using var api = await LiveFixture.StartAsync(
            realSql: (f.Runtime, CurrentUser.Authenticated(actor, f.Name + "-ADMIN", f.Name + "-ADMIN", true), session),
            web45Enabled: true, catalogRowVersion: true, masterWriteKey: RandomNumberGenerator.GetBytes(32),
            configureRealSql: ObserveHttp(f.Runtime, true, counts), abortAfterCorrelation: drop);
        var one = api.TokenFor(CurrentUser.Authenticated(first, f.Name + "-U1", f.Name + "-U1", true), s1);
        var two = api.TokenFor(CurrentUser.Authenticated(second, f.Name + "-U2", f.Name + "-U2", true), s2);
        const string check = "/api/v1/security/permissions/check?key=Catalog.Products.Read";
        async Task<bool> Read(string bearer)
        {
            using var reply = await api.SendAsync("GET", check, null, bearerOverride: bearer);
            Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
            using var json = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(f.Token));
            return json.RootElement.GetProperty("data").GetProperty("isAllowed").GetBoolean();
        }
        async Task Both(bool expected1, bool expected2)
        {
            Assert.Equal(expected1, await Policy(f.Raw, first, f.Name + "-U1").IsAllowedAsync(Key, f.Token));
            Assert.Equal(expected2, await Policy(f.Raw, second, f.Name + "-U2").IsAllowedAsync(Key, f.Token));
            Assert.Equal(expected1, await Read(one));
            Assert.Equal(expected2, await Read(two));
            var loads = counts.Raw;
            Assert.Equal(expected1, await Read(one));
            Assert.Equal(expected2, await Read(two));
            Assert.Equal(loads, counts.Raw);
        }
        Task<long> UserRevision(int id) => f.Scalar<long>("SELECT AssignmentRevision FROM dbo.Users WHERE UserId=@id;", ("@id", id));
        Task<long> RoleRevision() => f.Scalar<long>("SELECT AssignmentRevision FROM dbo.Roles WHERE RoleId=@id;", ("@id", role));
        async Task Mutate(object body)
        {
            using var response = await api.SendAsync("POST", "/api/v1/security/mutations", JsonSerializer.Serialize(body),
                operationKey: Guid.NewGuid().ToString("D"), operationEpoch: epoch,
                operationFingerprint: Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), masterWriteProtocol: MasterWriteProtocol.Version);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        await Both(false, false);
        foreach (var member in new[] { first, second })
            await Mutate(new { target = 0, operation = 4, targetId = member, relatedId = role, isActive = true,
                expectedRevision = await UserRevision(member), expectedRelatedRevision = await RoleRevision() });
        await Both(false, false);
        var import = JsonSerializer.Serialize(new { schemaVersion = 1, targetType = "Role", targetId = role,
            entries = new[] { new { permissionKey = Key, decision = "Allow" } } });
        using (var preview = await api.SendAsync("POST", "/api/v1/security/import/preview",
            JsonSerializer.Serialize(new { targetType = 1, targetId = role, json = import })))
        {
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            using var body = JsonDocument.Parse(await preview.Content.ReadAsStringAsync(f.Token));
            var data = body.RootElement.GetProperty("data");
            using var applied = await api.SendAsync("POST", "/api/v1/security/import/apply",
                JsonSerializer.Serialize(new { targetType = 1, targetId = role, json = import,
                    expectedTargetRevision = data.GetProperty("targetRevision").GetInt64(),
                    expectedCatalogDigest = data.GetProperty("catalogDigest").GetString() }),
                operationKey: Guid.NewGuid().ToString("D"), operationEpoch: epoch,
                operationFingerprint: Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), masterWriteProtocol: MasterWriteProtocol.Version);
            Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        }
        await Both(true, true);
        var revisionBefore = await RoleRevision();
        var generationBefore = await f.Generation();
        var lostBody = JsonSerializer.Serialize(new { target = 1, operation = 5, targetId = role,
            permissionKey = Key, decision = false, expectedRevision = revisionBefore, correlationId = audit });
        // Real Kestrel aborts the selected response after the SQL handler returns.
        // No result object is delivered to the caller; a new read is required.
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => api.SendAsync("POST", "/api/v1/security/mutations", lostBody,
            operationKey: lostOperation.ToString("D"), operationEpoch: epoch, operationFingerprint: lostProof,
            masterWriteProtocol: MasterWriteProtocol.Version, correlationId: drop));
        Assert.True(await f.Generation() > generationBefore);
        Assert.Equal(revisionBefore + 1, await RoleRevision());
        Assert.Equal(0, await f.Scalar<int>("SELECT COUNT(*) FROM dbo.RolePermissions WHERE RoleId=@id AND PermissionKey=@key;", ("@id", role), ("@key", Key)));
        Assert.Equal(1, await f.Scalar<int>("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@id;", ("@id", lostOperation)));
        Assert.Equal(1, await f.Scalar<int>("SELECT COUNT(*) FROM dbo.MasterWriteSecurityResult WHERE OperationId=@id;", ("@id", lostOperation)));
        Assert.Equal(1, await f.Scalar<int>("SELECT COUNT(*) FROM dbo.SecurityAuditEvents WHERE CorrelationId=@id;", ("@id", audit)));
        await Both(false, false);
        using (var resolved = await api.SendAsync("GET", "/api/v2/operations/" + lostOperation.ToString("D") + "/resolution", null,
            operationEpoch: epoch, operationFingerprint: lostProof, masterWriteProtocol: MasterWriteProtocol.Version))
        {
            Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);
            using var result = JsonDocument.Parse(await resolved.Content.ReadAsStringAsync(f.Token));
            var data = result.RootElement.GetProperty("data");
            Assert.Equal("Security.Role.SetPermission", data.GetProperty("operationKind").GetString());
            Assert.Equal(role, data.GetProperty("resultId").GetInt32());
            Assert.Equal(revisionBefore + 1, data.GetProperty("security").GetProperty("revision").GetInt64());
        }
        await Mutate(new { target = 1, operation = 5, targetId = role, permissionKey = Key, decision = true, expectedRevision = await RoleRevision() });
        await Both(true, true);
        await Mutate(new { target = 1, operation = 2, targetId = role, isActive = false, expectedRevision = await RoleRevision() });
        await Both(false, false);
        await Mutate(new { target = 1, operation = 2, targetId = role, isActive = true, expectedRevision = await RoleRevision() });
        await Both(true, true);
        await Mutate(new { target = 0, operation = 5, targetId = first, permissionKey = Key, decision = false, expectedRevision = await UserRevision(first) });
        await Both(false, true);
        await Mutate(new { target = 0, operation = 4, targetId = second, relatedId = role, isActive = false,
            expectedRevision = await UserRevision(second), expectedRelatedRevision = await RoleRevision() });
        await Both(false, false);
        await Mutate(new { target = 0, operation = 2, targetId = first, isActive = false, expectedRevision = await UserRevision(first) });
        using var denied = await api.SendAsync("GET", check, null, bearerOverride: one);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        output.WriteLine("CACHE01C_LOST_HTTP_ACK_JSON: " + JsonSerializer.Serialize(new { correlation = drop, audit, operation = lostOperation,
            generationBefore, generationAfter = await f.Generation(), journalRows = 1, securityResultRows = 1, auditRows = 1 }));
    }

    // Test-only decorator: use the actual SQL UoW and repositories, then
    // terminate its verified disposable runtime session at the commit boundary.
    private sealed class CommitBoundaryFaultFactory(IUnitOfWorkFactory inner, Action<IUnitOfWork> beforeCommit,
        Action commitFailed) : IUnitOfWorkFactory
    {
        public IUnitOfWork Create() => new FaultedUnit(inner.Create(), beforeCommit, commitFailed);
        public async Task<IUnitOfWork> CreateAsync(CancellationToken token) =>
            new FaultedUnit(await inner.CreateAsync(token), beforeCommit, commitFailed);

        private sealed class FaultedUnit(IUnitOfWork unit, Action<IUnitOfWork> fault, Action failed) : IUnitOfWork
        {
            public UnitOfWorkState State => unit.State;
            public void BeginTransaction() => unit.BeginTransaction();
            public T Repository<T>() where T : class => unit.Repository<T>();
            public void Rollback() => unit.Rollback();
            public void Dispose() => unit.Dispose();
            public void Commit()
            {
                fault(unit);
                try { unit.Commit(); }
                catch { failed(); throw; }
            }
        }
    }

    [Fact]
    public async Task ActualCommitFailureKeepsWarmPermissionAndNoFalseTerminalOutcome()
    {
        await using var f = new Fixture();
        await f.Writer.OpenAsync(f.Token);
        var admin = await f.User("-FAULT");
        var member = await f.User("-MEMBER");
        var role = await f.Role();
        var adminSession = Guid.NewGuid();
        var memberSession = Guid.NewGuid();
        await SeedSession(f, admin, adminSession);
        await SeedSession(f, member, memberSession);
        await f.Execute("INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES(@id,@key,1);", ("@id", admin), ("@key", PermissionKeys.SecurityRolesManage));
        await f.Execute("INSERT dbo.UserRoles(UserId,RoleId) VALUES(@id,@role); INSERT dbo.RolePermissions(RoleId,PermissionKey) VALUES(@role,@key);",
            ("@id", member), ("@role", role), ("@key", Key));
        var before = await f.Generation();
        var revision = await f.Scalar<long>("SELECT AssignmentRevision FROM dbo.Roles WHERE RoleId=@id;", ("@id", role));
        var epoch = (await f.Scalar<Guid>("SELECT DeploymentEpoch FROM dbo.WebDeploymentState WHERE Id=1;")).ToString("D");
        var operation = Guid.NewGuid();
        var audit = Guid.NewGuid();
        var correlation = Guid.NewGuid().ToString("N");
        var proof = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var counts = new HttpCounts();
        var armed = 0;
        var killed = 0;
        var failedCommit = 0;
        var uncommittedRows = 0;
        void Configure(IServiceCollection services)
        {
            ObserveHttp(f.Runtime, true, counts)(services);
            var original = services.Single(x => x.ServiceType == typeof(IUnitOfWorkFactory));
            services.Replace(ServiceDescriptor.Scoped<IUnitOfWorkFactory>(provider =>
                new CommitBoundaryFaultFactory((IUnitOfWorkFactory)original.ImplementationFactory!(provider), unit =>
                {
                    if (Interlocked.Exchange(ref armed, 0) == 0) return;
                    var context = Assert.IsAssignableFrom<ISqlExecutionContext>(unit);
                    var connection = Assert.IsType<SqlConnection>(context.Connection);
                    var transaction = Assert.IsType<SqlTransaction>(context.Transaction);
                    using (var journal = new SqlCommand("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@id;", connection, transaction))
                    {
                        journal.Parameters.AddWithValue("@id", operation);
                        uncommittedRows = Assert.IsType<int>(journal.ExecuteScalar());
                        Assert.Equal(1, uncommittedRows);
                    }
                    var spid = connection.ServerProcessId;
                    using (var guard = new SqlCommand(@"SELECT COUNT(*) FROM sys.dm_exec_sessions
WHERE session_id=@spid AND database_id=DB_ID() AND login_name=N'cache01_runtime' AND session_id<>@@SPID;", f.Writer))
                    {
                        guard.Parameters.AddWithValue("@spid", spid);
                        Assert.Equal(1, guard.ExecuteScalar());
                    }
                    using var kill = new SqlCommand("KILL " + spid.ToString(CultureInfo.InvariantCulture), f.Writer) { CommandTimeout = 15 };
                    kill.ExecuteNonQuery();
                    Interlocked.Increment(ref killed);
                }, () => Interlocked.Increment(ref failedCommit))));
        }
        await using var api = await LiveFixture.StartAsync(realSql: (f.Runtime,
            CurrentUser.Authenticated(admin, f.Name + "-FAULT", f.Name + "-FAULT", true), adminSession),
            web45Enabled: true, catalogRowVersion: true, masterWriteKey: RandomNumberGenerator.GetBytes(32), configureRealSql: Configure);
        var bearer = api.TokenFor(CurrentUser.Authenticated(member, f.Name + "-MEMBER", f.Name + "-MEMBER", true), memberSession);
        const string check = "/api/v1/security/permissions/check?key=Catalog.Products.Read";
        async Task WarmAllow()
        {
            using var response = await api.SendAsync("GET", check, null, bearerOverride: bearer);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(f.Token));
            Assert.True(json.RootElement.GetProperty("data").GetProperty("isAllowed").GetBoolean());
        }
        await WarmAllow();
        await WarmAllow();
        Volatile.Write(ref armed, 1);
        using (var failed = await api.SendAsync("POST", "/api/v1/security/mutations",
            JsonSerializer.Serialize(new { target = 1, operation = 5, targetId = role, permissionKey = Key,
                decision = false, expectedRevision = revision, correlationId = audit }),
            operationKey: operation.ToString("D"), operationEpoch: epoch, operationFingerprint: proof,
            masterWriteProtocol: MasterWriteProtocol.Version, correlationId: correlation))
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(1, killed);
        Assert.Equal(1, failedCommit); // real unit.Commit() threw, not just a synthetic HTTP error
        Assert.Equal(1, uncommittedRows);
        Assert.Equal(before, await f.Generation());
        Assert.Equal(revision, await f.Scalar<long>("SELECT AssignmentRevision FROM dbo.Roles WHERE RoleId=@id;", ("@id", role)));
        Assert.Equal(0, await f.Scalar<int>("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@id;", ("@id", operation)));
        Assert.Equal(0, await f.Scalar<int>("SELECT COUNT(*) FROM dbo.MasterWriteSecurityResult WHERE OperationId=@id;", ("@id", operation)));
        Assert.Equal(0, await f.Scalar<int>("SELECT COUNT(*) FROM dbo.SecurityAuditEvents WHERE CorrelationId=@id;", ("@id", audit)));
        Assert.True(await Policy(f.Raw, member, f.Name + "-MEMBER").IsAllowedAsync(Key, f.Token));
        var snapshots = counts.Raw;
        await WarmAllow();
        Assert.Equal(snapshots, counts.Raw);
        using (var response = await api.SendAsync("GET", "/api/v2/operations/" + operation.ToString("D") + "/resolution", null,
            operationEpoch: epoch, operationFingerprint: proof, masterWriteProtocol: MasterWriteProtocol.Version))
        {
            Assert.False(response.IsSuccessStatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(f.Token));
            Assert.Equal("Operation.NotObserved", body.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
        output.WriteLine("CACHE01C_COMMIT_FAILURE_JSON: " + JsonSerializer.Serialize(new { correlation, audit, operation,
            uncommittedRows, killed, failedCommit, generationBefore = before, generationAfter = await f.Generation(),
            journalRows = 0, securityResultRows = 0, auditRows = 0, resolution = "Operation.NotObserved" }));
    }

    // Separate diagnostic workload: instrument actual SqlClient statements
    // from the production raw/probe stores with server-side XE. No timing
    // comparison uses this instrumented workload as its uninstrumented sample.
    [Fact]
    public async Task MeasureActualSqlStatementCostsAndGenerationLockTenure()
    {
        const int count = 200;
        await using var f = new Fixture();
        await f.Writer.OpenAsync(f.Token);
        var id = await f.User("-XE");
        await f.Grant(id, true);
        var database = await f.Scalar<int>("SELECT CONVERT(int,DB_ID());");
        var marker = await f.Scalar<int>("SELECT OBJECT_ID(N'dbo.SecurityAuthorizationGeneration');");
        Assert.True(database > 4 && marker > 0);
        var generation = await f.Generation();
        var evidenceDirectory = Path.Combine(Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory(), "cache01c-xe-raw");
        Directory.CreateDirectory(evidenceDirectory);
        async Task<List<Dictionary<string, object?>>> Rows(string sql, CancellationToken token,
            params (string Name, object Value)[] parameters)
        {
            using var command = new SqlCommand(sql, f.Writer) { CommandTimeout = 15 };
            foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            using var reader = await command.ExecuteReaderAsync(token);
            var rows = new List<Dictionary<string, object?>>();
            while (await reader.ReadAsync(token))
            {
                var row = new Dictionary<string, object?>();
                for (var i = 0; i < reader.FieldCount; i++)
                    row.Add(reader.GetName(i), reader.IsDBNull(i) ? null : reader.GetValue(i));
                rows.Add(row);
            }
            return rows;
        }
        var engine = await f.Scalar<string>("SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion'));");
        var partitions = await Rows(@"SELECT object_id,index_id,partition_number,partition_id,hobt_id
FROM sys.partitions WHERE object_id=@marker ORDER BY index_id,partition_number;", f.Token, ("@marker", marker));
        var markerHobts = partitions.Select(row => Convert.ToInt64(row["hobt_id"], CultureInfo.InvariantCulture)).ToHashSet();
        Assert.NotEmpty(markerHobts);
        var markerPredicate = "(object_id=" + marker.ToString(CultureInfo.InvariantCulture) + " OR " +
            string.Join(" OR ", markerHobts.Select(hobt => "associated_object_id=" + hobt.ToString(CultureInfo.InvariantCulture))) + ")";
        var columns = await Rows(@"SELECT object_name,object_package_guid,name,column_type,type_name,type_package_guid,description
FROM sys.dm_xe_object_columns WHERE object_name IN (N'lock_acquired',N'lock_released')
AND object_package_guid IN (SELECT guid FROM sys.dm_xe_packages WHERE name=N'sqlserver')
ORDER BY object_name,name;", f.Token);
        var maps = await Rows(@"SELECT m.name,m.object_package_guid,m.map_key,m.map_value FROM sys.dm_xe_map_values m
WHERE EXISTS (SELECT 1 FROM sys.dm_xe_object_columns c JOIN sys.dm_xe_packages p ON p.guid=c.object_package_guid
WHERE p.name=N'sqlserver' AND c.object_name IN (N'lock_acquired',N'lock_released') AND c.name IN (N'mode',N'resource_type')
AND c.type_name=m.name AND c.type_package_guid=m.object_package_guid)
ORDER BY m.name,m.map_key;", f.Token);
        await File.WriteAllTextAsync(Path.Combine(evidenceDirectory, "metadata.json"), JsonSerializer.Serialize(new
        {
            sourceSha = Environment.GetEnvironmentVariable("GITHUB_SHA"), engine, schema = 19,
            databaseId = database, markerObjectId = marker, generation, partitions, columns, maps,
            scope = "disposable SQL2022 diagnostic workload; DMV observations extend the deliberately held transaction; not a latency benchmark"
        }, new JsonSerializerOptions { WriteIndented = true }), f.Token);
        for (var round = 1; round <= 3; round++)
        {
            var modes = new[] { "off", "cold", "warm" };
            for (var offset = 0; offset < modes.Length; offset++)
            {
                var mode = modes[(round - 1 + offset) % modes.Length];
                var prefix = "cache01c_" + Guid.NewGuid().ToString("N");
                var rawApp = prefix + "_raw";
                var probeApp = prefix + "_probe";
                var writerApp = prefix + "_writer";
                var blockedApp = prefix + "_blocked";
                string Named(string source, string app, bool pool) =>
                    new SqlConnectionStringBuilder(source) { ApplicationName = app, Pooling = pool }.ConnectionString;
                var rawConnection = Named(f.Runtime, rawApp, true);
                var probeConnection = Named(f.Runtime, probeApp, true);
                var sql = new SqlIdentityStore(new SqlConnectionFactory(rawConnection));
                var probe = new SqlPermissionGenerationReader(probeConnection);
                using var warm = new PermissionSnapshotMemoryCache(new(true));
                var warmStore = new CachedPermissionStore(() => probe.CreateCheckSession(sql), warm);
                for (var i = 0; i < 10; i++)
                {
                    Assert.True((await sql.GetSnapshotAsync(id, Key, f.Token)).DirectDecision);
                    Assert.Equal(generation, await probe.ReadCurrentAsync(f.Token));
                }
                if (mode == "warm")
                    Assert.True((await warmStore.GetSnapshotAsync(id, Key, f.Token)).DirectDecision);
                var target = "/var/opt/mssql/log/" + prefix;
                var diagnostic = prefix + "_lockdiag";
                var diagnosticTarget = "/var/opt/mssql/log/lockdiag_" + prefix;
                var evidenceStem = Path.Combine(evidenceDirectory, $"round-{round}-{mode}");
                var originalStarted = false;
                var diagnosticStarted = false;
                var evidenceCaptured = false;
                var events = new List<XElement>();
                var diagnosticEvents = new List<XElement>();
                var blockingRequests = new List<Dictionary<string, object?>>();
                var blockingLocks = new List<Dictionary<string, object?>>();
                var writerSessionId = 0;
                long observedWaitMs = 0;
                async Task<List<XElement>> PreserveSession(string session, string path, string label, bool started, CancellationToken token)
                {
                    var captured = new List<XElement>();
                    var records = new XElement("xeRecords", new XAttribute("session", session), new XAttribute("label", label));
                    if (started)
                    {
                        using var stop = new SqlCommand($@"IF EXISTS(SELECT 1 FROM sys.dm_xe_sessions WHERE name=N'{session}')
ALTER EVENT SESSION [{session}] ON SERVER STATE=STOP;", f.Writer) { CommandTimeout = 15 };
                        await stop.ExecuteNonQueryAsync(token);
                        using var read = new SqlCommand("SELECT file_name,file_offset,event_data FROM sys.fn_xe_file_target_read_file(@path,NULL,NULL,NULL);", f.Writer) { CommandTimeout = 15 };
                        read.Parameters.AddWithValue("@path", path + "*.xel");
                        using var reader = await read.ExecuteReaderAsync(token);
                        while (await reader.ReadAsync(token))
                        {
                            var item = XElement.Parse(reader.GetString(2));
                            captured.Add(item);
                            records.Add(new XElement("record", new XAttribute("fileName", reader.GetString(0)),
                                new XAttribute("fileOffset", reader.GetInt64(1)), new XElement(item)));
                        }
                    }
                    await File.WriteAllTextAsync(evidenceStem + "-" + label + ".xml", records.ToString(), token);
                    return captured;
                }
                async Task PreserveEvidence()
                {
                    // The test token may already be cancelled. Bound this independent
                    // capture so a failed assertion/cancellation does not erase evidence.
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                    Exception? captureFailure = null;
                    var captureErrors = new List<object>();
                    void RecordFailure(string label, Exception error)
                    {
                        captureFailure ??= error;
                        captureErrors.Add(new { label, errorType = error.GetType().Name,
                            sqlNumber = (error as SqlException)?.Number, error.HResult });
                    }
                    try
                    {
                        try { events = await PreserveSession(prefix, target, "original", originalStarted, deadline.Token); }
                        catch (Exception error) { RecordFailure("original", error); }
                        try { diagnosticEvents = await PreserveSession(diagnostic, diagnosticTarget, "diagnostic", diagnosticStarted, deadline.Token); }
                        catch (Exception error) { RecordFailure("diagnostic", error); }
                    }
                    finally
                    {
                        object[] Counts(IEnumerable<XElement> items) => items
                            .GroupBy(e => string.Join("|", (string?)e.Attribute("name"),
                                e.Elements("data").FirstOrDefault(x => (string?)x.Attribute("name") == "resource_type")?.Element("text")?.Value,
                                e.Elements("data").FirstOrDefault(x => (string?)x.Attribute("name") == "mode")?.Element("text")?.Value))
                            .Select(g => (object)new { eventResourceMode = g.Key, count = g.Count() }).ToArray();
                        await File.WriteAllTextAsync(evidenceStem + "-context.json", JsonSerializer.Serialize(new
                        {
                            round, mode, databaseId = database, markerObjectId = marker, writerSessionId,
                            rawApp, probeApp, writerApp, blockedApp, observedWaitMs,
                            blockingRequests, blockingLocks, captureErrors,
                            originalEvents = events.Count, diagnosticEvents = diagnosticEvents.Count,
                            originalCounts = Counts(events), diagnosticCounts = Counts(diagnosticEvents)
                        }, new JsonSerializerOptions { WriteIndented = true }), CancellationToken.None);
                        output.WriteLine($"CACHE01C_XE_RAW_FILES: round-{round}-{mode}; original={events.Count}; diagnostic={diagnosticEvents.Count}");
                    }
                    evidenceCaptured = true;
                    if (captureFailure != null)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captureFailure).Throw();
                }
                // Names and path are generated exclusively from a GUID. The
                // session captures only this fixture's explicit app names.
                var originalDdl = $@"CREATE EVENT SESSION [{prefix}] ON SERVER
ADD EVENT sqlserver.sql_statement_completed(
    ACTION(sqlserver.client_app_name,sqlserver.session_id,package0.event_sequence)
    WHERE ([sqlserver].[client_app_name]=N'{rawApp}' OR [sqlserver].[client_app_name]=N'{probeApp}')),
ADD EVENT sqlserver.sp_statement_completed(
    ACTION(sqlserver.client_app_name,sqlserver.session_id,package0.event_sequence)
    WHERE ([sqlserver].[client_app_name]=N'{rawApp}' OR [sqlserver].[client_app_name]=N'{probeApp}')),
ADD EVENT sqlserver.lock_acquired(SET collect_resource_description=(1)
    ACTION(sqlserver.client_app_name,sqlserver.session_id,package0.event_sequence)
    WHERE (database_id={database} AND {markerPredicate} AND [sqlserver].[client_app_name]=N'{writerApp}')),
ADD EVENT sqlserver.lock_released(SET collect_resource_description=(1)
    ACTION(sqlserver.client_app_name,sqlserver.session_id,package0.event_sequence)
    WHERE (database_id={database} AND {markerPredicate} AND [sqlserver].[client_app_name]=N'{writerApp}'))
ADD TARGET package0.event_file(SET filename=N'{target}.xel', max_file_size=(8), max_rollover_files=(2))
WITH (MAX_MEMORY=4096 KB, EVENT_RETENTION_MODE=NO_EVENT_LOSS, MAX_DISPATCH_LATENCY=1 SECONDS, STARTUP_STATE=OFF);";
                await File.WriteAllTextAsync(evidenceStem + "-original.sql", originalDdl, f.Token);
                await f.Execute(originalDdl);
                try
                {
                    // Retain the writer-wide raw diagnostic capture as well as
                    // the corrected marker capture. Only attributed marker X
                    // pairs from the primary session satisfy the acceptance gate.
                    var diagnosticDdl = $@"CREATE EVENT SESSION [{diagnostic}] ON SERVER
ADD EVENT sqlserver.lock_acquired(SET collect_resource_description=(1)
    ACTION(sqlserver.client_app_name,sqlserver.session_id,package0.event_sequence)
    WHERE (database_id={database} AND [sqlserver].[client_app_name]=N'{writerApp}')),
ADD EVENT sqlserver.lock_released(SET collect_resource_description=(1)
    ACTION(sqlserver.client_app_name,sqlserver.session_id,package0.event_sequence)
    WHERE (database_id={database} AND [sqlserver].[client_app_name]=N'{writerApp}'))
ADD TARGET package0.event_file(SET filename=N'{diagnosticTarget}.xel', max_file_size=(8), max_rollover_files=(2))
WITH (MAX_MEMORY=4096 KB, EVENT_RETENTION_MODE=NO_EVENT_LOSS, MAX_DISPATCH_LATENCY=1 SECONDS, STARTUP_STATE=OFF);";
                    await File.WriteAllTextAsync(evidenceStem + "-diagnostic.sql", diagnosticDdl, f.Token);
                    await f.Execute(diagnosticDdl);
                    await f.Execute($"ALTER EVENT SESSION [{prefix}] ON SERVER STATE=START;");
                    originalStarted = true;
                    await f.Execute($"ALTER EVENT SESSION [{diagnostic}] ON SERVER STATE=START;");
                    diagnosticStarted = true;
                    for (var i = 0; i < count; i++)
                    {
                        using var cold = mode == "cold" ? new PermissionSnapshotMemoryCache(new(true)) : null;
                        IPermissionStore store = mode switch
                        {
                            "off" => sql,
                            "cold" => new CachedPermissionStore(() => probe.CreateCheckSession(sql), cold!),
                            _ => warmStore
                        };
                        Assert.True((await store.GetSnapshotAsync(id, Key, f.Token)).DirectDecision);
                    }

                    // Observe a real blocking relationship on the marker
                    // while a writer owns its transaction; release by rollback
                    // only after SQL itself reports the lock wait.
                    await using var writer = new SqlConnection(Named(
                        Connection("MYDMSVN_CACHE01_UPGRADE_SQL"), writerApp, false));
                    await writer.OpenAsync(f.Token);
                    writerSessionId = writer.ServerProcessId;
                    using var tx = writer.BeginTransaction();
                    Task<long>? pending = null;
                    try
                    {
                        using var change = new SqlCommand("UPDATE dbo.UserPermissions SET Granted=0 WHERE UserId=@id AND PermissionKey=@key;", writer, tx) { CommandTimeout = 15 };
                        change.Parameters.AddWithValue("@id", id);
                        change.Parameters.AddWithValue("@key", Key);
                        Assert.Equal(1, await change.ExecuteNonQueryAsync(f.Token));
                        var blocked = new SqlPermissionGenerationReader(Named(f.Runtime, blockedApp, false));
                        pending = blocked.ReadCurrentAsync(f.Token);
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
                        deadline.CancelAfter(TimeSpan.FromSeconds(8));
                        using var wait = new SqlCommand(@"SELECT CONVERT(bigint,ISNULL(MAX(r.wait_time),-1))
FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id=r.session_id
WHERE s.program_name=@app AND r.blocking_session_id=@writer AND r.wait_type LIKE N'LCK[_]M[_]%';", f.Writer);
                        wait.Parameters.AddWithValue("@app", blockedApp);
                        wait.Parameters.AddWithValue("@writer", writer.ServerProcessId);
                        while (true)
                        {
                            observedWaitMs = Assert.IsType<long>(await wait.ExecuteScalarAsync(deadline.Token));
                            if (observedWaitMs >= 0) break;
                            Assert.False(pending.IsCompleted, "Freshness probe escaped the uncommitted marker writer.");
                            await Task.Delay(25, deadline.Token);
                        }
                        blockingRequests = await Rows(@"SELECT r.session_id,r.blocking_session_id,r.wait_type,r.wait_time,r.wait_resource,r.transaction_id,s.program_name
FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id=r.session_id
WHERE r.session_id=@writer OR s.program_name=@app;", deadline.Token,
                            ("@writer", writerSessionId), ("@app", blockedApp));
                        blockingLocks = await Rows(@"SELECT request_session_id,resource_type,resource_subtype,resource_database_id,
resource_associated_entity_id,resource_description,request_mode,request_status,request_owner_type,request_owner_id
FROM sys.dm_tran_locks WHERE request_session_id=@writer OR request_session_id IN
(SELECT session_id FROM sys.dm_exec_sessions WHERE program_name=@app);", deadline.Token,
                            ("@writer", writerSessionId), ("@app", blockedApp));
                    }
                    finally { tx.Rollback(); }
                    Assert.NotNull(pending);
                    Assert.Equal(generation, await pending!.WaitAsync(TimeSpan.FromSeconds(15), f.Token));
                    Assert.Equal(generation, await f.Generation());

                    // Write the complete raw events/context BEFORE any parsing
                    // or pairing assertion. Finally also captures earlier failures.
                    await PreserveEvidence();
                    string Field(XElement e, string kind, string name, string element = "value") =>
                        e.Elements(kind).Single(x => (string?)x.Attribute("name") == name).Element(element)!.Value;
                    string Data(XElement e, string name) => Field(e, "data", name);
                    long Number(XElement e, string name) => long.Parse(Data(e, name), CultureInfo.InvariantCulture);
                    string Event(XElement e) => (string)e.Attribute("name")!;
                    DateTimeOffset Time(XElement e) => DateTimeOffset.Parse((string)e.Attribute("timestamp")!, CultureInfo.InvariantCulture);
                    var statements = events.Where(e => Event(e) is "sql_statement_completed" or "sp_statement_completed").ToArray();
                    object[] Capture(string app, string expectedSql, int expected)
                    {
                        var matched = statements.Where(e =>
                            Data(e, "statement").Contains(expectedSql, StringComparison.OrdinalIgnoreCase)).ToArray();
                        // Raw and probe share the probe app in the optimized
                        // cold path. Count all matching events, not just those
                        // already carrying the expected app, to catch extras.
                        Assert.All(matched, e => Assert.Equal(app, Field(e, "action", "client_app_name")));
                        // A parameterized SqlCommand may execute through
                        // sp_executesql. Capture both statement event families,
                        // never count overlapping events twice or silently
                        // accept a partial/missing statement set.
                        var adHoc = matched.Where(e => Event(e) == "sql_statement_completed").ToArray();
                        var procedure = matched.Where(e => Event(e) == "sp_statement_completed").ToArray();
                        Assert.True((adHoc.Length == 0 || adHoc.Length == expected) &&
                            (procedure.Length == 0 || procedure.Length == expected) &&
                            (adHoc.Length == expected || procedure.Length == expected),
                            $"Expected {expected} {app} statements; SQL={adHoc.Length}, SP={procedure.Length}.");
                        var selected = adHoc.Length == expected ? adHoc : procedure;
                        Assert.Equal(expected, selected.Length);
                        return selected.Select(e => (object)new { eventName = Event(e), cpuUs = Number(e, "cpu_time"), logicalReads = Number(e, "logical_reads"),
                            durationUs = Number(e, "duration") }).ToArray();
                    }
                    var raw = Capture(mode == "off" ? rawApp : probeApp, "FROM dbo.Users AS u", mode == "warm" ? 0 : count);
                    var probes = Capture(probeApp, "FROM dbo.SecurityAuthorizationGeneration WITH (READCOMMITTEDLOCK)",
                        mode == "off" ? 0 : mode == "cold" ? count * 2 : count);
                    var pairs = PermissionCacheXePairing.PairExclusiveMarkerLocks(events, database, marker,
                        markerHobts, writerSessionId, writerApp);
                    var tenure = pairs.Select(pair => (Time(pair.Released) - Time(pair.Acquired)).TotalMilliseconds).ToArray();
                    // Independently tie an exclusive XE pair to the writer lock
                    // observed while the real freshness probe was blocked.
                    Assert.Contains(pairs, pair => blockingLocks.Any(row =>
                        Convert.ToInt32(row["request_session_id"], CultureInfo.InvariantCulture) == writerSessionId &&
                        (string?)row["request_mode"] == "X" && (string?)row["request_status"] == "GRANT" &&
                        (string?)row["request_owner_type"] == "TRANSACTION" &&
                        (string?)row["resource_type"] == Field(pair.Acquired, "data", "resource_type", "text") &&
                        Convert.ToInt32(row["resource_database_id"], CultureInfo.InvariantCulture) == database &&
                        Convert.ToInt64(row["resource_associated_entity_id"], CultureInfo.InvariantCulture) == Number(pair.Acquired, "associated_object_id") &&
                        Convert.ToInt64(row["request_owner_id"], CultureInfo.InvariantCulture) == Number(pair.Acquired, "transaction_id") &&
                        ((string?)row["resource_description"])?.Trim() == Data(pair.Acquired, "resource_description").Trim()));
                    var markerExclusiveLocks = pairs.Select(pair => new
                    {
                        transactionId = Number(pair.Acquired, "transaction_id"), databaseId = database, writerSessionId,
                        resourceType = Field(pair.Acquired, "data", "resource_type", "text"),
                        objectId = Number(pair.Acquired, "object_id"), associatedObjectId = Number(pair.Acquired, "associated_object_id"),
                        ownerType = Field(pair.Acquired, "data", "owner_type", "text"),
                        lockspaceWorkspaceId = Data(pair.Acquired, "lockspace_workspace_id"),
                        lockspaceSubId = Number(pair.Acquired, "lockspace_sub_id"), lockspaceNestId = Number(pair.Acquired, "lockspace_nest_id"),
                        resourceDescription = Data(pair.Acquired, "resource_description"),
                        resource0 = Number(pair.Acquired, "resource_0"), resource1 = Number(pair.Acquired, "resource_1"),
                        resource2 = Number(pair.Acquired, "resource_2"), mode = Field(pair.Acquired, "data", "mode", "text"),
                        acquiredEventSequence = long.Parse(Field(pair.Acquired, "action", "event_sequence"), CultureInfo.InvariantCulture),
                        releasedEventSequence = long.Parse(Field(pair.Released, "action", "event_sequence"), CultureInfo.InvariantCulture),
                        acquiredAt = Time(pair.Acquired), releasedAt = Time(pair.Released),
                        durationMs = (Time(pair.Released) - Time(pair.Acquired)).TotalMilliseconds
                    }).ToArray();
                    output.WriteLine("CACHE01C_SQL_XE_JSON: " + JsonSerializer.Serialize(new { round, mode, checks = count,
                        raw, probes, markerExclusiveLockMs = tenure, markerExclusiveLocks, observedWaitMs,
                        scope = "SQL statement-completed counters and paired exclusive marker locks; separate diagnostic workload; cache-on uses check-local reuse" }));
                }
                finally
                {
                    try
                    {
                        if (!evidenceCaptured) await PreserveEvidence();
                    }
                    finally
                    {
                        using var cleanupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                        using var cleanup = new SqlCommand($@"IF EXISTS(SELECT 1 FROM sys.server_event_sessions WHERE name=N'{diagnostic}')
DROP EVENT SESSION [{diagnostic}] ON SERVER;
DROP EVENT SESSION [{prefix}] ON SERVER;", f.Writer) { CommandTimeout = 15 };
                        await cleanup.ExecuteNonQueryAsync(cleanupDeadline.Token);
                    }
                    using var rawPool = new SqlConnection(rawConnection);
                    using var probePool = new SqlConnection(new SqlConnectionStringBuilder(probeConnection)
                        { Enlist = false, ApplicationIntent = ApplicationIntent.ReadWrite }.ConnectionString);
                    SqlConnection.ClearPool(rawPool);
                    SqlConnection.ClearPool(probePool);
                }
            }
        }
    }
}
