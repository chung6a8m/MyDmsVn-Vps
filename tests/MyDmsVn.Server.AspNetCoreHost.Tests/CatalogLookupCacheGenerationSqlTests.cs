using System;
using System.Linq;
using System.Diagnostics;
using System.IO;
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

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class CatalogLookupCacheGenerationSqlTests(ITestOutputHelper output)
{
    internal const string Fresh = "MyDmsVnVps07bCiCatalogLookupFresh";
    internal const string Upgrade = "MyDmsVnVps07bCiCatalogLookupUpgrade";
    internal static string Connection(string variable, string database, string login, bool pooling = false)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        Assert.False(string.IsNullOrEmpty(value), "The isolated SQL candidate is required.");
        var builder = new SqlConnectionStringBuilder(value) { Pooling = pooling };
        Assert.Equal("localhost,1433", builder.DataSource, ignoreCase: true);
        Assert.Equal(database, builder.InitialCatalog);
        Assert.Equal(login, builder.UserID);
        Assert.False(builder.IntegratedSecurity);
        Assert.False(builder.TrustServerCertificate);
        Assert.Equal("True", builder.Encrypt.ToString());
        Assert.Equal("true", Environment.GetEnvironmentVariable("CI"));
        Assert.Equal("true", Environment.GetEnvironmentVariable("GITHUB_ACTIONS"));
        Assert.Equal("approved-container-only", Environment.GetEnvironmentVariable("VPS07B_CI_EPHEMERAL_SQL"));
        return builder.ConnectionString;
    }

    internal static async Task<T> Scalar<T>(SqlConnection db, string sql, CancellationToken token, SqlTransaction? tx = null)
    {
        using var command = new SqlCommand(sql, db, tx) { CommandTimeout = 15 };
        return Assert.IsType<T>(await command.ExecuteScalarAsync(token));
    }

    internal static async Task<int> Execute(SqlConnection db, string sql, CancellationToken token, SqlTransaction? tx = null)
    {
        using var command = new SqlCommand(sql, db, tx) { CommandTimeout = 15 };
        return await command.ExecuteNonQueryAsync(token);
    }

    private static Task<long> Generation(SqlConnection db, CancellationToken token, SqlTransaction? tx = null)
        => Scalar<long>(db, "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';", token, tx);

    [Fact]
    public async Task PinnedFingerprintsMatchAndExactAdmissionRefusesOlderOrWrongMode()
    {
        var token = TestContext.Current.CancellationToken;
        const string expected = "C354F865C61A1DD1521AE94CD0DAC94D076BEF405904168ED70178ACB1FA1AC6";
        Assert.Equal(expected, SqlSchemaDefinitionFingerprint.Schema20);
        foreach (var (variable, database) in new[] { ("MYDMSVN_CACHE02_FRESH_SQL", Fresh), ("MYDMSVN_CACHE02_UPGRADE_SQL", Upgrade) })
        {
            await using var db = new SqlConnection(Connection(variable, database, "sa"));
            await db.OpenAsync(token);
            Assert.Equal(expected, await SqlSchemaDefinitionFingerprint.ReadAsync(db, token));
            Assert.Equal(20, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.SchemaVersions;", token));
            Assert.Equal(20, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.FluentMigratorVersionInfo;", token));
            Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.CatalogLookupGeneration;", token));
            Assert.Equal(SchemaCompatibilityStatus.TooNew,
                (await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(db, token,
                    requireCatalogConflict: true, requirePermissionGeneration: true)).Status);
            Assert.True((await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(db, token,
                requireCatalogConflict: true, requirePermissionGeneration: true,
                requireCatalogLookupGeneration: true)).IsCompatible);
        }
        var runtime = Connection("MYDMSVN_CACHE02_RUNTIME_SQL", Upgrade, "cache02_runtime");
        Assert.True((await new SqlWeb5SchemaCompatibilityChecker(runtime, requireCatalogLookupGeneration: true).CheckAsync(token)).IsCompatible);
        await new SqlWebRuntimePrincipalValidator(requireDesktopApi: true, requireResolution: true,
            requireCatalogLookupGeneration: true).ValidateAsync(runtime, token);
    }

    [Fact]
    public async Task ProductGenerationChangesAtomicallyWithDml()
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = new SqlConnection(Connection("MYDMSVN_CACHE02_FRESH_SQL", Fresh, "sa"));
        await db.OpenAsync(token);
        var initial = await Generation(db, token);
        const string predicate = "Code IN(N'CACHE02-GEN-A',N'CACHE02-GEN-B')";
        using (var tx = db.BeginTransaction())
        {
            Assert.Equal(2, await Execute(db, @"INSERT dbo.Products(Code,Name,Unit)
VALUES(N'CACHE02-GEN-A',N'first',N'EA'),(N'CACHE02-GEN-B',N'second',N'EA');", token, tx));
            Assert.Equal(initial + 1, await Generation(db, token, tx));
            tx.Commit();
        }
        Assert.Equal(initial + 1, await Generation(db, token));
        Assert.Equal(2, await Execute(db, "UPDATE dbo.Products SET Name=Name WHERE " + predicate + ";", token));
        Assert.Equal(initial + 2, await Generation(db, token));
        Assert.Equal(0, await Execute(db, "UPDATE dbo.Products SET Name=Name WHERE 1=0;", token));
        Assert.Equal(initial + 2, await Generation(db, token));
        using (var tx = db.BeginTransaction())
        {
            Assert.Equal(2, await Execute(db, "UPDATE dbo.Products SET IsActive=0 WHERE " + predicate + ";", token, tx));
            Assert.Equal(initial + 3, await Generation(db, token, tx));
            tx.Rollback();
        }
        Assert.Equal(initial + 2, await Generation(db, token));
        Assert.Equal(2, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Products WHERE IsActive=1 AND " + predicate + ";", token));
        Assert.Equal(2, await Execute(db, "DELETE dbo.Products WHERE " + predicate + ";", token));
        Assert.Equal(initial + 3, await Generation(db, token));
        Assert.Equal(0, await Execute(db, "DELETE dbo.Products WHERE " + predicate + ";", token));
        Assert.Equal(initial + 3, await Generation(db, token));
        output.WriteLine("CACHE02_DML: multi-row insert/no-op update/delete each increment once; zero-row and rollback preserved.");
    }

    [Theory]
    [InlineData("DELETE dbo.CatalogLookupGeneration WHERE Family='products';")]
    [InlineData("UPDATE dbo.CatalogLookupGeneration SET Generation=9223372036854775807 WHERE Family='products';")]
    public async Task MissingOrExhaustedMarkerRefusesDmlAndRollsBack(string fault)
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = new SqlConnection(Connection("MYDMSVN_CACHE02_FRESH_SQL", Fresh, "sa"));
        await db.OpenAsync(token);
        var before = await Generation(db, token);
        using (var tx = db.BeginTransaction())
        {
            await Execute(db, fault, token, tx);
            try
            {
                var error = await Assert.ThrowsAsync<SqlException>(() => Execute(db,
                    "INSERT dbo.Products(Code,Name,Unit) VALUES(N'CACHE02-FAILED',N'never committed',N'EA');", token, tx));
                Assert.Contains(error.Errors.Cast<SqlError>(), e => e.Number == 51820);
            }
            finally { if (tx.Connection != null) tx.Rollback(); }
        }
        Assert.Equal(before, await Generation(db, token));
        Assert.Equal(0, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Products WHERE Code=N'CACHE02-FAILED';", token));
    }

    [Theory]
    [InlineData("Products")]
    [InlineData("products ")]
    [InlineData("arbitrary")]
    public async Task FamilyConstraintRejectsAliases(string family)
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = new SqlConnection(Connection("MYDMSVN_CACHE02_FRESH_SQL", Fresh, "sa"));
        await db.OpenAsync(token);
        using var command = new SqlCommand("UPDATE dbo.CatalogLookupGeneration SET Family=@family WHERE Family='products';", db);
        command.Parameters.Add("@family", System.Data.SqlDbType.VarChar, 16).Value = family;
        var error = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync(token));
        Assert.Contains(error.Errors.Cast<SqlError>(), e => e.Number == 547);
        Assert.Equal(1, await Scalar<int>(db, "SELECT COUNT(*) FROM dbo.CatalogLookupGeneration;", token));
    }

    [Fact]
    public async Task ProductTriggerPreservesActualRestrictedNativeRepositoryWriters()
    {
        var token = TestContext.Current.CancellationToken;
        var runtime = Connection("MYDMSVN_CACHE02_RUNTIME_SQL", Upgrade, "cache02_runtime");
        await using var oracle = new SqlConnection(Connection("MYDMSVN_CACHE02_UPGRADE_SQL", Upgrade, "sa"));
        await oracle.OpenAsync(token);
        await using (var db = new SqlConnection(runtime))
        {
            await db.OpenAsync(token);
            Assert.Equal(1, await Scalar<int>(db, "SELECT HAS_PERMS_BY_NAME(N'dbo.CatalogLookupGeneration',N'OBJECT',N'SELECT');", token));
            foreach (var permission in new[] { "INSERT", "UPDATE", "DELETE", "ALTER", "CONTROL" })
                Assert.Equal(0, await Scalar<int>(db, "SELECT ISNULL(HAS_PERMS_BY_NAME(N'dbo.CatalogLookupGeneration',N'OBJECT',N'" + permission + "'),0);", token));
            Assert.Equal(0, await Scalar<int>(db, "SELECT ISNULL(HAS_PERMS_BY_NAME(N'dbo.Products',N'OBJECT',N'ALTER'),0);", token));
            await Assert.ThrowsAsync<SqlException>(() => Execute(db, "UPDATE dbo.CatalogLookupGeneration SET Generation=0;", token));
        }

        await using var trace = await CatalogLookupProductWriterTrace.StartAsync(oracle, token);
        runtime = new SqlConnectionStringBuilder(runtime) { ApplicationName = trace.ApplicationName }.ConnectionString;
        var before = await Generation(oracle, token);
        var services = new ServiceCollection();
        services.AddSqlPersistence(runtime, catalogRowVersion: true);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        var query = scope.ServiceProvider.GetRequiredService<IProductQueryService>();
        var product = new Product { Code = "CACHE02-NATIVE", Name = "Original", Unit = "EA" };
        int id;
        byte[] original;
        using (var uow = factory.Create())
        {
            uow.BeginTransaction();
            var repository = uow.Repository<ICatalogWriteRepository>();
            id = await repository.InsertProductAsync(product, token);
            Assert.True(id > 0);
            original = Assert.IsType<byte[]>(product.RowVersion);
            Assert.Equal(8, original.Length);
            product.Id = id;
            product.Name = "Updated";
            product.UpdatedAtUtc = DateTime.UtcNow;
            var updated = Assert.IsType<Product>(await repository.UpdateProductAsync(product, token));
            var updatedVersion = Assert.IsType<byte[]>(updated.RowVersion);
            Assert.Equal(8, updatedVersion.Length);
            Assert.NotEqual(Convert.ToHexString(original), Convert.ToHexString(updatedVersion));
            Assert.True(await ((ICatalogVersionedActiveRepository)repository).SetProductActiveAsync(id, false,
                DateTime.UtcNow, null, updatedVersion, token));
            uow.Commit();
        }
        Assert.Equal(before + 3, await Generation(oracle, token));
        var persisted = Assert.IsType<ProductDto>(await query.GetByIdAsync(id, token));
        Assert.Equal("Updated", persisted.Name);
        Assert.False(persisted.IsActive);
        Assert.NotNull(persisted.RowVersion);
        Assert.Empty(await query.LookupAsync(new CatalogLookupRequest("CACHE02-NATIVE", 25), token));
        Assert.Equal(1, await Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.Products WHERE ProductId=" + id +
            " AND Code=N'CACHE02-NATIVE' AND Name=N'Updated' AND IsActive=0 AND UpdatedAtUtc IS NOT NULL AND DATALENGTH(RowVersion)=8;", token));
        await trace.AssertWriterCommandsAsync(token);
        output.WriteLine("CACHE02_NATIVE_WRITERS: actual restricted repository create/update/set-active, committed generation +3, identity and rowversion verified.");
    }

    [Fact]
    public async Task ExactAdmissionRefusesMissingExtraSeedAndDefinitionDrift()
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = new SqlConnection(Connection("MYDMSVN_CACHE02_FRESH_SQL", Fresh, "sa"));
        await db.OpenAsync(token);
        var generation = await Generation(db, token);
        async Task AssertPartial() =>
            Assert.Equal(SchemaCompatibilityStatus.Partial, (await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(
                db, token, requireCatalogLookupGeneration: true)).Status);
        async Task Refuse(string change, string restore)
        {
            await Execute(db, change, token);
            try { await AssertPartial(); }
            finally { await Execute(db, restore, CancellationToken.None); }
            Assert.Equal(SqlSchemaDefinitionFingerprint.Schema20,
                await SqlSchemaDefinitionFingerprint.ReadCatalogLookupProductGenerationSchemaAsync(db, token));
        }
        await Refuse("DISABLE TRIGGER dbo.TR_Products_CatalogLookupGeneration ON dbo.Products;",
            "ENABLE TRIGGER dbo.TR_Products_CatalogLookupGeneration ON dbo.Products;");
        await Refuse("INSERT dbo.CatalogLookupGeneration(Family,Generation) VALUES('warehouses',0);",
            "DELETE dbo.CatalogLookupGeneration WHERE Family='warehouses';");
        await Refuse("DELETE dbo.CatalogLookupGeneration WHERE Family='products';",
            "INSERT dbo.CatalogLookupGeneration(Family,Generation) VALUES('products'," +
            generation.ToString(System.Globalization.CultureInfo.InvariantCulture) + ");");
        await Refuse("CREATE TABLE dbo.Cache02Unexpected(Id int NOT NULL);", "DROP TABLE dbo.Cache02Unexpected;");
    }

    [Fact]
    public async Task AdmissionRefusesMissingAndUnsafeEffectiveMarkerGrants()
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = new SqlConnection(Connection("MYDMSVN_CACHE02_UPGRADE_SQL", Upgrade, "sa"));
        await db.OpenAsync(token);
        var runtime = Connection("MYDMSVN_CACHE02_RUNTIME_SQL", Upgrade, "cache02_runtime");
        var validator = new SqlWebRuntimePrincipalValidator(requireResolution: true, requireDesktopApi: true,
            requireCatalogLookupGeneration: true);
        await validator.ValidateAsync(runtime, token);
        async Task Refuse(string change, string restore, string code)
        {
            await Execute(db, change, token);
            try
            {
                var error = await Assert.ThrowsAsync<DesktopStartupException>(() => validator.ValidateAsync(runtime, token));
                Assert.Equal(code, error.Code);
            }
            finally { await Execute(db, restore, CancellationToken.None); }
            await validator.ValidateAsync(runtime, token);
        }
        await Refuse("REVOKE SELECT ON OBJECT::dbo.CatalogLookupGeneration FROM MyDmsVnWebRuntimeRole;",
            "GRANT SELECT ON OBJECT::dbo.CatalogLookupGeneration TO MyDmsVnWebRuntimeRole;",
            "Security.WebRuntimePrincipalUnderprivileged");
        await Refuse("GRANT UPDATE ON OBJECT::dbo.CatalogLookupGeneration TO cache02_runtime;",
            "REVOKE UPDATE ON OBJECT::dbo.CatalogLookupGeneration FROM cache02_runtime;",
            "Security.WebRuntimePrincipalOverprivileged");
        await Refuse("GRANT ALTER ON OBJECT::dbo.Products TO cache02_runtime;",
            "REVOKE ALTER ON OBJECT::dbo.Products FROM cache02_runtime;",
            "Security.WebRuntimePrincipalOverprivileged");
    }

    [Fact]
    public async Task ConcurrentProductWritersKeepGenerationAtomic()
    {
        var token = TestContext.Current.CancellationToken;
        var cs = Connection("MYDMSVN_CACHE02_UPGRADE_SQL", Upgrade, "sa");
        var runtime = Connection("MYDMSVN_CACHE02_RUNTIME_SQL", Upgrade, "cache02_runtime");
        await using var oracle = new SqlConnection(cs);
        await using var first = new SqlConnection(runtime);
        await using var second = new SqlConnection(runtime);
        await oracle.OpenAsync(token);
        await first.OpenAsync(token);
        await second.OpenAsync(token);
        var before = await Generation(oracle, token);
        var firstId = await Scalar<int>(first, "SELECT CONVERT(int,@@SPID);", token);
        var secondId = await Scalar<int>(second, "SELECT CONVERT(int,@@SPID);", token);
        var nameA = await Scalar<string>(oracle, "SELECT Name FROM dbo.Products WHERE Code=N'CACHE02-B001';", token);
        using var tx = first.BeginTransaction();
        Assert.Equal(1, await Execute(first, "UPDATE dbo.Products SET Name=N'Uncommitted CACHE02' WHERE Code=N'CACHE02-B001';", token, tx));
        var start = Stopwatch.GetTimestamp();
        var pending = Execute(second, "UPDATE dbo.Products SET Name=Name WHERE Code=N'CACHE02-B002';", token);
        string? wait = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            while (!pending.IsCompleted)
            {
                using var command = new SqlCommand("SELECT wait_type FROM sys.dm_exec_requests WHERE session_id=@second AND blocking_session_id=@first;", oracle);
                command.Parameters.AddWithValue("@second", secondId);
                command.Parameters.AddWithValue("@first", firstId);
                wait = await command.ExecuteScalarAsync(deadline.Token) as string;
                if (wait != null && wait.StartsWith("LCK_M_", StringComparison.Ordinal)) break;
                await Task.Delay(20, deadline.Token);
            }
            Assert.NotNull(wait);
            Assert.StartsWith("LCK_M_", wait, StringComparison.Ordinal);
            Assert.False(pending.IsCompleted);
        }
        finally { if (tx.Connection != null) tx.Rollback(); }
        Assert.Equal(1, await pending);
        Assert.Equal(nameA, await Scalar<string>(oracle, "SELECT Name FROM dbo.Products WHERE Code=N'CACHE02-B001';", token));
        Assert.Equal(before + 1, await Generation(oracle, token));
        var evidence = new { firstId, secondId, wait, generationBefore = before, generationAfter = before + 1,
            blockedWriterElapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds, firstRolledBack = true, secondCommitted = true };
        var directory = Path.Combine(Environment.GetEnvironmentVariable("GITHUB_WORKSPACE")!, "cache02-writer-xe");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "contention.json"), JsonSerializer.Serialize(evidence), token);
    }

    [Fact]
    public async Task JournalOnlyConflictAndReplayDoNotChangeProductGeneration() =>
        await MasterWriteCatalogRuntimeSqlTests.RunCatalogMutationMatrix("products", "Products", "ProductId", "Products", productGeneration: true);


    [Fact]
    public async Task MaintainedBootstrapIdentityBatchReturnsOnlyExpectedIdentity()
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = new SqlConnection(Connection("MYDMSVN_CACHE02_RUNTIME_SQL", Upgrade, "cache02_runtime"));
        await using var oracle = new SqlConnection(Connection("MYDMSVN_CACHE02_UPGRADE_SQL", Upgrade, "sa"));
        await db.OpenAsync(token);
        await oracle.OpenAsync(token);
        var before = await Generation(oracle, token);
        int id;
        using (var command = new SqlCommand(MyDmsVn.Vps04a.SqlBootstrap.CatalogBootstrapProductSql.InsertReturningId, db))
        {
            command.Parameters.Add("@code", System.Data.SqlDbType.NVarChar, 32).Value = "CACHE02-BOOTSTRAP";
            using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(1, reader.FieldCount);
            id = reader.GetInt32(0);
            Assert.True(id > 0);
            Assert.False(await reader.ReadAsync(token));
            Assert.False(await reader.NextResultAsync(token));
        }
        Assert.Equal(id, await Scalar<int>(oracle, "SELECT ProductId FROM dbo.Products WHERE Code=N'CACHE02-BOOTSTRAP';", token));
        Assert.Equal(before + 1, await Generation(oracle, token));
    }

}
