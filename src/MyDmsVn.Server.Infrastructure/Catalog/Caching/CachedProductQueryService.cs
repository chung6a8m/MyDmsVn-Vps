using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Catalog;

namespace MyDmsVn.Server.Infrastructure.Catalog.Caching;

internal sealed class CachedProductQueryService(IProductQueryService raw, CatalogLookupQueryCache cache) : IProductQueryService
{
    public Task<PagedResult<ProductDto>> ListAsync(CatalogListRequest request, CancellationToken token) =>
        raw.ListAsync(request, token);

    public Task<ProductDto?> GetByIdAsync(int id, CancellationToken token) =>
        raw.GetByIdAsync(id, token);

    public Task<IReadOnlyList<CatalogLookupDto>> LookupAsync(CatalogLookupRequest request, CancellationToken token) =>
        cache.GetOrLoadAsync(CatalogLookupFamily.Products, request, ct => raw.LookupAsync(request, ct), token);
}
