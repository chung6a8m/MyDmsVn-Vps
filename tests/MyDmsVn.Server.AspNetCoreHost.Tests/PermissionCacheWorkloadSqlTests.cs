using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.HttpHost.Security.Caching;
using MyDmsVn.Server.Infrastructure.Identity;
using MyDmsVn.Server.Infrastructure.Persistence;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

// Qualification only: no production instrumentation, no alternate policy,
// no new schema. The original high-contention and correctness suites remain.
[Collection("MasterWriteSql")]
public sealed class PermissionCacheWorkloadSqlTests
{
    private const int Checks = 2000;
    private const int Actors = 8;
    private const int KeyCount = Actors * 2;
    private const int WarmupReads = KeyCount * 2;
    private static readonly string[] Keys = { PermissionKeys.CatalogProductsRead, PermissionKeys.InventoryBalancesRead };
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static string Connection(string variable, bool pooling)
    {
        var source = Environment.GetEnvironmentVariable(variable);
        Assert.False(string.IsNullOrEmpty(source), "Dedicated disposable SQL required.");
        var builder = new SqlConnectionStringBuilder(source)
        {
            Pooling = pooling, Enlist = false, ApplicationIntent = ApplicationIntent.ReadWrite
        };
        Assert.Equal("localhost,1433", builder.DataSource, ignoreCase: true);
        Assert.Equal("MyDmsVnVps07bCiPermissionUpgrade", builder.InitialCatalog);
        Assert.False(builder.TrustServerCertificate);
        Assert.Equal("True", builder.Encrypt.ToString());
        Assert.Equal("true", Environment.GetEnvironmentVariable("CI"));
        Assert.Equal("approved-container-only", Environment.GetEnvironmentVariable("VPS07B_CI_EPHEMERAL_SQL"));
        Assert.Equal(pooling ? "cache01_runtime" : "sa", builder.UserID, ignoreCase: true);
        return builder.ConnectionString;
    }

