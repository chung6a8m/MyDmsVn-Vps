using System.Threading;
using System.Threading.Tasks;
using Mediator;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MyDmsVn.Server.Application.Catalog;
using MyDmsVn.Server.HttpHost.Features.Operations;

namespace MyDmsVn.Server.HttpHost.Features.Catalog;

internal static class CatalogWriteAction
{
    internal static async Task<IActionResult> Send<T>(HttpContext context, IMediator mediator,
        string correlation, CatalogWriteCommand<T> command, string kind, int? target,
        object typedRequest, CancellationToken token)
    {
        try { command.Operation = MasterWriteRequest.Catalog(context, kind, target, typedRequest); }
        catch (V1BindingException) { return V1ApiResults.Invalid(null, correlation); }
        return V1ApiResults.Map(await mediator.Send(command, token).ConfigureAwait(false), value => value, correlation);
    }
}
