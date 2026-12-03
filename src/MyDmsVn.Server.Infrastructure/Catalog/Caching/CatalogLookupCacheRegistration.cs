using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyDmsVn.Server.Application.Catalog;

namespace MyDmsVn.Server.Infrastructure.Catalog.Caching;

internal static class CatalogLookupCacheRegistration
{
    // Called only after native Host schema/capability configuration validation
    // and raw persistence registration; startup SQL checks still precede serving.
    internal static IServiceCollection AddCatalogLookupMemoryCache(this IServiceCollection services,
        CatalogLookupCacheOptions options, string connectionString,
        System.Func<CatalogLookupCacheOptions, ICatalogLookupCacheStorage> storageFactory)
    {
        if (!options.Enabled) return services;
        services.AddSingleton(options);
        services.AddSingleton(_ => new CatalogLookupCacheEligibility(options));
        services.AddSingleton(_ => new CatalogLookupMemoryCache(options, storageFactory(options)));
        services.AddSingleton<ICatalogLookupGenerationReader>(_ => new SqlCatalogLookupGenerationReader(connectionString));
        services.AddSingleton(provider => new CatalogLookupQueryCache(
            provider.GetRequiredService<CatalogLookupCacheEligibility>(),
            provider.GetRequiredService<ICatalogLookupGenerationReader>(),
            provider.GetRequiredService<CatalogLookupMemoryCache>()));
        if (options.Includes(CatalogLookupFamily.Products))
        {
            services.AddScoped<SqlProductQueryService>();
            services.Replace(ServiceDescriptor.Scoped<IProductQueryService>(provider =>
                new CachedProductQueryService(provider.GetRequiredService<SqlProductQueryService>(),
                    provider.GetRequiredService<CatalogLookupQueryCache>())));
        }
        if (options.Includes(CatalogLookupFamily.Warehouses))
        {
            services.AddScoped<SqlWarehouseQueryService>();
            services.Replace(ServiceDescriptor.Scoped<IWarehouseQueryService>(provider =>
                new CachedWarehouseQueryService(provider.GetRequiredService<SqlWarehouseQueryService>(),
                    provider.GetRequiredService<CatalogLookupQueryCache>())));
        }
        if (options.Includes(CatalogLookupFamily.Customers))
        {
            services.AddScoped<SqlCustomerQueryService>();
            services.Replace(ServiceDescriptor.Scoped<ICustomerQueryService>(provider =>
                new CachedCustomerQueryService(provider.GetRequiredService<SqlCustomerQueryService>(),
                    provider.GetRequiredService<CatalogLookupQueryCache>())));
        }
        return services;
    }
}
