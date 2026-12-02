using System;
using System.Linq;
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
    public async Task CandidateFingerprintsMatchAndExistingHostAdmissionRefusesSchema20()
    {
        var token = TestContext.Current.CancellationToken;
        var expected = Environment.GetEnvironmentVariable("VPS07B_CI_CATALOG20_EXPECTED_HASH");
        Assert.Matches("^[A-F0-9]{64}$", expected ?? "");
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
        }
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
        output.WriteLine("CACHE02_NATIVE_WRITERS: actual restricted repository create/update/set-active, committed generation +3, identity and rowversion verified.");
    }
}
