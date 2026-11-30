using System;
using System.Threading;
using System.Threading.Tasks;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Persistence;
using MyDmsVn.Server.Application.Security;

namespace MyDmsVn.Server.Application.Operations;

public sealed class MasterWriteIdentity(Guid operationId, Guid epoch, string kind, int? targetId, byte[] proof)
{
    public Guid OperationId { get; } = operationId;
    public Guid Epoch { get; } = epoch;
    public string Kind { get; } = kind;
    public int? TargetId { get; } = targetId;
    public byte[] Proof { get; } = proof;
}

public sealed class MasterWriteIntent(MasterWriteIdentity identity, Guid sessionId)
{
    public MasterWriteIdentity Identity { get; } = identity;
    public Guid SessionId { get; } = sessionId;
}

public sealed class MasterWriteResult(string kind, int? targetId, int resultId)
{
    public string Kind { get; } = kind;
    public int? TargetId { get; } = targetId;
    public int ResultId { get; } = resultId;
}

public interface IMasterWriteJournal
{
    Task<bool> IsAvailableAsync(CancellationToken token);
    Task AdmitAsync(MasterWriteIntent intent, int actor, CancellationToken token);
    Task CompleteAsync(MasterWriteIntent intent, int actor, int resultId, CancellationToken token);
    Task<MasterWriteResult> ReadAsync(Guid operationId, Guid epoch, byte[] proof, int actor, Guid session, CancellationToken token);
}

public static class MasterWriteJournal
{
    public static string Permission(string kind) => kind switch
    {
        "Catalog.products.Create" or MasterWriteProtocol.ProductUpdate or "Catalog.products.SetActive" => PermissionKeys.CatalogProductsWrite,
        "Catalog.warehouses.Create" or "Catalog.warehouses.Update" or "Catalog.warehouses.SetActive" => PermissionKeys.CatalogWarehousesWrite,
        "Catalog.employees.Create" or "Catalog.employees.Update" or "Catalog.employees.SetActive" => PermissionKeys.CatalogEmployeesWrite,
        "Catalog.customers.Create" or "Catalog.customers.Update" or "Catalog.customers.SetActive" => PermissionKeys.CatalogCustomersWrite,
        _ => throw new WebOperationException("Operation.ResultUnavailable")
    };

    public static Task AdmitAsync(IUnitOfWork unit, MasterWriteIntent? intent, int actor, CancellationToken token) =>
        intent == null ? Task.CompletedTask : unit.Repository<IMasterWriteJournal>().AdmitAsync(intent, actor, token);

    public static Task CompleteAsync(IUnitOfWork unit, MasterWriteIntent? intent, int actor, int resultId, CancellationToken token) =>
        intent == null ? Task.CompletedTask : unit.Repository<IMasterWriteJournal>().CompleteAsync(intent, actor, resultId, token);
}
