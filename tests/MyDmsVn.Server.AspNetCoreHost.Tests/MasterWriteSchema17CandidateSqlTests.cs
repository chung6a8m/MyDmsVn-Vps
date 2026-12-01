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
            Assert.Equal(64, hash.Length);
            var admission = await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(sql, token,
                acceptMasterWrites: true, requireTerminalWrites: true);
            Assert.Equal(SchemaCompatibilityStatus.TooNew, admission.Status);
            return hash;
        }
        Assert.Equal(await Inspect("MYDMSVN_RV02_FRESH_SQL"), await Inspect("MYDMSVN_RV02_UPGRADE_SQL"));
    }
}
