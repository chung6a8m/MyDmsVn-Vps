using System;
using System.Data;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Infrastructure.Operations;
using Xunit;
using LiveFixture = MyDmsVn.Server.AspNetCoreHost.Tests.Vps05cDesktopRouteLiveParityTests.DesktopLiveFixture;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class MasterWriteCatalogRuntimeSqlTests
{
    [Theory]
    [InlineData("products", "Products", "ProductId", "Products")]
    [InlineData("warehouses", "Warehouses", "WarehouseId", "Warehouses")]
    [InlineData("employees", "Employees", "EmployeeId", "Employees")]
    [InlineData("customers", "Customers", "CustomerId", "Customers")]
    public async Task Coordinated_catalog_mutations_use_original_rowversion_and_journal(
        string family, string table, string key, string permissionFamily) =>
        await RunCatalogMutationMatrix(family, table, key, permissionFamily, productGeneration: false);

    internal static async Task RunCatalogMutationMatrix(
        string family, string table, string key, string permissionFamily, bool productGeneration)
    {
        var token = TestContext.Current.CancellationToken;
        var source = Environment.GetEnvironmentVariable(productGeneration ? "MYDMSVN_CACHE02_UPGRADE_SQL" : "MYDMSVN_RV02_UPGRADE_SQL");
        Assert.False(string.IsNullOrEmpty(source));
        var cs = new SqlConnectionStringBuilder(source) { Pooling = false };
        Assert.Equal(productGeneration ? "MyDmsVnVps07bCiCatalogLookupUpgrade" : "MyDmsVnVps07bCiCatalogRvExisting", cs.InitialCatalog);
        if (productGeneration)
            _ = CatalogLookupCacheGenerationSqlTests.Connection("MYDMSVN_CACHE02_UPGRADE_SQL", cs.InitialCatalog, "sa");
        await using var oracle = new SqlConnection(cs.ConnectionString);
        await oracle.OpenAsync(token);
        Assert.True((await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(oracle, token,
            requireCatalogConflict: true, requireCatalogLookupGeneration: productGeneration)).IsCompatible);
        async Task<object?> Sql(string query, params (string Key, object Value)[] args)
        {
            await using var cmd = new SqlCommand(query, oracle);
            foreach (var arg in args) cmd.Parameters.AddWithValue(arg.Key, arg.Value);
            return await cmd.ExecuteScalarAsync(token);
        }
        var suffix = Guid.NewGuid().ToString("N")[..16];
        var user = "rv-" + suffix;
        var code = "r-" + suffix;
        var session = Guid.NewGuid();
        var actor = (int)(await Sql(@"
DECLARE @created TABLE(UserId int NOT NULL);
INSERT dbo.Users(Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm)
OUTPUT INSERTED.UserId INTO @created(UserId) VALUES(@name,UPPER(@name),@name,N'Local',N'test',N'test',N'test');
SELECT UserId FROM @created;", ("@name", user)))!;
        await Sql(@"
INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES(@actor,@read,1),(@actor,@write,1);
INSERT dbo.WebAuthSessions(SessionId,UserId,CreatedAtUtc,AbsoluteExpiresAtUtc,IdleExpiresAtUtc)
VALUES(@session,@actor,SYSUTCDATETIME(),DATEADD(hour,2,SYSUTCDATETIME()),DATEADD(hour,1,SYSUTCDATETIME()));",
            ("@actor", actor), ("@read", "Catalog." + permissionFamily + ".Read"),
            ("@write", "Catalog." + permissionFamily + ".Write"), ("@session", session));
        var epoch = (Guid)(await Sql("SELECT DeploymentEpoch FROM dbo.WebDeploymentState WHERE Id=1;"))!;
        var runtimeSource = Environment.GetEnvironmentVariable(productGeneration ? "MYDMSVN_CACHE02_RUNTIME_SQL" : "MYDMSVN_RV02_RUNTIME_SQL");
        Assert.False(string.IsNullOrEmpty(runtimeSource));
        var runtime = new SqlConnectionStringBuilder(runtimeSource) { Pooling = false };
        Assert.Equal(cs.InitialCatalog, runtime.InitialCatalog);
        var runtimeLogin = productGeneration ? "cache02_runtime" : "rv18_runtime";
        Assert.Equal(runtimeLogin, runtime.UserID);
        if (productGeneration)
            _ = CatalogLookupCacheGenerationSqlTests.Connection("MYDMSVN_CACHE02_RUNTIME_SQL", cs.InitialCatalog, runtimeLogin);
        await new SqlWebRuntimePrincipalValidator(requireJournal: true, requireResolution: true, requireDesktopApi: true, requireCatalogLookupGeneration: productGeneration)
            .ValidateAsync(runtime.ConnectionString, token);
        // Verify native schema admission through the actual runtime login,
        // not just the elevated SQL oracle.
        Assert.True((await new SqlWeb5SchemaCompatibilityChecker(runtime.ConnectionString,
            requireCatalogConflict: true, requireCatalogLookupGeneration: productGeneration).CheckAsync(token)).IsCompatible);
        var live = (runtime.ConnectionString, CurrentUser.Authenticated(actor, user, user, true), session);
        var prefix = "/api/v1/catalog/" + family;
        var kind = "Catalog." + family;
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        object Body(string name) => family switch
        {
            "products" => new SaveProductRequest(code, name, "kg"),
            "warehouses" => new SaveWarehouseRequest(code, name, null),
            "employees" => new SaveEmployeeRequest(code, name, null, null),
            "customers" => new SaveCustomerRequest(code, name, null, null, null),
            _ => throw new InvalidOperationException()
        };
        async Task<JsonElement> Json(System.Net.Http.HttpResponseMessage response, HttpStatusCode expected)
        {
            Assert.Equal(expected, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            return doc.RootElement.Clone();
        }
        async Task<System.Net.Http.HttpResponseMessage> Send(LiveFixture host, string action, int? target,
            Guid id, object body, string? version, string? proofOverride = null, string? wireVersionOverride = null)
        {
            var route = target.HasValue ? prefix + "/" + target.Value : prefix;
            if (action == "SetActive") route += "/active";
            var wire = action == "SetActive"
                ? JsonSerializer.Serialize(new { isActive = (bool)body }, jsonOptions)
                : JsonSerializer.Serialize(body, jsonOptions);
            var proof = proofOverride ?? (version == null
                ? MasterWriteProtocol.CatalogRequestFingerprint(kind + "." + action, target, body)
                : CatalogRowVersion.VersionedFingerprint(kind + "." + action, target!.Value, body, version));
            return await host.SendAsync(target.HasValue ? "PUT" : "POST", route, wire,
                operationKey: id.ToString("D"), operationEpoch: epoch.ToString("D"),
                operationFingerprint: proof, masterWriteProtocol: MasterWriteProtocol.Version,
                expectedRowVersion: wireVersionOverride ?? version);
        }
        await using var first = await LiveFixture.StartAsync(web45Enabled: true, realSql: live, catalogRowVersion: true);
        await using var second = await LiveFixture.StartAsync(web45Enabled: true, realSql: live, catalogRowVersion: true);
        using (var context = await first.SendAsync("GET", "/api/v2/operations/context", null,
            masterWriteProtocol: MasterWriteProtocol.Version))
        {
            var data = (await Json(context, HttpStatusCode.OK)).GetProperty("data");
            Assert.Equal(CatalogRowVersion.Capability, data.GetProperty("catalogConcurrency").GetString());
        }
        var markerBefore = productGeneration
            ? (long)(await Sql("SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';"))!
            : 0L;
        async Task Marker(int expected)
        {
            if (productGeneration)
                Assert.Equal(markerBefore + expected,
                    (long)(await Sql("SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';"))!);
        }
        var createId = Guid.NewGuid();
        var createBody = Body("initial");
        using var created = await Send(first, "Create", null, createId, createBody, null);
        var initial = (await Json(created, HttpStatusCode.OK)).GetProperty("data");
        var id = initial.GetProperty("id").GetInt32();
        var v1 = initial.GetProperty("rowVersion").GetString()!;
        Assert.True(CatalogRowVersion.TryDecode(v1, out _));
        await Marker(1);
        if (productGeneration)
        {
            // F67-07: Master Write does not replay a successful mutation response.
            // Snapshot the committed rows independently of the HTTP response.
            var createProof = MasterWriteProtocol.CatalogRequestFingerprint(kind + ".Create", null, createBody);
            async Task<string> JournalSnapshot() => Assert.IsType<string>(await Sql(@"
SELECT (SELECT OperationId,DeploymentEpoch,ActorUserId,OperationKind,RequestTargetId,
               PublicProof,ResultId,ExpiresAtUtc
        FROM dbo.MasterWriteJournal WHERE ActorUserId=@actor
        ORDER BY OperationId FOR JSON PATH, INCLUDE_NULL_VALUES);", ("@actor", actor)));
            async Task<string> ProductSnapshot() => Assert.IsType<string>(await Sql(@"
SELECT (SELECT ProductId,Code,Name,Unit,IsActive,CreatedAtUtc,CreatedByUserId,
               UpdatedAtUtc,UpdatedByUserId,RowVersion
        FROM dbo.Products WHERE ProductId=@id FOR JSON PATH, INCLUDE_NULL_VALUES);", ("@id", id)));
            Assert.Equal(1, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE ActorUserId=@actor;", ("@actor", actor)));
            Assert.Equal(1, await Sql(@"
SELECT COUNT(*) FROM dbo.MasterWriteJournal
WHERE OperationId=@operation AND DeploymentEpoch=@epoch AND ActorUserId=@actor
AND OperationKind=@kind AND RequestTargetId IS NULL AND PublicProof=@proof AND ResultId=@result;",
                ("@operation", createId), ("@epoch", epoch), ("@actor", actor),
                ("@kind", kind + ".Create"), ("@proof", Convert.FromHexString(createProof)), ("@result", id)));
            Assert.Equal(1, await Sql("SELECT COUNT(*) FROM dbo.Products WHERE Code=@code;", ("@code", code)));
            var journalBefore = await JournalSnapshot();
            var productBefore = await ProductSnapshot();
            async Task AssertCreateUnchanged()
            {
                await Marker(1);
                Assert.Equal(journalBefore, await JournalSnapshot());
                Assert.Equal(1, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@operation;", ("@operation", createId)));
                Assert.Equal(0, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteTerminalAudit WHERE OperationId=@operation;", ("@operation", createId)));
                Assert.Equal(1, await Sql("SELECT COUNT(*) FROM dbo.Products WHERE Code=@code;", ("@code", code)));
                Assert.Equal(productBefore, await ProductSnapshot());
                Assert.Equal(v1, CatalogRowVersion.Encode(Assert.IsType<byte[]>(await Sql(
                    "SELECT RowVersion FROM dbo.Products WHERE ProductId=@id;", ("@id", id)))));
            }
            await AssertCreateUnchanged();
            using (var sameCreate = await Send(second, "Create", null, createId, createBody, null))
            {
                var error = (await Json(sameCreate, HttpStatusCode.Conflict)).GetProperty("error");
                Assert.Equal("Idempotency.KeyConflict", error.GetProperty("code").GetString());
            }
            await AssertCreateUnchanged();

            // Recovery is read-only and is the only supported way to obtain the
            // retained outcome. Use a new Host and the original operation proof.
            await using (var recoveryHost = await LiveFixture.StartAsync(web45Enabled: true, realSql: live, catalogRowVersion: true))
            {
                using var recoveredCreate = await recoveryHost.SendAsync("GET",
                    "/api/v2/operations/" + createId.ToString("D") + "/resolution", null,
                    operationEpoch: epoch.ToString("D"), operationFingerprint: createProof,
                    masterWriteProtocol: MasterWriteProtocol.Version);
                var result = (await Json(recoveredCreate, HttpStatusCode.OK)).GetProperty("data");
                Assert.Equal("COMMITTED", result.GetProperty("state").GetString());
                Assert.Equal(id, result.GetProperty("resultId").GetInt32());
                Assert.Equal(createId.ToString("D"), result.GetProperty("operationId").GetString());
                Assert.Equal(createProof, result.GetProperty("requestFingerprint").GetString());
            }
            await AssertCreateUnchanged();
        }
        var route = prefix + "/" + id;
        async Task<JsonElement> Get(LiveFixture host)
        {
            using var response = await host.SendAsync("GET", route, null);
            return (await Json(response, HttpStatusCode.OK)).GetProperty("data");
        }
        Assert.Equal(v1, (await Get(first)).GetProperty("rowVersion").GetString());
        using (var page = await second.SendAsync("GET", prefix + "?search=" + code, null))
        {
            var items = (await Json(page, HttpStatusCode.OK)).GetProperty("data").GetProperty("items");
            Assert.Equal(v1, items.EnumerateArray().Single().GetProperty("rowVersion").GetString());
        }
        var invalidId = Guid.NewGuid();
        using (var missing = await Send(first, "Update", id, invalidId, Body("missing"), null))
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using (var malformed = await Send(first, "Update", id, invalidId, Body("malformed"), v1, wireVersionOverride: "invalid"))
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        using (var old = await first.SendAsync("PUT", route, JsonSerializer.Serialize(Body("legacy"), jsonOptions)))
            Assert.Equal(HttpStatusCode.BadRequest, old.StatusCode);
        Assert.Equal(0, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@id;", ("@id", invalidId)));
        await Marker(1);
        var leftId = Guid.NewGuid();
        var rightId = Guid.NewGuid();
        var leftBody = Body("left");
        var rightBody = Body("right");
        var replies = await Task.WhenAll(
            Send(first, "Update", id, leftId, leftBody, v1),
            Send(second, "Update", id, rightId, rightBody, v1));
        using var left = replies[0];
        using var right = replies[1];
        Assert.Single(replies, r => r.StatusCode == HttpStatusCode.OK);
        var loser = Assert.Single(replies, r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(CatalogRowVersion.ConflictCode, (await Json(loser, HttpStatusCode.Conflict)).GetProperty("error").GetProperty("code").GetString());
        var winnerId = left.StatusCode == HttpStatusCode.OK ? leftId : rightId;
        var loserId = left.StatusCode == HttpStatusCode.OK ? rightId : leftId;
        var winningBody = left.StatusCode == HttpStatusCode.OK ? leftBody : rightBody;
        var losingBody = left.StatusCode == HttpStatusCode.OK ? rightBody : leftBody;
        var winningName = left.StatusCode == HttpStatusCode.OK ? "left" : "right";
        var current = await Get(second);
        var v2 = current.GetProperty("rowVersion").GetString()!;
        Assert.NotEqual(v1, v2);
        Assert.Equal(winningName, current.GetProperty("name").GetString());
        Assert.Equal(1, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@id;", ("@id", winnerId)));
        Assert.Equal(0, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@id;", ("@id", loserId)));
        Assert.Equal(1, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteTerminalAudit WHERE OperationId=@id AND ReasonCode='CatalogConcurrencyConflict';", ("@id", loserId)));
        Assert.Equal(runtimeLogin, await Sql("SELECT OperatorDatabaseUser FROM dbo.MasterWriteTerminalAudit WHERE OperationId=@id;", ("@id", loserId)));
        await Marker(2);
        var staleActiveId = Guid.NewGuid();
        using (var stale = await Send(first, "SetActive", id, staleActiveId, false, v1))
            Assert.Equal(CatalogRowVersion.ConflictCode, (await Json(stale, HttpStatusCode.Conflict)).GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(true, await Sql($"SELECT IsActive FROM dbo.{table} WHERE {key}=@id;", ("@id", id)));
        Assert.Equal(1, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteTerminalAudit WHERE OperationId=@id AND ReasonCode='CatalogConcurrencyConflict';", ("@id", staleActiveId)));
        await Marker(2);
        using (var active = await Send(second, "SetActive", id, Guid.NewGuid(), false, v2))
            Assert.Equal(HttpStatusCode.OK, active.StatusCode);
        var disabled = await Get(first);
        var v3 = disabled.GetProperty("rowVersion").GetString()!;
        Assert.NotEqual(v2, v3);
        Assert.False(disabled.GetProperty("isActive").GetBoolean());
        using (var reactivate = await Send(first, "SetActive", id, Guid.NewGuid(), true, v3))
            Assert.Equal(HttpStatusCode.OK, reactivate.StatusCode);
        var v4 = (await Get(second)).GetProperty("rowVersion").GetString()!;
        await Marker(4);
        // A changed expected token cannot replay the winning operation.
        using (var replay = await Send(second, "Update", id, winnerId, winningBody, v4))
            Assert.Equal("Idempotency.KeyConflict", (await Json(replay, HttpStatusCode.Conflict)).GetProperty("error").GetProperty("code").GetString());
        // Independent Host instance after other successful edits: journal
        // resolves the ORIGINAL intent, not the current rowversion.
        await using var restarted = await LiveFixture.StartAsync(web45Enabled: true, realSql: live, catalogRowVersion: true);
        var originalProof = CatalogRowVersion.VersionedFingerprint(kind + ".Update", id, winningBody, v1);
        using (var recovered = await restarted.SendAsync("GET", "/api/v2/operations/" + winnerId.ToString("D") + "/resolution", null,
            operationEpoch: epoch.ToString("D"), operationFingerprint: originalProof, masterWriteProtocol: MasterWriteProtocol.Version))
        {
            var result = (await Json(recovered, HttpStatusCode.OK)).GetProperty("data");
            Assert.Equal("COMMITTED", result.GetProperty("state").GetString());
            Assert.Equal(id, result.GetProperty("resultId").GetInt32());
        }
        // Discard the original conflict response and recover the exact durable
        // negative disposition on a different Host, after later valid writes.
        async Task AssertTerminal(Guid operation, string action, object body)
        {
            var proof = CatalogRowVersion.VersionedFingerprint(kind + "." + action, id, body, v1);
            var statusRoute = "/api/v2/operations/" + operation.ToString("D") + "/resolution";
            using var recovered = await restarted.SendAsync("GET", statusRoute, null,
                operationEpoch: epoch.ToString("D"), operationFingerprint: proof, masterWriteProtocol: MasterWriteProtocol.Version);
            var data = (await Json(recovered, HttpStatusCode.OK)).GetProperty("data");
            Assert.Equal("NOT_EXECUTED", data.GetProperty("state").GetString());
            Assert.Equal(CatalogRowVersion.ConflictCode, data.GetProperty("rejectionCode").GetString());
            Assert.Equal(operation.ToString("D"), data.GetProperty("operationId").GetString());
            Assert.Equal(proof, data.GetProperty("requestFingerprint").GetString());
            Assert.Equal(id, data.GetProperty("requestTargetId").GetInt32());
            Assert.Equal("rv-conflict-" + operation.ToString("D"), data.GetProperty("terminal").GetProperty("caseId").GetString());
            Assert.False(data.TryGetProperty("resultId", out _));
            using var wrong = await restarted.SendAsync("GET", statusRoute, null,
                operationEpoch: epoch.ToString("D"), operationFingerprint: new string('e', 64), masterWriteProtocol: MasterWriteProtocol.Version);
            Assert.Equal(HttpStatusCode.NotFound, wrong.StatusCode);
            using var replay = await Send(restarted, action, id, operation, body, v4);
            Assert.Equal("Idempotency.KeyConflict", (await Json(replay, HttpStatusCode.Conflict)).GetProperty("error").GetProperty("code").GetString());
        }
        await AssertTerminal(loserId, "Update", losingBody);
        await AssertTerminal(staleActiveId, "SetActive", false);
        Assert.Equal(winningName, await Sql($"SELECT Name FROM dbo.{table} WHERE {key}=@id;", ("@id", id)));
        Assert.Equal(v4, CatalogRowVersion.Encode((byte[])(await Sql($"SELECT RowVersion FROM dbo.{table} WHERE {key}=@id;", ("@id", id)))!));
        // A failure to persist the negative certificate must NOT produce a
        // certified response; the same original intent remains indeterminate.
        var terminalFaultId = Guid.NewGuid();
        var terminalConstraint = "CK_RvTerminal_" + suffix;
        await Sql($"ALTER TABLE dbo.MasterWriteTerminalAudit WITH NOCHECK ADD CONSTRAINT [{terminalConstraint}] CHECK (OperationId<>'{terminalFaultId:D}');");
        try
        {
            using var failed = await Send(first, "Update", id, terminalFaultId, Body("stale-fault"), v1);
            Assert.NotEqual(HttpStatusCode.Conflict, failed.StatusCode);
            Assert.Equal(0, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteTerminalAudit WHERE OperationId=@id;", ("@id", terminalFaultId)));
            Assert.Equal(0, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@id;", ("@id", terminalFaultId)));
            Assert.Equal(v4, CatalogRowVersion.Encode((byte[])(await Sql($"SELECT RowVersion FROM dbo.{table} WHERE {key}=@id;", ("@id", id)))!));
        }
        finally { await Sql($"ALTER TABLE dbo.MasterWriteTerminalAudit DROP CONSTRAINT [{terminalConstraint}];"); }
        await Marker(4);
        // Real failure after the business write but before journal commit.
        var faultId = Guid.NewGuid();
        var constraint = "CK_Rv02_" + suffix;
        await Sql($"ALTER TABLE dbo.MasterWriteJournal WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK (OperationId<>'{faultId:D}');");
        try
        {
            using var failed = await Send(first, "Update", id, faultId, Body("rollback"), v4);
            Assert.NotEqual(HttpStatusCode.OK, failed.StatusCode);
            Assert.Equal(winningName, await Sql($"SELECT Name FROM dbo.{table} WHERE {key}=@id;", ("@id", id)));
            Assert.Equal(v4, CatalogRowVersion.Encode((byte[])(await Sql($"SELECT RowVersion FROM dbo.{table} WHERE {key}=@id;", ("@id", id)))!));
            Assert.Equal(0, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@id;", ("@id", faultId)));
            Assert.Equal(0, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteTerminalAudit WHERE OperationId=@id;", ("@id", faultId)));
        }
        finally { await Sql($"ALTER TABLE dbo.MasterWriteJournal DROP CONSTRAINT [{constraint}];"); }
        await Marker(4);
    }
}
