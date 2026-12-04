using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Catalog;
using MyDmsVn.Server.Application.Persistence;
using MyDmsVn.Server.Domain.Catalog;
using MyDmsVn.Server.Infrastructure;
using MyDmsVn.Server.Infrastructure.Operations;
using MyDmsVn.Server.HttpHost;
using Xunit;
using Admission = MyDmsVn.Server.AspNetCoreHost.Tests.CatalogLookupCacheGenerationSqlTests;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

// Exact schema21/22 databases from the guarded CLI on isolated SQL2022.
// The prior discovery-only DDL receipt is retained in the PR history.
[Collection("MasterWriteSql")]
public sealed class CatalogLookupCacheC2SqlTests
{
    private const string Baseline = "MyDmsVnVps07bCiCache02C2Baseline";
    private const string Candidate = "MyDmsVnVps07bCiCache02C2Candidate";
    private const string Upgrade = "MyDmsVnVps07bCiCache02C2Upgrade";
    private const string Fresh = "MyDmsVnVps07bCiCache02C2Fresh";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Admin(string db) => Admission.Connection(
        db == Baseline ? "MYDMSVN_CACHE02C2_BASELINE_SQL" : db == Upgrade ? "MYDMSVN_CACHE02C2_UPGRADE_SQL" : db == Fresh ? "MYDMSVN_CACHE02C2_FRESH_SQL" : "MYDMSVN_CACHE02C2_CANDIDATE_SQL", db, "sa");
    private static string Runtime(string db) => Admission.Connection(
        db == Baseline ? "MYDMSVN_CACHE02C2_BASELINE_RUNTIME_SQL" : db == Upgrade ? "MYDMSVN_CACHE02C2_UPGRADE_RUNTIME_SQL" : "MYDMSVN_CACHE02C2_CANDIDATE_RUNTIME_SQL",
        db, "cache02c2_runtime", pooling: true);
    private static string Root => Environment.GetEnvironmentVariable("GITHUB_WORKSPACE")
        ?? throw new InvalidOperationException("Disposable CI workspace required.");
    private static void Save(string file, object value)
    {
        var path = Path.Combine(Root, "cache02c2");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, file), JsonSerializer.Serialize(value,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
    }
    private static Task<int> Exec(SqlConnection db, string sql, SqlTransaction? tx = null) =>
        Admission.Execute(db, sql, Token, tx);
    private static Task<long> Generation(SqlConnection db, string family, SqlTransaction? tx = null) =>
        Admission.Scalar<long>(db, family switch
        {
            "products" => "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';",
            "warehouses" => "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='warehouses';",
            "customers" => "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='customers';",
            _ => throw new ArgumentOutOfRangeException(nameof(family))
        }, Token, tx);
    private static Task<string> Fixture(SqlConnection db) => Admission.Scalar<string>(db,
        "SELECT (SELECT CustomerId,Code,Name,Address,Phone,TaxCode,IsActive FROM dbo.Customers WHERE Code LIKE N'C2-[0-9]%' ORDER BY CustomerId FOR JSON PATH, INCLUDE_NULL_VALUES);", Token);

    // F75-04: correlate the mandatory untraced timing with its own session and
    // file/GC counters. Do not attach XE or issue a diagnostic SQL command
    // inside the 450-write loop. Counters cover warmup + measured commits.
    private readonly record struct PrimaryPhase(int Index, long BeginTicks, long ExecuteTicks, long CommitTicks, long EndTicks);
    internal sealed record PrimaryWait(string Type, long Tasks, long WaitMs, long SignalMs);
    internal sealed record PrimaryObservation(long ObservedTicks, int Spid, Guid ConnectionId, JsonElement Sql,
        PrimaryWait[] Waits, int[] GcCollections, long AllocatedBytes);

