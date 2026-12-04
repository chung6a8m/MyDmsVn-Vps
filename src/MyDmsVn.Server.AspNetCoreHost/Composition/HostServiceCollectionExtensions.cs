using System;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyDmsVn.Server.Application;
using MyDmsVn.Server.Application.Catalog;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Infrastructure;
using MyDmsVn.Server.Infrastructure.Catalog.Caching;
using MyDmsVn.Server.Infrastructure.Operations;
using MyDmsVn.Server.HttpHost.Security.Caching;
using MyDmsVn.Server.HttpHost.Features.Operations;

namespace MyDmsVn.Server.HttpHost;

internal static class HostServiceCollectionExtensions
{
    internal static IServiceCollection AddVps10HostServices(
        this IServiceCollection services, IConfiguration configuration)
    {
        var deployment = HostOptionsRegistration.Read(configuration);
        var options = deployment.Web;
        // Schema capability selection is independent of the cache flag.
        // The old exact schema modes remain supported; no automatic migration.
        var generationSetting = configuration["MYDMSVN_PERMISSION_GENERATION_SCHEMA"];
        if (generationSetting != null && generationSetting != "enabled" && generationSetting != "disabled")
            throw new InvalidOperationException("Invalid permission generation schema setting.");
        var requirePermissionGeneration = generationSetting == "enabled";
        var catalogGenerationSetting = configuration["MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA"];
        if (catalogGenerationSetting is not (null or "enabled" or "disabled" or "schema21" or "schema22" or "schema23"))
            throw new InvalidOperationException("Invalid Catalog lookup generation schema setting.");
        // The existing enabled token still selects exact schema20. Explicit
        // schema21/22/23 select exact later lineages. Cache enablement remains independent.
        var requireSecurityConflict = catalogGenerationSetting == "schema23";
        var requireCustomerGeneration = catalogGenerationSetting == "schema22" || requireSecurityConflict;
        var requireWarehouseGeneration = catalogGenerationSetting == "schema21" || requireCustomerGeneration;
        var requireCatalogLookupGeneration = catalogGenerationSetting == "enabled" || requireWarehouseGeneration;
        if (requireCatalogLookupGeneration && !requirePermissionGeneration)
            throw new InvalidOperationException("Catalog lookup generation requires the coordinated schema19 lineage.");
        if (deployment.CatalogLookupCache.Includes(CatalogLookupFamily.Warehouses) && !requireWarehouseGeneration)
            throw new InvalidOperationException("Warehouse lookup cache selection requires exact schema21, schema22 or schema23.");
        if (deployment.CatalogLookupCache.Includes(CatalogLookupFamily.Customers) && !requireCustomerGeneration)
            throw new InvalidOperationException("Customer lookup cache selection requires exact schema22 or schema23.");
        if (deployment.CatalogLookupCache.Enabled)
        {
            if (!requireCatalogLookupGeneration)
                throw new InvalidOperationException("Catalog lookup cache requires the exact schema20, schema21, schema22 or schema23 generation capability.");
            // The probe and raw query must target the same primary. Do not
            // permit read-only routing to a potentially lagging replica.
            try
            {
                if (new SqlConnectionStringBuilder(deployment.ConnectionString).ApplicationIntent != ApplicationIntent.ReadWrite)
                    throw new InvalidOperationException("Catalog lookup cache requires a read-write SQL connection.");
            }
            catch (ArgumentException)
            {
                throw new InvalidOperationException("Invalid Catalog lookup cache SQL configuration.");
            }
        }
        if (deployment.PermissionCache.Enabled && !requirePermissionGeneration)
            throw new InvalidOperationException("Permission cache requires the exact permission generation schema capability.");
        if (requirePermissionGeneration && (!options.Web5Enabled || !options.DesktopApiEnabled ||
            configuration["MYDMSVN_MASTER_WRITE_REQUIRED"] != "enabled" ||
            configuration["MYDMSVN_CATALOG_ROWVERSION"] != "enabled"))
            throw new InvalidOperationException("Permission generation schema requires the coordinated Catalog rowversion and Master Write deployment.");

        services.AddServerApplication(deployment.SuperuserUsername).AddHttpRequestIdentity();
        services.AddProductionGeneratedMediator();
        services.AddSingleton(deployment);
        services.AddSingleton(options);
        services.AddSingleton(deployment.Sessions);
        var proofKey = MasterWriteProofKey.Load(configuration);
        var requireMasterWrite = configuration["MYDMSVN_MASTER_WRITE_REQUIRED"] == "enabled";
        if (requireMasterWrite && (proofKey == null || !options.Web5Enabled || !options.DesktopApiEnabled))
            throw new InvalidOperationException("The coordinated Master Write deployment requires WEB5, Desktop API and a Host proof key.");
        if (proofKey != null) services.AddSingleton(proofKey);
        services.AddSingleton<AuthAttemptLimiter>();
        services.TryAddSingleton<Serilog.ILogger>(_ => new Serilog.LoggerConfiguration()
            .WriteTo.Sink(new NativeOperationDiagnostics.JournalSink()).CreateLogger());
        services.AddScoped<CoreApiAdmissionMiddleware>();
        services.AddSingleton<ISecurityAuditReadiness, CoreSecurityAuditReadiness>();

        if (deployment.Proxy != null)
            services.Configure<ForwardedHeadersOptions>(LoopbackProxyBoundary.ConfigureForwardedHeaders);

        // The protected audit sink is resolved explicitly by HostStartupChecks
        // after the SQL gates, rather than deferred to the first HTTP request.
        if (options.SecurityAuditPath != null)
        {
            services.Replace(ServiceDescriptor.Singleton<ISecurityAuditSink>(_ =>
            {
                if (OperatingSystem.IsLinux())
                    return new PortableProtectedSecurityAuditSink(options);
                if (OperatingSystem.IsWindows())
                    return new WindowsProtectedSecurityAuditSink(options);
                throw new InvalidOperationException("Protected audit requires a supported operating system.");
            }));
        }
        else
        {
            if (options.Web6ResendEligibilityEnabled)
                throw new InvalidOperationException("WEB6 requires protected audit storage.");
            services.Replace(ServiceDescriptor.Singleton<ISecurityAuditSink, TraceSecurityAuditSink>());
        }

        var catalogVersionSetting = configuration["MYDMSVN_CATALOG_ROWVERSION"];
        if (catalogVersionSetting != null && catalogVersionSetting != "enabled" && catalogVersionSetting != "disabled")
            throw new InvalidOperationException("Invalid Catalog rowversion setting.");
        var catalogVersion = catalogVersionSetting == "enabled";
        if (catalogVersion && !requireMasterWrite)
            throw new InvalidOperationException("Catalog rowversion requires coordinated Master Write.");
        services.AddSqlPersistence(deployment.ConnectionString, catalogVersion);
        services.AddNativePermissionCache(deployment.PermissionCache, deployment.ConnectionString);
        services.AddCatalogLookupMemoryCache(deployment.CatalogLookupCache, deployment.ConnectionString,
            static settings => new NativeCatalogLookupCacheStorage(settings));
        services.AddSingleton<ISchemaCompatibilityChecker>(_ =>
            options.Web5Enabled
                ? new SqlWeb5SchemaCompatibilityChecker(deployment.ConnectionString, acceptMasterWrites: options.DesktopApiEnabled,
                    requireTerminalWrites: requireMasterWrite, requireCatalogRowVersion: catalogVersion, requireCatalogConflict: catalogVersion,
                    requirePermissionGeneration: requirePermissionGeneration, requireCatalogLookupGeneration: requireCatalogLookupGeneration,
                    requireWarehouseGeneration: requireWarehouseGeneration, requireCustomerGeneration: requireCustomerGeneration, requireSecurityConflict: requireSecurityConflict)
                : options.Web4Enabled
                    ? new SqlWebSchemaCompatibilityChecker(deployment.ConnectionString)
                    : new SqlWebSchema11CompatibilityChecker(deployment.ConnectionString));
        services.AddSingleton<IRuntimeSqlPrincipalValidator>(new SqlWebRuntimePrincipalValidator(
            requireJournal: options.Web4Enabled,
            requireResolution: options.Web5Enabled,
            requireDesktopApi: options.DesktopApiEnabled,
            requirePermissionGeneration: requirePermissionGeneration, requireCatalogLookupGeneration: requireCatalogLookupGeneration,
            requireSecurityConflict: requireSecurityConflict));
        services.AddSingleton<ISuperuserBindingValidator, SqlSuperuserBindingValidator>();
        services.AddVps10NativeApi();
        return services;
    }
}
