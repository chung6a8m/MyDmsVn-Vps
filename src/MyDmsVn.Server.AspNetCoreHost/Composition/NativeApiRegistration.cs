using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.OpenApi;
using MyDmsVn.Contracts;
using MyDmsVn.Server.HttpHost.Features.Catalog;
using MyDmsVn.Server.HttpHost.Features.Sales;
using MyDmsVn.Server.HttpHost.Features.Inventory;
using MyDmsVn.Server.HttpHost.Features.Security;
using MyDmsVn.Server.HttpHost.Features.Auth;
using MyDmsVn.Server.HttpHost.Features.Operations;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Application.Persistence;

namespace MyDmsVn.Server.HttpHost;

internal static class NativeApiRegistration
{
    internal static IServiceCollection AddVps10NativeApi(this IServiceCollection services)
    {
        services.AddScoped<IV1OperationContextFactory, V1OperationContextFactory>();
        services.AddScoped(provider => new OperationReadBoundary(provider.GetRequiredService<RequestIdentityAdmission>(),
            provider.GetRequiredService<IUnitOfWorkFactory>(), provider.GetRequiredService<WebHostOptions>(), provider.GetRequiredService<IUtcClock>()));
        services.AddSingleton<INativeAuthAttemptAdmission>(provider =>
            new NativeAuthAttemptAdmission(provider.GetRequiredService<AuthAttemptLimiter>()));
        services.AddControllers(options =>
            {
                options.InputFormatters.Insert(0, new V1MutationRequestFormatter());
                options.InputFormatters.Insert(0, new AuthLoginFormatter());
                options.ModelBinderProviders.Insert(0, new CatalogLookupQueryBinderProvider());
                options.ModelBinderProviders.Insert(0, new CatalogCrudQueryBinderProvider());
                options.ModelBinderProviders.Insert(0, new SecurityQueryBinderProvider());
                options.ModelBinderProviders.Insert(0, new V1SalesReadBinderProvider());
                options.ModelBinderProviders.Insert(0, new V1Web3ReadBinderProvider());
                options.SuppressImplicitRequiredAttributeForNonNullableReferenceTypes = true;
                options.Filters.Add(new V1UnsupportedContentTypeFilter());
                options.Filters.Add(new NativeOperationDiagnostics());
            })
            .AddJsonOptions(options => V1HttpJson.Configure(options.JsonSerializerOptions))
            .ConfigureApiBehaviorOptions(options =>
            {
                options.InvalidModelStateResponseFactory = V1ModelStateErrors.Create;
                options.SuppressMapClientErrors = true;
            })
            .ConfigureApplicationPartManager(manager =>
            {
                // Explicitly select the Host assembly, including when built by
                // SQL-free test factories. MVC discovers native controllers.
                manager.ApplicationParts.Clear();
                manager.ApplicationParts.Add(new AssemblyPart(typeof(Program).Assembly));
            });
        services.ConfigureHttpJsonOptions(options => V1HttpJson.Configure(options.SerializerOptions));
        services.AddOpenApi("v1-native", options =>
        {
            options.ShouldInclude = description => description.ActionDescriptor is ControllerActionDescriptor action &&
                typeof(ControllerBase).IsAssignableFrom(action.ControllerTypeInfo.AsType());
            // The successful Catalog lookup always contains a non-null array.
            // OpenAPI 3.1 can infer a nullable generic property; narrow only this
            // response schema, not the global serializer or unrelated DTOs.
            options.AddSchemaTransformer((schema, context, _) =>
            {
                if (context.JsonTypeInfo.Type == typeof(V1SuccessEnvelope<IReadOnlyList<CatalogLookupDto>>))
                {
                    schema.Required ??= new HashSet<string>(StringComparer.Ordinal);
                    schema.Required.Add("data");
                }
                if (context.JsonTypeInfo.Type == typeof(IReadOnlyList<CatalogLookupDto>) &&
                    context.JsonPropertyInfo?.Name == "data" &&
                    schema.Type == (JsonSchemaType.Array | JsonSchemaType.Null))
                    schema.Type = JsonSchemaType.Array;
                if (context.JsonTypeInfo.Type == typeof(V1SuccessEnvelope<SalesDetailResponse>) ||
                    context.JsonTypeInfo.Type == typeof(V1SuccessEnvelope<SalesListPageResponse>) ||
                    context.JsonTypeInfo.Type == typeof(V1SuccessEnvelope<SalesPostResponse>))
                {
                    schema.Required ??= new HashSet<string>(StringComparer.Ordinal);
                    schema.Required.Add("data");
                }
                // ASP.NET Core 10 uses this metadata on generic nullable object
                // properties to create a oneOf(null, reference) after schema
                // transformers run. A successful Sales envelope always has data.
                if (context.JsonPropertyInfo?.Name == "data" &&
                    (context.JsonTypeInfo.Type == typeof(SalesDetailResponse) ||
                     context.JsonTypeInfo.Type == typeof(SalesListPageResponse) ||
                     context.JsonTypeInfo.Type == typeof(SalesPostResponse)))
                {
                    schema.Type = JsonSchemaType.Object;
                    schema.Metadata?.Remove("x-is-nullable-property");
                }
                V1Web3OpenApi.Describe(schema, context.JsonTypeInfo.Type, context.JsonPropertyInfo?.Name, context.ParameterDescription?.Name);
                DescribeSalesResponse(schema, context.JsonTypeInfo.Type);
                DescribeSalesRequest(schema, context.JsonTypeInfo.Type);
                DescribeSecurityRequest(schema, context.JsonTypeInfo.Type);
                if (context.JsonTypeInfo.Type == typeof(LoginBody) && schema.Properties != null)
                {
                    schema.Required = new HashSet<string>(new[] { "username", "password" }, StringComparer.Ordinal);
                    if (schema.Properties.TryGetValue("username", out var username) && username is OpenApiSchema usernameSchema)
                    {
                        usernameSchema.Type = JsonSchemaType.String;
                        usernameSchema.MaxLength = 256;
                        usernameSchema.MinLength = 1;
                    }
                    if (schema.Properties.TryGetValue("password", out var password) && password is OpenApiSchema passwordSchema)
                    {
                        passwordSchema.Type = JsonSchemaType.String;
                        passwordSchema.MinLength = 1;
                        passwordSchema.MaxLength = 72;
                        passwordSchema.Description = "Maximum 72 UTF-8 bytes.";
                    }
                }
                // A URL segment is text. Avoid advertising a JSON integer that
                // JavaScript clients could round before formatting the path.
                if ((context.ParameterDescription?.Name is "saleId" or "receiptId") && context.JsonTypeInfo.Type == typeof(long))
                {
                    schema.Type = JsonSchemaType.String;
                    schema.Format = null;
                    schema.Pattern = "^[1-9][0-9]{0,18}$";
                    schema.MaxLength = 19;
                    schema.Description = "Canonical positive Int64 text, at most 9223372036854775807.";
                }
                return Task.CompletedTask;
            });
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info.Title = "MyDmsVn native HTTP API (v1/v2/v3)";
                document.Info.Description = "All 57 native business verb/path pairs; v1/v2/v3 compatibility contracts. " +
                    "Lookups require Bearer authentication with an active session. " +
                    "No request body; limit is a required canonical integer from 1 to 200. " +
                    "Search is optional (maximum 256 UTF-16 code units); duplicate and unknown query names are rejected. " +
                    "Sales reads require an active Bearer session; list pageSize defaults to 25 (1–200), dates are calendar-only, " +
                    "search is limited after trimming, cursor is bound to filters/pageSize, detail accepts a positive canonical Int64 path and no query/body. " +
                    "Sales writes accept strict application/json UTF-8, no query; decimal and Int64 wire fields are strings. " +
                    "WEB4-enabled writes require Idempotency-Key and X-MyDmsVn-Deployment-Epoch. " +
                    "WEB3 collection reads require pageNumber (1–2147483647) and pageSize (1–200). " +
                    "Receipt detail requires canonical positive Int64 path text; no query or body. " +
                    "Receipt writes accept strict application/json UTF-8, no query; quantity and unitCost are invariant decimal strings; " +
                    "expectedVersion is canonical Base64 of eight bytes. WEB3 output uses explicit nullable fields and fixed decimal scale. " +
                    "Stock card requires warehouseId/productId and accepts UTC Z instants only. " +
                    "Catalog CRUD requires DesktopApiEnabled and an active Bearer session; list defaults pageNumber=1, pageSize=50, includeInactive=false. " +
                    "CRUD IDs are canonical positive Int32 path segments; mutations accept strict JSON with per-entity allowlists and no query. " +
                    "The master-write-v1 header negotiates the Catalog write journal using the WEB5 context and resolution paths. No automatic resend. " +
                    "Exact schema18 mode advertises catalogConcurrency=catalog-rowversion-v1; detail/list/create/update return rowVersion as canonical Base64 of eight bytes. " +
                    "Update and SetActive require X-MyDmsVn-Catalog-RowVersion and a version-bound operation fingerprint; stale writes return Catalog.ConcurrencyConflict (409) with an exact journaled terminal available via resolution. " +
                    "Security and Foundation require DesktopApiEnabled and an active Bearer session; exact query names and strict JSON allowlists. " +
                    "Security revisions are JSON integer/int64 tokens, never strings; the actor is taken only from the admitted session. " +
                    "Auth login accepts exactly username/password JSON strings; refresh and logout use the strict host-only cookie and same-origin AJAX admission. " +
                    "Me and capabilities require an active bearer session. Health is anonymous unless a bearer is supplied; degraded audit returns 503. " +
                    "Operation routes require an active session, canonical paths and no query/body. Status/resolution require epoch and fingerprint headers; WEB6 also requires operation kind, target for non-create operations and receipt for eligibility. Unknown outcomes are not permission to resend.";
                return Task.CompletedTask;
            });
        });
        return services;
    }

    private static void DescribeSecurityRequest(OpenApiSchema schema, Type type)
    {
        string[]? required = type == typeof(SecurityMutationBody) ? new[] { "target", "operation" }
            : type == typeof(PermissionImportPreviewBody) ? new[] { "targetType", "targetId", "json" }
            : type == typeof(PermissionImportApplyBody) ? new[] { "targetType", "targetId", "json", "expectedTargetRevision", "expectedCatalogDigest" }
            : null;
        if (required == null || schema.Properties == null) return;
        schema.Required = new HashSet<string>(required, StringComparer.Ordinal);
        if (type == typeof(SecurityMutationBody))
        {
            // Legacy wire accepts omitted or explicit null optional IDs; only
            // the Application command uses zero as the default sentinel.
            foreach (var name in new[] { "targetId", "relatedId" })
                if (schema.Properties.TryGetValue(name, out var id) && id is OpenApiSchema integer)
                {
                    integer.Type = JsonSchemaType.Integer | JsonSchemaType.Null;
                    integer.Format = "int32";
                }
        }
        foreach (var name in new[] { "expectedRevision", "expectedRelatedRevision", "expectedTargetRevision" })
            if (schema.Properties.TryGetValue(name, out var value) && value is OpenApiSchema revision)
            {
                revision.Type = name == "expectedTargetRevision"
                    ? JsonSchemaType.Integer : JsonSchemaType.Integer | JsonSchemaType.Null;
                revision.Format = "int64";
            }
    }

    // Input records use typed decimal/long values after binding; OpenAPI must
    // describe the actual JSON tokens rather than their CLR representation.
    private static void DescribeSalesRequest(OpenApiSchema schema, Type type)
    {
        if (schema.Properties == null) return;
        if (type == typeof(SalesCreateRequest) || type == typeof(SalesUpdateRequest) ||
            type == typeof(SalesPostRequest) || type == typeof(SalesSaveLineRequest))
        {
            schema.Required = new HashSet<string>(schema.Properties.Keys.Where(key => key != "note"), StringComparer.Ordinal);
            foreach (var key in new[] { "saleLineId", "qty", "unitPrice" })
                if (schema.Properties.TryGetValue(key, out var property) && property is OpenApiSchema scalar)
                {
                    scalar.Type = JsonSchemaType.String;
                    scalar.Format = null;
                    scalar.Pattern = key == "saleLineId" ? "^(0|[1-9][0-9]{0,18})$" : @"^[0-9]+(\.[0-9]{1,4})?$";
                    scalar.MaxLength = key == "saleLineId" ? 19 : 64;
                }
            if (schema.Properties.TryGetValue("note", out var note) && note is OpenApiSchema text)
                text.MaxLength = 1000;
            if (schema.Properties.TryGetValue("expectedVersion", out var version) && version is OpenApiSchema token)
                token.MaxLength = 128;
        }
        if (type == typeof(SalesPostResponse) && schema.Properties.TryGetValue("postedAtUtc", out var timestamp) &&
            timestamp is OpenApiSchema instant) instant.Format = "date-time";
    }

    // The Sales wire response DTOs are affected. Omitted nullable response
    // fields are optional, but if present they are strings, never JSON null.
    private static void DescribeSalesResponse(OpenApiSchema schema, Type type)
    {
        string[]? optional = type == typeof(SalesDetailResponse)
            ? new[] { "note", "postedAtUtc", "totalCost", "grossProfit", "customerDisplayName", "warehouseDisplayName", "employeeDisplayName" }
            : type == typeof(SalesDetailLineResponse)
                ? new[] { "postedUnitCost", "costAmount", "productDisplayName" }
                : type == typeof(SalesListPageResponse)
                    ? new[] { "nextCursor", "previousCursor" }
                    : type == typeof(SalesListRowResponse)
                        ? new[] { "customerDisplayName", "warehouseDisplayName", "employeeDisplayName" }
                        : null;
        if (optional == null || schema.Properties == null) return;
        schema.Required = new HashSet<string>(schema.Properties.Keys.Except(optional, StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var name in optional)
            if (schema.Properties.TryGetValue(name, out var property) && property is OpenApiSchema value)
            {
                value.Type = JsonSchemaType.String;
                if (name == "postedAtUtc") value.Format = "date-time";
            }
    }

    internal static void MapNativeOpenApi(WebApplication app)
    {
        // Diagnostic documentation only; never expose it in Production.
        if (app.Environment.IsDevelopment())
            app.MapOpenApi("/openapi/{documentName}.json");
    }

    internal static async Task AdmitDesktopFeatureAsync(HttpContext context, Func<Task> next)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<V1DesktopApiRequiredAttribute>() != null &&
            !context.RequestServices.GetRequiredService<WebHostOptions>().DesktopApiEnabled)
        {
            var correlation = context.RequestServices.GetRequiredService<RequestIdentityAdmission>().CorrelationId;
            await V1ApiResults.Error(404, "NotFound", "The resource was not found.", correlation)
                .ExecuteResultAsync(new ActionContext(context, context.GetRouteData(), new ActionDescriptor()))
                .ConfigureAwait(false);
            return;
        }
        if (context.Request.Headers.ContainsKey(MyDmsVn.Contracts.MasterWriteProtocol.Header) &&
            !HttpMethods.IsGet(context.Request.Method) &&
            context.GetEndpoint()?.Metadata.GetMetadata<MasterWriteSupportedAttribute>() == null)
        {
            var correlation = context.RequestServices.GetRequiredService<RequestIdentityAdmission>().CorrelationId;
            await V1ApiResults.Invalid(null, correlation)
                .ExecuteResultAsync(new ActionContext(context, context.GetRouteData(), new ActionDescriptor()))
                .ConfigureAwait(false);
            return;
        }
        await next().ConfigureAwait(false);
    }

}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class MasterWriteSupportedAttribute : Attribute { }

// Apply only to additive Desktop API controllers/actions. Legacy
// WEB2 lookup routes deliberately do not require this feature switch.
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true)]
internal sealed class V1DesktopApiRequiredAttribute : Attribute { }
