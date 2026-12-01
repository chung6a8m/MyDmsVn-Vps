using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using MyDmsVn.Contracts;
using MyDmsVn.Desktop.Application;
using Xunit;

namespace MyDmsVn.Desktop.Tests
{
    public sealed class CatalogViewModelTests
    {
        [Fact]
        public void Fresh_catalog_editors_track_raw_text_before_New_is_clicked()
        {
            using var product = CreateProduct(new FakeProductClient(), new ControllableDelay());
            using var customer = new CustomerCatalogViewModel(new SuccessfulCustomerClient(),
                new WeakReferenceMessenger(), new ImmediateUiDispatcher(), new DesktopNotificationCenter(), new ControllableDelay());
            using var employee = new EmployeeCatalogViewModel(new SuccessfulEmployeeClient(),
                new WeakReferenceMessenger(), new ImmediateUiDispatcher(), new DesktopNotificationCenter(), new ControllableDelay());
            using var warehouse = new WarehouseCatalogViewModel(new SuccessfulWarehouseClient(),
                new WeakReferenceMessenger(), new ImmediateUiDispatcher(), new DesktopNotificationCenter(), new ControllableDelay());
            Assert.False(product.IsDirty); Assert.False(customer.IsDirty);
            Assert.False(employee.IsDirty); Assert.False(warehouse.IsDirty);
            product.Code = "raw"; customer.Code = "raw"; employee.Code = "raw"; warehouse.Code = "raw";
            Assert.True(product.IsDirty); Assert.True(customer.IsDirty);
            Assert.True(employee.IsDirty); Assert.True(warehouse.IsDirty);
            product.Code = string.Empty; customer.Code = string.Empty;
            employee.Code = string.Empty; warehouse.Code = string.Empty;
            Assert.False(product.IsDirty); Assert.False(customer.IsDirty);
            Assert.False(employee.IsDirty); Assert.False(warehouse.IsDirty);
        }

        [Fact]
        public async Task Selected_product_stays_clean_until_a_field_changes_and_reverts()
        {
            using var vm = CreateProduct(new FakeProductClient(), new ControllableDelay());
            await vm.SelectAsync(1, CancellationToken.None);
            var accepted = vm.CaptureEditSnapshot();
            Assert.False(vm.IsDirty);
            vm.Name = "changed";
            Assert.True(vm.IsDirty);
            Assert.True(vm.EditorRevision > accepted.Revision);
            vm.Name = "P1 name";
            Assert.False(vm.IsDirty);
            Assert.True(vm.EditorRevision > accepted.Revision);
        }

        [Fact]
        public async Task Save_for_close_reports_confirmed_write_even_when_list_refresh_fails()
        {
            var client = new FakeProductClient
            {
                ListResponse = ApiResponse<PagedResult<ProductDto>>.Failure(
                    new ApiError(ApiStatusCode.InternalServerError, "Refresh.Failed", "Refresh failed.")),
            };
            using var vm = CreateProduct(client, new ControllableDelay());
            vm.BeginCreate(); vm.Code = "P1";
            var snapshot = vm.CaptureEditSnapshot();
            var outcome = await vm.SaveForCloseAsync(CancellationToken.None);
            Assert.Equal(WorkspaceSaveStatus.Saved, outcome.Status);
            Assert.True(outcome.RefreshFailed);
            Assert.Equal(snapshot.EditorIdentity, outcome.EditorIdentity);
            Assert.Equal(snapshot.Revision, outcome.SubmittedRevision);
            Assert.False(vm.IsDirty);
        }

        [Fact]
        public async Task Rejected_save_retains_raw_editor_text_and_dirty_state()
        {
            var client = new FakeProductClient { CreateResponse = ApiResponse<ProductDto>.Failure(DuplicateCodeError()) };
            using var vm = CreateProduct(client, new ControllableDelay());
            vm.BeginCreate(); vm.Code = "DUPLICATE";
            var outcome = await vm.SaveForCloseAsync(CancellationToken.None);
            Assert.Equal(WorkspaceSaveStatus.Rejected, outcome.Status);
            Assert.Equal("DUPLICATE", vm.Code);
            Assert.True(vm.IsDirty);
        }

        [Fact]
        public async Task Save_outcome_carries_submitted_revision_without_overwriting_newer_edits()
        {
            var client = new FakeProductClient { ControlCreateResponse = true };
            using var vm = CreateProduct(client, new ControllableDelay());
            vm.BeginCreate(); vm.Code = "P1";
            var snapshot = vm.CaptureEditSnapshot();
            var save = vm.SaveForCloseAsync(CancellationToken.None);
            vm.Name = "newer edit";
            client.CompleteCreate(Product(1, "P1"));
            var outcome = await save;
            Assert.Equal(WorkspaceSaveStatus.Saved, outcome.Status);
            Assert.Equal(snapshot.Revision, outcome.SubmittedRevision);
            Assert.Equal("newer edit", vm.Name);
            Assert.True(vm.IsDirty);
        }

        [Fact]
        public void Optional_fields_and_invalid_employee_user_text_drive_dirty_state_in_all_catalogs()
        {
            var messenger = new WeakReferenceMessenger();
            var dispatcher = new ImmediateUiDispatcher();
            var notifications = new DesktopNotificationCenter();
            var delay = new SystemAsyncDelay();
            using var customer = new CustomerCatalogViewModel(new SuccessfulCustomerClient(), messenger,
                dispatcher, notifications, delay);
            using var warehouse = new WarehouseCatalogViewModel(new SuccessfulWarehouseClient(), messenger,
                dispatcher, notifications, delay);
            using var employee = new EmployeeCatalogViewModel(new SuccessfulEmployeeClient(), messenger,
                dispatcher, notifications, delay);
            customer.BeginCreate(); warehouse.BeginCreate(); employee.BeginCreate();
            Assert.False(customer.IsDirty); Assert.False(warehouse.IsDirty); Assert.False(employee.IsDirty);
            customer.TaxCode = "raw tax";
            warehouse.Address = "raw address";
            employee.UserIdText = "invalid user id";
            Assert.True(customer.IsDirty); Assert.True(warehouse.IsDirty); Assert.True(employee.IsDirty);
            customer.TaxCode = null;
            warehouse.Address = null;
            employee.UserIdText = string.Empty;
            Assert.False(customer.IsDirty); Assert.False(warehouse.IsDirty); Assert.False(employee.IsDirty);
        }

        [Fact]
        public async Task Selected_customer_warehouse_and_employee_accept_every_loaded_field_as_clean()
        {
            var messenger = new WeakReferenceMessenger();
            var dispatcher = new ImmediateUiDispatcher();
            var notifications = new DesktopNotificationCenter();
            var delay = new SystemAsyncDelay();
            using var customer = new CustomerCatalogViewModel(new SuccessfulCustomerClient(), messenger,
                dispatcher, notifications, delay);
            using var warehouse = new WarehouseCatalogViewModel(new SuccessfulWarehouseClient(), messenger,
                dispatcher, notifications, delay);
            using var employee = new EmployeeCatalogViewModel(new SuccessfulEmployeeClient(), messenger,
                dispatcher, notifications, delay);
            await customer.SelectAsync(13, CancellationToken.None);
            await warehouse.SelectAsync(11, CancellationToken.None);
            await employee.SelectAsync(12, CancellationToken.None);
            Assert.False(customer.IsDirty); Assert.False(warehouse.IsDirty); Assert.False(employee.IsDirty);
            customer.TaxCode = "T2";
            warehouse.Address = "A2";
            employee.UserIdText = "22";
            Assert.True(customer.IsDirty); Assert.True(warehouse.IsDirty); Assert.True(employee.IsDirty);
        }

