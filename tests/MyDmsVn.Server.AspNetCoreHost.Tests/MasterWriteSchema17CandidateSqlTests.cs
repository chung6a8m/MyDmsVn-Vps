using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using MyDmsVn.Server.Infrastructure.Operations;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class MasterWriteSchema17CandidateSqlTests
{
    [Fact]
    public async Task Fresh_and_upgraded_schema17_have_identical_full_fingerprints_and_are_refused_by_the_current_host()
    {
        var token = TestContext.Current.CancellationToken;
        async Task<string> Inspect(string variable)
        {
            var source = Environment.GetEnvironmentVariable(variable);
            Assert.False(string.IsNullOrEmpty(source));
            var builder = new SqlConnectionStringBuilder(source) { Pooling = false };
            Assert.StartsWith("MyDmsVnVps07bCiCatalogRv", builder.InitialCatalog, StringComparison.Ordinal);
            await using var sql = new SqlConnection(builder.ConnectionString);
            await sql.OpenAsync(token);
            var hash = await SqlSchemaDefinitionFingerprint.ReadCatalogRowVersionCandidateAsync(sql, token);
            // Independent, pinned full hash from the earlier actual fresh SQL run.
            Assert.Equal("BB47BE514AB4EE1035D6B644DDECA9F697C93735B4F310A319564AA885E38F2D", hash);
            var admission = await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(sql, token,
                acceptMasterWrites: true, requireTerminalWrites: true);
            Assert.Equal(SchemaCompatibilityStatus.TooNew, admission.Status);
            Assert.True((await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(sql, token,
                requireCatalogRowVersion: true)).IsCompatible);
            return hash;
        }
        Assert.Equal(await Inspect("MYDMSVN_RV02_FRESH_SQL"), await Inspect("MYDMSVN_RV02_UPGRADE_SQL"));
    }

    [Fact]
    public async Task Candidate_proof_rejects_unrelated_schema_drift()
    {
        var token = TestContext.Current.CancellationToken;
        var source = Environment.GetEnvironmentVariable("MYDMSVN_RV02_FRESH_SQL");
        Assert.False(string.IsNullOrEmpty(source));
        var builder = new SqlConnectionStringBuilder(source) { Pooling = false };
        Assert.Equal("MyDmsVnVps07bCiCatalogRvFresh", builder.InitialCatalog);
        await using var sql = new SqlConnection(builder.ConnectionString);
        await sql.OpenAsync(token);
        async Task Execute(string statement)
        {
            await using var command = new SqlCommand(statement, sql);
            await command.ExecuteNonQueryAsync(token);
        }
        // Dedicated throwaway database only. Restore the exact definition in finally.
        await Execute("ALTER TABLE dbo.Products ADD Rv02UnexpectedColumn int NULL;");
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SqlSchemaDefinitionFingerprint.ReadCatalogRowVersionCandidateAsync(sql, token));
            Assert.Equal("Schema.CatalogRowVersionCandidateDefinitionMismatch", error.Message);
            Assert.Equal(SchemaCompatibilityStatus.Partial,
                (await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(sql, token, requireCatalogRowVersion: true)).Status);
        }
        finally { await Execute("ALTER TABLE dbo.Products DROP COLUMN Rv02UnexpectedColumn;"); }
        Assert.Equal(SqlSchemaDefinitionFingerprint.Schema17Candidate,
            await SqlSchemaDefinitionFingerprint.ReadCatalogRowVersionCandidateAsync(sql, token));
    }
}
