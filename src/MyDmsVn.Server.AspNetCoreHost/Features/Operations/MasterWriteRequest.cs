using System;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Operations;

namespace MyDmsVn.Server.HttpHost.Features.Operations;

internal static class MasterWriteRequest
{
    internal static bool Selected(HttpRequest request)
    {
        var version = OperationRequest.Header(request, MasterWriteProtocol.Header, optional: true);
        if (version == null) return false;
        if (version != MasterWriteProtocol.Version) throw new V1BindingException();
        return true;
    }

    internal static MasterWriteIntent? Security(HttpContext context, string? kind, int? target, params object?[] fields)
    {
        if (!SelectedMutation(context.Request)) return null;
        if (kind == null || SecurityWriteProtocol.Scope(kind) is not MasterWriteScope scope ||
            scope.RequiresTarget != target.HasValue || target <= 0)
            throw new V1BindingException();
        var (id, epoch, session) = WriteHeaders(context);
        var proof = OperationRequest.Header(context.Request, "X-MyDmsVn-Operation-Fingerprint")!;
        if (proof.Length != 64 || proof.Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')))
            throw new V1BindingException();
        var protector = context.RequestServices.GetService<MasterWriteProofKey>() ?? throw new V1BindingException();
        var digest = protector.Compute(kind, target, new object?[]
        {
            "security-intent-hmac-v1", epoch.ToString("D"), id.ToString("D")
        }.Concat(fields).ToArray());
        return new MasterWriteIntent(new MasterWriteIdentity(id, epoch, kind, target, Convert.FromHexString(proof)), session, digest);
    }

    internal static MasterWriteIntent? Catalog(HttpContext context, string kind, int? target, object typedRequest, string? expectedRowVersion = null)
    {
        var request = context.Request;
        if (!SelectedMutation(request)) return null;
        var (id, epoch, session) = WriteHeaders(context);
        var proof = expectedRowVersion == null
            ? MasterWriteProtocol.CatalogRequestFingerprint(kind, target, typedRequest)
            : CatalogRowVersion.VersionedFingerprint(kind, target!.Value, typedRequest, expectedRowVersion);
        if (proof != OperationRequest.Header(request, "X-MyDmsVn-Operation-Fingerprint")) throw new V1BindingException();
        return new MasterWriteIntent(new MasterWriteIdentity(id, epoch, kind, target, Convert.FromHexString(proof)),
            session);
    }

    private static bool SelectedMutation(HttpRequest request)
    {
        if (Selected(request)) return true;
        if (request.Headers.ContainsKey("Idempotency-Key") ||
            request.Headers.ContainsKey("X-MyDmsVn-Deployment-Epoch") ||
            request.Headers.ContainsKey("X-MyDmsVn-Operation-Fingerprint"))
            throw new V1BindingException();
        return false;
    }

    private static (Guid Id, Guid Epoch, Guid Session) WriteHeaders(HttpContext context)
    {
        var options = context.RequestServices.GetRequiredService<WebHostOptions>();
        var admission = context.RequestServices.GetRequiredService<RequestIdentityAdmission>();
        if (!options.Web5Enabled || !admission.SessionId.HasValue) throw new V1BindingException();
        var id = OperationRequest.GuidValue(OperationRequest.Header(context.Request, "Idempotency-Key")!, true);
        var epoch = OperationRequest.GuidValue(OperationRequest.Header(context.Request, "X-MyDmsVn-Deployment-Epoch")!, false);
        return (id, epoch, admission.SessionId.Value);
    }
}

public sealed record MasterWriteContextResponse(string ContractVersion, string DeploymentEpoch, int ActorUserId,
    string[] SupportedKinds, bool CertifiedNotExecuted, string? CatalogConcurrency = null);

public sealed record MasterWriteResolutionResponse(string ContractVersion, string OperationId, string DeploymentEpoch,
    int ActorUserId, string OperationKind, string Method, string RouteScope, int? RequestTargetId,
    string RequestFingerprint, string State, int? ResultId, MasterWriteSecurityResult? Security, TerminalResponse? Terminal, string? RejectionCode = null);