        [Fact]
        public async Task Canceled_before_write_and_indeterminate_write_have_distinct_outcomes()
        {
            var client = new FakeProductClient();
            using var vm = CreateProduct(client, new ControllableDelay());
            vm.BeginCreate(); vm.Code = "P1";
            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                var before = await vm.SaveForCloseAsync(canceled.Token);
                Assert.Equal(WorkspaceSaveStatus.CanceledBeforeMutation, before.Status);
            }
            client.CreateException = new InvalidOperationException("connection lost");
            var unknown = await vm.SaveForCloseAsync(CancellationToken.None);
            Assert.Equal(WorkspaceSaveStatus.Unknown, unknown.Status);
            Assert.True(vm.IsDirty);
        }
        [Fact]
        public async Task Busy_rejected_save_does_not_supersede_admitted_write_feedback()
        {
            using var scope = new WorkspaceFeedbackScope();
            var notifications = new WorkspaceFeedbackNotificationService(scope);
            var client = new FakeProductClient { ControlCreateResponse = true };
            var notices = new List<DesktopNotification>();
            scope.Published += (_, e) => notices.Add(e.Notification);
            using var vm = new ProductCatalogViewModel(client, new WeakReferenceMessenger(), new ImmediateUiDispatcher(), notifications, new ControllableDelay());
            vm.BeginCreate(); vm.Code = "P1";
            var admitted = vm.SaveAsync(CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => vm.SaveAsync(CancellationToken.None));
            client.CompleteCreate(Product(1, "P1")); await admitted;
            Assert.Equal(DesktopNotificationKind.Success, Assert.Single(notices).Kind);
        }
        [Fact]
        public async Task Old_document_success_does_not_emit_feedback_or_reload_new_document()
        {
            using var scope = new WorkspaceFeedbackScope(4);
            var notifications = new WorkspaceFeedbackNotificationService(scope);
            var client = new FakeProductClient { ControlCreateResponse = true };
            var messenger = new WeakReferenceMessenger();
            var messages = new List<CatalogChangedMessage>();
            messenger.Register<CatalogChangedMessage>(messages, (_, message) => messages.Add(message));
            int notices = 0; scope.Published += (_, __) => notices++;
            using var vm = new ProductCatalogViewModel(client, messenger, new ImmediateUiDispatcher(), notifications, new ControllableDelay());
            vm.BeginCreate(); vm.Code = "OLD";
            var save = vm.SaveAsync(CancellationToken.None);
            vm.BeginCreate(); vm.Code = "NEW";
            client.CompleteCreate(Product(1, "OLD")); await save;
            Assert.Empty(messages); Assert.Empty(client.ListRequests); Assert.Equal(0, notices);
            Assert.Equal("NEW", vm.Code); Assert.Null(vm.SelectedId);
        }
        [Fact]
        public async Task Workspace_feedback_reports_authoritative_save_before_refresh_failure()
        {
            using var scope = new WorkspaceFeedbackScope(4);
            var notifications = new WorkspaceFeedbackNotificationService(scope);
            var client = new FakeProductClient
            {
                ListResponse = ApiResponse<PagedResult<ProductDto>>.Failure(new ApiError(ApiStatusCode.InternalServerError, "Refresh.Failed", "Refresh failed.")),
            };
            var notices = new List<DesktopNotification>();
            scope.Published += (_, e) => notices.Add(e.Notification);
            using var vm = new ProductCatalogViewModel(client, new WeakReferenceMessenger(), new ImmediateUiDispatcher(), notifications, new ControllableDelay());
            vm.BeginCreate(); vm.Code = "P1"; vm.Name = "Product"; vm.Unit = "pcs";
            await vm.SaveAsync(CancellationToken.None);
            Assert.Equal(new[] { DesktopNotificationKind.Success, DesktopNotificationKind.Error,
                DesktopNotificationKind.Warning }, notices.Select(n => n.Kind));
            Assert.Equal(1, vm.SelectedId);
            Assert.Equal("Refresh failed.", notices[1].Message);
            Assert.Contains("was saved", notices[2].Message);
        }

        [Fact]
        public async Task Workspace_feedback_reports_authoritative_active_change_before_refresh_failure()
        {
            using var scope = new WorkspaceFeedbackScope(4);
            var notifications = new WorkspaceFeedbackNotificationService(scope);
            var client = new FakeProductClient
            {
                ListResponse = ApiResponse<PagedResult<ProductDto>>.Failure(
                    new ApiError(ApiStatusCode.InternalServerError, "Refresh.Failed", "Refresh failed.")),
            };
            var notices = new List<DesktopNotification>();
            scope.Published += (_, e) => notices.Add(e.Notification);
            using var vm = new ProductCatalogViewModel(client, new WeakReferenceMessenger(),
                new ImmediateUiDispatcher(), notifications, new ControllableDelay());
            await vm.SetActiveAsync(1, false, CancellationToken.None);
            Assert.Equal(new[] { DesktopNotificationKind.Success, DesktopNotificationKind.Error },
                notices.Select(n => n.Kind));
            Assert.Equal("Deactivated successfully.", notices[0].Message);
            Assert.Equal("Refresh failed.", notices[1].Message);
        }

        [Fact]
        public async Task Workspace_feedback_captures_query_without_control_or_selected_tab()
        {
            using var scope = new WorkspaceFeedbackScope(4);
            var notifications = new WorkspaceFeedbackNotificationService(scope);
            var client = new FakeProductClient
            {
                ListResponse = ApiResponse<PagedResult<ProductDto>>.Failure(new ApiError(ApiStatusCode.InternalServerError, "Refresh.Failed", "Refresh failed.")),
            };
            var notices = new List<WorkspaceFeedbackEventArgs>();
            scope.Published += (_, e) => notices.Add(e);
            using var vm = new ProductCatalogViewModel(client, new WeakReferenceMessenger(), new ImmediateUiDispatcher(), notifications, new ControllableDelay());
            await vm.RefreshAsync(CancellationToken.None);
            Assert.Equal(scope.WorkspaceId, Assert.Single(notices).Context.WorkspaceId);
            Assert.Equal(WorkspaceOperationKind.Query, notices[0].Context.Kind);
        }
        [Fact]
        public async Task Product_create_update_and_set_active_publish_one_typed_message_after_each_success()
        {
            var client = new FakeProductClient
            {
                CreateResponse = ApiResponse<ProductDto>.Success(Product(10, "P10")),
                GetResponse = ApiResponse<ProductDto>.Success(Product(10, "P10")),
                UpdateResponse = ApiResponse<ProductDto>.Success(Product(10, "P10U")),
                SetActiveResponse = ApiResponse<UnitResponse>.Success(UnitResponse.Value),
            };
            var messenger = new WeakReferenceMessenger();
            var messages = new List<CatalogChangedMessage>();
            var recipient = messages;
            messenger.Register<CatalogChangedMessage>(recipient, (_, message) => messages.Add(message));
            using (var viewModel = CreateProduct(client, new ControllableDelay(), messenger))
            {
                viewModel.BeginCreate();
                viewModel.Code = "P10";
                viewModel.Name = "Product 10";
                viewModel.Unit = "pcs";
                await viewModel.SaveAsync(CancellationToken.None);

                await viewModel.SelectAsync(10, CancellationToken.None);
                viewModel.Code = "P10U";
                await viewModel.SaveAsync(CancellationToken.None);
                await viewModel.SetActiveAsync(10, false, CancellationToken.None);

                Assert.Equal(3, messages.Count);
                Assert.All(messages, message => Assert.Equal(CatalogKind.Product, message.CatalogKind));
                Assert.Equal(
                    new[]
                    {
                        CatalogChangeOperation.Created,
                        CatalogChangeOperation.Updated,
                        CatalogChangeOperation.ActiveStatusChanged,
                    },
                    messages.Select(message => message.Operation));
                Assert.All(messages, message => Assert.Equal(10, message.EntityId));
                Assert.Equal(3, client.ListRequests.Count);
            }
        }

