using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MyDmsVn.Bootstrap5WinFormUI.Controls;
using MyDmsVn.Bootstrap5WinFormUI.Formatting;
using MyDmsVn.Contracts;
using MyDmsVn.Desktop.Application;
using MyDmsVn.Desktop.WinForms.Features.Security;
using Grid = MyDmsVn.Bootstrap5WinFormUI.Controls.BootstrapSourceGrid;

namespace MyDmsVn.Desktop.WinForms;

public interface ISalesReceiptControlFactory { Control Create(); }

public sealed partial class SalesReceiptControl : UserControl, IActivatableDesktopControl, ISalesCommandBufferAdmission, IWorkspaceCloseParticipant
{
    private readonly IDesktopSession _session;
    private readonly long _sessionVersion;
    private readonly IUiDispatcher _ui;
    private readonly IPermissionApiClient _permissions;
    private readonly IProductApiClient _productApi;
    private readonly Dictionary<Guid, long> _productSelections = new Dictionary<Guid, long>();
    private CancellationTokenSource _documentCancellation = new CancellationTokenSource();
    private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
    private readonly SalesReceiptListViewModel _list;
    private readonly SalesReceiptLinesGridAdapter _inline;
    private readonly List<LookupBinding> _lookups = new List<LookupBinding>();
    private readonly CatalogLookupViewModel _products;
    private readonly Panel _master = new Panel { Dock = DockStyle.Fill };
    private readonly BootstrapPanel _detail = new BootstrapPanel { Name = "SalesDetailSurface", SurfaceRole = BootstrapSurfaceRole.Surface, Dock = DockStyle.Fill, AutoScroll = true };
    private BootstrapBusyHost _masterBusyHost = null!;
    private BootstrapBusyHost _detailBusyHost = null!;
    private WorkspaceBusyBinder _masterBusyBinder = null!;
    private WorkspaceBusyBinder _detailBusyBinder = null!;
    private readonly Label _title = new Label { Name = "CompactHeading", AutoSize = true, Text = "Sales receipts" };
    private readonly Label _state = new Label { Name = "CompactSecondary", AutoSize = true };
    private readonly ErrorProvider _errors;
    private readonly int _uiThread;
    public WorkspaceFeedbackScope FeedbackScope { get; }
    private bool _applying;
    private bool _disposed;
    private bool _hasDetail;
    private bool _write;
    private bool _post;
    private bool _read;
    private bool _criteriaDirty;
    private string? _filterDateError;
    private string? _message;
    private long _boundary;
    private long _closeBufferRevision;
    private long _saveSubmittedBufferRevision;
    private long _permissionGeneration;
    private IReadOnlyList<SalesReceiptListRow>? _projectedItems;
    private IReadOnlyList<long> _saleIds = Array.Empty<long>();

    public SalesReceiptControl(ISalesReceiptApiClient api, IDesktopSession session, IUiDispatcher ui,
        ISalesReceiptPreviewCalculator calculator, Func<CatalogKind, CatalogLookupViewModel> lookupFactory,
        IPermissionApiClient permissions, IProductApiClient productApi)
        : this(api, session, ui, calculator, lookupFactory, permissions, productApi, null) { }

