using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using LiveFixture = MyDmsVn.Server.AspNetCoreHost.Tests.Vps05cDesktopRouteLiveParityTests.DesktopLiveFixture;
using System.Security.Cryptography;
using MyDmsVn.Server.HttpHost.Features.Operations;
using System.Threading.Tasks;
using ErrorOr;
using Mediator;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using MyDmsVn.Contracts;
using MyDmsVn.Contracts.Security;
using MyDmsVn.Server.Application;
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
public sealed class MasterWriteSecuritySqlTests
{
    [Fact]
    public async Task User_create_has_one_effect_across_secret_collision_and_requires_current_actor_and_grant()
    {
        var token = TestContext.Current.CancellationToken;
        var setup = Environment.GetEnvironmentVariable("MYDMSVN_MASTER_WRITE_A_SQL");
        Assert.SkipWhen(string.IsNullOrEmpty(setup), "Requires a dedicated schema15 A database.");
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

        async Task<int> SeedActor(string name, Guid session) =>
            (int)(await Sql(@"
INSERT dbo.Users(Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm)
VALUES(@name,UPPER(@name),@name,N'Local',N'test',N'test',N'test');
DECLARE @actor int=CONVERT(int,SCOPE_IDENTITY());
INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES(@actor,@manage,1);
INSERT dbo.WebAuthSessions(SessionId,UserId,CreatedAtUtc,AbsoluteExpiresAtUtc,IdleExpiresAtUtc)
VALUES(@session,@actor,SYSUTCDATETIME(),DATEADD(hour,2,SYSUTCDATETIME()),DATEADD(hour,1,SYSUTCDATETIME()));
SELECT @actor;", ("@name", name), ("@manage", PermissionKeys.SecurityUsersManage), ("@session", session)))!;

        ServiceProvider Services(int userId, string username)
        {
            var services = new ServiceCollection();
            services.AddScoped<ICurrentUserAccessor>(_ => new HttpCurrentUserAccessor(CurrentUser.Authenticated(userId, username, username, true)));
            services.AddServerApplication().AddProductionGeneratedMediator();
            services.AddSqlPersistence(source.ConnectionString);
            return services.BuildServiceProvider();
        }

        var suffix = Guid.NewGuid().ToString("N")[..16];
        var actorName = "mw-user-" + suffix;
        var otherName = "mw-other-" + suffix;
        var targetName = "mw-target-" + suffix;
        var session = Guid.NewGuid();
        var otherSession = Guid.NewGuid();
        var actor = await SeedActor(actorName, session);
        var other = await SeedActor(otherName, otherSession);
        var id = Guid.NewGuid();
        var epoch = (Guid)(await Sql("SELECT DeploymentEpoch FROM dbo.WebDeploymentState WHERE Id=1;"))!;
        const string kind = "Security.User.Create";
        var proof = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var auditId = Guid.NewGuid();
        var key = new MasterWriteProofKey(RandomNumberGenerator.GetBytes(32));
        byte[] Digest(string secret) => key.Compute(kind, null, "security-intent-hmac-v1", epoch.ToString("D"), id.ToString("D"), targetName, secret);

        async Task<ErrorOr<SecurityAdministrationResultDto>> Create(string secret, ServiceProvider host, Guid activeSession)
        {
            using var scope = host.CreateScope();
            var command = new MutateSecurityAdministrationCommand(SecurityAdministrationTarget.User,
                SecurityAdministrationOperation.Create, name: targetName, displayName: "Journal case", password: secret, correlationId: auditId)
            {
                JournalIntent = new MasterWriteIntent(new MasterWriteIdentity(id, epoch, kind, null, proof), activeSession,
                    Digest(secret))
            };
            return await scope.ServiceProvider.GetRequiredService<IMediator>().Send(command, token);
        }

        using var writer = Services(actor, actorName);
        using var different = Services(other, otherName);
        var sentSecret = Guid.NewGuid().ToString("N");
        var created = await Create(sentSecret, writer, session);
        Assert.False(created.IsError, created.IsError ? created.FirstError.Code : "");
        Assert.Equal("Idempotency.KeyConflict", (await Create(sentSecret, writer, session)).FirstError.Code);
        var differentSecret = Guid.NewGuid().ToString("N");
        Assert.Equal("Idempotency.KeyConflict", (await Create(differentSecret, writer, session)).FirstError.Code);
        Assert.Equal("Idempotency.KeyConflict", (await Create(sentSecret, different, otherSession)).FirstError.Code);
        Assert.Equal(1, await Sql("SELECT COUNT(*) FROM dbo.Users WHERE NormalizedUsername=UPPER(@target);", ("@target", targetName)));
        Assert.Equal(1, await Sql("SELECT COUNT(*) FROM dbo.SecurityAuditEvents WHERE CorrelationId=@id;", ("@id", auditId)));
        Assert.Equal(1, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteSecurityResult WHERE OperationId=@id;", ("@id", id)));
        var retained = (byte[])(await Sql("SELECT IntentDigest FROM dbo.MasterWriteSecurityResult WHERE OperationId=@id;", ("@id", id)))!;
        Assert.True(retained.SequenceEqual(Digest(sentSecret)));
        Assert.False(retained.SequenceEqual(Digest(differentSecret)));

        async Task<MasterWriteResult> Read(ServiceProvider host, int user, Guid currentSession)
        {
            using var scope = host.CreateScope();
            using var unit = await scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>().CreateAsync(token);
            unit.BeginTransaction();
            var result = await unit.Repository<IMasterWriteJournal>().ReadAsync(id, epoch, proof, user, currentSession, token);
            unit.Commit();
            return result;
        }

        var result = await Read(writer, actor, session);
        Assert.Equal(await Sql("SELECT UserId FROM dbo.Users WHERE NormalizedUsername=UPPER(@target);", ("@target", targetName)), result.ResultId);
        Assert.Equal(created.Value.AssignmentRevision, result.Security!.Revision);
        Assert.Equal(created.Value.Changed, result.Security.Changed);
        Assert.Equal("Operation.NotObserved", (await Assert.ThrowsAsync<WebOperationException>(() => Read(different, other, otherSession))).Code);
        // Exercise the real native Security HTTP pipeline for a role and its import.
        await Sql("INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES(@actor,@key,1);",
            ("@actor", actor), ("@key", PermissionKeys.SecurityRolesManage));
        var live = (source.ConnectionString, CurrentUser.Authenticated(actor, actorName, actorName, true), session);
        await using (var api = await LiveFixture.StartAsync(web45Enabled: true, realSql: live, masterWriteKey: RandomNumberGenerator.GetBytes(32)))
        {
            var epochText = epoch.ToString("D");
            var roleKey = Guid.NewGuid().ToString("D");
            var roleProof = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            async Task<JsonDocument> GetResult(HttpResponseMessage response)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                return JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            }
            using (var creation = await api.SendAsync("POST", "/api/v1/security/mutations",
                JsonSerializer.Serialize(new { target = 1, operation = 0, name = "MW Role " + suffix }),
                operationKey: roleKey, operationEpoch: epochText, operationFingerprint: roleProof, masterWriteProtocol: MasterWriteProtocol.Version))
                Assert.Equal(HttpStatusCode.OK, creation.StatusCode);
            using var roleStatus = await api.SendAsync("GET", "/api/v2/operations/" + roleKey + "/resolution", null,
                operationEpoch: epochText, operationFingerprint: roleProof, masterWriteProtocol: MasterWriteProtocol.Version);
            using var role = await GetResult(roleStatus);
            var roleId = role.RootElement.GetProperty("data").GetProperty("resultId").GetInt32();

            var json = JsonSerializer.Serialize(new { schemaVersion = 1, targetType = "Role", targetId = roleId,
                entries = new[] { new { permissionKey = "Catalog.Customers.Read", decision = "Allow" } } });
            using var preview = await api.SendAsync("POST", "/api/v1/security/import/preview",
                JsonSerializer.Serialize(new { targetType = 1, targetId = roleId, json }));
            using var previewBody = await GetResult(preview);
            var baseline = previewBody.RootElement.GetProperty("data");
            var expectedTargetRevision = baseline.GetProperty("targetRevision").GetInt64();
            var expectedCatalogDigest = baseline.GetProperty("catalogDigest").GetString();
            var importKey = Guid.NewGuid().ToString("D");
            var importProof = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            using (var applied = await api.SendAsync("POST", "/api/v1/security/import/apply",
                JsonSerializer.Serialize(new { targetType = 1, targetId = roleId, json, expectedTargetRevision, expectedCatalogDigest }),
                operationKey: importKey, operationEpoch: epochText, operationFingerprint: importProof, masterWriteProtocol: MasterWriteProtocol.Version))
                Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
            using var importStatus = await api.SendAsync("GET", "/api/v2/operations/" + importKey + "/resolution", null,
                operationEpoch: epochText, operationFingerprint: importProof, masterWriteProtocol: MasterWriteProtocol.Version);
            using var imported = await GetResult(importStatus);
            var outcome = imported.RootElement.GetProperty("data");
            Assert.Equal("Security.Role.Import", outcome.GetProperty("operationKind").GetString());
            Assert.Equal(roleId, outcome.GetProperty("resultId").GetInt32());
            Assert.Equal(1, outcome.GetProperty("security").GetProperty("addedCount").GetInt32());
            Assert.Equal(expectedTargetRevision + 1, outcome.GetProperty("security").GetProperty("revision").GetInt64());
            Assert.Equal(1, await Sql("SELECT COUNT(*) FROM dbo.RolePermissions WHERE RoleId=@role AND PermissionKey=N'Catalog.Customers.Read';", ("@role", roleId)));
        }
        await Sql("UPDATE dbo.UserPermissions SET Granted=0 WHERE UserId=@actor;", ("@actor", actor));
        Assert.Equal("Auth.Forbidden", (await Assert.ThrowsAsync<WebOperationException>(() => Read(writer, actor, session))).Code);
        await Sql("UPDATE dbo.WebAuthSessions SET RevokedAtUtc=SYSUTCDATETIME() WHERE SessionId=@session;", ("@session", session));
        Assert.Equal("Auth.Unauthorized", (await Assert.ThrowsAsync<WebOperationException>(() => Read(writer, actor, session))).Code);
    }
}