        [Fact]
        public async Task Failed_validation_conflict_exception_and_cancellation_publish_no_messages()
        {
            var validation = new ApiError(
                ApiStatusCode.BadRequest,
                "ValidationError",
                "Correct the fields.",
                new[] { new ApiErrorDetail("Validation.Required", "Code is required.", "code") });
            var client = new FakeProductClient
            {
                CreateResponse = ApiResponse<ProductDto>.Failure(validation),
                SetActiveResponse = ApiResponse<UnitResponse>.Failure(
                    new ApiError(ApiStatusCode.Conflict, "Product.Conflict", "Conflict.")),
            };
            var messenger = new WeakReferenceMessenger();
            var messages = new List<CatalogChangedMessage>();
            var recipient = messages;
            messenger.Register<CatalogChangedMessage>(recipient, (_, message) => messages.Add(message));
            using (var viewModel = CreateProduct(client, new ControllableDelay(), messenger))
            {
                viewModel.BeginCreate();
                await viewModel.SaveAsync(CancellationToken.None);
                Assert.Equal("Code is required.", Assert.Single(viewModel.GetErrors("code")));

                await viewModel.SetActiveAsync(1, false, CancellationToken.None);
                client.CreateException = new InvalidOperationException("failure");
                await viewModel.SaveAsync(CancellationToken.None);
                using (var cancellation = new CancellationTokenSource())
                {
                    cancellation.Cancel();
                    await viewModel.SaveAsync(cancellation.Token);
                }

                Assert.Empty(messages);
            }
        }

        [Fact]
        public async Task Every_catalog_create_publishes_its_own_kind_and_entity_id()
        {
            var messenger = new WeakReferenceMessenger();
            var messages = new List<CatalogChangedMessage>();
            var recipient = messages;
            messenger.Register<CatalogChangedMessage>(recipient, (_, message) => messages.Add(message));
            var dispatcher = new ImmediateUiDispatcher();
            var notifications = new DesktopNotificationCenter();
            var delay = new SystemAsyncDelay();

            using (var warehouse = new WarehouseCatalogViewModel(
                new SuccessfulWarehouseClient(), messenger, dispatcher, notifications, delay, TimeSpan.Zero))
            using (var employee = new EmployeeCatalogViewModel(
                new SuccessfulEmployeeClient(), messenger, dispatcher, notifications, delay, TimeSpan.Zero))
            using (var customer = new CustomerCatalogViewModel(
                new SuccessfulCustomerClient(), messenger, dispatcher, notifications, delay, TimeSpan.Zero))
            {
                warehouse.BeginCreate();
                warehouse.Code = "W11";
                warehouse.Name = "Warehouse";
                employee.BeginCreate();
                employee.Code = "E12";
                employee.Name = "Employee";
                customer.BeginCreate();
                customer.Code = "C13";
                customer.Name = "Customer";

                await warehouse.SaveAsync(CancellationToken.None);
                await employee.SaveAsync(CancellationToken.None);
                await customer.SaveAsync(CancellationToken.None);
            }

            Assert.Equal(
                new[]
                {
                    (CatalogKind.Warehouse, 11),
                    (CatalogKind.Employee, 12),
                    (CatalogKind.Customer, 13),
                },
                messages.Select(message => (message.CatalogKind, message.EntityId)));
            Assert.All(messages, message => Assert.Equal(CatalogChangeOperation.Created, message.Operation));
        }

        [Fact]
        public async Task Warehouse_and_employee_status_changes_publish_typed_messages()
        {
            var messenger = new WeakReferenceMessenger();
            var messages = new List<CatalogChangedMessage>();
            var recipient = messages;
            messenger.Register<CatalogChangedMessage>(recipient, (_, message) => messages.Add(message));
            var dispatcher = new ImmediateUiDispatcher();
            var notifications = new DesktopNotificationCenter();
            var delay = new SystemAsyncDelay();

            using (var warehouse = new WarehouseCatalogViewModel(
                new SuccessfulWarehouseClient(), messenger, dispatcher, notifications, delay, TimeSpan.Zero))
            using (var employee = new EmployeeCatalogViewModel(
                new SuccessfulEmployeeClient(), messenger, dispatcher, notifications, delay, TimeSpan.Zero))
            {
                await warehouse.SetActiveAsync(11, false, CancellationToken.None);
                await employee.SetActiveAsync(12, false, CancellationToken.None);
                await warehouse.SetActiveAsync(11, true, CancellationToken.None);
                await employee.SetActiveAsync(12, true, CancellationToken.None);
            }

            Assert.Equal(
                new[]
                {
                    (CatalogKind.Warehouse, 11),
                    (CatalogKind.Employee, 12),
                    (CatalogKind.Warehouse, 11),
                    (CatalogKind.Employee, 12),
                },
                messages.Select(message => (message.CatalogKind, message.EntityId)));
            Assert.All(messages, message =>
                Assert.Equal(CatalogChangeOperation.ActiveStatusChanged, message.Operation));
        }

        [Fact]
        public async Task Employee_user_id_rejects_invalid_text_and_blank_explicitly_unlinks()
        {
            var client = new SuccessfulEmployeeClient();
            using (var employee = new EmployeeCatalogViewModel(
                client,
                new WeakReferenceMessenger(),
                new ImmediateUiDispatcher(),
                new DesktopNotificationCenter(),
                new SystemAsyncDelay(),
                TimeSpan.Zero))
            {
                employee.BeginCreate();
                employee.Code = "E12";
                employee.Name = "Employee";
                employee.UserIdText = "not-a-number";
                await employee.SaveAsync(CancellationToken.None);
                Assert.Equal("User ID must be a positive whole number.", Assert.Single(employee.GetErrors("userId")));
                Assert.Equal(0, client.CreateCount);

                employee.UserIdText = "999999999999999999999";
                await employee.SaveAsync(CancellationToken.None);
                Assert.Equal(0, client.CreateCount);

                employee.UserIdText = string.Empty;
                await employee.SaveAsync(CancellationToken.None);
                Assert.Equal(1, client.CreateCount);
                Assert.Null(client.LastRequest!.UserId);
            }
        }

        [Fact]
        public async Task Rapid_search_uses_300ms_debounce_issues_one_query_and_resets_page()
        {
            var client = new FakeProductClient();
            var delay = new ControllableDelay();
            using (var viewModel = CreateProduct(client, delay))
            {
                await viewModel.MoveToPageAsync(3, CancellationToken.None);
                client.ListRequests.Clear();

                var first = viewModel.SetSearch("s");
                var second = viewModel.SetSearch("sp");
                Assert.Empty(client.ListRequests);

                delay.ReleaseLatest();
                await Task.WhenAll(first, second);

                var request = Assert.Single(client.ListRequests);
                Assert.Equal("sp", request.Search);
                Assert.Equal(1, request.PageNumber);
                Assert.Equal(TimeSpan.FromMilliseconds(300), delay.LatestInterval);
            }
        }

        [Fact]
        public async Task Refresh_is_immediate_and_preserves_the_current_page()
        {
            var client = new FakeProductClient();
            using (var viewModel = CreateProduct(client, new ControllableDelay()))
            {
                await viewModel.MoveToPageAsync(2, CancellationToken.None);
                client.ListRequests.Clear();

                await viewModel.RefreshAsync(CancellationToken.None);

                var request = Assert.Single(client.ListRequests);
                Assert.Equal(2, request.PageNumber);
            }
        }

