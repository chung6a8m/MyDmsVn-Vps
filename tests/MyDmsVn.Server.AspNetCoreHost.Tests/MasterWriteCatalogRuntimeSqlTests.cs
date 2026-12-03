using System;
using System.Data;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Diagnostics.Metrics;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyDmsVn.Server.HttpHost;
using MyDmsVn.Server.Application.Persistence;
using MyDmsVn.Server.Infrastructure.Catalog.Caching;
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
        string family, string table, string key, string permissionFamily, bool productGeneration, bool productCache = false,
        bool warehouseCandidate = false, bool warehouseCache = false, bool customerCandidate = false, bool customerCache = false)
    {
        var token = TestContext.Current.CancellationToken;
        Assert.False(warehouseCache && !warehouseCandidate);
        Assert.False(customerCache && !customerCandidate);
        var cacheLookup = productCache || warehouseCache || customerCache;
        var recordRecovery = warehouseCache || customerCandidate;
        var exerciseLookup = cacheLookup || customerCandidate;
        if (warehouseCandidate)
        {
            Assert.False(productGeneration);
            Assert.False(productCache);
            Assert.Equal(("warehouses", "Warehouses", "WarehouseId", "Warehouses"), (family, table, key, permissionFamily));
        }
        if (customerCandidate)
        {
            Assert.False(productGeneration || productCache || warehouseCandidate || warehouseCache);
            Assert.Equal(("customers", "Customers", "CustomerId", "Customers"), (family, table, key, permissionFamily));
        }
        var adminVariable = customerCandidate ? "MYDMSVN_CACHE02C2_UPGRADE_SQL" : warehouseCandidate ? "MYDMSVN_CACHE02B2_UPGRADE_SQL" :
            productGeneration ? "MYDMSVN_CACHE02_UPGRADE_SQL" : "MYDMSVN_RV02_UPGRADE_SQL";
        var database = customerCandidate ? "MyDmsVnVps07bCiCache02C2Upgrade" : warehouseCandidate ? "MyDmsVnVps07bCiCache02B2Upgrade" :
            productGeneration ? "MyDmsVnVps07bCiCatalogLookupUpgrade" : "MyDmsVnVps07bCiCatalogRvExisting";
        var source = Environment.GetEnvironmentVariable(adminVariable);
        Assert.False(string.IsNullOrEmpty(source));
        var cs = new SqlConnectionStringBuilder(source) { Pooling = false };
        Assert.Equal(database, cs.InitialCatalog);
        if (productGeneration || warehouseCandidate || customerCandidate)
            _ = CatalogLookupCacheGenerationSqlTests.Connection(adminVariable, database, "sa");
        await using var oracle = new SqlConnection(cs.ConnectionString);
        await oracle.OpenAsync(token);
        if (customerCandidate)
            Assert.Equal(SqlSchemaDefinitionFingerprint.Schema22, await SqlSchemaDefinitionFingerprint.ReadCatalogLookupCustomerGenerationSchemaAsync(oracle, token));
        else if (warehouseCandidate)
            Assert.NotNull(await SqlSchemaDefinitionFingerprint.ReadCatalogLookupWarehouseGenerationSchemaAsync(oracle, token));
        else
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
        var code = (customerCache ? "A-CACHE02C3-" : warehouseCache ? "A-CACHE02B3-" : productCache ? "A-CACHE02A3-" : "r-") + suffix;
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
        var runtimeVariable = customerCandidate ? "MYDMSVN_CACHE02C2_UPGRADE_RUNTIME_SQL" : warehouseCandidate ? "MYDMSVN_CACHE02B2_RUNTIME_SQL" :
            productGeneration ? "MYDMSVN_CACHE02_RUNTIME_SQL" : "MYDMSVN_RV02_RUNTIME_SQL";
        var runtimeSource = Environment.GetEnvironmentVariable(runtimeVariable);
        Assert.False(string.IsNullOrEmpty(runtimeSource));
        var runtime = new SqlConnectionStringBuilder(runtimeSource) { Pooling = false };
        Assert.Equal(cs.InitialCatalog, runtime.InitialCatalog);
        var runtimeLogin = customerCandidate ? "cache02c2_runtime" : warehouseCandidate ? "cache02b2_runtime" : productGeneration ? "cache02_runtime" : "rv18_runtime";
        Assert.Equal(runtimeLogin, runtime.UserID);
        if (productGeneration || warehouseCandidate || customerCandidate)
            _ = CatalogLookupCacheGenerationSqlTests.Connection(runtimeVariable, database, runtimeLogin);
        await new SqlWebRuntimePrincipalValidator(requireJournal: true, requireResolution: true, requireDesktopApi: true,
            requireCatalogLookupGeneration: productGeneration || warehouseCandidate || customerCandidate).ValidateAsync(runtime.ConnectionString, token);
        // Verify exact selected mode through the actual restricted runtime identity.
        var admitted = await new SqlWeb5SchemaCompatibilityChecker(runtime.ConnectionString,
            requireCatalogConflict: true, requireCatalogLookupGeneration: productGeneration || warehouseCandidate || customerCandidate,
            requireWarehouseGeneration: warehouseCandidate, requireCustomerGeneration: customerCandidate).CheckAsync(token);
        Assert.True(admitted.IsCompatible);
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
            Guid id, object body, string? version, string? proofOverride = null, string? wireVersionOverride = null, string? correlation = null)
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
                expectedRowVersion: wireVersionOverride ?? version, correlationId: correlation);
        }
        var probes = 0;
        var rawLookups = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (cacheLookup && instrument.Meter.Name == "MyDmsVn.CatalogLookupCache" && instrument.Name == "catalog_lookup_cache.operations")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, count, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "outcome" && Equals(tag.Value, "probe")) Interlocked.Add(ref probes, checked((int)count));
                if (tag.Key == "outcome" && Equals(tag.Value, "raw_lookup")) Interlocked.Add(ref rawLookups, checked((int)count));
            }
        });
        listener.Start();
        Action<IServiceCollection>? configure = cacheLookup ? services =>
            services.AddCatalogLookupMemoryCache(new(true, families: customerCache ? "customers" : warehouseCache ? "warehouses" : "products"), runtime.ConnectionString, options => new NativeCatalogLookupCacheStorage(options)) : null;
        void WriteRecovery(object record)
        {
            if (!recordRecovery) return;
            var workspace = Environment.GetEnvironmentVariable("GITHUB_WORKSPACE")
                ?? throw new InvalidOperationException("CI workspace required for Warehouse recovery evidence.");
            if (customerCandidate) System.IO.Directory.CreateDirectory(System.IO.Path.Combine(workspace, customerCache ? "cache02c3" : "cache02c2"));
            System.IO.File.AppendAllText(System.IO.Path.Combine(workspace, customerCache ? "cache02c3/customer-recovery.jsonl" : customerCandidate ? "cache02c2/customer-recovery.jsonl" : "cache02b3-recovery.jsonl"),
                JsonSerializer.Serialize(record) + Environment.NewLine);
        }
        async Task AssertLookup(LiveFixture host, bool present, string? name = null)
        {
            if (!exerciseLookup) return;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var probeStart = Volatile.Read(ref probes);
                var rawStart = Volatile.Read(ref rawLookups);
                using var response = await host.SendAsync("GET", prefix + "/lookup?limit=25", null);
                var rows = (await Json(response, HttpStatusCode.OK)).GetProperty("data").EnumerateArray().ToArray();
                if (recordRecovery)
                {
                    var matching = rows.Where(r => r.GetProperty("code").GetString() == code).ToArray();
                    if (customerCache)
                    {
                        var probeDelta = Volatile.Read(ref probes) - probeStart;
                        var rawDelta = Volatile.Read(ref rawLookups) - rawStart;
                        WriteRecovery(new { type = "lookup", actor, epoch, code, attempt, expectedPresent = present, expectedName = name,
                            observed = matching, status = (int)response.StatusCode, probeDelta, rawDelta });
                        if (attempt == 1)
                        {
                            Assert.Equal(1, probeDelta);
                            Assert.Equal(0, rawDelta);
                        }
                        else
                        {
                            Assert.InRange(probeDelta, 1, 2);
                            Assert.InRange(rawDelta, 0, 1);
                        }
                    }
                    else WriteRecovery(new { type = "lookup", actor, epoch, code, attempt, expectedPresent = present, expectedName = name,
                        observed = matching, status = (int)response.StatusCode });
                }
                if (present)
                {
                    var row = Assert.Single(rows, r => r.GetProperty("code").GetString() == code);
                    Assert.Equal(name, row.GetProperty("name").GetString());
                    Assert.True(row.GetProperty("isActive").GetBoolean());
                }
                else Assert.DoesNotContain(rows, r => r.GetProperty("code").GetString() == code);
            }
        }
        await using var first = await LiveFixture.StartAsync(web45Enabled: true, realSql: live, catalogRowVersion: true, configureRealSql: configure);
        await using var second = await LiveFixture.StartAsync(web45Enabled: true, realSql: live, catalogRowVersion: true, configureRealSql: configure);
        using (var context = await first.SendAsync("GET", "/api/v2/operations/context", null,
            masterWriteProtocol: MasterWriteProtocol.Version))
        {
            var data = (await Json(context, HttpStatusCode.OK)).GetProperty("data");
            Assert.Equal(CatalogRowVersion.Capability, data.GetProperty("catalogConcurrency").GetString());
        }
        var markerSql = customerCandidate ? "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='customers';" : warehouseCandidate ? "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='warehouses';" :
            "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';";
        var markerBefore = productGeneration || warehouseCandidate || customerCandidate ? (long)(await Sql(markerSql))! : 0L;
        var productBeforeCandidate = warehouseCandidate || customerCandidate
            ? (long)(await Sql("SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';"))! : 0L;
        var warehouseBeforeCandidate = customerCandidate
            ? (long)(await Sql("SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='warehouses';"))! : 0L;
        async Task Marker(int expected)
        {
            if (productGeneration || warehouseCandidate || customerCandidate)
                Assert.Equal(markerBefore + expected, (long)(await Sql(markerSql))!);
            if (warehouseCandidate || customerCandidate)
                Assert.Equal(productBeforeCandidate, (long)(await Sql("SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';"))!);
            if (customerCandidate)
                Assert.Equal(warehouseBeforeCandidate, (long)(await Sql("SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='warehouses';"))!);
        }
        // Evidence capture must reflect the actual SQL rowset. Both top-level
        // FOR JSON (4c3f423) and scalar-subquery FOR JSON (8978061) returned
        // no JSON value for an empty terminal result in real SQL CI.
        // Read rows directly: zero successful ReadAsync calls means [],
        // not a guessed replacement for NULL/DBNull or a query failure.
        async Task<JsonElement> SqlRows(string query, string[] columns, params (string Key, object Value)[] args)
        {
            await using var cmd = new SqlCommand(query, oracle);
            foreach (var arg in args) cmd.Parameters.AddWithValue(arg.Key, arg.Value);
            await using var reader = await cmd.ExecuteReaderAsync(token);
            Assert.Equal(columns, Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray());
            var rows = new List<Dictionary<string, object?>>();
            while (await reader.ReadAsync(token))
            {
                var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    var column = reader.GetName(i);
                    if (column == "RowVersion")
                    {
                        // Never pass rowversion through a SQL text/code-page
                        // conversion or the JSON serializer's byte[] format.
                        var bytes = Assert.IsType<byte[]>(reader.GetValue(i));
                        Assert.Equal(8, bytes.Length);
                        row.Add(column, Convert.ToHexString(bytes));
                    }
                    else
                        row.Add(column, reader.IsDBNull(i) ? null : reader.GetValue(i));
                }
                rows.Add(row);
            }
            Assert.False(await reader.NextResultAsync(token));
            return JsonSerializer.SerializeToElement(rows);
        }
        if (recordRecovery)
        {
            // Exercise real SQL empty/nonempty rowsets and nullable fields
            // before starting the mutation matrix. No synthetic receipts.
            var empty = await SqlRows("SELECT CAST(1 AS int) AS Id WHERE 1=0;", new[] { "Id" });
            Assert.Equal(0, empty.GetArrayLength());
            var populated = await SqlRows("SELECT CAST(1 AS int) AS Id, CAST(NULL AS int) AS OptionalId;", new[] { "Id", "OptionalId" });
            Assert.Equal(1, populated.GetArrayLength());
            Assert.Equal(1, populated[0].GetProperty("Id").GetInt32());
            Assert.Equal(JsonValueKind.Null, populated[0].GetProperty("OptionalId").ValueKind);
            // Real binary SQL data exercises zero and high-bit bytes; a text
            // conversion can corrupt them while still looking like a string.
            var binary = await SqlRows("SELECT CAST(0x00010880919DFF00 AS binary(8)) AS RowVersion;",
                new[] { "RowVersion" });
            Assert.Equal(1, binary.GetArrayLength());
            var hex = binary[0].GetProperty("RowVersion").GetString()!;
            Assert.Equal("00010880919DFF00", hex);
            Assert.Equal(new byte[] { 0, 1, 8, 0x80, 0x91, 0x9D, 0xFF, 0 }, Convert.FromHexString(hex));
        }
        var recoveryRowVersions = new Dictionary<string, string>(StringComparer.Ordinal);
        // Independent SQL snapshots for the synthetic Warehouse operations.
        // Emit before the corresponding assertions where possible; partial
        // JSONL is retained when the test fails. No credentials or tokens.
        async Task Receipt(string scenario, Guid operation, int target, int delta, int journal, int terminal,
            string expectedName, string? expectedState = null, JsonElement? resolution = null, int? status = null)
        {
            if (!recordRecovery) return;
            var marker = (long)(await Sql(markerSql))!;
            var productMarker = (long)(await Sql("SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';"))!;
            var j = await SqlRows(@"
SELECT OperationId,DeploymentEpoch,ActorUserId,OperationKind,RequestTargetId,ResultId,
       CONVERT(varchar(64),PublicProof,2) AS PublicProof
FROM dbo.MasterWriteJournal WHERE OperationId=@operation;",
                new[] { "OperationId", "DeploymentEpoch", "ActorUserId", "OperationKind", "RequestTargetId", "ResultId", "PublicProof" },
                ("@operation", operation));
            var t = await SqlRows(@"
SELECT OperationId,ReasonCode,OperatorDatabaseUser
FROM dbo.MasterWriteTerminalAudit WHERE OperationId=@operation;",
                new[] { "OperationId", "ReasonCode", "OperatorDatabaseUser" }, ("@operation", operation));
            var a = await SqlRows(customerCandidate ? @"
SELECT CustomerId,Code,Name,IsActive,RowVersion
FROM dbo.Customers WHERE CustomerId=@id;" : @"
SELECT WarehouseId,Code,Name,IsActive,RowVersion
FROM dbo.Warehouses WHERE WarehouseId=@id;",
                new[] { customerCandidate ? "CustomerId" : "WarehouseId", "Code", "Name", "IsActive", "RowVersion" }, ("@id", target));
            if (customerCandidate)
            {
                var warehouseMarker = (long)(await Sql("SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='warehouses';"))!;
                WriteRecovery(new { type = "operation", scenario, operation, actor, epoch, code, target,
                    expected = new { delta, journal, terminal, name = expectedName, state = expectedState },
                    observed = new { markerBefore, marker, productBefore = productBeforeCandidate, productMarker,
                        warehouseBefore = warehouseBeforeCandidate, warehouseMarker,
                        journal = j, terminal = t, rows = a, resolution, status } });
            }
            else
                WriteRecovery(new { type = "operation", scenario, operation, actor, epoch, code, target,
                    expected = new { delta, journal, terminal, name = expectedName, state = expectedState },
                    observed = new { markerBefore, marker, productBefore = productBeforeCandidate, productMarker,
                        journal = j, terminal = t, rows = a, resolution, status } });
            // Exercise real empty and populated journal/terminal arrays in
            // the existing 11-receipt matrix; the separate raw verifier also
            // checks these counts and all original test assertions remain.
            Assert.Equal(journal, j.GetArrayLength());
            Assert.Equal(terminal, t.GetArrayLength());
            Assert.Equal(1, a.GetArrayLength());
            recoveryRowVersions.Add(scenario, a[0].GetProperty("RowVersion").GetString()!);
        }
        await AssertLookup(first, false);
        await AssertLookup(second, false);
        var createId = Guid.NewGuid();
        var createBody = Body("initial");
        using var created = await Send(first, "Create", null, createId, createBody, null);
        var initial = (await Json(created, HttpStatusCode.OK)).GetProperty("data");
        var id = initial.GetProperty("id").GetInt32();
        var v1 = initial.GetProperty("rowVersion").GetString()!;
        Assert.True(CatalogRowVersion.TryDecode(v1, out _));
        await Receipt("create", createId, id, 1, 1, 0, "initial", status: (int)created.StatusCode);
        await Marker(1);
        await AssertLookup(first, true, "initial");
        await AssertLookup(second, true, "initial");
        if (productGeneration || warehouseCandidate || customerCandidate)
        {
            // F67-07: Master Write does not replay a successful mutation response.
            // Snapshot the committed rows independently of the HTTP response.
            var createProof = MasterWriteProtocol.CatalogRequestFingerprint(kind + ".Create", null, createBody);
            async Task<string> JournalSnapshot() => Assert.IsType<string>(await Sql(@"
SELECT (SELECT OperationId,DeploymentEpoch,ActorUserId,OperationKind,RequestTargetId,
               PublicProof,ResultId,ExpiresAtUtc
        FROM dbo.MasterWriteJournal WHERE ActorUserId=@actor
        ORDER BY OperationId FOR JSON PATH, INCLUDE_NULL_VALUES);", ("@actor", actor)));
            async Task<string> ProductSnapshot() => Assert.IsType<string>(await Sql(customerCandidate ? @"
SELECT (SELECT CustomerId,Code,Name,Address,Phone,TaxCode,IsActive,CreatedAtUtc,CreatedByUserId,
               UpdatedAtUtc,UpdatedByUserId,RowVersion
        FROM dbo.Customers WHERE CustomerId=@id FOR JSON PATH, INCLUDE_NULL_VALUES);" : warehouseCandidate ? @"
SELECT (SELECT WarehouseId,Code,Name,Address,IsActive,CreatedAtUtc,CreatedByUserId,
               UpdatedAtUtc,UpdatedByUserId,RowVersion
        FROM dbo.Warehouses WHERE WarehouseId=@id FOR JSON PATH, INCLUDE_NULL_VALUES);" : @"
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
            Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM dbo.{table} WHERE Code=@code;", ("@code", code)));
            var journalBefore = await JournalSnapshot();
            var productBefore = await ProductSnapshot();
            async Task AssertCreateUnchanged()
            {
                await Marker(1);
                Assert.Equal(journalBefore, await JournalSnapshot());
                Assert.Equal(1, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@operation;", ("@operation", createId)));
                Assert.Equal(0, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteTerminalAudit WHERE OperationId=@operation;", ("@operation", createId)));
                Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM dbo.{table} WHERE Code=@code;", ("@code", code)));
                Assert.Equal(productBefore, await ProductSnapshot());
                Assert.Equal(v1, CatalogRowVersion.Encode(Assert.IsType<byte[]>(await Sql(
                    $"SELECT RowVersion FROM dbo.{table} WHERE {key}=@id;", ("@id", id)))));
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
            await using (var recoveryHost = await LiveFixture.StartAsync(web45Enabled: true, realSql: live, catalogRowVersion: true, configureRealSql: configure))
            {
                using var recoveredCreate = await recoveryHost.SendAsync("GET",
                    "/api/v2/operations/" + createId.ToString("D") + "/resolution", null,
                    operationEpoch: epoch.ToString("D"), operationFingerprint: createProof,
                    masterWriteProtocol: MasterWriteProtocol.Version);
                var result = (await Json(recoveredCreate, HttpStatusCode.OK)).GetProperty("data");
                await Receipt("create-resolution", createId, id, 1, 1, 0, "initial", "COMMITTED", result, (int)recoveredCreate.StatusCode);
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
        var probesBeforeDetail = probes;
        Assert.Equal(v1, (await Get(first)).GetProperty("rowVersion").GetString());
        using (var page = await second.SendAsync("GET", prefix + "?search=" + code, null))
        {
            var items = (await Json(page, HttpStatusCode.OK)).GetProperty("data").GetProperty("items");
            Assert.Equal(v1, items.EnumerateArray().Single().GetProperty("rowVersion").GetString());
        }
        Assert.Equal(probesBeforeDetail, probes);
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
        await AssertLookup(first, true, winningName);
        await AssertLookup(second, true, winningName);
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
        await AssertLookup(first, false);
        await AssertLookup(second, false);
        using (var reactivate = await Send(first, "SetActive", id, Guid.NewGuid(), true, v3))
            Assert.Equal(HttpStatusCode.OK, reactivate.StatusCode);
        var v4 = (await Get(second)).GetProperty("rowVersion").GetString()!;
        await Marker(4);
        await AssertLookup(first, true, winningName);
        await AssertLookup(second, true, winningName);
        // A changed expected token cannot replay the winning operation.
        using (var replay = await Send(second, "Update", id, winnerId, winningBody, v4))
            Assert.Equal("Idempotency.KeyConflict", (await Json(replay, HttpStatusCode.Conflict)).GetProperty("error").GetProperty("code").GetString());
        // Independent Host instance after other successful edits: journal
        // resolves the ORIGINAL intent, not the current rowversion.
        await using var restarted = await LiveFixture.StartAsync(web45Enabled: true, realSql: live, catalogRowVersion: true, configureRealSql: configure);
        var beforeResolution = probes;
        var originalProof = CatalogRowVersion.VersionedFingerprint(kind + ".Update", id, winningBody, v1);
        using (var recovered = await restarted.SendAsync("GET", "/api/v2/operations/" + winnerId.ToString("D") + "/resolution", null,
            operationEpoch: epoch.ToString("D"), operationFingerprint: originalProof, masterWriteProtocol: MasterWriteProtocol.Version))
        {
            var result = (await Json(recovered, HttpStatusCode.OK)).GetProperty("data");
            await Receipt("update-resolution", winnerId, id, 4, 1, 0, winningName, "COMMITTED", result, (int)recovered.StatusCode);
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
            await Receipt("terminal-" + action, operation, id, 4, 0, 1, winningName, "NOT_EXECUTED", data, (int)recovered.StatusCode);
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
        Assert.Equal(beforeResolution, probes);
        await AssertLookup(restarted, true, winningName);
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
            await Receipt("terminal-certificate-fault", terminalFaultId, id, 4, 0, 0, winningName, status: (int)failed.StatusCode);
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
            await Receipt("journal-rollback", faultId, id, 4, 0, 0, winningName, status: (int)failed.StatusCode);
            Assert.NotEqual(HttpStatusCode.OK, failed.StatusCode);
            Assert.Equal(winningName, await Sql($"SELECT Name FROM dbo.{table} WHERE {key}=@id;", ("@id", id)));
            Assert.Equal(v4, CatalogRowVersion.Encode((byte[])(await Sql($"SELECT RowVersion FROM dbo.{table} WHERE {key}=@id;", ("@id", id)))!));
            Assert.Equal(0, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@id;", ("@id", faultId)));
            Assert.Equal(0, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteTerminalAudit WHERE OperationId=@id;", ("@id", faultId)));
        }
        finally { await Sql($"ALTER TABLE dbo.MasterWriteJournal DROP CONSTRAINT [{constraint}];"); }
        await Marker(4);
        await AssertLookup(first, true, winningName);
        if (exerciseLookup)
        {
            // Actual Kestrel response abort after the native handler has committed.
            var drop = Guid.NewGuid().ToString("N");
            var lostId = Guid.NewGuid();
            var lostBody = Body("committed lost ACK");
            await using var lostHost = await LiveFixture.StartAsync(web45Enabled: true, realSql: live,
                catalogRowVersion: true, configureRealSql: configure, abortAfterCorrelation: drop);
            await AssertLookup(lostHost, true, winningName);
            try
            {
                await Assert.ThrowsAnyAsync<System.Net.Http.HttpRequestException>(() =>
                    Send(lostHost, "Update", id, lostId, lostBody, v4, correlation: drop));
            }
            finally
            {
                await Receipt("lost-ack", lostId, id, 5, 1, 0, "committed lost ACK");
            }
            await Marker(5);
            Assert.Equal(1, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@id;", ("@id", lostId)));
            await AssertLookup(first, true, "committed lost ACK");
            await AssertLookup(lostHost, true, "committed lost ACK");
            var beforeLookupResolution = probes;
            using var resolved = await restarted.SendAsync("GET", "/api/v2/operations/" + lostId.ToString("D") + "/resolution", null,
                operationEpoch: epoch.ToString("D"),
                operationFingerprint: CatalogRowVersion.VersionedFingerprint(kind + ".Update", id, lostBody, v4),
                masterWriteProtocol: MasterWriteProtocol.Version);
            var lostResolution = (await Json(resolved, HttpStatusCode.OK)).GetProperty("data");
            await Receipt("lost-ack-resolution", lostId, id, 5, 1, 0, "committed lost ACK", "COMMITTED", lostResolution, (int)resolved.StatusCode);
            Assert.Equal("COMMITTED", lostResolution.GetProperty("state").GetString());
            Assert.Equal(beforeLookupResolution, probes);
            var v5 = (await Get(restarted)).GetProperty("rowVersion").GetString()!;
            var cleanupId = Guid.NewGuid();
            var cleanupBody = Body("committed cleanup failure");
            var armed = 0;
            var injected = 0;
            void WithCleanupFault(IServiceCollection services)
            {
                configure?.Invoke(services);
                var original = services.Single(x => x.ServiceType == typeof(IUnitOfWorkFactory));
                services.Replace(ServiceDescriptor.Scoped<IUnitOfWorkFactory>(provider =>
                    new PostCommitFaultFactory((IUnitOfWorkFactory)original.ImplementationFactory!(provider), () =>
                    {
                        if (Interlocked.Exchange(ref armed, 0) == 1)
                        {
                            Interlocked.Increment(ref injected);
                            throw new InvalidOperationException("Injected post-COMMIT cleanup failure");
                        }
                    })));
            }
            await using var faultHost = await LiveFixture.StartAsync(web45Enabled: true, realSql: live,
                catalogRowVersion: true, configureRealSql: WithCleanupFault);
            await AssertLookup(faultHost, true, "committed lost ACK");
            Volatile.Write(ref armed, 1);
            using (var failed = await Send(faultHost, "Update", id, cleanupId, cleanupBody, v5))
            {
                await Receipt("post-commit-cleanup", cleanupId, id, 6, 1, 0, "committed cleanup failure", status: (int)failed.StatusCode);
                Assert.NotEqual(HttpStatusCode.OK, failed.StatusCode);
            }
            Assert.Equal(1, injected);
            await Marker(6);
            Assert.Equal(1, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@id;", ("@id", cleanupId)));
            await AssertLookup(first, true, "committed cleanup failure");
            await AssertLookup(faultHost, true, "committed cleanup failure");
            using var cleanupResolved = await restarted.SendAsync("GET", "/api/v2/operations/" + cleanupId.ToString("D") + "/resolution", null,
                operationEpoch: epoch.ToString("D"),
                operationFingerprint: CatalogRowVersion.VersionedFingerprint(kind + ".Update", id, cleanupBody, v5),
                masterWriteProtocol: MasterWriteProtocol.Version);
            var cleanupResolution = (await Json(cleanupResolved, HttpStatusCode.OK)).GetProperty("data");
            await Receipt("post-commit-cleanup-resolution", cleanupId, id, 6, 1, 0, "committed cleanup failure", "COMMITTED", cleanupResolution, (int)cleanupResolved.StatusCode);
            Assert.Equal("COMMITTED", cleanupResolution.GetProperty("state").GetString());
            if (recordRecovery)
            {
                // Check all emitted SQL rowversions against the actual HTTP
                // versions at the corresponding committed state, including
                // the version recovered after the injected cleanup failure.
                var v6 = (await Get(restarted)).GetProperty("rowVersion").GetString()!;
                void AssertReceiptVersions(string wire, params string[] scenarios)
                {
                    foreach (var scenario in scenarios)
                        Assert.Equal(wire, CatalogRowVersion.Encode(Convert.FromHexString(recoveryRowVersions[scenario])));
                }
                Assert.Equal(11, recoveryRowVersions.Count);
                AssertReceiptVersions(v1, "create", "create-resolution");
                AssertReceiptVersions(v4, "update-resolution", "terminal-Update", "terminal-SetActive",
                    "terminal-certificate-fault", "journal-rollback");
                AssertReceiptVersions(v5, "lost-ack", "lost-ack-resolution");
                AssertReceiptVersions(v6, "post-commit-cleanup", "post-commit-cleanup-resolution");
            }
        }
    }

    // The actual SQL commit completes; inject only the exception that a
    // failing post-commit cleanup would surface. Existing foundation tests
    // separately prove actual transaction-disposal state semantics.
    private sealed class PostCommitFaultFactory(IUnitOfWorkFactory inner, Action fault) : IUnitOfWorkFactory
    {
        public IUnitOfWork Create() => new FaultedUnit(inner.Create(), fault);
        public async Task<IUnitOfWork> CreateAsync(CancellationToken token) => new FaultedUnit(await inner.CreateAsync(token), fault);
        private sealed class FaultedUnit(IUnitOfWork unit, Action fault) : IUnitOfWork
        {
            public UnitOfWorkState State => unit.State;
            public void BeginTransaction() => unit.BeginTransaction();
            public T Repository<T>() where T : class => unit.Repository<T>();
            public void Rollback() => unit.Rollback();
            public void Dispose() => unit.Dispose();
            public void Commit() { unit.Commit(); fault(); }
        }
    }
}
