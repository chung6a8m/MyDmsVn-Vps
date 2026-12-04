using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MyDmsVn.Contracts;
using MyDmsVn.Contracts.Security;
using MyDmsVn.Desktop.Application;
using MyDmsVn.Desktop.Infrastructure.Http;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace MyDmsVn.Desktop.Session.Tests
{
    public sealed class Vps03PendingRecoveryTests
    {
        private const string Origin = "https://pending-recovery.example";
        private const string Epoch = "11111111-2222-4333-8444-555555555555";
        private const string Body = "{\"expectedVersion\":\"AAAAAAAAAAE=\"}";

        [Fact]
        public async Task Lost_ack_restart_second_process_is_fenced_until_exact_web5_committed_read()
        {
            var store = new PendingStore();
            var sent = 0;
            using (var first = new Fixture(store, (request, _) =>
            {
                if (IsLogin(request)) return Task.FromResult(Login(7));
                if (request.RequestUri!.AbsolutePath == "/api/v2/operations/context")
                    return Task.FromResult(Context());
                if (request.Method == HttpMethod.Post)
                {
                    sent++;
                    throw new HttpRequestException("ACK was lost after SQL commit");
                }
                throw new InvalidOperationException("Unexpected route.");
            }))
            {
                await first.SignIn();
                var response = await first.Operations.SendAsync<JObject>("Sales.Post", 1,
                    HttpMethod.Post, "/api/v1/sales-receipts/1/post",
                    JObject.Parse(Body), null, CancellationToken.None);
                Assert.Equal("Operation.OutcomeUnknown", response.Error!.Code);
                Assert.Equal(1, sent);
            }

            var original = store.Load()!;
            Assert.NotNull(original);
            using (var restarted = new Fixture(store, (request, _) =>
            {
                if (IsLogin(request)) return Task.FromResult(Login(7));
                if (request.RequestUri!.AbsolutePath.EndsWith("/resolution", StringComparison.Ordinal))
                    return Task.FromResult(Status(store.Load()!, "COMMITTED"));
                throw new InvalidOperationException("No business write or context request permitted.");
            }))
            {
                Assert.Equal(original.OperationId, restarted.Operations.PendingOperationId);
                await restarted.SignIn();
                var blocked = await restarted.Operations.SendAsync<JObject>("Sales.Post", 1,
                    HttpMethod.Post, "/api/v1/sales-receipts/1/post",
                    JObject.Parse(Body), null, CancellationToken.None);
                Assert.Equal("Operation.PendingRecovery", blocked.Error!.Code);
                var result = await restarted.Operations.CheckAsync(CancellationToken.None);
                Assert.Equal("COMMITTED", result.State);
                Assert.True(result.FenceReleased);
                Assert.Null(store.Load());
            }
            Assert.Equal(1, sent); // no double Post / simulated stock or COGS side effect
        }

        [Theory]
        [InlineData("RESULT_EXPIRED")]
        [InlineData("RESULT_UNAVAILABLE")]
        [InlineData("INDETERMINATE")]
        [InlineData("NOT_EXECUTED")]
        public async Task Noncommitted_or_expired_status_preserves_pending_fence(string state)
        {
            var store = PendingStore.Journal();
            using (var fixture = new Fixture(store, (request, _) =>
            {
                if (IsLogin(request)) return Task.FromResult(Login(7));
                if (request.RequestUri!.AbsolutePath.EndsWith("/resolution", StringComparison.Ordinal))
                    return Task.FromResult(Status(store.Load()!, state));
                throw new InvalidOperationException("A write must never be replayed.");
            }))
            {
                await fixture.SignIn();
                var response = await fixture.Operations.ResolvePendingAsync<JObject>(CancellationToken.None);
                Assert.Equal("Operation.OutcomeUnknown", response.Error!.Code);
                Assert.NotNull(store.Load());
            }
        }

        [Fact]
        public async Task Missing_status_and_different_actor_cannot_release_or_replay()
        {
            var store = PendingStore.Journal();
            var statusRequests = 0;
            using (var otherActor = new Fixture(store, (request, _) =>
            {
                if (IsLogin(request)) return Task.FromResult(Login(8));
                statusRequests++;
                return Task.FromResult(Json(HttpStatusCode.NotFound, "{\"error\":{\"code\":\"Operation.NotObserved\",\"message\":\"Absent\",\"details\":[]}}"));
            }))
            {
                await otherActor.SignIn();
                var result = await otherActor.Operations.CheckAsync(CancellationToken.None);
                Assert.Equal("UNKNOWN", result.State);
                Assert.Equal(0, statusRequests);
            }
            using (var originalActor = new Fixture(store, (request, _) =>
            {
                if (IsLogin(request)) return Task.FromResult(Login(7));
                statusRequests++;
                return Task.FromResult(Json(HttpStatusCode.NotFound, "{\"error\":{\"code\":\"Operation.NotObserved\",\"message\":\"Absent\",\"details\":[]}}"));
            }))
            {
                await originalActor.SignIn();
                var result = await originalActor.Operations.CheckAsync(CancellationToken.None);
                Assert.Equal("UNKNOWN", result.State);
                Assert.NotNull(store.Load());
                Assert.True(statusRequests > 0);
            }
        }

        [Fact]
        public async Task Web5_operator_terminal_certificate_requires_attended_fresh_read()
        {
            var store = PendingStore.Journal();
            var reads = 0;
            using (var fixture = new Fixture(store, (request, _) =>
            {
                if (IsLogin(request)) return Task.FromResult(Login(7));
                if (request.RequestUri!.AbsolutePath.EndsWith("/resolution", StringComparison.Ordinal))
                {
                    reads++;
                    return Task.FromResult(Status(store.Load()!, "NOT_EXECUTED"));
                }
                throw new InvalidOperationException("No write or resend permitted.");
            }))
            {
                await fixture.SignIn();
                var inspected = await fixture.Operations.CheckAsync(CancellationToken.None);
                Assert.Equal("NOT_EXECUTED", inspected.State);
                Assert.Equal("CASE_7", inspected.CaseId);
                Assert.False(inspected.FenceReleased);
                Assert.NotNull(store.Load());
                var settled = await fixture.Operations.AcceptCertifiedNotExecutedAsync(CancellationToken.None);
                Assert.Equal("NOT_EXECUTED", settled.State);
                Assert.True(settled.FenceReleased);
                Assert.Null(store.Load());
                Assert.True(reads >= 3);
            }
        }

        [Fact]
        public async Task Cancellation_after_dispatch_retains_record_across_constructor_restart()
        {
            var store = new PendingStore();
            using (var cts = new CancellationTokenSource())
            using (var fixture = new Fixture(store, (request, _) =>
            {
                if (IsLogin(request)) return Task.FromResult(Login(7));
                if (request.RequestUri!.AbsolutePath == "/api/v2/operations/context")
                    return Task.FromResult(Context());
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }))
            {
                await fixture.SignIn();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await fixture.Operations.SendAsync<JObject>("Receipt.Post", 22,
                        HttpMethod.Post, "/api/v1/goods-receipts/22/post",
                        JObject.Parse(Body), null, cts.Token));
                var recovered = new HttpDesktopOperations(fixture.Transport, fixture.Session,
                    new HttpDesktopOperationSettings(HttpDesktopOperationMode.Web5), store);
                Assert.Equal(store.Load()!.OperationId, recovered.PendingOperationId);
            }
        }

        [Fact]
        public async Task Catalog_readback_does_not_turn_an_ambiguous_write_into_a_success()
        {
            var store = new PendingStore();
            var readbacks = 0;
            using (var fixture = new Fixture(store, (request, _) =>
            {
                if (IsLogin(request)) return Task.FromResult(Login(7));
                if (request.Method == HttpMethod.Put)
                    throw new HttpRequestException("ACK lost after catalog update");
                if (request.Method == HttpMethod.Get &&
                    request.RequestUri!.AbsolutePath == "/api/v1/catalog/products/2")
                {
                    readbacks++;
                    return Task.FromResult(Json(HttpStatusCode.OK, "{\"data\":{\"id\":2}}"));
                }
                throw new InvalidOperationException("Unexpected mutation.");
            }))
            {
                await fixture.SignIn();
                var result = await fixture.Operations.SendUnjournaledAsync<JObject>(
                    "Catalog.products.Update", 2, HttpMethod.Put,
                    "/api/v1/catalog/products/2",
                    new { name = "a", password = "must-not-persist" }, null, CancellationToken.None);
                Assert.Equal("Operation.OutcomeUnknown", result.Error!.Code);
                var persisted = store.Load()!;
                Assert.Equal("readback", persisted.Protocol);
                Assert.Equal(64, persisted.Fingerprint.Length);
                Assert.DoesNotContain("must-not-persist", Newtonsoft.Json.JsonConvert.SerializeObject(persisted));
                var read = await fixture.Operations.CheckAsync(CancellationToken.None);
                Assert.Equal("READBACK_OBSERVED", read.State);
                Assert.False(read.FenceReleased);
                Assert.NotNull(store.Load());
                Assert.Equal(1, readbacks);
            }
        }

        [Fact]
        public void Windows_user_dpapi_intent_survives_new_store_and_is_removed_only_by_match()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return;
            var options = new HttpDesktopOptions("https://recovery-" + Guid.NewGuid().ToString("N") + ".example");
            var first = new WindowsHttpPendingWriteStore(options);
            var record = PendingStore.Record();
            first.Save(record);
            var second = new WindowsHttpPendingWriteStore(options);
            Assert.Equal(record.OperationId, second.Load()!.OperationId);
            Assert.Throws<InvalidOperationException>(() => first.Save(PendingStore.Record()));
            // A matching operation ID and fingerprint do not establish the original actor or deployment.
            var wrongActor = second.Load()!;
            wrongActor.ActorUserId++;
            var wrongEpoch = second.Load()!;
            wrongEpoch.DeploymentEpoch = Guid.NewGuid().ToString("D");
            Assert.Throws<InvalidOperationException>(() => second.Clear(wrongActor));
            Assert.Throws<InvalidOperationException>(() => second.Clear(wrongEpoch));
            Assert.Equal(record.ActorUserId, second.Load()!.ActorUserId);
            Assert.Equal(record.DeploymentEpoch, second.Load()!.DeploymentEpoch);
            second.Clear(record);
            Assert.Null(first.Load());
        }

        [Theory]
        [InlineData("kind")]
        [InlineData("route")]
        [InlineData("fingerprint")]
        public void Pending_record_rejects_metadata_outside_its_bounded_identity(string field)
        {
            var record = PendingStore.Record();
            if (field == "kind") record.Kind = new string('A', 65);
            else if (field == "route") record.Route = "/api/v1/" + new string('a', 249);
            else record.Fingerprint = new string('A', 64);

            var error = Assert.Throws<InvalidOperationException>(() => record.Validate());
            Assert.Equal("Desktop.PendingIntentInvalid", error.Message);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Historical_receipt_outcome_recovers_typed_values_only_for_matching_id(bool wrongId)
        {
            var store = new PendingStore();
            var record = PendingStore.Record();
            record.Kind = "Receipt.Update";
            record.Method = "PUT";
            record.Route = "/api/v1/goods-receipts/9007199254740993/draft";
            record.TargetId = 9007199254740993L;
            store.Save(record);
            var outcome = HttpDesktopWire.ParseObjectPreservingDates(
                Vps10TypedWireTests.Read("web3-v1/receipt-update-response.json"));
            if (wrongId) outcome["data"]!["receiptId"] = "9007199254740994";
            var envelope = new JObject
            {
                ["data"] = new JObject
                {
                    ["contractVersion"] = "web5-resolution-v1",
                    ["actorUserId"] = record.ActorUserId,
                    ["deploymentEpoch"] = record.DeploymentEpoch,
                    ["operationId"] = record.OperationId,
                    ["operationKind"] = record.Kind,
                    ["method"] = record.Method,
                    ["routeScope"] = "/api/v1/goods-receipts/{receiptId}/draft",
                    ["requestTargetId"] = record.TargetId.Value.ToString(CultureInfo.InvariantCulture),
                    ["requestFingerprint"] = record.Fingerprint,
                    ["state"] = "COMMITTED",
                    ["outcome"] = outcome,
                    ["terminal"] = JValue.CreateNull(),
                },
            };
            using (var restarted = new Fixture(store, (request, _) =>
            {
                if (IsLogin(request)) return Task.FromResult(Login(7));
                if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/resolution", StringComparison.Ordinal))
                    return Task.FromResult(Json(HttpStatusCode.OK, envelope.ToString(Formatting.None)));
                throw new InvalidOperationException("No business write may be replayed.");
            }))
            {
                await restarted.SignIn();
                var result = await restarted.Operations.ResolvePendingAsync<GoodsReceiptDto>(CancellationToken.None);
                if (wrongId)
                {
                    Assert.Equal("Operation.OutcomeUnknown", result.Error!.Code);
                    Assert.NotNull(store.Load());
                }
                else
                {
                    Assert.True(result.IsSuccess);
                    Assert.Equal(record.TargetId.Value, result.Data!.Id);
                    Assert.Equal(9007199254740996L, result.Data.Lines[0].Id);
                    Assert.Equal(12.3456m, result.Data.Lines[1].UnitCost);
                    Assert.Equal("Draft", result.Data.Status);
                    Assert.Null(result.Data.PostedAtUtc);
                    Assert.Equal("AAAAAAAAAAI=", result.Data.Version);
                    Assert.Null(store.Load());
                }
            }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task Product_write_requires_capability_before_dispatch_and_recovers_lost_ack(bool supported, bool create)
        {
            var kind = create ? "Catalog.products.Create" : MasterWriteProtocol.ProductUpdate;
            var options = new HttpDesktopOptions("https://master-write-" + Guid.NewGuid().ToString("N") + ".example");
            var store = new WindowsHttpPendingWriteStore(options);
            var sent = 0;
            try
            {
                using (var first = new Fixture(store, (request, _) =>
                {
                    if (IsLogin(request)) return Task.FromResult(Login(7));
                    Assert.Equal(MasterWriteProtocol.Version, Assert.Single(request.Headers.GetValues(MasterWriteProtocol.Header)));
                    if (request.Method == HttpMethod.Get)
                    {
                        return Task.FromResult(supported
                            ? Json(HttpStatusCode.OK, new JObject { ["data"] = new JObject
                            {
                                ["deploymentEpoch"] = Epoch, ["actorUserId"] = 7,
                                ["contractVersion"] = MasterWriteProtocol.Version,
                                ["supportedKinds"] = new JArray(kind)
                            } }.ToString(Formatting.None))
                            : Context());
                    }
                    sent++;
                    Assert.Equal(create ? HttpMethod.Post : HttpMethod.Put, request.Method);
                    Assert.Equal(store.Load()!.OperationId, Assert.Single(request.Headers.GetValues("Idempotency-Key")));
                    throw new HttpRequestException("ACK lost after dispatch");
                }, HttpDesktopOperationMode.MasterWriteV1))
                {
                    await first.SignIn();
                    var client = new HttpProductApiClient(first.Transport, first.Operations);
                    var body = new SaveProductRequest("P", "Updated", "kg");
                    var result = create ? await client.CreateAsync(body, CancellationToken.None) :
                        await client.UpdateAsync(2, body, CancellationToken.None);
                    Assert.Equal(supported ? "Operation.OutcomeUnknown" : "Operation.InvalidContext", result.Error!.Code);
                }

                Assert.Equal(supported ? 1 : 0, sent);
                if (!supported)
                {
                    Assert.Null(store.Load());
                    return;
                }

                var restartedStore = new WindowsHttpPendingWriteStore(options);
                var record = restartedStore.Load()!;
                Assert.Equal(MasterWriteProtocol.Version, record.Protocol);
                var reads = 0;
                var resultId = create ? 19 : 2;
                using var restarted = new Fixture(restartedStore, (request, _) =>
                {
                    if (IsLogin(request)) return Task.FromResult(Login(7));
                    Assert.Equal(HttpMethod.Get, request.Method);
                    Assert.EndsWith(record.OperationId + "/resolution", request.RequestUri!.AbsolutePath);
                    reads++;
                    return Task.FromResult(Json(HttpStatusCode.OK, new JObject { ["data"] = new JObject
                    {
                        ["contractVersion"] = record.Protocol, ["actorUserId"] = record.ActorUserId,
                        ["deploymentEpoch"] = record.DeploymentEpoch, ["operationId"] = record.OperationId,
                        ["operationKind"] = record.Kind, ["method"] = record.Method,
                        ["routeScope"] = create ? "/api/v1/catalog/products" : "/api/v1/catalog/products/{id}",
                        ["requestTargetId"] = create ? JValue.CreateNull() : new JValue(2),
                        ["requestFingerprint"] = reads == 1 ? new string('a', 64) : record.Fingerprint,
                        ["state"] = "COMMITTED", ["resultId"] = resultId
                    } }.ToString(Formatting.None)));
                });
                await restarted.SignIn();
                Assert.Equal("UNKNOWN", (await restarted.Operations.CheckAsync(CancellationToken.None)).State);
                Assert.Equal(record.OperationId, restartedStore.Load()!.OperationId);
                var recovered = await restarted.Operations.CheckAsync(CancellationToken.None);
                Assert.Equal("COMMITTED", recovered.State);
                Assert.Equal(resultId, recovered.ResultId);
                Assert.Null(restartedStore.Load());
                Assert.Equal(1, sent);
            }
            finally
            {
                var record = store.Load();
                if (record != null) store.Clear(record);
            }
        }

        [Fact]
        public async Task Security_password_pending_contains_random_proof_and_no_secret()
        {
            var request = new SecurityAdministrationMutationRequest(SecurityAdministrationTargetDto.User,
                SecurityAdministrationOperationDto.SetPassword, targetId: 2, password: "synthetic-test-password", expectedRevision: 7);
            var proofs = new System.Collections.Generic.List<string>();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var store = new PendingStore();
                using var fixture = new Fixture(store, (message, _) =>
                {
                    if (IsLogin(message)) return Task.FromResult(Login(7));
                    if (message.Method == HttpMethod.Get)
                        return Task.FromResult(Json(HttpStatusCode.OK, new JObject { ["data"] = new JObject
                        {
                            ["deploymentEpoch"] = Epoch, ["actorUserId"] = 7,
                            ["contractVersion"] = MasterWriteProtocol.Version,
                            ["supportedKinds"] = new JArray("Security.User.SetPassword")
                        } }.ToString(Formatting.None)));
                    var pending = store.Load()!;
                    Assert.Equal("Security.User.SetPassword", pending.Kind);
                    Assert.Equal(2, pending.TargetId);
                    Assert.DoesNotContain(request.Password!, JsonConvert.SerializeObject(pending));
                    Assert.Equal(pending.Fingerprint, Assert.Single(message.Headers.GetValues("X-MyDmsVn-Operation-Fingerprint")));
                    proofs.Add(pending.Fingerprint);
                    throw new HttpRequestException("Security ACK lost");
                }, HttpDesktopOperationMode.MasterWriteV1);
                await fixture.SignIn();
                var client = new HttpSecurityAdministrationApiClient(fixture.Transport, fixture.Operations);
                Assert.Equal("Operation.OutcomeUnknown", (await client.MutateAsync(request, CancellationToken.None)).Error!.Code);
            }
            Assert.Equal(2, proofs.Count);
            Assert.NotEqual(proofs[0], proofs[1]);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task Master_write_confirmation_uses_displayed_identity_and_fresh_baseline(bool replacePending, bool relogin)
        {
            var options = new HttpDesktopOptions("https://master-terminal-" + Guid.NewGuid().ToString("N") + ".example");
            var store = new WindowsHttpPendingWriteStore(options);
            var secondProcessStore = new WindowsHttpPendingWriteStore(options);
            var record = PendingStore.Record();
            record.Protocol = MasterWriteProtocol.Version;
            record.Kind = MasterWriteProtocol.ProductUpdate;
            record.Method = "PUT";
            record.Route = "/api/v1/catalog/products/2";
            record.TargetId = 2;
            store.Save(record);
            var statusReads = 0;
            var baselineReads = 0;
            var decision = Guid.NewGuid().ToString("D");
            var when = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
            try
            {
                using var fixture = new Fixture(store, (message, _) =>
                {
                    if (IsLogin(message)) return Task.FromResult(Login(7));
                    if (message.RequestUri!.AbsolutePath == "/api/v1/auth/logout")
                        return Task.FromResult(Json(HttpStatusCode.OK, "{\"data\":{}}"));
                    Assert.Equal(HttpMethod.Get, message.Method);
                    if (message.RequestUri!.AbsolutePath == record.Route)
                    {
                        baselineReads++;
                        Assert.Equal(record.OperationId, store.Load()!.OperationId);
                        return Task.FromResult(Json(HttpStatusCode.OK, "{\"data\":{\"id\":2}}"));
                    }
                    statusReads++;
                    Assert.EndsWith(record.OperationId + "/resolution", message.RequestUri.AbsolutePath);
                    return Task.FromResult(Json(HttpStatusCode.OK, new JObject
                    {
                        ["data"] = new JObject
                        {
                            ["contractVersion"] = record.Protocol, ["actorUserId"] = record.ActorUserId,
                            ["deploymentEpoch"] = record.DeploymentEpoch, ["operationId"] = record.OperationId,
                            ["operationKind"] = record.Kind, ["method"] = record.Method,
                            ["routeScope"] = "/api/v1/catalog/products/{id}", ["requestTargetId"] = 2,
                            ["requestFingerprint"] = record.Fingerprint, ["state"] = "NOT_EXECUTED",
                            ["terminal"] = new JObject { ["decisionId"] = decision, ["caseId"] = "CASE_EXACT", ["decidedAtUtc"] = when }
                        }
                    }.ToString(Formatting.None)));
                });
                await fixture.SignIn();
                var checkedResult = await fixture.Operations.CheckAsync(CancellationToken.None);
                Assert.False(checkedResult.FenceReleased);
                var certificate = checkedResult.Certificate!;
                Assert.Equal(record.OperationId, certificate.Pending.OperationId);
                if (replacePending)
                {
                    secondProcessStore.Clear(record);
                    secondProcessStore.Save(PendingStore.Record());
                }
                if (relogin)
                {
                    await fixture.Session.SignOutAsync();
                    await fixture.SignIn();
                }
                var blocked = replacePending || relogin;
                var result = await fixture.Operations.AcceptCertifiedNotExecutedAsync(certificate, CancellationToken.None);
                Assert.Equal(!blocked, result.FenceReleased);
                Assert.Equal(blocked ? 1 : 2, statusReads);
                Assert.Equal(blocked ? 0 : 1, baselineReads);
                if (replacePending) Assert.NotEqual(record.OperationId, store.Load()!.OperationId);
                else if (relogin) Assert.Equal(record.OperationId, store.Load()!.OperationId);
                else Assert.Null(store.Load());
            }
            finally
            {
                var pending = store.Load();
                if (pending != null) store.Clear(pending);
            }
        }

        [Theory]
        [InlineData("exact")]
        [InlineData("wrong-proof")]
        [InlineData("missing-certificate")]
        [InlineData("wrong-case")]
        [InlineData("wrong-reason")]
        [InlineData("missing-baseline")]
        public async Task Catalog_conflict_clears_only_after_exact_terminal_and_current_baseline(string scenario)
        {
            var store = new PendingStore();
            const string version = "AAAAAAAAAAE=";
            const string newer = "AAAAAAAAAAI=";
            var body = new SaveProductRequest("P", "My edit", "kg");
            var sent = 0;
            var statusReads = 0;
            var baselineReads = 0;
            using var fixture = new Fixture(store, (request, _) =>
            {
                if (IsLogin(request)) return Task.FromResult(Login(7));
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/api/v2/operations/context")
                    return Task.FromResult(CatalogVersionContext());
                if (request.Method == HttpMethod.Put)
                {
                    sent++;
                    var record = store.Load()!;
                    Assert.Equal(version, Assert.Single(request.Headers.GetValues(CatalogRowVersion.Header)));
                    Assert.Equal(CatalogRowVersion.VersionedFingerprint(MasterWriteProtocol.ProductUpdate, 2, body, version), record.Fingerprint);
                    return Task.FromResult(Json(HttpStatusCode.Conflict,
                        "{\"error\":{\"code\":\"Catalog.ConcurrencyConflict\",\"message\":\"Stale version\"}}"));
                }
                if (path.EndsWith("/resolution", StringComparison.Ordinal))
                {
                    statusReads++;
                    return Task.FromResult(scenario == "missing-certificate" ?
                        Json(HttpStatusCode.NotFound, "{\"error\":{\"code\":\"Operation.NotObserved\",\"message\":\"Not observed\"}}") :
                        RevisionConflictStatus(store.Load()!, scenario));
                }
                Assert.Equal("/api/v1/catalog/products/2", path);
                baselineReads++;
                return Task.FromResult(scenario == "missing-baseline"
                    ? Json(HttpStatusCode.OK, "{\"data\":{\"id\":2}}")
                    : Json(HttpStatusCode.OK, "{\"data\":{\"id\":2,\"rowVersion\":\"" + newer + "\"}}"));
            }, HttpDesktopOperationMode.MasterWriteV1);
            await fixture.SignIn();
            var client = new HttpProductApiClient(fixture.Transport, fixture.Operations);
            var result = await client.UpdateVersionedAsync(2, body, version, CancellationToken.None);
            Assert.Equal(1, sent);
            Assert.Equal(1, statusReads);
            Assert.Equal(scenario == "exact" || scenario == "missing-baseline" ? 1 : 0, baselineReads);
            Assert.Equal(scenario == "exact" ? CatalogRowVersion.ConflictCode : "Operation.OutcomeUnknown", result.Error!.Code);
            Assert.Equal(scenario == "exact", store.Load() == null);
        }

        [Fact]
        public async Task Lost_catalog_conflict_ack_recovers_same_terminal_after_restart_and_never_resends()
        {
            var store = new PendingStore();
            var body = new SaveProductRequest("P", "My edit", "kg");
            var sends = 0;
            using (var first = new Fixture(store, (request, _) =>
            {
                if (IsLogin(request)) return Task.FromResult(Login(7));
                if (request.Method == HttpMethod.Get) return Task.FromResult(CatalogVersionContext());
                sends++;
                throw new HttpRequestException("Lost conflict ACK after dispatch");
            }, HttpDesktopOperationMode.MasterWriteV1))
            {
                await first.SignIn();
                var client = new HttpProductApiClient(first.Transport, first.Operations);
                Assert.Equal("Operation.OutcomeUnknown", (await client.UpdateVersionedAsync(2, body, "AAAAAAAAAAE=", CancellationToken.None)).Error!.Code);
            }
            var original = store.Load()!;
            var statusReads = 0;
            using var restarted = new Fixture(store, (request, _) =>
            {
                if (IsLogin(request)) return Task.FromResult(Login(7));
                Assert.Equal(HttpMethod.Get, request.Method);
                if (request.RequestUri!.AbsolutePath.EndsWith("/resolution", StringComparison.Ordinal))
                {
                    statusReads++;
                    return Task.FromResult(RevisionConflictStatus(original, "exact"));
                }
                return Task.FromResult(Json(HttpStatusCode.OK, "{\"data\":{\"id\":2,\"rowVersion\":\"AAAAAAAAAAI=\"}}"));
            }, HttpDesktopOperationMode.MasterWriteV1);
            await restarted.SignIn();
            var observed = await restarted.Operations.CheckAsync(CancellationToken.None);
            Assert.Equal("NOT_EXECUTED", observed.State);
            Assert.Equal(CatalogRowVersion.ConflictCode, observed.Certificate!.RejectionCode);
            Assert.False(observed.FenceReleased);
            Assert.Equal(original.OperationId, store.Load()!.OperationId);
            var accepted = await restarted.Operations.AcceptCertifiedNotExecutedAsync(observed.Certificate, CancellationToken.None);
            Assert.True(accepted.FenceReleased);
            Assert.Equal("NOT_EXECUTED", accepted.State);
            Assert.Equal(CatalogRowVersion.ConflictCode, accepted.RejectionCode);
            Assert.Equal(2, accepted.ResultId);
            Assert.Null(store.Load());
            Assert.Equal(2, statusReads);
            Assert.Equal(1, sends);
        }

        [Theory]
        [InlineData("exact")]
        [InlineData("wrong-proof")]
        [InlineData("wrong-case")]
        [InlineData("wrong-reason")]
        [InlineData("wrong-route")]
        [InlineData("wrong-method")]
        [InlineData("wrong-kind")]
        [InlineData("wrong-actor")]
        [InlineData("wrong-epoch")]
        [InlineData("wrong-operation")]
        [InlineData("wrong-protocol")]
        [InlineData("missing-role")]
        [InlineData("timeout")]
        [InlineData("restart")]
        [InlineData("session-changed")]
        [InlineData("cancel-after-baseline")]
        [InlineData("restart-cancel-after-baseline")]
        public async Task Membership_conflict_requires_exact_certificate_and_both_current_baselines(string scenario)
        {
            const string kind = "Security.User.SetMembership";
            var store = new PendingStore();
            int sends = 0;
            int roleReads = 0;
            using var cancellation = new CancellationTokenSource();
            bool cancelAfterBaseline = scenario.EndsWith("cancel-after-baseline", StringComparison.Ordinal);
            var lostAck = scenario == "restart" || scenario == "session-changed" || scenario == "restart-cancel-after-baseline";
            Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken token)
            {
                if (IsLogin(request)) return Task.FromResult(Login(7));
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/api/v2/operations/context")
                    return Task.FromResult(Json(HttpStatusCode.OK, new JObject { ["data"] = new JObject
                    {
                        ["deploymentEpoch"] = Epoch, ["actorUserId"] = 7, ["contractVersion"] = MasterWriteProtocol.Version,
                        ["supportedKinds"] = new JArray(kind)
                    } }.ToString(Formatting.None)));
                if (path == "/api/v1/security/mutations")
                {
                    sends++;
                    Assert.Equal(17, store.Load()!.RelatedRoleId);
                    if (lostAck) throw new HttpRequestException("Lost acknowledgment");
                    return Task.FromResult(Json(HttpStatusCode.Conflict, "{\"error\":{\"code\":\"Security.RevisionConflict\",\"message\":\"Stale\"}}"));
                }
                if (path.EndsWith("/resolution", StringComparison.Ordinal))
                    return Task.FromResult(RevisionConflictStatus(store.Load()!, scenario, true));
                if (path == "/api/v1/security/users")
                    return Task.FromResult(Json(HttpStatusCode.OK, "{\"data\":[{\"userId\":2,\"assignmentRevision\":3}]}"));
                if (path == "/api/v1/auth/logout") return Task.FromResult(Json(HttpStatusCode.OK, "{}"));
                Assert.Equal("/api/v1/security/roles", path);
                roleReads++;
                if (cancelAfterBaseline)
                    return Task.FromResult<HttpResponseMessage>(new CancelAfterResponse(cancellation)
                    {
                        Content = new StringContent("{\"data\":[{\"roleId\":17,\"assignmentRevision\":4}]}", Encoding.UTF8, "application/json")
                    });
                if (scenario == "timeout") throw new TaskCanceledException("Baseline request timed out");
                return Task.FromResult(Json(HttpStatusCode.OK, scenario == "missing-role" ? "{\"data\":[]}" :
                    "{\"data\":[{\"roleId\":17,\"assignmentRevision\":4}]}"));
            }
            using (var first = new Fixture(store, Respond, HttpDesktopOperationMode.MasterWriteV1))
            {
                await first.SignIn();
                var client = new HttpSecurityAdministrationApiClient(first.Transport, first.Operations);
                var result = await client.MutateAsync(new SecurityAdministrationMutationRequest(SecurityAdministrationTargetDto.User,
                    SecurityAdministrationOperationDto.SetMembership, 2, 17, isActive: true, expectedRevision: 1, expectedRelatedRevision: 2), cancellation.Token);
                Assert.Equal(scenario == "exact" ? SecurityWriteProtocol.ConflictCode : "Operation.OutcomeUnknown", result.Error!.Code);
            }
            if (lostAck)
            {
                using var restarted = new Fixture(store, Respond, HttpDesktopOperationMode.MasterWriteV1);
                await restarted.SignIn();
                var observed = await restarted.Operations.CheckAsync(CancellationToken.None);
                Assert.Equal(SecurityWriteProtocol.ConflictCode, observed.Certificate!.RejectionCode);
                Assert.False(observed.FenceReleased);
                if (scenario == "session-changed")
                {
                    await restarted.Session.SignOutAsync();
                    await restarted.SignIn();
                }
                var accepted = await restarted.Operations.AcceptCertifiedNotExecutedAsync(observed.Certificate, cancellation.Token);
                Assert.Equal(scenario == "restart", accepted.FenceReleased);
            }
            Assert.Equal(cancelAfterBaseline, cancellation.IsCancellationRequested);
            Assert.Equal(1, sends);
            Assert.Equal(scenario == "exact" || scenario == "restart", store.Load() == null);
            Assert.Equal(scenario == "exact" || scenario == "restart" || scenario == "missing-role" || scenario == "timeout" || cancelAfterBaseline ? 1 : 0, roleReads);
        }

        // The transport disposes a successful response only after decoding the baseline.
        private sealed class CancelAfterResponse(CancellationTokenSource cancellation) : HttpResponseMessage(HttpStatusCode.OK)
        {
            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (disposing) cancellation.Cancel();
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Restart_distinguishes_operator_case_from_automatic_Security_case_without_reason(bool automatic)
        {
            var store = new PendingStore();
            var record = PendingStore.Record();
            record.Protocol = MasterWriteProtocol.Version;
            record.Kind = automatic ? "Security.Role.Update" : MasterWriteProtocol.ProductUpdate;
            record.Method = automatic ? "POST" : "PUT";
            record.Route = automatic ? "/api/v1/security/mutations" : "/api/v1/catalog/products/2";
            record.TargetId = 2;
            store.Save(record);
            var caseId = SecurityWriteProtocol.ConflictCasePrefix + (automatic ? record.OperationId : "123");
            int baselines = 0;
            using var restarted = new Fixture(store, (request, _) =>
            {
                if (IsLogin(request)) return Task.FromResult(Login(7));
                Assert.Equal(HttpMethod.Get, request.Method);
                if (request.RequestUri!.AbsolutePath.EndsWith("/resolution", StringComparison.Ordinal))
                    return Task.FromResult(Json(HttpStatusCode.OK, new JObject { ["data"] = new JObject
                    {
                        ["contractVersion"] = record.Protocol, ["actorUserId"] = record.ActorUserId,
                        ["deploymentEpoch"] = record.DeploymentEpoch, ["operationId"] = record.OperationId,
                        ["operationKind"] = record.Kind, ["method"] = record.Method,
                        ["routeScope"] = MasterWriteProtocol.Scope(record.Kind)!.Route, ["requestTargetId"] = record.TargetId,
                        ["requestFingerprint"] = record.Fingerprint, ["state"] = "NOT_EXECUTED",
                        ["terminal"] = new JObject { ["decisionId"] = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee",
                            ["caseId"] = caseId, ["decidedAtUtc"] = "2026-11-16T00:00:00.0000000Z" }
                    } }.ToString(Formatting.None)));
                Assert.Equal(record.Route, request.RequestUri.AbsolutePath);
                baselines++;
                return Task.FromResult(Json(HttpStatusCode.OK, "{\"data\":{\"id\":2}}"));
            }, HttpDesktopOperationMode.MasterWriteV1);
            await restarted.SignIn();
            var observed = await restarted.Operations.CheckAsync(CancellationToken.None);
            if (automatic)
            {
                Assert.Null(observed.Certificate);
                Assert.Equal("UNKNOWN", observed.State);
                Assert.Equal(record.OperationId, store.Load()!.OperationId);
                Assert.Equal(0, baselines);
            }
            else
            {
                Assert.Equal(caseId, observed.Certificate!.CaseId);
                Assert.Null(observed.Certificate.RejectionCode);
                var accepted = await restarted.Operations.AcceptCertifiedNotExecutedAsync(observed.Certificate, CancellationToken.None);
                Assert.True(accepted.FenceReleased);
                Assert.Null(store.Load());
                Assert.Equal(1, baselines);
            }
        }

        private static HttpResponseMessage CatalogVersionContext() =>
            Json(HttpStatusCode.OK, new JObject { ["data"] = new JObject
            {
                ["deploymentEpoch"] = Epoch, ["actorUserId"] = 7,
                ["contractVersion"] = MasterWriteProtocol.Version,
                ["supportedKinds"] = new JArray(MasterWriteProtocol.ProductUpdate),
                ["catalogConcurrency"] = CatalogRowVersion.Capability
            } }.ToString(Formatting.None));

        private static HttpResponseMessage RevisionConflictStatus(HttpPendingWriteRecord record, string scenario, bool security = false) =>
            Json(HttpStatusCode.OK, new JObject { ["data"] = new JObject
            {
                ["contractVersion"] = scenario == "wrong-protocol" ? "other" : record.Protocol, ["actorUserId"] = scenario == "wrong-actor" ? record.ActorUserId + 1 : record.ActorUserId,
                ["deploymentEpoch"] = scenario == "wrong-epoch" ? Guid.Empty.ToString("D") : record.DeploymentEpoch, ["operationId"] = scenario == "wrong-operation" ? Guid.Empty.ToString("D") : record.OperationId,
                ["operationKind"] = scenario == "wrong-kind" ? "Security.Role.Update" : record.Kind, ["method"] = scenario == "wrong-method" ? "DELETE" : record.Method,
                ["routeScope"] = security && scenario != "wrong-route" ? "/api/v1/security/mutations" : "/api/v1/catalog/products/{id}", ["requestTargetId"] = 2,
                ["requestFingerprint"] = scenario == "wrong-proof" ? new string('f', 64) : record.Fingerprint,
                ["state"] = "NOT_EXECUTED",
                ["rejectionCode"] = scenario == "wrong-reason" ? "SomeOtherConflict" : security ? SecurityWriteProtocol.ConflictCode : CatalogRowVersion.ConflictCode,
                ["terminal"] = new JObject
                {
                    ["decisionId"] = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee",
                    ["caseId"] = scenario == "wrong-case" ? "CASE_WRONG" : (security ? SecurityWriteProtocol.ConflictCasePrefix : "rv-conflict-") + record.OperationId,
                    ["decidedAtUtc"] = "2026-11-16T00:00:00.0000000Z"
                }
            } }.ToString(Formatting.None));

        private static bool IsLogin(HttpRequestMessage request) =>
            request.RequestUri!.AbsolutePath == "/api/v1/auth/login";

        private static HttpResponseMessage Login(int actor) =>
            Json(HttpStatusCode.OK, "{\"data\":{\"accessToken\":\"test.token.value\",\"expiresAtUtc\":\"2099-01-01T00:00:00Z\",\"user\":{\"userId\":" +
                actor.ToString(CultureInfo.InvariantCulture) +
                ",\"username\":\"operator\",\"displayName\":\"Operator\"}}}");

        private static HttpResponseMessage Context() =>
            Json(HttpStatusCode.OK, "{\"data\":{\"deploymentEpoch\":\"" + Epoch +
                "\",\"actorUserId\":7,\"contractVersion\":\"web5-resolution-v1\",\"sameKeyResendEnabled\":false}}");

        private static HttpResponseMessage Status(HttpPendingWriteRecord record, string state)
        {
            var terminal = state == "NOT_EXECUTED"
                ? "{\"decisionId\":\"aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee\",\"caseId\":\"CASE_7\",\"decidedAtUtc\":\"2026-11-16T00:00:00.0000000Z\"}"
                : "null";
            var outcome = state == "COMMITTED" ? "{\"data\":{\"saleId\":\"1\"}}" : "null";
            return Json(HttpStatusCode.OK, "{\"data\":{\"contractVersion\":\"web5-resolution-v1\",\"actorUserId\":7," +
                "\"deploymentEpoch\":\"" + record.DeploymentEpoch + "\",\"operationId\":\"" + record.OperationId +
                "\",\"operationKind\":\"" + record.Kind + "\",\"method\":\"" + record.Method +
                "\",\"routeScope\":\"/api/v1/sales-receipts/{saleId}/post\",\"requestTargetId\":\"1\"," +
                "\"requestFingerprint\":\"" + record.Fingerprint + "\",\"state\":\"" + state +
                "\",\"outcome\":" + outcome + ",\"terminal\":" + terminal + "}}");
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string content) =>
            new HttpResponseMessage(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };

        private sealed class Fixture : IDisposable
        {
            public Fixture(IHttpPendingWriteStore store,
                Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply,
                HttpDesktopOperationMode mode = HttpDesktopOperationMode.Web5)
            {
                Session = new HttpDesktopSession(DesktopSessionOptions.Default, new ZeroClock());
                Transport = new HttpDesktopTransport(new HttpDesktopOptions(Origin), Session, new Handler(reply));
                Operations = new HttpDesktopOperations(Transport, Session,
                    new HttpDesktopOperationSettings(mode), store);
            }
            public HttpDesktopSession Session { get; }
            public HttpDesktopTransport Transport { get; }
            public HttpDesktopOperations Operations { get; }
            public async Task SignIn()
            {
                var result = await Transport.LoginAsync(new LoginRequest("operator", "example"), CancellationToken.None);
                Assert.True(result.IsSuccess);
            }
            public void Dispose() => Transport.Dispose();
        }

        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _reply;
            public Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) { _reply = reply; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => _reply(request, token);
        }

        private sealed class ZeroClock : IMonotonicClock
        {
            public TimeSpan Elapsed => TimeSpan.Zero;
        }

        private sealed class PendingStore : IHttpPendingWriteStore
        {
            private HttpPendingWriteRecord? _record;
            public HttpPendingWriteRecord? Load() => _record;
            public void Save(HttpPendingWriteRecord record)
            {
                if (_record != null) throw new InvalidOperationException("Pending write exists");
                record.Validate();
                _record = record;
            }
            public void Clear(HttpPendingWriteRecord expected)
            {
                if (_record?.OperationId != expected.OperationId ||
                    _record?.Fingerprint != expected.Fingerprint)
                    throw new InvalidOperationException("Original intent mismatch");
                _record = null;
            }
            public static PendingStore Journal()
            {
                var result = new PendingStore();
                result.Save(Record());
                return result;
            }
            public static HttpPendingWriteRecord Record() =>
                new HttpPendingWriteRecord
                {
                    OperationId = Guid.NewGuid().ToString("D"), ActorUserId = 7,
                    Protocol = "web5", Kind = "Sales.Post", Method = "POST",
                    Route = "/api/v1/sales-receipts/1/post", TargetId = 1,
                    DeploymentEpoch = Epoch, Fingerprint = new string('a', 64),
                    CreatedUtc = DateTime.UtcNow
                };
        }
    }
}