        [Fact]
        public async Task Late_old_list_response_cannot_overwrite_newer_items()
        {
            var client = new FakeProductClient { ControlListResponses = true };
            using (var viewModel = CreateProduct(client, new ControllableDelay()))
            {
                var oldLoad = viewModel.RefreshAsync(CancellationToken.None);
                var newLoad = viewModel.RefreshAsync(CancellationToken.None);
                client.CompleteList(1, Product(2, "NEW"));
                await newLoad;
                client.CompleteList(0, Product(1, "OLD"));
                await oldLoad;

                Assert.Equal(2, Assert.Single(viewModel.Items).Id);
            }
        }

        [Fact]
        public async Task Search_intent_invalidates_an_inflight_refresh_before_debounce_elapses()
        {
            var client = new FakeProductClient { ControlListResponses = true };
            var delay = new ControllableDelay();
            using (var viewModel = CreateProduct(client, delay))
            {
                var refresh = viewModel.RefreshAsync(CancellationToken.None);
                var search = viewModel.SetSearch("new");

                client.CompleteList(0, Product(1, "OLD"));
                await refresh;
                Assert.Empty(viewModel.Items);

                delay.ReleaseLatest();
                await WaitUntilAsync(() => client.ControlledListCount == 2);
                client.CompleteList(1, Product(2, "NEW"));
                await search;
                Assert.Equal(2, Assert.Single(viewModel.Items).Id);
            }
        }

        [Fact]
        public async Task Search_cancels_a_pending_message_reload_instead_of_querying_twice()
        {
            var client = new FakeProductClient();
            var delay = new ControllableDelay();
            var messenger = new WeakReferenceMessenger();
            using (var viewModel = CreateProduct(client, delay, messenger))
            {
                messenger.Send(new CatalogChangedMessage(
                    CatalogKind.Product,
                    1,
                    CatalogChangeOperation.Updated));
                var search = viewModel.SetSearch("new");

                delay.Release(0);
                delay.ReleaseLatest();
                await search;

                var request = Assert.Single(client.ListRequests);
                Assert.Equal("new", request.Search);
            }
        }

        [Fact]
        public async Task Explicit_refresh_cancels_a_pending_message_reload_instead_of_querying_twice()
        {
            var client = new FakeProductClient();
            var delay = new ControllableDelay();
            var messenger = new WeakReferenceMessenger();
            using (var viewModel = CreateProduct(client, delay, messenger))
            {
                messenger.Send(new CatalogChangedMessage(
                    CatalogKind.Product,
                    1,
                    CatalogChangeOperation.Updated));

                await viewModel.RefreshAsync(CancellationToken.None);
                delay.Release(0);
                await Task.Delay(50);

                Assert.Single(client.ListRequests);
            }
        }

        [Fact]
        public async Task Search_supersedes_a_message_reload_callback_already_queued_for_ui_dispatch()
        {
            var client = new FakeProductClient();
            var delay = new ControllableDelay();
            var messenger = new WeakReferenceMessenger();
            var dispatcher = new SwitchableUiDispatcher { Defer = true };
            using (var viewModel = new ProductCatalogViewModel(
                client,
                messenger,
                dispatcher,
                new DesktopNotificationCenter(),
                delay))
            {
                messenger.Send(new CatalogChangedMessage(
                    CatalogKind.Product,
                    1,
                    CatalogChangeOperation.Updated));
                var search = viewModel.SetSearch("new");

                dispatcher.RunNext();
                dispatcher.Defer = false;
                delay.ReleaseAll();
                await search;
                await Task.Delay(50);

                var request = Assert.Single(client.ListRequests);
                Assert.Equal("new", request.Search);
            }
        }

        [Fact]
        public async Task Message_reload_supersedes_a_search_scheduled_from_another_thread()
        {
            var client = new FakeProductClient();
            var delay = new ControllableDelay();
            var messenger = new WeakReferenceMessenger();
            using (var viewModel = CreateProduct(client, delay, messenger))
            {
                var search = viewModel.SetSearch("new");
                await WaitUntilAsync(() => delay.PendingCount == 1);

                await Task.Run(() => messenger.Send(new CatalogChangedMessage(
                    CatalogKind.Product,
                    1,
                    CatalogChangeOperation.Updated)));
                await WaitUntilAsync(() => delay.PendingCount == 2);

                delay.ReleaseAll();
                await search;
                await WaitUntilAsync(() => client.ListRequests.Count >= 1);

                Assert.Single(client.ListRequests);
            }
        }

        [Fact]
        public async Task Catalog_messages_refresh_other_open_lists_and_stop_after_disposal()
        {
            var messenger = new WeakReferenceMessenger();
            var firstDelay = new ControllableDelay();
            var secondDelay = new ControllableDelay();
            var firstClient = new FakeProductClient();
            var secondClient = new FakeProductClient();
            var first = CreateProduct(firstClient, firstDelay, messenger);
            using (var second = CreateProduct(secondClient, secondDelay, messenger))
            {
                messenger.Send(new CatalogChangedMessage(
                    CatalogKind.Product,
                    1,
                    CatalogChangeOperation.Updated));
                firstDelay.ReleaseLatest();
                secondDelay.ReleaseLatest();
                await WaitUntilAsync(() =>
                    firstClient.ListRequests.Count == 1 &&
                    secondClient.ListRequests.Count == 1);
                Assert.Single(firstClient.ListRequests);
                Assert.Single(secondClient.ListRequests);

                first.Dispose();
                messenger.Send(new CatalogChangedMessage(
                    CatalogKind.Product,
                    2,
                    CatalogChangeOperation.Updated));
                secondDelay.ReleaseLatest();
                await WaitUntilAsync(() => secondClient.ListRequests.Count == 2);
                Assert.Single(firstClient.ListRequests);
                Assert.Equal(2, secondClient.ListRequests.Count);
            }
        }

        [Fact]
        public async Task Late_selection_cannot_replace_a_newer_selection_or_new_editor()
        {
            var client = new FakeProductClient { ControlGetResponses = true };
            using (var viewModel = CreateProduct(client, new ControllableDelay()))
            {
                var first = viewModel.SelectAsync(1, CancellationToken.None);
                var second = viewModel.SelectAsync(2, CancellationToken.None);
                client.CompleteGet(1, Product(2, "P2"));
                await second;
                client.CompleteGet(0, Product(1, "P1"));
                await first;
                Assert.Equal(2, viewModel.SelectedId);

                var late = viewModel.SelectAsync(3, CancellationToken.None);
                viewModel.BeginCreate();
                client.CompleteGet(2, Product(3, "P3"));
                await late;
                Assert.Null(viewModel.SelectedId);
                Assert.Equal(string.Empty, viewModel.Code);
            }
        }

