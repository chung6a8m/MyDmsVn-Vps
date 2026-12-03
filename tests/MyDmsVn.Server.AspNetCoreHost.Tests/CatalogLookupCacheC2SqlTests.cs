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
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Catalog;
using MyDmsVn.Server.Application.Persistence;
using MyDmsVn.Server.Domain.Catalog;
using MyDmsVn.Server.Infrastructure;
using MyDmsVn.Server.Infrastructure.Operations;
using Xunit;
using Admission = MyDmsVn.Server.AspNetCoreHost.Tests.CatalogLookupCacheGenerationSqlTests;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

// First C2 checkpoint: actual Customer DDL and native repository writers on
// isolated SQL2022. This does not admit or distribute schema22. Keep the
// shipped migration registry and exact schema21 admission unchanged until the
// independently reviewed candidate fingerprint and writer evidence exist.
[Collection("MasterWriteSql")]
public sealed class CatalogLookupCacheC2SqlTests
{
    private const string Baseline = "MyDmsVnVps07bCiCache02C2Baseline";
    private const string Candidate = "MyDmsVnVps07bCiCache02C2Candidate";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Admin(string db) => Admission.Connection(
        db == Baseline ? "MYDMSVN_CACHE02C2_BASELINE_SQL" : "MYDMSVN_CACHE02C2_CANDIDATE_SQL", db, "sa");
    private static string Runtime(string db) => Admission.Connection(
        db == Baseline ? "MYDMSVN_CACHE02C2_BASELINE_RUNTIME_SQL" : "MYDMSVN_CACHE02C2_CANDIDATE_RUNTIME_SQL",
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

    [Fact]
    public async Task CustomerCandidateGenerationAndNativeWriterQualification()
    {
        await using var baseline = new SqlConnection(Admin(Baseline));
        await using var candidate = new SqlConnection(Admin(Candidate));
        await baseline.OpenAsync(Token);
        await candidate.OpenAsync(Token);
        foreach (var db in new[] { baseline, candidate })
        {
            Assert.Equal(SqlSchemaDefinitionFingerprint.Schema21,
                await SqlSchemaDefinitionFingerprint.ReadCatalogLookupWarehouseGenerationSchemaAsync(db, Token));
            Assert.Equal(21, await Admission.Scalar<int>(db, "SELECT COUNT(*) FROM dbo.SchemaVersions;", Token));
            Assert.Equal(21, await Admission.Scalar<int>(db, "SELECT COUNT(*) FROM dbo.FluentMigratorVersionInfo;", Token));
            Assert.Equal(500, await Admission.Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Customers;", Token));
        }
        var fixture = await Fixture(baseline);
        Assert.Equal(fixture, await Fixture(candidate));
        var script = File.ReadAllText(Path.Combine(Root, "tests", "MyDmsVn.Server.AspNetCoreHost.Tests",
            "Fixtures", "022_CatalogLookupCustomerGeneration.candidate.sql")).Replace("\r\n", "\n");
        var batches = script.Split("\nGO\n", StringSplitOptions.None);
        Assert.Equal(2, batches.Length);
        // Demonstrate a fault between seed and trigger cannot strand the marker.
        using (var tx = candidate.BeginTransaction())
        {
            await Exec(candidate, batches[0].Trim('\r', '\n'), tx);
            Assert.Equal(0L, await Generation(candidate, "customers", tx));
            tx.Rollback();
        }
        Assert.Equal(SqlSchemaDefinitionFingerprint.Schema21,
            await SqlSchemaDefinitionFingerprint.ReadCatalogLookupWarehouseGenerationSchemaAsync(candidate, Token));
        // All candidate DDL in one transaction; never apply to a non-disposable DB.
        using (var tx = candidate.BeginTransaction())
        {
            foreach (var batch in batches)
                await Exec(candidate, batch.Trim('\r', '\n'), tx);
            tx.Commit();
        }
        var actual = await SqlSchemaDefinitionFingerprint.ReadAsync(candidate, Token);
        Save("candidate-fingerprint.json", new
        {
            baseline = SqlSchemaDefinitionFingerprint.Schema21, candidate = actual,
            engine = await Admission.Scalar<string>(candidate, "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion'));", Token),
            journals = 21, candidateOnly = true, rollbackBeforeTriggerVerified = true,
            fixture = JsonDocument.Parse(fixture).RootElement
        });
        Assert.NotEqual(SqlSchemaDefinitionFingerprint.Schema21, actual);
        Assert.Null(await SqlSchemaDefinitionFingerprint.ReadCatalogLookupWarehouseGenerationSchemaAsync(candidate, Token));
        Assert.Equal(21, await Admission.Scalar<int>(candidate, "SELECT COUNT(*) FROM dbo.SchemaVersions;", Token));
        Assert.Equal(21, await Admission.Scalar<int>(candidate, "SELECT COUNT(*) FROM dbo.FluentMigratorVersionInfo;", Token));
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
                await using var db = new SqlConnection(Runtime(schema == 21 ? Baseline : Candidate));
                await db.OpenAsync(Token);
                try
                {
                    for (var i = -warmup; i < count; i++)
                    {
                        var start = Stopwatch.GetTimestamp();
                        using var tx = db.BeginTransaction();
                        using var cmd = new SqlCommand("UPDATE dbo.Customers SET Name=@name WHERE Code=N'C2-500';", db, tx);
                        cmd.Parameters.Add("@name", System.Data.SqlDbType.NVarChar, 256).Value =
                            "C2 Writer " + i.ToString(CultureInfo.InvariantCulture);
                        Assert.Equal(1, await cmd.ExecuteNonQueryAsync(Token));
                        await tx.CommitAsync(Token);
                        if (i >= 0) samples.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    }
                }
                finally
                {
                    var after = schema == 22 ? await Generation(oracle, "customers") : -1;
                    Save($"writer-r{round}-schema{schema}.json", new { round, schema, warmup, count, samples, generationBefore = before,
                        generationAfter = after, productBefore, productAfter = await Generation(oracle, "products"),
                        warehouseBefore, warehouseAfter = await Generation(oracle, "warehouses") });
                    await Exec(oracle, "UPDATE dbo.Customers SET Name=N'Customer 500' WHERE Code=N'C2-500';");
                    Assert.Equal(schema == 22 ? before + warmup + count : -1, after);
                    Assert.Equal(productBefore, await Generation(oracle, "products"));
                    Assert.Equal(warehouseBefore, await Generation(oracle, "warehouses"));
                }
                Assert.Equal(count, samples.Count);
            }
        }
        Assert.Equal(fixture, await Fixture(baseline));
        Assert.Equal(fixture, await Fixture(candidate));
    }
}
