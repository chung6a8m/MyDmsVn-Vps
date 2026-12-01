using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using MyDmsVn.Contracts;

namespace MyDmsVn.Desktop.Application
{
    public abstract class CatalogViewModel<TDto> : DesktopViewModelBase, IDisposable
    {
        public static readonly TimeSpan DefaultDebounceInterval = TimeSpan.FromMilliseconds(300);

        private readonly WorkspaceFeedbackNotificationService? _feedback;
        private Task WithFeedback(string key, WorkspaceOperationKind kind, Func<Task> action)
        {
            if (kind == WorkspaceOperationKind.Write && IsBusy)
                return Task.FromException(new InvalidOperationException("Another operation is already running."));
            return _feedback == null ? action() : _feedback.RunAsync(key, kind, action);
        }
        private readonly object _sync = new object();
        private readonly IUiDispatcher _dispatcher;
        private readonly DebouncedAsyncAction _searchReload;
        private readonly DebouncedAsyncAction _messageReload;
        private readonly CancellationTokenSource _lifetimeCancellation =
            new CancellationTokenSource();
        private IReadOnlyList<TDto> _items = Array.Empty<TDto>();
        private CancellationTokenSource? _activeLoad;
        private CancellationTokenSource? _activeEditorLoad;
        private string? _search;
        private int _pageNumber = 1;
        private readonly int _pageSize = 25;
        private long _totalCount;
        private int? _selectedId;
        private TDto? _selectedItem;
        private bool _isLoading;
        private bool _isEditorLoading;
        private bool _disposed;
        private long _generation;
        private long _editorGeneration;
        private long _messageReloadGeneration;
        private bool _ignoreNextRelevantMessage;
        private Guid _editorIdentity = Guid.NewGuid();
        private long _editorRevision;
        private bool _projectingEditor;
        // Accepted edit baseline, never replaced by background list refresh.
        protected string? EditorRowVersion { get; private set; }
        private string? _activeRowVersion;
        protected string? ActiveRowVersion => _activeRowVersion;
        private bool _versionReloadRequired;
        public bool VersionReloadRequired => _versionReloadRequired;
        public void RequireRecoveredVersionReload(int id)
        {
            ThrowIfDisposed();
            if (SelectedId == id && EditorRowVersion != null) RequireVersionReload(true);
        }

        private void RequireVersionReload(bool required)
        {
            _versionReloadRequired = required;
            OnPropertyChanged(nameof(VersionReloadRequired));
        }
        private IReadOnlyDictionary<string, string> _acceptedFields =
            new Dictionary<string, string>(StringComparer.Ordinal);

        protected CatalogViewModel(
            CatalogKind kind,
            IMessenger messenger,
            IUiDispatcher dispatcher,
            IDesktopNotificationService notifications,
            IAsyncDelay delay,
            TimeSpan? debounceInterval = null,
            IDesktopExceptionReporter? exceptionReporter = null)
            : base(notifications, exceptionReporter)
        {
            _feedback = notifications as WorkspaceFeedbackNotificationService;
            Kind = kind;
            Messenger = messenger ?? throw new ArgumentNullException(nameof(messenger));
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            _searchReload = new DebouncedAsyncAction(
                delay ?? throw new ArgumentNullException(nameof(delay)),
                debounceInterval ?? DefaultDebounceInterval);
            _messageReload = new DebouncedAsyncAction(
                delay,
                debounceInterval ?? DefaultDebounceInterval);
            Messenger.Register<CatalogViewModel<TDto>, CatalogChangedMessage>(
                this,
                static (recipient, message) => recipient.Receive(message));
        }

        public CatalogKind Kind { get; }

        protected IMessenger Messenger { get; }

        public IReadOnlyList<TDto> Items
        {
            get => _items;
            private set
            {
                if (SetProperty(ref _items, value))
                {
                    IsEmpty = value.Count == 0;
                }
            }
        }

        public string? Search => _search;

        public int PageNumber
        {
            get => _pageNumber;
            private set => SetProperty(ref _pageNumber, value);
        }

