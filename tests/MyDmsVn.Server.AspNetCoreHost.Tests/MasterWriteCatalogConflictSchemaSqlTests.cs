using System;
using System.Data;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using MyDmsVn.Server.Infrastructure.Operations;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class MasterWriteCatalogConflictSchemaSqlTests
{
    [Fact]
    public async Task Fresh_and_upgraded_schema18_match_and_old_modes_refuse_them()
    {
        var token = TestContext.Current.CancellationToken;
        async Task<string> Read(string variable)
        {
            var source = Environment.GetEnvironmentVariable(variable);
            Assert.False(string.IsNullOrEmpty(source));
            var builder = new SqlConnectionStringBuilder(source) { Pooling = false };
            Assert.StartsWith("MyDmsVnVps07bCiCatalogRv", builder.InitialCatalog, StringComparison.Ordinal);
            await using var sql = new SqlConnection(builder.ConnectionString);
            await sql.OpenAsync(token);
            Assert.Equal(SchemaCompatibilityStatus.TooNew,
                (await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(sql, token, requireCatalogRowVersion: true)).Status);
            Assert.True((await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(sql, token, requireCatalogConflict: true)).IsCompatible);
            var hash = await SqlSchemaDefinitionFingerprint.ReadCatalogConflictSchemaAsync(sql, token);
            Assert.Equal(SqlSchemaDefinitionFingerprint.Schema18, hash);
            return hash!;
        }
        Assert.Equal(await Read("MYDMSVN_RV02_FRESH18_SQL"), await Read("MYDMSVN_RV02_UPGRADE_SQL"));
    }

    [Fact]
    public async Task Restricted_runtime_can_only_record_a_real_stale_version_under_the_operation_lock()
    {
        var token = TestContext.Current.CancellationToken;
        var admin = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MYDMSVN_RV02_UPGRADE_SQL")) { Pooling = false };
        Assert.Equal("MyDmsVnVps07bCiCatalogRvExisting", admin.InitialCatalog);
        await using var oracle = new SqlConnection(admin.ConnectionString);
        await oracle.OpenAsync(token);
        async Task<object?> Scalar(string text, params (string Name, object Value)[] parameters)
        {
            await using var cmd = new SqlCommand(text, oracle);
            foreach (var item in parameters) cmd.Parameters.AddWithValue(item.Name, item.Value);
            return await cmd.ExecuteScalarAsync(token);
        }
        var product = (int)(await Scalar("SELECT ProductId FROM dbo.Products WHERE Code=N'RV02';"))!;
        var version = (byte[])(await Scalar("SELECT RowVersion FROM dbo.Products WHERE ProductId=@id;", ("@id", product)))!;
        var epoch = (Guid)(await Scalar("SELECT DeploymentEpoch FROM dbo.WebDeploymentState WHERE Id=1;"))!;
        var actor = 1; // procedure trusts the already authorized Host actor, not a user-supplied HTTP value
        var id = Guid.NewGuid();
        var source = Environment.GetEnvironmentVariable("MYDMSVN_RV02_RUNTIME_SQL");
        Assert.False(string.IsNullOrEmpty(source));
        await using var runtime = new SqlConnection(source);
        await runtime.OpenAsync(token);
        await new SqlWebRuntimePrincipalValidator(requireJournal: true, requireResolution: true, requireDesktopApi: true)
            .ValidateConnectionAsync(runtime, token);
        await using (var permissions = new SqlCommand(@"
SELECT CASE WHEN HAS_PERMS_BY_NAME(N'dbo.RecordCatalogVersionConflict',N'OBJECT',N'EXECUTE')=1
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.RecordMasterWriteNotExecuted',N'OBJECT',N'EXECUTE'),0)=0
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.MasterWriteTerminalAudit',N'OBJECT',N'INSERT'),0)=0
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.MasterWriteTerminalAudit',N'OBJECT',N'UPDATE'),0)=0
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.MasterWriteTerminalAudit',N'OBJECT',N'DELETE'),0)=0 THEN 1 ELSE 0 END;", runtime))
            Assert.Equal(1, await permissions.ExecuteScalarAsync(token));

        async Task Refused(bool acquireLock, string kind, int target, byte[] expected, int error)
        {
            await using var tx = (SqlTransaction)await runtime.BeginTransactionAsync(token);
            if (acquireLock)
            {
                await using var lockCommand = new SqlCommand("DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;", runtime, tx);
                lockCommand.Parameters.AddWithValue("@key", "MyDmsVn.MasterWrite:" + id.ToString("D"));
                Assert.True(Convert.ToInt32(await lockCommand.ExecuteScalarAsync(token)) >= 0);
            }
            await using var call = new SqlCommand("dbo.RecordCatalogVersionConflict", runtime, tx) { CommandType = CommandType.StoredProcedure };
            call.Parameters.AddWithValue("@operation", id);
            call.Parameters.AddWithValue("@epoch", epoch);
            call.Parameters.AddWithValue("@actor", actor);
            call.Parameters.AddWithValue("@kind", kind);
            call.Parameters.AddWithValue("@target", target);
            call.Parameters.AddWithValue("@proof", new byte[32]);
            call.Parameters.AddWithValue("@expected", expected);
            call.Parameters.AddWithValue("@decision", Guid.NewGuid());
            Assert.Equal(error, (await Assert.ThrowsAsync<SqlException>(() => call.ExecuteNonQueryAsync(token))).Number);
            // XACT_ABORT can already have rolled the transaction back.
            if (tx.Connection != null) await tx.RollbackAsync(token);
        }
        await Refused(false, "Catalog.products.Update", product, new byte[8], 51121);
        await Refused(true, "Catalog.products.Update", product, version, 51125);
        await Refused(true, "Security.User.SetPassword", product, new byte[8], 51122);
        await Refused(true, "Catalog.products.Update", int.MaxValue, new byte[8], 51125);
        Assert.Equal(0, await Scalar("SELECT COUNT(*) FROM dbo.MasterWriteTerminalAudit WHERE OperationId=@id;", ("@id", id)));
    }
}