    public SalesReceiptControl(ISalesReceiptApiClient api, IDesktopSession session, IUiDispatcher ui,
        ISalesReceiptPreviewCalculator calculator, Func<CatalogKind, CatalogLookupViewModel> lookupFactory,
        IPermissionApiClient permissions, IProductApiClient productApi, SalesDraftRecovery? draftRecovery)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session)); _sessionVersion = session.Version;
        FeedbackScope = new WorkspaceFeedbackScope(_sessionVersion);
        _ui = ui ?? throw new ArgumentNullException(nameof(ui)); _permissions = permissions ?? throw new ArgumentNullException(nameof(permissions));
        _productApi = productApi ?? throw new ArgumentNullException(nameof(productApi));
        if (lookupFactory == null) throw new ArgumentNullException(nameof(lookupFactory));
        _uiThread = Thread.CurrentThread.ManagedThreadId;
        Editor = new SalesReceiptEditorViewModel(api, session, ui, calculator, this, draftRecovery);
        _list = new SalesReceiptListViewModel(api, session, ui);
        _products = lookupFactory(CatalogKind.Product);
        Dock = DockStyle.Fill; AutoScaleMode = AutoScaleMode.Dpi; Padding = new Padding(16);
        AutoScroll = true; AutoScrollMinSize = new Size(480, 0);
        CustomerLookup = BindLookup("Customer", lookupFactory(CatalogKind.Customer), false, option => Editor.SetCustomer(option.Id, option.DisplayName, option.IsAvailableForNewSelection));
        WarehouseLookup = BindLookup("Warehouse", lookupFactory(CatalogKind.Warehouse), false, option => Editor.SetWarehouse(option.Id, option.DisplayName, option.IsAvailableForNewSelection));
        EmployeeLookup = BindLookup("Employee", lookupFactory(CatalogKind.Employee), false, option => Editor.SetEmployee(option.Id, option.DisplayName, option.IsAvailableForNewSelection));
        CustomerFilterLookup = BindLookup("Filter by customer", lookupFactory(CatalogKind.Customer), true, null);
        WarehouseFilterLookup = BindLookup("Filter by warehouse", lookupFactory(CatalogKind.Warehouse), true, null);
        EmployeeFilterLookup = BindLookup("Filter by employee", lookupFactory(CatalogKind.Employee), true, null);
        ProductFilterLookup = BindLookup("Filter by product", lookupFactory(CatalogKind.Product), true, null);
        SaleDateEditor = new BootstrapDateInput
        {
            AccessibleName = "Sale date", Dock = DockStyle.Top,
            AccessibleDescription = "Type day, day/month or day/month/four-digit-year.",
            Profile = new DateInputProfile(false, DateTimePicker.MinimumDateTime, DateTimePicker.MaximumDateTime)
        };
        NoteEditor = new BootstrapTextBox { AccessibleName = "Note", Dock = DockStyle.Top };
        SearchBox = new BootstrapTextBox { AccessibleName = "Search sales receipts", Width = 220 };
        FromDateEditor = new BootstrapDateInput { AccessibleName = "From date", Width = 190,
            Profile = new DateInputProfile(true, DateTimePicker.MinimumDateTime, DateTimePicker.MaximumDateTime) };
        ToDateEditor = new BootstrapDateInput { AccessibleName = "To date", Width = 190,
            Profile = new DateInputProfile(true, DateTimePicker.MinimumDateTime, DateTimePicker.MaximumDateTime) };
        FromDateEditor.BeginEditSession(null); ToDateEditor.BeginEditSession(null);
        StatusFilter = new ComboBox { AccessibleName = "Filter by status", DropDownStyle = ComboBoxStyle.DropDownList, Width = 105 };
        StatusFilter.Items.AddRange(new object[] { "All", "Draft", "Posted" }); StatusFilter.SelectedIndex = 0;
        PageSizeEditor = new NumericUpDown { AccessibleName = "Page size", Minimum = 1, Maximum = 200, Value = 50, Width = 65 };
        ReceiptGrid = new ReceiptResultsGrid { AccessibleName = "Sales receipt results", Dock = DockStyle.Fill, CausesValidation = false };
        ((ReceiptResultsGrid)ReceiptGrid).ConfigureRowActions(row => row > 0 && row <= _saleIds.Count ? (object)_saleIds[row - 1] : null,
            row => row > 0 && row <= _saleIds.Count ? Convert.ToString(ReceiptGrid[row, 0].Value) ?? "" : "",
            row => { if (row > 0 && row <= _saleIds.Count) SetOperation(SelectReceiptAsync(_saleIds[row - 1], CancellationToken.None)); });
        ((ReceiptResultsGrid)ReceiptGrid).AdmitPointerNavigation = CanLeaveDetail;
        ReceiptGrid.SizeChanged += (_, __) => SizeListColumns();
        ReceiptGrid.FontChanged += (_, __) => SizeListColumns();
        ReceiptGrid.DoubleClick += (_, __) => OpenSelected();
        ReceiptGrid.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { OpenSelected(); e.Handled = true; } };
        LineGrid = new SalesReceiptLinesGrid { Dock = DockStyle.Fill, AccessibleName = "Sales receipt lines", CausesValidation = false };
        _inline = new SalesReceiptLinesGridAdapter((SalesReceiptLinesGrid)LineGrid, Editor, _products, () => WorkspaceMode == ReceiptWorkspaceMode.Detail && !Busy);
        LineGrid.Selection.FocusRowEntered += (_, __) => { if (!_applying && Current) { Editor.SelectLine(_inline.SelectedLine); ApplyState(); } };
        _inline.EditStateChanged += InlineChanged; _inline.LookupOperationStarted += SetOperation; _inline.ProductCommitted += ProductCommitted;
        _reviewDraft = Button("Retained draft", () => SetOperation(ReviewDraftAsync()));
        _checkpointTimer.Tick += (_, __) => { StageBuffers(); if (!Editor.FlushCheckpoint()) ApplyState(); };
        if (Editor.DurableDraftsEnabled) _checkpointTimer.Start();
        NewButton = Button("New", BeginNew);
        SaveButton = Button("Save", () => SetOperation(SaveAsync()));
        PostButton = Button("Post", () => SetOperation(PostAsync())); PostButton.Outline = false;
        ReloadButton = Button("Reload", () => SetOperation(ReloadAsync()));
        RefreshButton = Button("Refresh", () => SetOperation(RefreshAsync()));
        BackToReceiptsButton = Button("Back to sales", () => TryShowReceiptList());
        OpenCurrentReceiptButton = Button("Open current sale", () => TryShowReceiptDetail());
        AddLineButton = Button("Add line", () => { if (Editor.CanEdit && !Busy && _inline.TryFinishEdit(ReceiptEditIntent.AddLine)) Editor.AddLine(); });
        RemoveLineButton = Button("Remove line", () => { var row = _inline.SelectedLine; if (Editor.CanEdit && !Busy && row != null && _inline.TryFinishEdit(ReceiptEditIntent.RemoveLine)) Editor.RemoveLine(row); });
        FirstPageButton = Button("First", () => SetOperation(_list.FirstAsync(_lifetime.Token)));
        PreviousPageButton = Button("Previous", () => SetOperation(_list.PreviousAsync(_lifetime.Token)));
        NextPageButton = Button("Next", () => SetOperation(_list.NextAsync(_lifetime.Token)));
        ApplyFiltersButton = Button("Apply filters", () => SetOperation(ApplyFiltersAsync()));
        OutcomeSaleIdEditor = new TextBox { AccessibleName = "Reviewed saved sale ID", Width = 120 };
        ReviewCreateButton = Button("Review saved sale", () => { if (long.TryParse(OutcomeSaleIdEditor.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0) SetOperation(ReviewCreateAsync(id)); });
        TotalLabel = Summary("Sales total"); CostLabel = Summary("Posted total cost"); ProfitLabel = Summary("Posted gross profit");
        LineCostLabel = Summary("Selected line posted cost"); StockLabel = Summary("Stock availability");
        OperationStatusLabel = new BootstrapLabel { Name = "CompactSecondary", AutoSize = true, TextRole = BootstrapTextRole.Muted, AccessibleName = "Sales operation status" };
        ValidationSummaryButton = Button("Review validation", () => _inline.FocusFirstValidationError());
        ValidationSummaryButton.AccessibleName = "Review sales validation error";
        AppliedCriteriaLabel = new BootstrapLabel { TextRole = BootstrapTextRole.Muted, AutoSize = true, AccessibleName = "Applied sales filters" };
        _errors = new ErrorProvider { ContainerControl = this, BlinkStyle = ErrorBlinkStyle.NeverBlink };
        CreateLayout(); BusinessCompactAppearance.Apply(this);
        SaleDateEditor.ValueChanged += (_, __) => { if (!_applying && CanEditHeader && SaleDateEditor.Value.HasValue) Editor.SaleDate = SaleDateEditor.Value.Value; };
        SaleDateEditor.PendingTextChanged += (_, __) => { if (!_applying) { ++_closeBufferRevision; ApplyState(); } };
        NoteEditor.TextChanged += (_, __) => { if (!_applying && CanEditHeader) Editor.Note = NoteEditor.Text; };
        SearchBox.TextChanged += PendingFilterChanged; FromDateEditor.PendingTextChanged += PendingFilterChanged;
        ToDateEditor.PendingTextChanged += PendingFilterChanged; FromDateEditor.ValueChanged += PendingFilterChanged;
        ToDateEditor.ValueChanged += PendingFilterChanged; StatusFilter.SelectedValueChanged += PendingFilterChanged; PageSizeEditor.ValueChanged += PendingFilterChanged;
        Editor.PropertyChanged += StateChanged; _list.PropertyChanged += StateChanged; _session.SessionChanged += SessionChanged;
        ApplyState();
    }

    public SalesReceiptEditorViewModel Editor { get; }
    public Grid LineGrid { get; }
    public Grid ReceiptGrid { get; }
    public BootstrapLookupBox CustomerLookup { get; }
    public BootstrapLookupBox WarehouseLookup { get; }
    public BootstrapLookupBox EmployeeLookup { get; }
    public BootstrapLookupBox ProductLookup => _inline.ProductControl;
    public BootstrapDecimalInput QuantityEditor => _inline.QuantityControl;
    public BootstrapDecimalInput UnitPriceEditor => _inline.PriceControl;
    public BootstrapLookupBox CustomerFilterLookup { get; }
    public BootstrapLookupBox WarehouseFilterLookup { get; }
    public BootstrapLookupBox EmployeeFilterLookup { get; }
    public BootstrapLookupBox ProductFilterLookup { get; }
    public BootstrapDateInput SaleDateEditor { get; }
    public BootstrapTextBox NoteEditor { get; }
    public BootstrapTextBox SearchBox { get; }
    public BootstrapDateInput FromDateEditor { get; }
    public BootstrapDateInput ToDateEditor { get; }
    public ComboBox StatusFilter { get; }
    public NumericUpDown PageSizeEditor { get; }
    public BootstrapButton NewButton { get; }
    public BootstrapButton SaveButton { get; }
    public BootstrapButton PostButton { get; }
    public BootstrapButton ReloadButton { get; }
    public BootstrapButton RefreshButton { get; }
    public BootstrapButton BackToReceiptsButton { get; }
    public BootstrapButton OpenCurrentReceiptButton { get; }
    public BootstrapButton AddLineButton { get; }
    public BootstrapButton RemoveLineButton { get; }
    public BootstrapButton FirstPageButton { get; }
    public BootstrapButton PreviousPageButton { get; }
    public BootstrapButton NextPageButton { get; }
    public BootstrapButton ApplyFiltersButton { get; }
    public TextBox OutcomeSaleIdEditor { get; }
    public BootstrapButton ReviewCreateButton { get; }
    public Label TotalLabel { get; }
    public Label CostLabel { get; }
    public Label ProfitLabel { get; }
    public Label LineCostLabel { get; }
    public Label StockLabel { get; }
    public Label OperationStatusLabel { get; }
    public BootstrapButton ValidationSummaryButton { get; }
    public Label AppliedCriteriaLabel { get; }
    public Task LastOperation { get; private set; } = Task.CompletedTask;
    internal ReceiptWorkspaceMode WorkspaceMode { get; private set; } = ReceiptWorkspaceMode.List;
    private bool Current => !_disposed && _session.IsAuthenticated && _session.Version == _sessionVersion;
    private bool Busy => !Current || Editor.IsBusy || _list.IsBusy;
    internal bool CanRefreshPermissions => Current && !Busy;
    private bool CanEditHeader => Current && !Busy && WorkspaceMode == ReceiptWorkspaceMode.Detail && Editor.CanEdit;

    public async Task ActivateAsync(CancellationToken cancellationToken)
    {
        if (!Current || Busy) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var boundary = _boundary; var permissionRequest = ++_permissionGeneration;
        var read = await _permissions.CheckAsync("Sales.Receipts.Read", linked.Token);
        var write = await _permissions.CheckAsync("Sales.Receipts.Write", linked.Token);
        var post = await _permissions.CheckAsync("Sales.Receipts.Post", linked.Token);
        if (!Current || linked.IsCancellationRequested || boundary != _boundary || permissionRequest != _permissionGeneration) return;
        _read = read.IsSuccess && read.Data!.IsAllowed; _write = write.IsSuccess && write.Data!.IsAllowed; _post = post.IsSuccess && post.Data!.IsAllowed;
        if (!_read) { DenyProtectedState(); return; }
        if (!_write) { CloseDraftReview(); Editor.FlushCheckpoint(); }
        Editor.SetAccess(_read, _write, _post); _list.SetAccess(true);
        if (WorkspaceMode == ReceiptWorkspaceMode.List && _write && CanReviewHere)
            _draftAvailable = Editor.DurableDraftsEnabled ? Editor.ReadRetainedDraft() != null : Editor.HasSessionDraft;
        ApplyState();
        // Existing Detail activation refreshes permissions without admitting a document/query boundary.
        if (WorkspaceMode == ReceiptWorkspaceMode.Detail) return;
        await Task.WhenAll(_lookups.Select(binding => binding.ViewModel.ActivateAsync(linked.Token)).Concat(new[] { _products.ActivateAsync(linked.Token), _list.RefreshAsync(linked.Token) }));
    }
    public async Task SelectReceiptAsync(long id, CancellationToken token)
    {
        if (!_read || Busy || !CanLeaveDetail()) return;
        CancelBoundary(); _list.Select(id); await Editor.LoadAsync(id, token);
        if (!Current || Editor.SaleId != id || Editor.IsAccessDenied) return;
        BeginSaleDateSession();
        _hasDetail = true; WorkspaceMode = ReceiptWorkspaceMode.Detail; ApplyState();
    }
    public Task SaveAsync()
    {
        if (!Current || Busy) return Task.CompletedTask;
        var sink = FeedbackScope.Capture(FeedbackScope.BeginOperation("sale-save", WorkspaceOperationKind.Write));
        if (!_read || !_write || Editor.IsAccessDenied)
        {
            sink.Publish(new DesktopNotification(DesktopNotificationKind.Error, "Saving this sale is not permitted."));
            return Task.CompletedTask;
        }
        return Editor.SaveAsync(_lifetime.Token, sink);
    }
    internal WorkspaceCloseState CaptureCloseState()
    {
        StageBuffers(); Editor.FlushCheckpoint();
        var pending = WorkspaceMode == ReceiptWorkspaceMode.Detail &&
            (_inline.HasPendingDataEdit || SaleDateEditor.HasPendingEdit ||
             _lookups.Any(binding => !binding.Filter && binding.Control.HasPendingText));
        return new WorkspaceCloseState(Editor.EditorIdentity, Editor.EditRevision + _closeBufferRevision,
            WorkspaceMode == ReceiptWorkspaceMode.Detail && (Editor.IsDirty || pending),
            Editor.IsMutationBusy, Editor.RequiresCreateOutcomeReview || Editor.RequiresPostOutcomeReload,
            Current && WorkspaceMode == ReceiptWorkspaceMode.Detail && _read && _write && Editor.CanEdit && !Busy);
    }
    WorkspaceCloseState IWorkspaceCloseParticipant.CaptureCloseState() => CaptureCloseState();

    internal async Task<WorkspaceSaveOutcome> SaveForCloseAsync(CancellationToken token)
    {
        var before = CaptureCloseState();
        if (!before.CanSave || token.IsCancellationRequested)
            return new WorkspaceSaveOutcome(WorkspaceSaveStatus.CanceledBeforeMutation, before.EditorIdentity, before.Revision);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        _saveSubmittedBufferRevision = _closeBufferRevision;
        var sink = FeedbackScope.Capture(FeedbackScope.BeginOperation("sale-save", WorkspaceOperationKind.Write));
        // The VM's shared CommandAsync calls this control's TryCommitPendingEditsAsync
        // before it captures and dispatches the Save request.
        var outcome = await Editor.SaveForCloseAsync(linked.Token, sink);
        var submittedRevision = outcome.SubmittedRevision + _saveSubmittedBufferRevision;
        return new WorkspaceSaveOutcome(outcome.Status, outcome.EditorIdentity, submittedRevision, outcome.RefreshFailed);
    }
    Task<WorkspaceSaveOutcome> IWorkspaceCloseParticipant.SaveForCloseAsync(CancellationToken token) => SaveForCloseAsync(token);
    public Task PostAsync()
    {
        if (!Current || Busy) return Task.CompletedTask;
        var sink = FeedbackScope.Capture(FeedbackScope.BeginOperation("sale-post", WorkspaceOperationKind.Write));
        if (!_read || !_post || Editor.IsAccessDenied)
        {
            sink.Publish(new DesktopNotification(DesktopNotificationKind.Error, "Posting this sale is not permitted."));
            return Task.CompletedTask;
        }
        return Editor.PostAsync(_lifetime.Token, sink);
    }
    private async Task ReloadAsync()
    {
        if (Busy || Editor.RequiresCreateOutcomeReview) return;
        if (!Editor.RequiresPostOutcomeReload && !CanLeaveDetail()) return;
        var resolving = Editor.RequiresPostOutcomeReload;
        CancelBoundary(advanceDocument: false);
        var sink = FeedbackScope.Capture(FeedbackScope.BeginOperation("sale-reload", WorkspaceOperationKind.Query));
        await Editor.ReloadOutcomeAsync(_lifetime.Token);
        if (Current && !Editor.RequiresPostOutcomeReload && !Editor.IsAccessDenied && Editor.Error == null) BeginSaleDateSession();
        if (resolving && Current && !Editor.RequiresPostOutcomeReload && Editor.Error == null) sink.ClearActionable();
    }
    private async Task ReviewCreateAsync(long id)
    {
        if (!Current || Busy || !Editor.RequiresCreateOutcomeReview) return;
        var sink = FeedbackScope.Capture(FeedbackScope.BeginOperation("sale-create-review", WorkspaceOperationKind.Query));
        await Editor.ResolveCreateOutcomeAsync(id, _lifetime.Token);
        if (Current && !Editor.RequiresCreateOutcomeReview && !Editor.IsAccessDenied && Editor.Error == null) BeginSaleDateSession();
        if (Current && !Editor.RequiresCreateOutcomeReview && Editor.Error == null) sink.ClearActionable();
    }
    private Task RefreshAsync() => WorkspaceMode == ReceiptWorkspaceMode.Detail ? ReloadAsync() : _list.RefreshAsync(_lifetime.Token);
    public Task<bool> TryCommitPendingEditsAsync(SalesCommandIntent intent, CancellationToken token)
    {
        var result = false;
        return CommitOnUi();
        async Task<bool> CommitOnUi()
        {
            await _ui.InvokeAsync(() =>
            {
                if (!Current || Busy || !_read || Editor.IsAccessDenied || WorkspaceMode != ReceiptWorkspaceMode.Detail || token.IsCancellationRequested) return;
                if (_rawRestoreError != null) { ApplyState(); return; }
                var pending = _lookups.FirstOrDefault(binding => !binding.Filter && binding.Control.HasPendingText);
                if (pending != null) { _message = "Choose a current header lookup result or cancel the pending query."; pending.Control.Focus(); ApplyState(); return; }
                if (SaleDateEditor.HasPendingEdit && !SaleDateEditor.TryCommitPending())
                {
                    _message = "Enter a valid sale date (day/month/year).";
                    SaleDateEditor.ValidationState = BootstrapValidationState.Invalid;
                    ApplyState(); SaleDateEditor.Focus(); return;
                }
                SaleDateEditor.ValidationState = BootstrapValidationState.None;
                if (_message == "Enter a valid sale date (day/month/year).") _message = null;
                result = _inline.TryFinishEdit(intent == SalesCommandIntent.Save ? ReceiptEditIntent.Save : ReceiptEditIntent.Post);
                // The adapter owns inline validation and clears it on cancel/commit.
                // Do not overwrite independent operation feedback with a second error copy.
                if (!result) _inline.FocusActiveEdit();
                if (result) InvalidateProductRequests();
                if (result && intent == SalesCommandIntent.Save)
                {
                    _saveSubmittedBufferRevision = _closeBufferRevision;
                    _message = null;
                }
                ApplyState();
            }, token);
            return result;
        }
    }
    private bool CanLeaveDetail() => CanLeaveDetail(false);

    private bool CanLeaveDetail(bool cancelLookupQuery)
    {
        StageBuffers(); Editor.FlushCheckpoint();
        if (Busy || Editor.RequiresPostOutcomeReload || Editor.RequiresCreateOutcomeReview) return false;
        if (WorkspaceMode == ReceiptWorkspaceMode.List) return true;
        if (Editor.IsDirty || SaleDateEditor.HasPendingEdit || _inline.HasPendingDataEdit ||
            (!cancelLookupQuery && Editor.DurableDraftsEnabled && RawDirty))
        { _message = "Save or cancel changes before leaving the sale."; ApplyState(); if (SaleDateEditor.HasPendingEdit) SaleDateEditor.Focus(); return false; }
        return _inline.TryFinishEdit(ReceiptEditIntent.ReturnToList);
    }
    internal bool TryShowReceiptList()
    {
        if (!CanLeaveDetail(true)) return false;
        CancelBoundary(); WorkspaceMode = ReceiptWorkspaceMode.List;
        // Back completed: the header lookup canceled its query and the accepted document is clean.
        Editor.StageCheckpoint(_closeBufferRevision, false, _ => { });
        ApplyState(); return true;
    }
    internal bool TryShowReceiptDetail()
    {
        if (Busy || !_read || !_hasDetail || Editor.IsAccessDenied) return false;
        WorkspaceMode = ReceiptWorkspaceMode.Detail; ApplyState(); return true;
    }
    private void BeginNew()
    {
        if (!_write || !CanLeaveDetail()) return;
        CancelBoundary(); if (!Editor.NewDraft()) return;
        BeginSaleDateSession();
        _hasDetail = true; WorkspaceMode = ReceiptWorkspaceMode.Detail; ApplyState();
    }
    private void CancelBoundary(bool advanceDocument = true)
    {
        if (advanceDocument) { FeedbackScope.AdvanceDocument(); _inline.ResetValidationDocument(); }
        ++_boundary; InvalidateProductRequests();
        _inline.CancelActiveEdit(); _products.Cancel();
        foreach (var binding in _lookups) { binding.ViewModel.Cancel(); binding.Control.CancelPendingEdit(); }
        _message = null;
    }
    private void BeginSaleDateSession()
    {
        SaleDateEditor.BeginEditSession(Editor.SaleDate);
        SaleDateEditor.ValidationState = BootstrapValidationState.None;
    }
    private Task ApplyFiltersAsync()
    {
        if (Busy || !_read || _lookups.Any(binding => binding.Filter && binding.Control.HasPendingText)) return Task.CompletedTask;
        var from = FromDateEditor.TryParsePending();
        var to = ToDateEditor.TryParsePending();
        if (from.State != InputParseState.Valid || to.State != InputParseState.Valid)
        {
            FromDateEditor.ValidationState = from.State == InputParseState.Valid ? BootstrapValidationState.None : BootstrapValidationState.Invalid;
            ToDateEditor.ValidationState = to.State == InputParseState.Valid ? BootstrapValidationState.None : BootstrapValidationState.Invalid;
            _filterDateError = "Enter valid From and To dates before applying filters.";
            ApplyState();
            return Task.CompletedTask;
        }
        if (from.Value.HasValue && to.Value.HasValue && from.Value.Value > to.Value.Value)
        {
            FromDateEditor.ValidationState = ToDateEditor.ValidationState = BootstrapValidationState.Invalid;
            _filterDateError = "From date must not be after To date.";
            ApplyState();
            return Task.CompletedTask;
        }
        FromDateEditor.TryCommitPending(); ToDateEditor.TryCommitPending();
        FromDateEditor.ValidationState = ToDateEditor.ValidationState = BootstrapValidationState.None;
        _filterDateError = null;
        _criteriaDirty = false;
        return _list.SetCriteriaAsync(new SalesReceiptListRequest(FromDateEditor.Value,
            ToDateEditor.Value, Selected(CustomerFilterLookup), Selected(WarehouseFilterLookup), Selected(EmployeeFilterLookup),
            StatusFilter.SelectedIndex == 0 ? null : (string)StatusFilter.SelectedItem, Selected(ProductFilterLookup), SearchBox.Text, (int)PageSizeEditor.Value), _lifetime.Token);
    }
    private static int? Selected(BootstrapLookupBox lookup) => lookup.SelectedValue is int id && id > 0 ? id : (int?)null;
    private void OpenSelected()
    {
        var row = ReceiptGrid.Selection.ActivePosition.Row;
        if (row > 0 && row <= _saleIds.Count) SetOperation(SelectReceiptAsync(_saleIds[row - 1], CancellationToken.None));
    }
    private BootstrapLookupBox BindLookup(string name, CatalogLookupViewModel vm, bool filter, Action<CatalogLookupOption>? commit)
    {
        var lookup = new AccessibleLookupBox { AccessibleName = name, DisplayMember = nameof(CatalogLookupOption.DisplayName), ValueMember = nameof(CatalogLookupOption.Id), Width = 220, Dock = DockStyle.Top, SearchDebounceMilliseconds = 0 };
        lookup.SearchMembers.Add(nameof(CatalogLookupOption.DisplayName));
        var binding = new LookupBinding(lookup, vm, filter); _lookups.Add(binding);
        lookup.TextChanged += (_, __) => { if (!_applying && Current && !Busy && lookup.Enabled && (filter || CanEditHeader) && lookup.HasPendingText) { if (!filter) { ++_closeBufferRevision; StageBuffers(); } SetOperation(vm.SetSearch(lookup.Text)); } };
        lookup.SelectedValueChanged += (_, __) =>
        {
            if (_applying || !Current || Busy || !lookup.Enabled || lookup.HasPendingText) return;
            if (!filter && CanEditHeader && lookup.SelectedItem is CatalogLookupOption option && (option.IsAvailableForNewSelection || option.Id == vm.SelectedId))
            { commit!(option); vm.SetSelection(option.Id, option.DisplayName, option.IsAvailableForNewSelection); }
            else if (filter) { _criteriaDirty = true; ApplyState(); }
        };
        vm.PropertyChanged += StateChanged;
        return lookup;
    }
    private void SynchronizeLookup(BootstrapLookupBox lookup, int id, string? label, bool active)
    {
        var binding = _lookups.Single(item => item.Control == lookup);
        if (!binding.HasSnapshot || binding.BoundId != id || binding.BoundLabel != label || binding.BoundActive != active)
        {
            binding.HasSnapshot = true; binding.BoundId = id; binding.BoundLabel = label; binding.BoundActive = active;
            binding.ViewModel.SetSelection(id > 0 ? (int?)id : null, label, active);
        }
        lookup.DataSource = binding.ViewModel.Items.ToArray();
        var selection = id > 0 ? (int?)id : null;
        if (!Equals(lookup.SelectedValue, selection)) lookup.SelectValue(selection);
    }
    private void ApplyState()
    {
        if (_disposed || _applying) return;
        _applying = true;
        try
        {
            var detail = WorkspaceMode == ReceiptWorkspaceMode.Detail;
            if (detail && !_restoring) StageBuffers();
            _reviewDraft.Visible = _read && _write && CanReviewHere && (_draftAvailable || Editor.HasSubmittedCheckpoint);
            _masterBusyHost.Visible = !detail; _detailBusyHost.Visible = detail; _state.Visible = detail;
            var owner = _masterBusyBinder.CaptureOwner();
            _masterBusyBinder.Project(owner, Current && Busy && !detail, "Loading sales receipts…");
            _detailBusyBinder.Project(owner, Current && Busy && detail,
                Editor.IsMutationBusy ? "Saving sales receipt…" : "Loading sales receipt…");
            _title.Text = detail ? (Editor.SaleId > 0 ? Editor.SaleNumber : "New sale") : "Sales receipts";
            _state.Text = Editor.RequiresPostOutcomeReload ? "Reload required" : Editor.RequiresCreateOutcomeReview ? "Review Create outcome" : Busy ? "Working…" : Editor.IsDirty || _inline.HasPendingDataEdit || SaleDateEditor.HasPendingEdit ? "Unsaved changes" : Editor.SaleId > 0 ? "Saved · " + Editor.Status : "Not saved";
            BackToReceiptsButton.Visible = detail; OpenCurrentReceiptButton.Visible = !detail && _hasDetail;
            SaveButton.Visible = PostButton.Visible = ReloadButton.Visible = detail;
            SaveButton.Enabled = Editor.CanEdit && !Busy; PostButton.Enabled = _post && _read && !Editor.IsAccessDenied && !Busy && Editor.Status == "Draft" && !Editor.RequiresPostOutcomeReload && !Editor.RequiresCreateOutcomeReview;
            ReloadButton.Enabled = _read && !Busy && !Editor.RequiresCreateOutcomeReview;
            NewButton.Enabled = _write && _read && !Editor.IsAccessDenied && !Busy && !Editor.RequiresPostOutcomeReload && !Editor.RequiresCreateOutcomeReview;
            RefreshButton.Enabled = _read && !Busy;
            AddLineButton.Enabled = RemoveLineButton.Enabled = Editor.CanEdit && !Busy;
            foreach (var lookup in new[] { CustomerLookup, WarehouseLookup, EmployeeLookup }) lookup.Enabled = CanEditHeader;
            SaleDateEditor.Enabled = NoteEditor.Enabled = CanEditHeader;
            SearchBox.Enabled = FromDateEditor.Enabled = ToDateEditor.Enabled = StatusFilter.Enabled = PageSizeEditor.Enabled = _read && !Busy;
            OutcomeSaleIdEditor.Enabled = _read && !Busy;
            OpenCurrentReceiptButton.Enabled = _read && !Busy && _hasDetail && !Editor.IsAccessDenied;
            if (!_read || !Current)
            {
                if (SaleDateEditor.Value.HasValue || SaleDateEditor.HasPendingEdit) SaleDateEditor.ProjectAcceptedValue(null);
            }
            else if (SaleDateEditor.Value != Editor.SaleDate)
            {
                SaleDateEditor.ProjectAcceptedValue(Editor.SaleDate);
                SaleDateEditor.ValidationState = BootstrapValidationState.None;
            }
            NoteEditor.Text = Editor.Note ?? "";
            SynchronizeLookup(CustomerLookup, Editor.CustomerId, Editor.CustomerDisplayName, Editor.CustomerIsActive);
            SynchronizeLookup(WarehouseLookup, Editor.WarehouseId, Editor.WarehouseDisplayName, Editor.WarehouseIsActive);
            SynchronizeLookup(EmployeeLookup, Editor.EmployeeId, Editor.EmployeeDisplayName, Editor.EmployeeIsActive);
            foreach (var binding in _lookups.Where(item => item.Filter)) { binding.Control.Enabled = _read && !Busy; binding.Control.DataSource = binding.ViewModel.Items.Where(item => item.IsAvailableForNewSelection).ToArray(); }
            _inline.RefreshEditability();
            _inline.SetServerIssues(Editor.ValidationIssues);
            TotalLabel.Text = "Total: " + (Editor.TotalAmount.HasValue ? Money(Editor.TotalAmount) : "Invalid amount"); CostLabel.Text = "Posted cost: " + Money(Editor.TotalCost); ProfitLabel.Text = "Gross profit: " + Money(Editor.GrossProfit);
            var selected = _inline.SelectedLine;
            LineCostLabel.Text = "Selected line cost: " + Money(selected?.CostAmount) + " · Unit cost: " + (selected?.PostedUnitCost?.ToString("0.########") ?? "Not posted");
            StockLabel.Text = "Stock availability is checked at Post.";
            OutcomeSaleIdEditor.Visible = ReviewCreateButton.Visible = Editor.RequiresCreateOutcomeReview;
            ReviewCreateButton.Enabled = _read && !Busy;
            OperationStatusLabel.Text = _rawRestoreError ?? Editor.CheckpointWarning ?? _inline.EditError ?? _filterDateError ?? Editor.Error?.Message ?? _list.Error?.Message ?? _message ?? "Ready";
            OperationStatusLabel.AccessibleRole = _inline.EditError != null || _filterDateError != null || Editor.Error != null || _list.Error != null || _message != null
                ? AccessibleRole.Alert : AccessibleRole.StaticText;
            ((BootstrapLabel)OperationStatusLabel).TextRole = OperationStatusLabel.AccessibleRole == AccessibleRole.Alert
                ? BootstrapTextRole.Danger : BootstrapTextRole.Muted;
            var dateError = SaleDateEditor.ValidationState == BootstrapValidationState.Invalid
                ? "Enter a valid sale date (day/month/year)." : "";
            _errors.SetError(SaleDateEditor, dateError);
            SaleDateEditor.AccessibleDescription = dateError.Length == 0
                ? "Type day, day/month or day/month/four-digit-year." : dateError;
            foreach (var filterDate in new[] { FromDateEditor, ToDateEditor })
            {
                var filterError = filterDate.ValidationState == BootstrapValidationState.Invalid ? _filterDateError ?? "Enter a valid date." : "";
                _errors.SetError(filterDate, filterError);
                filterDate.AccessibleDescription = filterError.Length == 0
                    ? "Optional date. Clear the text to remove this filter." : filterError;
            }
            _errors.SetError(LineGrid, _inline.EditError ?? "");
            foreach (var input in new Control[] { ProductLookup, QuantityEditor, UnitPriceEditor }) _errors.SetError(input, "");
            if (_inline.ActiveValidationControl is Control activeInput)
                _errors.SetError(activeInput, _inline.ActiveValidationMessage);
            var validation = _inline.ValidationSummaryText;
            ValidationSummaryButton.Visible = detail && validation != null;
            ValidationSummaryButton.Enabled = detail && Current && !Busy && validation != null;
            ValidationSummaryButton.Text = validation ?? "Review validation";
            ValidationSummaryButton.AccessibleDescription = validation ?? "";
            AppliedCriteriaLabel.Text = _list.AppliedCriteria == null ? "No applied results" : !_criteriaDirty && ReferenceEquals(_list.AppliedCriteria, _list.PendingCriteria) ? "Applied filters · " + _list.Items.Count + " sales" : "Pending criteria · previous results retained";
            FirstPageButton.Enabled = _read && !Busy; PreviousPageButton.Enabled = !_criteriaDirty && _list.CanPrevious && !Busy; NextPageButton.Enabled = !_criteriaDirty && _list.CanNext && !Busy;
            ApplyFiltersButton.Enabled = _read && !Busy;
            if (!Current || Editor.IsAccessDenied)
            {
                foreach (var binding in _lookups) { binding.Control.DataSource = Array.Empty<CatalogLookupOption>(); binding.Control.CancelPendingEdit(); }
            }
            ProjectList();
        }
        finally { _applying = false; }
    }
    private static string Money(decimal? amount) => amount?.ToString("N4", CultureInfo.CurrentCulture) ?? "Not posted";
    private void ProjectList()
    {
        if (!_read || !Current || Editor.IsAccessDenied)
        {
            _projectedItems = null; _saleIds = Array.Empty<long>(); ReceiptGrid.Redim(0, 0); return;
        }
        if (ReferenceEquals(_projectedItems, _list.Items)) return;
        _projectedItems = _list.Items;
        var ids = _list.Items.Select(row => row.SaleId).ToArray();
        _saleIds = ids;
        ReceiptGrid.Redim(ids.Length + 1, 8); ReceiptGrid.FixedRows = 1;
        var headers = new[] { "Sale", "Date", "Customer", "Warehouse", "Employee", "Status", "Lines", "Total" };
        for (var c = 0; c < headers.Length; c++) { ReceiptGrid[0, c] = new SourceGrid.Cells.ColumnHeader(headers[c]); }
        SizeListColumns();
        for (var r = 0; r < ids.Length; r++)
        {
            var item = _list.Items[r]; var values = new object[] { item.SaleNumber, item.SaleDate.ToShortDateString(), item.CustomerDisplayName, item.WarehouseDisplayName, item.EmployeeDisplayName, item.Status, item.LineCount, item.TotalAmount };
            for (var c = 0; c < values.Length; c++) ReceiptGrid[r + 1, c] = new SourceGrid.Cells.Cell(values[c]);
        }
        var selected = Array.FindIndex(ids, id => id == _list.SelectedSaleId);
        if (selected >= 0) ((ReceiptResultsGrid)ReceiptGrid).SynchronizeRow(selected + 1, 0);
    }
    private void SizeListColumns()
    {
        if (_disposed || ReceiptGrid.ColumnsCount != 8) return;
        int Scale(int value) => BusinessCompactAppearance.Scale(ReceiptGrid, value);
        var totalWidth = Math.Max(Scale(150), TextRenderer.MeasureText(SalesContractLimits.MaximumAmount.ToString("0.0000", CultureInfo.CurrentCulture), ReceiptGrid.Font).Width + Scale(12));
        var widths = new[] { Scale(120), Scale(85), Scale(125), Scale(95), Scale(95), Scale(65), Scale(57), totalWidth };
        widths[2] = Math.Max(widths[2], ReceiptGrid.ClientSize.Width - widths.Where((width, index) => index != 2).Sum() - SystemInformation.VerticalScrollBarWidth);
        for (var column = 0; column < widths.Length; column++) ReceiptGrid.Columns[column].Width = widths[column];
    }
    private void CreateLayout()
    {
        var commands = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
        commands.Controls.AddRange(new Control[] { BackToReceiptsButton, OpenCurrentReceiptButton, _reviewDraft, _title, NewButton, RefreshButton, SaveButton, PostButton, ReloadButton, _state, OutcomeSaleIdEditor, ReviewCreateButton });
        var filters = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
        foreach (var field in new[] { Field("Search", SearchBox), Field("Customer", CustomerFilterLookup), Field("Warehouse", WarehouseFilterLookup), Field("Employee", EmployeeFilterLookup), Field("Product", ProductFilterLookup), Field("From", FromDateEditor), Field("To", ToDateEditor), Field("Status", StatusFilter), Field("Page size", PageSizeEditor) }) filters.Controls.Add(field);
        filters.Controls.Add(ApplyFiltersButton);
        var paging = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true };
        paging.Controls.AddRange(new Control[] { FirstPageButton, PreviousPageButton, NextPageButton, AppliedCriteriaLabel });
        _master.Controls.Add(ReceiptGrid); _master.Controls.Add(paging); _master.Controls.Add(filters);
        var metadata = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
        metadata.Controls.AddRange(new Control[] { Field("Sale date", SaleDateEditor), Field("Customer", CustomerLookup), Field("Warehouse", WarehouseLookup), Field("Employee", EmployeeLookup), Field("Note", NoteEditor) });
        var lineCommands = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true }; lineCommands.Controls.AddRange(new Control[] { AddLineButton, RemoveLineButton });
        var summary = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, WrapContents = true }; summary.Controls.AddRange(new Control[] { TotalLabel, CostLabel, ProfitLabel, LineCostLabel, StockLabel });
        _detail.Controls.Add(LineGrid); _detail.Controls.Add(lineCommands); _detail.Controls.Add(metadata); _detail.Controls.Add(summary);
        var status = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, WrapContents = true }; status.Controls.Add(OperationStatusLabel); status.Controls.Add(ValidationSummaryButton);
        _masterBusyHost = new BootstrapBusyHost(_master) { Dock = DockStyle.Fill };
        _detailBusyHost = new BootstrapBusyHost(_detail) { Dock = DockStyle.Fill };
        _masterBusyBinder = new WorkspaceBusyBinder(FeedbackScope, _masterBusyHost.Begin, Dispatch);
        _detailBusyBinder = new WorkspaceBusyBinder(FeedbackScope, _detailBusyHost.Begin, Dispatch);
        Controls.Add(_masterBusyHost); Controls.Add(_detailBusyHost); Controls.Add(commands); Controls.Add(status);
    }
    private static Control Field(string label, Control editor)
    {
        var field = new Panel { Width = editor.Width > 150 ? editor.Width + 8 : 180, Height = 65, Margin = new Padding(0, 4, 12, 4) };
        editor.Dock = DockStyle.Top;
        var caption = new Label { AutoSize = true, Text = label, Dock = DockStyle.Top };
        field.Controls.Add(editor); field.Controls.Add(caption); return field;
    }
    private static Label Summary(string name) => new Label { AutoSize = true, AccessibleName = name, Margin = new Padding(4, 8, 12, 8) };
    private ReceiptCommandButton Button(string text, Action action)
    {
        var button = new ReceiptCommandButton { Text = text, AccessibleName = text, AutoSize = true, CausesValidation = false, Outline = true };
        button.RetainEditorFocus = () => _inline.HasPendingEdit || _lookups.Any(binding => !binding.Filter && binding.Control.HasPendingText);
        button.Click += (_, __) => { if (Current && button.Enabled) action(); }; return button;
    }
    private void InvalidateProductRequests()
    {
        _documentCancellation.Cancel(); _documentCancellation.Dispose();
        _documentCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _productSelections.Clear();
    }
    private void ProductCommitted(SalesReceiptLineViewModel line)
    {
        _productSelections.TryGetValue(line.ClientKey, out var generation);
        _productSelections[line.ClientKey] = ++generation;
        SetOperation(ResolveProductAsync(line, line.ProductId, generation, _boundary, Editor.SaleId, Editor.Version, _documentCancellation.Token));
    }
    private async Task ResolveProductAsync(SalesReceiptLineViewModel line, int productId, long generation, long boundary, long saleId, string version, CancellationToken token)
    {
        var response = await _productApi.GetAsync(productId, token).ConfigureAwait(false);
        await _ui.InvokeAsync(() =>
        {
            if (!Current || token.IsCancellationRequested || boundary != _boundary || saleId != Editor.SaleId || version != Editor.Version || !CanEditHeader ||
                !Editor.Lines.Contains(line) || line.ProductId != productId ||
                !_productSelections.TryGetValue(line.ClientKey, out var current) || current != generation) return;
            if (response.IsSuccess && response.Data!.Id == productId)
            {
                var product = response.Data;
                line.SetProduct(product.Id, product.Code + " - " + product.Name, product.IsActive, product.Unit);
            }
            else { _message = "Product Unit could not be loaded. Save reloads the authoritative Unit snapshot."; ApplyState(); }
        }, CancellationToken.None).ConfigureAwait(false);
    }
    private void PendingFilterChanged(object? sender, EventArgs args)
    {
        if (_applying || !Current || !_read || Busy) return;
        if (ReferenceEquals(sender, FromDateEditor) || ReferenceEquals(sender, ToDateEditor))
        {
            if (_filterDateError == "From date must not be after To date.")
                FromDateEditor.ValidationState = ToDateEditor.ValidationState = BootstrapValidationState.None;
            ((BootstrapDateInput)sender!).ValidationState = BootstrapValidationState.None;
            _filterDateError = null;
        }
        _criteriaDirty = true;
        ApplyState();
    }
    private void InlineChanged(object? sender, EventArgs e) { ++_closeBufferRevision; ApplyState(); }
    private void StateChanged(object? sender, PropertyChangedEventArgs e) => Dispatch(() =>
    {
        if (_read && ((ReferenceEquals(sender, _list) && _list.IsAccessDenied) ||
            (ReferenceEquals(sender, Editor) && Editor.IsAccessDenied))) DenyProtectedState();
        else ApplyState();
    });
    private void DenyProtectedState()
    {
        // Flip admission before notifications to avoid recursive denial propagation.
        _read = _write = _post = false;
        CloseDraftReview();
        Editor.FlushCheckpoint();
        CancelBoundary(); _hasDetail = false; _draftAvailable = false; _rawRestoreError = null; WorkspaceMode = ReceiptWorkspaceMode.List;
        Editor.SetAccess(false, false, false); _list.SetAccess(false); SaleDateEditor.ProjectAcceptedValue(null); ClearFilterDates(); ApplyState();
        if (Current)
        {
            FeedbackScope.Capture(FeedbackScope.BeginOperation("sale-access", WorkspaceOperationKind.Write))
                .Publish(new DesktopNotification(DesktopNotificationKind.Error, "Access to sales receipts is no longer available."));
        }
    }
    private void Dispatch(Action action)
    {
        if (_disposed) return;
        if (Thread.CurrentThread.ManagedThreadId != _uiThread)
        { if (IsHandleCreated) BeginInvoke(new Action(() => { if (!_disposed) action(); })); }
        else action();
    }
    private void SessionChanged(object? sender, EventArgs e) => Dispatch(() =>
    {
        // The shell can dispose this workspace earlier in the same notification.
        _read = _write = _post = false;
        CloseDraftReview();
        Editor.FlushCheckpoint();
        FeedbackScope.Invalidate();
        _lifetime.Cancel();
        CancelBoundary();
        _draftAvailable = false; _rawRestoreError = null;
        SaleDateEditor.ProjectAcceptedValue(null);
        ClearFilterDates();
        ApplyState();
    });
    private void ClearFilterDates()
    {
        FromDateEditor.BeginEditSession(null); ToDateEditor.BeginEditSession(null);
        FromDateEditor.ValidationState = ToDateEditor.ValidationState = BootstrapValidationState.None;
        _filterDateError = null;
        _criteriaDirty = false;
    }
    private void SetOperation(Task task) { LastOperation = Task.WhenAll(LastOperation, Observe(task)); }
    private async Task Observe(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { }
        catch (Exception) { if (Current) { _message = "The operation failed. Reload before continuing."; ApplyState(); } }
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.S)) { SetOperation(SaveAsync()); return true; }
        if (keyData == (Keys.Alt | Keys.Left)) { TryShowReceiptList(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyState();
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _read = _write = _post = false;
            CloseDraftReview(); Editor.FlushCheckpoint(); _checkpointTimer.Dispose();
            _disposed = true; _lifetime.Cancel(); _documentCancellation.Cancel(); ++_boundary;
            _masterBusyBinder.Dispose(); _detailBusyBinder.Dispose();
            FeedbackScope.Dispose();
            _session.SessionChanged -= SessionChanged; Editor.PropertyChanged -= StateChanged; _list.PropertyChanged -= StateChanged;
            _inline.EditStateChanged -= InlineChanged; _inline.LookupOperationStarted -= SetOperation; _inline.ProductCommitted -= ProductCommitted; _inline.Dispose(); _products.Dispose();
            foreach (var binding in _lookups) { binding.ViewModel.PropertyChanged -= StateChanged; binding.ViewModel.Dispose(); }
            _errors.Dispose(); Editor.Dispose(); _list.Dispose(); _lifetime.Dispose(); _documentCancellation.Dispose();
        }
        base.Dispose(disposing);
    }
    private sealed class LookupBinding
    {
        internal LookupBinding(BootstrapLookupBox control, CatalogLookupViewModel vm, bool filter) { Control = control; ViewModel = vm; Filter = filter; }
        internal readonly BootstrapLookupBox Control; internal readonly CatalogLookupViewModel ViewModel; internal readonly bool Filter;
        internal bool HasSnapshot; internal int BoundId; internal string? BoundLabel; internal bool BoundActive;
    }
}
