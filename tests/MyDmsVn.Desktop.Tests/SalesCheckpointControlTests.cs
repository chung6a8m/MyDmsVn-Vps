using System;
using System.Drawing;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MyDmsVn.Contracts;
using MyDmsVn.Desktop.Application;
using MyDmsVn.Desktop.WinForms;
using Xunit;

namespace MyDmsVn.Desktop.Tests;

public sealed class SalesCheckpointControlTests
{
    [Fact]
    public void Raw_date_and_quantity_survive_canceled_close_and_explicit_reopen_then_discard()
    {
        StaTest.Run(_ =>
        {
            using var guard = new WinFormsTestGuard();
            var session = new SalesGuiSession();
            var api = new SalesGuiApi();
            var store = new TestStore();
            using var recovery = new SalesDraftRecovery(session, store);
            using (var form = new Form { Size = new Size(1200, 760) })
            {
                var control = Open(form);
                Wait(control.SelectReceiptAsync(41, CancellationToken.None));
                Assert.Null(store.Latest);
                control.SaleDateEditor.Text = "99/";
                Assert.Equal("99/", store.Latest!.DateText);
                var position = new SourceGrid.Position(1, 3);
                control.LineGrid.Focus();
                Assert.True(control.LineGrid.Selection.Focus(position, true));
                new SourceGrid.CellContext(control.LineGrid, position).StartEdit();
                control.QuantityEditor.Text = "1.00001";
                var coordinator = new WorkspaceCloseCoordinator((state, token) => Task.FromResult(WorkspaceCloseChoice.Cancel));
                var canceled = coordinator.RequestCloseAsync(control, CancellationToken.None);
                Wait(canceled);
                Assert.Equal(WorkspaceCloseDecision.KeepOpen, canceled.Result);
                Assert.Equal("1.00001", store.Latest!.Lines.Single().QuantityText);
                Assert.NotNull(store.Latest.DateText);
            }
            using (var form = new Form { Size = new Size(1200, 760) })
            {
                var control = Open(form);
                Assert.False(control.Editor.IsDirty);
                Assert.Empty(control.Editor.Lines);
                control.RestoreReviewedDraft(control.Editor.ReadRetainedDraft());
                Assert.True(control.Editor.IsDirty);
                Assert.Equal("99/", control.SaleDateEditor.PendingText);
                Assert.Equal("1.00001", control.QuantityEditor.PendingText);
                Assert.Empty(api.Updates); Assert.Empty(api.Posts);
                var close = control.CaptureCloseState();
                Assert.True(control.CompleteClose(close));
                Assert.Null(store.Latest);
            }
            Assert.Empty(guard.Exceptions);

            SalesReceiptControl Open(Form form)
            {
                var control = new SalesReceiptControl(api, session, new ImmediateUiDispatcher(),
                    SalesGuiApi.Calculator(), SalesGuiApi.Lookup, new SalesGuiPermissions(), new CatalogPresentationClient(), recovery);
                form.Controls.Add(control); form.Show(); form.Activate();
                System.Windows.Forms.Application.DoEvents();
                Wait(control.ActivateAsync(CancellationToken.None)); return control;
            }
        }, TimeSpan.FromSeconds(25));
    }