        [Fact]
        public async Task Older_selection_cleanup_cannot_clear_a_newer_selection_loading_state()
        {
            var client = new FakeProductClient { ControlGetResponses = true };
            var dispatcher = new SwitchableUiDispatcher { Defer = true };
            using (var viewModel = new ProductCatalogViewModel(
                client,
                new WeakReferenceMessenger(),
                dispatcher,
                new DesktopNotificationCenter(),
                new ControllableDelay()))
            {
                var first = viewModel.SelectAsync(1, CancellationToken.None);
                await WaitUntilAsync(() => dispatcher.PendingCount == 1);
                dispatcher.RunNext();
                await WaitUntilAsync(() => client.ControlledGetCount == 1);
                Assert.True(viewModel.IsEditorLoading);

                client.CompleteGet(0, Product(1, "P1"));
                await WaitUntilAsync(() => dispatcher.PendingCount == 1);
                dispatcher.RunNext();
                await WaitUntilAsync(() => dispatcher.PendingCount == 1);

                var second = viewModel.SelectAsync(2, CancellationToken.None);
                await WaitUntilAsync(() => dispatcher.PendingCount == 2);
                dispatcher.RunNext();

                Assert.True(viewModel.IsEditorLoading);

                dispatcher.RunNext();
                await WaitUntilAsync(() => client.ControlledGetCount == 2);
                client.CompleteGet(1, Product(2, "P2"));
                await WaitUntilAsync(() => dispatcher.PendingCount == 1);
                dispatcher.RunNext();
                await WaitUntilAsync(() => dispatcher.PendingCount == 1);
                dispatcher.RunNext();
                await Task.WhenAll(first, second);

                Assert.False(viewModel.IsEditorLoading);
                Assert.Equal(2, viewModel.SelectedId);
            }
        }

        [Fact]
        public async Task Detail_load_exception_is_reported_without_faulting_the_selection_task()
        {
            const string secret = "Server=db;Password=secret";
            var client = new FakeProductClient
            {
                GetException = new InvalidOperationException(secret),
            };
            var notifications = new DesktopNotificationCenter();
            var reporter = new CapturingDesktopExceptionReporter("catalog-support-id");
            using (var viewModel = new ProductCatalogViewModel(
                client,
                new WeakReferenceMessenger(),
                new ImmediateUiDispatcher(),
                notifications,
                new ControllableDelay(),
                exceptionReporter: reporter))
            {
                await viewModel.SelectAsync(1, CancellationToken.None);

                Assert.Equal(DesktopNotificationKind.Error, notifications.LastNotification!.Kind);
                Assert.DoesNotContain(secret, notifications.LastNotification.Message);
                Assert.Contains("catalog-support-id", notifications.LastNotification.Message);
                Assert.Same(client.GetException, reporter.Exception);
                Assert.Equal(nameof(ProductCatalogViewModel), reporter.OperationName);
            }
        }

