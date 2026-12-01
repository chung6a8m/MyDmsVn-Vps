using System.Threading;
using System.Threading.Tasks;
using MyDmsVn.Server.Domain.Catalog;

namespace MyDmsVn.Server.Application.Catalog;

public enum CatalogWriteConflict
{
    DuplicateCode = 0,
    EmployeeUserAlreadyLinked = 1,
    EmployeeUserNotFound = 2,
    ConcurrencyConflict = 3,
}

public sealed class CatalogWriteConflictException : System.Exception
{
    public CatalogWriteConflictException(CatalogWriteConflict conflict, bool certifiedStale = false)
        : base($"Catalog write conflict: {conflict}.")
    {
        Conflict = conflict;
        CertifiedStale = certifiedStale;
    }

    public CatalogWriteConflict Conflict { get; }
    // Only the zero-row conditional SQL update path may supply this evidence.
    public bool CertifiedStale { get; }
}

public interface ICatalogWriteRepository
{
    Task<int> InsertProductAsync(Product product, CancellationToken cancellationToken);

    Task<Product?> UpdateProductAsync(Product product, CancellationToken cancellationToken);

    Task<bool> SetProductActiveAsync(
        int id,
        bool isActive,
        System.DateTime updatedAtUtc,
        int? updatedByUserId,
        CancellationToken cancellationToken);

    Task<int> InsertWarehouseAsync(Warehouse warehouse, CancellationToken cancellationToken);

    Task<Warehouse?> UpdateWarehouseAsync(Warehouse warehouse, CancellationToken cancellationToken);

    Task<bool> SetWarehouseActiveAsync(int id, bool isActive, System.DateTime updatedAtUtc, int? updatedByUserId, CancellationToken cancellationToken);

    Task<int> InsertEmployeeAsync(Employee employee, CancellationToken cancellationToken);

    Task<Employee?> UpdateEmployeeAsync(Employee employee, CancellationToken cancellationToken);

    Task<bool> SetEmployeeActiveAsync(int id, bool isActive, System.DateTime updatedAtUtc, int? updatedByUserId, CancellationToken cancellationToken);

    Task<int> InsertCustomerAsync(Customer customer, CancellationToken cancellationToken);

    Task<Customer?> UpdateCustomerAsync(Customer customer, CancellationToken cancellationToken);

    Task<bool> SetCustomerActiveAsync(int id, bool isActive, System.DateTime updatedAtUtc, int? updatedByUserId, CancellationToken cancellationToken);
}

// Separate capability avoids changing the frozen legacy repository interface.
public interface ICatalogVersionedActiveRepository
{
    Task<bool> SetProductActiveAsync(int id, bool isActive, System.DateTime updatedAtUtc, int? updatedByUserId, byte[] expectedRowVersion, CancellationToken cancellationToken);
    Task<bool> SetWarehouseActiveAsync(int id, bool isActive, System.DateTime updatedAtUtc, int? updatedByUserId, byte[] expectedRowVersion, CancellationToken cancellationToken);
    Task<bool> SetEmployeeActiveAsync(int id, bool isActive, System.DateTime updatedAtUtc, int? updatedByUserId, byte[] expectedRowVersion, CancellationToken cancellationToken);
    Task<bool> SetCustomerActiveAsync(int id, bool isActive, System.DateTime updatedAtUtc, int? updatedByUserId, byte[] expectedRowVersion, CancellationToken cancellationToken);
}
