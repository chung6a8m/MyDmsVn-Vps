using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using MyDmsVn.Server.Infrastructure.Operations;
using Xunit;
using Fixture = MyDmsVn.Server.AspNetCoreHost.Tests.CatalogLookupCacheGenerationSqlTests;
using Perf = MyDmsVn.Server.AspNetCoreHost.Tests.CatalogLookupCacheFocusedPerfSqlTests;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class CatalogLookupCacheWriterAttributionSqlTests
{
    private const string DirectoryName = "writer-attribution/";
    private const string ProductState = @"SELECT (SELECT ProductId,Code,Name,Unit,IsActive,CreatedAtUtc,CreatedByUserId,
UpdatedAtUtc,UpdatedByUserId,RowVersion FROM dbo.Products ORDER BY ProductId FOR JSON PATH, INCLUDE_NULL_VALUES);";
    private const string TriggerStats = @"SELECT COALESCE((SELECT s.object_id,CONVERT(varchar(130),s.plan_handle,1) AS planHandle,
s.cached_time,s.execution_count,s.total_worker_time,s.total_elapsed_time,s.total_logical_reads,s.total_logical_writes,
CONVERT(nvarchar(max),p.query_plan) AS planXml
FROM sys.dm_exec_trigger_stats s OUTER APPLY sys.dm_exec_query_plan(s.plan_handle) p
WHERE s.database_id=DB_ID() AND s.object_id=OBJECT_ID(N'dbo.TR_Products_CatalogLookupGeneration',N'TR')
ORDER BY s.plan_handle FOR JSON PATH, INCLUDE_NULL_VALUES),N'[]');";
    private const string LogStats = @"SELECT COALESCE((SELECT f.file_id,v.num_of_writes,v.num_of_bytes_written,v.io_stall_write_ms
FROM sys.dm_io_virtual_file_stats(DB_ID(),NULL) v JOIN sys.database_files f ON f.file_id=v.file_id
WHERE f.type=1 ORDER BY f.file_id FOR JSON PATH),N'[]');";
    private const string Schedulers = @"SELECT COALESCE((SELECT scheduler_id,runnable_tasks_count,current_tasks_count,pending_disk_io_count
