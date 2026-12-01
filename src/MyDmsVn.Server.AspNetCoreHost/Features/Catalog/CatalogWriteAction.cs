using Microsoft.Extensions.DependencyInjection;
using MyDmsVn.Contracts;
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
        try
        {
            var enabled = context.RequestServices.GetService<CatalogConcurrencyMode>()?.Enabled == true;
            var expected = OperationRequest.Header(context.Request, CatalogRowVersion.Header, optional: true);
            if (enabled && target.HasValue)
            {
                if (target.Value <= 0 || !CatalogRowVersion.TryDecode(expected, out var bytes))
                    return V1ApiResults.Invalid("rowVersion", correlation);
                command.ExpectedRowVersion = bytes;
            }
            else if (expected != null)
                return V1ApiResults.Invalid("rowVersion", correlation);

            command.Operation = MasterWriteRequest.Catalog(context, kind, target, typedRequest, expected);
            if (enabled && command.Operation == null)
                return V1ApiResults.Invalid(null, correlation);
        }
        catch (V1BindingException) { return V1ApiResults.Invalid(null, correlation); }
        return V1ApiResults.Map(await mediator.Send(command, token).ConfigureAwait(false), value => value, correlation);
    }
}
