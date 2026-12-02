using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyDmsVn.Server.Application.Catalog;

namespace MyDmsVn.Server.Infrastructure.Catalog.Caching;

public static class CatalogLookupCacheRegistration
{
    // Called only after native Host schema/capability configuration validation
    // and raw persistence registration; startup SQL checks still precede serving.
    public static IServiceCollection AddCatalogLookupMemoryCache(this IServiceCollection services,
        CatalogLookupCacheOptions options, string connectionString)
    {
        if (!options.Enabled) return services;
        services.AddSingleton(options);
        services.AddSingleton(_ => new CatalogLookupCacheEligibility(options));
        services.AddSingleton<CatalogLookupMemoryCache>();
        services.AddSingleton<ICatalogLookupGenerationReader>(_ => new SqlCatalogLookupGenerationReader(connectionString));
        services.AddSingleton(provider => new CatalogLookupQueryCache(
            provider.GetRequiredService<CatalogLookupCacheEligibility>(),
            provider.GetRequiredService<ICatalogLookupGenerationReader>(),
            provider.GetRequiredService<CatalogLookupMemoryCache>()));
        services.AddScoped<SqlProductQueryService>();
        services.Replace(ServiceDescriptor.Scoped<IProductQueryService>(provider =>
            new CachedProductQueryService(provider.GetRequiredService<SqlProductQueryService>(),
                provider.GetRequiredService<CatalogLookupQueryCache>())));
        return services;
    }
}
