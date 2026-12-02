using System.Threading;
using System.Threading.Tasks;

namespace MyDmsVn.Server.Infrastructure.Catalog.Caching;

internal interface ICatalogLookupGenerationReader
{
    Task<long> ReadCurrentAsync(CatalogLookupFamily family, CancellationToken cancellationToken);
}
