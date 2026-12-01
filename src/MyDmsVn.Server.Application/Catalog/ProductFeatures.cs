using System;
using System.Threading;
using System.Threading.Tasks;
using ErrorOr;
using FluentValidation;
#if VPS06B_MEDIATOR
using Mediator;
#else
using MediatR;
#endif
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Application.Operations;
using MyDmsVn.Server.Application.Persistence;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.Domain.Catalog;

namespace MyDmsVn.Server.Application.Catalog;

public sealed class CreateProductCommand : CatalogWriteCommand<ProductDto>
{
    public CreateProductCommand(SaveProductRequest request) =>
        Request = request ?? throw new ArgumentNullException(nameof(request));

    public SaveProductRequest Request { get; }

    public override string PermissionKey => PermissionKeys.CatalogProductsWrite;
}

public sealed class ListProductsQuery : ApplicationRequest<PagedResult<ProductDto>>, IAuthorizedRequest
{
    public ListProductsQuery(CatalogListRequest request) =>
        Request = request ?? throw new ArgumentNullException(nameof(request));

    public CatalogListRequest Request { get; }

    public string PermissionKey => PermissionKeys.CatalogProductsRead;
}

public sealed class UpdateProductCommand : CatalogWriteCommand<ProductDto>
{
    public UpdateProductCommand(int id, SaveProductRequest request)
    {
        Id = id;
        Request = request ?? throw new ArgumentNullException(nameof(request));
    }

    public int Id { get; }
    public SaveProductRequest Request { get; }
    public override string PermissionKey => PermissionKeys.CatalogProductsWrite;
}

public sealed class SetProductActiveCommand : CatalogWriteCommand<UnitResponse>
{
    public SetProductActiveCommand(int id, bool isActive)
    {
        Id = id;
        IsActive = isActive;
    }

    public int Id { get; }
    public bool IsActive { get; }
    public override string PermissionKey => PermissionKeys.CatalogProductsWrite;
}

public sealed class GetProductByIdQuery : ApplicationRequest<ProductDto>, IAuthorizedRequest
{
    public GetProductByIdQuery(int id) => Id = id;

    public int Id { get; }
    public string PermissionKey => PermissionKeys.CatalogProductsRead;
}

public sealed class LookupProductsQuery
    : ApplicationRequest<System.Collections.Generic.IReadOnlyList<CatalogLookupDto>>, IAuthorizedRequest
{
    public LookupProductsQuery(CatalogLookupRequest request) =>
        Request = request ?? throw new ArgumentNullException(nameof(request));

    public CatalogLookupRequest Request { get; }
    public string PermissionKey => PermissionKeys.CatalogProductsRead;
}

internal sealed class SaveProductRequestValidator : AbstractValidator<SaveProductRequest>
{
    public SaveProductRequestValidator()
    {
        RuleFor(request => request.Code)
            .Must(CatalogValidation.HasDisplayText)
            .WithErrorCode("Validation.Required")
            .MaximumLength(32)
            .WithErrorCode("Validation.MaximumLength")
            .Must(CatalogValidation.HasSupportedSearchCharacters)
            .WithErrorCode("Validation.InvalidCharacter");
        RuleFor(request => request.Name)
            .Must(CatalogValidation.HasDisplayText)
            .WithErrorCode("Validation.Required")
            .MaximumLength(256)
            .WithErrorCode("Validation.MaximumLength")
            .Must(CatalogValidation.HasSupportedSearchCharacters)
            .WithErrorCode("Validation.InvalidCharacter");
        RuleFor(request => request.Unit)
            .Must(CatalogValidation.HasDisplayText)
            .WithErrorCode("Validation.Required")
            .MaximumLength(32)
            .WithErrorCode("Validation.MaximumLength")
            .Must(CatalogValidation.HasSupportedSearchCharacters)
            .WithErrorCode("Validation.InvalidCharacter");
    }
}

internal sealed class CreateProductCommandValidator : AbstractValidator<CreateProductCommand>
{
    public CreateProductCommandValidator()
    {
        RuleFor(command => command.Request).SetValidator(new SaveProductRequestValidator());
    }
}

