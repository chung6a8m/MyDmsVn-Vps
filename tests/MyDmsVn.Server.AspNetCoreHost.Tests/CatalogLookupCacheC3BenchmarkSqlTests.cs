using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Security.Cryptography;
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

// Actual restricted primary SQL2022 and native generated HTTP handlers.
// Separate untraced timing from raw XE diagnostic blocks. Writes are committed
// immediately before selected Customer reads, outside the returned active pages;
// this is not a concurrent lock-latency benchmark (C3 correctness covers races).
[Collection("MasterWriteSql")]
public sealed class CatalogLookupCacheC3BenchmarkSqlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const int WorkloadN = 2000, FocusN = 200;
    private const string Database = "MyDmsVnVps07bCiCache02C2Candidate";
    private static readonly CatalogLookupFamily[] Families = [CatalogLookupFamily.Products, CatalogLookupFamily.Warehouses, CatalogLookupFamily.Customers];
    private static readonly string[] Tables = ["Products", "Warehouses", "Customers"];
    private static readonly string[] Ids = ["ProductId", "WarehouseId", "CustomerId"];
    private sealed class Counts
    {
        internal readonly int[] Probe = new int[3], Raw = new int[3];
        internal void Reset() { Array.Clear(Probe); Array.Clear(Raw); }
    }
    private sealed class Reader(string connection, Counts counts) : ICatalogLookupGenerationReader
    {
        private readonly SqlCatalogLookupGenerationReader inner = new(connection);
        public Task<long> ReadCurrentAsync(CatalogLookupFamily family, CancellationToken token)
        {
            Interlocked.Increment(ref counts.Probe[(int)family]);
            return inner.ReadCurrentAsync(family, token);
        }
    }
    private sealed class RawProduct(IProductQueryService inner, Counts counts) : IProductQueryService
    {
        public Task<PagedResult<ProductDto>> ListAsync(CatalogListRequest request, CancellationToken token) => inner.ListAsync(request, token);
        public Task<ProductDto?> GetByIdAsync(int id, CancellationToken token) => inner.GetByIdAsync(id, token);
        public Task<IReadOnlyList<CatalogLookupDto>> LookupAsync(CatalogLookupRequest request, CancellationToken token)
        {
            Interlocked.Increment(ref counts.Raw[(int)CatalogLookupFamily.Products]);
            return inner.LookupAsync(request, token);
        }
    }
    private sealed class RawWarehouse(IWarehouseQueryService inner, Counts counts) : IWarehouseQueryService
    {
        public Task<PagedResult<WarehouseDto>> ListAsync(CatalogListRequest request, CancellationToken token) => inner.ListAsync(request, token);
        public Task<WarehouseDto?> GetByIdAsync(int id, CancellationToken token) => inner.GetByIdAsync(id, token);
        public Task<IReadOnlyList<CatalogLookupDto>> LookupAsync(CatalogLookupRequest request, CancellationToken token)
        {
            Interlocked.Increment(ref counts.Raw[(int)CatalogLookupFamily.Warehouses]);
            return inner.LookupAsync(request, token);
        }
    }
    private sealed class RawCustomer(ICustomerQueryService inner, Counts counts) : ICustomerQueryService
    {
        public Task<PagedResult<CustomerDto>> ListAsync(CatalogListRequest request, CancellationToken token) => inner.ListAsync(request, token);
        public Task<CustomerDto?> GetByIdAsync(int id, CancellationToken token) => inner.GetByIdAsync(id, token);
        public Task<IReadOnlyList<CatalogLookupDto>> LookupAsync(CatalogLookupRequest request, CancellationToken token)
        {
            Interlocked.Increment(ref counts.Raw[(int)CatalogLookupFamily.Customers]);
            return inner.LookupAsync(request, token);
        }
    }

    private static Action<IServiceCollection> Configure(string connection, string selected, bool cold, Counts counts) => services =>
    {
        var options = new CatalogLookupCacheOptions(selected != "", families: selected == "" ? "products" : selected);
        if (options.Enabled)
        {
            services.AddCatalogLookupMemoryCache(options, connection, o => new NativeCatalogLookupCacheStorage(o));
            services.Replace(ServiceDescriptor.Singleton<ICatalogLookupGenerationReader>(_ => new Reader(connection, counts)));
            if (cold)
            {
                services.Replace(ServiceDescriptor.Scoped<CatalogLookupMemoryCache>(_ => new(options, new NativeCatalogLookupCacheStorage(options))));
                services.Replace(ServiceDescriptor.Scoped<CatalogLookupQueryCache>(p => new(new(options),
                    p.GetRequiredService<ICatalogLookupGenerationReader>(), p.GetRequiredService<CatalogLookupMemoryCache>())));
            }
        }
        services.AddScoped<SqlProductQueryService>();
        services.Replace(ServiceDescriptor.Scoped<IProductQueryService>(p =>
            options.Includes(CatalogLookupFamily.Products) && options.Enabled
                ? new CachedProductQueryService(new RawProduct(p.GetRequiredService<SqlProductQueryService>(), counts), p.GetRequiredService<CatalogLookupQueryCache>())
                : new RawProduct(p.GetRequiredService<SqlProductQueryService>(), counts)));
        services.AddScoped<SqlWarehouseQueryService>();
        services.Replace(ServiceDescriptor.Scoped<IWarehouseQueryService>(p =>
            options.Includes(CatalogLookupFamily.Warehouses) && options.Enabled
                ? new CachedWarehouseQueryService(new RawWarehouse(p.GetRequiredService<SqlWarehouseQueryService>(), counts), p.GetRequiredService<CatalogLookupQueryCache>())
                : new RawWarehouse(p.GetRequiredService<SqlWarehouseQueryService>(), counts)));
        services.AddScoped<SqlCustomerQueryService>();
        services.Replace(ServiceDescriptor.Scoped<ICustomerQueryService>(p =>
            options.Includes(CatalogLookupFamily.Customers) && options.Enabled
                ? new CachedCustomerQueryService(new RawCustomer(p.GetRequiredService<SqlCustomerQueryService>(), counts), p.GetRequiredService<CatalogLookupQueryCache>())
                : new RawCustomer(p.GetRequiredService<SqlCustomerQueryService>(), counts)));
    };

    private static async Task<CatalogLookupDto[]> Oracle(SqlConnection db, int family, int limit, string? search)
    {
        using var command = new SqlCommand($@"SELECT TOP (@limit) {Ids[family]},Code,Name,IsActive
FROM dbo.{Tables[family]} WHERE IsActive=1 AND (@search IS NULL OR CHARINDEX(@search,Code)>0 OR CHARINDEX(@search,Name)>0)
ORDER BY Code,{Ids[family]};", db) { CommandTimeout = 15 };
        command.Parameters.Add("@limit", System.Data.SqlDbType.Int).Value = limit;
        command.Parameters.Add("@search", System.Data.SqlDbType.NVarChar, 256).Value = (object?)search ?? DBNull.Value;
        using var r = await command.ExecuteReaderAsync(Token);
        var rows = new List<CatalogLookupDto>();
        while (await r.ReadAsync(Token)) rows.Add(new(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetBoolean(3)));
        return rows.ToArray();
    }
    private static string Fingerprint(CatalogLookupDto[] rows) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(rows)));
    private sealed record Sample(int index, string family, double ms, string fingerprint);
    private sealed record WriteSample(int index, double ms, long[] before, long[] after);
    private static async Task<Sample> Read(LiveFixture host, int index, int family, int limit, string? search, CatalogLookupDto[] expected)
    {
        var path = "/api/v1/catalog/" + Families[family].Token() + "/lookup?limit=" + limit.ToString(CultureInfo.InvariantCulture)
            + (search == null ? "" : "&search=" + Uri.EscapeDataString(search));
        var start = Stopwatch.GetTimestamp();
        using var response = await host.SendAsync("GET", path, null);
        var body = await response.Content.ReadAsStringAsync(Token);
        var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(body);
        var rows = json.RootElement.GetProperty("data").EnumerateArray().Select(r =>
            new CatalogLookupDto(r.GetProperty("id").GetInt32(), r.GetProperty("code").GetString()!,
                r.GetProperty("name").GetString()!, r.GetProperty("isActive").GetBoolean())).ToArray();
        Assert.Equal(expected.Select(r => (r.Id, r.Code, r.Name, r.IsActive)).ToArray(),
            rows.Select(r => (r.Id, r.Code, r.Name, r.IsActive)).ToArray());
        return new(index, Families[family].Token(), ms, Fingerprint(rows));
    }

    private static string EvidenceDirectory => Path.Combine(
        Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? throw new InvalidOperationException("CI workspace required."), "cache02c3", "benchmark");
    private static void Save(string file, object data)
    {
        Directory.CreateDirectory(EvidenceDirectory);
        File.WriteAllText(Path.Combine(EvidenceDirectory, file + ".json"), JsonSerializer.Serialize(data,
            new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }
    private sealed class Trace(SqlConnection oracle, string app, string file, string? directory = null) : IAsyncDisposable
    {
        private readonly string name = "c02c3_" + Guid.NewGuid().ToString("N");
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


    private static async Task<long[]> Markers(SqlConnection db)
    {
        var result = new long[3];
        for (var i = 0; i < 3; i++)
            result[i] = await Admission.Scalar<long>(db, "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='" + Families[i].Token() + "';", Token);
        return result;
    }

    [Fact]
    public Task FocusedOffColdWarmSearchAndOversize() => Run(focused: true);

    [Fact]
    public Task CustomerAndIncrementalMixedFamilyWorkloads() => Run(focused: false);

    private static async Task Run(bool focused)
    {
        var runtime = Admission.Connection("MYDMSVN_CACHE02C2_CANDIDATE_RUNTIME_SQL", Database, "cache02c2_runtime", pooling: true);
        await using var oracle = new SqlConnection(Admission.Connection("MYDMSVN_CACHE02C2_CANDIDATE_SQL", Database, "sa"));
        await oracle.OpenAsync(Token);
        Assert.Equal(22, await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.SchemaVersions;", Token));
        Assert.Equal(500, await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.Customers WHERE Code LIKE N'C2-[0-9]%';", Token));
        Assert.Equal(0, await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.Customers WHERE Code=N'C2-500' AND IsActive=1;", Token));
        var username = "c02c3-" + Guid.NewGuid().ToString("N")[..16];
        var session = Guid.NewGuid();
        using var seed = new SqlCommand(@"DECLARE @id TABLE(UserId int);
INSERT dbo.Users(Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm)
OUTPUT INSERTED.UserId INTO @id VALUES(@name,UPPER(@name),@name,N'Local',N'test',N'test',N'test');
DECLARE @actor int=(SELECT UserId FROM @id);
INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES(@actor,N'Catalog.Products.Read',1),(@actor,N'Catalog.Warehouses.Read',1),(@actor,N'Catalog.Customers.Read',1);
INSERT dbo.WebAuthSessions(SessionId,UserId,CreatedAtUtc,AbsoluteExpiresAtUtc,IdleExpiresAtUtc)
VALUES(@session,@actor,SYSUTCDATETIME(),DATEADD(hour,2,SYSUTCDATETIME()),DATEADD(hour,1,SYSUTCDATETIME()));
SELECT @actor;", oracle);
        seed.Parameters.AddWithValue("@name", username);
        seed.Parameters.AddWithValue("@session", session);
        var actor = Assert.IsType<int>(await seed.ExecuteScalarAsync(Token));
        var user = CurrentUser.Authenticated(actor, username, username, true);
        var oldName = await Admission.Scalar<string>(oracle, "SELECT Name FROM dbo.Customers WHERE Code=N'C2-500';", Token);
        try
        {
            await Admission.Execute(oracle, @"WITH n AS (SELECT TOP (40) ROW_NUMBER() OVER(ORDER BY (SELECT NULL)) i FROM sys.all_objects)
INSERT dbo.Products(Code,Name,Unit) SELECT CONCAT(N'C3-P',RIGHT(CONCAT('000',i),3)),CONCAT(N'Product ',i),N'EA' FROM n;
WITH n AS (SELECT TOP (40) ROW_NUMBER() OVER(ORDER BY (SELECT NULL)) i FROM sys.all_objects)
INSERT dbo.Warehouses(Code,Name) SELECT CONCAT(N'C3-W',RIGHT(CONCAT('000',i),3)),CONCAT(N'Warehouse ',i) FROM n;", Token);
            if (focused)
            {
                var modes = new[] { "off25", "cold25", "warm25", "off200", "cold200", "warm200",
                    "search-off", "search-on", "off200-xe", "warm200-xe", "oversize-off", "oversize-on" };
                for (var round = 1; round <= 3; round++)
                {
                    var rotation = (round - 1) * 5 % modes.Length;
                    var ordered = modes.Skip(rotation).Concat(modes.Take(rotation)).ToArray();
                    if (round == 2) Array.Reverse(ordered);
                    foreach (var mode in ordered)
                    {
                        var oversize = mode.StartsWith("oversize-", StringComparison.Ordinal);
                        if (oversize)
                            await Admission.Execute(oracle, @"SELECT CustomerId,Name INTO #c3_names FROM dbo.Customers WHERE IsActive=1;
UPDATE dbo.Customers SET Name=REPLICATE(N'X',256) WHERE IsActive=1;", Token);
                        try
                        {
                            var selected = mode.StartsWith("off", StringComparison.Ordinal) || mode.EndsWith("-off", StringComparison.Ordinal) ? "" : "customers";
                            await Block(runtime, oracle, user, session, round, "focused", mode, 0, selected,
                                mixed: false, cold: mode.StartsWith("cold", StringComparison.Ordinal),
                                traced: mode.EndsWith("-xe", StringComparison.Ordinal), oversize: oversize,
                                limit: mode.Contains("200", StringComparison.Ordinal) || oversize ? 200 : 25,
                                search: mode.StartsWith("search-", StringComparison.Ordinal) ? "C2-00" : null, count: FocusN);
                        }
                        finally
                        {
                            if (oversize) await Admission.Execute(oracle, @"UPDATE c SET Name=n.Name FROM dbo.Customers c JOIN #c3_names n ON n.CustomerId=c.CustomerId;
DROP TABLE #c3_names;", CancellationToken.None);
                        }
                    }
                }
            }
            else
            {
                var rates = new[] { 0, 1, 10, 50, 100 };
                for (var round = 1; round <= 4; round++)
                    for (var s = 0; s < 2; s++)
                    {
                        var mixed = (s + round - 1) % 2 == 1;
                        for (var k = 0; k < rates.Length; k++)
                        {
                            var rateIndex = (k + round - 1) % rates.Length;
                            var rate = rates[rateIndex];
                            var onFirst = (round + rateIndex + (mixed ? 1 : 0)) % 2 == 0;
                            foreach (var on in new[] { onFirst, !onFirst })
                                await Block(runtime, oracle, user, session, round, mixed ? "mixed" : "customer",
                                    on ? "on" : "off", rate, mixed ? (on ? "products,warehouses,customers" : "products,warehouses") : (on ? "customers" : ""),
                                    mixed, cold: false, traced: round == 4, oversize: false, limit: 25, search: null, count: WorkloadN);
                        }
                    }
            }
        }
        finally
        {
            await Admission.Execute(oracle, "DELETE dbo.Products WHERE Code LIKE N'C3-P[0-9]%'; DELETE dbo.Warehouses WHERE Code LIKE N'C3-W[0-9]%';", CancellationToken.None);
            using var restore = new SqlCommand("UPDATE dbo.Customers SET Name=@name WHERE Code=N'C2-500';", oracle);
            restore.Parameters.AddWithValue("@name", oldName);
            await restore.ExecuteNonQueryAsync(CancellationToken.None);
            using var cleanup = new SqlCommand(@"DELETE dbo.WebAuthSessions WHERE SessionId=@session;
DELETE dbo.UserPermissions WHERE UserId=@actor; DELETE dbo.Users WHERE UserId=@actor;", oracle);
            cleanup.Parameters.AddWithValue("@session", session);
            cleanup.Parameters.AddWithValue("@actor", actor);
            await cleanup.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    private static async Task Block(string runtime, SqlConnection oracle, CurrentUser user, Guid session,
        int round, string scope, string mode, int rate, string selected, bool mixed, bool cold, bool traced, bool oversize,
        int limit, string? search, int count)
    {
        var file = $"r{round}-{scope}-{rate}-{mode}";
        var app = "cache02c3_" + Guid.NewGuid().ToString("N");
        var connection = new SqlConnectionStringBuilder(runtime) { ApplicationName = app }.ConnectionString;
        var writerConnection = new SqlConnectionStringBuilder(runtime) { ApplicationName = app + "_writer" }.ConnectionString;
        var counts = new Counts();
        var expected = new CatalogLookupDto[3][];
        for (var f = 0; f < 3; f++)
            expected[f] = await Oracle(oracle, f, limit, f == 2 ? search : null);
        Assert.NotEmpty(expected[2]);
        if (mixed) { Assert.Equal(25, expected[0].Length); Assert.Equal(25, expected[1].Length); }
        Assert.DoesNotContain(expected[2], r => r.Code == "C2-500");
        var options = new CatalogLookupCacheOptions(selected != "", families: selected == "" ? "products" : selected);
        var key = new CatalogLookupMemoryCache.Key(Guid.Empty, CatalogLookupFamily.Customers, 0, null, limit, 1);
        var accounted = CatalogLookupMemoryCache.AccountedSize(key, new CatalogLookupSnapshot(expected[2]));
        if (oversize) Assert.True(accounted > CatalogLookupMemoryCache.MaxEntryBytes);
        else Assert.InRange(accounted, 1, CatalogLookupMemoryCache.MaxEntryBytes);
        await using var host = await LiveFixture.StartAsync(realSql: (connection, user, session), web45Enabled: true,
            catalogRowVersion: true, configureRealSql: Configure(connection, selected, cold, counts));
        for (var i = 0; i < 3; i++)
        {
            await Read(host, i, 2, limit, search, expected[2]);
            if (mixed)
            {
                await Read(host, i, 0, limit, null, expected[0]);
                await Read(host, i, 1, limit, null, expected[1]);
            }
        }
        counts.Reset();
        var before = await Markers(oracle);
        var after = Array.Empty<long>();
        var samples = new List<Sample>(count);
        var writes = count * rate / 1000;
        var writers = new List<WriteSample>(writes);
        await using var writer = new SqlConnection(writerConnection);
        if (writes > 0) await writer.OpenAsync(Token);
        await using var trace = new Trace(oracle, app, file);
        if (traced) await trace.Start();
        var gc = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
        var allocation = GC.GetTotalAllocatedBytes();
        var heap = GC.GetTotalMemory(false);
        var started = Stopwatch.GetTimestamp();
        var complete = false;
        try
        {
            for (var i = 0; i < count; i++)
            {
                if (writes > 0 && i % (count / writes) == 0)
                {
                    var g0 = await Markers(oracle);
                    using var cmd = new SqlCommand("UPDATE dbo.Customers SET Name=@name WHERE Code=N'C2-500';", writer) { CommandTimeout = 15 };
                    cmd.Parameters.AddWithValue("@name", "C3 workload " + Guid.NewGuid().ToString("N"));
                    var start = Stopwatch.GetTimestamp();
                    var affected = await cmd.ExecuteNonQueryAsync(Token);
                    var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    var g1 = await Markers(oracle);
                    writers.Add(new(i, ms, g0, g1));
                    Assert.Equal(1, affected);
                    Assert.Equal(new[] { g0[0], g0[1], g0[2]+1 }, g1);
                }
                var f = !mixed || i % 2 == 0 ? 2 : i % 4 == 1 ? 0 : 1;
                samples.Add(await Read(host, i, f, limit, f == 2 ? search : null, expected[f]));
            }
            complete = true;
        }
        finally
        {
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var allocations = GC.GetTotalAllocatedBytes() - allocation;
            var heapDelta = GC.GetTotalMemory(false) - heap;
            var collections = Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - gc[i]).ToArray();
            try
            {
                if (traced) await trace.Stop();
                after = await Markers(oracle);
            }
            finally
            {
                Save(file, new { schema = 22, round, scope, mode, ratePerMille = rate, selected, cold, traced, oversize, limit, search,
                    count, pooling = true, app, complete, elapsedMs, allocations, heapDelta, gc = collections, accounted,
                    before, after, probes = counts.Probe, raw = counts.Raw,
                    fingerprints = expected.Select(Fingerprint).ToArray(), rowCounts = expected.Select(r => r.Length).ToArray(), samples, writers });
            }
        }
        Assert.Equal(count, samples.Count);
        Assert.Equal(writes, writers.Count);
        Assert.Equal(new[] {before[0],before[1],before[2]+writes}, after);
        var customerReads = mixed ? count / 2 : count;
        var otherReads = mixed ? count / 4 : 0;
        var enabled = options.Enabled && options.Includes(CatalogLookupFamily.Customers) && search == null;
        var expectedCustomerRaw = !enabled || cold || oversize ? customerReads : writes;
        var expectedCustomerProbe = !enabled ? 0 : customerReads + expectedCustomerRaw;
        Assert.Equal(new[] {otherReads,otherReads,expectedCustomerProbe}, counts.Probe);
        Assert.Equal(new[] {0,0,expectedCustomerRaw}, counts.Raw);
        using var pool = new SqlConnection(connection);
        SqlConnection.ClearPool(pool);
        using var writerPool = new SqlConnection(writerConnection);
        SqlConnection.ClearPool(writerPool);
    }
}
