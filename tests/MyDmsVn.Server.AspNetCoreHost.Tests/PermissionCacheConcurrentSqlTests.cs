using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.Infrastructure.Identity;
using MyDmsVn.Server.HttpHost.Security.Caching;
using MyDmsVn.Server.Infrastructure.Persistence;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class PermissionCacheConcurrentSqlTests(ITestOutputHelper output)
{
    private static string Connection(string variable)
    {
        var source = Environment.GetEnvironmentVariable(variable);
        Assert.False(string.IsNullOrEmpty(source), "Disposable SQL race fixture required.");
        var builder = new SqlConnectionStringBuilder(source) { Pooling = false };
        Assert.Equal("localhost,1433", builder.DataSource, ignoreCase: true);
        Assert.Equal("MyDmsVnVps07bCiPermissionUpgrade", builder.InitialCatalog);
        Assert.False(builder.TrustServerCertificate);
        Assert.Equal("True", builder.Encrypt.ToString());
        Assert.Equal("true", Environment.GetEnvironmentVariable("CI"));
        Assert.Equal("approved-container-only", Environment.GetEnvironmentVariable("VPS07B_CI_EPHEMERAL_SQL"));
        return builder.ConnectionString;
    }

    [Fact]
    public async Task AdminImportIndependentDmlAndPermissionReadersCommitConsistently()
    {
        // Keep the original unpooled workload and all four diagnostic controls.
        // Additional blocks differ only in reader connection pooling, reuse or
        // diagnostic instrumentation. Every block uses new synthetic users/roles
        // and the same eight-round mutation oracle.
        await RunWorkload("u0", pooling: false, diagnose: false);
        await RunWorkload("p0", pooling: true, diagnose: false);
        await RunWorkload("u1", pooling: false, diagnose: true);
        await RunWorkload("p1", pooling: true, diagnose: true);
        await RunWorkload("ru0", pooling: false, diagnose: false, reuse: true);
        await RunWorkload("rp0", pooling: true, diagnose: false, reuse: true);
        await RunWorkload("ru1", pooling: false, diagnose: true, reuse: true);
        await RunWorkload("rp1", pooling: true, diagnose: true, reuse: true);
        // Repeat untraced comparisons with the optimized block first. This
        // partially counterbalances the original fixed baseline-first order.
        await RunWorkload("rp2", pooling: true, diagnose: false, reuse: true);
        await RunWorkload("p2", pooling: true, diagnose: false);
        await RunWorkload("ru2", pooling: false, diagnose: false, reuse: true);
        await RunWorkload("u2", pooling: false, diagnose: false);
    }

    private async Task RunWorkload(string label, bool pooling, bool diagnose, bool reuse = false)
    {
        var token = TestContext.Current.CancellationToken;
        var control = Connection("MYDMSVN_CACHE01_UPGRADE_SQL");
        var runtime = Connection("MYDMSVN_CACHE01_RUNTIME_SQL");
        await using var oracle = new SqlConnection(control);
        await oracle.OpenAsync(token);
        var fixturePrefix = label == "u0" ? "cache01-mix-" : "cache01-mix-" + label + "-";
        var normalizedPrefix = fixturePrefix.ToUpperInvariant();
        using (var seed = new SqlCommand($@"
INSERT dbo.Users(Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm)
SELECT n,UPPER(n),n,N'Local',N'test',N'test',N'test'
FROM (VALUES(N'{fixturePrefix}a1'),(N'{fixturePrefix}a2'),(N'{fixturePrefix}m1'),(N'{fixturePrefix}m2'),(N'{fixturePrefix}d')) t(n);
INSERT dbo.Roles(RoleName,NormalizedRoleName)
VALUES(N'{fixturePrefix}r1',N'{normalizedPrefix}R1'),(N'{fixturePrefix}r2',N'{normalizedPrefix}R2');
INSERT dbo.UserPermissions(UserId,PermissionKey,Granted)
SELECT UserId,@manage,1 FROM dbo.Users WHERE NormalizedUsername IN(N'{normalizedPrefix}A1',N'{normalizedPrefix}A2');
INSERT dbo.UserPermissions(UserId,PermissionKey,Granted)
SELECT UserId,@read,1 FROM dbo.Users WHERE NormalizedUsername=N'{normalizedPrefix}D';
INSERT dbo.UserRoles(UserId,RoleId)
SELECT u.UserId,r.RoleId FROM dbo.Users u CROSS JOIN dbo.Roles r
WHERE (u.NormalizedUsername=N'{normalizedPrefix}M1' AND r.NormalizedRoleName=N'{normalizedPrefix}R1')
OR (u.NormalizedUsername=N'{normalizedPrefix}M2' AND r.NormalizedRoleName=N'{normalizedPrefix}R2');
INSERT dbo.RolePermissions(RoleId,PermissionKey)
SELECT RoleId,@read FROM dbo.Roles WHERE NormalizedRoleName=N'{normalizedPrefix}R1';", oracle))
        {
            seed.Parameters.AddWithValue("@manage", PermissionKeys.SecurityRolesManage);
            seed.Parameters.AddWithValue("@read", PermissionKeys.CatalogProductsRead);
            await seed.ExecuteNonQueryAsync(token);
        }

        async Task<int> Id(string name, bool role = false)
        {
            using var command = new SqlCommand(role
                ? "SELECT RoleId FROM dbo.Roles WHERE NormalizedRoleName=@name;"
                : "SELECT UserId FROM dbo.Users WHERE NormalizedUsername=@name;", oracle);
            command.Parameters.AddWithValue("@name", name);
            return Assert.IsType<int>(await command.ExecuteScalarAsync(token));
        }

        async Task<long> Generation()
        {
            using var command = new SqlCommand("SELECT Generation FROM dbo.SecurityAuthorizationGeneration WHERE Id=1;", oracle);
            return Assert.IsType<long>(await command.ExecuteScalarAsync(token));
        }

        var actor1 = await Id(normalizedPrefix + "A1");
        var actor2 = await Id(normalizedPrefix + "A2");
        var member1 = await Id(normalizedPrefix + "M1");
        var member2 = await Id(normalizedPrefix + "M2");
        var directUser = await Id(normalizedPrefix + "D");
        var role1 = await Id(normalizedPrefix + "R1", true);
        var role2 = await Id(normalizedPrefix + "R2", true);
        var app = "cache01mix_" + Guid.NewGuid().ToString("N");
        var rawApp = app + "_raw";
        var probeApp = app + "_probe";
        var rawConnection = new SqlConnectionStringBuilder(runtime) { Pooling = pooling, ApplicationName = rawApp }.ConnectionString;
        var probeConnection = new SqlConnectionStringBuilder(runtime) { Pooling = pooling, ApplicationName = probeApp }.ConnectionString;
        var directory = Path.Combine(Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory(), "cache01c-contention");
        Directory.CreateDirectory(directory);
        var stem = Path.Combine(directory, label);
        using var trace = diagnose ? new PermissionCacheContentionTrace() : null;
        IDbConnectionFactory factory = new SqlConnectionFactory(rawConnection);
        if (trace != null) factory = trace.WrapFactory(factory);
        IPermissionStore store = new SqlIdentityStore(factory);
        var sqlReader = new SqlPermissionGenerationReader(probeConnection);
        IPermissionGenerationReader probe = sqlReader;
        var sessionRaw = new SqlIdentityStore(new SqlConnectionFactory(rawConnection));
        if (trace != null)
        {
            store = trace.WrapRaw(store);
            probe = trace.WrapProbe(probe);
        }
        using var memory = new PermissionSnapshotMemoryCache(new(true));
        var cached = reuse
            ? new CachedPermissionStore(() =>
            {
                var session = sqlReader.CreateCheckSession(sessionRaw);
                return trace == null ? session : trace.WrapSession(session, probeApp);
            }, memory)
            : new CachedPermissionStore(store, probe, memory);
        // Prime both pools before the measured pooled workload. This is not
        // permission cache priming and does not weaken the per-round oracle.
        if (pooling)
        {
            await store.GetSnapshotAsync(member1, PermissionKeys.CatalogProductsRead, token);
            await probe.ReadCurrentAsync(token);
        }
        var startGeneration = await Generation();
        const int rounds = 8;
        var latency = new double[rounds];
        var samples = new object?[rounds];
        var completed = false;
        long generationDelta = 0;
        // Priming was outside the XE window. Every later SQL read, including
        // unmeasured priming and postcommit oracle checks, is in the call ledger.
        trace?.Calls.Clear();
        try
        {
            await using var capture = diagnose
                ? await PermissionCacheContentionXe.StartAsync(oracle, rawApp, probeApp, stem, token)
                : null;
            for (var round = 0; round < rounds; round++)
            {
                var active = round % 2 != 0;
                var revision = (long)round;
                var permission = label == "u0" ? "Cache01.Concurrent.P" + round : "Cache01.Concurrent." + label + ".P" + round;
                // Each mode includes both active and inactive writer transitions.
                var cacheEnabled = round % 4 >= 2;
                IPermissionStore checks = cacheEnabled ? cached : store;
                await checks.GetSnapshotAsync(member1, PermissionKeys.CatalogProductsRead, token);
                await checks.GetSnapshotAsync(member2, permission, token);
                await checks.GetSnapshotAsync(directUser, PermissionKeys.CatalogProductsRead, token);
                var readerMs = new double[9];
                var writerMs = new double[3];
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await using var admin = new SqlConnection(runtime);
                await using var importer = new SqlConnection(runtime);
                await using var direct = new SqlConnection(control);
                await admin.OpenAsync(token);
                await importer.OpenAsync(token);
                await direct.OpenAsync(token);
                async Task<(long Cpu, long Reads)> SessionCounters(SqlConnection connection)
                {
                    using var command = new SqlCommand("SELECT CONVERT(bigint,cpu_time),logical_reads FROM sys.dm_exec_sessions WHERE session_id=@@SPID;", connection);
                    using var reader = await command.ExecuteReaderAsync(token);
                    Assert.True(await reader.ReadAsync(token));
                    return (reader.GetInt64(0), reader.GetInt64(1));
                }
                var beforeCounters = new[] { await SessionCounters(admin), await SessionCounters(importer), await SessionCounters(direct) };

                async Task Admin()
                {
                    await gate.Task.WaitAsync(token);
                    var start = Stopwatch.GetTimestamp();
                    using var command = new SqlCommand("dbo.ApplySecurityAdministration", admin)
                    { CommandType = System.Data.CommandType.StoredProcedure, CommandTimeout = 15 };
                    command.Parameters.AddWithValue("@Target", "Role");
                    command.Parameters.AddWithValue("@Operation", "SetActive");
                    command.Parameters.AddWithValue("@ActorUserId", actor1);
                    command.Parameters.AddWithValue("@TargetId", role1);
                    command.Parameters.AddWithValue("@ExpectedRevision", revision);
                    command.Parameters.AddWithValue("@IsActive", active);
                    command.Parameters.AddWithValue("@CorrelationId", Guid.NewGuid());
                    using var reader = await command.ExecuteReaderAsync(token);
                    Assert.True(await reader.ReadAsync(token));
                    Assert.Equal(revision + 1, reader.GetInt64(0));
                    Assert.True(reader.GetBoolean(1));
                    Assert.False(await reader.ReadAsync(token));
                    Assert.False(await reader.NextResultAsync(token));
                    writerMs[0] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }
                async Task Import()
                {
                    await gate.Task.WaitAsync(token);
                    var start = Stopwatch.GetTimestamp();
                    using var command = new SqlCommand("dbo.ApplySecurityPermissionImport", importer)
                    { CommandType = System.Data.CommandType.StoredProcedure, CommandTimeout = 15 };
                    command.Parameters.AddWithValue("@TargetType", "Role");
                    command.Parameters.AddWithValue("@TargetId", role2);
                    command.Parameters.AddWithValue("@ActorUserId", actor2);
                    command.Parameters.AddWithValue("@ExpectedRevision", revision);
                    command.Parameters.AddWithValue("@EntriesJson", JsonSerializer.Serialize(new[] { new { PermissionKey = permission, Granted = true } }));
                    command.Parameters.AddWithValue("@CorrelationId", Guid.NewGuid());
                    using var reader = await command.ExecuteReaderAsync(token);
                    Assert.True(await reader.ReadAsync(token));
                    Assert.Equal(revision + 1, reader.GetInt64(0));
                    Assert.Equal(1, reader.GetInt32(1));
                    Assert.True(reader.GetBoolean(2));
                    Assert.False(await reader.ReadAsync(token));
                    Assert.False(await reader.NextResultAsync(token));
                    writerMs[1] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }
                async Task Direct()
                {
                    await gate.Task.WaitAsync(token);
                    var start = Stopwatch.GetTimestamp();
                    using var command = new SqlCommand("UPDATE dbo.Users SET IsActive=@active WHERE UserId=@user;", direct)
                    { CommandTimeout = 15 };
                    command.Parameters.AddWithValue("@active", active);
                    command.Parameters.AddWithValue("@user", directUser);
                    Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
                    writerMs[2] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }
                async Task Read()
                {
                    await gate.Task.WaitAsync(token);
                    // Actual SERIALIZABLE snapshots overlap the competing writer
                    // calls. During a race either committed point-in-time result
                    // is legal; post-commit reads below must be exact.
                    async Task<PermissionSnapshot> Timed(int userId, string key, int index)
                    {
                        var started = Stopwatch.GetTimestamp();
                        var snapshot = trace == null
                            ? await checks.GetSnapshotAsync(userId, key, token)
                            : await trace.MeasureAsync(round, index, cacheEnabled, () => checks.GetSnapshotAsync(userId, key, token));
                        readerMs[index] = trace == null
                            ? Stopwatch.GetElapsedTime(started).TotalMilliseconds
                            : trace.Samples[^1].ElapsedMs;
                        return snapshot;
                    }
                    for (var i = 0; i < 3; i++)
                    {
                        Assert.True((await Timed(member1, PermissionKeys.CatalogProductsRead, 3 * i)).IsAccountActive);
                        Assert.True((await Timed(member2, permission, 3 * i + 1)).IsAccountActive);
                        var user = await Timed(directUser, PermissionKeys.CatalogProductsRead, 3 * i + 2);
                        Assert.Equal(user.IsAccountActive ? true : (bool?)null, user.DirectDecision);
                    }
                }
                var tasks = new[] { Admin(), Import(), Direct(), Read() };
                var started = Stopwatch.GetTimestamp();
                gate.SetResult();
                // A deadlock/timeout is a failing gate, not a retried-away sample.
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(45), token);
                latency[round] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var afterCounters = new[] { await SessionCounters(admin), await SessionCounters(importer), await SessionCounters(direct) };
                samples[round] = new { round, cacheEnabled, active, readerMs, writerMs,
                    writerCpuMs = new[] { afterCounters[0].Cpu-beforeCounters[0].Cpu, afterCounters[1].Cpu-beforeCounters[1].Cpu, afterCounters[2].Cpu-beforeCounters[2].Cpu },
                    writerLogicalReads = new[] { afterCounters[0].Reads-beforeCounters[0].Reads, afterCounters[1].Reads-beforeCounters[1].Reads, afterCounters[2].Reads-beforeCounters[2].Reads } };
                generationDelta = await Generation() - startGeneration;
                Assert.Equal(4L * (round + 1), generationDelta);
                Assert.Equal(active, (await store.GetSnapshotAsync(member1, PermissionKeys.CatalogProductsRead, token)).HasRoleGrant);
                Assert.True((await store.GetSnapshotAsync(member2, permission, token)).HasRoleGrant);
                var observed = await store.GetSnapshotAsync(directUser, PermissionKeys.CatalogProductsRead, token);
                Assert.Equal(active, observed.IsAccountActive);
                Assert.Equal(active ? true : (bool?)null, observed.DirectDecision);
                Assert.Equal(active, (await cached.GetSnapshotAsync(member1, PermissionKeys.CatalogProductsRead, token)).HasRoleGrant);
                Assert.True((await cached.GetSnapshotAsync(member2, permission, token)).HasRoleGrant);
                var cachedUser = await cached.GetSnapshotAsync(directUser, PermissionKeys.CatalogProductsRead, token);
                Assert.Equal(observed.IsAccountActive, cachedUser.IsAccountActive);
                Assert.Equal(observed.DirectDecision, cachedUser.DirectDecision);
            }
            completed = true;
        }
        finally
        {
            var receipt = new
            {
                sourceSha = Environment.GetEnvironmentVariable("GITHUB_SHA"), label, pooling, diagnose, reuse, completed,
                rawApp, probeApp, rounds, generationDelta,
                writers = "admin+import+independent-DML", permissionReadsPerRound = 9,
                elapsedMs = latency, retries = 0, samples,
                scope = "three users; changing role key; eight rounds alternating off/on; writer session DMV deltas include counter-read overhead; not per-query lock durations"
            };
            var options = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            await File.WriteAllTextAsync(stem + "-block.json", JsonSerializer.Serialize(receipt, options), CancellationToken.None);
            if (trace != null)
            {
                await File.WriteAllTextAsync(stem + "-readers.json", JsonSerializer.Serialize(trace.Samples, options), CancellationToken.None);
                await File.WriteAllTextAsync(stem + "-calls.json", JsonSerializer.Serialize(trace.Calls, options), CancellationToken.None);
            }
            if (label == "u0" && completed)
                output.WriteLine("CACHE01_CONTENTION_JSON: " + JsonSerializer.Serialize(receipt));
            if (pooling)
            {
                using var rawPool = new SqlConnection(rawConnection);
                using var probePool = new SqlConnection(new SqlConnectionStringBuilder(probeConnection)
                    { Enlist = false, ApplicationIntent = ApplicationIntent.ReadWrite }.ConnectionString);
                SqlConnection.ClearPool(rawPool);
                SqlConnection.ClearPool(probePool);
            }
        }
    }
}