    private static async Task<T> Scalar<T>(SqlConnection connection, string sql, CancellationToken token,
        params (string Name, object Value)[] parameters)
    {
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 15 };
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return Assert.IsType<T>(await command.ExecuteScalarAsync(token));
    }

    private static async Task<int> Execute(SqlConnection connection, string sql, CancellationToken token,
        params (string Name, object Value)[] parameters)
    {
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 15 };
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return await command.ExecuteNonQueryAsync(token);
    }

    private static Task<long> Generation(SqlConnection connection, CancellationToken token) =>
        Scalar<long>(connection, "SELECT Generation FROM dbo.SecurityAuthorizationGeneration WHERE Id=1;", token);

    private sealed class Observation
    {
        public List<string> Outcomes { get; } = new();
        public List<long> Generations { get; } = new();
        public int RawCalls { get; set; }
    }

    // The primary timing runs do not create this listener or wrapper. This
    // diagnostic pass measures outcome paths on real production store calls,
    // not an uninstrumented latency claim or a mock of SQL behavior.
    private sealed class OutcomeTrace : IDisposable
    {
        private readonly AsyncLocal<Observation?> _current = new();
        private readonly MeterListener _listener = new();
        internal Observation? Current => _current.Value;

        internal OutcomeTrace()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "MyDmsVn.PermissionCache" &&
                    instrument.Name == "permission_cache.operations")
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                var observation = Current;
                if (observation == null) return;
                foreach (var tag in tags)
                    if (tag.Key == "outcome" && tag.Value is string name)
                        for (long i = 0; i < value; i++) observation.Outcomes.Add(name);
            });
            _listener.Start();
        }

        internal Observation Begin()
        {
            if (Current != null) throw new InvalidOperationException("Nested workload measurement.");
            return _current.Value = new Observation();
        }

        internal void End() => _current.Value = null;
        public void Dispose() => _listener.Dispose();
    }

    private sealed class ObservedSession(IPermissionCheckSession inner, OutcomeTrace trace) : IPermissionCheckSession
    {
        public int? SessionId => inner.SessionId;
        public async Task<long> ReadCurrentAsync(CancellationToken token)
        {
            var generation = await inner.ReadCurrentAsync(token);
            trace.Current?.Generations.Add(generation);
            return generation;
        }
        public async Task<PermissionSnapshot> GetSnapshotAsync(int id, string key, CancellationToken token)
        {
            if (trace.Current is { } observation) observation.RawCalls++;
            return await inner.GetSnapshotAsync(id, key, token);
        }
        public ValueTask ReleaseConnectionAsync() => inner.ReleaseConnectionAsync();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed record ReadReceipt(int Index, int Window, int Reader, int KeyIndex, long StartTick, long EndTick,
        bool HasRoleGrant, bool IsAccountActive, bool? DirectDecision, bool ActorMatches, Observation? Trace);
    private sealed record WriteReceipt(int Window, bool Before, bool After, long StartTick, long EndTick, int AffectedRows);

    [Fact]
    public async Task QualifyReadDominantPermissionWorkload()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory(),
            "cache01c-workload");
        Directory.CreateDirectory(directory);
        var runtime = Connection("MYDMSVN_CACHE01_RUNTIME_SQL", pooling: true);
        await using var control = new SqlConnection(Connection("MYDMSVN_CACHE01_UPGRADE_SQL", pooling: false));
        await control.OpenAsync(token);
        var engine = await Scalar<string>(control, "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion'));", token);
        var compatibility = await Scalar<int>(control, "SELECT CONVERT(int,compatibility_level) FROM sys.databases WHERE database_id=DB_ID();", token);
        string principal;
        await using (var restricted = new SqlConnection(runtime))
        {
            await restricted.OpenAsync(token);
            principal = await Scalar<string>(restricted, "SELECT USER_NAME();", token);
            Assert.Equal("cache01_runtime", principal, ignoreCase: true);
            Assert.Equal(0, await Scalar<int>(restricted, "SELECT IS_ROLEMEMBER('db_owner');", token));
        }

        // All cases use the SAME synthetic role/users/keyset. The even number
        // of writes per case returns the role to its initial state. Each case
        // gets a fresh memory scope and equal untimed pool/cache warmup.
        var prefix = "CACHE01-WQ-" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        var role = await Scalar<int>(control, @"
INSERT dbo.Roles(RoleName,NormalizedRoleName,IsActive) VALUES(@name,@name,1);
SELECT CONVERT(int,SCOPE_IDENTITY());", token, ("@name", prefix));
        Assert.Equal(1, await Execute(control,
            "INSERT dbo.RolePermissions(RoleId,PermissionKey) VALUES(@role,@key);", token, ("@role", role), ("@key", Keys[0])));
        var users = new int[Actors];
        var names = new string[Actors];
        for (var i = 0; i < Actors; i++)
        {
            names[i] = prefix + "-" + i;
            users[i] = await Scalar<int>(control, @"
INSERT dbo.Users(Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm)
VALUES(@name,@name,@name,N'Local',N'test',N'test',N'test');
SELECT CONVERT(int,SCOPE_IDENTITY());", token, ("@name", names[i]));
            Assert.Equal(1, await Execute(control, "INSERT dbo.UserRoles(UserId,RoleId) VALUES(@user,@role);",
                token, ("@user", users[i]), ("@role", role)));
        }
        var sourceSha = Environment.GetEnvironmentVariable("GITHUB_SHA");
        Assert.False(string.IsNullOrEmpty(sourceSha));
        await File.WriteAllTextAsync(Path.Combine(directory, "metadata.json"), JsonSerializer.Serialize(new
        {
            sourceSha, engine, compatibility, schema = 19, runtimePrincipal = principal,
            tickFrequency = Stopwatch.Frequency, checksPerCase = Checks, actors = Actors, keyCount = KeyCount,
            warmupReads = WarmupReads, pooling = true, readerLevels = new[] { 1, 8 },
            writePermille = new[] { 0, 1, 10, 50 }, rateDenominator = "measured_permission_checks",
            writerKind = "independent-role-active-autocommit",
            scope = "synthetic closed-loop store-only; one Host cache; one writer; no HTTP/session timing; not production traffic"
        }, JsonOptions), token);

        var matrix = (from readers in new[] { 1, 8 }
                      from rate in new[] { 0, 1, 10, 50 }
                      select (Readers: readers, Rate: rate)).ToArray();
        var ordinal = 0;
        foreach (var (readers, rate) in matrix)
            foreach (var enabled in new[] { false, true })
                await RunCase(readers, rate, 1, enabled, false, ordinal++);
        foreach (var (readers, rate) in matrix.Reverse())
            foreach (var enabled in new[] { true, false })
                await RunCase(readers, rate, 2, enabled, false, ordinal++);
        foreach (var (readers, rate) in matrix)
            await RunCase(readers, rate, 3, true, true, ordinal++);

        async Task RunCase(int readers, int rate, int repetition, bool cacheEnabled, bool instrumented, int executionOrdinal)
        {
            var caseId = $"r{readers:D2}-w{rate:D3}-rep{repetition}-{(cacheEnabled ? "on" : "off")}";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            var ct = deadline.Token;
            var connection = new SqlConnectionStringBuilder(runtime)
            {
                ApplicationName = "cache01-wq-" + caseId, MaxPoolSize = 32
            }.ConnectionString;
            var raw = new SqlIdentityStore(new SqlConnectionFactory(connection));
            var generationReader = new SqlPermissionGenerationReader(connection);
            using var memory = new PermissionSnapshotMemoryCache(new(true));
            using var trace = instrumented ? new OutcomeTrace() : null;
            IPermissionStore store = cacheEnabled
                ? new CachedPermissionStore(() =>
                {
                    var session = generationReader.CreateCheckSession(raw);
                    return trace == null ? session : new ObservedSession(session, trace);
                }, memory)
                : raw;

            var writeCount = Checks * rate / 1000;
            var windows = Math.Max(1, writeCount);
            var windowSize = Checks / windows;
            Assert.Equal(Checks, windowSize * windows);
            var samples = new ReadReceipt?[Checks];
            var writes = new WriteReceipt?[writeCount];
            var warmupCompleted = 0;
            long? startGeneration = null, endGeneration = null;
            long origin = 0, wallTicks = 0;
            var completed = false;
            var leases = new List<SqlConnection>();

            async Task Read(int index, int window, int lane, int keyIndex, TaskCompletionSource? firstStarted = null)
            {
                var observation = trace?.Begin();
                var started = Stopwatch.GetTimestamp() - origin;
                try
                {
                    firstStarted?.TrySetResult();
                    var snapshot = await store.GetSnapshotAsync(users[keyIndex / 2], Keys[keyIndex % 2], ct);
                    var ended = Stopwatch.GetTimestamp() - origin;
                    samples[index] = new(index, window, lane, keyIndex, started, ended,
                        snapshot.HasRoleGrant, snapshot.IsAccountActive, snapshot.DirectDecision,
                        string.Equals(names[keyIndex / 2], snapshot.DatabaseUsername, StringComparison.Ordinal), observation);
                }
                finally { trace?.End(); }
            }

            try
            {
                Assert.True(await Scalar<bool>(control, "SELECT IsActive FROM dbo.Roles WHERE RoleId=@role;", ct, ("@role", role)));
                // Hold all leases while opening to prime distinct pool entries,
                // then release them before the timed region, in both modes.
                for (var i = 0; i < readers; i++)
                {
                    var lease = new SqlConnection(connection);
                    leases.Add(lease);
                    await lease.OpenAsync(ct);
                }
                foreach (var lease in leases) await lease.DisposeAsync();
                leases.Clear();
                startGeneration = await Generation(control, ct);
                for (var i = 0; i < WarmupReads; i++)
                {
                    var keyIndex = i % KeyCount;
                    var snapshot = await store.GetSnapshotAsync(users[keyIndex / 2], Keys[keyIndex % 2], ct);
                    Assert.True(snapshot.IsAccountActive);
                    Assert.Null(snapshot.DirectDecision);
                    Assert.Equal(names[keyIndex / 2], snapshot.DatabaseUsername);
                    Assert.Equal(keyIndex % 2 == 0, snapshot.HasRoleGrant);
                    warmupCompleted++;
                }
                Assert.Equal(startGeneration.Value, await Generation(control, ct));
                origin = Stopwatch.GetTimestamp();
                for (var window = 0; window < windows; window++)
                {
                    var begin = window * windowSize;
                    var end = begin + windowSize;
                    var currentWindow = window;
                    var before = writeCount == 0 || window % 2 == 0;
                    var after = writeCount == 0 || !before;
                    var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    async Task Worker(int lane)
                    {
                        await start.Task.WaitAsync(ct);
                        for (var i = begin + lane; i < end - 1; i += readers)
                            await Read(i, currentWindow, lane, i % KeyCount, firstStarted);
                    }
                    async Task Writer()
                    {
                        await firstStarted.Task.WaitAsync(ct);
                        var started = Stopwatch.GetTimestamp() - origin;
                        var affected = await Execute(control,
                            "UPDATE dbo.Roles SET IsActive=@after WHERE RoleId=@role AND IsActive=@before;",
                            ct, ("@role", role), ("@before", before), ("@after", after));
                        var ended = Stopwatch.GetTimestamp() - origin;
                        writes[currentWindow] = new(currentWindow, before, after, started, ended, affected);
                        Assert.Equal(1, affected);
                    }
                    var tasks = Enumerable.Range(0, readers).Select(Worker).ToList();
                    if (writeCount > 0) tasks.Add(Writer());
                    start.SetResult();
                    await Task.WhenAll(tasks);
                    // One measured post-commit sentinel per window (affected
                    // key, varied actor). No unmeasured cache refill between
                    // mutation windows; sentinel is included in Checks.
                    await Read(end - 1, window, -1, (window % Actors) * 2);
                }
                wallTicks = Stopwatch.GetTimestamp() - origin;
                endGeneration = await Generation(control, ct);
                Assert.Equal((long)writeCount, endGeneration.Value - startGeneration.Value);
                Assert.True(await Scalar<bool>(control, "SELECT IsActive FROM dbo.Roles WHERE RoleId=@role;", ct, ("@role", role)));

                foreach (var item in samples)
                {
                    var read = item ?? throw new InvalidOperationException("Missing measured reader receipt.");
                    Assert.True(read.ActorMatches);
                    Assert.True(read.IsAccountActive);
                    Assert.Null(read.DirectDecision);
                    if (read.KeyIndex % 2 != 0) Assert.False(read.HasRoleGrant);
                    else if (writeCount == 0) Assert.True(read.HasRoleGrant);
                    else
                    {
                        var write = writes[read.Window] ?? throw new InvalidOperationException("Missing committed writer receipt.");
                        if (read.EndTick <= write.StartTick) Assert.Equal(write.Before, read.HasRoleGrant);
                        else if (read.StartTick >= write.EndTick) Assert.Equal(write.After, read.HasRoleGrant);
                        // Overlapping operations may observe either committed
                        // point in time. Existing deterministic correctness
                        // gates still exercise exact interleavings.
                        if (read.Reader == -1)
                        {
                            Assert.True(read.StartTick >= write.EndTick);
                            Assert.Equal(write.After, read.HasRoleGrant);
                        }
                    }
                }
                completed = true;
            }
            finally
            {
                // Preserve even an incomplete cell before propagating failure.
                // The separate always-run exporter validates all required cells.
                if (origin != 0 && wallTicks == 0) wallTicks = Stopwatch.GetTimestamp() - origin;
                await File.WriteAllTextAsync(Path.Combine(directory, caseId + ".json"), JsonSerializer.Serialize(new
                {
                    sourceSha, caseId, executionOrdinal, readers, writePermille = rate, repetition,
                    cacheEnabled, instrumented, pooling = true, completed, checksRequested = Checks,
                    warmupCompleted, startGeneration, endGeneration, wallTicks, retries = 0, samples, writes
                }, JsonOptions), CancellationToken.None);
                foreach (var lease in leases) await lease.DisposeAsync();
                using var poolKey = new SqlConnection(connection);
                SqlConnection.ClearPool(poolKey);
            }
        }
    }
}