internal sealed class ListProductsQueryValidator : AbstractValidator<ListProductsQuery>
{
    public ListProductsQueryValidator()
    {
        RuleFor(query => query.Request.PageNumber)
            .GreaterThan(0)
            .WithErrorCode("Validation.GreaterThan");
        RuleFor(query => query.Request.PageSize)
            .InclusiveBetween(1, 200)
            .WithErrorCode("Validation.Range");
        RuleFor(query => query.Request.Search)
            .MaximumLength(CatalogValidation.MaximumSearchLength)
            .WithErrorCode("Validation.MaximumLength")
            .Must(CatalogValidation.HasSupportedSearchCharacters)
            .WithErrorCode("Validation.InvalidCharacter");
    }
}

internal sealed class UpdateProductCommandValidator : AbstractValidator<UpdateProductCommand>
{
    public UpdateProductCommandValidator()
    {
        RuleFor(command => command.Id).GreaterThan(0).WithErrorCode("Validation.GreaterThan");
        RuleFor(command => command.Request).SetValidator(new SaveProductRequestValidator());
    }
}

internal sealed class SetProductActiveCommandValidator : AbstractValidator<SetProductActiveCommand>
{
    public SetProductActiveCommandValidator() =>
        RuleFor(command => command.Id).GreaterThan(0).WithErrorCode("Validation.GreaterThan");
}

internal sealed class GetProductByIdQueryValidator : AbstractValidator<GetProductByIdQuery>
{
    public GetProductByIdQueryValidator() =>
        RuleFor(query => query.Id).GreaterThan(0).WithErrorCode("Validation.GreaterThan");
}

internal sealed class LookupProductsQueryValidator : AbstractValidator<LookupProductsQuery>
{
    public LookupProductsQueryValidator()
    {
        RuleFor(query => query.Request.Limit)
            .InclusiveBetween(1, 200)
            .WithErrorCode("Validation.Range");
        RuleFor(query => query.Request.Search)
            .MaximumLength(CatalogValidation.MaximumSearchLength)
            .WithErrorCode("Validation.MaximumLength")
            .Must(CatalogValidation.HasSupportedSearchCharacters)
            .WithErrorCode("Validation.InvalidCharacter");
    }
}

