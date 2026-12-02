using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.HttpHost;
using MyDmsVn.Server.Infrastructure.Catalog.Caching;
using Xunit;
using Admission = MyDmsVn.Server.AspNetCoreHost.Tests.CatalogLookupCacheGenerationSqlTests;
using LiveFixture = MyDmsVn.Server.AspNetCoreHost.Tests.Vps05cDesktopRouteLiveParityTests.DesktopLiveFixture;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

// Separate from the retained 42-block benchmark. The primary timing blocks have
// no XE session. Diagnostic blocks repeat the same schedule with XE enabled.
public sealed partial class CatalogLookupCacheBenchmarkSqlTests
{
    private const int WorkloadN = 2000;
    private static readonly int[] Rates = [0, 1, 10, 50, 100]; // writes per 1000 reads
    private static readonly int[] Limits = [25, 50, 100, 200];
    private static string WorkloadDirectory => Path.Combine(
        Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? throw new InvalidOperationException("CI workspace required."),
        "cache02a3-workload");

    private sealed record WorkloadRead(int Index, int Limit, long Started, long Ended, double HttpMs, int Probes, int Raw);
    private sealed record WorkloadWrite(int ReadIndex, long Began, long UpdateStarted, long UpdateEnded,
        long LookupEntered, long CommitStarted, long CommitEnded, int Affected);