        [Fact]
        public async Task Canceled_selection_suppresses_a_detail_error_already_queued_for_ui_dispatch()
        {
            var client = new FakeProductClient
            {
                GetException = new InvalidOperationException("detail unavailable"),
            };
            var dispatcher = new SwitchableUiDispatcher { Defer = true };
            var notifications = new DesktopNotificationCenter();
            using (var cancellation = new CancellationTokenSource())
            using (var viewModel = new ProductCatalogViewModel(
                client,
                new WeakReferenceMessenger(),
                dispatcher,
                notifications,
                new ControllableDelay()))
            {
                var selection = viewModel.SelectAsync(1, cancellation.Token);
                await WaitUntilAsync(() => dispatcher.PendingCount == 1);

                cancellation.Cancel();
                dispatcher.RunNext();
                await WaitUntilAsync(() => dispatcher.PendingCount == 1);
                dispatcher.RunNext();
                await selection;

                Assert.Null(notifications.LastNotification);
                Assert.False(viewModel.IsEditorLoading);
            }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task Delayed_save_error_cannot_restore_validation_after_editor_replacement(bool select, bool unexpected)
        {
            var client = new FakeProductClient { ControlCreateResponse = true };
            var notifications = new DesktopNotificationCenter();
            using (var viewModel = new ProductCatalogViewModel(client, new WeakReferenceMessenger(),
                new ImmediateUiDispatcher(), notifications, new ControllableDelay()))
            {
                viewModel.Code = "DUP";
                var saving = viewModel.SaveAsync(CancellationToken.None);
                if (select) await viewModel.SelectAsync(2, CancellationToken.None);
                else viewModel.BeginCreate();
                if (unexpected) client.FailCreate(new InvalidOperationException("old save failed"));
                else client.CompleteCreateError(DuplicateCodeError());
                await saving;
                Assert.False(viewModel.HasErrors);
                Assert.Null(viewModel.ErrorMessage);
                Assert.Null(notifications.LastNotification);
                Assert.Equal(select ? "P1" : string.Empty, viewModel.Code);
            }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task Queued_save_error_is_rechecked_at_dispatch_after_new_document_or_disposal(bool unexpected, bool dispose)
        {
            var client = new FakeProductClient { ControlCreateResponse = true };
            var dispatcher = new SwitchableUiDispatcher { Defer = true };
            var notifications = new DesktopNotificationCenter();
            using (var viewModel = new ProductCatalogViewModel(client, new WeakReferenceMessenger(),
                dispatcher, notifications, new ControllableDelay()))
            {
                var saving = viewModel.SaveAsync(CancellationToken.None);
                if (unexpected) client.FailCreate(new InvalidOperationException("old failure"));
                else client.CompleteCreateError(DuplicateCodeError());
                await WaitUntilAsync(() => dispatcher.PendingCount == 1);
                if (dispose) viewModel.Dispose();
                else viewModel.BeginCreate();
                dispatcher.RunNext();
                await saving;
                Assert.False(viewModel.HasErrors);
                Assert.Null(viewModel.ErrorMessage);
                Assert.Null(notifications.LastNotification);
            }
        }

        [Fact]
        public async Task Editing_code_clears_only_its_error_and_retains_attempted_fields_and_summary()
        {
            var error = new ApiError(ApiStatusCode.Conflict, "Product.DuplicateCode", "Correct fields.",
                new[] { new ApiErrorDetail("Product.DuplicateCode", "Duplicate code.", "code"),
                    new ApiErrorDetail("Validation.Required", "Name error.", "name") });
            var client = new FakeProductClient { CreateResponse = ApiResponse<ProductDto>.Failure(error) };
            using (var viewModel = CreateProduct(client, new ControllableDelay()))
            {
                viewModel.Code = "DUP";
                viewModel.Name = "Attempted name";
                viewModel.Unit = "Box";
                await viewModel.SaveAsync(CancellationToken.None);
                Assert.Equal("DUP", viewModel.Code);
                Assert.Equal("Attempted name", viewModel.Name);
                Assert.Equal("Box", viewModel.Unit);
                var changed = new List<string?>();
                viewModel.ErrorsChanged += (_, args) => changed.Add(args.PropertyName);
                viewModel.Code = "DUP";
                Assert.Single(viewModel.GetErrors("code"));
                viewModel.Code = "NEW";
                Assert.Empty(viewModel.GetErrors("code"));
                Assert.Single(viewModel.GetErrors("name"));
                Assert.True(viewModel.HasErrors);
                Assert.Equal("Correct fields.", viewModel.ErrorMessage);
                Assert.Equal(new[] { "code" }, changed);
            }
        }

        private static ApiError DuplicateCodeError() => new ApiError(ApiStatusCode.Conflict,
            "Product.DuplicateCode", "Duplicate code.",
            new[] { new ApiErrorDetail("Product.DuplicateCode", "Duplicate code.", "code") });

        [Fact]
        public async Task Begin_create_clears_validation_from_the_previous_editor_context()
        {
            var client = new FakeProductClient
            {
                CreateResponse = ApiResponse<ProductDto>.Failure(
                    new ApiError(
                        ApiStatusCode.BadRequest,
                        "ValidationError",
                        "Correct the fields.",
                        new[]
                        {
                            new ApiErrorDetail(
                                "Validation.Required",
                                "Code is required.",
                                "code"),
                        })),
            };
            using (var viewModel = CreateProduct(client, new ControllableDelay()))
            {
                await viewModel.SaveAsync(CancellationToken.None);
                Assert.True(viewModel.HasErrors);
                Assert.Equal("Correct the fields.", viewModel.ErrorMessage);

                viewModel.BeginCreate();

                Assert.False(viewModel.HasErrors);
                Assert.Null(viewModel.ErrorMessage);
                Assert.Empty(viewModel.GetErrors("code"));
            }
        }

        [Fact]
        public async Task Successful_selection_clears_validation_from_the_previous_editor_context()
        {
            var client = new FakeProductClient
            {
                CreateResponse = ApiResponse<ProductDto>.Failure(
                    new ApiError(
                        ApiStatusCode.BadRequest,
                        "ValidationError",
                        "Correct the fields.",
                        new[]
                        {
                            new ApiErrorDetail(
                                "Validation.Required",
                                "Code is required.",
                                "code"),
                        })),
                GetResponse = ApiResponse<ProductDto>.Success(Product(2, "P2")),
            };
            using (var viewModel = CreateProduct(client, new ControllableDelay()))
            {
                await viewModel.SaveAsync(CancellationToken.None);
                Assert.True(viewModel.HasErrors);

                await viewModel.SelectAsync(2, CancellationToken.None);

                Assert.Equal(2, viewModel.SelectedId);
                Assert.False(viewModel.HasErrors);
                Assert.Null(viewModel.ErrorMessage);
                Assert.Empty(viewModel.GetErrors("code"));
            }
        }

        [Fact]
        public async Task Dispose_during_save_suppresses_late_editor_updates_messages_and_notifications()
        {
            var client = new FakeProductClient { ControlCreateResponse = true };
            var messenger = new WeakReferenceMessenger();
            var messages = new List<CatalogChangedMessage>();
            var recipient = messages;
            messenger.Register<CatalogChangedMessage>(recipient, (_, message) => messages.Add(message));
            var notifications = new DesktopNotificationCenter();
            var viewModel = new ProductCatalogViewModel(
                client,
                messenger,
                new ImmediateUiDispatcher(),
                notifications,
                new ControllableDelay());
            viewModel.BeginCreate();
            viewModel.Code = "P-LATE";
            viewModel.Name = "Late";
            viewModel.Unit = "pcs";
            var save = viewModel.SaveAsync(CancellationToken.None);

            viewModel.Dispose();
            client.CompleteCreate(Product(99, "P-LATE"));
            await save;

            Assert.Null(viewModel.SelectedId);
            Assert.Empty(messages);
            Assert.Null(notifications.LastNotification);
        }

        [Fact]
        public async Task Dispose_during_save_suppresses_a_late_client_exception()
        {
            var client = new FakeProductClient { ControlCreateResponse = true };
            var notifications = new DesktopNotificationCenter();
            var viewModel = new ProductCatalogViewModel(
                client,
                new WeakReferenceMessenger(),
                new ImmediateUiDispatcher(),
                notifications,
                new ControllableDelay());
            viewModel.BeginCreate();
            var save = viewModel.SaveAsync(CancellationToken.None);

            viewModel.Dispose();
            var propertyChangesAfterDispose = 0;
            viewModel.PropertyChanged += (_, __) => propertyChangesAfterDispose++;
            client.FailCreate(new InvalidOperationException("late failure"));
            await save;

            Assert.Null(notifications.LastNotification);
            Assert.Equal(0, propertyChangesAfterDispose);
        }

        [Fact]
        public async Task Cancel_stops_an_active_refresh_even_when_client_ignores_cancellation()
        {
            var client = new FakeProductClient { ControlListResponses = true };
            using (var viewModel = CreateProduct(client, new ControllableDelay()))
            {
                var refresh = viewModel.RefreshAsync(CancellationToken.None);
                viewModel.Cancel();
                client.CompleteList(0, Product(1, "LATE"));
                await refresh;

                Assert.Empty(viewModel.Items);
                Assert.False(viewModel.IsLoading);
            }
        }

        [Fact]
        public async Task Queued_list_error_is_discarded_when_view_model_is_disposed_before_ui_dispatch()
        {
            var client = new FakeProductClient { ControlListResponses = true };
            var dispatcher = new SwitchableUiDispatcher();
            var notifications = new DesktopNotificationCenter();
            var viewModel = new ProductCatalogViewModel(
                client,
                new WeakReferenceMessenger(),
                dispatcher,
                notifications,
                new ControllableDelay());
            var refresh = viewModel.RefreshAsync(CancellationToken.None);
            dispatcher.Defer = true;
            client.FailList(0, new InvalidOperationException("late list failure"));
            await WaitUntilAsync(() => dispatcher.PendingCount == 1);

            viewModel.Dispose();
            dispatcher.RunNext();
            await refresh;

            Assert.Null(notifications.LastNotification);
        }

        [Fact]
        public async Task List_failure_sets_error_and_disposal_blocks_late_updates()
        {
            var failureClient = new FakeProductClient
            {
                ListResponse = ApiResponse<PagedResult<ProductDto>>.Failure(
                    new ApiError(ApiStatusCode.Forbidden, "Auth.Forbidden", "Access denied.")),
            };
            using (var failed = CreateProduct(failureClient, new ControllableDelay()))
            {
                await failed.RefreshAsync(CancellationToken.None);
                Assert.Equal("Access denied.", failed.ErrorMessage);
                Assert.Empty(failed.Items);
            }

            var lateClient = new FakeProductClient { ControlListResponses = true };
            var disposed = CreateProduct(lateClient, new ControllableDelay());
            var pending = disposed.RefreshAsync(CancellationToken.None);
            disposed.Dispose();
            lateClient.CompleteList(0, Product(3, "LATE"));
            await pending;
            Assert.Empty(disposed.Items);
        }

        private static ProductCatalogViewModel CreateProduct(
            IProductApiClient client,
            IAsyncDelay delay,
            IMessenger? messenger = null)
        {
            return new ProductCatalogViewModel(
                client,
                messenger ?? new WeakReferenceMessenger(),
                new ImmediateUiDispatcher(),
                new DesktopNotificationCenter(),
                delay);
        }

        private static ProductDto Product(int id, string code)
        {
            return new ProductDto(id, code, code + " name", "pcs", true);
        }

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            var timeout = DateTime.UtcNow.AddSeconds(5);
            while (!condition())
            {
                if (DateTime.UtcNow >= timeout)
                {
                    throw new TimeoutException("The expected asynchronous condition was not reached.");
                }

                await Task.Delay(10);
            }
        }

        private sealed class CapturingDesktopExceptionReporter : IDesktopExceptionReporter
        {
            private readonly string _correlationId;

            public CapturingDesktopExceptionReporter(string correlationId)
            {
                _correlationId = correlationId;
            }

            public string? OperationName { get; private set; }
            public Exception? Exception { get; private set; }

            public string Report(string operationName, Exception exception)
            {
                OperationName = operationName;
                Exception = exception;
                return _correlationId;
            }
        }

        private sealed class ControllableDelay : IAsyncDelay
        {
            private readonly object _sync = new object();
            private readonly List<TaskCompletionSource<bool>> _pending =
                new List<TaskCompletionSource<bool>>();

            public TimeSpan LatestInterval { get; private set; }

            public int PendingCount
            {
                get
                {
                    lock (_sync)
                    {
                        return _pending.Count;
                    }
                }
            }

            public Task DelayAsync(TimeSpan interval, CancellationToken cancellationToken)
            {
                LatestInterval = interval;
                var completion = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                cancellationToken.Register(() => completion.TrySetCanceled());
                lock (_sync)
                {
                    _pending.Add(completion);
                }

                return completion.Task;
            }

            public void ReleaseLatest()
            {
                TaskCompletionSource<bool> completion;
                lock (_sync)
                {
                    completion = _pending[_pending.Count - 1];
                }

                completion.TrySetResult(true);
            }

            public void Release(int index)
            {
                TaskCompletionSource<bool> completion;
                lock (_sync)
                {
                    completion = _pending[index];
                }

                completion.TrySetResult(true);
            }

            public void ReleaseAll()
            {
                TaskCompletionSource<bool>[] pending;
                lock (_sync)
                {
                    pending = _pending.ToArray();
                }

                foreach (var completion in pending)
                {
                    completion.TrySetResult(true);
                }
            }
        }

        [Fact]
        public async Task Versioned_catalog_editor_keeps_original_token_and_draft_until_explicit_reload()
        {
            const string v1 = "AAAAAAAAAAE=";
            const string v2 = "AAAAAAAAAAI=";
            const string v3 = "AAAAAAAAAAM=";
            var client = new FakeProductClient
            {
                GetResponse = ApiResponse<ProductDto>.Success(new ProductDto(1, "P1", "Original", "kg", true) { RowVersion = v1 }),
                ListResponse = ApiResponse<PagedResult<ProductDto>>.Success(new PagedResult<ProductDto>(
                    new[] { new ProductDto(1, "P1", "Server change", "kg", true) { RowVersion = v2 } }, 1, 25, 1)),
                UpdateResponse = ApiResponse<ProductDto>.Failure(new ApiError(ApiStatusCode.Conflict, CatalogRowVersion.ConflictCode, "Stale"))
            };
            using var vm = CreateProduct(client, new ControllableDelay());
            await vm.SelectAsync(1, CancellationToken.None);
            vm.Name = "My unsaved edit";
            await vm.RefreshAsync(CancellationToken.None);
            Assert.Equal(v1, vm.CaptureEditSnapshot().RowVersion);
            await vm.SaveAsync(CancellationToken.None);
            Assert.Equal(v1, Assert.Single(client.VersionedUpdates));
            Assert.Equal("My unsaved edit", vm.Name);
            Assert.True(vm.IsDirty);
            Assert.True(vm.VersionReloadRequired);
            await vm.SaveAsync(CancellationToken.None);
            await vm.SetActiveAsync(1, false, CancellationToken.None);
            Assert.Single(client.VersionedUpdates);
            Assert.Empty(client.VersionedActiveChanges);
            client.GetResponse = ApiResponse<ProductDto>.Success(new ProductDto(1, "P1", "Server change", "kg", true) { RowVersion = v2 });
            await vm.SelectAsync(1, CancellationToken.None);
            Assert.False(vm.VersionReloadRequired);
            Assert.Equal(v2, vm.CaptureEditSnapshot().RowVersion);
            Assert.Equal("Server change", vm.Name);
            vm.Name = "Reviewed edit";
            client.UpdateResponse = ApiResponse<ProductDto>.Success(new ProductDto(1, "P1", "Reviewed edit", "kg", true) { RowVersion = v3 });
            await vm.SaveAsync(CancellationToken.None);
            Assert.Equal(new[] { v1, v2 }, client.VersionedUpdates);
            Assert.Equal(v3, vm.CaptureEditSnapshot().RowVersion);
        }

        [Fact]
        public async Task Recovered_conflict_blocks_dirty_editor_without_replacing_its_values()
        {
            const string v1 = "AAAAAAAAAAE=";
            var client = new FakeProductClient
            {
                GetResponse = ApiResponse<ProductDto>.Success(new ProductDto(1, "P1", "Original", "kg", true) { RowVersion = v1 }),
                ListResponse = ApiResponse<PagedResult<ProductDto>>.Success(new PagedResult<ProductDto>(
                    new[] { new ProductDto(1, "P1", "Server change", "kg", true) { RowVersion = "AAAAAAAAAAI=" } }, 1, 25, 1))
            };
            using var vm = CreateProduct(client, new ControllableDelay());
            await vm.SelectAsync(1, CancellationToken.None);
            vm.Name = "My unsaved edit";
            vm.RequireRecoveredVersionReload(1);
            await vm.RefreshAsync(CancellationToken.None);
            Assert.Equal(v1, vm.CaptureEditSnapshot().RowVersion);
            Assert.Equal("My unsaved edit", vm.Name);
            Assert.True(vm.IsDirty);
            Assert.True(vm.VersionReloadRequired);
            await vm.SaveAsync(CancellationToken.None);
            await vm.SetActiveAsync(1, false, CancellationToken.None);
            Assert.Empty(client.VersionedUpdates);
            Assert.Empty(client.VersionedActiveChanges);
        }

        private sealed class FakeProductClient : IProductApiClient, IVersionedCatalogApiClient<ProductDto, SaveProductRequest>
        {
            private readonly List<TaskCompletionSource<ApiResponse<PagedResult<ProductDto>>>>
                _controlledLists = new List<TaskCompletionSource<ApiResponse<PagedResult<ProductDto>>>>();
            private readonly List<TaskCompletionSource<ApiResponse<ProductDto>>>
                _controlledGets = new List<TaskCompletionSource<ApiResponse<ProductDto>>>();
            private TaskCompletionSource<ApiResponse<ProductDto>>? _controlledCreate;

            public List<CatalogListRequest> ListRequests { get; } = new List<CatalogListRequest>();
            public List<string> VersionedUpdates { get; } = new List<string>();
            public List<string> VersionedActiveChanges { get; } = new List<string>();
            public Task<ApiResponse<ProductDto>> UpdateVersionedAsync(int id, SaveProductRequest request, string expectedRowVersion, CancellationToken cancellationToken)
            { VersionedUpdates.Add(expectedRowVersion); return Task.FromResult(UpdateResponse); }
            public Task<ApiResponse<UnitResponse>> SetActiveVersionedAsync(int id, bool isActive, string expectedRowVersion, CancellationToken cancellationToken)
            { VersionedActiveChanges.Add(expectedRowVersion); return Task.FromResult(SetActiveResponse); }

            public bool ControlListResponses { get; set; }
            public bool ControlGetResponses { get; set; }
            public bool ControlCreateResponse { get; set; }
            public int ControlledListCount => _controlledLists.Count;
            public int ControlledGetCount => _controlledGets.Count;

            public ApiResponse<PagedResult<ProductDto>> ListResponse { get; set; } =
                ApiResponse<PagedResult<ProductDto>>.Success(
                    new PagedResult<ProductDto>(Array.Empty<ProductDto>(), 1, 25, 0));

            public ApiResponse<ProductDto> GetResponse { get; set; } =
                ApiResponse<ProductDto>.Success(Product(1, "P1"));

            public ApiResponse<ProductDto> CreateResponse { get; set; } =
                ApiResponse<ProductDto>.Success(Product(1, "P1"));

            public ApiResponse<ProductDto> UpdateResponse { get; set; } =
                ApiResponse<ProductDto>.Success(Product(1, "P1"));

            public ApiResponse<UnitResponse> SetActiveResponse { get; set; } =
                ApiResponse<UnitResponse>.Success(UnitResponse.Value);

            public Exception? CreateException { get; set; }
            public Exception? GetException { get; set; }

            public Task<ApiResponse<PagedResult<ProductDto>>> ListAsync(
                CatalogListRequest request,
                CancellationToken cancellationToken)
            {
                ListRequests.Add(request);
                if (!ControlListResponses)
                {
                    return Task.FromResult(ListResponse);
                }

                var response = new TaskCompletionSource<ApiResponse<PagedResult<ProductDto>>>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                _controlledLists.Add(response);
                return response.Task;
            }

            public void CompleteList(int index, params ProductDto[] items)
            {
                _controlledLists[index].TrySetResult(
                    ApiResponse<PagedResult<ProductDto>>.Success(
                        new PagedResult<ProductDto>(items, 1, 25, items.Length)));
            }

            public void FailList(int index, Exception exception) =>
                _controlledLists[index].TrySetException(exception);

            public Task<ApiResponse<ProductDto>> GetAsync(int id, CancellationToken cancellationToken)
            {
                if (GetException != null)
                {
                    return Task.FromException<ApiResponse<ProductDto>>(GetException);
                }

                if (!ControlGetResponses)
                {
                    return Task.FromResult(GetResponse);
                }

                var response = new TaskCompletionSource<ApiResponse<ProductDto>>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                _controlledGets.Add(response);
                return response.Task;
            }

            public void CompleteGet(int index, ProductDto item) =>
                _controlledGets[index].TrySetResult(ApiResponse<ProductDto>.Success(item));
            public Task<ApiResponse<ProductDto>> CreateAsync(SaveProductRequest request, CancellationToken cancellationToken) =>
                ControlCreateResponse
                    ? (_controlledCreate = new TaskCompletionSource<ApiResponse<ProductDto>>(
                        TaskCreationOptions.RunContinuationsAsynchronously)).Task
                    : CreateException == null
                    ? Task.FromResult(CreateResponse)
                    : Task.FromException<ApiResponse<ProductDto>>(CreateException);
            public void CompleteCreateError(ApiError error) =>
                _controlledCreate!.TrySetResult(ApiResponse<ProductDto>.Failure(error));
            public void CompleteCreate(ProductDto item) =>
                _controlledCreate!.TrySetResult(ApiResponse<ProductDto>.Success(item));
            public void FailCreate(Exception exception) =>
                _controlledCreate!.TrySetException(exception);
            public Task<ApiResponse<ProductDto>> UpdateAsync(int id, SaveProductRequest request, CancellationToken cancellationToken) =>
                Task.FromResult(UpdateResponse);
            public Task<ApiResponse<UnitResponse>> SetActiveAsync(int id, bool isActive, CancellationToken cancellationToken) =>
                Task.FromResult(SetActiveResponse);
            public Task<ApiResponse<IReadOnlyList<CatalogLookupDto>>> LookupAsync(CatalogLookupRequest request, CancellationToken cancellationToken) =>
                throw new NotSupportedException();
        }

        private sealed class SwitchableUiDispatcher : IUiDispatcher
        {
            private readonly Queue<Action> _pending = new Queue<Action>();
            public bool Defer { get; set; }
            public int PendingCount => _pending.Count;
            public Task InvokeAsync(Action action, CancellationToken cancellationToken)
            {
                if (!Defer)
                {
                    action();
                    return Task.CompletedTask;
                }

                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pending.Enqueue(() =>
                {
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        action();
                    }

                    completion.TrySetResult(true);
                });
                return completion.Task;
            }

            public void RunNext() => _pending.Dequeue()();
        }

