using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.HttpHost;
using MyDmsVn.Server.Infrastructure.Identity;
using MyDmsVn.Server.HttpHost.Security.Caching;
using Xunit;
using LiveFixture = MyDmsVn.Server.AspNetCoreHost.Tests.Vps05cDesktopRouteLiveParityTests.DesktopLiveFixture;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

public sealed class VpsPermissionCacheTests
{
    private sealed class Reader : IPermissionGenerationReader
    {
        internal int Calls;
        public Task<long> ReadCurrentAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Calls);
            return Task.FromResult(1L);
        }
    }

    private static Dictionary<string, string?> Settings() => new()
    {
        ["MYDMSVN_WEB_ORIGIN"] = "https://app.example.test",
        ["MYDMSVN_WEB_JWT_ISSUER"] = "https://app.example.test",
        ["MYDMSVN_WEB_JWT_AUDIENCE"] = "cache-composition",
        ["MYDMSVN_WEB_JWT_ACTIVE_KID"] = "test-key",
        ["MYDMSVN_WEB_JWT_KEYS"] = "test-key:" + Convert.ToBase64String(new byte[32]),
        ["MYDMSVN_WEB_OPERATION_MODE"] = "web5",
        ["MYDMSVN_WEB_SQL_CONNECTION_STRING"] = "Server=localhost;Database=composition_only;Encrypt=True;TrustServerCertificate=False",
        ["MYDMSVN_WEB_SUPERUSER_USERNAME"] = "composition-user"
    };

    private static IConfiguration Config(Dictionary<string, string?> settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

    private static void EnableCache(Dictionary<string, string?> settings)
    {
        settings["MYDMSVN_WEB_DESKTOP_API"] = "enabled";
        settings["MYDMSVN_MASTER_WRITE_REQUIRED"] = "enabled";
        settings["MYDMSVN_MASTER_WRITE_HMAC_KEY"] = Convert.ToBase64String(new byte[32]);
        settings["MYDMSVN_CATALOG_ROWVERSION"] = "enabled";
        settings["MYDMSVN_PERMISSION_GENERATION_SCHEMA"] = "enabled";
        settings["MYDMSVN_PERMISSION_CACHE"] = "enabled";
    }

    internal static IConfiguration EnabledConfiguration(string connectionString)
    {
        var settings = Settings();
        settings["MYDMSVN_WEB_SQL_CONNECTION_STRING"] = connectionString;
        EnableCache(settings);
        return Config(settings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeCompositionWrapsOnlyPermissionStore(bool enabled)
    {
        var settings = Settings();
        if (enabled) EnableCache(settings);
        var services = new ServiceCollection();
        services.AddVps10HostServices(Config(settings));
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var scope = first.ServiceProvider;
        var raw = scope.GetRequiredService<SqlIdentityStore>();
        Assert.Same(raw, scope.GetRequiredService<IUserStore>());
        Assert.Same(raw, scope.GetRequiredService<IUserAccountValidator>());
        Assert.Equal(enabled, provider.GetRequiredService<HostDeploymentOptions>().PermissionCache.Enabled);
        if (enabled)
        {
            Assert.IsType<CachedPermissionStore>(scope.GetRequiredService<IPermissionStore>());
            Assert.NotSame(scope.GetRequiredService<IPermissionStore>(), second.ServiceProvider.GetRequiredService<IPermissionStore>());
            Assert.Same(scope.GetRequiredService<PermissionSnapshotMemoryCache>(), second.ServiceProvider.GetRequiredService<PermissionSnapshotMemoryCache>());
        }
        else
        {
            Assert.Same(raw, scope.GetRequiredService<IPermissionStore>());
            Assert.Null(provider.GetService<PermissionSnapshotMemoryCache>());
            Assert.Null(provider.GetService<IPermissionGenerationReader>());
        }
    }

    [Theory]
    [InlineData("MYDMSVN_PERMISSION_CACHE", "enabled")]
    [InlineData("MYDMSVN_PERMISSION_CACHE", "ENABLED")]
    [InlineData("MYDMSVN_PERMISSION_CACHE", "")]
    [InlineData("MYDMSVN_PERMISSION_CACHE_TTL_SECONDS", "0")]
    [InlineData("MYDMSVN_PERMISSION_CACHE_TTL_SECONDS", "3601")]
    [InlineData("MYDMSVN_PERMISSION_CACHE_TTL_SECONDS", "+5")]
    [InlineData("MYDMSVN_PERMISSION_CACHE_SIZE_MIB", "0")]
    [InlineData("MYDMSVN_PERMISSION_CACHE_SIZE_MIB", "257")]
    public void InvalidConfigOrMissingCapabilityRefusesComposition(string key, string value)
    {
        var settings = Settings();
        settings[key] = value;
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddVps10HostServices(Config(settings)));
        Assert.Empty(services);
    }

    [Fact]
    public void SettingsAreIncludedInImmutableEnvironmentSnapshot()
    {
        var settings = Settings();
        settings["MYDMSVN_PERMISSION_CACHE"] = "disabled";
        settings["MYDMSVN_PERMISSION_CACHE_TTL_SECONDS"] = "3600";
        settings["MYDMSVN_PERMISSION_CACHE_SIZE_MIB"] = "256";
        var config = HostOptionsRegistration.Snapshot(key => settings.GetValueOrDefault(key));
        settings["MYDMSVN_PERMISSION_CACHE_TTL_SECONDS"] = "1";
        var options = HostOptionsRegistration.Read(config).PermissionCache;
        Assert.False(options.Enabled);
        Assert.Equal(TimeSpan.FromHours(1), options.AbsoluteExpiration);
        Assert.Equal(256L * 1024 * 1024, options.SizeBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedConsumersKeepPolicyOnWarmHits(bool deny)
    {
        var reader = new Reader();
        await using var baseline = await LiveFixture.StartAsync(denyPermissions: deny);
        await using var cached = await LiveFixture.StartAsync(denyPermissions: deny, permissionGeneration: reader);
        var paths = new[]
        {
            "/api/v1/security/permissions/check?key=Inventory.Balances.Read",
            "/api/v1/inventory/balances?pageNumber=1&pageSize=25",
            "/api/v1/auth/capabilities?feature=inventory-balances"
        };
        for (var i = 0; i < 2; i++)
        {
            foreach (var path in paths)
            {
                using var expected = await baseline.SendAsync("GET", path, null);
                using var actual = await cached.SendAsync("GET", path, null);
                Assert.Equal(expected.StatusCode, actual.StatusCode);
                Assert.Equal(await expected.Content.ReadAsStringAsync(), await actual.Content.ReadAsStringAsync());
                Assert.Equal(expected.Headers.CacheControl?.ToString(), actual.Headers.CacheControl?.ToString());
            }
        }
        Assert.Equal(6, baseline.PermissionChecks.Count);
        Assert.Single(cached.PermissionChecks);
        Assert.Equal(7, reader.Calls);
        Assert.Equal(baseline.SessionValidationCalls, cached.SessionValidationCalls);
        Assert.Equal(baseline.HandlerCalls, cached.HandlerCalls);

        // Existing admission must still run on a warm snapshot.
        var probes = reader.Calls;
        cached.RevokeTestSession();
        using var revoked = await cached.SendAsync("GET", paths[0], null);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        Assert.Equal(probes, reader.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuditAndCorrelationRemainPerRequest(bool deny)
    {
        var reader = new Reader();
        await using var baseline = await LiveFixture.StartAsync(denyPermissions: deny);
        await using var cached = await LiveFixture.StartAsync(denyPermissions: deny, permissionGeneration: reader);
        const string path = "/api/v1/sales-receipts/9223372036854775807/post";
        const string body = "{\"expectedVersion\":\"AAAAAAAAAAI=\"}";
        var correlations = new[] { "cache01b_audit_1", "cache01b_audit_2" };
        foreach (var correlation in correlations)
        {
            using var expected = await baseline.SendAsync("POST", path, body, correlationId: correlation);
            using var actual = await cached.SendAsync("POST", path, body, correlationId: correlation);
            Assert.Equal(deny ? HttpStatusCode.Forbidden : HttpStatusCode.OK, expected.StatusCode);
            Assert.Equal(expected.StatusCode, actual.StatusCode);
            Assert.Equal(await expected.Content.ReadAsStringAsync(), await actual.Content.ReadAsStringAsync());
            Assert.Equal(new[] { correlation }, actual.Headers.GetValues("X-Correlation-ID"));
        }

        Assert.Equal(2, baseline.PermissionChecks.Count);
        Assert.Single(cached.PermissionChecks);
        Assert.Equal(3, reader.Calls);
        Assert.Equal(deny ? 0 : 2, cached.HandlerCalls);
        Assert.Equal(baseline.HandlerCalls, cached.HandlerCalls);
        Assert.Equal(2, baseline.AuditEntries.Count);
        Assert.Equal(2, cached.AuditEntries.Count);
        for (var i = 0; i < correlations.Length; i++)
        {
            var expected = baseline.AuditEntries[i];
            var actual = cached.AuditEntries[i];
            Assert.Equal(SecurityAuditAction.SalesReceiptPost, actual.Action);
            Assert.Equal(deny ? SecurityAuditOutcome.Denied : SecurityAuditOutcome.Admitted, actual.Outcome);
            Assert.Equal(1, actual.UserId);
            Assert.Equal(correlations[i], actual.CorrelationId);
            Assert.Equal(expected.Action, actual.Action);
            Assert.Equal(expected.Outcome, actual.Outcome);
            Assert.Equal(expected.UserId, actual.UserId);
            Assert.Equal(expected.DocumentType, actual.DocumentType);
            Assert.Equal(expected.DocumentId, actual.DocumentId);
            Assert.Equal(expected.CorrelationId, actual.CorrelationId);
        }
    }
}
