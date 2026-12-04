using System;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using MyDmsVn.Bootstrap5WinFormUI.Controls;
using MyDmsVn.Desktop.Application;

namespace MyDmsVn.Desktop.WinForms;

public sealed partial class SalesReceiptControl
{
    private readonly Timer _checkpointTimer = new Timer { Interval = 1000 };
    private readonly BootstrapButton _reviewDraft;
    private bool _draftAvailable, _restoring, _closing;
    private Form? _openDraftReview;
    private TextBox? _reviewDetails;
    private string? _rawRestoreError;

    private void CloseDraftReview()
    {
        if (_openDraftReview == null) return;
        _reviewDetails?.Clear();
        _openDraftReview.DialogResult = DialogResult.Cancel;
        _openDraftReview.Close();
    }
    private bool RawDirty => _inline.HasPendingDataEdit || SaleDateEditor.HasPendingEdit ||
        _lookups.Any(binding => !binding.Filter && binding.Control.HasPendingText);

    internal bool CompleteClose(WorkspaceCloseState requested)
    {
        var current = CaptureCloseState();
        if (current.EditorIdentity != requested.EditorIdentity || current.IsMutationBusy || current.RequiresOutcomeReview) return false;
        if (!current.IsDirty) { _closing = true; return true; }
        if (current.Revision != requested.Revision) return false;
        var retired = Editor.DiscardEditedCheckpoint(current.EditorIdentity, Editor.EditRevision, _closeBufferRevision);
        if (retired) _closing = true; else ApplyState();
        return retired;
    }

    private void StageBuffers()
    {
        if (!_read || !_write || _closing || _restoring || _rawRestoreError != null || !Current || WorkspaceMode != ReceiptWorkspaceMode.Detail || !Editor.CanEdit) return;
        Editor.StageCheckpoint(_closeBufferRevision, RawDirty, draft =>
        {
            if (SaleDateEditor.HasPendingEdit) draft.DateText = SaleDateEditor.PendingText;
            if (CustomerLookup.HasPendingText) draft.Customer.PendingText = CustomerLookup.Text;
            if (WarehouseLookup.HasPendingText) draft.Warehouse.PendingText = WarehouseLookup.Text;
            if (EmployeeLookup.HasPendingText) draft.Employee.PendingText = EmployeeLookup.Text;
            _inline.CaptureRaw(draft);
        });
    }

    private bool CanReviewHere => Editor.HasSubmittedCheckpoint ||
        (WorkspaceMode == ReceiptWorkspaceMode.List && Editor.CanReplaceCleanDocument && !RawDirty);

    private bool CurrentReviewRequest(long request, long boundary) =>
        Current && !Busy && boundary == _boundary && request == _permissionGeneration && CanReviewHere;

    private async Task<bool> MayReviewDraftAsync(long permissionRequest, long boundary)
    {
        var read = await _permissions.CheckAsync("Sales.Receipts.Read", _lifetime.Token);
        var write = await _permissions.CheckAsync("Sales.Receipts.Write", _lifetime.Token);
        var post = await _permissions.CheckAsync("Sales.Receipts.Post", _lifetime.Token);
        if (!CurrentReviewRequest(permissionRequest, boundary)) return false;
        _read = read.IsSuccess && read.Data!.IsAllowed;
        _write = write.IsSuccess && write.Data!.IsAllowed;
        _post = post.IsSuccess && post.Data!.IsAllowed;
        if (!_read) { DenyProtectedState(); return false; }
        if (!_write) { CloseDraftReview(); Editor.FlushCheckpoint(); }
        Editor.SetAccess(_read, _write, _post);
        return _write;
    }

    private async Task ReviewDraftAsync()
    {
        if (!Current || !_write || !_read || Busy || !CanReviewHere) return;
        var boundary = _boundary;
        var request = ++_permissionGeneration;
        if (!await MayReviewDraftAsync(request, boundary) || !CurrentReviewRequest(request, boundary)) return;
        var draft = Editor.ReadRetainedDraft();
        if (draft == null && !Editor.HasSessionDraft) { ApplyState(); return; }
        var submitted = draft?.SubmittedOperationId;
        var choice = ShowDraftReview(draft);
        if (choice == DialogResult.Cancel || !_read || !_write || !CurrentReviewRequest(request, boundary)) return;
        request = ++_permissionGeneration;
        if (!await MayReviewDraftAsync(request, boundary) || !CurrentReviewRequest(request, boundary)) return;
        if (choice == DialogResult.No || submitted.HasValue)
        {
            _draftAvailable = draft != null ? !Editor.DiscardRetainedDraft(draft) : !Editor.DiscardSessionDraft();
            ApplyState(); return;
        }
        RestoreReviewedDraft(draft);
    }

