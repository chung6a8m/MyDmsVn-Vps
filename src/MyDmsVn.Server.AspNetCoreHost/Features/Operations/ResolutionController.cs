using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Catalog;
using MyDmsVn.Server.Application.Operations;

namespace MyDmsVn.Server.HttpHost.Features.Operations;

[ApiController]
[Produces("application/json")]
[ProducesResponseType(typeof(V1ErrorEnvelope), 400)]
[ProducesResponseType(typeof(V1ErrorEnvelope), 401)]
[ProducesResponseType(typeof(V1ErrorEnvelope), 403)]
[ProducesResponseType(typeof(V1ErrorEnvelope), 404)]
[ProducesResponseType(typeof(V1ErrorEnvelope), 409)]
[ProducesResponseType(typeof(V1ErrorEnvelope), 410)]
[ProducesResponseType(typeof(V1ErrorEnvelope), 413)]
[ProducesResponseType(typeof(V1ErrorEnvelope), 503)]
[Route("api/v2/operations")]
public sealed class ResolutionController(OperationReadBoundary boundary) : ControllerBase
{
    [HttpGet("context", Order = 0)]
    [ProducesResponseType(typeof(V1SuccessEnvelope<ResolutionContextResponse>), 200)]
    public Task<IActionResult> Context(CancellationToken token) => boundary.Run(boundary.Options.Web5Enabled, () =>
    {
        OperationRequest.Path(Request, "/api/v2/operations/context");
        if (MasterWriteRequest.Selected(Request))
            return boundary.Transaction(Request, async (unit, actor, session) =>
            {
                if (!boundary.Options.DesktopApiEnabled ||
                    !await unit.Repository<IMasterWriteJournal>().IsAvailableAsync(token).ConfigureAwait(false))
                    throw new WebOperationException("Operation.Unavailable");
                var kinds = MasterWriteProtocol.CatalogKinds;
                if (HttpContext.RequestServices.GetService<MasterWriteProofKey>() != null &&
                    await unit.Repository<IMasterWriteJournal>().IsSecurityAvailableAsync(token).ConfigureAwait(false))
                    kinds = kinds.Concat(SecurityWriteProtocol.Kinds).ToArray();
                return new MasterWriteContextResponse(MasterWriteProtocol.Version,
                    (await OperationReadBoundary.Epoch(unit, actor, session, token)).ToString("D"), actor,
                    kinds.ToArray(), await unit.Repository<IMasterWriteJournal>().IsTerminalAvailableAsync(token).ConfigureAwait(false),
                    HttpContext.RequestServices.GetService<CatalogConcurrencyMode>()?.Enabled == true ? CatalogRowVersion.Capability : null);
            }, token);
        return boundary.Transaction(Request, async (unit, actor, session) =>
            new ResolutionContextResponse(OperationHttpMapper.ResolutionVersion,
                (await OperationReadBoundary.Epoch(unit, actor, session, token)).ToString("D"), actor, false), token);
    }, token);

    [HttpGet("{operationId}/resolution", Order = 1)]
    [ProducesResponseType(typeof(V1SuccessEnvelope<ResolutionResponse>), 200)]
    public Task<IActionResult> Resolution([FromRoute] string operationId, CancellationToken token,
        [FromHeader(Name = "X-MyDmsVn-Deployment-Epoch")] string? epoch = null,
        [FromHeader(Name = "X-MyDmsVn-Operation-Fingerprint")] string? fingerprint = null) => boundary.Run(boundary.Options.Web5Enabled, () =>
    {
        var key = OperationRequest.Key(Request, operationId, "/api/v2/operations/", "/resolution");
        if (MasterWriteRequest.Selected(Request))
            return boundary.Transaction(Request, async (unit, actor, session) =>
            {
                if (!boundary.Options.DesktopApiEnabled ||
                    !await unit.Repository<IMasterWriteJournal>().IsAvailableAsync(token).ConfigureAwait(false))
                    throw new WebOperationException("Operation.Unavailable");
                var result = await unit.Repository<IMasterWriteJournal>().ReadAsync(key.OperationId, key.Epoch,
                    key.Fingerprint, actor, session, token).ConfigureAwait(false);
                var scope = MasterWriteProtocol.Scope(result.Kind) ?? throw new WebOperationException("Operation.ResultUnavailable");
                var decision = result.Terminal;
                return new MasterWriteResolutionResponse(MasterWriteProtocol.Version,
                    key.OperationId.ToString("D"), key.Epoch.ToString("D"), actor, result.Kind, scope.Method,
                    scope.Route, result.TargetId,
                    Convert.ToHexStringLower(key.Fingerprint), decision == null ? "COMMITTED" : "NOT_EXECUTED", result.ResultId, result.Security,
                    decision == null ? null : new TerminalResponse(decision.DecisionId.ToString("D"), decision.CaseId,
                        OperationHttpMapper.Utc(decision.DecidedAtUtc)), result.CatalogConflict ? CatalogRowVersion.ConflictCode : result.SecurityConflict ? SecurityWriteProtocol.ConflictCode : null);
            }, token);
        return boundary.Transaction(Request, async (unit, actor, session) =>
        {
            var result = await unit.Repository<IWebOperationResolutionRepository>().ReadResolutionAsync(actor, session,
                key.Epoch, key.OperationId, key.Fingerprint, token).ConfigureAwait(false);
            if (result == null) throw new WebOperationException("Operation.NotObserved");
            return OperationHttpMapper.Resolution(result, actor, key.Epoch, key.OperationId, key.Fingerprint);
        }, token);
    }, token);
}