        private sealed class SuccessfulWarehouseClient : IWarehouseApiClient
        {
            public Task<ApiResponse<PagedResult<WarehouseDto>>> ListAsync(CatalogListRequest request, CancellationToken token) => Task.FromResult(ApiResponse<PagedResult<WarehouseDto>>.Success(new PagedResult<WarehouseDto>(Array.Empty<WarehouseDto>(), request.PageNumber, request.PageSize, 0)));
            public Task<ApiResponse<WarehouseDto>> GetAsync(int id, CancellationToken token) =>
                Task.FromResult(ApiResponse<WarehouseDto>.Success(new WarehouseDto(id, "W11", "Warehouse", "A1", true)));
            public Task<ApiResponse<WarehouseDto>> CreateAsync(SaveWarehouseRequest request, CancellationToken token) => Task.FromResult(ApiResponse<WarehouseDto>.Success(new WarehouseDto(11, request.Code, request.Name, request.Address, true)));
            public Task<ApiResponse<WarehouseDto>> UpdateAsync(int id, SaveWarehouseRequest request, CancellationToken token) => throw new NotSupportedException();
            public Task<ApiResponse<UnitResponse>> SetActiveAsync(int id, bool active, CancellationToken token) => Task.FromResult(ApiResponse<UnitResponse>.Success(UnitResponse.Value));
            public Task<ApiResponse<IReadOnlyList<CatalogLookupDto>>> LookupAsync(CatalogLookupRequest request, CancellationToken token) => throw new NotSupportedException();
        }