    private DialogResult ShowDraftReview(SalesEditorCheckpoint? draft)
    {
        using var dialog = new Form
        {
            Text = "Retained sales draft", StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(600, 380), MinimizeBox = false, MaximizeBox = false,
            ShowInTaskbar = false
        };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        var later = new Button { Text = "Later", DialogResult = DialogResult.Cancel, AutoSize = true };
        actions.Controls.Add(later);
        actions.Controls.Add(new Button { Text = "Discard draft", DialogResult = DialogResult.No, AutoSize = true });
        if (draft?.SubmittedOperationId == null)
            actions.Controls.Add(new Button { Text = "Restore draft", DialogResult = DialogResult.Yes, AutoSize = true });
        var details = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill, AccessibleName = "Retained draft details", Text = DescribeDraft(draft) };
        dialog.Controls.Add(details); dialog.Controls.Add(actions);
        dialog.CancelButton = later; dialog.AcceptButton = later; dialog.ActiveControl = later;
        _openDraftReview = dialog;
        _reviewDetails = details;
        try { return dialog.ShowDialog(this); }
        finally { details.Clear(); _reviewDetails = null; _openDraftReview = null; }
    }

    private static string DescribeDraft(SalesEditorCheckpoint? draft)
    {
        if (draft == null) return "An unsent sale was retained in this session. Restore it to review the details.";
        var text = new StringBuilder();
        text.AppendLine(draft.SubmittedOperationId.HasValue
            ? "Submitted operation " + draft.SubmittedOperationId + ". Review the pending operation and sales list before discarding this read-only checkpoint."
            : "Recovery reaches the last successful checkpoint. Restore this draft to continue editing.");
        text.AppendLine().AppendLine("Sale: " + (draft.SaleId == 0 ? "new" : draft.SaleId + " · " + draft.SaleNumber));
        text.AppendLine("Date: " + (draft.DateText ?? draft.SaleDate.ToShortDateString()));
        text.AppendLine("Customer: " + Display(draft.Customer));
        text.AppendLine("Warehouse: " + Display(draft.Warehouse));
        text.AppendLine("Employee: " + Display(draft.Employee));
        text.AppendLine("Note: " + draft.Note);
        foreach (var line in draft.Lines)
            text.AppendLine().AppendLine(Display(line.Product) + " · " + line.Unit + (line.IsGift ? " · Gift" : ""))
                .AppendLine("Quantity: " + (line.QuantityText ?? line.Quantity.ToString()) +
                    " · Unit price: " + (line.UnitPriceText ?? line.UnitPrice.ToString()));
        return text.ToString();
    }

    private static string Display(SalesDraftLookup lookup) =>
        lookup.PendingText ?? lookup.DisplayName ?? (lookup.Id > 0 ? lookup.Id.ToString() : "");

    internal void RestoreReviewedDraft(SalesEditorCheckpoint? draft)
    {
        if (!Current || !_read || !_write || WorkspaceMode != ReceiptWorkspaceMode.List || !CanReviewHere || Busy) return;
        _restoring = true;
        try
        {
            if (!(draft == null ? Editor.TryRestoreDraft() : Editor.RestoreCheckpoint(draft))) return;
            CancelBoundary();
            _draftAvailable = false; _hasDetail = true; WorkspaceMode = ReceiptWorkspaceMode.Detail;
            BeginSaleDateSession(); ApplyState();
            if (draft != null)
            {
                _closeBufferRevision = draft.BufferRevision;
                if (draft.DateText != null) SaleDateEditor.Text = draft.DateText;
                if (draft.Customer.PendingText != null) CustomerLookup.Text = draft.Customer.PendingText;
                if (draft.Warehouse.PendingText != null) WarehouseLookup.Text = draft.Warehouse.PendingText;
                if (draft.Employee.PendingText != null) EmployeeLookup.Text = draft.Employee.PendingText;
                foreach (var line in draft.Lines)
                    if (!_inline.RestoreRaw(line))
                        _rawRestoreError = "The retained line editor could not be opened. Restart without discarding to retry. Retained text: " + (line.QuantityText ?? line.UnitPriceText ?? line.Product.PendingText);
            }
        }
        finally { _restoring = false; ApplyState(); }
    }
}
