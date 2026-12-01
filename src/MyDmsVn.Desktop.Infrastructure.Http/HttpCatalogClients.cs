using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MyDmsVn.Contracts;
using MyDmsVn.Desktop.Application;

namespace MyDmsVn.Desktop.Infrastructure.Http
{
    public abstract class HttpCatalogClientBase<TDto, TSave> : IVersionedCatalogApiClient<TDto, TSave>
    {
        private readonly HttpDesktopTransport _transport;
        private readonly HttpDesktopOperations _operations;
        private readonly string _route;
        private readonly string _kind;

        protected HttpCatalogClientBase(HttpDesktopTransport transport,
            HttpDesktopOperations operations, string plural)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _operations = operations ?? throw new ArgumentNullException(nameof(operations));
            _route = "/api/v1/catalog/" + plural;
            _kind = "Catalog." + plural;
        }

        protected Task<ApiResponse<PagedResult<TDto>>> List(CatalogListRequest request, CancellationToken token) =>
            _transport.SendAsync<PagedResult<TDto>>(HttpMethod.Get,
                _route + HttpDesktopWire.CatalogList(request), null, token);

        protected Task<ApiResponse<TDto>> Get(int id, CancellationToken token) =>
            _transport.SendAsync<TDto>(HttpMethod.Get, _route + "/" +
                id.ToString(CultureInfo.InvariantCulture), null, token);

        protected Task<ApiResponse<TDto>> Create(TSave request, CancellationToken token) =>
            _operations.SendCatalogAsync<TDto>(_kind + ".Create", null,
                HttpMethod.Post, _route, request!, request!, token);

        protected Task<ApiResponse<TDto>> Update(int id, TSave request, CancellationToken token) =>
            _operations.SendCatalogAsync<TDto>(_kind + ".Update", id,
                HttpMethod.Put, _route + "/" + id.ToString(CultureInfo.InvariantCulture),
                request!, request!, token);

        protected Task<ApiResponse<UnitResponse>> SetActive(int id, bool isActive, CancellationToken token) =>
            _operations.SendCatalogAsync<UnitResponse>(_kind + ".SetActive", id,
                HttpMethod.Put, _route + "/" + id.ToString(CultureInfo.InvariantCulture) + "/active",
                new { isActive }, isActive, token);

        public Task<ApiResponse<TDto>> UpdateVersionedAsync(int id, TSave request, string expectedRowVersion, CancellationToken token) =>
            _operations.SendCatalogAsync<TDto>(_kind + ".Update", id, HttpMethod.Put,
                _route + "/" + id.ToString(CultureInfo.InvariantCulture), request!, request!, token, expectedRowVersion);

        public Task<ApiResponse<UnitResponse>> SetActiveVersionedAsync(int id, bool isActive, string expectedRowVersion, CancellationToken token) =>
            _operations.SendCatalogAsync<UnitResponse>(_kind + ".SetActive", id, HttpMethod.Put,
                _route + "/" + id.ToString(CultureInfo.InvariantCulture) + "/active",
                new { isActive }, isActive, token, expectedRowVersion);