    [Fact]
    public void Losing_read_access_retains_raw_only_quantity_for_authorized_reopen()
    {
        StaTest.Run(_ =>
        {
            using var guard = new WinFormsTestGuard();
            var store = new TestStore();
            var permissions = new SwitchablePermissions();
            using (var form = new Form())
            {
                var control = OpenProtected(form, store, permissions, out var recovery);
                using (recovery)
                {
                    Wait(control.SelectReceiptAsync(41, CancellationToken.None));
                    var position = new SourceGrid.Position(1, 3);
                    control.LineGrid.Focus();
                    Assert.True(control.LineGrid.Selection.Focus(position, true));
                    new SourceGrid.CellContext(control.LineGrid, position).StartEdit();
                    control.QuantityEditor.Text = "1.00001";
                    Assert.False(control.Editor.IsDirty);
                    permissions.Read = false;
                    Wait(control.ActivateAsync(CancellationToken.None));
                    Assert.True(control.Editor.IsAccessDenied);
                    Assert.Equal("1.00001", store.Latest!.Lines.Single().QuantityText);
                }
            }
            using var reopened = new Form();
            var authorized = OpenProtected(reopened, store, new SwitchablePermissions(), out var freshRecovery);
            using (freshRecovery)
            {
                authorized.RestoreReviewedDraft(authorized.Editor.ReadRetainedDraft());
                Assert.Equal("1.00001", authorized.QuantityEditor.PendingText);
            }
            Assert.Empty(guard.Exceptions);
        }, TimeSpan.FromSeconds(25));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Permission_revocation_clears_and_closes_visible_review(bool revokeRead)
    {
        StaTest.Run(_ =>
        {
            using var guard = new WinFormsTestGuard();
            var permissions = new SwitchablePermissions();
            var store = new TestStore();
            store.Replace(new CurrentUserDto(1, "test", "Test"), null, new SalesEditorCheckpoint
            {
                Format = 1, EditorId = Guid.NewGuid(), Stamp = Guid.NewGuid(), Note = "retained test note"
            });
            using var form = new Form();
            var control = OpenProtected(form, store, permissions, out var recovery);
            using (recovery)
            {
                var review = Descendants(control).OfType<Button>().Single(b => b.Text == "Retained draft");
                bool displayed = false, scrubbed = false, timedOut = false;
                using var watchdog = ModalWatchdog(() => timedOut = true);
                form.BeginInvoke((Action)(() =>
                {
                    var modal = System.Windows.Forms.Application.OpenForms.Cast<Form>()
                        .SingleOrDefault(f => f.Text == "Retained sales draft");
                    if (modal == null) return;
                    var details = modal.Controls.OfType<TextBox>().Single();
                    displayed = details.Visible && details.Text.Contains("retained test note");
                    if (revokeRead) permissions.Read = false; else permissions.Write = false;
                    Wait(control.ActivateAsync(CancellationToken.None));
                    scrubbed = details.Text.Length == 0 && modal.DialogResult == DialogResult.Cancel;
                }));
                review.PerformClick();
                Wait(control.LastOperation);
                Assert.False(timedOut);
                Assert.True(displayed);
                Assert.True(scrubbed);
                Assert.DoesNotContain(System.Windows.Forms.Application.OpenForms.Cast<Form>(), f => f.Text == "Retained sales draft");
                Assert.Equal("retained test note", store.Latest!.Note);
            }
            Assert.Empty(guard.Exceptions);
        }, TimeSpan.FromSeconds(25));
    }

    [Fact]
    public void Later_then_browse_and_return_to_list_can_restore_in_the_same_workspace()
    {
        StaTest.Run(_ =>
        {
            using var guard = new WinFormsTestGuard();
            using var form = new Form();
            var control = OpenProtected(form, SeedRetainedDraft(), new SwitchablePermissions(), out var recovery);
            using (recovery)
            {
                ChooseReview(form, control, "Later");
                Wait(control.SelectReceiptAsync(41, CancellationToken.None));
                var cachedIdentity = control.Editor.EditorIdentity;
                Assert.True(control.TryShowReceiptList());
                ChooseReview(form, control, "Later");
                Assert.Equal(41, control.Editor.SaleId);
                Assert.Equal(cachedIdentity, control.Editor.EditorIdentity);
                ChooseReview(form, control, "Restore draft");
                Assert.Equal(ReceiptWorkspaceMode.Detail, control.WorkspaceMode);
                Assert.Equal(0, control.Editor.SaleId);
                Assert.Equal("retained test note", control.Editor.Note);
                Assert.NotEqual(cachedIdentity, control.Editor.EditorIdentity);
                Assert.True(control.Editor.IsDirty);
            }
            Assert.Empty(guard.Exceptions);
        }, TimeSpan.FromSeconds(25));
    }

    [Theory]
    [InlineData("before review")]
    [InlineData("after restore")]
    [InlineData("after discard")]
    [InlineData("older activation")]
    public void Older_permission_grant_cannot_reverse_newer_write_denial(string phase)
    {
        StaTest.Run(_ =>
        {
            using var guard = new WinFormsTestGuard();
            using var form = new Form();
            var permissions = new SwitchablePermissions();
            var store = SeedRetainedDraft();
            var control = OpenProtected(form, store, permissions, out var recovery);
            using (recovery)
            {
                var delayed = new TaskCompletionSource<ApiResponse<PermissionDecisionDto>>();
                bool timedOut = false;
                using var watchdog = ModalWatchdog(() => timedOut = true);
                var review = Descendants(control).OfType<Button>().Single(b => b.Text == "Retained draft");
                Task older;
                if (phase == "older activation")
                {
                    permissions.DelayNextWrite = delayed;
                    older = control.ActivateAsync(CancellationToken.None);
                    permissions.Write = false;
                    review.PerformClick(); Wait(control.LastOperation);
                }
                else
                {
                    if (phase == "before review") permissions.DelayNextWrite = delayed;
                    else
                    {
                        form.BeginInvoke((Action)(() =>
                        {
                            var modal = ReviewForm();
                            if (modal == null) return;
                            permissions.DelayNextWrite = delayed;
                            Click(modal, phase == "after restore" ? "Restore draft" : "Discard draft");
                        }));
                    }
                    review.PerformClick();
                    older = control.LastOperation;
                    Assert.False(older.IsCompleted);
                    permissions.Write = false;
                    Wait(control.ActivateAsync(CancellationToken.None));
                }
                Assert.False(control.Editor.CanEdit);
                delayed.SetResult(ApiResponse<PermissionDecisionDto>.Success(new PermissionDecisionDto("Sales.Receipts.Write", true)));
                Wait(older);
                Assert.False(timedOut);
                Assert.Null(ReviewForm());
                Assert.False(control.Editor.CanEdit);
                Assert.False(control.Editor.IsDirty);
                Assert.Equal("retained test note", store.Latest!.Note);
            }
            Assert.Empty(guard.Exceptions);
        }, TimeSpan.FromSeconds(25));
    }

    [Fact]
    public void Later_refreshes_post_admission_when_it_supersedes_an_activation()
    {
        StaTest.Run(_ =>
        {
            using var guard = new WinFormsTestGuard();
            using var form = new Form();
            var permissions = new SwitchablePermissions();
            var api = new SalesGuiApi();
            var store = SeedRetainedDraft();
            var control = OpenProtected(form, store, permissions, out var recovery, api);
            using (recovery)
            {
                Wait(control.SelectReceiptAsync(41, CancellationToken.None));
                Assert.True(control.PostButton.Enabled);
                Assert.True(control.TryShowReceiptList());
                var delayed = new TaskCompletionSource<ApiResponse<PermissionDecisionDto>>();
                permissions.DelayNextPost = delayed;
                permissions.Post = false;
                var older = control.ActivateAsync(CancellationToken.None);
                Assert.False(older.IsCompleted);
                ChooseReview(form, control, "Later");
                delayed.SetResult(ApiResponse<PermissionDecisionDto>.Success(new PermissionDecisionDto("Sales.Receipts.Post", false)));
                Wait(older);
                Assert.True(control.TryShowReceiptDetail());
                Assert.Equal(41, control.Editor.SaleId);
                Assert.True(control.Editor.CanEdit);
                Assert.False(control.PostButton.Enabled);
                Wait(control.PostAsync());
                Assert.Empty(api.Posts);
                Assert.Equal("retained test note", store.Latest!.Note);
            }
            Assert.Empty(guard.Exceptions);
        }, TimeSpan.FromSeconds(25));
    }

    private static void ChooseReview(Form form, SalesReceiptControl control, string choice)
    {
        bool selected = false, timedOut = false;
        using var watchdog = ModalWatchdog(() => timedOut = true);
        form.BeginInvoke((Action)(() =>
        {
            var modal = ReviewForm();
            if (modal == null) return;
            selected = true;
            Click(modal, choice);
        }));
        Click(control, "Retained draft"); Wait(control.LastOperation);
        Assert.True(selected); Assert.False(timedOut);
    }

    private static void Click(Control parent, string text) =>
        Descendants(parent).OfType<Button>().Single(b => b.Text == text).PerformClick();

    private static Form? ReviewForm() => System.Windows.Forms.Application.OpenForms.Cast<Form>()
        .SingleOrDefault(f => f.Text == "Retained sales draft");

    private static System.Windows.Forms.Timer ModalWatchdog(Action onTimeout)
    {
        var timer = new System.Windows.Forms.Timer { Interval = 4500 };
        timer.Tick += (_, __) => { timer.Stop(); onTimeout(); ReviewForm()?.Close(); };
        timer.Start(); return timer;
    }

    private static TestStore SeedRetainedDraft()
    {
        var store = new TestStore();
        store.Replace(new CurrentUserDto(1, "test", "Test"), null, new SalesEditorCheckpoint
        {
            Format = 1, EditorId = Guid.NewGuid(), Stamp = Guid.NewGuid(), Note = "retained test note", SaleDate = DateTime.Today
        });
        return store;
    }

    private static IEnumerable<Control> Descendants(Control root) =>
        root.Controls.Cast<Control>().SelectMany(child => new[] { child }.Concat(Descendants(child)));

    private sealed class SwitchablePermissions : IPermissionApiClient
    {
        public bool Read { get; set; } = true;
        public bool Write { get; set; } = true;
        public bool Post { get; set; } = true;
        public TaskCompletionSource<ApiResponse<PermissionDecisionDto>>? DelayNextPost { get; set; }
        public TaskCompletionSource<ApiResponse<PermissionDecisionDto>>? DelayNextWrite { get; set; }
        public Task<ApiResponse<PermissionDecisionDto>> CheckAsync(string key, CancellationToken token)
        {
            if (key == "Sales.Receipts.Write" && DelayNextWrite != null)
            {
                var pending = DelayNextWrite; DelayNextWrite = null; return pending.Task;
            }
            if (key == "Sales.Receipts.Post" && DelayNextPost != null)
            {
                var pending = DelayNextPost; DelayNextPost = null; return pending.Task;
            }
            var allowed = key switch
            {
                "Sales.Receipts.Read" => Read,
                "Sales.Receipts.Write" => Write,
                "Sales.Receipts.Post" => Post,
                _ => throw new InvalidOperationException("Unexpected Sales permission")
            };
            return Task.FromResult(ApiResponse<PermissionDecisionDto>.Success(new PermissionDecisionDto(key, allowed)));
        }
    }

    private static SalesReceiptControl OpenProtected(Form form, TestStore store, IPermissionApiClient permissions,
        out SalesDraftRecovery recovery, SalesGuiApi? api = null)
    {
        var session = new SalesGuiSession();
        recovery = new SalesDraftRecovery(session, store);
        var control = new SalesReceiptControl(api ?? new SalesGuiApi(), session, new ImmediateUiDispatcher(),
            SalesGuiApi.Calculator(), SalesGuiApi.Lookup, permissions, new CatalogPresentationClient(), recovery);
        form.Size = new Size(1200, 760);
        form.Controls.Add(control); form.Show(); form.Activate(); System.Windows.Forms.Application.DoEvents();
        Wait(control.ActivateAsync(CancellationToken.None)); return control;
    }

    private static void Wait(Task task)
    {
        var until = DateTime.UtcNow.AddSeconds(6);
        while (!task.IsCompleted && DateTime.UtcNow < until) System.Windows.Forms.Application.DoEvents();
        Assert.True(task.IsCompleted); task.GetAwaiter().GetResult();
    }

    private sealed class TestStore : ISalesEditorCheckpointStore
    {
        public SalesEditorCheckpoint? Latest;
        private Guid? _stamp;
        public SalesEditorCheckpoint? Load(CurrentUserDto owner) => Latest;
        public void Replace(CurrentUserDto owner, Guid? expected, SalesEditorCheckpoint next)
        {
            if (expected != _stamp) throw new InvalidOperationException();
            next.Validate(); Latest = next; _stamp = next.Stamp;
        }
        public void Delete(CurrentUserDto owner, Guid expected)
        {
            if (expected != _stamp) throw new InvalidOperationException();
            Latest = null; _stamp = null;
        }
    }
}