        public int PageSize => _pageSize;

        public long TotalCount
        {
            get => _totalCount;
            private set => SetProperty(ref _totalCount, value);
        }

        public int? SelectedId
        {
            get => _selectedId;
            protected set => SetProperty(ref _selectedId, value);
        }

        // Loaded metadata for the inspector, independent of the current result page.
        // Raw editor fields remain separate, so a list refresh never overwrites an edit.
        public TDto? SelectedItem
        {
            get => _selectedItem;
            private set => SetProperty(ref _selectedItem, value);
        }

        public bool IsLoading
        {
            get => _isLoading;
            private set => SetProperty(ref _isLoading, value);
        }

        public bool IsEditorLoading
        {
            get => _isEditorLoading;
            private set => SetProperty(ref _isEditorLoading, value);
        }

        public long EditorRevision => _editorRevision;

        public bool IsDirty => _acceptedFields.Count != 0 &&
            !FieldsEqual(_acceptedFields, CaptureEditorFields());

        public CatalogEditSnapshot CaptureEditSnapshot()
        {
            ThrowIfDisposed();
            return new CatalogEditSnapshot(_editorIdentity, SelectedId, _editorRevision,
                IsDirty, _acceptedFields.ToDictionary(pair => pair.Key, pair => pair.Value,
                    StringComparer.Ordinal), EditorRowVersion);
        }

        public Task ActivateAsync(CancellationToken cancellationToken) =>
            RefreshAsync(cancellationToken);

        public Task SetSearch(string? search)
        {
            Task scheduled;
            var pageChanged = false;
            lock (_sync)
            {
                ThrowIfDisposed();
                CancelMessageReloadLocked();
                CancelListLoadLocked();
                _search = search;
                if (_pageNumber != 1)
                {
                    _pageNumber = 1;
                    pageChanged = true;
                }

                scheduled = _searchReload.Schedule(LoadAsync);
            }

            OnPropertyChanged(nameof(Search));
            if (pageChanged)
            {
                OnPropertyChanged(nameof(PageNumber));
            }

            return scheduled;
        }

        public Task RefreshAsync(CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                _searchReload.Cancel();
                CancelMessageReloadLocked();
                return LoadAsync(cancellationToken);
            }
        }

        public Task MoveToPageAsync(int pageNumber, CancellationToken cancellationToken)
        {
            if (pageNumber < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(pageNumber));
            }

