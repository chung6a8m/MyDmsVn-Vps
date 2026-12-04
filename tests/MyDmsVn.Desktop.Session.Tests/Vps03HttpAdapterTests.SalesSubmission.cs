using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MyDmsVn.Contracts;
using MyDmsVn.Desktop.Application;
using MyDmsVn.Desktop.Infrastructure.Http;
using Xunit;

namespace MyDmsVn.Desktop.Session.Tests;

public sealed partial class Vps03HttpAdapterTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("barrier-failure")]
    [InlineData("update-barrier-failure")]
    [InlineData("post-barrier-failure")]
    [InlineData("persist-race")]
    [InlineData("lost-ack")]
    [InlineData("refresh-expired")]
    [InlineData("clear-failure")]
    [InlineData("restore-failure")]
    [InlineData("cancel-before-send")]
    public async Task Sales_submission_binds_durable_revision_before_intent_and_dispatch(string scenario)
    {
        var store = new TestPendingWriteStore { ClearFails = scenario == "clear-failure" };
        using var cancellation = new CancellationTokenSource();
        Guid? submitted = null;
        var writes = 0;
        var restoring = scenario == "refresh-expired" || scenario == "clear-failure" || scenario == "restore-failure";
        using var fixture = Create(request =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/v1/auth/login":
                    return Json(HttpStatusCode.OK, restoring ? ShortLivedLogin() : LoginJson);
                case "/api/v1/auth/refresh":
                    return Json(HttpStatusCode.ServiceUnavailable, "{\"error\":{\"code\":\"Service.Unavailable\",\"message\":\"Unavailable\"}}");
                case "/api/v2/operations/context":
                    return Json(HttpStatusCode.OK, "{\"data\":{\"deploymentEpoch\":\"ba2927c7-0669-4538-b212-02ac7e424976\",\"actorUserId\":7,\"contractVersion\":\"web5-resolution-v1\",\"sameKeyResendEnabled\":false}}");
                case "/api/v1/sales-receipts":
                    writes++;
                    Assert.Equal(submitted!.Value.ToString("D"), store.Load()!.OperationId);
                    Assert.Equal(store.Load()!.OperationId, request.Headers.GetValues("Idempotency-Key").Single());
                    if (scenario == "lost-ack") throw new HttpRequestException("Lost ACK");
                    return Json(HttpStatusCode.OK, "{\"data\":{\"saleId\":99,\"saleNumber\":\"SA0000000099\",\"saleDate\":\"2026-11-30\",\"customerId\":1,\"warehouseId\":2,\"employeeId\":3,\"status\":\"Draft\",\"version\":\"AAAAAAAAAAE=\",\"totalAmount\":0,\"lines\":[]}}");
                default: throw new InvalidOperationException("Unexpected route");
            }
        });
        Assert.True((await fixture.Transport.LoginAsync(new LoginRequest("operator", "secret"), CancellationToken.None)).IsSuccess);
        // Legacy skips the context GET so short-lived credentials expire in the write's own preflight.
        var operations = new HttpDesktopOperations(fixture.Transport, fixture.Session,
            new HttpDesktopOperationSettings(restoring ? HttpDesktopOperationMode.LegacyWeb11 : HttpDesktopOperationMode.Web5), store);
        var sales = (ISalesDraftSaveRecovery)new HttpSalesReceiptApiClient(fixture.Transport, operations);
        var barrier = new SalesSubmissionBarrier(operation =>
        {
            Assert.Null(store.Load());
            Assert.NotEqual(Guid.Empty, operation);
            if (scenario.EndsWith("barrier-failure", StringComparison.Ordinal)) throw new IOException("Access failed");
            submitted = operation;
            if (scenario == "persist-race") store.Save(new HttpPendingWriteRecord { OperationId = "competing" });
            if (scenario == "cancel-before-send") cancellation.Cancel();
        }, operation =>
        {
            Assert.Null(store.Load());
            Assert.Equal(submitted, operation);
            if (scenario == "restore-failure") throw new IOException("Checkpoint unavailable");
            submitted = null;
        });
        var body = new SaveSalesReceiptRequest(new DateTime(2026, 11, 30), 1, 2, 3, null,
            new[] { new SaveSalesReceiptLineRequest(0, 4, 2m, 12m, false) });
        if (scenario == "post-barrier-failure")
        {
            var post = await sales.PostAsync(new PostSalesReceiptRequest(99, "AAAAAAAAAAE="), barrier, cancellation.Token);
            Assert.Equal("Sales.DraftCheckpointUnavailable", post.Error!.Code);
            Assert.Null(store.Load());
            Assert.Equal(0, writes);
            return;
        }
        long saleId = scenario == "update-barrier-failure" ? 99 : 0;
        var save = sales.SaveDraftAsync(saleId, saleId == 0 ? "" : "AAAAAAAAAAE=", body, barrier, cancellation.Token);
        if (scenario == "cancel-before-send")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => save);
            Assert.Null(submitted);
            Assert.Null(store.Load());
            Assert.Equal(0, writes);
            return;
        }
        var response = await save;
        Assert.Equal(scenario == "success" || scenario == "lost-ack" ? 1 : 0, writes);
        Assert.Equal(scenario == "success", response.IsSuccess);
        switch (scenario)
        {
            case "barrier-failure":
            case "update-barrier-failure":
                Assert.Equal("Sales.DraftCheckpointUnavailable", response.Error!.Code);
                Assert.Null(submitted);
                Assert.Null(store.Load());
                break;
            case "persist-race":
                Assert.Equal("Operation.PersistenceUnavailable", response.Error!.Code);
                Assert.NotNull(submitted);
                Assert.Equal("competing", store.Load()!.OperationId);
                break;
            case "refresh-expired":
                Assert.Null(submitted);
                Assert.Null(store.Load());
                break;
            case "restore-failure":
                Assert.Equal("Sales.DraftCheckpointUnavailable", response.Error!.Code);
                Assert.NotNull(submitted);
                Assert.Null(store.Load());
                break;
            case "success":
                Assert.NotNull(submitted); // Crash here, before editor acknowledgment.
                Assert.Null(store.Load());
                break;
            default:
                Assert.Equal("Operation.OutcomeUnknown", response.Error!.Code);
                Assert.Equal(submitted!.Value.ToString("D"), store.Load()!.OperationId);
                break;
        }
    }
}
