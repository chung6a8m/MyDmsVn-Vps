using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Catalog;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.HttpHost;
using MyDmsVn.Server.Infrastructure.Catalog;
using MyDmsVn.Server.Infrastructure.Catalog.Caching;
using Xunit;
using Admission = MyDmsVn.Server.AspNetCoreHost.Tests.CatalogLookupCacheGenerationSqlTests;
using LiveFixture = MyDmsVn.Server.AspNetCoreHost.Tests.Vps05cDesktopRouteLiveParityTests.DesktopLiveFixture;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

// Real loopback Kestrel + production generated handlers + restricted SQL2022.
// Three rotated repetitions, raw timings and top-level tagged SQL XE receipts.
// Cold recreates a test-only cache scope per request; no product reset endpoint.
[Collection("MasterWriteSql")]
public sealed class CatalogLookupCacheB3BenchmarkSqlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const int N = 200;
    private const string Database = "MyDmsVnVps07bCiCache02B2Perf21";
    private sealed class Counts
    {
        internal int WarehouseProbe, ProductProbe, WarehouseRaw, ProductRaw;
        internal int Probe => WarehouseProbe + ProductProbe;
        internal int Raw => WarehouseRaw + ProductRaw;
        internal void Reset() => WarehouseProbe = ProductProbe = WarehouseRaw = ProductRaw = 0;
    }
    private sealed class Reader(string connection, Counts counts) : ICatalogLookupGenerationReader
    {
        private readonly SqlCatalogLookupGenerationReader inner = new(connection);
        public Task<long> ReadCurrentAsync(CatalogLookupFamily family, CancellationToken token)
        {
            if (family == CatalogLookupFamily.Products) Interlocked.Increment(ref counts.ProductProbe);
            else if (family == CatalogLookupFamily.Warehouses) Interlocked.Increment(ref counts.WarehouseProbe);
            else throw new InvalidOperationException("Unexpected benchmark family.");
            return inner.ReadCurrentAsync(family, token);
        }
    }
    private sealed class RawProduct(IProductQueryService inner, Counts counts) : IProductQueryService
    {
        public Task<PagedResult<ProductDto>> ListAsync(CatalogListRequest request, CancellationToken token) => inner.ListAsync(request, token);
        public Task<ProductDto?> GetByIdAsync(int id, CancellationToken token) => inner.GetByIdAsync(id, token);
        public Task<IReadOnlyList<CatalogLookupDto>> LookupAsync(CatalogLookupRequest request, CancellationToken token)
        {
            Interlocked.Increment(ref counts.ProductRaw);
            return inner.LookupAsync(request, token);
        }
    }
    private sealed class RawWarehouse(IWarehouseQueryService inner, Counts counts) : IWarehouseQueryService
    {
        public Task<PagedResult<WarehouseDto>> ListAsync(CatalogListRequest request, CancellationToken token) => inner.ListAsync(request, token);
        public Task<WarehouseDto?> GetByIdAsync(int id, CancellationToken token) => inner.GetByIdAsync(id, token);
        public Task<IReadOnlyList<CatalogLookupDto>> LookupAsync(CatalogLookupRequest request, CancellationToken token)
        {
            Interlocked.Increment(ref counts.WarehouseRaw);
            return inner.LookupAsync(request, token);
        }
    }
    private static Action<IServiceCollection> Configure(string connection, string mode, Counts counts, string? selectedFamilies = null) => services =>
    {
        services.AddScoped<SqlProductQueryService>();
        services.AddScoped<SqlWarehouseQueryService>();
        if (selectedFamilies == "" || mode == "off" || mode == "off-xe" || mode == "mixed-off")
        {
            services.Replace(ServiceDescriptor.Scoped<IProductQueryService>(p => new RawProduct(p.GetRequiredService<SqlProductQueryService>(), counts)));
            services.Replace(ServiceDescriptor.Scoped<IWarehouseQueryService>(p => new RawWarehouse(p.GetRequiredService<SqlWarehouseQueryService>(), counts)));
            return;
        }
        var options = new CatalogLookupCacheOptions(true, families: selectedFamilies ?? "products,warehouses");
        services.AddCatalogLookupMemoryCache(options, connection, o => new NativeCatalogLookupCacheStorage(o));
        services.Replace(ServiceDescriptor.Singleton<ICatalogLookupGenerationReader>(_ => new Reader(connection, counts)));
        if (mode == "cold")
        {
            services.Replace(ServiceDescriptor.Scoped<CatalogLookupMemoryCache>(_ => new(options, new NativeCatalogLookupCacheStorage(options))));
            services.Replace(ServiceDescriptor.Scoped<CatalogLookupQueryCache>(p => new(new(options),
                p.GetRequiredService<ICatalogLookupGenerationReader>(), p.GetRequiredService<CatalogLookupMemoryCache>())));
        }
        services.Replace(ServiceDescriptor.Scoped<IProductQueryService>(p =>
            options.Includes(CatalogLookupFamily.Products)
                ? new CachedProductQueryService(new RawProduct(p.GetRequiredService<SqlProductQueryService>(), counts), p.GetRequiredService<CatalogLookupQueryCache>())
                : new RawProduct(p.GetRequiredService<SqlProductQueryService>(), counts)));
        services.Replace(ServiceDescriptor.Scoped<IWarehouseQueryService>(p =>
            options.Includes(CatalogLookupFamily.Warehouses)
                ? new CachedWarehouseQueryService(new RawWarehouse(p.GetRequiredService<SqlWarehouseQueryService>(), counts), p.GetRequiredService<CatalogLookupQueryCache>())
                : new RawWarehouse(p.GetRequiredService<SqlWarehouseQueryService>(), counts)));
    };

    private static async Task<CatalogLookupDto[]> Oracle(SqlConnection db, bool product, int limit, string? search)
    {
        var table = product ? "Products" : "Warehouses";
        var id = product ? "ProductId" : "WarehouseId";
        using var command = new SqlCommand($@"SELECT TOP (@limit) {id},Code,Name,IsActive
FROM dbo.{table} WHERE IsActive=1 AND (@search IS NULL OR CHARINDEX(@search,Code)>0 OR CHARINDEX(@search,Name)>0)
ORDER BY Code,{id};", db) { CommandTimeout = 15 };
        command.Parameters.Add("@limit", System.Data.SqlDbType.Int).Value = limit;
        command.Parameters.Add("@search", System.Data.SqlDbType.NVarChar, 256).Value = (object?)search ?? DBNull.Value;
        using var r = await command.ExecuteReaderAsync(Token);
        var rows = new List<CatalogLookupDto>();
        while (await r.ReadAsync(Token)) rows.Add(new(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetBoolean(3)));
        return rows.ToArray();
    }

    private static async Task<double> Read(LiveFixture host, bool product, int limit, string? search, CatalogLookupDto[] expected)
    {
        var path = "/api/v1/catalog/" + (product ? "products" : "warehouses") + "/lookup?limit=" + limit.ToString(CultureInfo.InvariantCulture) + (search == null ? "" : "&search=" + Uri.EscapeDataString(search));
        var start = Stopwatch.GetTimestamp();
        using var response = await host.SendAsync("GET", path, null);
        var body = await response.Content.ReadAsStringAsync(Token);
        var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(body);
        var rows = json.RootElement.GetProperty("data").EnumerateArray().Select(r =>
            (r.GetProperty("id").GetInt32(), r.GetProperty("code").GetString(), r.GetProperty("name").GetString(), r.GetProperty("isActive").GetBoolean())).ToArray();
        Assert.Equal(expected.Select(r => (r.Id, (string?)r.Code, (string?)r.Name, r.IsActive)).ToArray(), rows);
        return ms;
    }

    private static string EvidenceDirectory => System.IO.Path.Combine(
        Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? throw new InvalidOperationException("CI workspace required."), "cache02b3-benchmark");
    private static void Save(string file, object data)
    {
        Directory.CreateDirectory(EvidenceDirectory);
        File.WriteAllText(System.IO.Path.Combine(EvidenceDirectory, file), JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed class Trace(SqlConnection oracle, string app, string file, string? directory = null) : IAsyncDisposable
    {
        private readonly string name = "c02b3_" + Guid.NewGuid().ToString("N");
        private bool created, started;
        private string Target => "/var/opt/mssql/log/" + name;
        internal async Task Start()
        {
            // app is generated internally from a GUID, not input/credentials.
            var ddl = $@"CREATE EVENT SESSION [{name}] ON SERVER
ADD EVENT sqlserver.rpc_completed(ACTION(sqlserver.client_app_name,sqlserver.session_id,package0.event_sequence)
WHERE ([sqlserver].[client_app_name]=N'{app}')),
ADD EVENT sqlserver.sql_batch_completed(ACTION(sqlserver.client_app_name,sqlserver.session_id,package0.event_sequence)
WHERE ([sqlserver].[client_app_name]=N'{app}'))
ADD TARGET package0.event_file(SET filename=N'{Target}.xel',max_file_size=(16),max_rollover_files=(4))
WITH (MAX_MEMORY=8192 KB,EVENT_RETENTION_MODE=NO_EVENT_LOSS,MAX_DISPATCH_LATENCY=1 SECONDS,STARTUP_STATE=OFF);";
            await Admission.Execute(oracle, ddl, Token);
            created = true;
            await Admission.Execute(oracle, $"ALTER EVENT SESSION [{name}] ON SERVER STATE=START;", Token);
            started = true;
        }
        internal async Task<XElement> Stop()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var root = new XElement("xeRecords", new XAttribute("application", app), new XAttribute("session", name));
            try
            {
                if (!started) return root;
                using (var cmd = new SqlCommand("SELECT dropped_event_count,dropped_buffer_count FROM sys.dm_xe_sessions WHERE name=@name;", oracle))
                {
                    cmd.Parameters.AddWithValue("@name", name);
                    using var r = await cmd.ExecuteReaderAsync(deadline.Token);
                    Assert.True(await r.ReadAsync(deadline.Token));
                    root.SetAttributeValue("droppedEvents", Convert.ToInt64(r.GetValue(0), CultureInfo.InvariantCulture));
                    root.SetAttributeValue("droppedBuffers", Convert.ToInt64(r.GetValue(1), CultureInfo.InvariantCulture));
                }
                await Admission.Execute(oracle, $"ALTER EVENT SESSION [{name}] ON SERVER STATE=STOP;", deadline.Token);
                started = false;
                using var read = new SqlCommand("SELECT file_name,file_offset,event_data FROM sys.fn_xe_file_target_read_file(@path,NULL,NULL,NULL);", oracle) { CommandTimeout = 30 };
                read.Parameters.AddWithValue("@path", Target + "*.xel");
                using var rows = await read.ExecuteReaderAsync(deadline.Token);
                while (await rows.ReadAsync(deadline.Token))
                    root.Add(new XElement("record", new XAttribute("file", rows.GetString(0)), new XAttribute("offset", rows.GetInt64(1)), XElement.Parse(rows.GetString(2))));
                return root;
            }
            finally
            {
                var output = directory ?? EvidenceDirectory;
                Directory.CreateDirectory(output);
                root.Save(System.IO.Path.Combine(output, file + ".xml"));
            }
        }
        public async ValueTask DisposeAsync()
        {
            try { if (started) await Stop(); }
            finally { if (created) await Admission.Execute(oracle, $"DROP EVENT SESSION [{name}] ON SERVER;", CancellationToken.None); }
        }
    }

    private static object SqlStats(XElement capture, string app, int probes, int raw, int writes)
    {
        Assert.Equal("0", (string?)capture.Attribute("droppedEvents"));
        Assert.Equal("0", (string?)capture.Attribute("droppedBuffers"));
        string? Value(XElement e, string type, string name) => e.Elements(type).SingleOrDefault(x => (string?)x.Attribute("name") == name)?.Element("value")?.Value;
        var events = capture.Descendants("event").ToArray();
        Assert.NotEmpty(events);
        Assert.All(events, e => Assert.Equal(app, Value(e, "action", "client_app_name")));
        var seq = events.Select(e => Value(e, "action", "event_sequence")).ToArray();
        Assert.DoesNotContain(seq, s => string.IsNullOrEmpty(s));
        Assert.Equal(seq.Length, seq.Distinct().Count());
        var samples = events.Select(e =>
        {
            var sql = (Value(e, "data", "statement") ?? Value(e, "data", "batch_text") ?? "").Replace("[", "").Replace("]", "");
            var kind = Regex.IsMatch(sql, @"\bUPDATE\s+(?:dbo\.)?Warehouses\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? "writer"
                : sql.Contains("CatalogLookupGeneration", StringComparison.OrdinalIgnoreCase) ? "probe"
                : Regex.IsMatch(sql, @"\bFROM\s+(?:dbo\.)?Warehouses\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? "warehouse"
                : sql.Contains("WebAuthSessions", StringComparison.OrdinalIgnoreCase) ? "session"
                : Regex.IsMatch(sql, @"\b(?:Users|UserPermissions|RolePermissions|UserRoles|Roles|SystemSecuritySettings)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? "security"
                : "other";
            return new { kind, cpuUs = long.Parse(Value(e, "data", "cpu_time") ?? "0", CultureInfo.InvariantCulture),
                logicalReads = long.Parse(Value(e, "data", "logical_reads") ?? "0", CultureInfo.InvariantCulture) };
        }).ToArray();
        Assert.Equal(probes, samples.Count(x => x.kind == "probe"));
        Assert.Equal(raw, samples.Count(x => x.kind == "warehouse"));
        Assert.Equal(writes, samples.Count(x => x.kind == "writer"));
        return samples.GroupBy(x => x.kind).Select(g => new { kind = g.Key, count = g.Count(), cpuUs = g.Sum(x => x.cpuUs), logicalReads = g.Sum(x => x.logicalReads) }).ToArray();
    }

    private static Task<long> Generation(SqlConnection db, bool product) => Admission.Scalar<long>(db,
        product ? "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';" :
            "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='warehouses';", Token);

    [Fact]
    public Task ThreeRotatedRoundsAndNativeSqlReceipts() => RunBenchmark(workload: false);

    [Fact]
    public Task WorkloadQualificationAndIncrementalWarehouseBenefit() => RunBenchmark(workload: true);

    private static async Task RunBenchmark(bool workload)
    {
        var runtime = Admission.Connection("MYDMSVN_CACHE02B2_PERF21_RUNTIME_SQL", Database, "cache02b2_runtime", pooling: true);
        await using var oracle = new SqlConnection(Admission.Connection("MYDMSVN_CACHE02B2_PERF21_SQL", Database, "sa"));
        await oracle.OpenAsync(Token);
        Assert.Equal(21, await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.SchemaVersions;", Token));
        Assert.Equal(40, await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.Warehouses WHERE Code LIKE N'B2-W%';", Token));
        var username = "c02b3-" + Guid.NewGuid().ToString("N")[..16];
        var session = Guid.NewGuid();
        using var seed = new SqlCommand(@"DECLARE @id TABLE(UserId int);
INSERT dbo.Users(Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm)
OUTPUT INSERTED.UserId INTO @id VALUES(@name,UPPER(@name),@name,N'Local',N'test',N'test',N'test');
DECLARE @actor int=(SELECT UserId FROM @id);
INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES(@actor,N'Catalog.Products.Read',1),(@actor,N'Catalog.Warehouses.Read',1);
INSERT dbo.WebAuthSessions(SessionId,UserId,CreatedAtUtc,AbsoluteExpiresAtUtc,IdleExpiresAtUtc)
VALUES(@session,@actor,SYSUTCDATETIME(),DATEADD(hour,2,SYSUTCDATETIME()),DATEADD(hour,1,SYSUTCDATETIME()));
SELECT @actor;", oracle);
        seed.Parameters.AddWithValue("@name", username);
        seed.Parameters.AddWithValue("@session", session);
        var actor = Assert.IsType<int>(await seed.ExecuteScalarAsync(Token));
        var user = CurrentUser.Authenticated(actor, username, username, true);

        var oldName = await Admission.Scalar<string>(oracle, "SELECT Name FROM dbo.Warehouses WHERE Code=N'B2-W040';", Token);
        try
        {
            await Admission.Execute(oracle, "INSERT dbo.Products(Code,Name,Unit) VALUES(N'Z-B3-BENCH',N'Outside first row',N'EA');", Token);
            var w = await Oracle(oracle, false, 25, null);
            var p = await Oracle(oracle, true, 1, null);
            var searched = await Oracle(oracle, false, 25, "B2-W00");
            Assert.Equal(25, w.Length);
            Assert.Single(p);
            Assert.NotEmpty(searched);
            Assert.DoesNotContain(w, row => row.Code == "B2-W040");
            Assert.DoesNotContain(p, row => row.Code == "Z-B3-BENCH");
            if (workload)
            {
                await QualifyWorkloads(runtime, oracle, user, session, w, p);
                return;
            }
            // Separate clean timing modes from XE diagnostics; paired off/on
            // churn uses the same 20 deterministic commits outside returned rows.
            var modes = new[] { "off", "cold", "warm", "searched", "mixed-off", "mixed-on", "off-xe", "warm-xe" };
            for (var round = 1; round <= 3; round++)
            {
                var rotation = (round - 1) * 3 % modes.Length;
                var ordered = modes.Skip(rotation).Concat(modes.Take(rotation)).ToArray();
                if (round == 2) Array.Reverse(ordered);
                foreach (var mode in ordered)
                {
                    var mixed = mode.StartsWith("mixed-", StringComparison.Ordinal);
                    var traced = mode.EndsWith("-xe", StringComparison.Ordinal);
                    var app = "cache02b3_" + Guid.NewGuid().ToString("N");
                    var connection = new SqlConnectionStringBuilder(runtime) { ApplicationName = app }.ConnectionString;
                    var counts = new Counts();
                    await using var host = await LiveFixture.StartAsync(realSql: (connection, user, session), web45Enabled: true,
                        catalogRowVersion: true, configureRealSql: Configure(connection, mode, counts));
                    for (var i = 0; i < 3; i++)
                    {
                        await Read(host, false, 25, null, w);
                        if (mixed) await Read(host, true, 1, null, p);
                    }
                    counts.Reset();
                    var w0 = await Generation(oracle, false);
                    var p0 = await Generation(oracle, true);
                    var samples = new List<double>();
                    var writers = new List<double>();
                    var file = "round" + round + "-" + mode;
                    await using var writer = new SqlConnection(connection);
                    if (mixed) await writer.OpenAsync(Token);
                    var gc = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };
                    var bytes = GC.GetTotalAllocatedBytes();
                    var heap = GC.GetTotalMemory(false);
                    await using var trace = new Trace(oracle, app, file);
                    if (traced) await trace.Start();
                    XElement? capture = null;
                    try
                    {
                        for (var i = 0; i < N; i++)
                        {
                            if (mixed && i % 10 == 0)
                            {
                                var product = i % 20 != 0;
                                using var command = new SqlCommand(product ?
                                    "UPDATE dbo.Products SET Name=@name WHERE Code=N'Z-B3-BENCH';" :
                                    "UPDATE dbo.Warehouses SET Name=@name WHERE Code=N'B2-W040';", writer) { CommandTimeout = 15 };
                                command.Parameters.AddWithValue("@name", "B3 " + round + " " + mode + " " + i);
                                var start = Stopwatch.GetTimestamp();
                                Assert.Equal(1, await command.ExecuteNonQueryAsync(Token));
                                writers.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                            }
                            var useProduct = mixed && i % 2 != 0;
                            var search = mode == "searched" ? "B2-W00" : null;
                            samples.Add(await Read(host, useProduct, useProduct ? 1 : 25, search, useProduct ? p : search != null ? searched : w));
                        }
                    }
                    finally
                    {
                        if (traced) capture = await trace.Stop();
                        Save(file + ".json", new { schema = 21, round, mode, app, pooling = true, traceEnabled = traced,
                            count = samples.Count, expectedCount = N, samples, writers, probes = counts.Probe, raw = counts.Raw,
                            w0, p0, w1 = await Generation(oracle, false), p1 = await Generation(oracle, true),
                            allocations = GC.GetTotalAllocatedBytes() - bytes, heapDelta = GC.GetTotalMemory(false) - heap,
                            gc = Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - gc[i]).ToArray() });
                    }
                    var expectedProbes = mode switch { "cold" => 2 * N, "warm" or "warm-xe" => N, "mixed-on" => N + 20, _ => 0 };
                    var expectedRaw = mode switch { "warm" or "warm-xe" => 0, "mixed-on" => 20, _ => N };
                    Assert.Equal(N, samples.Count);
                    Assert.Equal(expectedProbes, counts.Probe);
                    Assert.Equal(expectedRaw, counts.Raw);
                    Assert.Equal(mixed ? 20 : 0, writers.Count);
                    Assert.Equal(w0 + (mixed ? 10 : 0), await Generation(oracle, false));
                    Assert.Equal(p0 + (mixed ? 10 : 0), await Generation(oracle, true));
                    if (traced) Save(file + "-sql.json", SqlStats(capture!, app, expectedProbes, expectedRaw, 0));
                    using var poolKey = new SqlConnection(connection);
                    SqlConnection.ClearPool(poolKey);
                }
            }
        }
        finally
        {
            // Restore only the synthetic benchmark rows and actor in this disposable database.
            await Admission.Execute(oracle, "DELETE dbo.Products WHERE Code=N'Z-B3-BENCH';", CancellationToken.None);
            using (var restore = new SqlCommand("UPDATE dbo.Warehouses SET Name=@name WHERE Code=N'B2-W040';", oracle))
            {
                restore.Parameters.AddWithValue("@name", oldName);
                await restore.ExecuteNonQueryAsync(CancellationToken.None);
            }
            using var cleanup = new SqlCommand(@"DELETE dbo.WebAuthSessions WHERE SessionId=@session;
DELETE dbo.UserPermissions WHERE UserId=@actor; DELETE dbo.Users WHERE UserId=@actor;", oracle);
            cleanup.Parameters.AddWithValue("@session", session);
            cleanup.Parameters.AddWithValue("@actor", actor);
            await cleanup.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    private sealed record LookupSample(int index, string family, double ms);
    private sealed record WriterSample(int index, string family, double ms, long wBefore, long wAfter, long pBefore, long pAfter);
    private const int WorkloadN = 2000;
    private static string WorkloadDirectory => System.IO.Path.Combine(
        Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? throw new InvalidOperationException("CI workspace required."),
        "cache02b3-workload");

    // 60 untraced timing blocks, then 20 dedicated XE diagnostics. Do not
    // conflate the two. Writer commits are sequential, outside returned pages.
    private static async Task QualifyWorkloads(string runtime, SqlConnection oracle, CurrentUser user, Guid session,
        CatalogLookupDto[] warehouses, CatalogLookupDto[] products)
    {
        var rates = new[] { 0, 1, 10, 50, 100 }; // per mille of total reads
        var sequence = 0;
        for (var round = 1; round <= 4; round++)
        {
            var traced = round == 4;
            for (var scopeOffset = 0; scopeOffset < 2; scopeOffset++)
            {
                var mixed = (scopeOffset + round - 1) % 2 == 1;
                var scope = mixed ? "mixed" : "warehouse";
                for (var rateOffset = 0; rateOffset < rates.Length; rateOffset++)
                {
                    var rateIndex = (rateOffset + round - 1) % rates.Length;
                    var rate = rates[rateIndex];
                    var writes = WorkloadN * rate / 1000;
                    var onFirst = (round + rateIndex + (mixed ? 1 : 0)) % 2 == 0;
                    foreach (var on in new[] { onFirst, !onFirst })
                    {
                        var families = mixed ? (on ? "products,warehouses" : "products") : (on ? "warehouses" : "");
                        var mode = on ? "on" : "off";
                        var file = $"round{round}-{scope}-{rate}-{mode}";
                        var app = "cache02b3w_" + Guid.NewGuid().ToString("N");
                        var connection = new SqlConnectionStringBuilder(runtime) { ApplicationName = app }.ConnectionString;
                        var writerConnection = new SqlConnectionStringBuilder(runtime) { ApplicationName = app + "_writer" }.ConnectionString;
                        var counts = new Counts();
                        await using var host = await LiveFixture.StartAsync(realSql: (connection, user, session), web45Enabled: true,
                            catalogRowVersion: true, configureRealSql: Configure(connection, "workload", counts, families));
                        for (var warmup = 0; warmup < 3; warmup++)
                        {
                            await Read(host, false, 25, null, warehouses);
                            if (mixed) await Read(host, true, 1, null, products);
                        }
                        counts.Reset();
                        var w0 = await Generation(oracle, false);
                        var p0 = await Generation(oracle, true);
                        long? w1 = null, p1 = null;
                        var samples = new List<LookupSample>(WorkloadN);
                        var writers = new List<WriterSample>(writes);
                        await using var writer = new SqlConnection(writerConnection);
                        if (writes > 0) await writer.OpenAsync(Token);
                        await using var trace = new Trace(oracle, app, file, WorkloadDirectory);
                        if (traced) await trace.Start();
                        var gc = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
                        var bytes = GC.GetTotalAllocatedBytes();
                        var heap = GC.GetTotalMemory(false);
                        var started = Stopwatch.GetTimestamp();
                        var complete = false;
                        try
                        {
                            for (var i = 0; i < WorkloadN; i++)
                            {
                                if (writes > 0 && i % (WorkloadN / writes) == 0)
                                {
                                    var productWrite = mixed && writers.Count % 2 == 1;
                                    var wb = await Generation(oracle, false);
                                    var pb = await Generation(oracle, true);
                                    using var command = new SqlCommand(productWrite ?
                                        "UPDATE dbo.Products SET Name=@name WHERE Code=N'Z-B3-BENCH';" :
                                        "UPDATE dbo.Warehouses SET Name=@name WHERE Code=N'B2-W040';", writer) { CommandTimeout = 15 };
                                    command.Parameters.AddWithValue("@name", "B3 workload " + Guid.NewGuid().ToString("N"));
                                    var start = Stopwatch.GetTimestamp();
                                    var affected = await command.ExecuteNonQueryAsync(Token);
                                    var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                                    var wa = await Generation(oracle, false);
                                    var pa = await Generation(oracle, true);
                                    writers.Add(new(i, productWrite ? "products" : "warehouses", ms, wb, wa, pb, pa));
                                    Assert.Equal(1, affected);
                                    Assert.Equal(wb + (productWrite ? 0 : 1), wa);
                                    Assert.Equal(pb + (productWrite ? 1 : 0), pa);
                                }
                                var product = mixed && i % 2 != 0;
                                var msRead = await Read(host, product, product ? 1 : 25, null, product ? products : warehouses);
                                samples.Add(new(i, product ? "products" : "warehouses", msRead));
                            }
                            complete = true;
                        }
                        finally
                        {
                            // Preserve completed observations even if an assertion
                            // or trace/marker read fails; a partial block cannot pass.
                            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                            var allocations = GC.GetTotalAllocatedBytes() - bytes;
                            var heapDelta = GC.GetTotalMemory(false) - heap;
                            var collections = Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - gc[i]).ToArray();
                            try
                            {
                                if (traced) await trace.Stop();
                                w1 = await Generation(oracle, false);
                                p1 = await Generation(oracle, true);
                            }
                            finally
                            {
                                Directory.CreateDirectory(WorkloadDirectory);
                                File.WriteAllText(System.IO.Path.Combine(WorkloadDirectory, file + ".json"),
                                    JsonSerializer.Serialize(new { schema = 21, round, sequence, scope, ratePerMille = rate, mode,
                                        families, app, pooling = true, traceEnabled = traced, complete, expectedCount = WorkloadN,
                                        samples, writers, w0, w1, p0, p1, elapsedMs, allocations, heapDelta, gc = collections,
                                        warehouseProbes = counts.WarehouseProbe, productProbes = counts.ProductProbe,
                                        warehouseRaw = counts.WarehouseRaw, productRaw = counts.ProductRaw },
                                        new JsonSerializerOptions { WriteIndented = true }));
                            }
                        }
                        var wReads = mixed ? WorkloadN / 2 : WorkloadN;
                        var pReads = mixed ? WorkloadN / 2 : 0;
                        var wWrites = mixed ? writes / 2 : writes;
                        var pWrites = mixed ? writes / 2 : 0;
                        Assert.Equal(WorkloadN, samples.Count);
                        Assert.Equal(writes, writers.Count);
                        Assert.Equal(w0 + wWrites, w1!.Value);
                        Assert.Equal(p0 + pWrites, p1!.Value);
                        Assert.Equal(on ? wReads + wWrites : 0, counts.WarehouseProbe);
                        Assert.Equal(on ? wWrites : wReads, counts.WarehouseRaw);
                        Assert.Equal(mixed ? pReads + pWrites : 0, counts.ProductProbe);
                        Assert.Equal(mixed ? pWrites : 0, counts.ProductRaw);
                        sequence++;
                        using var poolKey = new SqlConnection(connection);
                        SqlConnection.ClearPool(poolKey);
                        using var writerPoolKey = new SqlConnection(writerConnection);
                        SqlConnection.ClearPool(writerPoolKey);
                    }
                }
            }
        }
        Assert.Equal(80, sequence);
    }
}
