using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Infrastructure.Operations;
using Xunit;
using Fixture = MyDmsVn.Server.AspNetCoreHost.Tests.CatalogLookupCacheGenerationSqlTests;
using Perf = MyDmsVn.Server.AspNetCoreHost.Tests.CatalogLookupCacheFocusedPerfSqlTests;
using LiveFixture = MyDmsVn.Server.AspNetCoreHost.Tests.Vps05cDesktopRouteLiveParityTests.DesktopLiveFixture;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class CatalogLookupCacheMixedContentionSqlTests
{
    private const string DirectCode = "CACHE02-B001";
    private const string JournalCode = "CACHE02-B002";

    // A DMV may have no matching session/request during asynchronous startup.
    // Normalize only that SQL NULL result; malformed/non-array JSON still fails.
    private const string RequestSnapshotSql = @"SELECT COALESCE((SELECT r.session_id AS sessionId,r.blocking_session_id AS blockingSessionId,
r.wait_type AS waitType,r.wait_time AS waitMs,r.wait_resource AS waitResource,r.transaction_id AS transactionId,s.program_name AS application
FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id=r.session_id
WHERE s.program_name IN(@direct,@probe,@journal) ORDER BY r.session_id FOR JSON PATH, INCLUDE_NULL_VALUES), N'[]');";

    private const string LockSnapshotSql = @"SELECT COALESCE((SELECT l.request_session_id AS sessionId,s.program_name AS application,
