using System;
using System.Collections.Generic;
using System.Net;
using System.Linq;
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

public sealed class VpsWarehouseLookupCacheTests
{
    private const string Lookup = "/api/v1/catalog/warehouses/lookup?limit=25";

    [Theory]
    [InlineData("products", true, false, false)]
    [InlineData("warehouses", false, true, false)]
    [InlineData("warehouses", false, true, true)]
    [InlineData(" warehouses , products ", true, true, false)]
    [InlineData("products,warehouses", true, true, true)]
    public void NativeCompositionSelectsOnlyConfiguredFamilies(string families, bool product, bool warehouse, bool permissionCache)
    {
        var settings = VpsCatalogLookupCacheTests.Settings(coordinated: true);
        settings["MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA"] = "schema21";
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE"] = "enabled";
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES"] = families;
        settings["MYDMSVN_PERMISSION_CACHE"] = permissionCache ? "enabled" : "disabled";
        var services = new ServiceCollection();
        services.AddVps10HostServices(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var p = first.ServiceProvider;
        Assert.Equal(product, p.GetRequiredService<IProductQueryService>() is CachedProductQueryService);
        Assert.Equal(warehouse, p.GetRequiredService<IWarehouseQueryService>() is CachedWarehouseQueryService);
        Assert.IsType<SqlCustomerQueryService>(p.GetRequiredService<ICustomerQueryService>());
        Assert.IsType<SqlEmployeeQueryService>(p.GetRequiredService<IEmployeeQueryService>());
        Assert.Same(p.GetRequiredService<CatalogLookupMemoryCache>(), second.ServiceProvider.GetRequiredService<CatalogLookupMemoryCache>());
        Assert.NotSame(p.GetRequiredService<IWarehouseQueryService>(), second.ServiceProvider.GetRequiredService<IWarehouseQueryService>());
        Assert.Equal(permissionCache, provider.GetRequiredService<HostDeploymentOptions>().PermissionCache.Enabled);
    }

    [Theory]
    [InlineData("warehouses", "enabled", "enabled")]
    [InlineData("warehouses", "enabled", "disabled")]
    [InlineData("products,warehouses", "enabled", "enabled")]
    [InlineData("warehouses,warehouses", "schema21", "enabled")]
    [InlineData("products,,warehouses", "schema21", "enabled")]
    [InlineData("Warehouses", "schema21", "disabled")]
    [InlineData("customers", "schema21", "enabled")]
    [InlineData("employees", "schema21", "enabled")]
    [InlineData("warehouses,", "schema21", "disabled")]
    public void RejectsUnqualifiedSchemaOrFamilySelection(string families, string schema, string mode)
    {
        var settings = VpsCatalogLookupCacheTests.Settings(coordinated: true);
        settings["MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA"] = schema;
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE"] = mode;
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES"] = families;
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddVps10HostServices(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()));
        Assert.Empty(services);
    }

    [Fact]
    public void SelectedWarehouseRemainsRawWhenDisabled()
    {
        var settings = VpsCatalogLookupCacheTests.Settings(coordinated: true);
        settings["MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA"] = "schema21";
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES"] = "warehouses";
        var services = new ServiceCollection();
        services.AddVps10HostServices(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        Assert.IsType<SqlWarehouseQueryService>(scope.ServiceProvider.GetRequiredService<IWarehouseQueryService>());
        Assert.IsType<SqlProductQueryService>(scope.ServiceProvider.GetRequiredService<IProductQueryService>());
        Assert.Null(provider.GetService<CatalogLookupMemoryCache>());
    }

    private sealed class FakeReader : ICatalogLookupGenerationReader
    {
        internal int Calls;
        internal bool Fail;
        public Task<long> ReadCurrentAsync(CatalogLookupFamily family, CancellationToken token)
        {
            Assert.Equal(CatalogLookupFamily.Warehouses, family);
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Calls);
            if (Fail) throw new InvalidOperationException("synthetic marker probe failure");
            return Task.FromResult(1L);
        }
    }

    private sealed class Raw : IWarehouseQueryService
    {
        internal int Lookups, Lists, Details;
        public Task<IReadOnlyList<CatalogLookupDto>> LookupAsync(CatalogLookupRequest request, CancellationToken token)
        {
            Interlocked.Increment(ref Lookups);
            return Task.FromResult<IReadOnlyList<CatalogLookupDto>>(new[] { new CatalogLookupDto(1, "W1", "Warehouse", true) });
        }
        public Task<PagedResult<WarehouseDto>> ListAsync(CatalogListRequest request, CancellationToken token)
        {
            Interlocked.Increment(ref Lists);
            return Task.FromResult(new PagedResult<WarehouseDto>(new[] { new WarehouseDto(1, "W1", "Current", null, true) },
                request.PageNumber, request.PageSize, 1));
        }
        public Task<WarehouseDto?> GetByIdAsync(int id, CancellationToken token)
        {
            Interlocked.Increment(ref Details);
            return Task.FromResult<WarehouseDto?>(new(id, "W1", "Current", null, true));
        }
    }

    private static Action<IServiceCollection> Configure(FakeReader reader, Raw raw) => services =>
    {
        // Real mediator handlers + real decorator/protocol; only SQL reads and
        // the existing session/permission fixtures are substituted.
        var options = new CatalogLookupCacheOptions(true, families: "warehouses");
        services.AddSingleton(_ => new CatalogLookupMemoryCache(options, new NativeCatalogLookupCacheStorage(options)));
        services.AddSingleton(provider => new CatalogLookupQueryCache(new(options), reader,
            provider.GetRequiredService<CatalogLookupMemoryCache>()));
        services.AddScoped<IWarehouseQueryService>(provider =>
            new CachedWarehouseQueryService(raw, provider.GetRequiredService<CatalogLookupQueryCache>()));
    };

