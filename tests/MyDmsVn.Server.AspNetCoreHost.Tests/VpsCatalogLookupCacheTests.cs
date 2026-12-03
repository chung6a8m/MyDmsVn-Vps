using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Catalog;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.HttpHost;
using MyDmsVn.Server.Infrastructure.Catalog;
using MyDmsVn.Server.Infrastructure.Catalog.Caching;
using Xunit;
using LiveFixture = MyDmsVn.Server.AspNetCoreHost.Tests.Vps05cDesktopRouteLiveParityTests.DesktopLiveFixture;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

public sealed class VpsCatalogLookupCacheTests
{
    private const string Lookup = "/api/v1/catalog/products/lookup?limit=25";

    internal static Dictionary<string, string?> Settings(bool coordinated = false) =>
        new()
        {
            ["MYDMSVN_WEB_ORIGIN"] = "https://app.example.test",
            ["MYDMSVN_WEB_JWT_ISSUER"] = "https://app.example.test",
            ["MYDMSVN_WEB_JWT_AUDIENCE"] = "catalog-cache",
            ["MYDMSVN_WEB_JWT_ACTIVE_KID"] = "test-key",
            ["MYDMSVN_WEB_JWT_KEYS"] = "test-key:" + Convert.ToBase64String(new byte[32]),
            ["MYDMSVN_WEB_OPERATION_MODE"] = "web5",
            ["MYDMSVN_WEB_SQL_CONNECTION_STRING"] = "Server=localhost;Database=composition_only;Encrypt=True;TrustServerCertificate=False",
            ["MYDMSVN_WEB_SUPERUSER_USERNAME"] = "composition-user",
            ["MYDMSVN_WEB_DESKTOP_API"] = coordinated ? "enabled" : "disabled",
            ["MYDMSVN_MASTER_WRITE_REQUIRED"] = coordinated ? "enabled" : "disabled",
            ["MYDMSVN_MASTER_WRITE_HMAC_KEY"] = coordinated ? Convert.ToBase64String(new byte[32]) : null,
            ["MYDMSVN_CATALOG_ROWVERSION"] = coordinated ? "enabled" : "disabled",
            ["MYDMSVN_PERMISSION_GENERATION_SCHEMA"] = coordinated ? "enabled" : "disabled",
            ["MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA"] = coordinated ? "enabled" : "disabled"
        };

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void NativeCompositionWrapsOnlyProductLookup(bool enabled, bool permissionEnabled, bool schema21)
    {
        var settings = Settings(coordinated: enabled || schema21);
        if (schema21) settings["MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA"] = "schema21";
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE"] = enabled ? "enabled" : "disabled";
        settings["MYDMSVN_PERMISSION_CACHE"] = permissionEnabled ? "enabled" : "disabled";
        var services = new ServiceCollection();
        services.AddVps10HostServices(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var scope = first.ServiceProvider;
        Assert.Equal(enabled, provider.GetRequiredService<HostDeploymentOptions>().CatalogLookupCache.Enabled);
        Assert.IsType<SqlWarehouseQueryService>(scope.GetRequiredService<IWarehouseQueryService>());
        Assert.IsType<SqlCustomerQueryService>(scope.GetRequiredService<ICustomerQueryService>());
        Assert.IsType<SqlEmployeeQueryService>(scope.GetRequiredService<IEmployeeQueryService>());
        Assert.Equal(permissionEnabled, provider.GetRequiredService<HostDeploymentOptions>().PermissionCache.Enabled);
        Assert.NotNull(scope.GetRequiredService<IPermissionStore>());
        if (enabled)
        {
            Assert.IsType<CachedProductQueryService>(scope.GetRequiredService<IProductQueryService>());
            Assert.NotSame(scope.GetRequiredService<IProductQueryService>(), second.ServiceProvider.GetRequiredService<IProductQueryService>());
            Assert.Same(provider.GetRequiredService<CatalogLookupMemoryCache>(), second.ServiceProvider.GetRequiredService<CatalogLookupMemoryCache>());
            Assert.IsType<SqlCatalogLookupGenerationReader>(provider.GetRequiredService<ICatalogLookupGenerationReader>());
        }
        else
        {
            Assert.IsType<SqlProductQueryService>(scope.GetRequiredService<IProductQueryService>());
            Assert.Null(provider.GetService<CatalogLookupMemoryCache>());
            Assert.Null(provider.GetService<ICatalogLookupGenerationReader>());
        }
    }

    [Theory]
    [InlineData(false, "products")]
    [InlineData(true, "products")]
    [InlineData(true, "warehouses")]
    [InlineData(true, "products,warehouses")]
    public void Schema22KeepsCustomerAndEmployeeUncached(bool enabled, string families)
    {
        var settings = Settings(coordinated: true);
        settings["MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA"] = "schema22";
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE"] = enabled ? "enabled" : "disabled";
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES"] = families;
        var services = new ServiceCollection();
        services.AddVps10HostServices(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        Assert.IsType<SqlCustomerQueryService>(scope.ServiceProvider.GetRequiredService<ICustomerQueryService>());
        Assert.IsType<SqlEmployeeQueryService>(scope.ServiceProvider.GetRequiredService<IEmployeeQueryService>());
        Assert.Equal(enabled && families.Contains("products", StringComparison.Ordinal),
            scope.ServiceProvider.GetRequiredService<IProductQueryService>() is CachedProductQueryService);
        Assert.Equal(enabled && families.Contains("warehouses", StringComparison.Ordinal),
            scope.ServiceProvider.GetRequiredService<IWarehouseQueryService>() is CachedWarehouseQueryService);
    }

    [Theory]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES", "customers,customers")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES", "products,employees")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_CACHE_SEARCH", "enabled")]
    public void Schema22DoesNotAuthorizeUnqualifiedCacheModes(string key, string value)
    {
        var settings = Settings(coordinated: true);
        settings["MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA"] = "schema22";
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE"] = "enabled";
        settings[key] = value;
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() =>
            services.AddVps10HostServices(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()));
        Assert.Empty(services);
    }

