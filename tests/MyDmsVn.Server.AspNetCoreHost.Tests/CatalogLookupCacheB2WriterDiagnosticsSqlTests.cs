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

// F75-01: separate attribution, not a repeat or replacement of the original
// F70 untraced three pairs. No changes to the production trigger or thresholds.
[Collection("MasterWriteSql")]
public sealed class CatalogLookupCacheB2WriterDiagnosticsSqlTests
{
    private const string Baseline = "MyDmsVnVps07bCiCache02B2Baseline";
    private const string Candidate = "MyDmsVnVps07bCiCache02B2Perf21";
    private const int Warmup = 50, Count = 100;
    private const string DirectoryName = "cache02b2-writer-diagnostics";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private sealed record Sample(int Index, long BeginTicks, long ExecuteTicks, long CommitTicks, long EndTicks);
    private sealed record Wait(string Type, long Tasks, long WaitMs, long SignalMs);

    private static string Connection(int schema, bool runtime) => Admission.Connection(
        schema == 20
            ? (runtime ? "MYDMSVN_CACHE02B2_BASELINE_RUNTIME_SQL" : "MYDMSVN_CACHE02B2_BASELINE_SQL")
            : (runtime ? "MYDMSVN_CACHE02B2_PERF21_RUNTIME_SQL" : "MYDMSVN_CACHE02B2_PERF21_SQL"),
        schema == 20 ? Baseline : Candidate, runtime ? "cache02b2_runtime" : "sa", pooling: runtime);

    private static async Task<Wait[]> Waits(SqlConnection oracle, int spid, string app, CancellationToken token)
    {
        using (var identity = new SqlCommand(@"SELECT COUNT(*) FROM sys.dm_exec_sessions
WHERE session_id=@spid AND program_name=@app AND original_login_name=N'cache02b2_runtime'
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
        Admission.Scalar<long>(db, family == "products"
            ? "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';"
            : "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='warehouses';", token);

    private static void Save(string file, object value)
    {
        var dir = Path.Combine(Environment.GetEnvironmentVariable("GITHUB_WORKSPACE")
            ?? throw new InvalidOperationException("Disposable CI workspace required."), DirectoryName);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, file), JsonSerializer.Serialize(value,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
    }

    [Fact]
    public async Task AttributeCommittedWarehouseUpdatesWithoutReplacingPrimaryGate()
    {
        for (var round = 1; round <= 3; round++)
            foreach (var schema in round % 2 == 1 ? new[] { 20, 21 } : new[] { 21, 20 })
                await Block(round, schema);
    }

    private static async Task Block(int round, int schema)
    {
        await using var oracle = new SqlConnection(Connection(schema, runtime: false));
        await oracle.OpenAsync(Token);
        var expected = schema == 20 ? SqlSchemaDefinitionFingerprint.Schema20 : SqlSchemaDefinitionFingerprint.Schema21;
        Assert.Equal(expected, await SqlSchemaDefinitionFingerprint.ReadAsync(oracle, Token));
        Assert.Equal(schema, await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.SchemaVersions;", Token));
        Assert.Equal(40, await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.Warehouses;", Token));
        var original = await Admission.Scalar<string>(oracle, "SELECT Name FROM dbo.Warehouses WHERE Code=N'B2-W040';", Token);
        Assert.Equal("Warehouse 40", original);
        var p0 = await Marker(oracle, "products", Token);
        var g0 = schema == 21 ? await Marker(oracle, "warehouses", Token) : -1L;
        var engine = await Admission.Scalar<string>(oracle,
            "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion'));", Token);
        var block = $"r{round}-schema{schema}";
        // XE is intentionally attached only to this later attribution workload.
        // Capture includes the 50 warmups; DMV deltas cover the 100 measured writes.
        await using var trace = await CatalogLookupProductWriterTrace.StartAsync(
            oracle, Token, "Warehouses", DirectoryName + "/" + block);
        var tagged = new SqlConnectionStringBuilder(Connection(schema, runtime: true))
            { ApplicationName = trace.ApplicationName }.ConnectionString;
        await using var db = new SqlConnection(tagged);
        var samples = new List<Sample>(Warmup + Count);
        Wait[] waitsBefore = [], waitsAfter = [];
        int spid = 0;
        long? g1 = null, p1 = null;
        bool complete = false;
        try
        {
            await db.OpenAsync(Token);
            spid = db.ServerProcessId;
            for (var i = -Warmup; i < Count; i++)
            {
                if (i == 0) waitsBefore = await Waits(oracle, spid, trace.ApplicationName, Token);
                var begin = Stopwatch.GetTimestamp();
                using var tx = db.BeginTransaction();
                using var cmd = new SqlCommand("UPDATE dbo.Warehouses SET Name=@name WHERE Code=N'B2-W040';", db, tx)
                    { CommandTimeout = 15 };
                cmd.Parameters.Add("@name", SqlDbType.NVarChar, 256).Value =
                    "B2 Diagnostic " + i.ToString(CultureInfo.InvariantCulture);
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
                    waitsAfter = await Waits(oracle, spid, trace.ApplicationName, deadline.Token);
                g1 = schema == 21 ? await Marker(oracle, "warehouses", deadline.Token) : -1L;
                p1 = await Marker(oracle, "products", deadline.Token);
            }
            finally
            {
                try
                {
                    Save(block + ".json", new { round, schema, engine, fingerprint = expected, warmup = Warmup, count = Count,
                        complete, application = trace.ApplicationName, spid, tickFrequency = Stopwatch.Frequency,
                        generationBefore = g0, generationAfter = g1, productBefore = p0, productAfter = p1,
                        samples, waitsBefore, waitsAfter });
                }
                finally
                {
                    await Admission.Execute(oracle, "UPDATE dbo.Warehouses SET Name=N'Warehouse 40' WHERE Code=N'B2-W040';",
                        CancellationToken.None);
                    SqlConnection.ClearPool(db);
                }
            }
        }
        Assert.Equal(Warmup + Count, samples.Count);
        Assert.Equal(p0, p1!.Value);
        Assert.Equal(schema == 21 ? g0 + Warmup + Count : -1, g1!.Value);
        // Trace.DisposeAsync writes raw XE before dropping the session. The
        // independent Python gate reconciles SQL events and marker work.
    }
}
