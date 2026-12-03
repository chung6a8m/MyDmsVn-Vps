using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using MyDmsVn.Server.Infrastructure.Operations;
using Xunit;
using Admission = MyDmsVn.Server.AspNetCoreHost.Tests.CatalogLookupCacheGenerationSqlTests;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

// F75-04: fixed AB/BA storage attribution after all original C2/C3/XE
// timing. A separate diagnostic, never a replacement for primary +20%.
public sealed partial class CatalogLookupCacheC2WriterDiagnosticsSqlTests
{
    private const int StorageWindow = 100, StorageCount = 400, StorageRounds = 4;
    private const string StorageDirectory = "cache02c2-storage-attribution";
    private sealed record StorageObservation(long StartTicks, long EndTicks,
        CatalogLookupCacheC2SqlTests.PrimaryObservation Writer, JsonElement Log,
        long Generation, long Product, long Warehouse);

    private const int LogicalWorkCount = 10;
    private sealed record LogicalMarker(long Generation, long Product, long Warehouse);
    private sealed record LogicalLogSample(int Index, long TransactionId, long LogRecordCount,
        long LogBytesUsed, long LogBytesReserved);

    private static async Task<LogicalMarker> LogicalMarkers(SqlConnection oracle, int schema) =>
        new(schema == 22 ? await Marker(oracle, "customers", Token) : -1L,
            await Marker(oracle, "products", Token), await Marker(oracle, "warehouses", Token));

    // Separate untimed work probe. Observe the active transaction after its
    // single UPDATE (including trigger), before COMMIT. This is logical log
    // work, not padded physical flush bytes or a measure of commit latency.
    private static async Task<LogicalLogSample> LogicalWork(
        SqlConnection oracle, SqlConnection writer, int spid, int index)
    {
        using var tx = writer.BeginTransaction();
        using var update = new SqlCommand("UPDATE dbo.Customers SET Name=@name WHERE Code=N'C2-500';", writer, tx)
            { CommandTimeout = 15 };
        update.Parameters.Add("@name", SqlDbType.NVarChar, 256).Value =
            "C2 Writer " + index.ToString(CultureInfo.InvariantCulture);
        Assert.Equal(1, await update.ExecuteNonQueryAsync(Token));
        using var read = new SqlCommand(@"SELECT CONVERT(bigint,dt.transaction_id),
 CONVERT(bigint,dt.database_transaction_log_record_count),
 CONVERT(bigint,dt.database_transaction_log_bytes_used),
 CONVERT(bigint,dt.database_transaction_log_bytes_reserved)
 FROM sys.dm_tran_session_transactions st
 JOIN sys.dm_tran_database_transactions dt ON dt.transaction_id=st.transaction_id
 WHERE st.session_id=@spid AND st.is_user_transaction=1 AND dt.database_id=DB_ID();", oracle)
            { CommandTimeout = 15 };
        read.Parameters.AddWithValue("@spid", spid);
        LogicalLogSample result;
        using (var row = await read.ExecuteReaderAsync(Token))
        {
            Assert.True(await row.ReadAsync(Token), "Missing active writer transaction log observation");
            result = new(index, row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3));
            Assert.False(await row.ReadAsync(Token), "Ambiguous active transaction observation");
        }
        Assert.True(result.TransactionId > 0 && result.LogRecordCount > 0 &&
            result.LogBytesUsed > 0 && result.LogBytesReserved >= 0);
        await tx.CommitAsync(Token);
        return result;
    }

