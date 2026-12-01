using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ErrorOr;
#if VPS06B_MEDIATOR
using Mediator;
#else
using MediatR;
#endif
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Application.Persistence;
using MyDmsVn.Server.Application.Operations;
using MyDmsVn.Server.Domain.Catalog;

namespace MyDmsVn.Server.Application.Catalog;

internal sealed class WarehouseFeatureHandlers :
    IRequestHandler<UpdateWarehouseCommand, ErrorOr<WarehouseDto>>,
    IRequestHandler<SetWarehouseActiveCommand, ErrorOr<UnitResponse>>,
    IRequestHandler<ListWarehousesQuery, ErrorOr<PagedResult<WarehouseDto>>>,
    IRequestHandler<GetWarehouseByIdQuery, ErrorOr<WarehouseDto>>,
    IRequestHandler<LookupWarehousesQuery, ErrorOr<IReadOnlyList<CatalogLookupDto>>>
{
#if VPS06B_MEDIATOR
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<WarehouseDto>> IRequestHandler<UpdateWarehouseCommand, ErrorOr<WarehouseDto>>.Handle(UpdateWarehouseCommand message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<WarehouseDto>>(Handle(message, cancellationToken));
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<UnitResponse>> IRequestHandler<SetWarehouseActiveCommand, ErrorOr<UnitResponse>>.Handle(SetWarehouseActiveCommand message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<UnitResponse>>(Handle(message, cancellationToken));
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<PagedResult<WarehouseDto>>> IRequestHandler<ListWarehousesQuery, ErrorOr<PagedResult<WarehouseDto>>>.Handle(ListWarehousesQuery message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<PagedResult<WarehouseDto>>>(Handle(message, cancellationToken));
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<WarehouseDto>> IRequestHandler<GetWarehouseByIdQuery, ErrorOr<WarehouseDto>>.Handle(GetWarehouseByIdQuery message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<WarehouseDto>>(Handle(message, cancellationToken));
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<IReadOnlyList<CatalogLookupDto>>> IRequestHandler<LookupWarehousesQuery, ErrorOr<IReadOnlyList<CatalogLookupDto>>>.Handle(LookupWarehousesQuery message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<IReadOnlyList<CatalogLookupDto>>>(Handle(message, cancellationToken));
#endif

    private readonly IUnitOfWorkFactory _factory;
    private readonly IUtcClock _clock;
    private readonly IWarehouseQueryService _queries;

    public WarehouseFeatureHandlers(IUnitOfWorkFactory factory, IUtcClock clock, IWarehouseQueryService queries)
    { _factory = factory; _clock = clock; _queries = queries; }

    public async Task<ErrorOr<WarehouseDto>> Handle(UpdateWarehouseCommand command, CancellationToken cancellationToken)
    {
        var entity = new Warehouse { Id = command.Id, RowVersion = command.ExpectedRowVersion, Code = command.Request.Code, Name = command.Request.Name, Address = command.Request.Address, UpdatedAtUtc = _clock.UtcNow, UpdatedByUserId = command.AuthorizedUserId };
        using var uow = await _factory.CreateAsync(cancellationToken).ConfigureAwait(false);
        uow.BeginTransaction();
        try
        {
            await MasterWriteJournal.AdmitAsync(uow, command.Operation, command.AuthorizedUserId, cancellationToken).ConfigureAwait(false);
            var persisted = await uow.Repository<ICatalogWriteRepository>().UpdateWarehouseAsync(entity, cancellationToken).ConfigureAwait(false);
            if (persisted == null)
                return Error.NotFound("Warehouse.NotFound", "The warehouse was not found.");
            var response = new WarehouseDto(persisted.Id, persisted.Code, persisted.Name, persisted.Address, persisted.IsActive) { RowVersion = CatalogRowVersion.EncodeOptional(persisted.RowVersion) };
            await MasterWriteJournal.CompleteAsync(uow, command.Operation, command.AuthorizedUserId, persisted.Id, cancellationToken).ConfigureAwait(false);
            uow.Commit();
            return response;
        }
        catch (CatalogWriteConflictException conflict) when (conflict.Conflict == CatalogWriteConflict.ConcurrencyConflict)
        {
            await MasterWriteJournal.CompleteCatalogConflictAsync(uow, command.Operation,
                command.AuthorizedUserId, command.ExpectedRowVersion, conflict.CertifiedStale, cancellationToken).ConfigureAwait(false);
            return CatalogErrors.ConcurrencyConflict();
        }
        catch (CatalogWriteConflictException)
        { return CatalogErrors.DuplicateCode("Warehouse.DuplicateCode", "A warehouse with this code already exists."); }
    }

    public async Task<ErrorOr<UnitResponse>> Handle(SetWarehouseActiveCommand command, CancellationToken cancellationToken)
    {
        var authorizedUserId = command.AuthorizedUserId;
        using var uow = await _factory.CreateAsync(cancellationToken).ConfigureAwait(false);
        uow.BeginTransaction();
        await MasterWriteJournal.AdmitAsync(uow, command.Operation, authorizedUserId, cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await CatalogVersionedActive.SetWarehouseActiveAsync(uow.Repository<ICatalogWriteRepository>(), command.Id,
                command.IsActive, _clock.UtcNow, authorizedUserId, command.ExpectedRowVersion, cancellationToken).ConfigureAwait(false))
                return Error.NotFound("Warehouse.NotFound", "The warehouse was not found.");
        }
        catch (CatalogWriteConflictException exception) when (exception.Conflict == CatalogWriteConflict.ConcurrencyConflict)
        {
            await MasterWriteJournal.CompleteCatalogConflictAsync(uow, command.Operation,
                command.AuthorizedUserId, command.ExpectedRowVersion, exception.CertifiedStale, cancellationToken).ConfigureAwait(false);
            return CatalogErrors.ConcurrencyConflict();
        }
        await MasterWriteJournal.CompleteAsync(uow, command.Operation, authorizedUserId, command.Id, cancellationToken).ConfigureAwait(false);
        uow.Commit();
        return UnitResponse.Value;
    }

    public async Task<ErrorOr<PagedResult<WarehouseDto>>> Handle(ListWarehousesQuery query, CancellationToken cancellationToken) =>
        await _queries.ListAsync(query.Request, cancellationToken).ConfigureAwait(false);

    public async Task<ErrorOr<WarehouseDto>> Handle(GetWarehouseByIdQuery query, CancellationToken cancellationToken)
    {
        var value = await _queries.GetByIdAsync(query.Id, cancellationToken).ConfigureAwait(false);
        if (value == null) return Error.NotFound("Warehouse.NotFound", "The warehouse was not found.");
        return value;
    }

    public async Task<ErrorOr<IReadOnlyList<CatalogLookupDto>>> Handle(LookupWarehousesQuery query, CancellationToken cancellationToken) =>
        ErrorOrFactory.From<IReadOnlyList<CatalogLookupDto>>(await _queries.LookupAsync(query.Request, cancellationToken).ConfigureAwait(false));
}

internal sealed class EmployeeFeatureHandlers :
    IRequestHandler<UpdateEmployeeCommand, ErrorOr<EmployeeDto>>,
    IRequestHandler<SetEmployeeActiveCommand, ErrorOr<UnitResponse>>,
    IRequestHandler<ListEmployeesQuery, ErrorOr<PagedResult<EmployeeDto>>>,
    IRequestHandler<GetEmployeeByIdQuery, ErrorOr<EmployeeDto>>,
    IRequestHandler<LookupEmployeesQuery, ErrorOr<IReadOnlyList<CatalogLookupDto>>>
{
#if VPS06B_MEDIATOR
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<EmployeeDto>> IRequestHandler<UpdateEmployeeCommand, ErrorOr<EmployeeDto>>.Handle(UpdateEmployeeCommand message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<EmployeeDto>>(Handle(message, cancellationToken));
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<UnitResponse>> IRequestHandler<SetEmployeeActiveCommand, ErrorOr<UnitResponse>>.Handle(SetEmployeeActiveCommand message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<UnitResponse>>(Handle(message, cancellationToken));
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<PagedResult<EmployeeDto>>> IRequestHandler<ListEmployeesQuery, ErrorOr<PagedResult<EmployeeDto>>>.Handle(ListEmployeesQuery message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<PagedResult<EmployeeDto>>>(Handle(message, cancellationToken));
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<EmployeeDto>> IRequestHandler<GetEmployeeByIdQuery, ErrorOr<EmployeeDto>>.Handle(GetEmployeeByIdQuery message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<EmployeeDto>>(Handle(message, cancellationToken));
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<IReadOnlyList<CatalogLookupDto>>> IRequestHandler<LookupEmployeesQuery, ErrorOr<IReadOnlyList<CatalogLookupDto>>>.Handle(LookupEmployeesQuery message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<IReadOnlyList<CatalogLookupDto>>>(Handle(message, cancellationToken));
#endif

    private readonly IUnitOfWorkFactory _factory;
    private readonly IUtcClock _clock;
    private readonly IEmployeeQueryService _queries;

    public EmployeeFeatureHandlers(IUnitOfWorkFactory factory, IUtcClock clock, IEmployeeQueryService queries)
    { _factory = factory; _clock = clock; _queries = queries; }

    public async Task<ErrorOr<EmployeeDto>> Handle(UpdateEmployeeCommand command, CancellationToken cancellationToken)
    {
        var entity = new Employee { Id = command.Id, RowVersion = command.ExpectedRowVersion, Code = command.Request.Code, Name = command.Request.Name, Phone = command.Request.Phone, UserId = command.Request.UserId, UpdatedAtUtc = _clock.UtcNow, UpdatedByUserId = command.AuthorizedUserId };
        using var uow = await _factory.CreateAsync(cancellationToken).ConfigureAwait(false);
        uow.BeginTransaction();
        try
        {
            await MasterWriteJournal.AdmitAsync(uow, command.Operation, command.AuthorizedUserId, cancellationToken).ConfigureAwait(false);
            var persisted = await uow.Repository<ICatalogWriteRepository>().UpdateEmployeeAsync(entity, cancellationToken).ConfigureAwait(false);
            if (persisted == null)
                return Error.NotFound("Employee.NotFound", "The employee was not found.");
            var response = new EmployeeDto(persisted.Id, persisted.Code, persisted.Name, persisted.Phone, persisted.UserId, persisted.IsActive) { RowVersion = CatalogRowVersion.EncodeOptional(persisted.RowVersion) };
            await MasterWriteJournal.CompleteAsync(uow, command.Operation, command.AuthorizedUserId, persisted.Id, cancellationToken).ConfigureAwait(false);
            uow.Commit();
            return response;
        }
        catch (CatalogWriteConflictException conflict) when (conflict.Conflict == CatalogWriteConflict.ConcurrencyConflict)
        {
            await MasterWriteJournal.CompleteCatalogConflictAsync(uow, command.Operation,
                command.AuthorizedUserId, command.ExpectedRowVersion, conflict.CertifiedStale, cancellationToken).ConfigureAwait(false);
            return CatalogErrors.ConcurrencyConflict();
        }
        catch (CatalogWriteConflictException exception)
        { return MapEmployeeConflict(exception.Conflict); }
    }

    public async Task<ErrorOr<UnitResponse>> Handle(SetEmployeeActiveCommand command, CancellationToken cancellationToken)
    {
        var authorizedUserId = command.AuthorizedUserId;
        using var uow = await _factory.CreateAsync(cancellationToken).ConfigureAwait(false);
        uow.BeginTransaction();
        await MasterWriteJournal.AdmitAsync(uow, command.Operation, authorizedUserId, cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await CatalogVersionedActive.SetEmployeeActiveAsync(uow.Repository<ICatalogWriteRepository>(), command.Id,
                command.IsActive, _clock.UtcNow, authorizedUserId, command.ExpectedRowVersion, cancellationToken).ConfigureAwait(false))
                return Error.NotFound("Employee.NotFound", "The employee was not found.");
        }
        catch (CatalogWriteConflictException exception) when (exception.Conflict == CatalogWriteConflict.ConcurrencyConflict)
        {
            await MasterWriteJournal.CompleteCatalogConflictAsync(uow, command.Operation,
                command.AuthorizedUserId, command.ExpectedRowVersion, exception.CertifiedStale, cancellationToken).ConfigureAwait(false);
            return CatalogErrors.ConcurrencyConflict();
        }
        await MasterWriteJournal.CompleteAsync(uow, command.Operation, authorizedUserId, command.Id, cancellationToken).ConfigureAwait(false);
        uow.Commit();
        return UnitResponse.Value;
    }

    public async Task<ErrorOr<PagedResult<EmployeeDto>>> Handle(ListEmployeesQuery query, CancellationToken cancellationToken) =>
        await _queries.ListAsync(query.Request, cancellationToken).ConfigureAwait(false);

    public async Task<ErrorOr<EmployeeDto>> Handle(GetEmployeeByIdQuery query, CancellationToken cancellationToken)
    {
        var value = await _queries.GetByIdAsync(query.Id, cancellationToken).ConfigureAwait(false);
        if (value == null) return Error.NotFound("Employee.NotFound", "The employee was not found.");
        return value;
    }

    public async Task<ErrorOr<IReadOnlyList<CatalogLookupDto>>> Handle(LookupEmployeesQuery query, CancellationToken cancellationToken) =>
        ErrorOrFactory.From<IReadOnlyList<CatalogLookupDto>>(await _queries.LookupAsync(query.Request, cancellationToken).ConfigureAwait(false));

    private static Error MapEmployeeConflict(CatalogWriteConflict conflict) => conflict switch
    {
        CatalogWriteConflict.EmployeeUserAlreadyLinked => Error.Conflict("Employee.UserAlreadyLinked", "This user is already linked to an employee."),
        CatalogWriteConflict.EmployeeUserNotFound => Error.Conflict("Employee.UserNotFound", "The selected user does not exist."),
        _ => CatalogErrors.DuplicateCode("Employee.DuplicateCode", "An employee with this code already exists."),
    };
}

internal sealed class CustomerFeatureHandlers :
    IRequestHandler<UpdateCustomerCommand, ErrorOr<CustomerDto>>,
    IRequestHandler<SetCustomerActiveCommand, ErrorOr<UnitResponse>>,
    IRequestHandler<ListCustomersQuery, ErrorOr<PagedResult<CustomerDto>>>,
    IRequestHandler<GetCustomerByIdQuery, ErrorOr<CustomerDto>>,
    IRequestHandler<LookupCustomersQuery, ErrorOr<IReadOnlyList<CatalogLookupDto>>>
{
#if VPS06B_MEDIATOR
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<CustomerDto>> IRequestHandler<UpdateCustomerCommand, ErrorOr<CustomerDto>>.Handle(UpdateCustomerCommand message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<CustomerDto>>(Handle(message, cancellationToken));
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<UnitResponse>> IRequestHandler<SetCustomerActiveCommand, ErrorOr<UnitResponse>>.Handle(SetCustomerActiveCommand message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<UnitResponse>>(Handle(message, cancellationToken));
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<PagedResult<CustomerDto>>> IRequestHandler<ListCustomersQuery, ErrorOr<PagedResult<CustomerDto>>>.Handle(ListCustomersQuery message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<PagedResult<CustomerDto>>>(Handle(message, cancellationToken));
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<CustomerDto>> IRequestHandler<GetCustomerByIdQuery, ErrorOr<CustomerDto>>.Handle(GetCustomerByIdQuery message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<CustomerDto>>(Handle(message, cancellationToken));
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<IReadOnlyList<CatalogLookupDto>>> IRequestHandler<LookupCustomersQuery, ErrorOr<IReadOnlyList<CatalogLookupDto>>>.Handle(LookupCustomersQuery message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<IReadOnlyList<CatalogLookupDto>>>(Handle(message, cancellationToken));
#endif

    private readonly IUnitOfWorkFactory _factory;
    private readonly IUtcClock _clock;
    private readonly ICustomerQueryService _queries;

    public CustomerFeatureHandlers(IUnitOfWorkFactory factory, IUtcClock clock, ICustomerQueryService queries)
    { _factory = factory; _clock = clock; _queries = queries; }

    public async Task<ErrorOr<CustomerDto>> Handle(UpdateCustomerCommand command, CancellationToken cancellationToken)
    {
        var entity = new Customer { Id = command.Id, RowVersion = command.ExpectedRowVersion, Code = command.Request.Code, Name = command.Request.Name, Address = command.Request.Address, Phone = command.Request.Phone, TaxCode = command.Request.TaxCode, UpdatedAtUtc = _clock.UtcNow, UpdatedByUserId = command.AuthorizedUserId };
        using var uow = await _factory.CreateAsync(cancellationToken).ConfigureAwait(false);
        uow.BeginTransaction();
        try
        {
            await MasterWriteJournal.AdmitAsync(uow, command.Operation, command.AuthorizedUserId, cancellationToken).ConfigureAwait(false);
            var persisted = await uow.Repository<ICatalogWriteRepository>().UpdateCustomerAsync(entity, cancellationToken).ConfigureAwait(false);
            if (persisted == null)
                return Error.NotFound("Customer.NotFound", "The customer was not found.");
            var response = new CustomerDto(persisted.Id, persisted.Code, persisted.Name, persisted.Address, persisted.Phone, persisted.TaxCode, persisted.IsActive) { RowVersion = CatalogRowVersion.EncodeOptional(persisted.RowVersion) };
            await MasterWriteJournal.CompleteAsync(uow, command.Operation, command.AuthorizedUserId, persisted.Id, cancellationToken).ConfigureAwait(false);
            uow.Commit();
            return response;
        }
        catch (CatalogWriteConflictException conflict) when (conflict.Conflict == CatalogWriteConflict.ConcurrencyConflict)
        {
            await MasterWriteJournal.CompleteCatalogConflictAsync(uow, command.Operation,
                command.AuthorizedUserId, command.ExpectedRowVersion, conflict.CertifiedStale, cancellationToken).ConfigureAwait(false);
            return CatalogErrors.ConcurrencyConflict();
        }
        catch (CatalogWriteConflictException)
        { return CatalogErrors.DuplicateCode("Customer.DuplicateCode", "A customer with this code already exists."); }
    }

    public async Task<ErrorOr<UnitResponse>> Handle(SetCustomerActiveCommand command, CancellationToken cancellationToken)
    {
        var authorizedUserId = command.AuthorizedUserId;
        using var uow = await _factory.CreateAsync(cancellationToken).ConfigureAwait(false);
        uow.BeginTransaction();
        await MasterWriteJournal.AdmitAsync(uow, command.Operation, authorizedUserId, cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await CatalogVersionedActive.SetCustomerActiveAsync(uow.Repository<ICatalogWriteRepository>(), command.Id,
                command.IsActive, _clock.UtcNow, authorizedUserId, command.ExpectedRowVersion, cancellationToken).ConfigureAwait(false))
                return Error.NotFound("Customer.NotFound", "The customer was not found.");
        }
        catch (CatalogWriteConflictException exception) when (exception.Conflict == CatalogWriteConflict.ConcurrencyConflict)
        {
            await MasterWriteJournal.CompleteCatalogConflictAsync(uow, command.Operation,
                command.AuthorizedUserId, command.ExpectedRowVersion, exception.CertifiedStale, cancellationToken).ConfigureAwait(false);
            return CatalogErrors.ConcurrencyConflict();
        }
        await MasterWriteJournal.CompleteAsync(uow, command.Operation, authorizedUserId, command.Id, cancellationToken).ConfigureAwait(false);
        uow.Commit();
        return UnitResponse.Value;
    }

    public async Task<ErrorOr<PagedResult<CustomerDto>>> Handle(ListCustomersQuery query, CancellationToken cancellationToken) =>
        await _queries.ListAsync(query.Request, cancellationToken).ConfigureAwait(false);

    public async Task<ErrorOr<CustomerDto>> Handle(GetCustomerByIdQuery query, CancellationToken cancellationToken)
    {
        var value = await _queries.GetByIdAsync(query.Id, cancellationToken).ConfigureAwait(false);
        if (value == null) return Error.NotFound("Customer.NotFound", "The customer was not found.");
        return value;
    }

    public async Task<ErrorOr<IReadOnlyList<CatalogLookupDto>>> Handle(LookupCustomersQuery query, CancellationToken cancellationToken) =>
        ErrorOrFactory.From<IReadOnlyList<CatalogLookupDto>>(await _queries.LookupAsync(query.Request, cancellationToken).ConfigureAwait(false));
}