        private sealed class SuccessfulEmployeeClient : IEmployeeApiClient
        {
            public int CreateCount { get; private set; }
            public SaveEmployeeRequest? LastRequest { get; private set; }
            public Task<ApiResponse<PagedResult<EmployeeDto>>> ListAsync(CatalogListRequest request, CancellationToken token) => Task.FromResult(ApiResponse<PagedResult<EmployeeDto>>.Success(new PagedResult<EmployeeDto>(Array.Empty<EmployeeDto>(), request.PageNumber, request.PageSize, 0)));
            public Task<ApiResponse<EmployeeDto>> GetAsync(int id, CancellationToken token) =>
                Task.FromResult(ApiResponse<EmployeeDto>.Success(new EmployeeDto(id, "E12", "Employee", "123", 12, true)));
            public Task<ApiResponse<EmployeeDto>> CreateAsync(SaveEmployeeRequest request, CancellationToken token) { CreateCount++; LastRequest = request; return Task.FromResult(ApiResponse<EmployeeDto>.Success(new EmployeeDto(12, request.Code, request.Name, request.Phone, request.UserId, true))); }
            public Task<ApiResponse<EmployeeDto>> UpdateAsync(int id, SaveEmployeeRequest request, CancellationToken token) => throw new NotSupportedException();
            public Task<ApiResponse<UnitResponse>> SetActiveAsync(int id, bool active, CancellationToken token) => Task.FromResult(ApiResponse<UnitResponse>.Success(UnitResponse.Value));
            public Task<ApiResponse<IReadOnlyList<CatalogLookupDto>>> LookupAsync(CatalogLookupRequest request, CancellationToken token) => throw new NotSupportedException();
        }

        private sealed class SuccessfulCustomerClient : ICustomerApiClient
        {
            public Task<ApiResponse<PagedResult<CustomerDto>>> ListAsync(CatalogListRequest request, CancellationToken token) => Task.FromResult(ApiResponse<PagedResult<CustomerDto>>.Success(new PagedResult<CustomerDto>(Array.Empty<CustomerDto>(), request.PageNumber, request.PageSize, 0)));
            public Task<ApiResponse<CustomerDto>> GetAsync(int id, CancellationToken token) =>
                Task.FromResult(ApiResponse<CustomerDto>.Success(new CustomerDto(id, "C13", "Customer", "A1", "123", "T1", true)));
            public Task<ApiResponse<CustomerDto>> CreateAsync(SaveCustomerRequest request, CancellationToken token) => Task.FromResult(ApiResponse<CustomerDto>.Success(new CustomerDto(13, request.Code, request.Name, request.Address, request.Phone, request.TaxCode, true)));
            public Task<ApiResponse<CustomerDto>> UpdateAsync(int id, SaveCustomerRequest request, CancellationToken token) => throw new NotSupportedException();
            public Task<ApiResponse<UnitResponse>> SetActiveAsync(int id, bool active, CancellationToken token) => throw new NotSupportedException();
            public Task<ApiResponse<IReadOnlyList<CatalogLookupDto>>> LookupAsync(CatalogLookupRequest request, CancellationToken token) => throw new NotSupportedException();
        }
    }
}