FROM sys.dm_os_schedulers WHERE status='VISIBLE ONLINE' ORDER BY scheduler_id FOR JSON PATH),N'[]');";

    private static async Task<JsonElement> Rows(SqlConnection db, string sql, CancellationToken token)
    {
        var json = await Fixture.Scalar<string>(db, sql, token);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        return doc.RootElement.Clone();
    }

    private static string? ReadCounter(string path)
    {
        // Counter availability varies by hosted runner/cgroup version; null is explicit.
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static object Runner()
    {
        using var process = Process.GetCurrentProcess();
        return new
        {
            utc = DateTimeOffset.UtcNow, timestamp = Stopwatch.GetTimestamp(), frequency = Stopwatch.Frequency,
            processors = Environment.ProcessorCount, processCpuMs = process.TotalProcessorTime.TotalMilliseconds,
            gc = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) },
            cgroupCpu = ReadCounter("/sys/fs/cgroup/cpu.stat"),
            cpuPressure = ReadCounter("/proc/pressure/cpu"),
            hostCpu = ReadCounter("/proc/stat"),
            load = ReadCounter("/proc/loadavg")
        };
    }

    private static async Task<object> Snapshot(SqlConnection db, CancellationToken token) => new
    {
        trigger = await Rows(db, TriggerStats, token),
        log = await Rows(db, LogStats, token),
        schedulers = await Rows(db, Schedulers, token),
        runner = Runner()
    };

    [Fact]
    public async Task AttributeWriterPhasesAndServerWork()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.Combine(Perf.Evidence, DirectoryName));
        using var protocol = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(Perf.Root, "docs/evidence/cache02a1-writer-attribution-protocol.json"), token));
        var p = protocol.RootElement;
        var order = p.GetProperty("order").EnumerateArray().Select(x => x.EnumerateArray().Select(y => y.GetInt32()).ToArray()).ToArray();
        var ops = p.GetProperty("operations").EnumerateArray().Select(x => x.GetString()!).ToArray();
        var warmup = p.GetProperty("warmupPerBlock").GetInt32();
        var count = p.GetProperty("samplesPerBlock").GetInt32();
        Assert.Equal(4, order.Length);
        Assert.Equal(20, warmup);
        Assert.Equal(200, count);
        Assert.Equal(new[] { "createRollback", "updateRollback", "setActiveRollback" }, ops);
        await using var db19 = new SqlConnection(Perf.Oracle(19));
        await using var db20 = new SqlConnection(Perf.Oracle(20));
        await db19.OpenAsync(token);
        await db20.OpenAsync(token);
        Assert.Equal(SqlSchemaDefinitionFingerprint.Schema19, await SqlSchemaDefinitionFingerprint.ReadAsync(db19, token));
        Assert.Equal(SqlSchemaDefinitionFingerprint.Schema20, await SqlSchemaDefinitionFingerprint.ReadAsync(db20, token));
        var state19 = await Fixture.Scalar<string>(db19, ProductState, token);
        var state20 = await Fixture.Scalar<string>(db20, ProductState, token);
        Assert.Equal(await File.ReadAllTextAsync(Path.Combine(Perf.Evidence, "fixture-19-before.json"), token), state19);
        Assert.Equal(await File.ReadAllTextAsync(Path.Combine(Perf.Evidence, "fixture-20-before.json"), token), state20);
        var generation = await Perf.Generation(db20, token);
        await Perf.WriteJson(DirectoryName + "wait-metadata.json", await Rows(db20, @"SELECT COALESCE((SELECT c.name,c.type_name,c.description
FROM sys.dm_xe_object_columns c JOIN sys.dm_xe_packages p ON p.guid=c.object_package_guid
WHERE p.name='sqlos' AND c.object_name='wait_info' ORDER BY c.name FOR JSON PATH, INCLUDE_NULL_VALUES),N'[]');", token), token);
        for (var pair = 1; pair <= order.Length; pair++)
        {
            Assert.Equal(pair % 2 == 1 ? new[] { 19, 20 } : new[] { 20, 19 }, order[pair - 1]);
            for (var position = 0; position < 2; position++)
            {
                var schema = order[pair - 1][position];
                var db = schema == 19 ? db19 : db20;
                var id = await Fixture.Scalar<int>(db, "SELECT ProductId FROM dbo.Products WHERE Code=N'CACHE02-B001';", token);
                var version = await Fixture.Scalar<byte[]>(db, "SELECT RowVersion FROM dbo.Products WHERE Code=N'CACHE02-B001';", token);
                foreach (var op in ops)
                {
                    var stem = DirectoryName + $"block-{pair}-{position + 1}-{schema}-{op}";
                    var app = "cache02writer_" + Guid.NewGuid().ToString("N");
                    using var operation = new Perf.Operation(op, schema, app, id, version);
                    for (var i = 0; i < warmup; i++) await operation.Run(token);
                    var samples = new System.Collections.Generic.List<Perf.WriterPhase>(count);
                    var before = await Snapshot(db, token);
                    object? after = null;
                    try
                    {
                        await using (var trace = await Perf.ServerWorkTrace.Start(db, app, stem, new[] { app }, token, includeWaits: true))
                        {
                            for (var i = 0; i < count; i++) samples.Add(await operation.MeasureWriter(token));
                        }
                        after = await Snapshot(db, token);
                    }
                    finally
                    {
                        await Perf.WriteJson(stem + "-samples.json", new
                        {
                            pair, position = position + 1, schema, op, app, warmup, count, samples, before, after
                        }, CancellationToken.None);
                    }
                    Assert.Equal(schema == 19 ? state19 : state20, await Fixture.Scalar<string>(db, ProductState, token));
                    if (schema == 20) Assert.Equal(generation, await Perf.Generation(db, token));
                }
            }
        }
        Assert.Equal(state19, await Fixture.Scalar<string>(db19, ProductState, token));
        Assert.Equal(state20, await Fixture.Scalar<string>(db20, ProductState, token));
        Assert.Equal(generation, await Perf.Generation(db20, token));
        await Perf.WriteJson(DirectoryName + "complete.json", new { pairs = 4, blocks = 24, samples = 4800, fixtureUnchanged = true, generationUnchanged = true }, token);
    }
}
