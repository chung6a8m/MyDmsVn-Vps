using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Catalog;

namespace MyDmsVn.Server.Infrastructure.Catalog.Caching;

internal sealed class CachedWarehouseQueryService(IWarehouseQueryService raw, CatalogLookupQueryCache cache) : IWarehouseQueryService
{
    public Task<PagedResult<WarehouseDto>> ListAsync(CatalogListRequest request, CancellationToken token) =>
        raw.ListAsync(request, token);

    public Task<WarehouseDto?> GetByIdAsync(int id, CancellationToken token) =>
        raw.GetByIdAsync(id, token);

    public Task<IReadOnlyList<CatalogLookupDto>> LookupAsync(CatalogLookupRequest request, CancellationToken token) =>
        cache.GetOrLoadAsync(CatalogLookupFamily.Warehouses, request, ct => raw.LookupAsync(request, ct), token);
}