    [Fact]
    public async Task WarmLookupStillRequiresCurrentSessionAndFamilyPermission()
    {
        var reader = new FakeReader();
        var raw = new Raw();
        await using var fixture = await LiveFixture.StartAsync(useNativeWarehouseReads: true, configureCatalogCache: Configure(reader, raw));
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
        Assert.All(fixture.PermissionChecks, key => Assert.Equal(CatalogPermissionKeys.WarehousesRead, key));
    }

    [Fact]
    public async Task WarmLookupPreservesWireValidationPrecedence()
    {
        var reader = new FakeReader();
        var raw = new Raw();
        await using var fixture = await LiveFixture.StartAsync(useNativeWarehouseReads: true, configureCatalogCache: Configure(reader, raw));
        using var first = await fixture.SendAsync("GET", Lookup, null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var malformed = await fixture.SendAsync("GET", "/api/v1/catalog/warehouses/lookup?limit=0", null);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        using var body = await fixture.SendAsync("GET", Lookup, "{}");
        Assert.Equal(HttpStatusCode.BadRequest, body.StatusCode);
        using var unauth = await fixture.SendAsync("GET", "/api/v1/catalog/warehouses/lookup?limit=0", "{}", authenticated: false);
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
        Assert.Equal(2, reader.Calls);
        Assert.Equal(1, raw.Lookups);
    }

    [Fact]
    public async Task EachLookupGetsFreshEnvelopeAndCorrelation()
    {
        var reader = new FakeReader();
        var raw = new Raw();
        await using var fixture = await LiveFixture.StartAsync(useNativeWarehouseReads: true, configureCatalogCache: Configure(reader, raw));
        using var first = await fixture.SendAsync("GET", Lookup, null, correlationId: "cache02b3_first");
        using var second = await fixture.SendAsync("GET", Lookup, null, correlationId: "cache02b3_second");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(new[] { "cache02b3_first" }, first.Headers.GetValues("X-Correlation-ID"));
        Assert.Equal(new[] { "cache02b3_second" }, second.Headers.GetValues("X-Correlation-ID"));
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
        await using var fixture = await LiveFixture.StartAsync(useNativeWarehouseReads: true, configureCatalogCache: Configure(reader, raw));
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
    public async Task CacheOffWarehouseLookupPreservesBothDesktopModes(bool desktopApiEnabled)
    {
        var raw = new Raw();
        await using var fixture = await LiveFixture.StartAsync(useNativeWarehouseReads: true, desktopApiEnabled: desktopApiEnabled,
            configureCatalogCache: services => services.AddScoped<IWarehouseQueryService>(_ => raw));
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
        await using var fixture = await LiveFixture.StartAsync(useNativeWarehouseReads: true, web45Enabled: true, configureCatalogCache: Configure(reader, raw));
        using var warm = await fixture.SendAsync("GET", Lookup, null);
        Assert.Equal(HttpStatusCode.OK, warm.StatusCode);
        using var list = await fixture.SendAsync("GET", "/api/v1/catalog/warehouses?pageNumber=1&pageSize=25", null);
        using var detail = await fixture.SendAsync("GET", "/api/v1/catalog/warehouses/1", null);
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

    [Fact]
    public void BothFamiliesCompeteForOneBoundedNativeStorageBudget()
    {
        var options = new CatalogLookupCacheOptions(true, sizeMiB: 1, families: "products,warehouses");
        using var memory = new CatalogLookupMemoryCache(options, new NativeCatalogLookupCacheStorage(options));
        var rows = Enumerable.Range(1, 80).Select(i =>
            new CatalogLookupDto(i, new string('C', 32), new string('N', 256), true)).ToArray();
        var snapshot = new CatalogLookupSnapshot(rows);
        var product = memory.CreateKey(CatalogLookupFamily.Products, 1, null, 80);
        var warehouse = memory.CreateKey(CatalogLookupFamily.Warehouses, 1, null, 80);
        Assert.NotEqual(product, warehouse);
        Assert.Equal("published", memory.Publish(product, snapshot));
        Assert.Equal("published", memory.Publish(warehouse, snapshot));
        Assert.True(memory.TryGet(product, out _));
        Assert.True(memory.TryGet(warehouse, out _));
        var keys = new List<CatalogLookupMemoryCache.Key> { product, warehouse };
        var capacityRefused = false;
        for (var i = 2; i <= 100; i++)
        {
            var family = i % 2 == 0 ? CatalogLookupFamily.Products : CatalogLookupFamily.Warehouses;
            var key = memory.CreateKey(family, i, null, 80);
            keys.Add(key);
            Assert.InRange(CatalogLookupMemoryCache.AccountedSize(key, snapshot), 1, CatalogLookupMemoryCache.MaxEntryBytes);
            var outcome = memory.Publish(key, snapshot);
            if (outcome == "capacity") { capacityRefused = true; break; }
            Assert.Equal("published", outcome);
        }
        Assert.True(capacityRefused);
        long residentBytes = 0;
        foreach (var key in keys)
            if (memory.TryGet(key, out var resident))
                residentBytes += CatalogLookupMemoryCache.AccountedSize(key, resident);
        Assert.InRange(residentBytes, 0, options.SizeBytes);
    }
}
