using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Infrastructure.Identity;
using MyDmsVn.Server.Infrastructure.Operations;
using MyDmsVn.Server.Infrastructure.Persistence;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class PermissionCacheGenerationSqlTests
{
    private const string Marker = "SELECT Generation FROM dbo.SecurityAuthorizationGeneration WHERE Id=1;";
    private static string Connection(string variable)
    {
        var source = Environment.GetEnvironmentVariable(variable);
        Assert.False(string.IsNullOrEmpty(source), "Dedicated disposable SQL is required.");
        var builder = new SqlConnectionStringBuilder(source) { Pooling = false };
        Assert.Equal("localhost,1433", builder.DataSource, ignoreCase: true);
        Assert.StartsWith("MyDmsVnVps07bCiPermission", builder.InitialCatalog, StringComparison.Ordinal);
        Assert.False(builder.TrustServerCertificate);
        Assert.Equal("True", builder.Encrypt.ToString());
        Assert.Equal("true", Environment.GetEnvironmentVariable("CI"));
        Assert.Equal("approved-container-only", Environment.GetEnvironmentVariable("VPS07B_CI_EPHEMERAL_SQL"));
        return builder.ConnectionString;
    }

    private static async Task<long> Generation(SqlConnection connection, CancellationToken token, SqlTransaction? tx = null)
    {
        using var cmd = new SqlCommand(Marker, connection, tx);
        return Assert.IsType<long>(await cmd.ExecuteScalarAsync(token));
    }

    private static async Task<int> Execute(SqlConnection connection, string sql, CancellationToken token, SqlTransaction? tx = null)
    {
        using var cmd = new SqlCommand(sql, connection, tx) { CommandTimeout = 15 };
        return await cmd.ExecuteNonQueryAsync(token);
    }

    [Fact]
    public async Task GenerationChangesOnlyWithCommittedAuthorizationDml()
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = new SqlConnection(Connection("MYDMSVN_CACHE01_FRESH_SQL"));
        await db.OpenAsync(token);

        async Task Mutation(string sql, int rows)
        {
            var before = await Generation(db, token);
            using (var tx = db.BeginTransaction())
            {
                Assert.Equal(rows, await Execute(db, sql, token, tx));
                Assert.Equal(before + (rows == 0 ? 0 : 1), await Generation(db, token, tx));
                tx.Rollback();
            }
            Assert.Equal(before, await Generation(db, token));
            using (var tx = db.BeginTransaction())
            {
                Assert.Equal(rows, await Execute(db, sql, token, tx));
                Assert.Equal(before + (rows == 0 ? 0 : 1), await Generation(db, token, tx));
                tx.Commit();
            }
            Assert.Equal(before + (rows == 0 ? 0 : 1), await Generation(db, token));
        }

        const string users = "SELECT UserId FROM dbo.Users WHERE NormalizedUsername IN (N'CACHE01-U1',N'CACHE01-U2')";
        const string roles = "SELECT RoleId FROM dbo.Roles WHERE NormalizedRoleName IN (N'CACHE01-R1',N'CACHE01-R2')";
        await Mutation(@"INSERT dbo.Users(Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm)
VALUES(N'cache01-u1',N'CACHE01-U1',N'cache user 1',N'Local',N'test',N'test',N'test'),
(N'cache01-u2',N'CACHE01-U2',N'cache user 2',N'Local',N'test',N'test',N'test');", 2);
        await Mutation("UPDATE dbo.Users SET IsActive=0 WHERE UserId IN (" + users + ") AND IsActive=1;", 2);
        await Mutation("UPDATE dbo.Users SET IsActive=1 WHERE UserId=-1;", 0);
        await Mutation(@"INSERT dbo.Roles(RoleName,NormalizedRoleName)
VALUES(N'cache01-r1',N'CACHE01-R1'),(N'cache01-r2',N'CACHE01-R2');", 2);
        await Mutation("UPDATE dbo.Roles SET IsActive=0 WHERE RoleId IN (" + roles + ") AND IsActive=1;", 2);
        await Mutation("INSERT dbo.UserRoles(UserId,RoleId) SELECT u.UserId,r.RoleId FROM (" + users + ") u CROSS JOIN (" + roles + ") r;", 4);
        await Mutation("UPDATE dbo.UserRoles SET CreatedAtUtc=SYSUTCDATETIME() WHERE UserId IN (" + users + ");", 4);
        await Mutation("INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) SELECT UserId,N'Cache01.Test',1 FROM (" + users + ") u;", 2);
        await Mutation("UPDATE dbo.UserPermissions SET Granted=0 WHERE UserId IN (" + users + ") AND Granted=1;", 2);
        await Mutation("INSERT dbo.RolePermissions(RoleId,PermissionKey) SELECT RoleId,N'Cache01.Test' FROM (" + roles + ") r;", 2);
        await Mutation("UPDATE dbo.RolePermissions SET PermissionKey=N'Cache01.Test2' WHERE RoleId IN (" + roles + ") AND PermissionKey=N'Cache01.Test';", 2);
        await Mutation(@"INSERT dbo.SystemSecuritySettings(Id,SuperuserUserId,BoundNormalizedUsername)
SELECT 1,UserId,NormalizedUsername FROM dbo.Users WHERE NormalizedUsername=N'CACHE01-U1';", 1);
        await Mutation("UPDATE dbo.SystemSecuritySettings SET BoundNormalizedUsername=N'CACHE01-RENAMED' WHERE Id=1 AND BoundNormalizedUsername=N'CACHE01-U1';", 1);
        await Mutation("DELETE dbo.SystemSecuritySettings WHERE Id=1;", 1);
        await Mutation("DELETE dbo.RolePermissions WHERE RoleId IN (" + roles + ");", 2);
        await Mutation("DELETE dbo.UserPermissions WHERE UserId IN (" + users + ");", 2);
        await Mutation("DELETE dbo.UserRoles WHERE UserId IN (" + users + ");", 4);
        await Mutation("DELETE dbo.Roles WHERE RoleId IN (" + roles + ");", 2);
        await Mutation("DELETE dbo.Users WHERE UserId IN (" + users + ");", 2);
    }

    [Fact]
    public async Task FreshUpgradeFingerprintsAndTriggerInventoryAgree()
    {
        var token = TestContext.Current.CancellationToken;
        async Task<string> Read(string variable)
        {
            await using var db = new SqlConnection(Connection(variable));
            await db.OpenAsync(token);
            Assert.Equal(SchemaCompatibilityStatus.TooNew,
                (await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(db, token, requireCatalogConflict: true)).Status);
            Assert.True((await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(db, token, requirePermissionGeneration: true)).IsCompatible);
            Assert.True(await Generation(db, token) >= 0);
            using var count = new SqlCommand(@"
SELECT COUNT(*) FROM sys.triggers t JOIN sys.tables p ON p.object_id=t.parent_id
JOIN sys.sql_modules m ON m.object_id=t.object_id
WHERE p.schema_id=SCHEMA_ID(N'dbo') AND p.name IN
(N'Users',N'Roles',N'UserRoles',N'UserPermissions',N'RolePermissions',N'SystemSecuritySettings')
AND t.name=N'TR_'+p.name+N'_SecurityAuthorizationGeneration'
AND t.is_disabled=0 AND t.is_instead_of_trigger=0 AND t.is_not_for_replication=0
AND m.execute_as_principal_id IS NULL
AND (SELECT COUNT(*) FROM sys.trigger_events e WHERE e.object_id=t.object_id AND e.type_desc IN(N'INSERT',N'UPDATE',N'DELETE'))=3;", db);
            Assert.Equal(6, await count.ExecuteScalarAsync(token));
            return await SqlSchemaDefinitionFingerprint.ReadAsync(db, token);
        }
        var fresh = await Read("MYDMSVN_CACHE01_FRESH_SQL");
        Assert.Equal(SqlSchemaDefinitionFingerprint.Schema19Candidate, fresh);
        Assert.Equal(fresh, await Read("MYDMSVN_CACHE01_UPGRADE_SQL"));
    }

    [Fact]
    public async Task RestrictedRuntimePasswordReplacementKeepsRowCountAndCannotTamperWithMarker()
    {
        var token = TestContext.Current.CancellationToken;
        await using var admin = new SqlConnection(Connection("MYDMSVN_CACHE01_UPGRADE_SQL"));
        await admin.OpenAsync(token);
        var runtimeString = Connection("MYDMSVN_CACHE01_RUNTIME_SQL");
        await using var runtime = new SqlConnection(runtimeString);
        await runtime.OpenAsync(token);
        var validator = new SqlWebRuntimePrincipalValidator(requireJournal: true, requireResolution: true,
            requireDesktopApi: true, requirePermissionGeneration: true);
        await validator.ValidateConnectionAsync(runtime, token);
        using (var check = new SqlCommand(@"
SELECT CASE WHEN ISNULL(HAS_PERMS_BY_NAME(N'dbo.SecurityAuthorizationGeneration',N'OBJECT',N'SELECT'),0)=1
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.SecurityAuthorizationGeneration',N'OBJECT',N'INSERT'),0)=0
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.SecurityAuthorizationGeneration',N'OBJECT',N'UPDATE'),0)=0
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.SecurityAuthorizationGeneration',N'OBJECT',N'DELETE'),0)=0
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.Users',N'OBJECT',N'ALTER'),0)=0
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo',N'SCHEMA',N'ALTER'),0)=0
AND ISNULL(IS_ROLEMEMBER(N'db_owner'),0)=0 THEN 1 ELSE 0 END;", runtime))
            Assert.Equal(1, await check.ExecuteScalarAsync(token));

        var store = new SqlIdentityStore(new SqlConnectionFactory(runtimeString));
        var account = await store.FindByNormalizedUsernameAsync("CACHE01-PRESERVED", token);
        Assert.NotNull(account);
        var before = await Generation(runtime, token);
        var replacement = new PasswordReplacement(account!.UserId, account.PasswordHash, account.PasswordAlgorithm,
            "replaced", "test", "test", DateTime.UtcNow);
        Assert.True(await store.TryReplacePasswordAsync(replacement, token));
        Assert.Equal(before + 1, await Generation(runtime, token));
        Assert.False(await store.TryReplacePasswordAsync(replacement, token));
        Assert.Equal(before + 1, await Generation(runtime, token));
        foreach (var sql in new[] {
            "UPDATE dbo.SecurityAuthorizationGeneration SET Generation=Generation+1 WHERE Id=1;",
            "DELETE dbo.SecurityAuthorizationGeneration WHERE Id=1;",
            "DISABLE TRIGGER dbo.TR_Users_SecurityAuthorizationGeneration ON dbo.Users;"
        })
            await Assert.ThrowsAsync<SqlException>(() => Execute(runtime, sql, token));
        Assert.Equal(before + 1, await Generation(admin, token));
    }

    [Fact]
    public async Task MissingOrExhaustedGenerationRollsBackWriter()
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = new SqlConnection(Connection("MYDMSVN_CACHE01_UPGRADE_SQL"));
        await db.OpenAsync(token);
        foreach (var corruption in new[] {
            "DELETE dbo.SecurityAuthorizationGeneration WHERE Id=1;",
            "UPDATE dbo.SecurityAuthorizationGeneration SET Generation=9223372036854775807 WHERE Id=1;"
        })
        {
            var before = await Generation(db, token);
            using var tx = db.BeginTransaction();
            await Execute(db, corruption, token, tx);
            var error = await Assert.ThrowsAsync<SqlException>(() => Execute(db,
                "UPDATE dbo.Users SET DisplayName=N'not committed' WHERE NormalizedUsername=N'CACHE01-PRESERVED';", token, tx));
            Assert.Equal(51819, error.Number);
            if (tx.Connection != null) tx.Rollback();
            Assert.Equal(before, await Generation(db, token));
            using var check = new SqlCommand("SELECT DisplayName FROM dbo.Users WHERE NormalizedUsername=N'CACHE01-PRESERVED';", db);
            Assert.Equal("Preserved user", await check.ExecuteScalarAsync(token));
        }
    }

    [Fact]
    public async Task GenerationCapabilityRejectsDriftAndMissingReadGrant()
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = new SqlConnection(Connection("MYDMSVN_CACHE01_UPGRADE_SQL"));
        await db.OpenAsync(token);
        async Task<bool> Compatible() =>
            (await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(db, token, requirePermissionGeneration: true)).IsCompatible;
        Assert.True(await Compatible());
        try
        {
            await Execute(db, "DISABLE TRIGGER dbo.TR_Users_SecurityAuthorizationGeneration ON dbo.Users;", token);
            Assert.False(await Compatible());
        }
        finally
        {
            await Execute(db, "ENABLE TRIGGER dbo.TR_Users_SecurityAuthorizationGeneration ON dbo.Users;", token);
        }
        Assert.True(await Compatible());
        // The definition hash excludes row contents; singleton proof must catch a missing row.
        var before = await Generation(db, token);
        try
        {
            await Execute(db, "DELETE dbo.SecurityAuthorizationGeneration WHERE Id=1;", token);
            Assert.False(await Compatible());
        }
        finally
        {
            using var restore = new SqlCommand("INSERT dbo.SecurityAuthorizationGeneration(Id,Generation) VALUES(1,@generation);", db);
            restore.Parameters.AddWithValue("@generation", before);
            await restore.ExecuteNonQueryAsync(token);
        }
        Assert.True(await Compatible());
        var validator = new SqlWebRuntimePrincipalValidator(requireJournal: true, requireResolution: true,
            requireDesktopApi: true, requirePermissionGeneration: true);
        var runtimeString = Connection("MYDMSVN_CACHE01_RUNTIME_SQL");
        await validator.ValidateAsync(runtimeString, token);
        try
        {
            await Execute(db, "DENY SELECT ON OBJECT::dbo.SecurityAuthorizationGeneration TO cache01_runtime;", token);
            var refusal = await Assert.ThrowsAsync<DesktopStartupException>(() => validator.ValidateAsync(runtimeString, token));
            Assert.Equal("Security.WebRuntimePrincipalUnderprivileged", refusal.Code);
        }
        finally
        {
            await Execute(db, "REVOKE SELECT ON OBJECT::dbo.SecurityAuthorizationGeneration FROM cache01_runtime;", token);
        }
        await validator.ValidateAsync(runtimeString, token);
    }

    [Fact]
    public async Task ConcurrentSecurityWritersKeepGenerationAndMutationsAtomic()
    {
        var token = TestContext.Current.CancellationToken;
        var source = Connection("MYDMSVN_CACHE01_UPGRADE_SQL");
        await using var oracle = new SqlConnection(source);
        await oracle.OpenAsync(token);
        await Execute(oracle, @"INSERT dbo.Roles(RoleName,NormalizedRoleName)
VALUES(N'cache01-race1',N'CACHE01-RACE1'),(N'cache01-race2',N'CACHE01-RACE2');", token);
        var before = await Generation(oracle, token);
        await using var writer1 = new SqlConnection(source);
        await using var writer2 = new SqlConnection(source);
        await writer1.OpenAsync(token);
        await writer2.OpenAsync(token);
        using var tx1 = writer1.BeginTransaction();
        Assert.Equal(1, await Execute(writer1,
            "UPDATE dbo.Roles SET IsActive=0 WHERE NormalizedRoleName=N'CACHE01-RACE1';", token, tx1));
        var secondStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<int> SecondWriter()
        {
            using var tx2 = writer2.BeginTransaction();
            secondStarted.SetResult(writer2.ServerProcessId);
            var rows = await Execute(writer2,
                "UPDATE dbo.Roles SET IsActive=0 WHERE NormalizedRoleName=N'CACHE01-RACE2';", token, tx2);
            tx2.Commit();
            return rows;
        }
        var second = SecondWriter();
        try
        {
            var secondId = await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(8));
            // Wait for the observed SQL blocking relationship, not an assumed sleep order.
            using var wait = new SqlCommand(@"SELECT COUNT(*) FROM sys.dm_exec_requests
WHERE session_id=@second AND blocking_session_id=@first AND wait_type LIKE N'LCK[_]M[_]%';", oracle);
            wait.Parameters.AddWithValue("@second", secondId);
            wait.Parameters.AddWithValue("@first", writer1.ServerProcessId);
            while (Convert.ToInt32(await wait.ExecuteScalarAsync(limit.Token)) != 1)
            {
                Assert.False(second.IsCompleted, "Second writer completed before first transaction released the marker.");
                await Task.Delay(25, limit.Token);
            }
            tx1.Rollback();
        }
        finally
        {
            if (tx1.Connection != null) tx1.Rollback();
        }
        Assert.Equal(1, await second.WaitAsync(TimeSpan.FromSeconds(15), token));
        Assert.Equal(before + 1, await Generation(oracle, token));
        using var check = new SqlCommand(@"SELECT COUNT(*) FROM dbo.Roles WHERE
(NormalizedRoleName=N'CACHE01-RACE1' AND IsActive=1) OR
(NormalizedRoleName=N'CACHE01-RACE2' AND IsActive=0);", oracle);
        Assert.Equal(2, await check.ExecuteScalarAsync(token));
        await Execute(oracle, "DELETE dbo.Roles WHERE NormalizedRoleName IN(N'CACHE01-RACE1',N'CACHE01-RACE2');", token);
    }
}
