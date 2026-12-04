using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyDmsVn.Contracts;
using MyDmsVn.Desktop.Application;
using System.IO;
using System.Xml.Serialization;
using Xunit;

namespace MyDmsVn.Desktop.Tests;

public sealed class SalesCheckpointEditorTests
{
    [Fact]
    public async Task Restoring_raw_invalid_buffers_preserves_original_version_and_line_identity_without_requests()
    {
        var api = new SalesApi();
        var session = new SalesSession();
        var store = new MemoryStore();
        using var recovery = new SalesDraftRecovery(session, store);
        using var first = Editor(api, session, recovery);
        await first.LoadAsync(41);
        first.StageCheckpoint(0, false, _ => { });
        Assert.Equal(0, store.Writes);
        var line = Assert.Single(first.Lines);
        var version = first.Version;
        first.StageCheckpoint(1, true, draft =>
        {
            draft.Lines[0].QuantityText = "2,,";
            draft.DateText = "99/";
            draft.Customer.PendingText = "unselected";
        });
        Assert.Equal(1, store.Writes);
        using var restarted = Editor(api, session, recovery);
        restarted.SetAccess(true, false, false);
        Assert.Null(restarted.ReadRetainedDraft());
        restarted.SetAccess(true, true, false);
        var saved = restarted.ReadRetainedDraft()!;
        Assert.Empty(restarted.Lines);
        Assert.Equal("99/", saved.DateText);
        Assert.Equal("2,,", saved.Lines[0].QuantityText);
        Assert.Equal("unselected", saved.Customer.PendingText);
        Assert.True(restarted.RestoreCheckpoint(saved));
        Assert.Equal(version, restarted.Version);
        Assert.Equal(41, restarted.SaleId);
        Assert.Equal(line.ClientKey, restarted.Lines.Single().ClientKey);
        Assert.Equal(line.SaleLineId, restarted.Lines.Single().SaleLineId);
        Assert.True(restarted.IsDirty);
        Assert.Empty(api.Creates); Assert.Empty(api.Updates); Assert.Empty(api.Posts); Assert.Single(api.Gets);
        Assert.True(first.DiscardEditedCheckpoint(first.EditorIdentity, first.EditRevision, 1));
        Assert.Equal(restarted.EditorIdentity, store.Load(session.CurrentUser!)!.EditorId);
    }

    [Fact]
    public async Task Reviewing_from_clean_cached_sale_leaves_it_intact_until_matching_restore()
    {
        var session = new SalesSession();
        var store = new MemoryStore();
        using var recovery = new SalesDraftRecovery(session, store);
        var api = new SalesApi();
        using var author = Editor(api, session, recovery);
        author.Note = "retained";
        author.StageCheckpoint(0, false, _ => { });
        using var viewer = Editor(api, session, recovery);
        await viewer.LoadAsync(41);
        var cached = viewer.EditorIdentity;
        var saved = viewer.ReadRetainedDraft()!;
        Assert.Equal(41, viewer.SaleId);
        Assert.Equal(cached, viewer.EditorIdentity);
        var stale = viewer.ReadRetainedDraft()!;
        stale.Stamp = Guid.NewGuid();
        Assert.False(viewer.RestoreCheckpoint(stale));
        Assert.Equal(cached, viewer.EditorIdentity);
        Assert.True(viewer.RestoreCheckpoint(saved));
        Assert.NotEqual(cached, viewer.EditorIdentity);
        Assert.Equal("retained", viewer.Note);
        Assert.Equal(0, viewer.SaleId);
        Assert.Null(viewer.ReadRetainedDraft());
        Assert.Empty(api.Creates); Assert.Empty(api.Updates);
    }

