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
public sealed class CatalogLookupCacheBenchmarkSqlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const int N = 200;
    private const string PathPrefix = "/api/v1/catalog/products/lookup?limit=";
    private sealed class Counts
    {
        internal int Probe, Raw;
        internal void Reset() => Probe = Raw = 0;
    }
    private sealed class Reader(string connection, Counts counts) : ICatalogLookupGenerationReader
    {
        private readonly SqlCatalogLookupGenerationReader inner = new(connection);
        public Task<long> ReadCurrentAsync(CatalogLookupFamily family, CancellationToken token)
        {
            Interlocked.Increment(ref counts.Probe);
            return inner.ReadCurrentAsync(family, token);
        }
    }
    private sealed class Raw(IProductQueryService inner, Counts counts) : IProductQueryService
    {
        public Task<PagedResult<ProductDto>> ListAsync(CatalogListRequest request, CancellationToken token) => inner.ListAsync(request, token);
        public Task<ProductDto?> GetByIdAsync(int id, CancellationToken token) => inner.GetByIdAsync(id, token);
        public Task<IReadOnlyList<CatalogLookupDto>> LookupAsync(CatalogLookupRequest request, CancellationToken token)
        {
            Interlocked.Increment(ref counts.Raw);
            return inner.LookupAsync(request, token);
        }
    }
    private static Action<IServiceCollection> Configure(string connection, string mode, Counts counts) => services =>
    {
        services.AddScoped<SqlProductQueryService>();
        if (mode == "off")
        {
            services.Replace(ServiceDescriptor.Scoped<IProductQueryService>(p => new Raw(p.GetRequiredService<SqlProductQueryService>(), counts)));
            return;
        }
        var options = new CatalogLookupCacheOptions(true);
        services.AddCatalogLookupMemoryCache(options, connection, o => new NativeCatalogLookupCacheStorage(o));
        services.Replace(ServiceDescriptor.Singleton<ICatalogLookupGenerationReader>(_ => new Reader(connection, counts)));
        if (mode == "cold")
        {
            services.Replace(ServiceDescriptor.Scoped<CatalogLookupMemoryCache>(_ => new(options, new NativeCatalogLookupCacheStorage(options))));
            services.Replace(ServiceDescriptor.Scoped<CatalogLookupQueryCache>(p => new(new(options),
                p.GetRequiredService<ICatalogLookupGenerationReader>(), p.GetRequiredService<CatalogLookupMemoryCache>())));
        }
        services.Replace(ServiceDescriptor.Scoped<IProductQueryService>(p => new CachedProductQueryService(
            new Raw(p.GetRequiredService<SqlProductQueryService>(), counts), p.GetRequiredService<CatalogLookupQueryCache>())));
    };

    private static async Task<CatalogLookupDto[]> Oracle(SqlConnection db, int limit, string? search)
    {
        using var command = new SqlCommand(@"SELECT TOP (@limit) ProductId,Code,Name,IsActive
FROM dbo.Products WHERE IsActive=1 AND (@search IS NULL OR CHARINDEX(@search,Code)>0 OR CHARINDEX(@search,Name)>0)
ORDER BY Code,ProductId;", db) { CommandTimeout = 15 };
        command.Parameters.Add("@limit", System.Data.SqlDbType.Int).Value = limit;
        command.Parameters.Add("@search", System.Data.SqlDbType.NVarChar, 256).Value = (object?)search ?? DBNull.Value;
        using var r = await command.ExecuteReaderAsync(Token);
        var rows = new List<CatalogLookupDto>();
        while (await r.ReadAsync(Token)) rows.Add(new(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetBoolean(3)));
        return rows.ToArray();
    }

    private static async Task<double> Read(LiveFixture host, int limit, string? search, CatalogLookupDto[] expected)
    {
        var path = PathPrefix + limit.ToString(CultureInfo.InvariantCulture) + (search == null ? "" : "&search=" + Uri.EscapeDataString(search));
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
        Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? throw new InvalidOperationException("CI workspace required."), "cache02a3");
    private static void Save(string file, object data)
    {
        Directory.CreateDirectory(EvidenceDirectory);
        File.WriteAllText(System.IO.Path.Combine(EvidenceDirectory, file), JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed class Trace(SqlConnection oracle, string app, string file) : IAsyncDisposable
    {
        private readonly string name = "c02a3_" + Guid.NewGuid().ToString("N");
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
                Directory.CreateDirectory(EvidenceDirectory);
                root.Save(System.IO.Path.Combine(EvidenceDirectory, file + ".xml"));
            }
        }
        public async ValueTask DisposeAsync()
        {
            try { if (started) await Stop(); }
            finally { if (created) await Admission.Execute(oracle, $"DROP EVENT SESSION [{name}] ON SERVER;", CancellationToken.None); }
        }
    }

    private static object SqlStats(XElement capture, string app, int probes, int raw)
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
            var kind = sql.Contains("CatalogLookupGeneration", StringComparison.OrdinalIgnoreCase) ? "probe"
                : Regex.IsMatch(sql, @"\bFROM\s+(?:dbo\.)?Products\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? "product"
                : sql.Contains("WebAuthSessions", StringComparison.OrdinalIgnoreCase) ? "session"
                : Regex.IsMatch(sql, @"\b(?:Users|UserPermissions|RolePermissions|UserRoles|Roles|SystemSecuritySettings)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? "security"
                : "other";
            return new { kind, cpuUs = long.Parse(Value(e, "data", "cpu_time") ?? "0", CultureInfo.InvariantCulture),
                logicalReads = long.Parse(Value(e, "data", "logical_reads") ?? "0", CultureInfo.InvariantCulture) };
        }).ToArray();
        Assert.Equal(probes, samples.Count(x => x.kind == "probe"));
        Assert.Equal(raw, samples.Count(x => x.kind == "product"));
        return samples.GroupBy(x => x.kind).Select(g => new { kind = g.Key, count = g.Count(), cpuUs = g.Sum(x => x.cpuUs), logicalReads = g.Sum(x => x.logicalReads) }).ToArray();
    }

    [Fact]
    public async Task MeasureThreeRotatedNativeHttpRoundsWithActualSqlEvidence()
    {
        var schema = Environment.GetEnvironmentVariable("MYDMSVN_CACHE02_A3_SCHEMA");
        Assert.True(schema is "19" or "20");
        var runtime = Admission.Connection("MYDMSVN_CACHE02_RUNTIME_SQL", Admission.Upgrade, "cache02_runtime", pooling: true);
        await using var oracle = new SqlConnection(Admission.Connection("MYDMSVN_CACHE02_UPGRADE_SQL", Admission.Upgrade, "sa"));
        await oracle.OpenAsync(Token);
        Assert.Equal(int.Parse(schema!, CultureInfo.InvariantCulture), await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.SchemaVersions;", Token));
        Assert.Equal(250, await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.Products WHERE Code LIKE N'CACHE02-B%';", Token));
        var username = "c02a3-" + Guid.NewGuid().ToString("N")[..16];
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
            var expected = new Dictionary<(int, string?), CatalogLookupDto[]>();
            foreach (var limit in new[] { 25, 50, 100, 200 })
                expected[(limit, null)] = await Oracle(oracle, limit, null);
            Assert.Equal(200, expected[(200, null)].Length);
            var options = new CatalogLookupCacheOptions(true);
            using (var memory = new CatalogLookupMemoryCache(options, new NativeCatalogLookupCacheStorage(options)))
            {
                var key = memory.CreateKey(CatalogLookupFamily.Products, 0, null, 200);
                Assert.True(CatalogLookupMemoryCache.AccountedSize(key, new CatalogLookupSnapshot(expected[(200, null)])) <= CatalogLookupMemoryCache.MaxEntryBytes);
            }
            for (var i = 1; i <= N; i++)
            {
                var search = "CACHE02-B" + i.ToString("D3", CultureInfo.InvariantCulture);
                expected[(25, search)] = await Oracle(oracle, 25, search);
            }
            var modes = schema == "19" ? new[] { "off25", "off200" } :
                new[] { "off25", "off200", "cold25", "cold200", "warm25", "warm200", "mixed", "searched" };
            for (var round = 1; round <= 3; round++)
            {
                var rotation = (round - 1) * (modes.Length / 3 + 1) % modes.Length;
                var ordered = modes.Skip(rotation).Concat(modes.Take(rotation)).ToArray();
                if (round == 2) Array.Reverse(ordered);
                foreach (var kind in ordered)
                {
                    var mode = kind.StartsWith("off", StringComparison.Ordinal) ? "off" : kind.StartsWith("cold", StringComparison.Ordinal) ? "cold" : "warm";
                    var limit = kind.EndsWith("200", StringComparison.Ordinal) ? 200 : 25;
                    var app = "cache02a3_" + Guid.NewGuid().ToString("N");
                    var connection = new SqlConnectionStringBuilder(runtime) { ApplicationName = app }.ConnectionString;
                    var counts = new Counts();
                    await using var host = await LiveFixture.StartAsync(realSql: (connection, user, session), web45Enabled: true,
                        catalogRowVersion: true, configureRealSql: Configure(connection, mode, counts));
                    // All relevant warm keys are primed outside the measurement.
                    foreach (var key in kind == "mixed" ? new[] { 25, 50, 100, 200 } : new[] { limit })
                        for (var i = 0; i < 3; i++) await Read(host, key, null, expected[(key, null)]);
                    counts.Reset();
                    var samples = new List<double>();
                    var file = "schema" + schema + "-round" + round + "-" + kind;
                    var gc = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };
                    var bytes = GC.GetTotalAllocatedBytes();
                    var heap = GC.GetTotalMemory(false);
                    await using var trace = new Trace(oracle, app, file);
                    await trace.Start();
                    XElement capture;
                    try
                    {
                        for (var i = 0; i < N; i++)
                        {
                            var selected = kind == "mixed" ? new[] { 25, 50, 100, 200 }[i % 4] : limit;
                            var search = kind == "searched" ? "CACHE02-B" + (i + 1).ToString("D3", CultureInfo.InvariantCulture) : null;
                            samples.Add(await Read(host, selected, search, expected[(selected, search)]));
                        }
                    }
                    finally
                    {
                        capture = await trace.Stop();
                        Save(file + ".json", new { schema, round, kind, count = samples.Count, expectedCount = N,
                            probes = counts.Probe, raw = counts.Raw, samples, app, pooling = true, traceEnabled = true,
                            allocations = GC.GetTotalAllocatedBytes() - bytes, heapDelta = GC.GetTotalMemory(false) - heap,
                            gc = Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - gc[i]).ToArray() });
                    }
                    var expectedProbes = kind == "searched" || mode == "off" ? 0 : mode == "cold" ? 2 * N : N;
                    var expectedRaw = mode == "off" || mode == "cold" || kind == "searched" ? N : 0;
                    Assert.Equal(N, samples.Count);
                    Assert.Equal(expectedProbes, counts.Probe);
                    Assert.Equal(expectedRaw, counts.Raw);
                    var stats = SqlStats(capture, app, expectedProbes, expectedRaw);
                    Save(file + "-sql.json", stats);
                    using var poolKey = new SqlConnection(connection);
                    SqlConnection.ClearPool(poolKey);
                }
            }
        }
        finally
        {
            // Only the synthetic actor and session seeded above; no business data reset.
            using var cleanup = new SqlCommand(@"DELETE dbo.WebAuthSessions WHERE SessionId=@session;
DELETE dbo.UserPermissions WHERE UserId=@actor; DELETE dbo.Users WHERE UserId=@actor;", oracle);
            cleanup.Parameters.AddWithValue("@session", session);
            cleanup.Parameters.AddWithValue("@actor", actor);
            await cleanup.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
