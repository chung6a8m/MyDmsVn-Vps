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

public sealed class VpsCustomerLookupCacheTests
{
    private const string Lookup = "/api/v1/catalog/customers/lookup?limit=25";

    [Theory]
    [InlineData("customers", false, false, true, false)]
    [InlineData("customers,products", true, false, true, true)]
    [InlineData("warehouses,customers", false, true, true, false)]
    [InlineData(" customers , warehouses , products ", true, true, true, true)]
    [InlineData("products", true, false, false, false)]
    [InlineData("warehouses", false, true, false, false)]
    [InlineData("products,warehouses", true, true, false, false)]
    public void Exact22WrapsOnlySelectedFamilies(string families, bool product, bool warehouse, bool customer, bool permission)
    {
        var settings = VpsCatalogLookupCacheTests.Settings(coordinated: true);
        settings["MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA"] = "schema22";
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE"] = "enabled";
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES"] = families;
        settings["MYDMSVN_PERMISSION_CACHE"] = permission ? "enabled" : "disabled";
        var services = new ServiceCollection();
        services.AddVps10HostServices(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var p = first.ServiceProvider;
        Assert.Equal(product, p.GetRequiredService<IProductQueryService>() is CachedProductQueryService);
        Assert.Equal(warehouse, p.GetRequiredService<IWarehouseQueryService>() is CachedWarehouseQueryService);
        Assert.Equal(customer, p.GetRequiredService<ICustomerQueryService>() is CachedCustomerQueryService);
        Assert.IsType<SqlEmployeeQueryService>(p.GetRequiredService<IEmployeeQueryService>());
        Assert.Same(p.GetRequiredService<CatalogLookupMemoryCache>(), second.ServiceProvider.GetRequiredService<CatalogLookupMemoryCache>());
        Assert.NotSame(p.GetRequiredService<ICustomerQueryService>(), second.ServiceProvider.GetRequiredService<ICustomerQueryService>());
        Assert.Equal(permission, provider.GetRequiredService<HostDeploymentOptions>().PermissionCache.Enabled);
    }

    [Theory]
    [InlineData("customers", "enabled", "enabled")]
    [InlineData("customers", "schema21", "enabled")]
    [InlineData("customers", "schema21", "disabled")]
    [InlineData("customers", "disabled", "enabled")]
    [InlineData("customers,customers", "schema22", "enabled")]
    [InlineData("products,,customers", "schema22", "enabled")]
    [InlineData("Customers", "schema22", "disabled")]
    [InlineData("customers,employees", "schema22", "enabled")]
    [InlineData("customers,", "schema22", "disabled")]
    public void RejectsUnqualifiedSchemaOrFamilySelection(string families, string schema, string mode)
    {
        var settings = VpsCatalogLookupCacheTests.Settings(coordinated: true);
        settings["MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA"] = schema;
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE"] = mode;
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES"] = families;
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddVps10HostServices(
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build()));
        Assert.Empty(services);
    }

    [Fact]
    public void SelectedCustomerRemainsRawWhenDisabled()
    {
        var settings = VpsCatalogLookupCacheTests.Settings(coordinated: true);
        settings["MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA"] = "schema22";
        settings["MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES"] = "customers";
        var services = new ServiceCollection();
        services.AddVps10HostServices(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        Assert.IsType<SqlCustomerQueryService>(scope.ServiceProvider.GetRequiredService<ICustomerQueryService>());
        Assert.IsType<SqlProductQueryService>(scope.ServiceProvider.GetRequiredService<IProductQueryService>());
        Assert.Null(provider.GetService<CatalogLookupMemoryCache>());
    }

    private sealed class FakeReader : ICatalogLookupGenerationReader
    {
        internal int Calls;
        internal bool Fail;
        public Task<long> ReadCurrentAsync(CatalogLookupFamily family, CancellationToken token)
        {
            Assert.Equal(CatalogLookupFamily.Customers, family);
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Calls);
            if (Fail) throw new InvalidOperationException("synthetic marker probe failure");
            return Task.FromResult(1L);
        }
    }

    private sealed class Raw : ICustomerQueryService
    {
        internal int Lookups, Lists, Details;
        public Task<IReadOnlyList<CatalogLookupDto>> LookupAsync(CatalogLookupRequest request, CancellationToken token)
        {
            Interlocked.Increment(ref Lookups);
            return Task.FromResult<IReadOnlyList<CatalogLookupDto>>(new[] { new CatalogLookupDto(1, "C1", "Customer", true) });
        }
        public Task<PagedResult<CustomerDto>> ListAsync(CatalogListRequest request, CancellationToken token)
        {
            Interlocked.Increment(ref Lists);
            return Task.FromResult(new PagedResult<CustomerDto>(new[] { new CustomerDto(1, "C1", "Current", null, null, null, true) },
                request.PageNumber, request.PageSize, 1));
        }
        public Task<CustomerDto?> GetByIdAsync(int id, CancellationToken token)
        {
            Interlocked.Increment(ref Details);
            return Task.FromResult<CustomerDto?>(new(id, "C1", "Current", null, null, null, true));
        }
    }

