using System;
using System.Linq;
using MyDmsVn.Contracts;

namespace MyDmsVn.Desktop.Application;

public sealed partial class SalesReceiptEditorViewModel
{
    private readonly CurrentUserDto? _checkpointOwner;
    private SalesEditorCheckpoint? _written, _pending;
    public bool CanReplaceCleanDocument => CanRead && _write && !IsBusy && !_admitting && !_mutatingDraft && !IsDirty &&
        !HasSubmittedCheckpoint && !RequiresCreateOutcomeReview && !RequiresPostOutcomeReload;
    public bool DiscardSessionDraft() => CanReplaceCleanDocument && _draftRecovery?.Take(_sessionVersion) != null;
    public bool HasSubmittedCheckpoint => _written?.SubmittedOperationId.HasValue == true;
    public bool HasSessionDraft => CanReplaceCleanDocument && _draftRecovery?.HasDraft == true;
    public bool DurableDraftsEnabled => _draftRecovery?.DurableStore != null;
    public string? CheckpointWarning { get; private set; }

    public SalesEditorCheckpoint? ReadRetainedDraft()
    {
        if (!CanRead || !_write || IsBusy || _checkpointOwner == null ||
            (!HasSubmittedCheckpoint && !CanReplaceCleanDocument)) return null;
        try { return _draftRecovery?.DurableStore?.Load(_checkpointOwner); }
        catch (Exception) { Warn(); return null; }
    }

    public bool DiscardRetainedDraft(SalesEditorCheckpoint draft)
    {
        if (!CanRead || !_write || IsBusy || _checkpointOwner == null || _draftRecovery?.DurableStore == null ||
            (!HasSubmittedCheckpoint && !CanReplaceCleanDocument)) return false;
        try
        {
            if (HasSubmittedCheckpoint && _written!.Stamp != draft.Stamp) return false;
            _draftRecovery.DurableStore.Delete(_checkpointOwner, draft.Stamp);
            if (_written?.Stamp == draft.Stamp) _written = null;
            CheckpointWarning = null; return true;
        }
        catch (Exception) { Warn(); return false; }
    }

    public bool RestoreCheckpoint(SalesEditorCheckpoint candidate)
    {
        lock (_sync)
        {
            if (!CanReplaceCleanDocument) return false;
            var saved = ReadRetainedDraft();
            if (saved == null || saved.Stamp != candidate.Stamp || saved.SubmittedOperationId.HasValue) return false;
            var originalStamp = saved.Stamp;
            saved.EditorId = Guid.NewGuid();
            saved.Stamp = Guid.NewGuid();
            try { _draftRecovery!.DurableStore!.Replace(_checkpointOwner!, originalStamp, saved); }
            catch (Exception) { Warn(); return false; }
            StartRestoredDocument(saved.EditorId);
            _written = saved;
            _pending = null;
            SaleId = saved.SaleId; SaleNumber = saved.SaleNumber; Version = saved.OriginalVersion;
            _saleDate = saved.SaleDate; _note = saved.Note;
            _customerId = saved.Customer.Id; CustomerDisplayName = saved.Customer.DisplayName; CustomerIsActive = saved.Customer.IsActive;
            _warehouseId = saved.Warehouse.Id; WarehouseDisplayName = saved.Warehouse.DisplayName; WarehouseIsActive = saved.Warehouse.IsActive;
            _employeeId = saved.Employee.Id; EmployeeDisplayName = saved.Employee.DisplayName; EmployeeIsActive = saved.Employee.IsActive;
            _editRevision = saved.EditRevision;
            foreach (var line in saved.Lines)
            {
                var row = CreateRow(); row.Restore(line); _lines.Add(row);
            }
            SelectedLine = _lines.FirstOrDefault(row => row.ClientKey == saved.SelectedLine);
            IsDirty = true; Notify(); return true;
        }
    }

    private void StartRestoredDocument(Guid identity)
    {
        Invalidate(); ++_document; _editorIdentity = identity;
        Scrub();
    }

    // The caller projects the controls on their owning UI thread. Later flushes only touch this detached copy.
    public void StageCheckpoint(long bufferRevision, bool rawDirty, Action<SalesEditorCheckpoint> capture)
    {
        lock (_sync)
        {
            if (!DurableDraftsEnabled || !CanEdit) return;
            if (!IsDirty && !rawDirty)
            {
                _pending = null;
                if (_written?.EditorId == _editorIdentity && !_written.SubmittedOperationId.HasValue)
                    RetireWritten(_written.Stamp);
                return;
            }
            if (_written?.SubmittedOperationId != null) return;
            if (_written?.EditorId != _editorIdentity) _written = null;
            var previous = _pending ?? _written;
            if (previous?.EditorId == _editorIdentity && previous.EditRevision == EditRevision &&
                previous.BufferRevision == bufferRevision) return;
            var next = Capture(bufferRevision);
            capture(next); _pending = next;
            if (_written == null && CheckpointWarning == null) FlushCheckpoint();
        }
    }

