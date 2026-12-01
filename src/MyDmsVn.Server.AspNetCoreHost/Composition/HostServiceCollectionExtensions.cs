using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyDmsVn.Server.Application;
using MyDmsVn.Server.Application.Catalog;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Infrastructure;
using MyDmsVn.Server.Infrastructure.Operations;
using MyDmsVn.Server.HttpHost.Features.Operations;

namespace MyDmsVn.Server.HttpHost;

internal static class HostServiceCollectionExtensions
{
    internal static IServiceCollection AddVps10HostServices(
        this IServiceCollection services, IConfiguration configuration)
    {
        var deployment = HostOptionsRegistration.Read(configuration);
        var options = deployment.Web;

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
        services.AddSingleton<ISchemaCompatibilityChecker>(_ =>
            options.Web5Enabled
                ? new SqlWeb5SchemaCompatibilityChecker(deployment.ConnectionString, acceptMasterWrites: options.DesktopApiEnabled,
                    requireTerminalWrites: requireMasterWrite, requireCatalogRowVersion: catalogVersion, requireCatalogConflict: catalogVersion)
                : options.Web4Enabled
                    ? new SqlWebSchemaCompatibilityChecker(deployment.ConnectionString)
                    : new SqlWebSchema11CompatibilityChecker(deployment.ConnectionString));
        services.AddSingleton<IRuntimeSqlPrincipalValidator>(new SqlWebRuntimePrincipalValidator(
            requireJournal: options.Web4Enabled,
            requireResolution: options.Web5Enabled,
            requireDesktopApi: options.DesktopApiEnabled));
        services.AddSingleton<ISuperuserBindingValidator, SqlSuperuserBindingValidator>();
        services.AddVps10NativeApi();
        return services;
    }
}