    [Fact]
    public void Submitted_snapshot_is_review_only_and_only_the_reviewed_stamp_can_be_discarded()
    {
        var session = new SalesSession();
        var store = new MemoryStore();
        using var recovery = new SalesDraftRecovery(session, store);
        using var editor = Editor(new SalesApi(), session, recovery);
        editor.Note = "working";
        editor.StageCheckpoint(1, false, _ => { });
        var owner = session.CurrentUser!;
        var saved = store.Load(owner)!;
        var stamp = saved.Stamp;
        saved.Stamp = Guid.NewGuid(); saved.SubmittedOperationId = Guid.NewGuid();
        store.Replace(owner, stamp, saved);
        using var reopened = Editor(new SalesApi(), session, recovery);
        var reviewed = reopened.ReadRetainedDraft()!;
        Assert.False(reopened.RestoreCheckpoint(reviewed)); Assert.False(reopened.IsDirty);
        saved.Stamp = Guid.NewGuid(); store.Replace(owner, reviewed.Stamp, saved);
        Assert.False(reopened.DiscardRetainedDraft(reviewed));
        Assert.True(reopened.DiscardRetainedDraft(reopened.ReadRetainedDraft()!));
        Assert.Null(store.Load(owner));
    }

    [Theory]
    [InlineData("owned")]
    [InlineData("replaced")]
    [InlineData("removed")]
    [InlineData("unreadable")]
    public async Task Acknowledged_create_retires_exact_submitted_revision_and_preserves_replacement(string ownership)
    {
        var session = new SalesSession();
        var owner = session.CurrentUser!;
        var store = new MemoryStore();
        using var recovery = new SalesDraftRecovery(session, store);
        var transport = new BarrierTransport();
        using var editor = Editor(transport, session, recovery);
        editor.CustomerId = 1; editor.WarehouseId = 2; editor.EmployeeId = 3;
        var line = editor.AddLine()!;
        line.ProductId = 7; line.Quantity = 2; line.UnitPrice = 4;
        editor.StageCheckpoint(8, false, _ => { });
        transport.OnDispatch = id =>
        {
            var submitted = store.Load(owner)!;
            Assert.Equal(id, submitted.SubmittedOperationId);
            using var restarted = Editor(transport, session, recovery);
            Assert.False(restarted.RestoreCheckpoint(submitted));
            if (ownership == "removed") store.Delete(owner, submitted.Stamp);
            if (ownership == "unreadable") store.Unreadable = true;
            if (ownership == "replaced")
            {
                var prior = submitted.Stamp;
                submitted.EditorId = Guid.NewGuid(); submitted.Stamp = Guid.NewGuid();
                submitted.SubmittedOperationId = null; submitted.Note = "newer editor";
                store.Replace(owner, prior, submitted);
            }
        };
        await editor.SaveAsync();
        Assert.Equal(1, transport.Dispatched);
        Assert.Equal(41, editor.SaleId);
        Assert.False(editor.IsDirty);
        if (ownership == "unreadable")
        {
            Assert.True(editor.HasSubmittedCheckpoint);
            Assert.False(editor.CanEdit);
            Assert.NotNull(editor.CheckpointWarning);
            store.Unreadable = false;
            Assert.NotNull(store.Load(owner)!.SubmittedOperationId);
            return;
        }
        Assert.False(editor.HasSubmittedCheckpoint);
        Assert.True(editor.CanEdit);
        Assert.True(editor.NewDraft());
        editor.Note = "subsequent edit";
        Assert.Equal("subsequent edit", editor.Note);
        if (ownership == "replaced") Assert.Equal("newer editor", store.Load(owner)!.Note);
        else Assert.Null(store.Load(owner));
    }

    [Fact]
    public async Task Restored_update_submits_original_version_and_conflict_retains_review_checkpoint()
    {
        var session = new SalesSession();
        var store = new MemoryStore();
        using var recovery = new SalesDraftRecovery(session, store);
        using var first = Editor(new SalesApi(), session, recovery);
        await first.LoadAsync(41);
        first.Note = "unsent amendment";
        first.StageCheckpoint(1, false, _ => { });
        var transport = new BarrierTransport { Conflict = true, OnDispatch = _ => { } };
        using var restored = Editor(transport, session, recovery);
        Assert.True(restored.RestoreCheckpoint(restored.ReadRetainedDraft()!));
        await restored.SaveAsync();
        Assert.Equal(SalesTestData.Version, transport.Version);
        Assert.True(restored.RequiresPostOutcomeReload);
        var review = restored.ReadRetainedDraft()!;
        Assert.NotNull(review.SubmittedOperationId);
        Assert.Equal(SalesTestData.Version, review.OriginalVersion);
        Assert.Equal("unsent amendment", review.Note);
        await restored.SaveAsync(); Assert.Equal(1, transport.Dispatched);
    }