    internal static async Task<PrimaryObservation> ObservePrimaryWriter(SqlConnection oracle, SqlConnection writer, CancellationToken token)
    {
        var spid = writer.ServerProcessId;
        var connectionId = writer.ClientConnectionId;
        Assert.NotEqual(Guid.Empty, connectionId);
        using (var identity = new SqlCommand(@"SELECT COUNT(*) FROM sys.dm_exec_sessions
WHERE session_id=@spid AND original_login_name=N'cache02c2_runtime' AND database_id=DB_ID();", oracle))
        {
            identity.Parameters.AddWithValue("@spid", spid);
            Assert.Equal(1, Assert.IsType<int>(await identity.ExecuteScalarAsync(token)));
        }
        using var command = new SqlCommand(@"SELECT (SELECT
    CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion')) AS engine,
    d.database_id AS databaseId, d.name AS databaseName,
    d.recovery_model_desc AS recoveryModel, d.delayed_durability_desc AS delayedDurability,
    d.compatibility_level AS compatibilityLevel, d.is_read_committed_snapshot_on AS readCommittedSnapshot,
    d.snapshot_isolation_state_desc AS snapshotIsolation, d.log_reuse_wait_desc AS logReuseWait,
    JSON_QUERY((SELECT f.file_id AS fileId, f.type_desc AS [type], f.size AS sizePages,
        f.growth AS growth, f.is_percent_growth AS percentGrowth,
        v.num_of_reads AS [reads], v.num_of_bytes_read AS bytesRead, v.io_stall_read_ms AS readStallMs,
        v.num_of_writes AS [writes], v.num_of_bytes_written AS bytesWritten, v.io_stall_write_ms AS writeStallMs
        FROM sys.database_files f JOIN sys.dm_io_virtual_file_stats(DB_ID(),NULL) v
        ON f.file_id=v.file_id ORDER BY f.file_id FOR JSON PATH)) AS files
    FROM sys.databases d WHERE d.database_id=DB_ID() FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);", oracle);
        using var doc = JsonDocument.Parse(Assert.IsType<string>(await command.ExecuteScalarAsync(token)));
        // Read the DMV directly so a successful zero-row result serializes as
        // an explicit empty array, not a missing JSON property. The writer is
        // idle and remains open on both sides of the observed block.
        using var waitCommand = new SqlCommand(@"SELECT wait_type,waiting_tasks_count,wait_time_ms,signal_wait_time_ms
FROM sys.dm_exec_session_wait_stats WHERE session_id=@spid ORDER BY wait_type;", oracle);
        waitCommand.Parameters.AddWithValue("@spid", spid);
        var waits = new List<PrimaryWait>();
        using (var rows = await waitCommand.ExecuteReaderAsync(token))
            while (await rows.ReadAsync(token))
                waits.Add(new(rows.GetString(0), rows.GetInt64(1), rows.GetInt64(2), rows.GetInt64(3)));
        Assert.Equal(spid, writer.ServerProcessId);
        Assert.Equal(connectionId, writer.ClientConnectionId);
        return new(Stopwatch.GetTimestamp(), spid, connectionId, doc.RootElement.Clone(), waits.ToArray(),
            new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) },
            GC.GetTotalAllocatedBytes(precise: true));
    }

    [Fact]
    public async Task CustomerCandidateGenerationAndNativeWriterQualification()
    {
        await using var baseline = new SqlConnection(Admin(Baseline));
        await using var candidate = new SqlConnection(Admin(Candidate));
        await baseline.OpenAsync(Token);
        await candidate.OpenAsync(Token);
        Assert.Equal(SqlSchemaDefinitionFingerprint.Schema21,
            await SqlSchemaDefinitionFingerprint.ReadCatalogLookupWarehouseGenerationSchemaAsync(baseline, Token));
        Assert.Equal(SqlSchemaDefinitionFingerprint.Schema22,
            await SqlSchemaDefinitionFingerprint.ReadCatalogLookupCustomerGenerationSchemaAsync(candidate, Token));
        Assert.Equal(21, await Admission.Scalar<int>(baseline, "SELECT COUNT(*) FROM dbo.SchemaVersions;", Token));
        Assert.Equal(21, await Admission.Scalar<int>(baseline, "SELECT COUNT(*) FROM dbo.FluentMigratorVersionInfo;", Token));
        Assert.Equal(22, await Admission.Scalar<int>(candidate, "SELECT COUNT(*) FROM dbo.SchemaVersions;", Token));
        Assert.Equal(22, await Admission.Scalar<int>(candidate, "SELECT COUNT(*) FROM dbo.FluentMigratorVersionInfo;", Token));
        foreach (var db in new[] { baseline, candidate })
            Assert.Equal(500, await Admission.Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Customers;", Token));
        var fixture = await Fixture(baseline);
        Assert.Equal(fixture, await Fixture(candidate));
        var script = File.ReadAllText(Path.Combine(Root, "src", "MyDmsVn.Server.DbMigrator",
            "Scripts", "022_CatalogLookupCustomerGeneration.sql")).Replace("\r\n", "\n");
        var reviewed = File.ReadAllText(Path.Combine(Root, "tests", "MyDmsVn.Server.AspNetCoreHost.Tests",
            "Fixtures", "022_CatalogLookupCustomerGeneration.candidate.sql")).Replace("\r\n", "\n");
        // Only the first provenance comment changed when promoting candidate DDL.
        Assert.Equal(reviewed[(reviewed.IndexOf('\n') + 1)..], script[(script.IndexOf('\n') + 1)..]);
        var batches = script.Split("\nGO\n", StringSplitOptions.None);
        Assert.Equal(2, batches.Length);
        var actual = await SqlSchemaDefinitionFingerprint.ReadAsync(candidate, Token);
        Save("candidate-fingerprint.json", new
        {
            baseline = SqlSchemaDefinitionFingerprint.Schema21, candidate = actual,
            engine = await Admission.Scalar<string>(candidate, "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion'));", Token),
            journals = 22, candidateOnly = false,
            fixture = JsonDocument.Parse(fixture).RootElement
        });
        Assert.Equal(SqlSchemaDefinitionFingerprint.Schema22, actual);
        Assert.Null(await SqlSchemaDefinitionFingerprint.ReadCatalogLookupWarehouseGenerationSchemaAsync(candidate, Token));
        Assert.Equal(fixture, await Fixture(candidate));
        Assert.Equal(3, await Admission.Scalar<int>(candidate, "SELECT COUNT(*) FROM dbo.CatalogLookupGeneration;", Token));
        Assert.Equal(0, await Admission.Scalar<int>(candidate,
            "SELECT COUNT(*) FROM dbo.CatalogLookupGeneration WHERE Family='employees';", Token));
        Assert.Equal(0L, await Generation(candidate, "customers"));
        var definition = await Admission.Scalar<string>(candidate,
            "SELECT m.definition FROM sys.sql_modules m JOIN sys.triggers t ON t.object_id=m.object_id WHERE t.object_id=OBJECT_ID(N'dbo.TR_Customers_CatalogLookupGeneration',N'TR') AND t.parent_id=OBJECT_ID(N'dbo.Customers',N'U') AND t.is_disabled=0 AND t.is_instead_of_trigger=0 AND t.is_not_for_replication=0 AND m.uses_ansi_nulls=1 AND m.uses_quoted_identifier=1;", Token);
        Assert.Equal(batches[1].Trim('\r', '\n'), definition.Replace("\r\n", "\n"));
        Assert.Equal(3, await Admission.Scalar<int>(candidate,
            "SELECT COUNT(*) FROM sys.trigger_events WHERE object_id=OBJECT_ID(N'dbo.TR_Customers_CatalogLookupGeneration',N'TR') AND type_desc IN(N'INSERT',N'UPDATE',N'DELETE') AND is_first=0 AND is_last=0;", Token));
        var p = await Generation(candidate, "products");
        var w = await Generation(candidate, "warehouses");
        var g = await Generation(candidate, "customers");
        const string rows = "Code IN(N'C2-GEN-A',N'C2-GEN-B')";
        Assert.Equal(2, await Exec(candidate,
            "INSERT dbo.Customers(Code,Name) VALUES(N'C2-GEN-A',N'first'),(N'C2-GEN-B',N'second');"));
        Assert.Equal(g + 1, await Generation(candidate, "customers"));
        Assert.Equal(2, await Exec(candidate, "UPDATE dbo.Customers SET Name=Name WHERE " + rows + ";"));
        Assert.Equal(0, await Exec(candidate, "UPDATE dbo.Customers SET Name=Name WHERE 1=0;"));
        Assert.Equal(g + 2, await Generation(candidate, "customers"));
        using (var tx = candidate.BeginTransaction())
        {
            Assert.Equal(2, await Exec(candidate, "UPDATE dbo.Customers SET IsActive=0 WHERE " + rows + ";", tx));
            Assert.Equal(g + 3, await Generation(candidate, "customers", tx));
            tx.Rollback();
        }
        Assert.Equal(g + 2, await Generation(candidate, "customers"));
        Assert.Equal(2, await Admission.Scalar<int>(candidate, "SELECT COUNT(*) FROM dbo.Customers WHERE IsActive=1 AND " + rows + ";", Token));
        Assert.Equal(2, await Exec(candidate, "DELETE dbo.Customers WHERE " + rows + ";"));
        Assert.Equal(0, await Exec(candidate, "DELETE dbo.Customers WHERE " + rows + ";"));
        Assert.Equal(g + 3, await Generation(candidate, "customers"));
        Assert.Equal(p, await Generation(candidate, "products"));
        Assert.Equal(w, await Generation(candidate, "warehouses"));
        foreach (var fault in new[] { "DELETE dbo.CatalogLookupGeneration WHERE Family='customers';",
            "UPDATE dbo.CatalogLookupGeneration SET Generation=9223372036854775807 WHERE Family='customers';" })
        {
            using var tx = candidate.BeginTransaction();
            await Exec(candidate, fault, tx);
            try
            {
                var error = await Assert.ThrowsAsync<SqlException>(() =>
                    Exec(candidate, "INSERT dbo.Customers(Code,Name) VALUES(N'C2-FAIL',N'never committed');", tx));
                Assert.Contains(error.Errors.Cast<SqlError>(), e => e.Number == 51822);
            }
            finally { if (tx.Connection != null) tx.Rollback(); }
            Assert.Equal(g + 3, await Generation(candidate, "customers"));
            Assert.Equal(0, await Admission.Scalar<int>(candidate, "SELECT COUNT(*) FROM dbo.Customers WHERE Code=N'C2-FAIL';", Token));
        }
        Save("generation.json", new { before = g, after = await Generation(candidate, "customers"),
            productsBefore = p, productsAfter = await Generation(candidate, "products"),
            warehousesBefore = w, warehousesAfter = await Generation(candidate, "warehouses"),
            affectedRows = new[] {2, 2, 0, 2, 2, 0}, missingAndExhaustedRefused = true });
        // Restricted runtime role may read but not change marker or trigger.
        var validator = new SqlWebRuntimePrincipalValidator(requireResolution: true,
            requireDesktopApi: true, requireCatalogLookupGeneration: true);
        foreach (var db in new[] { Baseline, Candidate })
        {
            await validator.ValidateAsync(Runtime(db), Token);
            await using var connection = new SqlConnection(Runtime(db));
            await connection.OpenAsync(Token);
            Assert.Equal(1, await Admission.Scalar<int>(connection,
                "SELECT HAS_PERMS_BY_NAME(N'dbo.CatalogLookupGeneration',N'OBJECT',N'SELECT');", Token));
            foreach (var permission in new[] { "INSERT", "UPDATE", "DELETE", "ALTER", "CONTROL" })
                Assert.Equal(0, await Admission.Scalar<int>(connection,
                    "SELECT ISNULL(HAS_PERMS_BY_NAME(N'dbo.CatalogLookupGeneration',N'OBJECT',N'" + permission + "'),0);", Token));
            await Assert.ThrowsAsync<SqlException>(() => Exec(connection, "UPDATE dbo.CatalogLookupGeneration SET Generation=0;"));
            Assert.Equal(0, await Admission.Scalar<int>(connection,
                "SELECT ISNULL(HAS_PERMS_BY_NAME(N'dbo.Customers',N'OBJECT',N'ALTER'),0);", Token));
        }
        // Actual native LINQ-to-DB repository path, tagged and observed in XE.
        // A commit and a rollback on each schema, same input; do not auto-retry.
        foreach (var schema in new[] { 21, 22 })
        {
            var name = schema == 21 ? Baseline : Candidate;
            var oracle = schema == 21 ? baseline : candidate;
            var productBefore = await Generation(oracle, "products");
            var warehouseBefore = await Generation(oracle, "warehouses");
            var customerBefore = schema == 22 ? await Generation(oracle, "customers") : -1L;
            await using var trace = await CatalogLookupProductWriterTrace.StartAsync(oracle, Token, "Customers", "cache02c2/native-xe-schema" + schema);
            var tagged = new SqlConnectionStringBuilder(Runtime(name)) { ApplicationName = trace.ApplicationName }.ConnectionString;
            var services = new ServiceCollection();
            services.AddSqlPersistence(tagged, catalogRowVersion: true);
            using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
            var query = scope.ServiceProvider.GetRequiredService<ICustomerQueryService>();
            var receipts = new List<object>();
            try
            {
                foreach (var commit in new[] { true, false })
                {
                    var customer = new Customer { Code = commit ? "C2-NATIVE" : "C2-ROLLBACK", Name = "Original",
                        Address = "Original address", Phone = "000", TaxCode = "001" };
                    string initialVersion, updatedVersion;
                    using (var uow = factory.Create())
                    {
                        uow.BeginTransaction();
                        var repo = uow.Repository<ICatalogWriteRepository>();
                        customer.Id = await repo.InsertCustomerAsync(customer, Token);
                        Assert.True(customer.Id > 0);
                        var original = Assert.IsType<byte[]>(customer.RowVersion);
                        Assert.Equal(8, original.Length);
                        initialVersion = Convert.ToHexString(original);
                        customer.Name = "Updated";
                        customer.Address = "Changed address";
                        customer.Phone = "111";
                        customer.TaxCode = "002";
                        customer.UpdatedAtUtc = DateTime.UtcNow;
                        var updated = Assert.IsType<Customer>(await repo.UpdateCustomerAsync(customer, Token));
                        var version = Assert.IsType<byte[]>(updated.RowVersion);
                        Assert.Equal(8, version.Length);
                        updatedVersion = Convert.ToHexString(version);
                        Assert.NotEqual(initialVersion, updatedVersion);
                        Assert.True(await ((ICatalogVersionedActiveRepository)repo).SetCustomerActiveAsync(customer.Id, false, DateTime.UtcNow, null, version, Token));
                        if (commit) uow.Commit(); else uow.Rollback();
                    }
                    if (commit)
                    {
                        Assert.Equal(customer.Id, await Admission.Scalar<int>(oracle, "SELECT CustomerId FROM dbo.Customers WHERE Code=N'C2-NATIVE';", Token));
                        var persisted = Assert.IsType<CustomerDto>(await query.GetByIdAsync(customer.Id, Token));
                        Assert.Equal("Updated", persisted.Name);
                        Assert.Equal("Changed address", persisted.Address);
                        Assert.Equal("111", persisted.Phone);
                        Assert.Equal("002", persisted.TaxCode);
                        Assert.False(persisted.IsActive);
                        Assert.NotNull(persisted.RowVersion);
                        Assert.Empty(await query.LookupAsync(new CatalogLookupRequest("C2-NATIVE", 25), Token));
                    }
                    else
                        Assert.Equal(0, await Admission.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.Customers WHERE Code=N'C2-ROLLBACK';", Token));
                    Assert.Equal(schema == 22 ? customerBefore + 3 : -1,
                        schema == 22 ? await Generation(oracle, "customers") : -1);
                    receipts.Add(new { commit, customer.Id, initialVersion, updatedVersion });
                }
                Assert.Equal(productBefore, await Generation(oracle, "products"));
                Assert.Equal(warehouseBefore, await Generation(oracle, "warehouses"));
                await trace.AssertWriterCommandsAsync(Token);
            }
            finally
            {
                Save("native-schema" + schema + ".json", new { schema, application = trace.ApplicationName, receipts,
                    customerBefore, customerAfter = schema == 22 ? await Generation(oracle, "customers") : -1,
                    productBefore, productAfter = await Generation(oracle, "products"),
                    warehouseBefore, warehouseAfter = await Generation(oracle, "warehouses") });
            }
        }
        // Separate direct committed profile-update timing. Three rotated
        // rounds, same fixture and pooling, no trace attached to timed work.
        const int warmup = 50, count = 400;
        for (var round = 1; round <= 3; round++)
        {
            foreach (var schema in round % 2 == 1 ? new[] {21, 22} : new[] {22, 21})
            {
                var oracle = schema == 21 ? baseline : candidate;
                var before = schema == 22 ? await Generation(oracle, "customers") : -1L;
                var productBefore = await Generation(oracle, "products");
                var warehouseBefore = await Generation(oracle, "warehouses");
                var samples = new List<double>(count);
                var phases = new List<PrimaryPhase>(warmup + count);
                await using var db = new SqlConnection(Runtime(schema == 21 ? Baseline : Candidate));
                await db.OpenAsync(Token);
                // Force deferred SqlClient pool reset before observation and warmups.
                var writerSpid = await Admission.Scalar<int>(db, "SELECT CONVERT(int,@@SPID);", Token);
                Assert.Equal(db.ServerProcessId, writerSpid);
                var preflight = new { spid = writerSpid, connectionId = db.ClientConnectionId, readyTicks = Stopwatch.GetTimestamp() };
                var observationBefore = await ObservePrimaryWriter(oracle, db, Token);
                Assert.Equal(preflight.spid, observationBefore.Spid);
                Assert.Equal(preflight.connectionId, observationBefore.ConnectionId);
                PrimaryObservation? observationAfter = null;
                long? after = null, productAfter = null, warehouseAfter = null;
                var complete = false;
                try
                {
                    for (var i = -warmup; i < count; i++)
                    {
                        var start = Stopwatch.GetTimestamp();
                        using var tx = db.BeginTransaction();
                        using var cmd = new SqlCommand("UPDATE dbo.Customers SET Name=@name WHERE Code=N'C2-500';", db, tx);
                        cmd.Parameters.Add("@name", System.Data.SqlDbType.NVarChar, 256).Value =
                            "C2 Writer " + i.ToString(CultureInfo.InvariantCulture);
                        var execute = Stopwatch.GetTimestamp();
                        var affected = await cmd.ExecuteNonQueryAsync(Token);
                        var commit = Stopwatch.GetTimestamp();
                        Assert.Equal(1, affected);
                        await tx.CommitAsync(Token);
                        var finish = Stopwatch.GetTimestamp();
                        if (i >= 0) samples.Add(Stopwatch.GetElapsedTime(start, finish).TotalMilliseconds);
                        phases.Add(new(i, start, execute, commit, finish));
                    }
                    complete = true;
                }
                finally
                {
                    try
                    {
                        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                        observationAfter = await ObservePrimaryWriter(oracle, db, deadline.Token);
                        after = schema == 22 ? await Admission.Scalar<long>(oracle, "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='customers';", deadline.Token) : -1;
                        productAfter = await Admission.Scalar<long>(oracle, "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';", deadline.Token);
                        warehouseAfter = await Admission.Scalar<long>(oracle, "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='warehouses';", deadline.Token);
                    }
                    finally
                    {
                        // Retain original measured samples even if post-block observations fail.
                        try
                        {
                            Save($"writer-r{round}-schema{schema}.json", new { round, schema, warmup, count, samples,
                                generationBefore = before, generationAfter = after, productBefore, productAfter,
                                warehouseBefore, warehouseAfter, complete, tickFrequency = Stopwatch.Frequency, phases,
                                preflight, observationBefore, observationAfter,
                                sourceSha = Environment.GetEnvironmentVariable("CACHE02_REVIEW_HEAD"),
                                checkoutSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                                runnerImage = Environment.GetEnvironmentVariable("ImageVersion") });
                        }
                        finally
                        {
                            await Admission.Execute(oracle, "UPDATE dbo.Customers SET Name=N'Customer 500' WHERE Code=N'C2-500';", CancellationToken.None);
                        }
                    }
                }
                Assert.Equal(schema == 22 ? before + warmup + count : -1, after!.Value);
                Assert.Equal(productBefore, productAfter!.Value);
                Assert.Equal(warehouseBefore, warehouseAfter!.Value);
                Assert.Equal(warmup + count, phases.Count);
                Assert.NotNull(observationAfter);
                Assert.Equal(observationBefore.Spid, observationAfter.Spid);
                Assert.Equal(observationBefore.ConnectionId, observationAfter.ConnectionId);
                Assert.Equal(count, samples.Count);
            }
        }
        Assert.Equal(fixture, await Fixture(baseline));
        Assert.Equal(fixture, await Fixture(candidate));
    }

    [Fact]
    public async Task ExactSchema22FreshAndUpgradeRefuseDriftAndWrongMode()
    {
        foreach (var name in new[] { Fresh, Upgrade })
        {
            await using var db = new SqlConnection(Admin(name));
            await db.OpenAsync(Token);
            Assert.Equal(SqlSchemaDefinitionFingerprint.Schema22,
                await SqlSchemaDefinitionFingerprint.ReadCatalogLookupCustomerGenerationSchemaAsync(db, Token));
            Assert.Equal(22, await Admission.Scalar<int>(db, "SELECT COUNT(*) FROM dbo.SchemaVersions;", Token));
            Assert.Equal(22, await Admission.Scalar<int>(db, "SELECT COUNT(*) FROM dbo.FluentMigratorVersionInfo;", Token));
            Assert.Equal(SchemaCompatibilityStatus.Compatible,
                (await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(db, Token, requireCustomerGeneration: true)).Status);
            Assert.Equal(SchemaCompatibilityStatus.TooNew,
                (await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(db, Token, requireWarehouseGeneration: true)).Status);
            async Task Refuse(string change, string restore)
            {
                await Exec(db, change);
                try
                {
                    Assert.Null(await SqlSchemaDefinitionFingerprint.ReadCatalogLookupCustomerGenerationSchemaAsync(db, Token));
                    Assert.Equal(SchemaCompatibilityStatus.Partial,
                        (await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(db, Token, requireCustomerGeneration: true)).Status);
                }
                finally { await Admission.Execute(db, restore, CancellationToken.None); }
                Assert.Equal(SqlSchemaDefinitionFingerprint.Schema22,
                    await SqlSchemaDefinitionFingerprint.ReadCatalogLookupCustomerGenerationSchemaAsync(db, Token));
            }
            foreach (var table in new[] { "Customers", "Products", "Warehouses" })
                await Refuse($"DISABLE TRIGGER dbo.TR_{table}_CatalogLookupGeneration ON dbo.{table};",
                    $"ENABLE TRIGGER dbo.TR_{table}_CatalogLookupGeneration ON dbo.{table};");
            await Refuse("CREATE TABLE dbo.Cache02C2Unexpected(Id int NOT NULL);", "DROP TABLE dbo.Cache02C2Unexpected;");
            await Refuse("INSERT dbo.CatalogLookupGeneration(Family,Generation) VALUES('employees',0);",
                "DELETE dbo.CatalogLookupGeneration WHERE Family='employees';");
            var generation = await Generation(db, "customers");
            await Refuse("DELETE dbo.CatalogLookupGeneration WHERE Family='customers';",
                "INSERT dbo.CatalogLookupGeneration(Family,Generation) VALUES('customers'," + generation.ToString(CultureInfo.InvariantCulture) + ");");
            const string prefix = "MyDmsVn.Server.DbMigrator.Scripts.";
            const string file = "022_CatalogLookupCustomerGeneration.sql";
            await Exec(db, "UPDATE dbo.SchemaVersions SET ScriptName=N'" + file + "' WHERE ScriptName=N'" + prefix + file + "';");
            try
            {
                Assert.Equal(SchemaCompatibilityStatus.UnknownHistory,
                    (await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(db, Token, requireCustomerGeneration: true)).Status);
            }
            finally
            {
                await Admission.Execute(db, "UPDATE dbo.SchemaVersions SET ScriptName=N'" + prefix + file + "' WHERE ScriptName=N'" + file + "';", CancellationToken.None);
            }
        }
        foreach (var database in new[] { Baseline, Upgrade })
        foreach (var mode in new[] { "enabled", "schema21", "schema22" })
        foreach (var enabled in new[] { false, true })
        {
            var expected = mode == "enabled" || (database == Upgrade && mode == "schema21")
                ? SchemaCompatibilityStatus.TooNew
                : database == Baseline && mode == "schema22" ? SchemaCompatibilityStatus.TooOld : SchemaCompatibilityStatus.Compatible;
            var settings = VpsCatalogLookupCacheTests.Settings(coordinated: true);
            settings["MYDMSVN_WEB_SQL_CONNECTION_STRING"] = Runtime(database);
            settings["MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA"] = mode;
            settings["MYDMSVN_CATALOG_LOOKUP_CACHE"] = enabled ? "enabled" : "disabled";
            settings["MYDMSVN_PERMISSION_CACHE"] = enabled ? "enabled" : "disabled";
            var services = new ServiceCollection();
            services.AddVps10HostServices(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
            using var provider = services.BuildServiceProvider();
            var result = await provider.GetRequiredService<ISchemaCompatibilityChecker>().CheckAsync(Token);
            Assert.Equal(expected, result.Status);
            if (result.IsCompatible)
                await provider.GetRequiredService<IRuntimeSqlPrincipalValidator>().ValidateAsync(Runtime(database), Token);
        }
        Save("exact-admission.json", new { schema = 22, fingerprint = SqlSchemaDefinitionFingerprint.Schema22,
            fresh = true, upgrade = true, compositionCases = 12, driftRefused = true, employeeMarkerRefused = true });
    }

    [Fact]
    public async Task RestrictedCustomerBootstrapAndGrantDrift()
    {
        await using var oracle = new SqlConnection(Admin(Upgrade));
        await oracle.OpenAsync(Token);
        var runtime = Runtime(Upgrade);
        var validator = new SqlWebRuntimePrincipalValidator(requireResolution: true, requireDesktopApi: true, requireCatalogLookupGeneration: true);
        var before = await Generation(oracle, "customers");
        var products = await Generation(oracle, "products");
        var warehouses = await Generation(oracle, "warehouses");
        await using (var db = new SqlConnection(runtime))
        {
            await db.OpenAsync(Token);
            using var command = new SqlCommand(MyDmsVn.Vps04a.SqlBootstrap.CatalogBootstrapCustomerSql.InsertReturningId, db);
            command.Parameters.AddWithValue("@code", "C2-BOOTSTRAP");
            command.Parameters.AddWithValue("@name", "Customer bootstrap");
            using var reader = await command.ExecuteReaderAsync(Token);
            Assert.True(await reader.ReadAsync(Token));
            Assert.Equal(1, reader.FieldCount);
            var id = reader.GetInt32(0);
            Assert.False(await reader.ReadAsync(Token));
            Assert.False(await reader.NextResultAsync(Token));
            Assert.Equal(id, await Admission.Scalar<int>(oracle, "SELECT CustomerId FROM dbo.Customers WHERE Code=N'C2-BOOTSTRAP';", Token));
        }
        Assert.Equal(before + 1, await Generation(oracle, "customers"));
        Assert.Equal(products, await Generation(oracle, "products"));
        Assert.Equal(warehouses, await Generation(oracle, "warehouses"));
        async Task Refuse(string change, string restore, string code)
        {
            await Exec(oracle, change);
            try
            {
                var error = await Assert.ThrowsAsync<DesktopStartupException>(() => validator.ValidateAsync(runtime, Token));
                Assert.Equal(code, error.Code);
            }
            finally { await Admission.Execute(oracle, restore, CancellationToken.None); }
            await validator.ValidateAsync(runtime, Token);
        }
        await Refuse("REVOKE SELECT ON OBJECT::dbo.CatalogLookupGeneration FROM MyDmsVnWebRuntimeRole;",
            "GRANT SELECT ON OBJECT::dbo.CatalogLookupGeneration TO MyDmsVnWebRuntimeRole;", "Security.WebRuntimePrincipalUnderprivileged");
        await Refuse("GRANT UPDATE ON OBJECT::dbo.CatalogLookupGeneration TO cache02c2_runtime;",
            "REVOKE UPDATE ON OBJECT::dbo.CatalogLookupGeneration FROM cache02c2_runtime;", "Security.WebRuntimePrincipalOverprivileged");
        await Refuse("GRANT ALTER ON OBJECT::dbo.Customers TO cache02c2_runtime;",
            "REVOKE ALTER ON OBJECT::dbo.Customers FROM cache02c2_runtime;", "Security.WebRuntimePrincipalOverprivileged");
        Save("bootstrap-grants.json", new { identityAndResultSetVerified = true, markerBefore = before,
            markerAfter = await Generation(oracle, "customers"), grantCases = 3 });
    }

    [Fact]
    public async Task ActualCustomerJournalConflictReplayAndRollbackPreserveOtherMarkers() =>
        await MasterWriteCatalogRuntimeSqlTests.RunCatalogMutationMatrix(
            "customers", "Customers", "CustomerId", "Customers", productGeneration: false, customerCandidate: true);

    [Theory]
    [InlineData("Products", "products", "C2-P")]
    [InlineData("Warehouses", "warehouses", "C2-W")]
    public async Task IndependentCustomerAndOtherFamilyWriters(string table, string family, string prefix)
    {
        await using var oracle = new SqlConnection(Admin(Upgrade));
        await using var a = new SqlConnection(Runtime(Upgrade));
        await using var b = new SqlConnection(Runtime(Upgrade));
        await oracle.OpenAsync(Token);
        await a.OpenAsync(Token);
        await b.OpenAsync(Token);
        var g = await Generation(oracle, "customers");
        var other = await Generation(oracle, family);
        var independent = family == "products" ? "warehouses" : "products";
        var third = await Generation(oracle, independent);
        using (var tx = a.BeginTransaction())
        {
            Assert.Equal(1, await Exec(a, "UPDATE dbo.Customers SET Name=Name WHERE Code=N'C2-RACE-A';", tx));
            Assert.Equal(1, await Exec(b, $"UPDATE dbo.{table} SET Name=Name WHERE Code=N'{prefix}1';"));
            tx.Rollback();
        }
        Assert.Equal(g, await Generation(oracle, "customers"));
        Assert.Equal(other + 1, await Generation(oracle, family));
        using (var tx = a.BeginTransaction())
        {
            Assert.Equal(1, await Exec(a, $"UPDATE dbo.{table} SET Name=Name WHERE Code=N'{prefix}1';", tx));
            Assert.Equal(1, await Exec(b, "UPDATE dbo.Customers SET Name=Name WHERE Code=N'C2-RACE-A';"));
            tx.Rollback();
        }
        Assert.Equal(g + 1, await Generation(oracle, "customers"));
        Assert.Equal(other + 1, await Generation(oracle, family));
        Assert.Equal(third, await Generation(oracle, independent));
        Save("independence-" + family + ".json", new { family, customerBefore = g, customerAfter = g + 1,
            otherBefore = other, otherAfter = other + 1, thirdBefore = third, thirdAfter = third });
    }

    [Fact]
    public async Task CustomerMarkerContentionAndRollback()
    {
        await using var oracle = new SqlConnection(Admin(Upgrade));
        await using var first = new SqlConnection(Runtime(Upgrade));
        await using var second = new SqlConnection(Runtime(Upgrade));
        await oracle.OpenAsync(Token);
        await first.OpenAsync(Token);
        await second.OpenAsync(Token);
        var firstSpid = await Admission.Scalar<int>(first, "SELECT CONVERT(int,@@SPID);", Token);
        var secondSpid = await Admission.Scalar<int>(second, "SELECT CONVERT(int,@@SPID);", Token);
        var g = await Generation(oracle, "customers");
        var p = await Generation(oracle, "products");
        var w = await Generation(oracle, "warehouses");
        var initial = await Admission.Scalar<string>(oracle, "SELECT Name FROM dbo.Customers WHERE Code=N'C2-RACE-A';", Token);
        using var tx = first.BeginTransaction();
        Assert.Equal(1, await Exec(first, "UPDATE dbo.Customers SET Name=N'Uncommitted' WHERE Code=N'C2-RACE-A';", tx));
        var pending = Exec(second, "UPDATE dbo.Customers SET Name=Name WHERE Code=N'C2-RACE-B';");
        string? wait = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            while (!pending.IsCompleted)
            {
                using var cmd = new SqlCommand("SELECT wait_type FROM sys.dm_exec_requests WHERE session_id=@waiter AND blocking_session_id=@owner;", oracle);
                cmd.Parameters.AddWithValue("@waiter", secondSpid);
                cmd.Parameters.AddWithValue("@owner", firstSpid);
                wait = await cmd.ExecuteScalarAsync(deadline.Token) as string;
                if (wait?.StartsWith("LCK_M_", StringComparison.Ordinal) == true) break;
                await Task.Delay(20, deadline.Token);
            }
            Assert.NotNull(wait);
            Assert.StartsWith("LCK_M_", wait, StringComparison.Ordinal);
            Assert.False(pending.IsCompleted);
        }
        finally { if (tx.Connection != null) tx.Rollback(); }
        Assert.Equal(1, await pending);
        Assert.Equal(g + 1, await Generation(oracle, "customers"));
        Assert.Equal(p, await Generation(oracle, "products"));
        Assert.Equal(w, await Generation(oracle, "warehouses"));
        Assert.Equal(initial, await Admission.Scalar<string>(oracle, "SELECT Name FROM dbo.Customers WHERE Code=N'C2-RACE-A';", Token));
        Save("customer-contention.json", new { firstSpid, secondSpid, wait, before = g, after = g + 1,
            firstRolledBack = true, secondCommitted = true });
    }

    [Theory]
    [InlineData("Products", "products", "C2-P")]
    [InlineData("Warehouses", "warehouses", "C2-W")]
    public async Task OppositeOrderCustomerAndOtherFamilyDeadlockAndRetry(string table, string family, string prefix)
    {
        await using var oracle = new SqlConnection(Admin(Upgrade));
        await using var a = new SqlConnection(Runtime(Upgrade));
        await using var b = new SqlConnection(Runtime(Upgrade));
        await oracle.OpenAsync(Token);
        await a.OpenAsync(Token);
        await b.OpenAsync(Token);
        await Exec(a, "SET DEADLOCK_PRIORITY NORMAL;");
        await Exec(b, "SET DEADLOCK_PRIORITY LOW;");
        var aSpid = await Admission.Scalar<int>(a, "SELECT CONVERT(int,@@SPID);", Token);
        var bSpid = await Admission.Scalar<int>(b, "SELECT CONVERT(int,@@SPID);", Token);
        var g = await Generation(oracle, "customers");
        var other = await Generation(oracle, family);
        var thirdFamily = family == "products" ? "warehouses" : "products";
        var third = await Generation(oracle, thirdFamily);
        var initialCustomerB = await Admission.Scalar<string>(oracle, "SELECT Name FROM dbo.Customers WHERE Code=N'C2-RACE-B';", Token);
        var initialOther1 = await Admission.Scalar<string>(oracle, $"SELECT Name FROM dbo.{table} WHERE Code=N'{prefix}1';", Token);
        using var ta = a.BeginTransaction();
        using var tb = b.BeginTransaction();
        Task<int>? waiting = null;
        string? waitType = null;
        try
        {
            Assert.Equal(1, await Exec(a, "UPDATE dbo.Customers SET Name=N'Winner customer' WHERE Code=N'C2-RACE-A';", ta));
            Assert.Equal(1, await Exec(b, $"UPDATE dbo.{table} SET Name=N'Victim other' WHERE Code=N'{prefix}1';", tb));
            waiting = Exec(a, $"UPDATE dbo.{table} SET Name=N'Winner other' WHERE Code=N'{prefix}2';", ta);
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                while (!waiting.IsCompleted)
                {
                    using var cmd = new SqlCommand("SELECT wait_type FROM sys.dm_exec_requests WHERE session_id=@a AND blocking_session_id=@b;", oracle);
                    cmd.Parameters.AddWithValue("@a", aSpid);
                    cmd.Parameters.AddWithValue("@b", bSpid);
                    waitType = await cmd.ExecuteScalarAsync(deadline.Token) as string;
                    if (waitType?.StartsWith("LCK_M_", StringComparison.Ordinal) == true) break;
                    await Task.Delay(20, deadline.Token);
                }
            }
            Assert.NotNull(waitType);
            Assert.StartsWith("LCK_M_", waitType, StringComparison.Ordinal);
            Assert.False(waiting.IsCompleted);
            var error = await Assert.ThrowsAsync<SqlException>(() =>
                Exec(b, "UPDATE dbo.Customers SET Name=N'Victim customer' WHERE Code=N'C2-RACE-B';", tb));
            Assert.Equal(1205, error.Number);
            Assert.Equal(1, await waiting);
            ta.Commit();
        }
        finally
        {
            if (tb.Connection != null) { try { tb.Rollback(); } catch (InvalidOperationException) { } }
            if (waiting != null && !waiting.IsCompleted) { try { await waiting; } catch (SqlException) { } }
            if (ta.Connection != null) ta.Rollback();
        }
        Assert.Equal(g + 1, await Generation(oracle, "customers"));
        Assert.Equal(other + 1, await Generation(oracle, family));
        Assert.Equal(initialCustomerB, await Admission.Scalar<string>(oracle, "SELECT Name FROM dbo.Customers WHERE Code=N'C2-RACE-B';", Token));
        Assert.Equal(initialOther1, await Admission.Scalar<string>(oracle, $"SELECT Name FROM dbo.{table} WHERE Code=N'{prefix}1';", Token));
        Assert.Equal("Winner customer", await Admission.Scalar<string>(oracle, "SELECT Name FROM dbo.Customers WHERE Code=N'C2-RACE-A';", Token));
        Assert.Equal("Winner other", await Admission.Scalar<string>(oracle, $"SELECT Name FROM dbo.{table} WHERE Code=N'{prefix}2';", Token));
        using (var retry = b.BeginTransaction())
        {
            Assert.Equal(1, await Exec(b, $"UPDATE dbo.{table} SET Name=N'Victim other' WHERE Code=N'{prefix}1';", retry));
            Assert.Equal(1, await Exec(b, "UPDATE dbo.Customers SET Name=N'Victim customer' WHERE Code=N'C2-RACE-B';", retry));
            retry.Commit();
        }
        Assert.Equal(g + 2, await Generation(oracle, "customers"));
        Assert.Equal(other + 2, await Generation(oracle, family));
        Assert.Equal(third, await Generation(oracle, thirdFamily));
        Assert.Equal("Victim other", await Admission.Scalar<string>(oracle, $"SELECT Name FROM dbo.{table} WHERE Code=N'{prefix}1';", Token));
        Assert.Equal("Victim customer", await Admission.Scalar<string>(oracle, "SELECT Name FROM dbo.Customers WHERE Code=N'C2-RACE-B';", Token));
        Save("deadlock-" + family + ".json", new { family, aSpid, bSpid, waitType, victimError = 1205,
            customerBefore = g, customerAfterWinner = g + 1, customerAfterRetry = g + 2,
            otherBefore = other, otherAfterWinner = other + 1, otherAfterRetry = other + 2,
            thirdBefore = third, thirdAfter = third, victimRollbackVerified = true, retryCommitted = true });
        await Exec(b, "SET DEADLOCK_PRIORITY NORMAL;");
    }
}
