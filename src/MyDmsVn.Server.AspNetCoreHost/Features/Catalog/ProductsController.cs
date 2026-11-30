using System.Threading;
using System.Threading.Tasks;
using Mediator;
using Microsoft.AspNetCore.Mvc;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application;
using MyDmsVn.Server.Application.Catalog;

namespace MyDmsVn.Server.HttpHost.Features.Catalog;

[ApiController]
[Route("api/v1/catalog/products")]
[V1DesktopApiRequired]
[V1CatalogRoute]
[Produces("application/json")]
[ProducesResponseType(typeof(V1ErrorEnvelope), 400)]
[ProducesResponseType(typeof(V1ErrorEnvelope), 401)]
[ProducesResponseType(typeof(V1ErrorEnvelope), 403)]
[ProducesResponseType(typeof(V1ErrorEnvelope), 404)]
[ProducesResponseType(typeof(V1ErrorEnvelope), 413)]
[ProducesResponseType(typeof(V1ErrorEnvelope), 500)]
public sealed class ProductsController(IMediator mediator, IRequestCorrelationAccessor correlation) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(V1SuccessEnvelope<PagedResult<ProductDto>>), 200)]
    public async Task<IActionResult> List([FromQuery] CatalogCrudListQuery query, CancellationToken cancellationToken) =>
        V1ApiResults.Map(await mediator.Send(new ListProductsQuery(query.ToApplication()), cancellationToken).ConfigureAwait(false),
            value => value, correlation.CorrelationId!);

    [HttpGet("{id:int}")]
    [ProducesResponseType(typeof(V1SuccessEnvelope<ProductDto>), 200)]
    public async Task<IActionResult> Get([FromRoute] int id, CancellationToken cancellationToken) =>
        V1ApiResults.Map(await mediator.Send(new GetProductByIdQuery(id), cancellationToken).ConfigureAwait(false),
            value => value, correlation.CorrelationId!);

    [HttpPost]
    [MasterWriteSupported]
    [ProducesResponseType(typeof(V1SuccessEnvelope<ProductDto>), 200)]
    [ProducesResponseType(typeof(V1ErrorEnvelope), 409)]
    public Task<IActionResult> Create([FromBody] ProductSaveBody request, CancellationToken cancellationToken)
    {
        var intent = request.ToApplication();
        return CatalogWriteAction.Send(HttpContext, mediator, correlation.CorrelationId!,
            new CreateProductCommand(intent), "Catalog.products.Create", null, intent, cancellationToken);
    }

    [HttpPut("{id:int}")]
    [MasterWriteSupported]
    [ProducesResponseType(typeof(V1SuccessEnvelope<ProductDto>), 200)]
    [ProducesResponseType(typeof(V1ErrorEnvelope), 409)]
    public Task<IActionResult> Update([FromRoute] int id, [FromBody] ProductSaveBody request, CancellationToken cancellationToken)
    {
        var intent = request.ToApplication();
        return CatalogWriteAction.Send(HttpContext, mediator, correlation.CorrelationId!,
            new UpdateProductCommand(id, intent), MasterWriteProtocol.ProductUpdate, id, intent, cancellationToken);
    }

    [HttpPut("{id:int}/active")]
    [MasterWriteSupported]
    [ProducesResponseType(typeof(V1SuccessEnvelope<UnitResponse>), 200)]
    [ProducesResponseType(typeof(V1ErrorEnvelope), 409)]
    public Task<IActionResult> SetActive([FromRoute] int id, [FromBody] CatalogActiveBody request, CancellationToken cancellationToken) =>
        CatalogWriteAction.Send(HttpContext, mediator, correlation.CorrelationId!, new SetProductActiveCommand(id, request.IsActive),
            "Catalog.products.SetActive", id, request.IsActive, cancellationToken);
}
