using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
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

// C1 is an isolated, sequential screening experiment, derived from B1. Not a shippable cache.
// The test project is excluded unless MasterWriteSql=true. No production
// eligibility, migration, startup admission or package setting is changed.
[Collection("MasterWriteSql")]
public sealed class CatalogLookupCacheC1SqlTests
{
    private const string Database = "MyDmsVnVps07bCiCache02C1";
    private const int N = 200;
    private const int Limit = 25;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly string[] Patterns = ["empty", "repeated", "unique", "mixed"];
    private static readonly CatalogLookupFamily[] Families = [CatalogLookupFamily.Customers, CatalogLookupFamily.Employees];
    private static string DirectoryPath => Path.Combine(
        Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? throw new InvalidOperationException("CI workspace required"), "cache02c1");

    private static string Connection(string key, string user)
    {
        Assert.Equal("approved-container-only", Environment.GetEnvironmentVariable("VPS07B_CI_EPHEMERAL_SQL"));
        var builder = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable(key)
            ?? throw new InvalidOperationException("Dedicated C1 SQL connection required"));
        Assert.Equal(Database, builder.InitialCatalog);
        Assert.Equal("localhost,1433", builder.DataSource);
        Assert.Equal(user, builder.UserID);
        Assert.False(builder.TrustServerCertificate);
        builder.Pooling = true;
        return builder.ConnectionString;
    }

    private sealed class Counts
    {
        internal int Probe, Raw, Published;
        internal long AccountedBytes;
        internal void Reset()
        {
            Probe = Raw = Published = 0;
            AccountedBytes = 0;
        }
    }

    // Uses the actual native cache storage, size accounting, key, fixed stripes,
    // snapshot, and SQL generation reader. The serial prototype mirrors the
    // production G0/G1 path; it does not qualify concurrent waiter behavior.
    private sealed class Candidate : IDisposable
    {
        private readonly CatalogLookupMemoryCache memory;
        private readonly SqlCatalogLookupGenerationReader reader;
        internal Candidate(string connection)
        {
            var options = new CatalogLookupCacheOptions(true);
            memory = new(options, new NativeCatalogLookupCacheStorage(options));
            reader = new(connection);
        }
        internal async Task<IReadOnlyList<CatalogLookupDto>> Lookup(CatalogLookupFamily family,
            CatalogLookupRequest request, Func<CancellationToken, Task<IReadOnlyList<CatalogLookupDto>>> raw,
            Counts counts, bool enabled, CancellationToken cancellation)
        {
            var search = SqlCatalogPageReader.NormalizeSearch(request.Search);
            async Task<IReadOnlyList<CatalogLookupDto>> Load(CancellationToken token)
            {
                counts.Raw++;
                return await raw(token);
            }
            if (!enabled || search?.Length > 64 || request.Limit is < 1 or > 200 ||
                System.Transactions.Transaction.Current != null)
                return await Load(cancellation);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var token = deadline.Token;
            async Task<long> Probe()
            {
                counts.Probe++;
                return await reader.ReadCurrentAsync(family, token);
            }
            var g0 = await Probe();
            var key = memory.CreateKey(family, g0, search, request.Limit);
            if (memory.TryGet(key, out var hit)) return hit.Rows;
            var gate = memory.Gate(key);
            var immediate = gate.Wait(0, token);
            if (!immediate) await gate.WaitAsync(token);
            try
            {
                if (!immediate && await Probe() != g0) return await Load(token);
                if (memory.TryGet(key, out hit)) return hit.Rows;
                var snapshot = new CatalogLookupSnapshot(await Load(token));
                if (await Probe() != g0) return await Load(token);
                token.ThrowIfCancellationRequested();
                if (memory.Publish(key, snapshot) == "published")
                {
                    counts.Published++;
                    counts.AccountedBytes += CatalogLookupMemoryCache.AccountedSize(key, snapshot);
                }
                return snapshot.Rows;
            }
            finally { gate.Release(); }
        }
        public void Dispose() => memory.Dispose();
    }
    private sealed class Customers(ICustomerQueryService inner, Candidate cache, Counts counts, bool enabled) : ICustomerQueryService
    {
        public Task<PagedResult<CustomerDto>> ListAsync(CatalogListRequest request, CancellationToken token) => inner.ListAsync(request, token);
        public Task<CustomerDto?> GetByIdAsync(int id, CancellationToken token) => inner.GetByIdAsync(id, token);
        public Task<IReadOnlyList<CatalogLookupDto>> LookupAsync(CatalogLookupRequest request, CancellationToken token) =>
            cache.Lookup(CatalogLookupFamily.Customers, request, ct => inner.LookupAsync(request, ct), counts, enabled, token);
    }
    private sealed class Employees(IEmployeeQueryService inner, Candidate cache, Counts counts, bool enabled) : IEmployeeQueryService
    {
        public Task<PagedResult<EmployeeDto>> ListAsync(CatalogListRequest request, CancellationToken token) => inner.ListAsync(request, token);
        public Task<EmployeeDto?> GetByIdAsync(int id, CancellationToken token) => inner.GetByIdAsync(id, token);
        public Task<IReadOnlyList<CatalogLookupDto>> LookupAsync(CatalogLookupRequest request, CancellationToken token) =>
            cache.Lookup(CatalogLookupFamily.Employees, request, ct => inner.LookupAsync(request, ct), counts, enabled, token);
    }
    private static Action<IServiceCollection> Configure(string connection, Counts counts, bool enabled) => services =>
    {
        services.AddSingleton(_ => new Candidate(connection));
        services.AddScoped<SqlCustomerQueryService>();
        services.AddScoped<SqlEmployeeQueryService>();
        services.Replace(ServiceDescriptor.Scoped<ICustomerQueryService>(p => new Customers(
            p.GetRequiredService<SqlCustomerQueryService>(), p.GetRequiredService<Candidate>(), counts, enabled)));
        services.Replace(ServiceDescriptor.Scoped<IEmployeeQueryService>(p => new Employees(
            p.GetRequiredService<SqlEmployeeQueryService>(), p.GetRequiredService<Candidate>(), counts, enabled)));
    };

    private static string? Search(string pattern, int i)
    {
        string[] repeated = ["C2-", "C2-001", "literal%_[", "not-found"];
        return pattern switch
        {
            "empty" => null,
            "repeated" => repeated[i % repeated.Length],
            "unique" => "C2-" + (i + 1).ToString("D3", CultureInfo.InvariantCulture),
            "mixed" => i % 4 == 3 ? "C2-" + (i / 4 + 2).ToString("D3", CultureInfo.InvariantCulture) : repeated[(i / 4) % repeated.Length],
            _ => throw new ArgumentOutOfRangeException(nameof(pattern))
        };
    }

    private static async Task<CatalogLookupDto[]> Oracle(SqlConnection db, CatalogLookupFamily family, string? search)
    {
        var (table, id) = family == CatalogLookupFamily.Customers ? ("Customers", "CustomerId") : ("Employees", "EmployeeId");
        using var cmd = new SqlCommand($"SELECT TOP (@limit) {id},Code,Name,IsActive FROM dbo.{table} WHERE IsActive=1 AND (@search IS NULL OR CHARINDEX(@search,Code)>0 OR CHARINDEX(@search,Name)>0) ORDER BY Code,{id};", db);
        cmd.Parameters.Add("@limit", System.Data.SqlDbType.Int).Value = Limit;
        cmd.Parameters.Add("@search", System.Data.SqlDbType.NVarChar, 256).Value = (object?)search ?? DBNull.Value;
        using var reader = await cmd.ExecuteReaderAsync(Token);
        var rows = new List<CatalogLookupDto>();
        while (await reader.ReadAsync(Token)) rows.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3)));
        return rows.ToArray();
    }
    private sealed record LookupRow(int Id, string Code, string Name, bool IsActive);
    private sealed record MarkerState(long Products, long Warehouses, long Customers, long Employees)
    {
        internal long For(CatalogLookupFamily family) => family switch
        {
            CatalogLookupFamily.Customers => Customers,
            CatalogLookupFamily.Employees => Employees,
            _ => throw new ArgumentOutOfRangeException(nameof(family))
        };
    }

    private static async Task<MarkerState> Markers(SqlConnection oracle, CancellationToken token) =>
        new(await Admission.Scalar<long>(oracle,
                "SELECT COALESCE((SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products'),CONVERT(bigint,-1));", token),
            await Admission.Scalar<long>(oracle,
                "SELECT COALESCE((SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='warehouses'),CONVERT(bigint,-1));", token),
            await Admission.Scalar<long>(oracle,
                "SELECT COALESCE((SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='customers'),CONVERT(bigint,-1));", token),
            await Admission.Scalar<long>(oracle,
                "SELECT COALESCE((SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='employees'),CONVERT(bigint,-1));", token));

    private static async Task<LookupRow[]> FixtureRows(SqlConnection oracle, CatalogLookupFamily family)
    {
        var (table, id) = family == CatalogLookupFamily.Customers ? ("Customers", "CustomerId") : ("Employees", "EmployeeId");
        using var cmd = new SqlCommand($"SELECT {id},Code,Name,IsActive FROM dbo.{table} ORDER BY Code,{id};", oracle);
        using var reader = await cmd.ExecuteReaderAsync(Token);
        var rows = new List<LookupRow>();
        while (await reader.ReadAsync(Token)) rows.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3)));
        return rows.ToArray();
    }

    // Canonical receipt only for the pinned synthetic fixture (no tab/newline
    // in Code or Name). Independently reconstructed by the Python verifier.
    private static string Fingerprint(IEnumerable<LookupRow> rows)
    {
        var content = new StringBuilder();
        foreach (var row in rows)
        {
            content.Append(row.Id.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(row.Code)
                .Append('\t').Append(row.Name).Append('\t').Append(row.IsActive ? '1' : '0').Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content.ToString()))).ToLowerInvariant();
    }

    private static async Task<LookupRow[]> Read(LiveFixture host, CatalogLookupFamily family, string? search, CatalogLookupDto[] expected)
    {
        var path = "/api/v1/catalog/" + family.Token() + "/lookup?limit=25" + (search == null ? "" : "&search=" + Uri.EscapeDataString(search));
        using var response = await host.SendAsync("GET", path, null);
        var body = await response.Content.ReadAsStringAsync(Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(body);
        var rows = json.RootElement.GetProperty("data").EnumerateArray().Select(x =>
            new LookupRow(x.GetProperty("id").GetInt32(),
                x.GetProperty("code").GetString() ?? throw new InvalidOperationException("Null Code"),
                x.GetProperty("name").GetString() ?? throw new InvalidOperationException("Null Name"),
                x.GetProperty("isActive").GetBoolean())).ToArray();
        Assert.Equal(expected.Select(x => new LookupRow(x.Id, x.Code, x.Name, x.IsActive)).ToArray(), rows);
        return rows;
    }
    private static void Save(string name, object data)
    {
        Directory.CreateDirectory(DirectoryPath);
        File.WriteAllText(Path.Combine(DirectoryPath, name + ".json"), JsonSerializer.Serialize(data,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
    }
    private sealed record Sample(int Index, string? Search, long Start, long End, int Rows, string ResponseSha256,
        int Probe, int Raw, int Published, long AccountedBytes);
    private static async Task Block(SqlConnection oracle, string runtime, CurrentUser user, Guid session,
        CatalogLookupFamily family, string pattern, string mode, int round, int order)
    {
        var enabled = mode == "candidate-on";
        var app = "cache02c1_" + Guid.NewGuid().ToString("N");
        var connection = new SqlConnectionStringBuilder(runtime) { ApplicationName = app }.ConnectionString;
        var expected = new Dictionary<string, CatalogLookupDto[]>();
        foreach (var term in Enumerable.Range(0, N).Select(i => Search(pattern, i)).Distinct())
            expected[term ?? ""] = await Oracle(oracle, family, term);
        var counts = new Counts();
        await using var host = await LiveFixture.StartAsync(realSql: (connection, user, session), web45Enabled: true,
            catalogRowVersion: true, configureRealSql: Configure(connection, counts, enabled));
        // Both modes exercise the raw SQL path five times before measurement.
        // These distinct negative keys are outside every measured schedule.
        for (var i = 0; i < 5; i++)
        {
            var term = "c1-unmeasured-warmup-" + i.ToString(CultureInfo.InvariantCulture);
            await Read(host, family, term, await Oracle(oracle, family, term));
        }
        Assert.Equal(5, counts.Raw);
        Assert.Equal(enabled ? 10 : 0, counts.Probe);
        var warmupAccountedBytes = counts.AccountedBytes;
        counts.Reset();
        var generationBefore = await Markers(oracle, Token);
        Assert.True(generationBefore.Products >= 0 && generationBefore.Warehouses >= 0);
        Assert.True(mode == "baseline-off" ? generationBefore.Customers == -1 && generationBefore.Employees == -1 :
            generationBefore.Customers >= 0 && generationBefore.Employees >= 0);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var samples = new List<Sample>(N);
        var allocated = GC.GetTotalAllocatedBytes();
        var heap = GC.GetTotalMemory(false);
        int[] gc = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
        var start = Stopwatch.GetTimestamp();
        try
        {
            for (var i = 0; i < N; i++)
            {
                var term = Search(pattern, i);
                var rows = expected[term ?? ""];
                var p = counts.Probe; var r = counts.Raw; var a = counts.Published; var bytes = counts.AccountedBytes;
                var began = Stopwatch.GetTimestamp();
                var actual = await Read(host, family, term, rows);
                var ended = Stopwatch.GetTimestamp();
                samples.Add(new(i, term, began, ended, actual.Length, Fingerprint(actual),
                    counts.Probe-p, counts.Raw-r, counts.Published-a, counts.AccountedBytes-bytes));
                var first = seen.Add(term ?? "");
                Assert.Equal(enabled ? (first ? 2 : 1) : 0, counts.Probe-p);
                Assert.Equal(!enabled || first ? 1 : 0, counts.Raw-r);
                Assert.Equal(enabled && first ? 1 : 0, counts.Published-a);
            }
            Assert.True(counts.AccountedBytes + warmupAccountedBytes <= new CatalogLookupCacheOptions(true).SizeBytes);
        }
        finally
        {
            var end = Stopwatch.GetTimestamp();
            var allocatedDelta = GC.GetTotalAllocatedBytes()-allocated;
            var heapDelta = GC.GetTotalMemory(false)-heap;
            var gcDelta = Enumerable.Range(0,3).Select(i => GC.CollectionCount(i)-gc[i]).ToArray();
            var generationAfter = await Markers(oracle, CancellationToken.None);
            Save($"r{round}-{family.Token()}-{pattern}-{mode}", new
            {
                family = family.Token(), pattern, mode, round, order, app, limit = Limit, count = samples.Count,
                expectedCount = N, tickFrequency = Stopwatch.Frequency, start, end, pooling = true, traceEnabled = false,
                allocations = allocatedDelta, heapDelta, gc = gcDelta,
                generationBefore, generationAfter, warmupAccountedBytes, accountedBytes = counts.AccountedBytes,
                probes = counts.Probe, raw = counts.Raw, published = counts.Published, samples
            });
            using var pool = new SqlConnection(connection);
            SqlConnection.ClearPool(pool);
            Assert.Equal(generationBefore, generationAfter);
        }
    }
    private const int WriterSamples = 100;

    private static async Task Writer(SqlConnection oracle, string runtime, CatalogLookupFamily family, string mode, int round)
    {
        var hasMarker = mode == "candidate-off";
        var before = await Markers(oracle, Token);
        Assert.True(hasMarker ? before.For(family) >= 0 : before.For(family) == -1);
        var (table, code, restoredName) = family switch
        {
            CatalogLookupFamily.Customers => ("Customers", "C2-500", "Customer 500"),
            CatalogLookupFamily.Employees => ("Employees", "C2-040", "Employee 40"),
            _ => throw new ArgumentOutOfRangeException(nameof(family))
        };
        await using var db = new SqlConnection(runtime);
        await db.OpenAsync(Token);
        var samples = new List<double>();
        try
        {
            for (var i = 0; i < WriterSamples; i++)
            {
                var start = Stopwatch.GetTimestamp();
                using var tx = db.BeginTransaction();
                using var cmd = new SqlCommand($"UPDATE dbo.{table} SET Name=@name WHERE Code=@code;", db, tx);
                cmd.Parameters.Add("@name", System.Data.SqlDbType.NVarChar, 256).Value = "Writer " + i;
                cmd.Parameters.Add("@code", System.Data.SqlDbType.NVarChar, 32).Value = code;
                Assert.Equal(1, await cmd.ExecuteNonQueryAsync(Token));
                await tx.CommitAsync(Token);
                samples.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
        }
        finally
        {
            var after = await Markers(oracle, CancellationToken.None);
            using var restore = new SqlCommand($"UPDATE dbo.{table} SET Name=@name WHERE Code=@code;", oracle);
            restore.Parameters.Add("@name", System.Data.SqlDbType.NVarChar, 256).Value = restoredName;
            restore.Parameters.Add("@code", System.Data.SqlDbType.NVarChar, 32).Value = code;
            Assert.Equal(1, await restore.ExecuteNonQueryAsync(CancellationToken.None));
            var restored = await Markers(oracle, CancellationToken.None);
            Save($"r{round}-{family.Token()}-writer-{mode}", new { family = family.Token(), mode, round, before, after, restored, samples });
            var expectedAfter = hasMarker ? before.For(family) + samples.Count : -1;
            var expectedRestored = hasMarker ? expectedAfter + 1 : -1;
            MarkerState Change(long generation) => family == CatalogLookupFamily.Customers
                ? before with { Customers = generation } : before with { Employees = generation };
            Assert.Equal(Change(expectedAfter), after);
            Assert.Equal(Change(expectedRestored), restored);
        }
    }

    [Fact]
    public async Task ScreenCustomerAndEmployeeOnDisposableSql()
    {
        var runtime = Connection("MYDMSVN_CACHE02C1_RUNTIME_SQL", "cache02c1_runtime");
        await using var oracle = new SqlConnection(Connection("MYDMSVN_CACHE02C1_ADMIN_SQL", "sa"));
        await oracle.OpenAsync(Token);
        Assert.Equal(21, await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.SchemaVersions;", Token));
        Assert.Equal(0, await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.CatalogLookupGeneration WHERE Family IN ('customers','employees');", Token));
        Assert.Equal(2, await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.CatalogLookupGeneration;", Token));
        Assert.Equal(500, await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.Customers;", Token));
        Assert.Equal(40, await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.Employees;", Token));
        Save("fixture", new
        {
            schema = 21,
            engine = await Admission.Scalar<string>(oracle, "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('CustomerVersion'));", Token),
            collation = await Admission.Scalar<string>(oracle, "SELECT CONVERT(nvarchar(128),DATABASEPROPERTYEX(DB_NAME(),'Collation'));", Token),
            initialGeneration = await Markers(oracle, Token),
            customers = await FixtureRows(oracle, CatalogLookupFamily.Customers),
            employees = await FixtureRows(oracle, CatalogLookupFamily.Employees),
            ttlSeconds = 120, sizeBytes = new CatalogLookupCacheOptions(true).SizeBytes,
            entryCap = CatalogLookupMemoryCache.MaxEntryBytes, stripes = CatalogLookupMemoryCache.StripeCount
        });
        var username = "cache02c1";
        var session = Guid.NewGuid();
        using var seed = new SqlCommand(@"DECLARE @id TABLE(UserId int);
INSERT dbo.Users(Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm)
OUTPUT INSERTED.UserId INTO @id VALUES(@name,UPPER(@name),@name,N'Local',N'test',N'test',N'test');
DECLARE @actor int=(SELECT UserId FROM @id);
INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES(@actor,N'Catalog.Customers.Read',1),(@actor,N'Catalog.Employees.Read',1);
INSERT dbo.WebAuthSessions(SessionId,UserId,CreatedAtUtc,AbsoluteExpiresAtUtc,IdleExpiresAtUtc)
VALUES(@session,@actor,SYSUTCDATETIME(),DATEADD(hour,2,SYSUTCDATETIME()),DATEADD(hour,1,SYSUTCDATETIME()));
SELECT @actor;", oracle);
        seed.Parameters.AddWithValue("@name", username);
        seed.Parameters.AddWithValue("@session", session);
        var actor = Assert.IsType<int>(await seed.ExecuteScalarAsync(Token));
        var user = CurrentUser.Authenticated(actor, username, username, true);
        int order = 0;
        for (var round = 1; round <= 3; round++)
        {
            foreach (var family in Families)
            foreach (var pattern in Patterns.Skip(round-1).Concat(Patterns.Take(round-1)))
                await Block(oracle, runtime, user, session, family, pattern, "baseline-off", round, ++order);
            foreach (var family in Families) await Writer(oracle, runtime, family, "baseline-off", round);
        }
        // Experimental trigger only in the dedicated disposable database;
        // never added to the migration journals, runtime or package.
        await Admission.Execute(oracle, "INSERT dbo.CatalogLookupGeneration(Family,Generation) VALUES('customers',0),('employees',0);", Token);
        foreach (var family in Families)
        {
            var table = family == CatalogLookupFamily.Customers ? "Customers" : "Employees";
            await Admission.Execute(oracle, $@"CREATE TRIGGER dbo.TR_C1_{table}_Prototype ON dbo.{table} AFTER INSERT,UPDATE,DELETE AS
BEGIN
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 IF NOT EXISTS(SELECT 1 FROM inserted) AND NOT EXISTS(SELECT 1 FROM deleted) RETURN;
 UPDATE dbo.CatalogLookupGeneration SET Generation=Generation+1 WHERE Family='{family.Token()}' AND Generation<9223372036854775807;
 IF @@ROWCOUNT<>1 THROW 51822,'C1 prototype marker missing or exhausted',1;
END;", Token);
        }
        for (var round = 1; round <= 3; round++)
        {
            foreach (var family in Families)
            foreach (var pattern in Patterns.Skip(round-1).Concat(Patterns.Take(round-1)))
            {
                var onFirst = (round + Array.IndexOf(Patterns,pattern)) % 2 == 0;
                foreach (var enabled in new[] { onFirst, !onFirst })
                    await Block(oracle, runtime, user, session, family, pattern, enabled ? "candidate-on" : "candidate-off", round, ++order);
            }
            foreach (var family in Families) await Writer(oracle, runtime, family, "candidate-off", round);
        }
        Assert.Equal(72, order);
        Save("final", new
        {
            generation = await Markers(oracle, Token),
            customers = await FixtureRows(oracle, CatalogLookupFamily.Customers),
            employees = await FixtureRows(oracle, CatalogLookupFamily.Employees)
        });
    }
}
