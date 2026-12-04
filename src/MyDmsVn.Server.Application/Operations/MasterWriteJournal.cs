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

public sealed class MasterWriteIntent(MasterWriteIdentity identity, Guid sessionId, byte[]? serverDigest = null)
{
    public MasterWriteIdentity Identity { get; } = identity;
    public Guid SessionId { get; } = sessionId;
    public byte[]? ServerDigest { get; } = serverDigest;
}

public sealed class MasterWriteResult(string kind, int? targetId, int? resultId,
    MasterWriteSecurityResult? security = null, WebOperationTerminalDecision? terminal = null, bool catalogConflict = false, bool securityConflict = false)
{
    public string Kind { get; } = kind;
    public int? TargetId { get; } = targetId;
    public int? ResultId { get; } = resultId;
    public WebOperationTerminalDecision? Terminal { get; } = terminal;
    public bool SecurityConflict { get; } = securityConflict;
    public bool CatalogConflict { get; } = catalogConflict;
    public MasterWriteSecurityResult? Security { get; } = security;
}

public sealed class MasterWriteSecurityResult(long revision, long? relatedRevision, bool changed, int? addedCount)
{
    public long Revision { get; } = revision;
    public long? RelatedRevision { get; } = relatedRevision;
    public bool Changed { get; } = changed;
    public int? AddedCount { get; } = addedCount;
}

public interface IMasterWriteJournal
{
    Task<bool> IsAvailableAsync(CancellationToken token);
    Task<bool> IsSecurityAvailableAsync(CancellationToken token);
    Task<bool> IsTerminalAvailableAsync(CancellationToken token);
    Task AdmitAsync(MasterWriteIntent intent, int actor, CancellationToken token);
    Task CompleteAsync(MasterWriteIntent intent, int actor, int resultId, CancellationToken token);
    Task CompleteSecurityAsync(MasterWriteIntent intent, int actor, int resultId, MasterWriteSecurityResult result, CancellationToken token);
    Task<MasterWriteResult> ReadAsync(Guid operationId, Guid epoch, byte[] proof, int actor, Guid session, CancellationToken token);
}

// Kept separate so historical journal test doubles and schema14..17 retain their contract.
public interface ISecurityConflictJournal
{
    Task<bool> TryRecordConflictAsync(MasterWriteIntent intent, int actor, long expected, int? related,
        long? relatedExpected, CancellationToken token);
}

public interface ICatalogConflictJournal
{
    Task<bool> TryCompleteCatalogConflictAsync(MasterWriteIntent intent, int actor, byte[] expected, CancellationToken token);
}

public static class MasterWriteJournal
{
    public static async Task CompleteCatalogConflictAsync(IUnitOfWork unit, MasterWriteIntent? intent,
        int actor, byte[]? expected, bool certifiedStale, CancellationToken token)
    {
        if (!certifiedStale || intent == null || expected == null || expected.Length != 8) return;
        if (unit.Repository<IMasterWriteJournal>() is ICatalogConflictJournal conflict &&
            await conflict.TryCompleteCatalogConflictAsync(intent, actor, expected, token).ConfigureAwait(false))
            unit.Commit();
    }

    public static string Permission(string kind) => kind switch
    {
        "Catalog.products.Create" or MasterWriteProtocol.ProductUpdate or "Catalog.products.SetActive" => PermissionKeys.CatalogProductsWrite,
        "Catalog.warehouses.Create" or "Catalog.warehouses.Update" or "Catalog.warehouses.SetActive" => PermissionKeys.CatalogWarehousesWrite,
        "Catalog.employees.Create" or "Catalog.employees.Update" or "Catalog.employees.SetActive" => PermissionKeys.CatalogEmployeesWrite,
        "Catalog.customers.Create" or "Catalog.customers.Update" or "Catalog.customers.SetActive" => PermissionKeys.CatalogCustomersWrite,
        "Security.User.Create" or "Security.User.Update" or "Security.User.SetActive" or "Security.User.SetPassword" or
        "Security.User.SetMembership" or "Security.User.SetPermission" or "Security.User.Import" => PermissionKeys.SecurityUsersManage,
        "Security.Role.Create" or "Security.Role.Update" or "Security.Role.SetActive" or
        "Security.Role.SetPermission" or "Security.Role.Import" => PermissionKeys.SecurityRolesManage,
        _ => throw new WebOperationException("Operation.ResultUnavailable")
    };

    public static Task AdmitAsync(IUnitOfWork unit, MasterWriteIntent? intent, int actor, CancellationToken token) =>
        intent == null ? Task.CompletedTask : unit.Repository<IMasterWriteJournal>().AdmitAsync(intent, actor, token);

    public static Task CompleteAsync(IUnitOfWork unit, MasterWriteIntent? intent, int actor, int resultId, CancellationToken token) =>
        intent == null ? Task.CompletedTask : unit.Repository<IMasterWriteJournal>().CompleteAsync(intent, actor, resultId, token);
}