    private static Action<IServiceCollection> Configure(FakeReader reader, Raw raw) => services =>
    {
        // Real mediator handlers + real decorator/protocol; only SQL reads and
        // the existing session/permission fixtures are substituted.
        var options = new CatalogLookupCacheOptions(true, families: "customers");
        services.AddSingleton(_ => new CatalogLookupMemoryCache(options, new NativeCatalogLookupCacheStorage(options)));
        services.AddSingleton(provider => new CatalogLookupQueryCache(new(options), reader,
            provider.GetRequiredService<CatalogLookupMemoryCache>()));
        services.AddScoped<ICustomerQueryService>(provider =>
            new CachedCustomerQueryService(raw, provider.GetRequiredService<CatalogLookupQueryCache>()));
    };

    [Fact]
    public async Task WarmLookupStillRequiresCurrentSessionAndFamilyPermission()
    {
        var reader = new FakeReader();
        var raw = new Raw();
        await using var fixture = await LiveFixture.StartAsync(useNativeCustomerReads: true, configureCatalogCache: Configure(reader, raw));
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
        Assert.All(fixture.PermissionChecks, key => Assert.Equal(CatalogPermissionKeys.CustomersRead, key));
    }

    [Fact]
    public async Task WarmLookupPreservesWireValidationPrecedence()
    {
        var reader = new FakeReader();
        var raw = new Raw();
        await using var fixture = await LiveFixture.StartAsync(useNativeCustomerReads: true, configureCatalogCache: Configure(reader, raw));
        using var first = await fixture.SendAsync("GET", Lookup, null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var malformed = await fixture.SendAsync("GET", "/api/v1/catalog/customers/lookup?limit=0", null);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        using var body = await fixture.SendAsync("GET", Lookup, "{}");
        Assert.Equal(HttpStatusCode.BadRequest, body.StatusCode);
        using var unauth = await fixture.SendAsync("GET", "/api/v1/catalog/customers/lookup?limit=0", "{}", authenticated: false);
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
        Assert.Equal(2, reader.Calls);
        Assert.Equal(1, raw.Lookups);
    }

    [Fact]
    public async Task EachLookupGetsFreshEnvelopeAndCorrelation()
    {
        var reader = new FakeReader();
        var raw = new Raw();
        await using var fixture = await LiveFixture.StartAsync(useNativeCustomerReads: true, configureCatalogCache: Configure(reader, raw));
        using var first = await fixture.SendAsync("GET", Lookup, null, correlationId: "cache02c3_first");
        using var second = await fixture.SendAsync("GET", Lookup, null, correlationId: "cache02c3_second");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(new[] { "cache02c3_first" }, first.Headers.GetValues("X-Correlation-ID"));
        Assert.Equal(new[] { "cache02c3_second" }, second.Headers.GetValues("X-Correlation-ID"));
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
        await using var fixture = await LiveFixture.StartAsync(useNativeCustomerReads: true, configureCatalogCache: Configure(reader, raw));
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
    public async Task CacheOffCustomerLookupPreservesBothDesktopModes(bool desktopApiEnabled)
    {
        var raw = new Raw();
        await using var fixture = await LiveFixture.StartAsync(useNativeCustomerReads: true, desktopApiEnabled: desktopApiEnabled,
            configureCatalogCache: services => services.AddScoped<ICustomerQueryService>(_ => raw));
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
        await using var fixture = await LiveFixture.StartAsync(useNativeCustomerReads: true, web45Enabled: true, configureCatalogCache: Configure(reader, raw));
        using var warm = await fixture.SendAsync("GET", Lookup, null);
        Assert.Equal(HttpStatusCode.OK, warm.StatusCode);
        using var list = await fixture.SendAsync("GET", "/api/v1/catalog/customers?pageNumber=1&pageSize=25", null);
        using var detail = await fixture.SendAsync("GET", "/api/v1/catalog/customers/1", null);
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
    public async Task NonemptySearchBypassesWarmCacheAndNeverProbes()
    {
        var reader = new FakeReader();
        var raw = new Raw();
        await using var fixture = await LiveFixture.StartAsync(useNativeCustomerReads: true, configureCatalogCache: Configure(reader, raw));
        using var warm = await fixture.SendAsync("GET", Lookup, null);
        Assert.Equal(HttpStatusCode.OK, warm.StatusCode);
        for (var i = 0; i < 3; i++)
        {
            using var searched = await fixture.SendAsync("GET", Lookup + "&search=C1", null);
            Assert.Equal(HttpStatusCode.OK, searched.StatusCode);
        }
        Assert.Equal(2, reader.Calls);
        Assert.Equal(4, raw.Lookups);
        using var again = await fixture.SendAsync("GET", Lookup, null);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(3, reader.Calls);
        Assert.Equal(4, raw.Lookups);
    }

    [Fact]
    public void AllThreeFamiliesCompeteForOneBoundedNativeStorageBudget()
    {
        var options = new CatalogLookupCacheOptions(true, sizeMiB: 1, families: "products,warehouses,customers");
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
        var customer = memory.CreateKey(CatalogLookupFamily.Customers, 1, null, 80);
        Assert.NotEqual(product, customer);
        Assert.NotEqual(warehouse, customer);
        Assert.Equal("published", memory.Publish(customer, snapshot));
        Assert.True(memory.TryGet(customer, out _));
        var keys = new List<CatalogLookupMemoryCache.Key> { product, warehouse, customer };
        var capacityRefused = false;
        for (var i = 2; i <= 100; i++)
        {
            var family = (i % 3) switch { 0 => CatalogLookupFamily.Products, 1 => CatalogLookupFamily.Warehouses, _ => CatalogLookupFamily.Customers };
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
