using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using MyDmsVn.Server.Infrastructure.Operations;
using Xunit;
using Admission = MyDmsVn.Server.AspNetCoreHost.Tests.CatalogLookupCacheGenerationSqlTests;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

// F75-04: separate attribution, not a repeat or replacement of the original
// C2 untraced three pairs. No changes to the production trigger or thresholds.
[Collection("MasterWriteSql")]
public sealed partial class CatalogLookupCacheC2WriterDiagnosticsSqlTests
{
    private const string Baseline = "MyDmsVnVps07bCiCache02C2Baseline";
    private const string Candidate = "MyDmsVnVps07bCiCache02C2Candidate";
    private const int Warmup = 50, Count = 100;
    private const string DirectoryName = "cache02c2-writer-diagnostics";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private sealed record Sample(int Index, long BeginTicks, long ExecuteTicks, long CommitTicks, long EndTicks);
    private sealed record Wait(string Type, long Tasks, long WaitMs, long SignalMs);
    private sealed record FixtureRow(int CustomerId, string Code, string Name, string? Address,
        string? Phone, string? TaxCode, bool IsActive);
    private sealed record FixturePreflight(string Fixture, string Engine);

    private static string Connection(int schema, bool runtime) => Admission.Connection(
        schema == 21
            ? (runtime ? "MYDMSVN_CACHE02C2_BASELINE_RUNTIME_SQL" : "MYDMSVN_CACHE02C2_BASELINE_SQL")
            : (runtime ? "MYDMSVN_CACHE02C2_CANDIDATE_RUNTIME_SQL" : "MYDMSVN_CACHE02C2_CANDIDATE_SQL"),
        schema == 21 ? Baseline : Candidate, runtime ? "cache02c2_runtime" : "sa", pooling: runtime);

