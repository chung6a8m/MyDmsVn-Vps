using System;
using System.Diagnostics;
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

    private sealed class ObservedReader(IPermissionGenerationReader inner, HttpCounts counts) : IPermissionGenerationReader
    {
        public Task<long> ReadCurrentAsync(CancellationToken token)
        {
            Interlocked.Increment(ref counts.Probes);
            return inner.ReadCurrentAsync(token);
        }
    }

    private sealed class ObservedSessions(IWebAuthSessionStore inner, HttpCounts counts) : IWebAuthSessionStore
    {
        public Task<WebAuthSessionToken?> IssueAsync(int id, CancellationToken token) => inner.IssueAsync(id, token);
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
        if (enabled)
            services.Replace(ServiceDescriptor.Singleton<IPermissionGenerationReader>(
                new ObservedReader(new SqlPermissionGenerationReader(connection), counts)));
        services.Replace(ServiceDescriptor.Scoped<IPermissionStore>(provider =>
        {
            var raw = new ObservedRaw(provider.GetRequiredService<SqlIdentityStore>(), counts);
            return enabled
                ? new CachedPermissionStore(raw, provider.GetRequiredService<IPermissionGenerationReader>(),
                    provider.GetRequiredService<PermissionSnapshotMemoryCache>())
                : raw;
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
}