    private SalesEditorCheckpoint Capture(long bufferRevision) => new SalesEditorCheckpoint
    {
        Format = 1, Stamp = Guid.NewGuid(), EditorId = _editorIdentity, EditRevision = EditRevision,
        BufferRevision = bufferRevision, SaleId = SaleId, SaleNumber = SaleNumber, OriginalVersion = Version,
        SaleDate = SaleDate, Note = Note, SelectedLine = SelectedLine?.ClientKey,
        Customer = Lookup(CustomerId, CustomerDisplayName, CustomerIsActive),
        Warehouse = Lookup(WarehouseId, WarehouseDisplayName, WarehouseIsActive),
        Employee = Lookup(EmployeeId, EmployeeDisplayName, EmployeeIsActive),
        Lines = _lines.Select(row => new SalesDraftLine
        {
            ClientKey = row.ClientKey, SaleLineId = row.SaleLineId, Unit = row.Unit,
            Product = Lookup(row.ProductId, row.ProductDisplayName, row.ProductIsActive),
            Quantity = row.Quantity, UnitPrice = row.UnitPrice, IsGift = row.IsGift
        }).ToArray()
    };

    private static SalesDraftLookup Lookup(int id, string? name, bool active) =>
        new SalesDraftLookup { Id = id, DisplayName = name, IsActive = active };

    public bool FlushCheckpoint()
    {
        lock (_sync)
        {
            if (_pending == null) return true;
            try
            {
                _draftRecovery!.DurableStore!.Replace(_checkpointOwner!, _written?.Stamp, _pending);
                _written = _pending; _pending = null; CheckpointWarning = null; return true;
            }
            catch (Exception) { Warn(); return false; }
        }
    }

    private void Warn() => CheckpointWarning = "Draft storage failed or another editor owns the retained draft. Recovery reaches only the last successful checkpoint.";

    private bool RetireWritten(Guid? stamp, bool acknowledged = false)
    {
        lock (_sync)
        {
            if (!stamp.HasValue || _pending != null || _written?.Stamp != stamp) return false;
            try
            {
                _draftRecovery!.DurableStore!.Delete(_checkpointOwner!, stamp.Value);
                _written = null; return true;
            }
            catch (Exception)
            {
                if (acknowledged)
                {
                    try
                    {
                        // A concurrent editor may have claimed or removed the slot since dispatch.
                        // Successful readback proves that our acknowledged stamp no longer owns it.
                        if (_draftRecovery!.DurableStore!.Load(_checkpointOwner!)?.Stamp != stamp.Value)
                        {
                            _written = null; CheckpointWarning = null; return true;
                        }
                    }
                    catch (Exception) { /* Keep the submitted marker when ownership is unknown. */ }
                }
                Warn(); return false;
            }
        }
    }

    // This is called only after the shell revalidates a completed Discard choice.
    public bool DiscardEditedCheckpoint(Guid editor, long editRevision, long bufferRevision)
    {
        lock (_sync)
        {
            if (editor != _editorIdentity || editRevision != _editRevision ||
                (_pending != null && (_pending.EditorId != editor || _pending.EditRevision > editRevision ||
                    _pending.BufferRevision > bufferRevision))) return false;
            if (_written == null || _written.EditorId != editor) { _pending = null; return true; }
            if (_written.SubmittedOperationId.HasValue || _written.EditRevision > editRevision ||
                _written.BufferRevision > bufferRevision) return false;
            var store = _draftRecovery!.DurableStore!;
            try
            {
                var retained = store.Load(_checkpointOwner!);
                if (retained?.Stamp == _written.Stamp) store.Delete(_checkpointOwner!, _written.Stamp);
                _pending = _written = null;
                return true;
            }
            catch (Exception) { Warn(); return false; }
        }
    }

    private void CompleteSessionBoundary()
    {
        FlushCheckpoint();
        if (_session.State == DesktopSessionState.LoggingOut && _session.Version == _sessionVersion + 1 &&
            _written != null && _written.EditorId == _editorIdentity && !_written.SubmittedOperationId.HasValue)
            RetireWritten(_written.Stamp);
    }

    private SalesSubmissionBarrier Barrier(SalesEditorCheckpoint snapshot, out Func<Guid?> submittedStamp, bool cleanPost = false)
    {
        Guid? expected = cleanPost ? null : snapshot.Stamp;
        Guid? submitted = null;
        submittedStamp = () => submitted.HasValue ? expected : null;
        void Transition(Guid operation, bool mark)
        {
            lock (_sync)
            {
                if ((!mark && operation != submitted) || (mark && submitted.HasValue))
                    throw new InvalidOperationException("Sales.DraftChanged");
                // Load by captured actor and replace only the exact submitted revision, even after logout.
                var store = _draftRecovery!.DurableStore!;
                if (cleanPost && !mark)
                {
                    store.Delete(_checkpointOwner!, expected!.Value);
                    if (_written?.Stamp == expected) _written = null;
                    submitted = null; return;
                }
                var next = cleanPost && mark ? snapshot : store.Load(_checkpointOwner!);
                if (next == null || (expected.HasValue && next.Stamp != expected) || next.EditorId != snapshot.EditorId)
                    throw new InvalidOperationException("Sales.DraftChanged");
                next.Stamp = Guid.NewGuid();
                next.SubmittedOperationId = mark ? operation : (Guid?)null;
                store.Replace(_checkpointOwner!, expected, next);
                if (_written?.Stamp == expected && _editorIdentity == snapshot.EditorId) _written = next;
                expected = next.Stamp; submitted = next.SubmittedOperationId;
            }
        }
        return new SalesSubmissionBarrier(id => Transition(id, true), id => Transition(id, false));
    }
}