internal sealed class CreateProductCommandHandler
    : IRequestHandler<CreateProductCommand, ErrorOr<ProductDto>>
{
#if VPS06B_MEDIATOR
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<ProductDto>> IRequestHandler<CreateProductCommand, ErrorOr<ProductDto>>.Handle(CreateProductCommand message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<ProductDto>>(Handle(message, cancellationToken));
#endif

    private readonly IUnitOfWorkFactory _unitOfWorkFactory;

    public CreateProductCommandHandler(IUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = unitOfWorkFactory;
    }

    public async Task<ErrorOr<ProductDto>> Handle(
        CreateProductCommand command,
        CancellationToken cancellationToken)
    {
        var request = command.Request;
        var product = new Product
        {
            Code = request.Code,
            Name = request.Name,
            Unit = request.Unit,
            CreatedByUserId = command.AuthorizedUserId,
        };

        using var unitOfWork = await _unitOfWorkFactory
            .CreateAsync(cancellationToken)
            .ConfigureAwait(false);
        unitOfWork.BeginTransaction();
        try
        {
            await MasterWriteJournal.AdmitAsync(unitOfWork, command.Operation, command.AuthorizedUserId, cancellationToken).ConfigureAwait(false);
            product.Id = await unitOfWork.Repository<ICatalogWriteRepository>()
                .InsertProductAsync(product, cancellationToken)
                .ConfigureAwait(false);
            await MasterWriteJournal.CompleteAsync(unitOfWork, command.Operation, command.AuthorizedUserId, product.Id, cancellationToken).ConfigureAwait(false);
            unitOfWork.Commit();
        }
        catch (CatalogWriteConflictException exception)
            when (exception.Conflict == CatalogWriteConflict.DuplicateCode)
        {
            return CatalogErrors.DuplicateCode("Product.DuplicateCode", "A product with this code already exists.");
        }

        return new ProductDto(product.Id, product.Code, product.Name, product.Unit, product.IsActive) { RowVersion = CatalogRowVersion.EncodeOptional(product.RowVersion) };
    }
}

internal sealed class ListProductsQueryHandler
    : IRequestHandler<ListProductsQuery, ErrorOr<PagedResult<ProductDto>>>
{
#if VPS06B_MEDIATOR
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<PagedResult<ProductDto>>> IRequestHandler<ListProductsQuery, ErrorOr<PagedResult<ProductDto>>>.Handle(ListProductsQuery message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<PagedResult<ProductDto>>>(Handle(message, cancellationToken));
#endif

    private readonly IProductQueryService _queryService;

    public ListProductsQueryHandler(IProductQueryService queryService) =>
        _queryService = queryService;

    public async Task<ErrorOr<PagedResult<ProductDto>>> Handle(
        ListProductsQuery query,
        CancellationToken cancellationToken)
    {
        return await _queryService
            .ListAsync(query.Request, cancellationToken)
            .ConfigureAwait(false);
    }
}

internal sealed class UpdateProductCommandHandler
    : IRequestHandler<UpdateProductCommand, ErrorOr<ProductDto>>
{
#if VPS06B_MEDIATOR
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<ProductDto>> IRequestHandler<UpdateProductCommand, ErrorOr<ProductDto>>.Handle(UpdateProductCommand message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<ProductDto>>(Handle(message, cancellationToken));
#endif

    private readonly IUnitOfWorkFactory _unitOfWorkFactory;
    private readonly IUtcClock _clock;

    public UpdateProductCommandHandler(
        IUnitOfWorkFactory unitOfWorkFactory,
        IUtcClock clock)
    {
        _unitOfWorkFactory = unitOfWorkFactory;
        _clock = clock;
    }

    public async Task<ErrorOr<ProductDto>> Handle(
        UpdateProductCommand command,
        CancellationToken cancellationToken)
    {
        var product = new Product
        {
            Id = command.Id,
            RowVersion = command.ExpectedRowVersion,
            Code = command.Request.Code,
            Name = command.Request.Name,
            Unit = command.Request.Unit,
            UpdatedAtUtc = _clock.UtcNow,
            UpdatedByUserId = command.AuthorizedUserId,
        };

        using var unitOfWork = await _unitOfWorkFactory.CreateAsync(cancellationToken).ConfigureAwait(false);
        unitOfWork.BeginTransaction();
        try
        {
            await MasterWriteJournal.AdmitAsync(unitOfWork, command.Operation, command.AuthorizedUserId, cancellationToken).ConfigureAwait(false);
            var persisted = await unitOfWork.Repository<ICatalogWriteRepository>()
                .UpdateProductAsync(product, cancellationToken)
                .ConfigureAwait(false);
            if (persisted == null)
            {
                return Error.NotFound("Product.NotFound", "The product was not found.");
            }

            var response = new ProductDto(persisted.Id, persisted.Code, persisted.Name, persisted.Unit, persisted.IsActive) { RowVersion = CatalogRowVersion.EncodeOptional(persisted.RowVersion) };
            await MasterWriteJournal.CompleteAsync(unitOfWork, command.Operation, command.AuthorizedUserId, persisted.Id, cancellationToken).ConfigureAwait(false);
            unitOfWork.Commit();
            return response;
        }
        catch (CatalogWriteConflictException exception) when (exception.Conflict == CatalogWriteConflict.ConcurrencyConflict)
        {
            await MasterWriteJournal.CompleteCatalogConflictAsync(unitOfWork, command.Operation,
                command.AuthorizedUserId, command.ExpectedRowVersion, exception.CertifiedStale, cancellationToken).ConfigureAwait(false);
            return CatalogErrors.ConcurrencyConflict();
        }
        catch (CatalogWriteConflictException exception)
            when (exception.Conflict == CatalogWriteConflict.DuplicateCode)
        {
            return CatalogErrors.DuplicateCode("Product.DuplicateCode", "A product with this code already exists.");
        }

    }
}

internal sealed class SetProductActiveCommandHandler
    : IRequestHandler<SetProductActiveCommand, ErrorOr<UnitResponse>>
{
#if VPS06B_MEDIATOR
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<UnitResponse>> IRequestHandler<SetProductActiveCommand, ErrorOr<UnitResponse>>.Handle(SetProductActiveCommand message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<UnitResponse>>(Handle(message, cancellationToken));
#endif

    private readonly IUnitOfWorkFactory _unitOfWorkFactory;
    private readonly IUtcClock _clock;

    public SetProductActiveCommandHandler(
        IUnitOfWorkFactory unitOfWorkFactory,
        IUtcClock clock)
    {
        _unitOfWorkFactory = unitOfWorkFactory;
        _clock = clock;
    }

    public async Task<ErrorOr<UnitResponse>> Handle(
        SetProductActiveCommand command,
        CancellationToken cancellationToken)
    {
        var authorizedUserId = command.AuthorizedUserId;
        using var unitOfWork = await _unitOfWorkFactory.CreateAsync(cancellationToken).ConfigureAwait(false);
        unitOfWork.BeginTransaction();
        await MasterWriteJournal.AdmitAsync(unitOfWork, command.Operation, authorizedUserId, cancellationToken).ConfigureAwait(false);
        bool found;
        try
        {
            found = await CatalogVersionedActive.SetProductActiveAsync(unitOfWork.Repository<ICatalogWriteRepository>(),
                command.Id, command.IsActive, _clock.UtcNow, authorizedUserId, command.ExpectedRowVersion, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (CatalogWriteConflictException exception) when (exception.Conflict == CatalogWriteConflict.ConcurrencyConflict)
        {
            await MasterWriteJournal.CompleteCatalogConflictAsync(unitOfWork, command.Operation,
                command.AuthorizedUserId, command.ExpectedRowVersion, exception.CertifiedStale, cancellationToken).ConfigureAwait(false);
            return CatalogErrors.ConcurrencyConflict();
        }
        if (!found)
        {
            return Error.NotFound("Product.NotFound", "The product was not found.");
        }

        await MasterWriteJournal.CompleteAsync(unitOfWork, command.Operation, authorizedUserId, command.Id, cancellationToken).ConfigureAwait(false);
        unitOfWork.Commit();
        return UnitResponse.Value;
    }
}

internal sealed class GetProductByIdQueryHandler
    : IRequestHandler<GetProductByIdQuery, ErrorOr<ProductDto>>
{
#if VPS06B_MEDIATOR
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<ProductDto>> IRequestHandler<GetProductByIdQuery, ErrorOr<ProductDto>>.Handle(GetProductByIdQuery message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<ProductDto>>(Handle(message, cancellationToken));
#endif

    private readonly IProductQueryService _queryService;

    public GetProductByIdQueryHandler(IProductQueryService queryService) => _queryService = queryService;

    public async Task<ErrorOr<ProductDto>> Handle(
        GetProductByIdQuery query,
        CancellationToken cancellationToken)
    {
        var product = await _queryService.GetByIdAsync(query.Id, cancellationToken).ConfigureAwait(false);
        if (product == null)
        {
            return Error.NotFound("Product.NotFound", "The product was not found.");
        }

        return product;
    }
}

internal sealed class LookupProductsQueryHandler
    : IRequestHandler<LookupProductsQuery, ErrorOr<System.Collections.Generic.IReadOnlyList<CatalogLookupDto>>>
{
#if VPS06B_MEDIATOR
    // Retain the legacy Task implementation; expose native ValueTask for generated dispatch.
    ValueTask<ErrorOr<System.Collections.Generic.IReadOnlyList<CatalogLookupDto>>> IRequestHandler<LookupProductsQuery, ErrorOr<System.Collections.Generic.IReadOnlyList<CatalogLookupDto>>>.Handle(LookupProductsQuery message, CancellationToken cancellationToken)
        => new ValueTask<ErrorOr<System.Collections.Generic.IReadOnlyList<CatalogLookupDto>>>(Handle(message, cancellationToken));
#endif

    private readonly IProductQueryService _queryService;

    public LookupProductsQueryHandler(IProductQueryService queryService) => _queryService = queryService;

    public async Task<ErrorOr<System.Collections.Generic.IReadOnlyList<CatalogLookupDto>>> Handle(
        LookupProductsQuery query,
        CancellationToken cancellationToken)
    {
        var items = await _queryService.LookupAsync(query.Request, cancellationToken).ConfigureAwait(false);
        return ErrorOrFactory.From<System.Collections.Generic.IReadOnlyList<CatalogLookupDto>>(items);
    }
}
