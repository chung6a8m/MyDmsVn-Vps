using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using MyDmsVn.Contracts;

namespace MyDmsVn.Desktop.Application
{
    public sealed class ProductCatalogViewModel : CatalogViewModel<ProductDto>
    {
        private readonly IProductApiClient _client;
        private string _code = string.Empty;
        private string _name = string.Empty;
        private string _unit = string.Empty;

        public ProductCatalogViewModel(IProductApiClient client, IMessenger messenger, IUiDispatcher dispatcher, IDesktopNotificationService notifications, IAsyncDelay delay, TimeSpan? debounceInterval = null, IDesktopExceptionReporter? exceptionReporter = null)
            : base(CatalogKind.Product, messenger, dispatcher, notifications, delay, debounceInterval, exceptionReporter)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            InitializeAcceptedEditor();
        }

        public string Code { get => _code; set => SetProperty(ref _code, value ?? string.Empty); }
        public string Name { get => _name; set => SetProperty(ref _name, value ?? string.Empty); }
        public string Unit { get => _unit; set => SetProperty(ref _unit, value ?? string.Empty); }

        protected override Task<ApiResponse<PagedResult<ProductDto>>> ListAsync(CatalogListRequest request, CancellationToken cancellationToken) => _client.ListAsync(request, cancellationToken);
        protected override Task<ApiResponse<ProductDto>> GetAsync(int id, CancellationToken cancellationToken) => _client.GetAsync(id, cancellationToken);
        protected override Task<ApiResponse<ProductDto>> CreateAsync(CancellationToken cancellationToken) => _client.CreateAsync(new SaveProductRequest(Code, Name, Unit), cancellationToken);
        protected override Task<ApiResponse<ProductDto>> UpdateAsync(int id, CancellationToken cancellationToken) => (EditorRowVersion != null && _client is IVersionedCatalogApiClient<ProductDto, SaveProductRequest> versioned
                ? versioned.UpdateVersionedAsync(id, new SaveProductRequest(Code, Name, Unit), EditorRowVersion, cancellationToken)
                : _client.UpdateAsync(id, new SaveProductRequest(Code, Name, Unit), cancellationToken));
        protected override Task<ApiResponse<UnitResponse>> SetActiveCoreAsync(int id, bool isActive, CancellationToken cancellationToken) => ActiveRowVersion != null && _client is IVersionedCatalogApiClient<ProductDto, SaveProductRequest> versioned
            ? versioned.SetActiveVersionedAsync(id, isActive, ActiveRowVersion, cancellationToken)
            : _client.SetActiveAsync(id, isActive, cancellationToken);
        protected override int GetId(ProductDto item) => item.Id;
        protected override ProductDto WithActiveStatus(ProductDto item, bool isActive) => new ProductDto(item.Id, item.Code, item.Name, item.Unit, isActive);
        protected override void PopulateEditor(ProductDto item) { Code = item.Code; Name = item.Name; Unit = item.Unit; }
        protected override void ClearEditor() { Code = string.Empty; Name = string.Empty; Unit = string.Empty; }
        protected override IReadOnlyDictionary<string, string> CaptureEditorFields() =>
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [nameof(Code)] = Code, [nameof(Name)] = Name, [nameof(Unit)] = Unit,
            };
        protected override IReadOnlyDictionary<string, string> CaptureAcceptedFields(ProductDto item) =>
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [nameof(Code)] = item.Code, [nameof(Name)] = item.Name, [nameof(Unit)] = item.Unit,
            };
    }
}