l.resource_type AS resourceType,l.resource_subtype AS resourceSubtype,l.resource_database_id AS databaseId,
l.resource_associated_entity_id AS resourceId,l.resource_description AS description,l.request_mode AS mode,
l.request_status AS status,l.request_owner_type AS ownerType,l.request_owner_id AS ownerId,
CAST(CASE WHEN l.resource_database_id=DB_ID() AND
((l.resource_type='OBJECT' AND l.resource_associated_entity_id=OBJECT_ID(N'dbo.CatalogLookupGeneration'))
OR (l.resource_type IN('KEY','PAGE','RID','HOBT') AND l.resource_associated_entity_id IN
(SELECT hobt_id FROM sys.partitions WHERE object_id=OBJECT_ID(N'dbo.CatalogLookupGeneration'))))
THEN 1 ELSE 0 END AS bit) AS isMarker
FROM sys.dm_tran_locks l JOIN sys.dm_exec_sessions s ON s.session_id=l.request_session_id
WHERE s.program_name IN(@direct,@probe,@journal) ORDER BY l.request_session_id,l.resource_associated_entity_id,l.request_mode
FOR JSON PATH, INCLUDE_NULL_VALUES), N'[]');";

    private static async Task<JsonElement> Snapshot(
        SqlConnection oracle, string statement, string directApp, string probeApp, string journalApp, CancellationToken ct)
    {
        using var cmd = new SqlCommand(statement, oracle) { CommandTimeout = 10 };
        cmd.Parameters.AddWithValue("@direct", directApp);
        cmd.Parameters.AddWithValue("@probe", probeApp);
        cmd.Parameters.AddWithValue("@journal", journalApp);
        var json = Assert.IsType<string>(await cmd.ExecuteScalarAsync(ct));
        using var document = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, document.RootElement.ValueKind);
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task DirectWriterJournalWriterAndCommittedProbeContendOnSameMarker()
    {
        var token = TestContext.Current.CancellationToken;
        await using var oracle = new SqlConnection(Perf.Oracle(20));
        await oracle.OpenAsync(token);
        Assert.Equal(SqlSchemaDefinitionFingerprint.Schema20, await SqlSchemaDefinitionFingerprint.ReadAsync(oracle, token));
        var markerObject = await Fixture.Scalar<int>(oracle, "SELECT OBJECT_ID(N'dbo.CatalogLookupGeneration',N'U');", token);
        // DB_ID() returns smallint on SQL Server; keep the strict Int32 oracle.
        var database = await Fixture.Scalar<int>(oracle, "SELECT CONVERT(int, DB_ID());", token);
        var markerResources = await Fixture.Scalar<string>(oracle, @"SELECT (SELECT object_id,index_id,partition_number,hobt_id
FROM sys.partitions WHERE object_id=OBJECT_ID(N'dbo.CatalogLookupGeneration') ORDER BY index_id,partition_number FOR JSON PATH);", token);
        // Real-SQL regression: use the exact polling queries and fresh application
        // tags that have never opened a connection. Both empty observations must
        // be valid JSON arrays, not lock proof. Keep this within the existing Fact.
        var emptyApp = "cache02empty_" + Guid.NewGuid().ToString("N");
        var emptyRequests = await Snapshot(oracle, RequestSnapshotSql,
            emptyApp + "_direct", emptyApp + "_probe", emptyApp + "_journal", token);
        var emptyLocks = await Snapshot(oracle, LockSnapshotSql,
            emptyApp + "_direct", emptyApp + "_probe", emptyApp + "_journal", token);
        await Perf.WriteJson("empty-dmv-snapshot.json", new { applicationPrefix = emptyApp, requests = emptyRequests, locks = emptyLocks }, token);
        Assert.Empty(emptyRequests.EnumerateArray());
        Assert.Empty(emptyLocks.EnumerateArray());

        var username = "cache02-focused-actor";
        var session = Guid.NewGuid();
        async Task<object?> Sql(string query, params (string Name, object Value)[] values)
        {
            using var cmd = new SqlCommand(query, oracle) { CommandTimeout = 15 };
            foreach (var v in values) cmd.Parameters.AddWithValue(v.Name, v.Value);
            return await cmd.ExecuteScalarAsync(token);
        }
        var actor = Assert.IsType<int>(await Sql(@"
DECLARE @ids TABLE(UserId int NOT NULL);
INSERT dbo.Users(Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm)
OUTPUT INSERTED.UserId INTO @ids(UserId) VALUES(@name,UPPER(@name),@name,N'Local',N'test',N'test',N'test');
SELECT UserId FROM @ids;", ("@name", username)));
        await Sql(@"
INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES(@actor,N'Catalog.Products.Read',1),(@actor,N'Catalog.Products.Write',1);
INSERT dbo.WebAuthSessions(SessionId,UserId,CreatedAtUtc,AbsoluteExpiresAtUtc,IdleExpiresAtUtc)
VALUES(@session,@actor,SYSUTCDATETIME(),DATEADD(hour,2,SYSUTCDATETIME()),DATEADD(hour,1,SYSUTCDATETIME()));", ("@actor", actor), ("@session", session));
        var epoch = Assert.IsType<Guid>(await Sql("SELECT DeploymentEpoch FROM dbo.WebDeploymentState WHERE Id=1;"));
        var id = Assert.IsType<int>(await Sql("SELECT ProductId FROM dbo.Products WHERE Code=@code;", ("@code", JournalCode)));
        var counts = new[] { (true, true), (true, false), (false, true), (false, false) };
        foreach (var (commitDirect, commitJournal) in counts)
        {
            var stem = "mixed-" + (commitDirect ? "commit" : "rollback") + "-" + (commitJournal ? "commit" : "rollback");
            var operation = Guid.NewGuid();
            var app = "cache02mix_" + Guid.NewGuid().ToString("N");
            var directApp = app + "_direct";
            var probeApp = app + "_probe";
            var journalApp = app + "_journal";
            var directConnection = Perf.Runtime(20, directApp, false);
            var journalConnection = Perf.Runtime(20, journalApp, false);
            var probeConnection = Perf.Runtime(20, probeApp, false);
            var generationBefore = await Perf.Generation(oracle, token);
            var directBefore = Assert.IsType<string>(await Sql("SELECT Name FROM dbo.Products WHERE Code=@code;", ("@code", DirectCode)));
            var directVersion = Assert.IsType<byte[]>(await Sql("SELECT RowVersion FROM dbo.Products WHERE Code=@code;", ("@code", DirectCode)));
            var journalBefore = Assert.IsType<string>(await Sql("SELECT Name FROM dbo.Products WHERE Code=@code;", ("@code", JournalCode)));
            var journalVersion = Assert.IsType<byte[]>(await Sql("SELECT RowVersion FROM dbo.Products WHERE Code=@code;", ("@code", JournalCode)));
            var directName = "Direct " + operation.ToString("N");
            var journalName = "Journal " + operation.ToString("N");
            var body = new SaveProductRequest(JournalCode, journalName, "EA");
            var expected = CatalogRowVersion.Encode(journalVersion);
            var proof = CatalogRowVersion.VersionedFingerprint(MasterWriteProtocol.ProductUpdate, id, body, expected);
            var wire = JsonSerializer.Serialize(body, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            var constraint = "CK_Cache02Perf_" + operation.ToString("N");
            if (!commitJournal)
                await Sql($"ALTER TABLE dbo.MasterWriteJournal WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK (OperationId<>'{operation:D}');");

            try
            {
                await using var host = await LiveFixture.StartAsync(web45Enabled: true,
                    realSql: (journalConnection, CurrentUser.Authenticated(actor, username, username, true), session), catalogRowVersion: true);
                await using var direct = new SqlConnection(directConnection);
                await direct.OpenAsync(token);
                var directId = direct.ServerProcessId;
                await using var trace = await Perf.ServerWorkTrace.Start(oracle, app, stem, new[] { directApp, journalApp, probeApp }, token, includeErrors: true);

                using var tx = direct.BeginTransaction();
                Task<long>? probePending = null;
                Task<System.Net.Http.HttpResponseMessage>? journalPending = null;
                JsonElement requests = JsonDocument.Parse("[]").RootElement.Clone();
                JsonElement locks = JsonDocument.Parse("[]").RootElement.Clone();
                JsonElement matched = default;
                bool waitProved = false;
                long probeStart = 0, journalStart = 0;
                async Task<long> Probe()
                {
                    await using var connection = new SqlConnection(probeConnection);
                    await connection.OpenAsync(token);
                    return await Perf.Generation(connection, token);
                }
                bool WaitRequest(string application) => requests.EnumerateArray().Any(row =>
                    row.GetProperty("application").GetString() == application &&
                    (row.GetProperty("waitType").GetString() ?? "").StartsWith("LCK_M_", StringComparison.Ordinal) &&
                    row.GetProperty("blockingSessionId").GetInt32() > 0);
                bool SameResource(JsonElement a, JsonElement b) =>
                    a.GetProperty("databaseId").GetInt32() == b.GetProperty("databaseId").GetInt32() &&
                    a.GetProperty("resourceType").GetString() == b.GetProperty("resourceType").GetString() &&
                    a.GetProperty("resourceId").GetInt64() == b.GetProperty("resourceId").GetInt64() &&
                    a.GetProperty("description").GetString() == b.GetProperty("description").GetString();
                bool IsWait(JsonElement row, string application, JsonElement owner) =>
                    row.GetProperty("application").GetString() == application &&
                    row.GetProperty("isMarker").GetBoolean() &&
                    (row.GetProperty("status").GetString() is "WAIT" or "CONVERT") &&
                    SameResource(row, owner);

                try
                {
                    using (var cmd = new SqlCommand("UPDATE dbo.Products SET Name=@name WHERE Code=@code;", direct, tx) { CommandTimeout = 15 })
                    {
                        cmd.Parameters.AddWithValue("@name", directName);
                        cmd.Parameters.AddWithValue("@code", DirectCode);
                        Assert.Equal(1, await cmd.ExecuteNonQueryAsync(token));
                    }
                    // Observe the uncommitted increment only through its own transaction.
                    Assert.Equal(generationBefore + 1, await Fixture.Scalar<long>(direct,
                        "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';", token, tx));
                    probeStart = Stopwatch.GetTimestamp();
                    probePending = Probe();
                    journalStart = Stopwatch.GetTimestamp();
                    journalPending = host.SendAsync("PUT", "/api/v1/catalog/products/" + id, wire,
                        operationKey: operation.ToString("D"), operationEpoch: epoch.ToString("D"),
                        operationFingerprint: proof, masterWriteProtocol: MasterWriteProtocol.Version,
                        expectedRowVersion: expected);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(8));
                    while (true)
                    {
                        requests = await Snapshot(oracle, RequestSnapshotSql, directApp, probeApp, journalApp, deadline.Token);
                        locks = await Snapshot(oracle, LockSnapshotSql, directApp, probeApp, journalApp, deadline.Token);
                        foreach (var owner in locks.EnumerateArray().Where(row =>
                            row.GetProperty("sessionId").GetInt32() == directId &&
                            row.GetProperty("databaseId").GetInt32() == database &&
                            row.GetProperty("isMarker").GetBoolean() &&
                            row.GetProperty("mode").GetString() == "X" &&
                            row.GetProperty("status").GetString() == "GRANT" &&
                            row.GetProperty("ownerType").GetString() == "TRANSACTION"))
                        {
                            if (WaitRequest(probeApp) && WaitRequest(journalApp) &&
                                locks.EnumerateArray().Any(row => IsWait(row, probeApp, owner) && row.GetProperty("mode").GetString() == "S") &&
                                locks.EnumerateArray().Any(row => IsWait(row, journalApp, owner) && (row.GetProperty("mode").GetString() is "U" or "X")))
                            {
                                matched = owner.Clone();
                                waitProved = true;
                                break;
                            }
                        }
                        if (waitProved) break;
                        Assert.False(probePending.IsCompleted, "Committed probe escaped the held marker lock.");
                        Assert.False(journalPending.IsCompleted, "Journal writer did not reach the held marker lock.");
                        await Task.Delay(20, deadline.Token);
                    }
                    Assert.False(probePending.IsCompleted);
                    Assert.False(journalPending.IsCompleted);
                    // Preserve the SQL observation before releasing the barrier.
                    await Perf.WriteJson(stem + "-locks.json", new
                    {
                        databaseId = database, markerObjectId = markerObject,
                        markerPartitions = JsonDocument.Parse(markerResources).RootElement.Clone(),
                        directApp, probeApp, journalApp, directId, waitProved, matched, requests, locks
                    }, token);
                    if (commitDirect) tx.Commit(); else tx.Rollback();
                }
                finally
                {
                    if (tx.Connection != null) tx.Rollback();
                    // Keep partial DMV evidence on assertion/cancellation as well.
                    if (!waitProved)
                        await Perf.WriteJson(stem + "-locks.json", new
                        {
                            databaseId = database, markerObjectId = markerObject,
                            markerPartitions = JsonDocument.Parse(markerResources).RootElement.Clone(),
                            directApp, probeApp, journalApp, directId, waitProved, requests, locks
                        });
                }
                Assert.NotNull(probePending);
                Assert.NotNull(journalPending);
                var observed = await probePending!.WaitAsync(TimeSpan.FromSeconds(20), token);
                var probeElapsed = Stopwatch.GetElapsedTime(probeStart).TotalMilliseconds;
                using var response = await journalPending!.WaitAsync(TimeSpan.FromSeconds(20), token);
                var journalElapsed = Stopwatch.GetElapsedTime(journalStart).TotalMilliseconds;
                var finalGeneration = await Perf.Generation(oracle, token);
                var expectedFinal = generationBefore + (commitDirect ? 1 : 0) + (commitJournal ? 1 : 0);
                var afterDirect = generationBefore + (commitDirect ? 1 : 0);
                var journalCount = Assert.IsType<int>(await Sql("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@operation AND ResultId=@result;", ("@operation", operation), ("@result", id)));
                var anyJournal = Assert.IsType<int>(await Sql("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@operation;", ("@operation", operation)));
                var terminalCount = Assert.IsType<int>(await Sql("SELECT COUNT(*) FROM dbo.MasterWriteTerminalAudit WHERE OperationId=@operation;", ("@operation", operation)));
                var directAfterName = Assert.IsType<string>(await Sql("SELECT Name FROM dbo.Products WHERE Code=@code;", ("@code", DirectCode)));
                var journalAfterName = Assert.IsType<string>(await Sql("SELECT Name FROM dbo.Products WHERE Code=@code;", ("@code", JournalCode)));
                var directAfterVersion = Assert.IsType<byte[]>(await Sql("SELECT RowVersion FROM dbo.Products WHERE Code=@code;", ("@code", DirectCode)));
                var journalAfterVersion = Assert.IsType<byte[]>(await Sql("SELECT RowVersion FROM dbo.Products WHERE Code=@code;", ("@code", JournalCode)));
                await Perf.WriteJson(stem + "-outcome.json", new
                {
                    operationId = operation, commitDirect, commitJournal, generationBefore, observed, finalGeneration, expectedFinal,
                    status = (int)response.StatusCode, journalCount, anyJournal, terminalCount,
                    directBefore, directName, directAfterName, journalBefore, journalName, journalAfterName,
                    directVersionBefore = Convert.ToHexString(directVersion), directVersionAfter = Convert.ToHexString(directAfterVersion),
                    journalVersionBefore = Convert.ToHexString(journalVersion), journalVersionAfter = Convert.ToHexString(journalAfterVersion),
                    probeElapsedMs = probeElapsed, journalElapsedMs = journalElapsed,
                    constraint = commitJournal ? null : constraint,
                    note = "Observed completion elapsed includes barrier/polling and host/connection overhead; not production latency."
                }, token);
                Assert.Equal(expectedFinal, finalGeneration);
                Assert.Contains(observed, new[] { afterDirect, expectedFinal });
                if (commitJournal) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                else Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(commitJournal ? 1 : 0, journalCount);
                Assert.Equal(journalCount, anyJournal);
                Assert.Equal(0, terminalCount);
                Assert.Equal(commitDirect ? directName : directBefore, directAfterName);
                Assert.Equal(commitJournal ? journalName : journalBefore, journalAfterName);
                Assert.Equal(!commitDirect, directVersion.SequenceEqual(directAfterVersion));
                Assert.Equal(!commitJournal, journalVersion.SequenceEqual(journalAfterVersion));
            }
            finally
            {
                if (!commitJournal)
                    await Fixture.Execute(oracle, $"ALTER TABLE dbo.MasterWriteJournal DROP CONSTRAINT [{constraint}];", CancellationToken.None);
            }
        }
        Assert.Equal(SqlSchemaDefinitionFingerprint.Schema20, await SqlSchemaDefinitionFingerprint.ReadAsync(oracle, token));
        await Perf.WriteJson("mixed-complete.json", new { cases = counts.Length, markerObjectId = markerObject, databaseId = database, fingerprint = SqlSchemaDefinitionFingerprint.Schema20 }, token);
    }
}