    private static async Task<Wait[]> Waits(SqlConnection oracle, int spid, string app, CancellationToken token)
    {
        using (var identity = new SqlCommand(@"SELECT COUNT(*) FROM sys.dm_exec_sessions
WHERE session_id=@spid AND program_name=@app AND original_login_name=N'cache02c2_runtime'
AND database_id=DB_ID();", oracle) { CommandTimeout = 15 })
        {
            identity.Parameters.AddWithValue("@spid", spid);
            identity.Parameters.AddWithValue("@app", app);
            Assert.Equal(1, Assert.IsType<int>(await identity.ExecuteScalarAsync(token)));
        }
        using var cmd = new SqlCommand(@"SELECT wait_type,waiting_tasks_count,wait_time_ms,signal_wait_time_ms
FROM sys.dm_exec_session_wait_stats WHERE session_id=@spid ORDER BY wait_type;", oracle) { CommandTimeout = 15 };
        cmd.Parameters.AddWithValue("@spid", spid);
        using var rows = await cmd.ExecuteReaderAsync(token);
        var result = new List<Wait>();
        while (await rows.ReadAsync(token))
            result.Add(new(rows.GetString(0), rows.GetInt64(1), rows.GetInt64(2), rows.GetInt64(3)));
        return result.ToArray();
    }

    private static Task<long> Marker(SqlConnection db, string family, CancellationToken token) =>
        Admission.Scalar<long>(db, family switch
        {
            "products" => "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';",
            "warehouses" => "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='warehouses';",
            "customers" => "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='customers';",
            _ => throw new ArgumentOutOfRangeException(nameof(family))
        }, token);

    private static Task<string> Fixture(SqlConnection db) => Admission.Scalar<string>(db,
        "SELECT (SELECT CustomerId,Code,Name,Address,Phone,TaxCode,IsActive FROM dbo.Customers ORDER BY CustomerId FOR JSON PATH, INCLUDE_NULL_VALUES);", Token);

    private static void Save(string file, object value)
    {
        var dir = Path.Combine(Environment.GetEnvironmentVariable("GITHUB_WORKSPACE")
            ?? throw new InvalidOperationException("Disposable CI workspace required."), DirectoryName);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, file), JsonSerializer.Serialize(value,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
    }

    // The original C2 native correctness case deliberately leaves one committed
    // inactive C2-NATIVE row in each database before primary writer timing.
    // Validate the exact post-C2 business projection, not just its cardinality;
    // row IDs are independently unique, but need not match across schemas.
    private static void AssertPostC2Fixture(FixtureRow[] rows)
    {
        var expected = new Dictionary<string, FixtureRow>(StringComparer.Ordinal);
        for (var i = 1; i <= 500; i++)
        {
            var code = "C2-" + i.ToString("D3", CultureInfo.InvariantCulture);
            expected.Add(code, new(0, code, "Customer " + i.ToString(CultureInfo.InvariantCulture),
                null, null, null, i % 10 != 0));
        }
        expected.Add("C2-NATIVE", new(0, "C2-NATIVE", "Updated", "Changed address", "111", "002", false));
        Assert.Equal(501, rows.Length);
        var ids = new HashSet<int>();
        foreach (var row in rows)
        {
            Assert.True(row.CustomerId > 0 && ids.Add(row.CustomerId), "Invalid or repeated CustomerId");
            Assert.True(expected.Remove(row.Code, out var expectedRow), "Unexpected or duplicate Customer code");
            Assert.Equal(expectedRow, row with { CustomerId = 0 });
        }
        Assert.Empty(expected);
    }

    private static async Task<FixturePreflight> ReadFixturePreflight(
        SqlConnection oracle, int round, int schema, string block, string expected)
    {
        var database = schema == 21 ? Baseline : Candidate;
        string? observedDatabase = null, fingerprint = null, engine = null, failureType = null;
        int? schemaVersions = null, fluentVersions = null;
        FixtureRow[]? rows = null;
        var stage = "configure-oracle";
        var passed = false;
        try
        {
            oracle.ConnectionString = Connection(schema, runtime: false);
            stage = "open-oracle";
            await oracle.OpenAsync(Token);
            observedDatabase = oracle.Database;
            Assert.Equal(database, observedDatabase);
            stage = "fingerprint";
            fingerprint = await SqlSchemaDefinitionFingerprint.ReadAsync(oracle, Token);
            Assert.Equal(expected, fingerprint);
            stage = "journals";
            schemaVersions = await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.SchemaVersions;", Token);
            fluentVersions = await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.FluentMigratorVersionInfo;", Token);
            Assert.Equal(schema, schemaVersions.Value);
            Assert.Equal(schema, fluentVersions.Value);
            stage = "read-fixture";
            var fixture = await Fixture(oracle);
            rows = JsonSerializer.Deserialize<FixtureRow[]>(fixture)
                ?? throw new InvalidOperationException("Missing Customer fixture rows.");
            stage = "validate-fixture";
            AssertPostC2Fixture(rows);
            stage = "engine";
            engine = await Admission.Scalar<string>(oracle,
                "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion'));", Token);
            Assert.StartsWith("16.", engine);
            stage = "complete";
            passed = true;
            return new(fixture, engine);
        }
        catch (Exception ex)
        {
            // Never persist exception messages or connection strings.
            failureType = ex.GetType().FullName;
            throw;
        }
        finally
        {
            // A failed pre-XE check is evidence of a failed precondition, not a
            // completed diagnostic. Only synthetic fixture fields are retained.
            Save("preflight-" + block + ".json", new { round, schema, database, observedDatabase,
                expectedFingerprint = expected, fingerprint, schemaVersions, fluentVersions, engine,
                stage, passed, failureType, rows,
                sourceSha = Environment.GetEnvironmentVariable("CACHE02_REVIEW_HEAD"),
                checkoutSha = Environment.GetEnvironmentVariable("GITHUB_SHA") });
        }
    }

    [Fact]
    public async Task AttributeCommittedCustomerUpdatesWithoutReplacingPrimaryGate()
    {
        for (var round = 1; round <= 3; round++)
            foreach (var schema in round % 2 == 1 ? new[] { 21, 22 } : new[] { 22, 21 })
                await Block(round, schema);
    }

    private static async Task Block(int round, int schema)
    {
        await using var oracle = new SqlConnection();
        var expected = schema == 21 ? SqlSchemaDefinitionFingerprint.Schema21 : SqlSchemaDefinitionFingerprint.Schema22;
        var block = $"r{round}-schema{schema}";
        var preflight = await ReadFixturePreflight(oracle, round, schema, block, expected);
        var fixture = preflight.Fixture;
        var engine = preflight.Engine;
        var p0 = await Marker(oracle, "products", Token);
        var w0 = await Marker(oracle, "warehouses", Token);
        var g0 = schema == 22 ? await Marker(oracle, "customers", Token) : -1L;
        // XE is intentionally attached only to this later attribution workload.
        // Capture includes the 50 warmups; DMV deltas cover the 100 measured writes.
        await using var trace = await CatalogLookupProductWriterTrace.StartAsync(
            oracle, Token, "Customers", DirectoryName + "/" + block);
        var tagged = new SqlConnectionStringBuilder(Connection(schema, runtime: true))
            { ApplicationName = trace.ApplicationName }.ConnectionString;
        await using var db = new SqlConnection(tagged);
        var samples = new List<Sample>(Warmup + Count);
        Wait[] waitsBefore = [], waitsAfter = [];
        int spid = 0;
        long? g1 = null, p1 = null, w1 = null;
        Guid connectionId = Guid.Empty;
        long preflightTicks = 0, waitsBeforeTicks = 0, waitsAfterTicks = 0;
        bool complete = false;
        try
        {
            await db.OpenAsync(Token);
            spid = await Admission.Scalar<int>(db, "SELECT CONVERT(int,@@SPID);", Token);
            Assert.Equal(db.ServerProcessId, spid);
            connectionId = db.ClientConnectionId;
            Assert.NotEqual(Guid.Empty, connectionId);
            preflightTicks = Stopwatch.GetTimestamp();
            for (var i = -Warmup; i < Count; i++)
            {
                if (i == 0)
                {
                    waitsBefore = await Waits(oracle, spid, trace.ApplicationName, Token);
                    waitsBeforeTicks = Stopwatch.GetTimestamp();
                }
                var begin = Stopwatch.GetTimestamp();
                using var tx = db.BeginTransaction();
                using var cmd = new SqlCommand("UPDATE dbo.Customers SET Name=@name WHERE Code=N'C2-500';", db, tx)
                    { CommandTimeout = 15 };
                cmd.Parameters.Add("@name", SqlDbType.NVarChar, 256).Value =
                    "C2 Writer " + i.ToString(CultureInfo.InvariantCulture);
                var execute = Stopwatch.GetTimestamp();
                var affected = await cmd.ExecuteNonQueryAsync(Token);
                var commit = Stopwatch.GetTimestamp();
                Assert.Equal(1, affected);
                await tx.CommitAsync(Token);
                var end = Stopwatch.GetTimestamp();
                samples.Add(new(i, begin, execute, commit, end));
            }
            complete = true;
        }
        finally
        {
            // Persist partial samples and best-effort terminal observations even
            // when a later assertion/SQL read fails; the raw gate stays red.
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                if (db.State == ConnectionState.Open)
                {
                    Assert.Equal(spid, db.ServerProcessId);
                    Assert.Equal(connectionId, db.ClientConnectionId);
                    waitsAfter = await Waits(oracle, spid, trace.ApplicationName, deadline.Token);
                    waitsAfterTicks = Stopwatch.GetTimestamp();
                }
                g1 = schema == 22 ? await Marker(oracle, "customers", deadline.Token) : -1L;
                p1 = await Marker(oracle, "products", deadline.Token);
                w1 = await Marker(oracle, "warehouses", deadline.Token);
            }
            finally
            {
                try
                {
                    Save(block + ".json", new { round, schema, engine, fingerprint = expected, warmup = Warmup, count = Count,
                        complete, application = trace.ApplicationName, spid, tickFrequency = Stopwatch.Frequency,
                        generationBefore = g0, generationAfter = g1, productBefore = p0, productAfter = p1,
                        warehouseBefore = w0, warehouseAfter = w1,
                        database = schema == 21 ? Baseline : Candidate, connectionId, preflightTicks,
                        waitsBeforeTicks, waitsAfterTicks,
                        sourceSha = Environment.GetEnvironmentVariable("CACHE02_REVIEW_HEAD"),
                        checkoutSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                        samples, waitsBefore, waitsAfter });
                }
                finally
                {
                    await Admission.Execute(oracle, "UPDATE dbo.Customers SET Name=N'Customer 500' WHERE Code=N'C2-500';",
                        CancellationToken.None);
                    SqlConnection.ClearPool(db);
                }
            }
        }
        Assert.Equal(Warmup + Count, samples.Count);
        Assert.Equal(p0, p1!.Value);
        Assert.Equal(w0, w1!.Value);
        Assert.Equal(fixture, await Fixture(oracle));
        Assert.Equal(schema == 22 ? g0 + Warmup + Count : -1, g1!.Value);
        // Trace.DisposeAsync writes raw XE before dropping the session. The
        // independent Python gate reconciles SQL events and marker work.
    }
}
