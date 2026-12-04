using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.DbMigrator.SecurityProvisioning;
using MyDmsVn.Server.HttpHost;
using MyDmsVn.Server.Infrastructure.Identity;
using MyDmsVn.Server.Infrastructure.Persistence;
using MyDmsVn.Server.HttpHost.Security.Caching;
using MyDmsVn.Server.Infrastructure.Operations;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

// Execute real production command handlers, confirmation and SQL engines on
// the disposable SQL2022 server. Only masked interactive input is simulated;
// the net48 Windows process itself remains a separate environment boundary.
[Collection("MasterWriteSql")]
public sealed class PermissionCacheProvisioningSqlTests
{
    internal static string Connection(string variable)
    {
        var source = Environment.GetEnvironmentVariable(variable);
        Assert.False(string.IsNullOrEmpty(source), "Dedicated provisioning SQL fixture is required.");
        var builder = new SqlConnectionStringBuilder(source) { Pooling = false };
        Assert.Equal("localhost,1433", builder.DataSource, ignoreCase: true);
        Assert.Equal("MyDmsVnVps07bCiPermissionProvisioning", builder.InitialCatalog);
        Assert.False(builder.TrustServerCertificate);
        Assert.Equal("True", builder.Encrypt.ToString());
        Assert.Equal("true", Environment.GetEnvironmentVariable("CI"));
        Assert.Equal("approved-container-only", Environment.GetEnvironmentVariable("VPS07B_CI_EPHEMERAL_SQL"));
        return builder.ConnectionString;
    }

