using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyDmsVn.Server.Application;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Application.Operations;
using MyDmsVn.Server.Application.Persistence;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.Infrastructure;
using MyDmsVn.Server.HttpHost;
using MyDmsVn.Server.Infrastructure.Identity;
using MyDmsVn.Server.Infrastructure.Persistence;
using MyDmsVn.Server.HttpHost.Security.Caching;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class PermissionCacheSqlTests
{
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

    [Fact]
    public async Task RestrictedRuntimeWarmSnapshotTracksIndependentCommittedGrantAndRevoke()
    {
        var token = TestContext.Current.CancellationToken;
        var runtimeString = Connection("MYDMSVN_CACHE01_RUNTIME_SQL");
        var adminString = Connection("MYDMSVN_CACHE01_UPGRADE_SQL");
        await using var writer = new SqlConnection(adminString);
        await writer.OpenAsync(token);
        var name = "CACHE01B-" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        const string permission = "Catalog.Products.Read";

        async Task<int> Execute(string sql, int userId, SqlTransaction? transaction = null)
        {
            using var command = new SqlCommand(sql, writer, transaction) { CommandTimeout = 15 };
            command.Parameters.AddWithValue("@user", userId);
            return await command.ExecuteNonQueryAsync(token);
        }

        using var insert = new SqlCommand(@"
INSERT dbo.Users(Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm)
VALUES(@name,@name,N'Cache smoke',N'Local',N'test',N'test',N'test');
SELECT UserId FROM dbo.Users WHERE NormalizedUsername=@name;", writer);
        insert.Parameters.AddWithValue("@name", name);
        var userId = Assert.IsType<int>(await insert.ExecuteScalarAsync(token));
        try
        {
            var raw = new SqlIdentityStore(new SqlConnectionFactory(runtimeString));
            var reader = new SqlPermissionGenerationReader(runtimeString);
            using var cache = new PermissionSnapshotMemoryCache(new(true));
            var cached = new CachedPermissionStore(raw, reader, cache);
            var initial = await cached.GetSnapshotAsync(userId, permission, token);
            Assert.True(initial.IsAccountActive);
            Assert.Null(initial.DirectDecision);
            Assert.Same(initial, await cached.GetSnapshotAsync(userId, permission, token));
            var generation = await reader.ReadCurrentAsync(token);
            Assert.Equal(1, await Execute("INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES(@user,N'Catalog.Products.Read',1);", userId));
            Assert.True(await reader.ReadCurrentAsync(token) > generation);
            var allowed = await cached.GetSnapshotAsync(userId, permission, token);
            Assert.True(allowed.DirectDecision);
            Assert.Equal((await raw.GetSnapshotAsync(userId, permission, token)).DirectDecision, allowed.DirectDecision);
            Assert.Same(allowed, await cached.GetSnapshotAsync(userId, permission, token));
            using (var tx = writer.BeginTransaction())
            {
                Assert.Equal(1, await Execute("UPDATE dbo.UserPermissions SET Granted=0 WHERE UserId=@user;", userId, tx));
                tx.Rollback();
            }
            Assert.Same(allowed, await cached.GetSnapshotAsync(userId, permission, token));
            Assert.Equal(1, await Execute("UPDATE dbo.UserPermissions SET Granted=0 WHERE UserId=@user;", userId));
            var denied = await cached.GetSnapshotAsync(userId, permission, token);
            Assert.False(denied.DirectDecision);
            Assert.Equal((await raw.GetSnapshotAsync(userId, permission, token)).DirectDecision, denied.DirectDecision);
            Assert.Same(denied, await cached.GetSnapshotAsync(userId, permission, token));
        }
        finally
        {
            await Execute("DELETE dbo.UserPermissions WHERE UserId=@user;", userId);
            await Execute("DELETE dbo.Users WHERE UserId=@user;", userId);
        }
    }

    private sealed class CountingReader(IPermissionGenerationReader inner) : IPermissionGenerationReader
    {
        internal int Calls;
        public Task<long> ReadCurrentAsync(CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return inner.ReadCurrentAsync(token);
        }
    }

    [Fact]
    public async Task TransactionalAuthorizationNeverResolvesCachedStore()
    {
        var token = TestContext.Current.CancellationToken;
        var runtimeString = Connection("MYDMSVN_CACHE01_RUNTIME_SQL");
        var adminString = Connection("MYDMSVN_CACHE01_UPGRADE_SQL");
        await using var writer = new SqlConnection(adminString);
        await writer.OpenAsync(token);
        var name = "CACHE01B-TX-" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        var session = Guid.NewGuid();
        async Task<object?> Execute(string sql, params (string Name, object Value)[] parameters)
        {
            using var cmd = new SqlCommand(sql, writer) { CommandTimeout = 15 };
            foreach (var parameter in parameters)
                cmd.Parameters.AddWithValue(parameter.Name, parameter.Value);
            return await cmd.ExecuteScalarAsync(token);
        }

        var actor = Assert.IsType<int>(await Execute(@"
INSERT dbo.Users(Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm)
VALUES(@name,@name,N'Cache transaction',N'Local',N'test',N'test',N'test');
SELECT UserId FROM dbo.Users WHERE NormalizedUsername=@name;", ("@name", name)));
        try
        {
            await Execute(@"
INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES(@actor,@permission,1);
INSERT dbo.WebAuthSessions(SessionId,UserId,CreatedAtUtc,AbsoluteExpiresAtUtc,IdleExpiresAtUtc)
VALUES(@session,@actor,SYSUTCDATETIME(),DATEADD(hour,2,SYSUTCDATETIME()),DATEADD(hour,1,SYSUTCDATETIME()));",
                ("@actor", actor), ("@permission", PermissionKeys.CatalogProductsWrite), ("@session", session));
            var epoch = Assert.IsType<Guid>(await Execute("SELECT DeploymentEpoch FROM dbo.WebDeploymentState WHERE Id=1;"));
            var services = new ServiceCollection();
            services.AddScoped<ICurrentUserAccessor>(_ => new HttpCurrentUserAccessor(CurrentUser.Authenticated(actor, name, name, true)));
            services.AddServerApplication();
            services.AddSqlPersistence(runtimeString, catalogRowVersion: true);
            services.AddNativePermissionCache(new(true), runtimeString);
            var reader = new CountingReader(new SqlPermissionGenerationReader(runtimeString));
            services.Replace(ServiceDescriptor.Singleton<IPermissionGenerationReader>(reader));
            using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            using var scope = provider.CreateScope();
            var authorization = scope.ServiceProvider.GetRequiredService<IPermissionAuthorizationService>();
            Assert.True(await authorization.IsAllowedAsync(PermissionKeys.CatalogProductsWrite, token));
            Assert.True(await authorization.IsAllowedAsync(PermissionKeys.CatalogProductsWrite, token));
            Assert.Equal(3, reader.Calls);
            var probes = reader.Calls;
            var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
            MasterWriteIntent Intent() => new(new MasterWriteIdentity(Guid.NewGuid(), epoch,
                "Catalog.products.Create", null, new byte[32]), session);

            using (var unit = await factory.CreateAsync(token))
            {
                unit.BeginTransaction();
                await unit.Repository<IMasterWriteJournal>().AdmitAsync(Intent(), actor, token);
                unit.Rollback();
            }
            Assert.Equal(probes, reader.Calls);

            // The application pre-check was allowed and is still resident in RAM;
            // an independent committed revoke precedes the business transaction.
            await Execute("UPDATE dbo.UserPermissions SET Granted=0 WHERE UserId=@actor AND PermissionKey=@permission;",
                ("@actor", actor), ("@permission", PermissionKeys.CatalogProductsWrite));
            using (var unit = await factory.CreateAsync(token))
            {
                unit.BeginTransaction();
                var error = await Assert.ThrowsAsync<WebOperationException>(() =>
                    unit.Repository<IMasterWriteJournal>().AdmitAsync(Intent(), actor, token));
                Assert.Equal("Auth.Forbidden", error.Code);
                unit.Rollback();
            }
            Assert.Equal(probes, reader.Calls); // no cache generation probe inside the transaction
            Assert.False(await authorization.IsAllowedAsync(PermissionKeys.CatalogProductsWrite, token));
        }
        finally
        {
            await Execute("DELETE dbo.WebAuthSessions WHERE SessionId=@session; DELETE dbo.UserPermissions WHERE UserId=@actor; DELETE dbo.Users WHERE UserId=@actor;",
                ("@session", session), ("@actor", actor));
        }
    }
}
