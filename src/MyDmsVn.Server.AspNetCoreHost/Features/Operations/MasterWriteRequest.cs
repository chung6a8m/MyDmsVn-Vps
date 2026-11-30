using System;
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

    internal static MasterWriteIntent? Catalog(HttpContext context, string kind, int? target, object typedRequest)
    {
        var request = context.Request;
        if (!Selected(request))
        {
            if (request.Headers.ContainsKey("Idempotency-Key") ||
                request.Headers.ContainsKey("X-MyDmsVn-Deployment-Epoch") ||
                request.Headers.ContainsKey("X-MyDmsVn-Operation-Fingerprint"))
                throw new V1BindingException();
            return null;
        }
        var options = context.RequestServices.GetRequiredService<WebHostOptions>();
        var admission = context.RequestServices.GetRequiredService<RequestIdentityAdmission>();
        if (!options.Web5Enabled || !admission.SessionId.HasValue) throw new V1BindingException();
        var id = OperationRequest.GuidValue(OperationRequest.Header(request, "Idempotency-Key")!, true);
        var epoch = OperationRequest.GuidValue(OperationRequest.Header(request, "X-MyDmsVn-Deployment-Epoch")!, false);
        var proof = MasterWriteProtocol.CatalogRequestFingerprint(kind, target, typedRequest);
        if (proof != OperationRequest.Header(request, "X-MyDmsVn-Operation-Fingerprint")) throw new V1BindingException();
        return new MasterWriteIntent(new MasterWriteIdentity(id, epoch, kind, target, Convert.FromHexString(proof)),
            admission.SessionId.Value);
    }
}

public sealed record MasterWriteContextResponse(string ContractVersion, string DeploymentEpoch, int ActorUserId,
    string[] SupportedKinds);

public sealed record MasterWriteResolutionResponse(string ContractVersion, string OperationId, string DeploymentEpoch,
    int ActorUserId, string OperationKind, string Method, string RouteScope, int? RequestTargetId,
    string RequestFingerprint, string State, int ResultId);
