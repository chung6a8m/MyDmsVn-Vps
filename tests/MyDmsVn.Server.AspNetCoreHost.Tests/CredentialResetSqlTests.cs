using System;
using System.Data;
using System.Threading.Tasks;
using Mediator;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using MyDmsVn.Server.Application;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.DbMigrator.SecurityProvisioning;
using MyDmsVn.Server.HttpHost;
using MyDmsVn.Server.Infrastructure;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class CredentialResetSqlTests
{
    [Fact]
    public async Task PasswordResetAndRecoveryRevokeOnlyTheCommittedTargetsFamilies()
    {
        var token = TestContext.Current.CancellationToken;
        var maintenance = PermissionCacheProvisioningSqlTests.Connection("MYDMSVN_CACHE01_PROVISION_SQL");
        var runtime = PermissionCacheProvisioningSqlTests.Connection("MYDMSVN_CACHE01_PROVISION_RUNTIME_SQL");
        const string owner = "cache01-owner-renamed";
        var subject = "reset-session-" + Guid.NewGuid().ToString("N");
        var initial = Guid.NewGuid().ToString("N");
        var changed = Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        services.AddServerApplication(owner).AddProductionGeneratedMediator();
        services.AddSqlPersistence(runtime);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        var store = scope.ServiceProvider.GetRequiredService<IWebAuthSessionStore>();
        var administration = scope.ServiceProvider.GetRequiredService<ISecurityAdministrationStore>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher>();
        var engine = new SuperuserMaintenanceEngine(hasher);
        await using var db = new SqlConnection(maintenance);
        await db.OpenAsync(token);
        async Task Execute(string sql)
        {
            using var command = new SqlCommand(sql, db);
            await command.ExecuteNonQueryAsync(token);
        }
        async Task<VerifiedCredential> Login(string username, string password)
        {
            var command = new LoginCommand(username, password);
            var result = await mediator.Send(command, token);
            Assert.False(result.IsError);
            return command.GetVerifiedCredential();
        }
        async Task<WebAuthSessionToken> Issue(VerifiedCredential credential) =>
            Assert.IsType<WebAuthSessionToken>(await store.IssueAsync(credential, token));
        async Task Revoked(WebAuthSessionToken session)
        {
            Assert.Null(await store.GetActiveUserAsync(session.SessionId, session.User.UserId!.Value, token));
            Assert.Null(await store.RotateAsync(session.RefreshToken, token));
        }

        using var ownerQuery = new SqlCommand("SELECT SuperuserUserId FROM dbo.SystemSecuritySettings WHERE Id=1;", db);
        var ownerId = Assert.IsType<int>(await ownerQuery.ExecuteScalarAsync(token));
        await engine.RecoverAsync(maintenance, owner, ownerId, initial, DateTime.UtcNow, token);
        var ownerProof = await Login(owner, initial);
        var ownerFirst = await Issue(ownerProof);
        var ownerSecond = await Issue(ownerProof);

        using var seed = new SqlCommand(@"INSERT dbo.Users(Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm)
VALUES(@name,UPPER(@name),@name,N'Local',@hash,N'',@algorithm); SELECT CONVERT(int,SCOPE_IDENTITY());", db);
        seed.Parameters.Add("@name", SqlDbType.NVarChar, 100).Value = subject;
        seed.Parameters.Add("@hash", SqlDbType.NVarChar, 255).Value = hasher.Hash(initial);
        seed.Parameters.Add("@algorithm", SqlDbType.NVarChar, 100).Value = hasher.Algorithm;
        var subjectId = Assert.IsType<int>(await seed.ExecuteScalarAsync(token));
        using var revisionQuery = new SqlCommand("SELECT AssignmentRevision FROM dbo.Users WHERE UserId=@id;", db);
        revisionQuery.Parameters.Add("@id", SqlDbType.Int).Value = subjectId;
        var revision = Assert.IsType<long>(await revisionQuery.ExecuteScalarAsync(token));
        var oldProof = await Login(subject, initial);
        var first = await Issue(oldProof);
        var second = await Issue(oldProof);
        SecurityAdministrationMutation Reset() => new(SecurityAdministrationTarget.User, SecurityAdministrationOperation.SetPassword,
            ownerId, subjectId, 0, null, null, null, null, null, hasher.Hash(changed), hasher.Algorithm,
            null, null, revision, null, Guid.NewGuid());

        // Fail the latter half of revocation, after the password and family writes.
        await Execute("CREATE TRIGGER dbo.TR_CredentialResetFault ON dbo.WebRefreshTokens AFTER UPDATE AS RAISERROR ('Fixture rollback.', 16, 1);");
        try
        {
            var fault = await Assert.ThrowsAsync<SqlException>(() => administration.ApplyAsync(Reset(), token));
            Assert.Contains("Fixture rollback.", fault.Message, StringComparison.Ordinal);
            var recoveryFault = await Assert.ThrowsAsync<SqlException>(() =>
                engine.RecoverAsync(maintenance, owner, ownerId, changed, DateTime.UtcNow, token));
            Assert.Contains("Fixture rollback.", recoveryFault.Message, StringComparison.Ordinal);
        }
        finally { await Execute("DROP TRIGGER dbo.TR_CredentialResetFault;"); }
        Assert.Equal(revision, await revisionQuery.ExecuteScalarAsync(token));
        await Login(subject, initial);
        await Login(owner, initial);
        Assert.NotNull(await store.GetActiveUserAsync(first.SessionId, subjectId, token));
        first = Assert.IsType<WebAuthSessionToken>(await store.RotateAsync(first.RefreshToken, token));
        Assert.NotNull(await store.GetActiveUserAsync(second.SessionId, subjectId, token));

        Assert.False((await administration.ApplyAsync(Reset(), token)).IsError);
        await Revoked(first);
        await Revoked(second);
        Assert.Null(await store.IssueAsync(oldProof, token));
        Assert.True((await mediator.Send(new LoginCommand(subject, initial), token)).IsError);
        var current = await Issue(await Login(subject, changed));
        Assert.NotNull(await store.GetActiveUserAsync(ownerFirst.SessionId, ownerId, token));
        ownerSecond = Assert.IsType<WebAuthSessionToken>(await store.RotateAsync(ownerSecond.RefreshToken, token));

        // A maintenance timestamp earlier than issuance must respect both revocation constraints.
        await engine.RecoverAsync(maintenance, owner, ownerId, changed, DateTime.UtcNow.AddMinutes(-1), token);
        await Revoked(ownerFirst);
        await Revoked(ownerSecond);
        Assert.Null(await store.IssueAsync(ownerProof, token));
        Assert.True((await mediator.Send(new LoginCommand(owner, initial), token)).IsError);
        await Issue(await Login(owner, changed));
        Assert.NotNull(await store.GetActiveUserAsync(current.SessionId, subjectId, token));
        Assert.NotNull(await store.RotateAsync(current.RefreshToken, token));
    }
}