    [Theory]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA", "schema22")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA", "schema21")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA", "21")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_CACHE", "enabled")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_CACHE", "ENABLED")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_CACHE", "")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES", "products,products")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES", "warehouses")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES", "Products")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES", "")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_CACHE_SEARCH", "enabled")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_CACHE_SEARCH", "")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_CACHE_TTL_SECONDS", "0")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_CACHE_TTL_SECONDS", "3601")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_CACHE_TTL_SECONDS", "+1")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_CACHE_SIZE_MIB", "0")]
    [InlineData("MYDMSVN_CATALOG_LOOKUP_CACHE_SIZE_MIB", "257")]
    public void InvalidConfigOrMissingCapabilityRefusesComposition(string key, string value)
    {
        var settings = Settings();
        settings[key] = value;
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() =>
            services.AddVps10HostServices(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()));
        Assert.Empty(services);
    }

    [Fact]
    public void CacheRejectsReadOnlyReplicaRoutingBeforeRegistration()
    {
        var settings = Settings(coordinated: true);
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE"] = "enabled";
        settings["MYDMSVN_WEB_SQL_CONNECTION_STRING"] += ";ApplicationIntent=ReadOnly";
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddVps10HostServices(
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build()));
        Assert.Empty(services);
    }

    [Fact]
    public void SnapshotReadsFiveExactKeysAndKeepsDefaults()
    {
        var settings = Settings();
        var defaults = HostOptionsRegistration.Read(HostOptionsRegistration.Snapshot(key => settings.GetValueOrDefault(key))).CatalogLookupCache;
        Assert.False(defaults.Enabled);
        Assert.Equal("products", defaults.Families);
        Assert.False(defaults.SearchEnabled);
        Assert.Equal(TimeSpan.FromSeconds(120), defaults.AbsoluteExpiration);
        Assert.Equal(16L * 1024 * 1024, defaults.SizeBytes);
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE"] = "enabled";
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES"] = " products ";
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE_SEARCH"] = "disabled";
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE_TTL_SECONDS"] = "3600";
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE_SIZE_MIB"] = "256";
        var config = HostOptionsRegistration.Snapshot(key => settings.GetValueOrDefault(key));
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE_TTL_SECONDS"] = "1";
        var snapshot = HostOptionsRegistration.Read(config).CatalogLookupCache;
        Assert.True(snapshot.Enabled);
        Assert.Equal("products", snapshot.Families);
        Assert.False(snapshot.SearchEnabled);
        Assert.Equal(TimeSpan.FromHours(1), snapshot.AbsoluteExpiration);
        Assert.Equal(256L * 1024 * 1024, snapshot.SizeBytes);
    }

    private sealed class FakeReader : ICatalogLookupGenerationReader
    {
        internal int Calls;
        internal bool Fail;
        public Task<long> ReadCurrentAsync(CatalogLookupFamily family, CancellationToken token)
        {
            Assert.Equal(CatalogLookupFamily.Products, family);
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Calls);
            if (Fail) throw new InvalidOperationException("synthetic marker probe failure");
            return Task.FromResult(1L);
        }
    }

    private sealed class Raw : IProductQueryService
    {
        internal int Lookups, Lists, Details;
        public Task<IReadOnlyList<CatalogLookupDto>> LookupAsync(CatalogLookupRequest request, CancellationToken token)
        {
            Interlocked.Increment(ref Lookups);
            return Task.FromResult<IReadOnlyList<CatalogLookupDto>>(new[] { new CatalogLookupDto(1, "P1", "Product", true) });
        }
        public Task<PagedResult<ProductDto>> ListAsync(CatalogListRequest request, CancellationToken token)
        {
            Interlocked.Increment(ref Lists);
            return Task.FromResult(new PagedResult<ProductDto>(new[] { new ProductDto(1, "P1", "Current", "EA", true) },
                request.PageNumber, request.PageSize, 1));
        }
        public Task<ProductDto?> GetByIdAsync(int id, CancellationToken token)
        {
            Interlocked.Increment(ref Details);
            return Task.FromResult<ProductDto?>(new(id, "P1", "Current", "EA", true));
        }
    }

    private static Action<IServiceCollection> Configure(FakeReader reader, Raw raw) => services =>
    {
        // Real mediator handlers + real decorator/protocol; only SQL reads and
        // the existing session/permission fixtures are substituted.
        var options = new CatalogLookupCacheOptions(true);
        services.AddSingleton(_ => new CatalogLookupMemoryCache(options, new NativeCatalogLookupCacheStorage(options)));
        services.AddSingleton(provider => new CatalogLookupQueryCache(new(options), reader,
            provider.GetRequiredService<CatalogLookupMemoryCache>()));
        services.AddScoped<IProductQueryService>(provider =>
            new CachedProductQueryService(raw, provider.GetRequiredService<CatalogLookupQueryCache>()));
    };

    [Fact]
    public async Task WarmLookupStillRequiresCurrentSessionAndFamilyPermission()
    {
        var reader = new FakeReader();
        var raw = new Raw();
        await using var fixture = await LiveFixture.StartAsync(configureCatalogCache: Configure(reader, raw));
        using var first = await fixture.SendAsync("GET", Lookup, null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(2, reader.Calls);
        Assert.Equal(1, raw.Lookups);
        using var unauth = await fixture.SendAsync("GET", Lookup, null, authenticated: false);
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
        using var expired = await fixture.SendAsync("GET", Lookup, null, bearerOverride: fixture.ExpiredTestToken());
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        fixture.DenyTestPermissions();
        using var denied = await fixture.SendAsync("GET", Lookup, null);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        fixture.RevokeTestSession();
        using var revoked = await fixture.SendAsync("GET", Lookup, null);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        Assert.Equal(2, reader.Calls);
        Assert.Equal(1, raw.Lookups);
        Assert.True(fixture.SessionValidationCalls >= 3);
        Assert.True(fixture.PermissionChecks.Count >= 2);
    }

    [Fact]
    public async Task WarmLookupPreservesWireValidationPrecedence()
    {
        var reader = new FakeReader();
        var raw = new Raw();
        await using var fixture = await LiveFixture.StartAsync(configureCatalogCache: Configure(reader, raw));
        using var first = await fixture.SendAsync("GET", Lookup, null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var malformed = await fixture.SendAsync("GET", "/api/v1/catalog/products/lookup?limit=0", null);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        using var body = await fixture.SendAsync("GET", Lookup, "{}");
        Assert.Equal(HttpStatusCode.BadRequest, body.StatusCode);
        using var unauth = await fixture.SendAsync("GET", "/api/v1/catalog/products/lookup?limit=0", "{}", authenticated: false);
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
        Assert.Equal(2, reader.Calls);
        Assert.Equal(1, raw.Lookups);
    }

    [Fact]
    public async Task EachLookupGetsFreshEnvelopeAndCorrelation()
    {
        var reader = new FakeReader();
        var raw = new Raw();
        await using var fixture = await LiveFixture.StartAsync(configureCatalogCache: Configure(reader, raw));
        using var first = await fixture.SendAsync("GET", Lookup, null, correlationId: "cache02a2_first");
        using var second = await fixture.SendAsync("GET", Lookup, null, correlationId: "cache02a2_second");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(new[] { "cache02a2_first" }, first.Headers.GetValues("X-Correlation-ID"));
        Assert.Equal(new[] { "cache02a2_second" }, second.Headers.GetValues("X-Correlation-ID"));
        using var one = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        using var two = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.Equal(one.RootElement.GetProperty("data").GetRawText(), two.RootElement.GetProperty("data").GetRawText());
        Assert.Equal(3, reader.Calls);
        Assert.Equal(1, raw.Lookups);
        Assert.Equal(2, fixture.PermissionChecks.Count);
        Assert.Equal(2, fixture.SessionValidationCalls);
    }

    [Fact]
    public async Task FailedWarmProbePreservesHttpErrorMapping()
    {
        var reader = new FakeReader();
        var raw = new Raw();
        await using var fixture = await LiveFixture.StartAsync(configureCatalogCache: Configure(reader, raw));
        using var first = await fixture.SendAsync("GET", Lookup, null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        reader.Fail = true;
        using var failed = await fixture.SendAsync("GET", Lookup, null);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        var body = await failed.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        Assert.Equal("InternalError", json.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain("synthetic marker probe failure", body, StringComparison.Ordinal);
        Assert.Equal(3, reader.Calls);
        Assert.Equal(1, raw.Lookups);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CacheOffProductLookupPreservesBothDesktopModes(bool desktopApiEnabled)
    {
        var raw = new Raw();
        await using var fixture = await LiveFixture.StartAsync(desktopApiEnabled: desktopApiEnabled,
            configureCatalogCache: services => services.AddScoped<IProductQueryService>(_ => raw));
        using var first = await fixture.SendAsync("GET", Lookup, null);
        using var second = await fixture.SendAsync("GET", Lookup, null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(2, raw.Lookups);
    }

    [Fact]
    public async Task ListDetailAndRecoveryNeverUseLookupCache()
    {
        var reader = new FakeReader();
        var raw = new Raw();
        await using var fixture = await LiveFixture.StartAsync(web45Enabled: true, configureCatalogCache: Configure(reader, raw));
        using var warm = await fixture.SendAsync("GET", Lookup, null);
        Assert.Equal(HttpStatusCode.OK, warm.StatusCode);
        using var list = await fixture.SendAsync("GET", "/api/v1/catalog/products?pageNumber=1&pageSize=25", null);
        using var detail = await fixture.SendAsync("GET", "/api/v1/catalog/products/1", null);
        using var status = await fixture.SendOperationAsync("/api/v1/operations/aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee", true, true);
        using var resolution = await fixture.SendOperationAsync("/api/v2/operations/aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee/resolution", true, true);
        Assert.Equal(HttpStatusCode.OK, resolution.StatusCode);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        Assert.Equal(1, raw.Lists);
        Assert.Equal(1, raw.Details);
        Assert.Equal(1, raw.Lookups);
        Assert.Equal(2, reader.Calls);
    }
}
