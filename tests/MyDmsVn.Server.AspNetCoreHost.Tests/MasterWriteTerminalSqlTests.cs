using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Mediator;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application;
using MyDmsVn.Server.Application.Catalog;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Application.Operations;
using MyDmsVn.Server.Application.Persistence;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.HttpHost;
using MyDmsVn.Server.Infrastructure;
using MyDmsVn.Server.Infrastructure.Operations;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class MasterWriteTerminalSqlTests
{
    [Fact]
    public async Task Operator_wins_real_transaction_race_and_independent_inspection_recovers_the_lost_ack()
    {
        var token = TestContext.Current.CancellationToken;
        var setup = Environment.GetEnvironmentVariable("MYDMSVN_MASTER_WRITE_A_SQL");
        Assert.SkipWhen(string.IsNullOrEmpty(setup), "Requires a dedicated schema16 A database.");
        var source = new SqlConnectionStringBuilder(setup) { Pooling = false };
        Assert.True(source.InitialCatalog.StartsWith("MyDmsVn_MasterWrite_A_", StringComparison.Ordinal) ||
            source.InitialCatalog.StartsWith("MyDmsVnVps07bCiMasterWrite", StringComparison.Ordinal));
        await using var oracle = new SqlConnection(source.ConnectionString);
        await oracle.OpenAsync(token);
        Assert.True((await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(oracle, token, acceptMasterWrites: true)).IsCompatible);

        async Task<object?> Sql(string text, params (string Name, object Value)[] parameters)
        {
            await using var sql = new SqlCommand(text, oracle);
            foreach (var entry in parameters) sql.Parameters.AddWithValue(entry.Name, entry.Value);
            return await sql.ExecuteScalarAsync(token);
        }

        await using (var runtime = new SqlConnection(source.ConnectionString))
        {
            await runtime.OpenAsync(token);
            await using (var impersonate = new SqlCommand("EXECUTE AS USER=N'mw_a_runtime';", runtime))
                await impersonate.ExecuteNonQueryAsync(token);
            await new SqlWebRuntimePrincipalValidator(requireJournal: true, requireResolution: true, requireDesktopApi: true)
                .ValidateConnectionAsync(runtime, token);
            await using var permissions = new SqlCommand(@"
SELECT CASE WHEN HAS_PERMS_BY_NAME(N'dbo.MasterWriteTerminalAudit',N'OBJECT',N'SELECT')=1
AND HAS_PERMS_BY_NAME(N'dbo.CommitMasterWrite',N'OBJECT',N'EXECUTE')=1
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.RecordMasterWriteNotExecuted',N'OBJECT',N'EXECUTE'),0)=0
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.InspectMasterWriteResolution',N'OBJECT',N'EXECUTE'),0)=0
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.MasterWriteTerminalAudit',N'OBJECT',N'INSERT'),0)=0
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.MasterWriteTerminalAudit',N'OBJECT',N'UPDATE'),0)=0
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.MasterWriteTerminalAudit',N'OBJECT',N'DELETE'),0)=0 THEN 1 ELSE 0 END;", runtime);
            Assert.Equal(1, await permissions.ExecuteScalarAsync(token));
        }

        var suffix = Guid.NewGuid().ToString("N")[..16];
        var code = "case-" + suffix;
        var session = Guid.NewGuid();
        var actor = (int)(await Sql(@"
INSERT dbo.Users(Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm)
VALUES(@name,UPPER(@name),@name,N'Local',N'test',N'test',N'test');
DECLARE @actor int=CONVERT(int,SCOPE_IDENTITY());
INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES(@actor,@permission,1);
INSERT dbo.WebAuthSessions(SessionId,UserId,CreatedAtUtc,AbsoluteExpiresAtUtc,IdleExpiresAtUtc)
VALUES(@session,@actor,SYSUTCDATETIME(),DATEADD(hour,2,SYSUTCDATETIME()),DATEADD(hour,1,SYSUTCDATETIME()));
SELECT @actor;", ("@name", code), ("@permission", PermissionKeys.CatalogProductsWrite), ("@session", session)))!;
        var target = (int)(await Sql(@"
INSERT dbo.Products(Code,Name,Unit) OUTPUT INSERTED.ProductId VALUES(@code,N'initial',N'kg');", ("@code", code)))!;
        var id = Guid.NewGuid();
        var decision = Guid.NewGuid();
        var epoch = (Guid)(await Sql("SELECT DeploymentEpoch FROM dbo.WebDeploymentState WHERE Id=1;"))!;
        const string kind = MasterWriteProtocol.ProductUpdate;
        var body = new SaveProductRequest(code, "late", "kg");
        var proof = Convert.FromHexString(MasterWriteProtocol.CatalogRequestFingerprint(kind, target, body));
        await Sql(@"
IF USER_ID(N'mw_a_operator') IS NULL
BEGIN
    CREATE USER mw_a_operator WITHOUT LOGIN;
    ALTER ROLE MyDmsVnWebOperationOperatorRole ADD MEMBER mw_a_operator;
END;");

        await using var operatorConnection = new SqlConnection(source.ConnectionString);
        await operatorConnection.OpenAsync(token);
        await using (var impersonate = new SqlCommand("EXECUTE AS USER=N'mw_a_operator';", operatorConnection))
            await impersonate.ExecuteNonQueryAsync(token);

        SqlCommand OperatorCommand(SqlConnection connection, SqlTransaction transaction, string procedure)
        {
            var command = new SqlCommand(procedure, connection, transaction) { CommandType = CommandType.StoredProcedure };
            command.Parameters.AddWithValue("@operation", id);
            command.Parameters.AddWithValue("@epoch", epoch);
            command.Parameters.AddWithValue("@actor", actor);
            command.Parameters.AddWithValue("@kind", kind);
            command.Parameters.AddWithValue("@target", target);
            command.Parameters.AddWithValue("@proof", proof);
            if (procedure == "dbo.RecordMasterWriteNotExecuted")
            {
                command.Parameters.AddWithValue("@decision", decision);
                command.Parameters.AddWithValue("@case", "CASE_RACE");
                command.Parameters.AddWithValue("@reason", "VerifiedPreDispatchStop");
                command.Parameters.AddWithValue("@evidence", "fixture.mutation-not-entered");
            }
            return command;
        }

        source.ApplicationName = "master-write-a-late-" + suffix;
        var services = new ServiceCollection();
        services.AddScoped<ICurrentUserAccessor>(_ => new HttpCurrentUserAccessor(CurrentUser.Authenticated(actor, code, code, true)));
        services.AddServerApplication().AddProductionGeneratedMediator();
        services.AddSqlPersistence(source.ConnectionString);
        using var host = services.BuildServiceProvider();
        async Task<ErrorOr.ErrorOr<ProductDto>> Dispatch()
        {
            using var scope = host.CreateScope();
            var mutation = new UpdateProductCommand(target, body)
            {
                Operation = new MasterWriteIntent(new MasterWriteIdentity(id, epoch, kind, target, proof), session)
            };
            return await scope.ServiceProvider.GetRequiredService<IMediator>().Send(mutation, token);
        }

        Task<ErrorOr.ErrorOr<ProductDto>> late;
        using (var deciding = operatorConnection.BeginTransaction())
        {
            await using var record = OperatorCommand(operatorConnection, deciding, "dbo.RecordMasterWriteNotExecuted");
            await record.ExecuteNonQueryAsync(token);
            late = Task.Run(Dispatch, token);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            while (!deadline.IsCancellationRequested && !late.IsCompleted)
            {
                var waiting = (int)(await Sql(@"
SELECT COUNT(*) FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON r.session_id=s.session_id
WHERE s.program_name=@app AND r.wait_type=N'LCK_M_X' AND r.wait_resource LIKE N'APPLICATION:%';",
                    ("@app", source.ApplicationName)))!;
                if (waiting == 1) break;
                await Task.Delay(25, token);
            }
            Assert.False(deadline.IsCancellationRequested, "The late writer did not reach the SQL operation lock.");
            Assert.False(late.IsCompleted);
            deciding.Commit();
        }
        // The test discards the commit acknowledgement and reads durable state on a new connection.
        Assert.Equal("Idempotency.KeyConflict", (await late).FirstError.Code);
        await using var inspector = new SqlConnection(source.ConnectionString);
        await inspector.OpenAsync(token);
        await using (var impersonate = new SqlCommand("EXECUTE AS USER=N'mw_a_operator';", inspector))
            await impersonate.ExecuteNonQueryAsync(token);
        using (var inspection = inspector.BeginTransaction())
        {
            await using var request = OperatorCommand(inspector, inspection, "dbo.InspectMasterWriteResolution");
            await using var result = await request.ExecuteReaderAsync(token);
            Assert.True(await result.ReadAsync(token));
            Assert.Equal("NOT_EXECUTED", result.GetString(0));
            Assert.Equal(decision, result.GetGuid(1));
            Assert.Equal("CASE_RACE", result.GetString(2));
            await result.DisposeAsync();
            inspection.Commit();
        }
        using (var rejected = operatorConnection.BeginTransaction())
        {
            await using var request = OperatorCommand(operatorConnection, rejected, "dbo.RecordMasterWriteNotExecuted");
            Assert.Equal(51107, (await Assert.ThrowsAsync<SqlException>(() => request.ExecuteNonQueryAsync(token))).Number);
            rejected.Rollback();
        }
        using (var rejected = operatorConnection.BeginTransaction())
        {
            await using var request = OperatorCommand(operatorConnection, rejected, "dbo.RecordMasterWriteNotExecuted");
            request.Parameters["@operation"].Value = Guid.NewGuid();
            request.Parameters["@proof"].Value = new byte[33];
            Assert.Equal(51104, (await Assert.ThrowsAsync<SqlException>(() => request.ExecuteNonQueryAsync(token))).Number);
            rejected.Rollback();
        }
        Assert.Equal("initial", await Sql("SELECT Name FROM dbo.Products WHERE ProductId=@id;", ("@id", target)));
        Assert.Equal(0, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@id;", ("@id", id)));
        Assert.Equal(1, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteTerminalAudit WHERE OperationId=@id;", ("@id", id)));

        using var statusScope = host.CreateScope();
        using var unit = await statusScope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>().CreateAsync(token);
        unit.BeginTransaction();
        var status = await unit.Repository<IMasterWriteJournal>().ReadAsync(id, epoch, proof, actor, session, token);
        Assert.Equal(decision, status.Terminal!.DecisionId);
        Assert.Null(status.ResultId);
        unit.Commit();
    }
}