    private sealed class BarrierTransport : ISalesReceiptApiClient, ISalesDraftSaveRecovery
    {
        public Action<Guid>? OnDispatch;
        public int Dispatched;
        public bool Conflict;
        public string? Version;
        public ISalesReceiptApiClient ForSession(long expectedSessionVersion) => this;
        public Task<ApiResponse<SalesReceiptDto>> SaveDraftAsync(long saleId, string version, SaveSalesReceiptRequest request,
            SalesSubmissionBarrier barrier, CancellationToken token)
        {
            Version = version;
            var operation = Guid.NewGuid();
            barrier.MarkSubmitted(operation); OnDispatch!(operation); ++Dispatched;
            return Task.FromResult(Conflict ? SalesApi.Error<SalesReceiptDto>(ApiStatusCode.Conflict, "SalesReceipt.ConcurrencyConflict") : SalesApi.Ok(SalesTestData.Receipt()));
        }
        public Task<ApiResponse<SalesReceiptDto>> SaveDraftAsync(long saleId, string version, SaveSalesReceiptRequest request,
            Action preserveDraft, CancellationToken token) => throw new NotSupportedException();
        public Task<ApiResponse<PostSalesReceiptResponse>> PostAsync(PostSalesReceiptRequest request, SalesSubmissionBarrier barrier, CancellationToken token) => throw new NotSupportedException();
        public Task<ApiResponse<PostSalesReceiptResponse>> PostAsync(PostSalesReceiptRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ApiResponse<SalesReceiptDto>> CreateDraftAsync(SaveSalesReceiptRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ApiResponse<SalesReceiptDto>> UpdateDraftAsync(UpdateSalesReceiptDraftRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<ApiResponse<SalesReceiptDto>> GetAsync(long id, CancellationToken token) => throw new NotSupportedException();
        public Task<ApiResponse<SalesReceiptListPage>> ListAsync(SalesReceiptListRequest request, CancellationToken token) => throw new NotSupportedException();
    }

    private static SalesReceiptEditorViewModel Editor(ISalesReceiptApiClient api, SalesSession session, SalesDraftRecovery recovery)
    {
        var vm = new SalesReceiptEditorViewModel(api, session, new ImmediateUiDispatcher(),
            SalesApi.Calculator(), new SalesBuffers(), recovery);
        vm.SetAccess(true, true, false); return vm;
    }

    private sealed class MemoryStore : ISalesEditorCheckpointStore
    {
        private string? _saved;
        public bool Unreadable { get; set; }
        public int Writes { get; private set; }
        private readonly XmlSerializer _serializer = new XmlSerializer(typeof(SalesEditorCheckpoint));
        public SalesEditorCheckpoint? Load(CurrentUserDto owner)
        {
            if (Unreadable) throw new IOException();
            if (_saved == null) return null;
            using var reader = new StringReader(_saved);
            return (SalesEditorCheckpoint?)_serializer.Deserialize(reader);
        }
        public void Replace(CurrentUserDto owner, Guid? stamp, SalesEditorCheckpoint next)
        {
            next.Validate();
            if (Load(owner)?.Stamp != stamp) throw new InvalidOperationException();
            using var writer = new StringWriter();
            _serializer.Serialize(writer, next); _saved = writer.ToString(); Writes++;
        }
        public void Delete(CurrentUserDto owner, Guid stamp)
        {
            if (Load(owner)?.Stamp != stamp) throw new InvalidOperationException();
            _saved = null;
        }
    }
}