    private static async Task<StorageObservation> StorageSnapshot(
        SqlConnection oracle, SqlConnection writer, int schema)
    {
        var start = Stopwatch.GetTimestamp();
        // Privileged observer only; the timed writer retains its restricted login.
        // Per-second counters are cumulative raw values, not instantaneous rates.
        using var command = new SqlCommand(@"SELECT (
SELECT CONVERT(varchar(33), sqlserver_start_time, 126) AS serverStart,
 JSON_QUERY((SELECT total_log_size_in_bytes AS totalBytes,
 used_log_space_in_bytes AS usedBytes
 FROM sys.dm_db_log_space_usage FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)) AS space,
 JSON_QUERY((SELECT total_vlf_count AS totalVlf, active_vlf_count AS activeVlf
 FROM sys.dm_db_log_stats(DB_ID()) FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)) AS vlf,
 JSON_QUERY((SELECT RTRIM(counter_name) AS name, cntr_type AS [type], cntr_value AS [value]
 FROM sys.dm_os_performance_counters
 WHERE RTRIM(object_name) LIKE N'%:Databases'
 AND RTRIM(instance_name)=DB_NAME()
 AND RTRIM(counter_name) IN (N'Log Flushes/sec',N'Log Bytes Flushed/sec',N'Log Growths')
 ORDER BY counter_name FOR JSON PATH)) AS counters
 FROM sys.dm_os_sys_info FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);", oracle) { CommandTimeout = 15 };
        using var doc = JsonDocument.Parse(Assert.IsType<string>(await command.ExecuteScalarAsync(Token)));
        var generation = schema == 22 ? await Marker(oracle, "customers", Token) : -1L;
        var product = await Marker(oracle, "products", Token);
        var warehouse = await Marker(oracle, "warehouses", Token);
        var observation = await CatalogLookupCacheC2SqlTests.ObservePrimaryWriter(oracle, writer, Token);
        return new(start, Stopwatch.GetTimestamp(), observation, doc.RootElement.Clone(),
            generation, product, warehouse);
    }

    private static void SaveStorage(string block, object receipt)
    {
        var root = Environment.GetEnvironmentVariable("GITHUB_WORKSPACE")
            ?? throw new InvalidOperationException("Disposable CI workspace required.");
        var dir = Path.Combine(root, StorageDirectory);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, block + ".json"), JsonSerializer.Serialize(receipt,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
    }

    [Fact]
    public async Task AttributeCustomerCommitStorageWindows()
    {
        for (var round = 1; round <= StorageRounds; round++)
            foreach (var schema in round % 2 == 1 ? new[] { 21, 22 } : new[] { 22, 21 })
                await StorageBlock(round, schema);
    }