            PageNumber = pageNumber;
            return RefreshAsync(cancellationToken);
        }

        public void BeginCreate()
        {
            ThrowIfDisposed();
            _feedback?.Scope.AdvanceDocument();
            CancelEditorLoad();
            _editorIdentity = Guid.NewGuid();
            SelectedId = null;
            SelectedItem = default;
            EditorRowVersion = null;
            RequireVersionReload(false);
            ResetValidation();
            _projectingEditor = true;
            try { ClearEditor(); }
            finally { _projectingEditor = false; }
            AcceptEditor();
        }

        public Task SaveAsync(CancellationToken cancellationToken) => WithFeedback("save", WorkspaceOperationKind.Write, () => SaveWithFeedbackAsync(cancellationToken));

        public async Task<WorkspaceSaveOutcome> SaveForCloseAsync(CancellationToken cancellationToken)
        {
            var snapshot = CaptureEditSnapshot();
            if (IsBusy)
                return new WorkspaceSaveOutcome(WorkspaceSaveStatus.Rejected,
                    snapshot.EditorIdentity, snapshot.Revision);
            WorkspaceSaveOutcome? result = null;
            await WithFeedback("save", WorkspaceOperationKind.Write, async () =>
            {
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, _lifetimeCancellation.Token))
                {
                    await ExecuteBusyAsync(async token =>
                    {
                        result = await SaveCoreAsync(token, snapshot).ConfigureAwait(false);
                    }, linked.Token, () => !IsDisposed()).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
            return result ?? new WorkspaceSaveOutcome(WorkspaceSaveStatus.CanceledBeforeMutation,
                snapshot.EditorIdentity, snapshot.Revision);
        }

        private async Task SaveWithFeedbackAsync(CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _lifetimeCancellation.Token))
            {
                await ExecuteBusyAsync(
                    async token => { await SaveCoreAsync(token, CaptureEditSnapshot()).ConfigureAwait(false); },
                    linked.Token,
                    () => !IsDisposed()).ConfigureAwait(false);
            }
        }

        public Task SetActiveAsync(int id, bool isActive, CancellationToken cancellationToken) =>
            WithFeedback("active", WorkspaceOperationKind.Write, () =>
            {
                // Capture the exact selected list row before the async boundary.
                _activeRowVersion = null;
                foreach (var item in Items)
                    if (GetId(item) == id)
                    { _activeRowVersion = item is ICatalogVersionedDto versioned ? versioned.RowVersion : null; break; }
                if (SelectedId == id) _activeRowVersion = EditorRowVersion;
                return SetActiveWithFeedbackAsync(id, isActive, cancellationToken);
            });

        private async Task SetActiveWithFeedbackAsync(
            int id,
            bool isActive,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _lifetimeCancellation.Token))
            {
                await ExecuteBusyAsync(
                    token => SetActiveCoreAndRefreshAsync(id, isActive, token),
                    linked.Token,
                    () => !IsDisposed()).ConfigureAwait(false);
            }
        }

        public Task SelectAsync(int id, CancellationToken cancellationToken)
        {
            _feedback?.Scope.AdvanceDocument();
            _editorIdentity = Guid.NewGuid();
            return WithFeedback("select", WorkspaceOperationKind.Query, () => SelectWithFeedbackAsync(id, cancellationToken));
        }

        private async Task SelectWithFeedbackAsync(int id, CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            CancellationTokenSource editorCancellation;
            long editorGeneration;
            lock (_sync)
            {
                _activeEditorLoad?.Cancel();
                editorCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    _lifetimeCancellation.Token);
                _activeEditorLoad = editorCancellation;
                editorGeneration = ++_editorGeneration;
            }

            try
            {
                await _dispatcher.InvokeAsync(
                    () =>
                    {
                        if (IsEditorCurrent(editorGeneration))
                        {
                            IsEditorLoading = true;
                        }
                    },
                    editorCancellation.Token).ConfigureAwait(false);
                var response = await GetAsync(id, editorCancellation.Token).ConfigureAwait(false);
                if (!IsEditorCurrent(editorGeneration))
                {
                    return;
                }

                await _dispatcher.InvokeAsync(
                    () =>
                    {
                        if (!IsEditorCurrent(editorGeneration))
                        {
                            return;
                        }

                        if (response.IsSuccess)
                        {
                            ResetValidation();
                            _editorIdentity = Guid.NewGuid();
                            SelectedId = GetId(response.Data!);
                            SelectedItem = response.Data;
                            EditorRowVersion = response.Data is ICatalogVersionedDto versioned ? versioned.RowVersion : null;
                            RequireVersionReload(false);
                            _projectingEditor = true;
                            try { PopulateEditor(response.Data!); }
                            finally { _projectingEditor = false; }
                            AcceptEditor();
                        }
                        else
                        {
                            ApplyApiError(response.Error!);
                        }
                    },
                    editorCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (editorCancellation.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                if (!editorCancellation.IsCancellationRequested && IsEditorCurrent(editorGeneration))
                {
                    await _dispatcher.InvokeAsync(
                        () =>
                        {
                            if (!editorCancellation.IsCancellationRequested &&
                                IsEditorCurrent(editorGeneration))
                            {
                                ApplyUnexpectedError(exception);
                            }
                        },
                        CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                var wasActiveEditorLoad = false;
                lock (_sync)
                {
                    if (ReferenceEquals(_activeEditorLoad, editorCancellation))
                    {
                        _activeEditorLoad = null;
                        wasActiveEditorLoad = true;
                    }
                }

                if (wasActiveEditorLoad)
                {
                    await _dispatcher.InvokeAsync(
                        () =>
                        {
                            if (IsEditorCurrent(editorGeneration))
                            {
                                IsEditorLoading = false;
                            }
                        },
                        CancellationToken.None).ConfigureAwait(false);
                }

                editorCancellation.Dispose();
            }
        }

        public void Cancel()
        {
            _searchReload.Cancel();
            CancelMessageReload();
            CancelListLoad();
            CancelEditorLoad();
            CancelBusyOperation();
        }

        public void Dispose()
        {
            CancellationTokenSource? activeLoad;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _generation++;
                activeLoad = _activeLoad;
                _activeLoad = null;
            }

            activeLoad?.Cancel();
            _lifetimeCancellation.Cancel();
            CancelEditorLoad();
            CancelBusyOperation();
            _searchReload.Dispose();
            _messageReload.Dispose();
            Messenger.UnregisterAll(this);
            _lifetimeCancellation.Dispose();
            _feedback?.Scope.Dispose();
        }

        protected abstract Task<ApiResponse<PagedResult<TDto>>> ListAsync(
            CatalogListRequest request,
            CancellationToken cancellationToken);

        protected abstract Task<ApiResponse<TDto>> GetAsync(
            int id,
            CancellationToken cancellationToken);

        protected abstract Task<ApiResponse<TDto>> CreateAsync(
            CancellationToken cancellationToken);

        protected abstract Task<ApiResponse<TDto>> UpdateAsync(
            int id,
            CancellationToken cancellationToken);

        protected abstract Task<ApiResponse<UnitResponse>> SetActiveCoreAsync(
            int id,
            bool isActive,
            CancellationToken cancellationToken);

        protected abstract int GetId(TDto item);
        protected abstract TDto WithActiveStatus(TDto item, bool isActive);

        protected abstract void PopulateEditor(TDto item);

        protected abstract void ClearEditor();

        protected abstract IReadOnlyDictionary<string, string> CaptureEditorFields();
        protected abstract IReadOnlyDictionary<string, string> CaptureAcceptedFields(TDto item);

        protected void InitializeAcceptedEditor() => AcceptEditor();

        private void AcceptEditor()
        {
            _acceptedFields = CaptureEditorFields().ToDictionary(pair => pair.Key,
                pair => pair.Value, StringComparer.Ordinal);
            OnPropertyChanged(nameof(IsDirty));
        }

        private static bool FieldsEqual(IReadOnlyDictionary<string, string> left,
            IReadOnlyDictionary<string, string> right)
        {
            if (left.Count != right.Count) return false;
            foreach (var pair in left)
                if (!right.TryGetValue(pair.Key, out var value) ||
                    !string.Equals(pair.Value, value, StringComparison.Ordinal)) return false;
            return true;
        }

        protected override void OnPropertyChanged(PropertyChangedEventArgs e)
        {
            if (!_projectingEditor && !string.IsNullOrEmpty(e.PropertyName) &&
                _acceptedFields.ContainsKey(e.PropertyName!))
            {
                _editorRevision++;
                base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(EditorRevision)));
                base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(IsDirty)));
            }
            if (!string.IsNullOrEmpty(e.PropertyName))
            {
                ClearFieldError(ApiJson.ResolvePropertyName(e.PropertyName!));
            }

            base.OnPropertyChanged(e);
        }

        private async Task<WorkspaceSaveOutcome> SaveCoreAsync(
            CancellationToken cancellationToken, CatalogEditSnapshot snapshot)
        {
            long editorGeneration;
            lock (_sync)
            {
                editorGeneration = _editorGeneration;
            }

            var mutationStarted = false;
            var saved = false;
            WorkspaceSaveOutcome Outcome(WorkspaceSaveStatus status, bool refreshFailed = false) =>
                new WorkspaceSaveOutcome(status, snapshot.EditorIdentity,
                    snapshot.Revision, refreshFailed);

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                var selectedId = snapshot.SelectedId;
                if (selectedId.HasValue && VersionReloadRequired)
                {
                    await _dispatcher.InvokeAsync(() => ApplyApiError(new ApiError(ApiStatusCode.Conflict,
                        CatalogRowVersion.ConflictCode, "Reload and review this record before saving.")),
                        CancellationToken.None).ConfigureAwait(false);
                    return Outcome(WorkspaceSaveStatus.Rejected);
                }
                if (snapshot.EditorIdentity != _editorIdentity || snapshot.Revision != _editorRevision ||
                    !string.Equals(snapshot.RowVersion, EditorRowVersion, StringComparison.Ordinal))
                    return Outcome(WorkspaceSaveStatus.Rejected);
                var operation = selectedId.HasValue
                    ? CatalogChangeOperation.Updated
                    : CatalogChangeOperation.Created;
                mutationStarted = true;
                var response = selectedId.HasValue
                    ? await UpdateAsync(selectedId.Value, cancellationToken).ConfigureAwait(false)
                    : await CreateAsync(cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccess)
                {
                    await _dispatcher.InvokeAsync(
                        () =>
                        {
                            if (IsEditorCurrent(editorGeneration))
                            {
                                if (response.Error!.Code == CatalogRowVersion.ConflictCode) RequireVersionReload(true);
                                ApplyApiError(response.Error!);
                            }
                        },
                        CancellationToken.None).ConfigureAwait(false);
                    return Outcome(response.Error?.Code == "Operation.OutcomeUnknown" ? WorkspaceSaveStatus.Unknown : WorkspaceSaveStatus.Rejected);
                }

                saved = true;
                var entityId = GetId(response.Data!);
                if (IsEditorCurrent(editorGeneration))
                {
                    await _dispatcher.InvokeAsync(
                        () =>
                        {
                            if (IsEditorCurrent(editorGeneration))
                            {
                                SelectedId = entityId;
                                SelectedItem = response.Data;
                                EditorRowVersion = response.Data is ICatalogVersionedDto versioned ? versioned.RowVersion : null;
                                _acceptedFields = CaptureAcceptedFields(response.Data!).ToDictionary(
                                    pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                                if (_editorIdentity == snapshot.EditorIdentity &&
                                    _editorRevision == snapshot.Revision)
                                {
                                    _projectingEditor = true;
                                    try { PopulateEditor(response.Data!); }
                                    finally { _projectingEditor = false; }
                                }
                                OnPropertyChanged(nameof(IsDirty));
                                PublishNotification(DesktopNotificationKind.Success, "Saved successfully.");
                            }
                        },
                    CancellationToken.None).ConfigureAwait(false);
                }
                if (!IsEditorCurrent(editorGeneration) || cancellationToken.IsCancellationRequested)
                    return Outcome(WorkspaceSaveStatus.Saved, refreshFailed: true);
                _ignoreNextRelevantMessage = true;
                Messenger.Send(new CatalogChangedMessage(Kind, entityId, operation));
                var refreshed = await RefreshAfterSaveAsync(cancellationToken).ConfigureAwait(false);
                if (!refreshed && IsEditorCurrent(editorGeneration))
                    await _dispatcher.InvokeAsync(() =>
                    {
                        if (IsEditorCurrent(editorGeneration))
                            PublishNotification(DesktopNotificationKind.Warning,
                                "Catalog item was saved, but the list could not be refreshed.");
                    }, CancellationToken.None).ConfigureAwait(false);
                return Outcome(WorkspaceSaveStatus.Saved, !refreshed);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Outcome(saved ? WorkspaceSaveStatus.Saved : mutationStarted
                    ? WorkspaceSaveStatus.Unknown : WorkspaceSaveStatus.CanceledBeforeMutation,
                    refreshFailed: saved);
            }
            catch (Exception exception)
            {
                if (cancellationToken.IsCancellationRequested || !IsEditorCurrent(editorGeneration))
                {
                    return Outcome(saved ? WorkspaceSaveStatus.Saved : WorkspaceSaveStatus.Unknown,
                        refreshFailed: saved);
                }

                await _dispatcher.InvokeAsync(
                    () =>
                    {
                        if (IsEditorCurrent(editorGeneration))
                        {
                            ApplyUnexpectedError(exception);
                        }
                    },
                    CancellationToken.None).ConfigureAwait(false);
                return Outcome(saved ? WorkspaceSaveStatus.Saved : WorkspaceSaveStatus.Unknown,
                    refreshFailed: saved);
            }
        }

        private async Task SetActiveCoreAndRefreshAsync(
            int id,
            bool isActive,
            CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (SelectedId == id && VersionReloadRequired)
                {
                    await _dispatcher.InvokeAsync(() => ApplyApiError(new ApiError(ApiStatusCode.Conflict,
                        CatalogRowVersion.ConflictCode, "Reload and review this record before changing its status.")),
                        CancellationToken.None).ConfigureAwait(false);
                    return;
                }
                var response = await SetActiveCoreAsync(id, isActive, cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!response.IsSuccess)
                {
                    await _dispatcher.InvokeAsync(
                        () =>
                        {
                            if (SelectedId == id && response.Error!.Code == CatalogRowVersion.ConflictCode) RequireVersionReload(true);
                            ApplyApiError(response.Error!);
                        },
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                await _dispatcher.InvokeAsync(
                    () =>
                    {
                        if (!IsDisposed())
                        {
                            PublishNotification(DesktopNotificationKind.Success,
                                isActive ? "Activated successfully." : "Deactivated successfully.");
                        }
                    },
                    cancellationToken).ConfigureAwait(false);
                _ignoreNextRelevantMessage = true;
                Messenger.Send(
                    new CatalogChangedMessage(
                        Kind,
                        id,
                        CatalogChangeOperation.ActiveStatusChanged));
                await _dispatcher.InvokeAsync(() =>
                {
                    if (SelectedId == id && SelectedItem != null)
                    {
                        SelectedItem = WithActiveStatus(SelectedItem, isActive);
                        if (EditorRowVersion != null) RequireVersionReload(true);
                    }
                }, cancellationToken).ConfigureAwait(false);
                await LoadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                if (cancellationToken.IsCancellationRequested || IsDisposed())
                {
                    return;
                }

                await _dispatcher.InvokeAsync(
                    () =>
                    {
                        if (!IsDisposed())
                        {
                            ApplyUnexpectedError(exception);
                        }
                    },
                    CancellationToken.None).ConfigureAwait(false);
            }
        }

        private Task LoadAsync(CancellationToken cancellationToken) =>
            WithFeedback("load", WorkspaceOperationKind.Query,
                async () => { await LoadWithFeedbackAsync(cancellationToken).ConfigureAwait(false); });

        private async Task<bool> RefreshAfterSaveAsync(CancellationToken cancellationToken)
        {
            var refreshed = false;
            await WithFeedback("load", WorkspaceOperationKind.Query,
                async () => refreshed = await LoadWithFeedbackAsync(cancellationToken)
                    .ConfigureAwait(false)).ConfigureAwait(false);
            return refreshed;
        }

        private async Task<bool> LoadWithFeedbackAsync(CancellationToken cancellationToken)
        {
            CancellationTokenSource loadCancellation;
            long generation;
            lock (_sync)
            {
                if (_disposed)
                {
                    return false;
                }

                _activeLoad?.Cancel();
                loadCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _activeLoad = loadCancellation;
                generation = ++_generation;
            }

            try
            {
                await _dispatcher.InvokeAsync(
                    () => IsLoading = true,
                    loadCancellation.Token).ConfigureAwait(false);
                var response = await ListAsync(
                    new CatalogListRequest(_search, PageNumber, PageSize, includeInactive: true),
                    loadCancellation.Token).ConfigureAwait(false);
                if (!IsCurrent(generation))
                {
                    return false;
                }

                await _dispatcher.InvokeAsync(
                    () => ApplyListResponse(response, generation),
                    loadCancellation.Token).ConfigureAwait(false);
                return response.IsSuccess;
            }
            catch (OperationCanceledException) when (loadCancellation.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception exception)
            {
                if (IsCurrent(generation))
                {
                    await _dispatcher.InvokeAsync(
                        () =>
                        {
                            if (IsCurrent(generation))
                            {
                                ApplyUnexpectedError(exception);
                            }
                        },
                        CancellationToken.None).ConfigureAwait(false);
                }
                return false;
            }
            finally
            {
                var wasActiveLoad = false;
                lock (_sync)
                {
                    if (ReferenceEquals(_activeLoad, loadCancellation))
                    {
                        _activeLoad = null;
                        wasActiveLoad = true;
                    }
                }

                if (wasActiveLoad)
                {
                    await _dispatcher.InvokeAsync(
                        () =>
                        {
                            if (!IsDisposed())
                            {
                                IsLoading = false;
                            }
                        },
                        CancellationToken.None).ConfigureAwait(false);
                }

                loadCancellation.Dispose();
            }
        }

        private void ApplyListResponse(ApiResponse<PagedResult<TDto>> response, long generation)
        {
            if (!IsCurrent(generation))
            {
                return;
            }

            if (response.IsSuccess)
            {
                Items = response.Data!.Items;
                if (SelectedId.HasValue)
                {
                    foreach (var item in Items)
                    {
                        if (GetId(item) == SelectedId.Value)
                        {
                            SelectedItem = item;
                            break;
                        }
                    }
                }
                TotalCount = response.Data.TotalCount;
            }
            else
            {
                Items = Array.Empty<TDto>();
                TotalCount = 0;
                ApplyApiError(response.Error!);
            }
        }

        private bool IsCurrent(long generation)
        {
            lock (_sync)
            {
                return !_disposed && _generation == generation;
            }
        }

        private bool IsEditorCurrent(long generation)
        {
            lock (_sync)
            {
                return !_disposed && _editorGeneration == generation;
            }
        }

        private bool IsDisposed()
        {
            lock (_sync)
            {
                return _disposed;
            }
        }

        private void CancelListLoad()
        {
            lock (_sync)
            {
                CancelListLoadLocked();
            }
        }

        private void CancelListLoadLocked()
        {
            _generation++;
            _activeLoad?.Cancel();
        }

        private void CancelEditorLoad()
        {
            lock (_sync)
            {
                _editorGeneration++;
                _activeEditorLoad?.Cancel();
                _activeEditorLoad = null;
                if (!_disposed)
                {
                    IsEditorLoading = false;
                }
            }
        }

        private void Receive(CatalogChangedMessage message)
        {
            if (message.CatalogKind != Kind)
            {
                return;
            }

            long messageReloadGeneration;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                if (_ignoreNextRelevantMessage)
                {
                    _ignoreNextRelevantMessage = false;
                    return;
                }

                _searchReload.Cancel();
                _messageReload.Cancel();
                messageReloadGeneration = ++_messageReloadGeneration;
                _generation++;
                _activeLoad?.Cancel();
            }

            _ = ScheduleMessageReloadAsync(messageReloadGeneration);
        }

        private async Task ScheduleMessageReloadAsync(long messageReloadGeneration)
        {
            try
            {
                Task scheduled = Task.CompletedTask;
                await _dispatcher.InvokeAsync(
                    () =>
                    {
                        lock (_sync)
                        {
                            if (!_disposed &&
                                _messageReloadGeneration == messageReloadGeneration)
                            {
                                scheduled = _messageReload.Schedule(LoadAsync);
                            }
                        }
                    },
                    _lifetimeCancellation.Token).ConfigureAwait(false);
                await scheduled.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void CancelMessageReload()
        {
            lock (_sync)
            {
                CancelMessageReloadLocked();
            }
        }

        private void CancelMessageReloadLocked()
        {
            _messageReloadGeneration++;
            _messageReload.Cancel();
        }

        protected void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(GetType().Name);
            }
        }
    }
}