        protected Task<ApiResponse<IReadOnlyList<CatalogLookupDto>>> Lookup(CatalogLookupRequest request, CancellationToken token) =>
            _transport.SendAsync<IReadOnlyList<CatalogLookupDto>>(HttpMethod.Get,
                _route + "/lookup" + HttpDesktopWire.Lookup(request), null, token);
    }

    public sealed class HttpProductApiClient : HttpCatalogClientBase<ProductDto, SaveProductRequest>, IProductApiClient
    {
        public HttpProductApiClient(HttpDesktopTransport transport, HttpDesktopOperations operations)
            : base(transport, operations, "products") { }
        public Task<ApiResponse<PagedResult<ProductDto>>> ListAsync(CatalogListRequest request, CancellationToken token) => List(request, token);
        public Task<ApiResponse<ProductDto>> GetAsync(int id, CancellationToken token) => Get(id, token);
        public Task<ApiResponse<ProductDto>> CreateAsync(SaveProductRequest request, CancellationToken token) => Create(request, token);
        public Task<ApiResponse<ProductDto>> UpdateAsync(int id, SaveProductRequest request, CancellationToken token) => Update(id, request, token);
        public Task<ApiResponse<UnitResponse>> SetActiveAsync(int id, bool isActive, CancellationToken token) => SetActive(id, isActive, token);
        public Task<ApiResponse<IReadOnlyList<CatalogLookupDto>>> LookupAsync(CatalogLookupRequest request, CancellationToken token) => Lookup(request, token);
    }

    public sealed class HttpWarehouseApiClient : HttpCatalogClientBase<WarehouseDto, SaveWarehouseRequest>, IWarehouseApiClient
    {
        public HttpWarehouseApiClient(HttpDesktopTransport transport, HttpDesktopOperations operations)
            : base(transport, operations, "warehouses") { }
        public Task<ApiResponse<PagedResult<WarehouseDto>>> ListAsync(CatalogListRequest request, CancellationToken token) => List(request, token);
        public Task<ApiResponse<WarehouseDto>> GetAsync(int id, CancellationToken token) => Get(id, token);
        public Task<ApiResponse<WarehouseDto>> CreateAsync(SaveWarehouseRequest request, CancellationToken token) => Create(request, token);
        public Task<ApiResponse<WarehouseDto>> UpdateAsync(int id, SaveWarehouseRequest request, CancellationToken token) => Update(id, request, token);
        public Task<ApiResponse<UnitResponse>> SetActiveAsync(int id, bool isActive, CancellationToken token) => SetActive(id, isActive, token);
        public Task<ApiResponse<IReadOnlyList<CatalogLookupDto>>> LookupAsync(CatalogLookupRequest request, CancellationToken token) => Lookup(request, token);
    }

    public sealed class HttpEmployeeApiClient : HttpCatalogClientBase<EmployeeDto, SaveEmployeeRequest>, IEmployeeApiClient
    {
        public HttpEmployeeApiClient(HttpDesktopTransport transport, HttpDesktopOperations operations)
            : base(transport, operations, "employees") { }
        public Task<ApiResponse<PagedResult<EmployeeDto>>> ListAsync(CatalogListRequest request, CancellationToken token) => List(request, token);
        public Task<ApiResponse<EmployeeDto>> GetAsync(int id, CancellationToken token) => Get(id, token);
        public Task<ApiResponse<EmployeeDto>> CreateAsync(SaveEmployeeRequest request, CancellationToken token) => Create(request, token);
        public Task<ApiResponse<EmployeeDto>> UpdateAsync(int id, SaveEmployeeRequest request, CancellationToken token) => Update(id, request, token);
        public Task<ApiResponse<UnitResponse>> SetActiveAsync(int id, bool isActive, CancellationToken token) => SetActive(id, isActive, token);
        public Task<ApiResponse<IReadOnlyList<CatalogLookupDto>>> LookupAsync(CatalogLookupRequest request, CancellationToken token) => Lookup(request, token);
    }

    public sealed class HttpCustomerApiClient : HttpCatalogClientBase<CustomerDto, SaveCustomerRequest>, ICustomerApiClient
    {
        public HttpCustomerApiClient(HttpDesktopTransport transport, HttpDesktopOperations operations)
            : base(transport, operations, "customers") { }
        public Task<ApiResponse<PagedResult<CustomerDto>>> ListAsync(CatalogListRequest request, CancellationToken token) => List(request, token);
        public Task<ApiResponse<CustomerDto>> GetAsync(int id, CancellationToken token) => Get(id, token);
        public Task<ApiResponse<CustomerDto>> CreateAsync(SaveCustomerRequest request, CancellationToken token) => Create(request, token);
        public Task<ApiResponse<CustomerDto>> UpdateAsync(int id, SaveCustomerRequest request, CancellationToken token) => Update(id, request, token);
        public Task<ApiResponse<UnitResponse>> SetActiveAsync(int id, bool isActive, CancellationToken token) => SetActive(id, isActive, token);
        public Task<ApiResponse<IReadOnlyList<CatalogLookupDto>>> LookupAsync(CatalogLookupRequest request, CancellationToken token) => Lookup(request, token);
    }
}