    private static async Task StorageBlock(int round, int schema)
    {
        var block = $"r{round}-schema{schema}";
        var database = schema == 21 ? Baseline : Candidate;
        var application = "cache02c2_storage_" + Guid.NewGuid().ToString("N");
        await using var oracle = new SqlConnection(Connection(schema, runtime: false));
        await using var writer = new SqlConnection(new SqlConnectionStringBuilder(Connection(schema, runtime: true))
            { ApplicationName = application }.ConnectionString);
        var samples = new List<Sample>(Warmup + StorageCount);
        var snapshots = new List<StorageObservation>(2 + StorageCount / StorageWindow);
        var logicalSamples = new List<LogicalLogSample>(LogicalWorkCount);
        LogicalMarker? logicalBefore = null, logicalAfter = null;
        string? fingerprint = null, fixtureBefore = null, fixtureAfter = null, engine = null;
        int? schemaVersions = null, fluentVersions = null;
        int spid = 0;
        Guid connectionId = Guid.Empty;
        long readyTicks = 0;
        bool complete = false, mayHaveWritten = false;
        try
        {
            await oracle.OpenAsync(Token);
            Assert.Equal(database, oracle.Database);
            fingerprint = await SqlSchemaDefinitionFingerprint.ReadAsync(oracle, Token);
            Assert.Equal(schema == 21 ? SqlSchemaDefinitionFingerprint.Schema21 : SqlSchemaDefinitionFingerprint.Schema22,
                fingerprint);
            schemaVersions = await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.SchemaVersions;", Token);
            fluentVersions = await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.FluentMigratorVersionInfo;", Token);
            Assert.Equal(schema, schemaVersions.Value);
            Assert.Equal(schema, fluentVersions.Value);
            fixtureBefore = await Fixture(oracle);
            AssertPostC2Fixture(JsonSerializer.Deserialize<FixtureRow[]>(fixtureBefore)
                ?? throw new InvalidOperationException("Missing Customer fixture."));
            engine = await Admission.Scalar<string>(oracle,
                "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion'));", Token);
            Assert.StartsWith("16.", engine);
            await writer.OpenAsync(Token);
            spid = await Admission.Scalar<int>(writer, "SELECT CONVERT(int,@@SPID);", Token);
            Assert.Equal(writer.ServerProcessId, spid);
            Assert.Equal(application, await Admission.Scalar<string>(writer, "SELECT APP_NAME();", Token));
            connectionId = writer.ClientConnectionId;
            Assert.NotEqual(Guid.Empty, connectionId);
            readyTicks = Stopwatch.GetTimestamp();

            snapshots.Add(await StorageSnapshot(oracle, writer, schema));
            // Same SQL, parameter pattern and durable transaction as primary.
            // No observer commands, pauses, XE, or discarded samples inside a window.
            for (var i = -Warmup; i < StorageCount; i++)
            {
                if (i >= 0 && i % StorageWindow == 0)
                    snapshots.Add(await StorageSnapshot(oracle, writer, schema));
                mayHaveWritten = true;
                var begin = Stopwatch.GetTimestamp();
                using var tx = writer.BeginTransaction();
                using var cmd = new SqlCommand("UPDATE dbo.Customers SET Name=@name WHERE Code=N'C2-500';", writer, tx)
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
            snapshots.Add(await StorageSnapshot(oracle, writer, schema));
            Assert.Equal(Warmup + StorageCount, samples.Count);
            Assert.Equal(6, snapshots.Count);
            Assert.Equal(spid, writer.ServerProcessId);
            Assert.Equal(connectionId, writer.ClientConnectionId);
            var first = snapshots[0];
            var last = snapshots[^1];
            Assert.Equal(schema == 22 ? first.Generation + Warmup + StorageCount : -1, last.Generation);
            Assert.Equal(first.Product, last.Product);
            Assert.Equal(first.Warehouse, last.Warehouse);
            await Admission.Execute(oracle, "UPDATE dbo.Customers SET Name=N'Customer 500' WHERE Code=N'C2-500';", Token);
            mayHaveWritten = false;
            fixtureAfter = await Fixture(oracle);
            Assert.Equal(fixtureBefore, fixtureAfter);
            // Fixed equal untimed probes after the measured block and restoration.
            // No observations in the primary/diagnostic timed loops.
            logicalBefore = await LogicalMarkers(oracle, schema);
            for (var i = 0; i < LogicalWorkCount; i++)
            {
                mayHaveWritten = true;
                logicalSamples.Add(await LogicalWork(oracle, writer, spid, i));
            }
            logicalAfter = await LogicalMarkers(oracle, schema);
            Assert.Equal(schema == 22 ? logicalBefore.Generation + LogicalWorkCount : -1, logicalAfter.Generation);
            Assert.Equal(logicalBefore.Product, logicalAfter.Product);
            Assert.Equal(logicalBefore.Warehouse, logicalAfter.Warehouse);
            Assert.Equal(spid, writer.ServerProcessId);
            Assert.Equal(connectionId, writer.ClientConnectionId);
            await Admission.Execute(oracle, "UPDATE dbo.Customers SET Name=N'Customer 500' WHERE Code=N'C2-500';", Token);
            mayHaveWritten = false;
            fixtureAfter = await Fixture(oracle);
            Assert.Equal(fixtureBefore, fixtureAfter);
            complete = true;
        }
        finally
        {
            // Save partial observations even if an assertion, SQL read or cleanup
            // fails. Incomplete evidence remains fatal in the mandatory validator.
            try
            {
                if (mayHaveWritten && oracle.State == ConnectionState.Open)
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    await Admission.Execute(oracle, "UPDATE dbo.Customers SET Name=N'Customer 500' WHERE Code=N'C2-500';",
                        deadline.Token);
                }
            }
            finally
            {
                SaveStorage(block, new { round, schema, database, application, fingerprint, engine,
                    schemaVersions, fluentVersions, fixtureBefore, fixtureAfter, complete,
                    warmup = Warmup, count = StorageCount, window = StorageWindow,
                    sourceSha = Environment.GetEnvironmentVariable("CACHE02_REVIEW_HEAD"),
                    checkoutSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                    runnerImage = Environment.GetEnvironmentVariable("ImageVersion"),
                    spid, connectionId, readyTicks, tickFrequency = Stopwatch.Frequency, samples, snapshots,
                    logicalWorkCount = LogicalWorkCount, logicalBefore, logicalAfter, logicalSamples });
                SqlConnection.ClearPool(writer);
            }
        }
    }
}