    [Fact]
    public async Task BootstrapRenameRecoveryAndNativeHostAdmissionUseExactSchema19()
    {
        var token = TestContext.Current.CancellationToken;
        var maintenance = Connection("MYDMSVN_CACHE01_PROVISION_SQL");
        var runtime = Connection("MYDMSVN_CACHE01_PROVISION_RUNTIME_SQL");
        var database = new SqlConnectionStringBuilder(maintenance).InitialCatalog;
        await using var db = new SqlConnection(maintenance);
        await db.OpenAsync(token);
        async Task<T> Scalar<T>(string sql)
        {
            using var cmd = new SqlCommand(sql, db) { CommandTimeout = 15 };
            return Assert.IsType<T>(await cmd.ExecuteScalarAsync(token));
        }
        Assert.Equal(0, await Scalar<int>("SELECT COUNT(*) FROM dbo.Users;"));
        Assert.Equal(0L, await Scalar<long>("SELECT Generation FROM dbo.SecurityAuthorizationGeneration WHERE Id=1;"));
        var server = await Scalar<string>("SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName'));");
        var loader = new SqlConnectionConfigurationLoader(
            key => key == SqlConnectionConfigurationLoader.MigrationConnectionStringEnvironmentVariable ? maintenance : null,
            _ => throw new InvalidOperationException("Unexpected file read."),
            _ => throw new InvalidOperationException("Unexpected installation configuration."));
        var previousUser = Environment.GetEnvironmentVariable(SuperuserConfigurationLoader.EnvironmentVariable);
        var previousInput = Console.In;
        const string original = "cache01-owner";
        const string renamed = "cache01-owner-renamed";
        using var output = new StringWriter();
        using var errors = new StringWriter();
        var secret = new FixtureSecretReader();
        int id;
        var raw = new SqlIdentityStore(new SqlConnectionFactory(runtime));
        using var memory = new PermissionSnapshotMemoryCache(new(true));
        var cached = new CachedPermissionStore(raw, new SqlPermissionGenerationReader(runtime), memory);
        const string permission = PermissionKeys.CatalogProductsRead;
        try
        {
            Environment.SetEnvironmentVariable(SuperuserConfigurationLoader.EnvironmentVariable, original);
            using var confirmation = new StringReader(server + " / " + database + Environment.NewLine);
            Console.SetIn(confirmation);
            Assert.Equal(0, SuperuserBootstrapCommand.Run(
                new[] { "--server", server, "--target", database }, loader, secret, output, errors, DateTime.UtcNow));
            id = await Scalar<int>("SELECT UserId FROM dbo.Users WHERE NormalizedUsername=N'CACHE01-OWNER';");
            Assert.Equal(id, await Scalar<int>("SELECT SuperuserUserId FROM dbo.SystemSecuritySettings WHERE Id=1;"));
            Assert.Equal(2L, await Scalar<long>("SELECT Generation FROM dbo.SecurityAuthorizationGeneration WHERE Id=1;"));
            var initial = await cached.GetSnapshotAsync(id, permission, token);
            Assert.True(new SuperuserIdentityPolicy(original).Matches(id, initial.DatabaseUsername, initial.BoundSuperuserUserId, initial.BoundNormalizedUsername));
            Assert.Same(initial, await cached.GetSnapshotAsync(id, permission, token));

            using var renameConfirmation = new StringReader(database + Environment.NewLine + id + Environment.NewLine);
            Assert.Equal(0, SuperuserMaintenanceCommand.RunRename(
                new[] { "--target", database, "--expected-user-id", id.ToString(), "--new-username", renamed },
                loader, secret, renameConfirmation, output, errors, DateTime.UtcNow));
            Assert.Equal(id, await Scalar<int>("SELECT UserId FROM dbo.Users WHERE NormalizedUsername=N'CACHE01-OWNER-RENAMED';"));
            Assert.Equal("CACHE01-OWNER-RENAMED", await Scalar<string>("SELECT BoundNormalizedUsername FROM dbo.SystemSecuritySettings WHERE Id=1;"));
            Assert.Equal(4L, await Scalar<long>("SELECT Generation FROM dbo.SecurityAuthorizationGeneration WHERE Id=1;"));
            var afterRename = await cached.GetSnapshotAsync(id, permission, token);
            Assert.NotSame(initial, afterRename);
            Assert.False(new SuperuserIdentityPolicy(original).Matches(id, afterRename.DatabaseUsername, afterRename.BoundSuperuserUserId, afterRename.BoundNormalizedUsername));
            Assert.True(new SuperuserIdentityPolicy(renamed).Matches(id, afterRename.DatabaseUsername, afterRename.BoundSuperuserUserId, afterRename.BoundNormalizedUsername));
            Assert.Same(afterRename, await cached.GetSnapshotAsync(id, permission, token));
            Environment.SetEnvironmentVariable(SuperuserConfigurationLoader.EnvironmentVariable, renamed);
            using var recoveryConfirmation = new StringReader(database + Environment.NewLine + id + Environment.NewLine);
            Assert.Equal(0, SuperuserMaintenanceCommand.RunRecovery(
                new[] { "--target", database, "--expected-user-id", id.ToString() },
                loader, secret, recoveryConfirmation, output, errors, DateTime.UtcNow));
            Assert.Equal(5L, await Scalar<long>("SELECT Generation FROM dbo.SecurityAuthorizationGeneration WHERE Id=1;"));
            var recovered = await cached.GetSnapshotAsync(id, permission, token);
            Assert.NotSame(afterRename, recovered);
            Assert.True(new SuperuserIdentityPolicy(renamed).Matches(id, recovered.DatabaseUsername, recovered.BoundSuperuserUserId, recovered.BoundNormalizedUsername));
            Assert.Equal(string.Empty, errors.ToString());
        }
        finally
        {
            Console.SetIn(previousInput);
            Environment.SetEnvironmentVariable(SuperuserConfigurationLoader.EnvironmentVariable, previousUser);
        }

        const string origin = "https://cache01.example.test";
        WebApplicationBuilder Build(bool enabled, bool cache = false)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MYDMSVN_WEB_ORIGIN"] = origin,
                ["MYDMSVN_WEB_JWT_ISSUER"] = origin,
                ["MYDMSVN_WEB_JWT_AUDIENCE"] = "cache01",
                ["MYDMSVN_WEB_JWT_ACTIVE_KID"] = "fixture",
                ["MYDMSVN_WEB_JWT_KEYS"] = "fixture:" + Convert.ToBase64String(new byte[32]),
                ["MYDMSVN_WEB_OPERATION_MODE"] = "web5",
                ["MYDMSVN_WEB_DESKTOP_API"] = "enabled",
                ["MYDMSVN_MASTER_WRITE_REQUIRED"] = "enabled",
                ["MYDMSVN_MASTER_WRITE_HMAC_KEY"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
                ["MYDMSVN_CATALOG_ROWVERSION"] = "enabled",
                ["MYDMSVN_PERMISSION_GENERATION_SCHEMA"] = enabled ? "enabled" : "disabled",
                ["MYDMSVN_PERMISSION_CACHE"] = cache ? "enabled" : "disabled",
                ["MYDMSVN_WEB_SQL_CONNECTION_STRING"] = runtime,
                ["MYDMSVN_WEB_SUPERUSER_USERNAME"] = renamed
            }).Build();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production", Args = Array.Empty<string>() });
            Program.RequireScopeValidation(builder);
            builder.Services.AddVps10HostServices(configuration);
            return builder;
        }

        await using (var app = await Program.BuildAndValidateAsync(Build(true), token))
        {
            Assert.False(app.Lifetime.ApplicationStarted.IsCancellationRequested);
            using var scope = app.Services.CreateScope();
            // 01A adds schema only. No cache decorator is admitted.
            Assert.IsType<SqlIdentityStore>(scope.ServiceProvider.GetRequiredService<IPermissionStore>());
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => Program.BuildAndValidateAsync(Build(false), token));
        await using (var app = await Program.BuildAndValidateAsync(Build(true, cache: true), token))
        {
            Assert.False(app.Lifetime.ApplicationStarted.IsCancellationRequested);
            using var scope = app.Services.CreateScope();
            Assert.IsType<CachedPermissionStore>(scope.ServiceProvider.GetRequiredService<IPermissionStore>());
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => Program.BuildAndValidateAsync(Build(false, cache: true), token));
    }

    private sealed class FixtureSecretReader : IProvisioningSecretReader
    {
        public bool IsInteractive => true;
        public string ReadSecret(string prompt, TextWriter output) => Guid.NewGuid().ToString("N");
    }
}