    private static void SaveWorkload(string file, object data)
    {
        Directory.CreateDirectory(WorkloadDirectory);
        File.WriteAllText(Path.Combine(WorkloadDirectory, file),
            JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }

    private static async Task<WorkloadRead> TimedLookup(LiveFixture host, Counts counts, int index,
        CatalogLookupDto[] expected)
    {
        var probes = counts.Probe;
        var raw = counts.Raw;
        var started = Stopwatch.GetTimestamp();
        var ms = await Read(host, Limits[index % Limits.Length], null, expected);
        return new(index, Limits[index % Limits.Length], started, Stopwatch.GetTimestamp(), ms,
            counts.Probe - probes, counts.Raw - raw);
    }

    private static async Task RunWorkloadBlock(SqlConnection oracle, string runtime, CurrentUser user, Guid session,
        IReadOnlyDictionary<int, CatalogLookupDto[]> expected, string originalName, int rate, int round,
        bool enabled, bool diagnostic, int order)
    {
        var mode = enabled ? "on" : "off";
        var phase = diagnostic ? "xe" : "timing";
        var file = $"r{round}-w{rate}-{mode}-{phase}";
        var app = "cache02workload_" + Guid.NewGuid().ToString("N");
        var connection = new SqlConnectionStringBuilder(runtime) { ApplicationName = app }.ConnectionString;
        var counts = new Counts();
        await using var host = await LiveFixture.StartAsync(realSql: (connection, user, session), web45Enabled: true,
            catalogRowVersion: true, configureRealSql: Configure(connection, enabled ? "warm" : "off", counts));
        var primed = new HashSet<int>();
        foreach (var limit in Limits)
        {
            for (var i = 0; i < 3; i++) await Read(host, limit, null, expected[limit]);
            primed.Add(limit);
        }
        counts.Reset();

        var expectedWrites = WorkloadN * rate / 1000;
        var stride = expectedWrites == 0 ? 0 : WorkloadN / expectedWrites;
        await using var writer = new SqlConnection(connection);
        if (expectedWrites != 0) await writer.OpenAsync(Token);
        var writerSpid = expectedWrites == 0 ? 0 : writer.ServerProcessId;
        const string marker = "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';";
        var generationBefore = await Admission.Scalar<long>(oracle, marker, Token);
        var reads = new List<WorkloadRead>(WorkloadN);
        var writes = new List<WorkloadWrite>(expectedWrites);
        await using var trace = diagnostic ? new Trace(oracle, app, file, WorkloadDirectory) : null;
        XElement? capture = null;
        try
        {
            if (trace != null) await trace.Start();
            var gc = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };
            var bytes = GC.GetTotalAllocatedBytes();
            var heap = GC.GetTotalMemory(false);
            var blockStarted = Stopwatch.GetTimestamp();
            try
            {
                for (var i = 0; i < WorkloadN; i++)
                {
                    var limit = Limits[i % Limits.Length];
                    var overlap = stride != 0 && i % stride == stride / 2;
                    WorkloadRead observed;
                    if (overlap)
                    {
                        // Real independent SQL transaction. The async signal is
                        // at the reader's raw/probe entrance, not a sleep or a
                        // claim that SQL has already acquired/waited for a lock.
                        var began = Stopwatch.GetTimestamp();
                        using var tx = writer.BeginTransaction();
                        using var command = new SqlCommand(
                            "UPDATE dbo.Products SET Name=@name WHERE Code=N'CACHE02-B250';", writer, tx) { CommandTimeout = 15 };
                        command.Parameters.Add("@name", System.Data.SqlDbType.NVarChar, 256).Value =
                            "Workload Product " + i.ToString(CultureInfo.InvariantCulture);
                        var updateStarted = Stopwatch.GetTimestamp();
                        var affected = await command.ExecuteNonQueryAsync(Token);
                        var updateEnded = Stopwatch.GetTimestamp();
                        Assert.Equal(1, affected);
                        var entry = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                        Action signal = () => entry.TrySetResult(Stopwatch.GetTimestamp());
                        if (enabled) Volatile.Write(ref counts.ProbeStarted, signal);
                        else Volatile.Write(ref counts.RawStarted, signal);
                        Task<WorkloadRead>? pending = null;
                        var committed = false;
                        try
                        {
                            pending = TimedLookup(host, counts, i, expected[limit]);
                            var first = await Task.WhenAny(pending, entry.Task).WaitAsync(TimeSpan.FromSeconds(10), Token);
                            if (first == pending && !entry.Task.IsCompletedSuccessfully)
                                throw new InvalidOperationException("Lookup did not reach the overlap barrier.");
                            var entered = await entry.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
                            var commitStarted = Stopwatch.GetTimestamp();
                            tx.Commit();
                            var commitEnded = Stopwatch.GetTimestamp();
                            committed = true;
                            writes.Add(new(i, began, updateStarted, updateEnded, entered, commitStarted, commitEnded, affected));
                            observed = await pending;
                            Assert.InRange(entered, observed.Started, observed.Ended);
                            primed.Clear();
                        }
                        finally
                        {
                            Volatile.Write(ref counts.ProbeStarted, null);
                            Volatile.Write(ref counts.RawStarted, null);
                            if (!committed)
                            {
                                // Release the marker lock before draining the
                                // in-flight HTTP request on an unsuccessful block.
                                tx.Dispose();
                                if (pending != null)
                                {
                                    try { await pending; }
                                    catch { /* original exception remains the gate failure */ }
                                }
                            }
                        }
                    }
                    else observed = await TimedLookup(host, counts, i, expected[limit]);

                    reads.Add(observed);
                    var hit = enabled && primed.Contains(limit);
                    Assert.Equal(enabled ? (hit ? 1 : 2) : 0, observed.Probes);
                    Assert.Equal(hit ? 0 : 1, observed.Raw);
                    primed.Add(limit);
                }
                Assert.Equal(WorkloadN, reads.Count);
                Assert.Equal(expectedWrites, writes.Count);
                Assert.Equal(enabled ? expectedWrites * Limits.Length : WorkloadN, counts.Raw);
                Assert.Equal(enabled ? WorkloadN + counts.Raw : 0, counts.Probe);
            }
            finally
            {
                // Save timing and writer chronology before stopping/exporting
                // XE; a failed assertion still leaves diagnostic raw receipts.
                var blockEnded = Stopwatch.GetTimestamp();
                var allocated = GC.GetTotalAllocatedBytes() - bytes;
                var heapDelta = GC.GetTotalMemory(false) - heap;
                var collections = Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - gc[i]).ToArray();
                var generationAfter = await Admission.Scalar<long>(oracle, marker, CancellationToken.None);
                SaveWorkload(file + ".json", new
                {
                    schema = 20, round, rate, mode, phase, order, app, traceEnabled = diagnostic, pooling = true,
                    count = reads.Count, expectedCount = WorkloadN, expectedWrites, writerSpid,
                    tickFrequency = Stopwatch.Frequency, blockStarted, blockEnded, generationBefore, generationAfter,
                    probes = counts.Probe, raw = counts.Raw, reads, writes, allocations = allocated, heapDelta, gc = collections
                });
                if (trace != null) capture = await trace.Stop();
                Assert.Equal(generationBefore + writes.Count, generationAfter);
            }
            if (diagnostic)
                SaveWorkload(file + "-sql.json", SqlStats(capture!, app, counts.Probe, counts.Raw, writes.Count));
        }
        finally
        {
            if (expectedWrites != 0)
            {
                // Restore only the synthetic writer row, outside measurement;
                // no marker rewind or reset.
                using var restore = new SqlCommand("UPDATE dbo.Products SET Name=@name WHERE Code=N'CACHE02-B250';", oracle);
                restore.Parameters.Add("@name", System.Data.SqlDbType.NVarChar, 256).Value = originalName;
                Assert.Equal(1, await restore.ExecuteNonQueryAsync(CancellationToken.None));
            }
            using var poolKey = new SqlConnection(connection);
            SqlConnection.ClearPool(poolKey);
        }
    }

    [Fact]
    public async Task MeasureProductLookupWriteRateQualification()
    {
        var runtime = Admission.Connection("MYDMSVN_CACHE02_RUNTIME_SQL", Admission.Upgrade, "cache02_runtime", pooling: true);
        await using var oracle = new SqlConnection(Admission.Connection("MYDMSVN_CACHE02_UPGRADE_SQL", Admission.Upgrade, "sa"));
        await oracle.OpenAsync(Token);
        Assert.Equal(20, await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.SchemaVersions;", Token));
        Assert.Equal(250, await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.Products WHERE Code LIKE N'CACHE02-B%';", Token));
        var originalName = await Admission.Scalar<string>(oracle, "SELECT Name FROM dbo.Products WHERE Code=N'CACHE02-B250';", Token);
        var username = "c02wl-" + Guid.NewGuid().ToString("N")[..16];
        var session = Guid.NewGuid();
        using var seed = new SqlCommand(@"DECLARE @id TABLE(UserId int);
INSERT dbo.Users(Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm)
OUTPUT INSERTED.UserId INTO @id VALUES(@name,UPPER(@name),@name,N'Local',N'test',N'test',N'test');
DECLARE @actor int=(SELECT UserId FROM @id);
INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES(@actor,N'Catalog.Products.Read',1);
INSERT dbo.WebAuthSessions(SessionId,UserId,CreatedAtUtc,AbsoluteExpiresAtUtc,IdleExpiresAtUtc)
VALUES(@session,@actor,SYSUTCDATETIME(),DATEADD(hour,2,SYSUTCDATETIME()),DATEADD(hour,1,SYSUTCDATETIME()));
SELECT @actor;", oracle);
        seed.Parameters.AddWithValue("@name", username);
        seed.Parameters.AddWithValue("@session", session);
        var actor = Assert.IsType<int>(await seed.ExecuteScalarAsync(Token));
        var user = CurrentUser.Authenticated(actor, username, username, true);
        try
        {
            var expected = new Dictionary<int, CatalogLookupDto[]>();
            var options = new CatalogLookupCacheOptions(true);
            using (var memory = new CatalogLookupMemoryCache(options, new NativeCatalogLookupCacheStorage(options)))
            {
                long generationBytes = 0;
                foreach (var limit in Limits)
                {
                    var rows = await Oracle(oracle, limit, null);
                    Assert.Equal(limit, rows.Length);
                    Assert.DoesNotContain(rows, row => row.Code == "CACHE02-B250");
                    var size = CatalogLookupMemoryCache.AccountedSize(
                        memory.CreateKey(CatalogLookupFamily.Products, 0, null, limit), new CatalogLookupSnapshot(rows));
                    Assert.True(size <= CatalogLookupMemoryCache.MaxEntryBytes);
                    generationBytes += size;
                    expected.Add(limit, rows);
                }
                // Pin the maximum retained generations to the real default budget;
                // a capacity-overflow workload is not this write-rate experiment.
                Assert.True(generationBytes * (1 + WorkloadN * Rates.Max() / 1000) <= options.SizeBytes);
            }
            var order = 0;
            // Rotate rates, alternate pair ordering; the independent XE sweep
            // is last and excluded from timing disposition.
            for (var round = 1; round <= 3; round++)
            {
                var rotation = (round - 1) * 2 % Rates.Length;
                foreach (var rate in Rates.Skip(rotation).Concat(Rates.Take(rotation)))
                {
                    var onFirst = (round + Array.IndexOf(Rates, rate)) % 2 == 0;
                    foreach (var enabled in new[] { onFirst, !onFirst })
                        await RunWorkloadBlock(oracle, runtime, user, session, expected, originalName, rate, round, enabled, false, ++order);
                }
            }
            foreach (var rate in Rates.Reverse())
            {
                var onFirst = Array.IndexOf(Rates, rate) % 2 == 0;
                foreach (var enabled in new[] { onFirst, !onFirst })
                    await RunWorkloadBlock(oracle, runtime, user, session, expected, originalName, rate, 4, enabled, true, ++order);
            }
            Assert.Equal(40, order);
        }
        finally
        {
            using var cleanup = new SqlCommand(@"DELETE dbo.WebAuthSessions WHERE SessionId=@session;
DELETE dbo.UserPermissions WHERE UserId=@actor; DELETE dbo.Users WHERE UserId=@actor;", oracle);
            cleanup.Parameters.AddWithValue("@session", session);
            cleanup.Parameters.AddWithValue("@actor", actor);
            await cleanup.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
