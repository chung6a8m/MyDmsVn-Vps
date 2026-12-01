using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyDmsVn.Server.Application.Catalog;

/// <summary>Immutable per-Host schema selection; never inferred from client input.</summary>
public sealed class CatalogConcurrencyMode
{
    public CatalogConcurrencyMode(bool enabled) => Enabled = enabled;
    public bool Enabled { get; }
}

internal static class CatalogVersionedActive
{
    internal static Task<bool> SetProductActiveAsync(ICatalogWriteRepository repository, int id, bool active,
        DateTime updated, int? actor, byte[]? expected, CancellationToken token)
        => expected == null ? repository.SetProductActiveAsync(id, active, updated, actor, token)
            : repository is ICatalogVersionedActiveRepository versioned
                ? versioned.SetProductActiveAsync(id, active, updated, actor, expected, token)
                : throw new CatalogWriteConflictException(CatalogWriteConflict.ConcurrencyConflict);

    internal static Task<bool> SetWarehouseActiveAsync(ICatalogWriteRepository repository, int id, bool active,
        DateTime updated, int? actor, byte[]? expected, CancellationToken token)
        => expected == null ? repository.SetWarehouseActiveAsync(id, active, updated, actor, token)
            : repository is ICatalogVersionedActiveRepository versioned
                ? versioned.SetWarehouseActiveAsync(id, active, updated, actor, expected, token)
                : throw new CatalogWriteConflictException(CatalogWriteConflict.ConcurrencyConflict);

    internal static Task<bool> SetEmployeeActiveAsync(ICatalogWriteRepository repository, int id, bool active,
        DateTime updated, int? actor, byte[]? expected, CancellationToken token)
        => expected == null ? repository.SetEmployeeActiveAsync(id, active, updated, actor, token)
            : repository is ICatalogVersionedActiveRepository versioned
                ? versioned.SetEmployeeActiveAsync(id, active, updated, actor, expected, token)
                : throw new CatalogWriteConflictException(CatalogWriteConflict.ConcurrencyConflict);

    internal static Task<bool> SetCustomerActiveAsync(ICatalogWriteRepository repository, int id, bool active,
        DateTime updated, int? actor, byte[]? expected, CancellationToken token)
        => expected == null ? repository.SetCustomerActiveAsync(id, active, updated, actor, token)
            : repository is ICatalogVersionedActiveRepository versioned
                ? versioned.SetCustomerActiveAsync(id, active, updated, actor, expected, token)
                : throw new CatalogWriteConflictException(CatalogWriteConflict.ConcurrencyConflict);
}
