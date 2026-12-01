using MyDmsVn.Server.Application.Operations;

namespace MyDmsVn.Server.Application.Catalog;

public abstract class CatalogWriteCommand<T> : AuthorizedActorApplicationRequest<T>
{
    public MasterWriteIntent? Operation { get; set; }
    public byte[]? ExpectedRowVersion { get; set; }
}
