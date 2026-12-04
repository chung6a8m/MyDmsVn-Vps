using System;
using System.Data;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Infrastructure.Operations;
using Xunit;
using LiveFixture = MyDmsVn.Server.AspNetCoreHost.Tests.Vps05cDesktopRouteLiveParityTests.DesktopLiveFixture;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class MasterWriteSecurityRevisionSqlTests
{
    [Fact]
    public async Task Restricted_host_certifies_actual_stale_targets_and_preserves_competing_dispositions()
    {
        var token = TestContext.Current.CancellationToken;
        string Connection(string variable)
        {
            var builder = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable(variable));
            var local = Environment.GetEnvironmentVariable("MYDMSVN_RESILIENCE23_LOCAL_DISPOSABLE") == "approved-local-scratch-only";
            if (!local)
            {
                Assert.Equal("true", Environment.GetEnvironmentVariable("GITHUB_ACTIONS"));
                Assert.Equal("true", Environment.GetEnvironmentVariable("CI"));
                Assert.Equal("approved-container-only", Environment.GetEnvironmentVariable("VPS07B_CI_EPHEMERAL_SQL"));
            }
            Assert.Equal(local ? "MyDmsVnResilience23Behavior" : "MyDmsVnVps07bCiResilience23Behavior", builder.InitialCatalog);
            Assert.Equal(local ? "localhost,15433" : "localhost,1433", builder.DataSource);
            bool maintenance = variable.EndsWith("_MAINTENANCE_SQL", StringComparison.Ordinal);
            Assert.Equal(local ? (maintenance ? "ResilienceLocalControl" : "ResilienceLocalRuntime") :
                (maintenance ? "resilience23_control" : "resilience23_runtime"), builder.UserID);
            Assert.False(builder.IntegratedSecurity || builder.TrustServerCertificate);
            Assert.Equal("True", builder.Encrypt.ToString());
            return builder.ConnectionString;
        }
        await using var oracle = new SqlConnection(Connection("MYDMSVN_RESILIENCE23_MAINTENANCE_SQL"));
        await oracle.OpenAsync(token);
        Assert.True((await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(oracle, token, requireSecurityConflict: true)).IsCompatible);
        Assert.Equal(SchemaCompatibilityStatus.TooNew,
            (await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(oracle, token, requireCustomerGeneration: true)).Status);
        string runtime = Connection("MYDMSVN_RESILIENCE23_RUNTIME_SQL");
        await using var restricted = new SqlConnection(runtime);
        await restricted.OpenAsync(token);
        await new SqlWebRuntimePrincipalValidator(requireJournal: true, requireResolution: true, requireDesktopApi: true, requireCatalogLookupGeneration: true, requireSecurityConflict: true)
            .ValidateConnectionAsync(restricted, token);
        async Task<object?> Scalar(string text, params (string Name, object Value)[] args)
        {
            using var command = new SqlCommand(text, oracle);
            foreach (var arg in args) command.Parameters.AddWithValue(arg.Name, arg.Value);
            return await command.ExecuteScalarAsync(token);
        }
        var username = "conflict-" + Guid.NewGuid().ToString("N");
        var session = Guid.NewGuid();
        var actor = (int)(await Scalar(@"
INSERT dbo.Users(Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm,AssignmentRevision)
VALUES(@name,UPPER(@name),@name,'Local','test','test','test',2);
DECLARE @id int=CONVERT(int,SCOPE_IDENTITY());
INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES(@id,'Security.Users.Manage',1),(@id,'Security.Roles.Manage',1);
INSERT dbo.WebAuthSessions(SessionId,UserId,CreatedAtUtc,AbsoluteExpiresAtUtc,IdleExpiresAtUtc)
VALUES(@session,@id,SYSUTCDATETIME(),DATEADD(hour,2,SYSUTCDATETIME()),DATEADD(hour,1,SYSUTCDATETIME()));
SELECT @id;", ("@name", username), ("@session", session)))!;
        var role = (int)(await Scalar(@"INSERT dbo.Roles(RoleName,NormalizedRoleName,AssignmentRevision) VALUES(@name,UPPER(@name),3);
SELECT CONVERT(int,SCOPE_IDENTITY());", ("@name", username)))!;
        var epoch = (Guid)(await Scalar("SELECT DeploymentEpoch FROM dbo.WebDeploymentState WHERE Id=1;"))!;
        var live = (runtime, CurrentUser.Authenticated(actor, username, username, true), session);
        await using var api = await LiveFixture.StartAsync(web45Enabled: true, realSql: live, masterWriteKey: RandomNumberGenerator.GetBytes(32));
        var generation = await Scalar("SELECT Generation FROM dbo.SecurityAuthorizationGeneration WHERE Id=1;");
        const string mutationRoute = "/api/v1/security/mutations";
        const string importRoute = "/api/v1/security/import/apply";
        async Task<Guid> Check(string kind, int target, string route, object body)
        {
            var op = Guid.NewGuid();
            var proof = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            Task<HttpResponseMessage> Send() => api.SendAsync("POST", route, JsonSerializer.Serialize(body),
                operationKey: op.ToString("D"), operationEpoch: epoch.ToString("D"), operationFingerprint: proof,
                masterWriteProtocol: MasterWriteProtocol.Version);
            using var response = await Send();
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            using var rejected = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            Assert.Equal(SecurityWriteProtocol.ConflictCode, rejected.RootElement.GetProperty("error").GetProperty("code").GetString());
            using var recovered = await api.SendAsync("GET", "/api/v2/operations/" + op + "/resolution", null,
                operationEpoch: epoch.ToString("D"), operationFingerprint: proof, masterWriteProtocol: MasterWriteProtocol.Version);
            Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
            using var payload = JsonDocument.Parse(await recovered.Content.ReadAsStringAsync(token));
            var data = payload.RootElement.GetProperty("data");
            Assert.Equal("NOT_EXECUTED", data.GetProperty("state").GetString());
            Assert.Equal(SecurityWriteProtocol.ConflictCasePrefix + op, data.GetProperty("terminal").GetProperty("caseId").GetString());
            Assert.Equal(SecurityWriteProtocol.ConflictCode, data.GetProperty("rejectionCode").GetString());
            Assert.Equal(kind, data.GetProperty("operationKind").GetString());
            Assert.Equal(target, data.GetProperty("requestTargetId").GetInt32());
            Assert.Equal(proof, data.GetProperty("requestFingerprint").GetString());
            var retries = await Task.WhenAll(Send(), Send());
            foreach (var retry in retries)
                using (retry) Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
            Assert.Equal(1, await Scalar("SELECT COUNT(*) FROM dbo.MasterWriteTerminalAudit WHERE OperationId=@id;", ("@id", op)));
            Assert.Equal(0, await Scalar("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@id;", ("@id", op)));
            return op;
        }
        var terminal = await Check("Security.User.SetActive", actor, mutationRoute,
            new { target = 0, operation = 2, targetId = actor, isActive = false, expectedRevision = 1 });
        await Check("Security.Role.SetActive", role, mutationRoute,
            new { target = 1, operation = 2, targetId = role, isActive = false, expectedRevision = 1 });
        await Check("Security.User.SetMembership", actor, mutationRoute,
            new { target = 0, operation = 4, targetId = actor, relatedId = role, isActive = true, expectedRevision = 2, expectedRelatedRevision = 1 });
        foreach (var targetType in new[] { 0, 1 })
        {
            var user = targetType == 0;
            int targetId = user ? actor : role;
            var json = JsonSerializer.Serialize(new { schemaVersion = 1, targetType = user ? "User" : "Role", targetId,
                entries = new[] { new { permissionKey = "Catalog.Customers.Read", decision = "Allow" } } });
            using var preview = await api.SendAsync("POST", "/api/v1/security/import/preview", JsonSerializer.Serialize(new { targetType, targetId, json }));
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            using var previewBody = JsonDocument.Parse(await preview.Content.ReadAsStringAsync(token));
            var expectedCatalogDigest = previewBody.RootElement.GetProperty("data").GetProperty("catalogDigest").GetString();
            await Check(user ? "Security.User.Import" : "Security.Role.Import", targetId, importRoute,
                new { targetType, targetId, json, expectedTargetRevision = 1, expectedCatalogDigest });
        }
        Assert.Equal(generation, await Scalar("SELECT Generation FROM dbo.SecurityAuthorizationGeneration WHERE Id=1;"));
        Assert.Equal(0, await Scalar("SELECT COUNT(*) FROM dbo.UserRoles WHERE UserId=@id;", ("@id", actor)));
        Assert.Equal(2L, await Scalar("SELECT AssignmentRevision FROM dbo.Users WHERE UserId=@id;", ("@id", actor)));
        Assert.Equal(3L, await Scalar("SELECT AssignmentRevision FROM dbo.Roles WHERE RoleId=@id;", ("@id", role)));

        async Task CallAndRollback(Guid op, int subject, string kind, long expected, int? error)
        {
            await using var tx = (SqlTransaction)await restricted.BeginTransactionAsync(token);
            using var call = new SqlCommand(@"DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@lock,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=2000;
EXEC dbo.RecordSecurityRevisionConflict @operation,@epoch,@actor,@kind,@target,@proof,@expected,NULL,NULL,@session,@decision;", restricted, tx);
            call.Parameters.AddWithValue("@lock", "MyDmsVn.MasterWrite:" + op);
            call.Parameters.AddWithValue("@operation", op);
            call.Parameters.AddWithValue("@epoch", epoch);
            call.Parameters.AddWithValue("@actor", actor);
            call.Parameters.AddWithValue("@kind", kind);
            call.Parameters.AddWithValue("@target", subject);
            call.Parameters.Add("@proof", SqlDbType.VarBinary, 32).Value = new byte[32];
            call.Parameters.AddWithValue("@expected", expected);
            call.Parameters.AddWithValue("@session", session);
            call.Parameters.AddWithValue("@decision", Guid.NewGuid());
            if (error.HasValue)
                Assert.Equal(error.Value, (await Assert.ThrowsAsync<SqlException>(() => call.ExecuteNonQueryAsync(token))).Number);
            else
            {
                await call.ExecuteNonQueryAsync(token);
                await tx.RollbackAsync(token);
            }
        }
        var rolledBack = Guid.NewGuid();
        await CallAndRollback(rolledBack, role, "Security.Role.Update", 1, null);
        Assert.Equal(0, await Scalar("SELECT COUNT(*) FROM dbo.MasterWriteTerminalAudit WHERE OperationId=@id;", ("@id", rolledBack)));

        // A retry may acquire the identity between the failing business transaction and certification.
        // Hold its journal entry uncommitted before starting the competing certificate request.
        var committed = Guid.NewGuid();
        await using (var winner = new SqlConnection(runtime))
        {
            await winner.OpenAsync(token);
            await using var tx = (SqlTransaction)await winner.BeginTransactionAsync(token);
            using var call = new SqlCommand(@"DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@lock,@LockMode='Exclusive',@LockOwner='Transaction';
EXEC dbo.CommitMasterWriteSecurity @id,@epoch,@actor,'Security.Role.Update',@role,@proof,@role,@proof,3,NULL,0,NULL;", winner, tx);
            call.Parameters.AddWithValue("@lock", "MyDmsVn.MasterWrite:" + committed);
            call.Parameters.AddWithValue("@id", committed);
            call.Parameters.AddWithValue("@epoch", epoch);
            call.Parameters.AddWithValue("@actor", actor);
            call.Parameters.AddWithValue("@role", role);
            call.Parameters.Add("@proof", SqlDbType.Binary, 32).Value = new byte[32];
            await call.ExecuteNonQueryAsync(token);
            var loser = CallAndRollback(committed, role, "Security.Role.Update", 1, 51134);
            await tx.CommitAsync(token);
            await loser;
        }
        Assert.Equal(1, await Scalar("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@id;", ("@id", committed)));
        Assert.Equal(0, await Scalar("SELECT COUNT(*) FROM dbo.MasterWriteTerminalAudit WHERE OperationId=@id;", ("@id", committed)));
        await CallAndRollback(terminal, role, "Security.Role.Update", 1, 51134);
        await CallAndRollback(Guid.NewGuid(), role, "Security.Role.Update", 3, 51136);
        await CallAndRollback(Guid.NewGuid(), int.MaxValue, "Security.Role.Update", 1, 51136);
        await CallAndRollback(Guid.Empty, role, "Security.Role.Update", 1, 51132);
        await Scalar("UPDATE dbo.UserPermissions SET Granted=0 WHERE UserId=@id AND PermissionKey='Security.Roles.Manage';", ("@id", actor));
        await CallAndRollback(Guid.NewGuid(), role, "Security.Role.Update", 1, 51135);
        await Scalar("UPDATE dbo.WebAuthSessions SET RevokedAtUtc=SYSUTCDATETIME() WHERE SessionId=@session;", ("@session", session));
        await CallAndRollback(Guid.NewGuid(), actor, "Security.User.Update", 1, 51135);
        using var permissions = new SqlCommand(@"SELECT CASE WHEN HAS_PERMS_BY_NAME(N'dbo.RecordSecurityRevisionConflict',N'OBJECT',N'EXECUTE')=1
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.RecordMasterWriteNotExecuted',N'OBJECT',N'EXECUTE'),0)=0
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.MasterWriteTerminalAudit',N'OBJECT',N'INSERT'),0)=0
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.MasterWriteTerminalAudit',N'OBJECT',N'UPDATE'),0)=0
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.MasterWriteTerminalAudit',N'OBJECT',N'DELETE'),0)=0 THEN 1 ELSE 0 END;", restricted);
        Assert.Equal(1, await permissions.ExecuteScalarAsync(token));
        using var denied = new SqlCommand("DELETE FROM dbo.MasterWriteTerminalAudit WHERE 1=0;", restricted);
        Assert.Equal(229, (await Assert.ThrowsAsync<SqlException>(() => denied.ExecuteNonQueryAsync(token))).Number);
    }
}
