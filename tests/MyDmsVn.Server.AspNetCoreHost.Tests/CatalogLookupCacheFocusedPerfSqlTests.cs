using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Catalog;
using MyDmsVn.Server.Application.Persistence;
using MyDmsVn.Server.Domain.Catalog;
using MyDmsVn.Server.Infrastructure;
using MyDmsVn.Server.Infrastructure.Operations;
using Xunit;
using Fixture = MyDmsVn.Server.AspNetCoreHost.Tests.CatalogLookupCacheGenerationSqlTests;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class CatalogLookupCacheFocusedPerfSqlTests
{
    internal static string Root => Environment.GetEnvironmentVariable("GITHUB_WORKSPACE")
        ?? throw new InvalidOperationException("Disposable CI workspace required.");
    internal static string Evidence => Path.Combine(Root, "cache02-focused");
    internal static string Database(int schema) => schema switch
    {
        19 => "MyDmsVnVps07bCiCatalogLookupPerf19",
        20 => "MyDmsVnVps07bCiCatalogLookupPerf20",
        _ => throw new ArgumentOutOfRangeException(nameof(schema))
    };
    internal static string Oracle(int schema) => Fixture.Connection($"MYDMSVN_CACHE02_PERF{schema}_SQL", Database(schema), "sa");
    internal static string Runtime(int schema, string application, bool pooling) =>
        new SqlConnectionStringBuilder(Fixture.Connection($"MYDMSVN_CACHE02_PERF{schema}_RUNTIME_SQL",
            Database(schema), "cache02_perf_runtime", pooling)) { ApplicationName = application }.ConnectionString;
    internal static Task<long> Generation(SqlConnection db, CancellationToken token, SqlTransaction? tx = null) =>
        Fixture.Scalar<long>(db, "SELECT Generation FROM dbo.CatalogLookupGeneration WITH (READCOMMITTEDLOCK) WHERE Family='products';", token, tx);
    internal static async Task WriteJson(string file, object value, CancellationToken token = default)
    {
        Directory.CreateDirectory(Evidence);
        await File.WriteAllTextAsync(Path.Combine(Evidence, file), JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }), token);
    }
    private static string Sha(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private const string LogicalFixture = @"SELECT (SELECT ProductId,Code,Name,Unit,IsActive,CreatedAtUtc,CreatedByUserId,
UpdatedAtUtc,UpdatedByUserId FROM dbo.Products ORDER BY ProductId FOR JSON PATH, INCLUDE_NULL_VALUES);";
    private const string ProductState = @"SELECT (SELECT ProductId,Code,Name,Unit,IsActive,CreatedAtUtc,CreatedByUserId,
UpdatedAtUtc,UpdatedByUserId,RowVersion FROM dbo.Products ORDER BY ProductId FOR JSON PATH, INCLUDE_NULL_VALUES);";

    [Fact]
    public async Task AlternateEquivalentSchemaPairsWithServerWorkEvidence()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Evidence);
        using var protocol = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(Root, "docs/evidence/cache02a1-focused-perf-protocol.json"), token));
        var p = protocol.RootElement;
        var warmup = p.GetProperty("warmupPerOperation").GetInt32();
        var samples = p.GetProperty("samplesPerOperation").GetInt32();
        var order = p.GetProperty("order").EnumerateArray().Select(x => x.EnumerateArray().Select(y => y.GetInt32()).ToArray()).ToArray();
        var keys = p.GetProperty("operations").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(6, order.Length);
        Assert.Equal(50, warmup);
        Assert.Equal(400, samples);
        Assert.Equal(new[] { "limit25", "limit200", "createRollback", "updateRollback", "setActiveRollback" }, keys);
        await using var db19 = new SqlConnection(Oracle(19));
        await using var db20 = new SqlConnection(Oracle(20));
        await db19.OpenAsync(token);
        await db20.OpenAsync(token);
        var databases = new Dictionary<int, SqlConnection> { [19] = db19, [20] = db20 };
        var initial = new Dictionary<int, string>();
        var logical = new Dictionary<int, string>();
        var options = new Dictionary<int, string>();
        var hashes = new Dictionary<int, string>();
        var generations = new Dictionary<int, long>();
        foreach (var schema in new[] { 19, 20 })
        {
            var db = databases[schema];
            var runtime = Runtime(schema, $"cache02perf_admission_{schema}", false);
            var checker = new SqlWeb5SchemaCompatibilityChecker(runtime, requireCatalogConflict: true,
                requirePermissionGeneration: true, requireCatalogLookupGeneration: schema == 20);
            Assert.True((await checker.CheckAsync(token)).IsCompatible);
            await new SqlWebRuntimePrincipalValidator(requireResolution: true, requireDesktopApi: true,
                requirePermissionGeneration: true, requireCatalogLookupGeneration: schema == 20).ValidateAsync(runtime, token);
            hashes[schema] = await SqlSchemaDefinitionFingerprint.ReadAsync(db, token);
            Assert.Equal(schema == 19 ? SqlSchemaDefinitionFingerprint.Schema19 : SqlSchemaDefinitionFingerprint.Schema20, hashes[schema]);
            Assert.Equal(schema, await Fixture.Scalar<int>(db, "SELECT COUNT(*) FROM dbo.SchemaVersions;", token));
            Assert.Equal(schema, await Fixture.Scalar<int>(db, "SELECT COUNT(*) FROM dbo.FluentMigratorVersionInfo;", token));
            Assert.Equal(p.GetProperty("fixtureRows").GetInt32(), await Fixture.Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Products WHERE IsActive=1;", token));
            Assert.Equal(250, await Fixture.Scalar<int>(db, "SELECT COUNT(*) FROM dbo.Products;", token));
            logical[schema] = await Fixture.Scalar<string>(db, LogicalFixture, token);
            initial[schema] = await Fixture.Scalar<string>(db, ProductState, token);
            await File.WriteAllTextAsync(Path.Combine(Evidence, $"fixture-{schema}-logical.json"), logical[schema], token);
            await File.WriteAllTextAsync(Path.Combine(Evidence, $"fixture-{schema}-before.json"), initial[schema], token);
            options[schema] = await Fixture.Scalar<string>(db, @"SELECT (SELECT compatibility_level,collation_name,is_read_committed_snapshot_on,
snapshot_isolation_state,is_auto_create_stats_on,is_auto_update_stats_on FROM sys.databases
WHERE database_id=DB_ID() FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);", token);
            if (schema == 20) generations[schema] = await Generation(db, token);
        }
        Assert.Equal(logical[19], logical[20]);
        Assert.Equal(options[19], options[20]);
        await WriteJson("fixture.json", new
        {
            rows = 250, logicalFixtureSha256 = Sha(logical[19]), logicalFixture = JsonDocument.Parse(logical[19]).RootElement.Clone(),
            stateHashes = initial.ToDictionary(x => x.Key, x => Sha(x.Value)), fingerprints = hashes,
            databaseOptions = JsonDocument.Parse(options[19]).RootElement.Clone(), generation20 = generations[20],
            sqlVersion = await Fixture.Scalar<string>(db19, "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion'));", token),
            engineEdition = await Fixture.Scalar<int>(db19, "SELECT CONVERT(int,SERVERPROPERTY('EngineEdition'));", token),
            pooling = true, cache = "disabled", timing = "Stopwatch elapsed milliseconds; raw native repository; includes transaction rollback and pool checkout"
        }, token);

        for (var pair = 1; pair <= order.Length; pair++)
        {
            Assert.Equal(pair % 2 == 1 ? new[] { 19, 20 } : new[] { 20, 19 }, order[pair - 1]);
            for (var position = 0; position < 2; position++)
            {
                var schema = order[pair - 1][position];
                var db = databases[schema];
                var stem = $"pair-{pair}-position-{position + 1}-schema-{schema}";
                var prefix = "cache02perf_" + Guid.NewGuid().ToString("N");
                var existingId = await Fixture.Scalar<int>(db, "SELECT ProductId FROM dbo.Products WHERE Code=N'CACHE02-B001';", token);
                var version = await Fixture.Scalar<byte[]>(db, "SELECT RowVersion FROM dbo.Products WHERE Code=N'CACHE02-B001';", token);
                var operations = keys.Select(key => new Operation(key, schema, prefix + "_" + key, existingId, version)).ToArray();
                try
                {
                    // Both sides receive the same per-operation warmup. App names
                    // isolate SQL work; the XE session starts only after warmup.
                    for (var i = 0; i < warmup; i++)
                        foreach (var op in operations) await op.Run(token);
                    var results = keys.ToDictionary(key => key, _ => new double[samples]);
                    await using (var trace = await ServerWorkTrace.Start(db, prefix, stem, operations.Select(x => x.Application).ToArray(), token))
                    {
                        for (var i = 0; i < samples; i++)
                            foreach (var op in operations)
                            {
                                var start = Stopwatch.GetTimestamp();
                                await op.Run(token);
                                results[op.Key][i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                            }
                        await WriteJson(stem + "-samples.json", new
                        {
                            pair, position = position + 1, schema, warmup, count = samples, cache = "disabled",
                            pooling = true, applications = operations.ToDictionary(x => x.Key, x => x.Application),
                            samples = results
                        }, token);
                    }
                    Assert.Equal(initial[schema], await Fixture.Scalar<string>(db, ProductState, token));
                    if (schema == 20) Assert.Equal(generations[20], await Generation(db, token));
                }
                finally { foreach (var op in operations) op.Dispose(); }
            }
        }
        foreach (var schema in new[] { 19, 20 })
        {
            var after = await Fixture.Scalar<string>(databases[schema], ProductState, token);
            await File.WriteAllTextAsync(Path.Combine(Evidence, $"fixture-{schema}-after.json"), after, token);
            Assert.Equal(initial[schema], after);
        }
        await WriteJson("paired-complete.json", new { pairs = order.Length, blocks = order.Length * 2, samples = order.Length * 2 * keys.Length * samples,
            fixtureUnchanged = true, generation20Unchanged = true }, token);
    }

    internal sealed class Operation : IDisposable
    {
        private readonly string _connection;
        private readonly ServiceProvider _provider;
        private readonly IServiceScope _scope;
        private readonly IProductQueryService _query;
        private readonly IUnitOfWorkFactory _factory;
        private readonly int _existingId;
        private readonly byte[] _version;
        internal string Key { get; }
        internal string Application { get; }
        internal Operation(string key, int schema, string app, int existingId, byte[] version)
        {
            Key = key; Application = app; _existingId = existingId; _version = version;
            _connection = Runtime(schema, app, true);
            var services = new ServiceCollection();
            services.AddSqlPersistence(_connection, catalogRowVersion: true);
            _provider = services.BuildServiceProvider();
            _scope = _provider.CreateScope();
            _query = _scope.ServiceProvider.GetRequiredService<IProductQueryService>();
            _factory = _scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        }

        internal async Task Run(CancellationToken token)
        {
            if (Key is "limit25" or "limit200")
            {
                var limit = Key == "limit25" ? 25 : 200;
                var rows = await _query.LookupAsync(new CatalogLookupRequest(null, limit), token);
                Assert.Equal(limit, rows.Count);
                Assert.All(rows, row => Assert.True(row.IsActive));
                return;
            }
            using var uow = _factory.Create();
            uow.BeginTransaction();
            var repository = uow.Repository<ICatalogWriteRepository>();
            switch (Key)
            {
                case "createRollback":
                    var row = new Product { Code = "CACHE02-FOCUSED-ROLLBACK", Name = "Rolled back", Unit = "EA" };
                    Assert.True(await repository.InsertProductAsync(row, token) > 0);
                    Assert.Equal(8, Assert.IsType<byte[]>(row.RowVersion).Length);
                    break;
                case "updateRollback":
                    var edit = new Product { Id = _existingId, Code = "CACHE02-B001", Name = "Rolled back edit", Unit = "EA",
                        RowVersion = _version, UpdatedAtUtc = DateTime.UtcNow };
                    Assert.IsType<Product>(await repository.UpdateProductAsync(edit, token));
                    break;
                case "setActiveRollback":
                    Assert.True(await ((ICatalogVersionedActiveRepository)repository).SetProductActiveAsync(
                        _existingId, false, DateTime.UtcNow, null, _version, token));
                    break;
                default: throw new InvalidOperationException("Unknown pinned operation.");
            }
            uow.Rollback();
        }
        // Diagnostic-only phase clocks. The pinned acceptance Run method above
        // is deliberately unchanged; use identical repository calls and rollback.
        internal async Task<WriterPhase> MeasureWriter(CancellationToken token)
        {
            Assert.True(Key is "createRollback" or "updateRollback" or "setActiveRollback");
            var start = Stopwatch.GetTimestamp();
            var uow = _factory.Create();
            long began, wrote, rolledBack;
            try
            {
                uow.BeginTransaction();
                began = Stopwatch.GetTimestamp();
                var repository = uow.Repository<ICatalogWriteRepository>();
                switch (Key)
                {
                    case "createRollback":
                        var row = new Product { Code = "CACHE02-FOCUSED-ROLLBACK", Name = "Rolled back", Unit = "EA" };
                        Assert.True(await repository.InsertProductAsync(row, token) > 0);
                        Assert.Equal(8, Assert.IsType<byte[]>(row.RowVersion).Length);
                        break;
                    case "updateRollback":
                        var edit = new Product { Id = _existingId, Code = "CACHE02-B001", Name = "Rolled back edit", Unit = "EA",
                            RowVersion = _version, UpdatedAtUtc = DateTime.UtcNow };
                        Assert.IsType<Product>(await repository.UpdateProductAsync(edit, token));
                        break;
                    case "setActiveRollback":
                        Assert.True(await ((ICatalogVersionedActiveRepository)repository).SetProductActiveAsync(
                            _existingId, false, DateTime.UtcNow, null, _version, token));
                        break;
                    default: throw new InvalidOperationException("Unknown pinned operation.");
                }
                wrote = Stopwatch.GetTimestamp();
                uow.Rollback();
                rolledBack = Stopwatch.GetTimestamp();
            }
            finally { uow.Dispose(); }
            var finished = Stopwatch.GetTimestamp();
            return new WriterPhase(Stopwatch.GetElapsedTime(start, finished).TotalMilliseconds,
                Stopwatch.GetElapsedTime(start, began).TotalMilliseconds,
                Stopwatch.GetElapsedTime(began, wrote).TotalMilliseconds,
                Stopwatch.GetElapsedTime(wrote, rolledBack).TotalMilliseconds,
                Stopwatch.GetElapsedTime(rolledBack, finished).TotalMilliseconds);
        }

        public void Dispose()
        {
            _scope.Dispose();
            _provider.Dispose();
            using var pool = new SqlConnection(_connection);
            SqlConnection.ClearPool(pool);
        }
    }

    internal sealed record WriterPhase(double TotalMs, double OpenBeginMs, double WriteMs, double RollbackMs, double DisposeMs);

    // Top-level RPC/batch counters only: never sum nested statement events with
    // the enclosing RPC. Includes any driver/pool SQL work attributable to the
    // tagged operation, not only the Product statement. Capture is symmetric.
    internal sealed class ServerWorkTrace : IAsyncDisposable
    {
        private readonly SqlConnection _oracle;
        private readonly string _name, _stem;
        private bool _created, _started;
        private string Target => "/var/opt/mssql/log/" + _name;
        private ServerWorkTrace(SqlConnection oracle, string name, string stem)
        { _oracle = oracle; _name = name; _stem = stem; }

        internal static async Task<ServerWorkTrace> Start(SqlConnection db, string name, string stem, string[] apps, CancellationToken token, bool includeErrors = false, bool includeWaits = false)
        {
            var trace = new ServerWorkTrace(db, name, stem);
            var predicate = string.Join(" OR ", apps.Select(x => $"[sqlserver].[client_app_name]=N'{x}'"));
            var errors = includeErrors
                ? $",\nADD EVENT sqlserver.error_reported(ACTION(sqlserver.client_app_name,sqlserver.session_id,package0.event_sequence) WHERE ({predicate}))"
                : "";
            // SQL Server refuses error_reported in a NO_EVENT_LOSS session.
            // Only the mixed diagnostic needs that event. The evaluator still
            // rejects any observed loss, missing sequence, or missing fault proof.
            // Wait tracing is confined to a separate attribution experiment.
            // Its observations are not the pinned paired performance measurements.
            var waits = includeWaits
                ? $",\nADD EVENT sqlos.wait_info(ACTION(sqlserver.client_app_name,sqlserver.session_id,package0.event_sequence) WHERE ([opcode]=(1) AND ({predicate})))"
                : "";
            var retention = includeErrors || includeWaits ? "ALLOW_SINGLE_EVENT_LOSS" : "NO_EVENT_LOSS";
            var ddl = $@"CREATE EVENT SESSION [{name}] ON SERVER
ADD EVENT sqlserver.rpc_completed(ACTION(sqlserver.client_app_name,sqlserver.session_id,package0.event_sequence) WHERE ({predicate})),
ADD EVENT sqlserver.sql_batch_completed(ACTION(sqlserver.client_app_name,sqlserver.session_id,package0.event_sequence) WHERE ({predicate})){errors}{waits}
ADD TARGET package0.event_file(SET filename=N'{trace.Target}.xel',max_file_size=(32),max_rollover_files=(4))
WITH (MAX_MEMORY=4096 KB,EVENT_RETENTION_MODE={retention},MAX_DISPATCH_LATENCY=1 SECONDS,STARTUP_STATE=OFF);";
            await File.WriteAllTextAsync(Path.Combine(Evidence, stem + "-xe.sql"), ddl, token);
            try
            {
                await Fixture.Execute(db, ddl, token);
                trace._created = true;
                await Fixture.Execute(db, $"ALTER EVENT SESSION [{name}] ON SERVER STATE=START;", token);
                trace._started = true;
                return trace;
            }
            catch { await trace.DisposeAsync(); throw; }
        }

        public async ValueTask DisposeAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var token = deadline.Token;
            var xml = new XElement("xeRecords", new XAttribute("session", _name));
            try
            {
                if (_started)
                {
                    var drops = await Fixture.Scalar<string>(_oracle, $@"SELECT (SELECT dropped_event_count,dropped_buffer_count
FROM sys.dm_xe_sessions WHERE name=N'{_name}' FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);", token);
                    await File.WriteAllTextAsync(Path.Combine(Evidence, _stem + "-xe-health.json"), drops, CancellationToken.None);
                    await Fixture.Execute(_oracle, $"ALTER EVENT SESSION [{_name}] ON SERVER STATE=STOP;", token);
                    _started = false;
                    using var command = new SqlCommand("SELECT file_name,file_offset,event_data FROM sys.fn_xe_file_target_read_file(@path,NULL,NULL,NULL);", _oracle) { CommandTimeout = 60 };
                    command.Parameters.AddWithValue("@path", Target + "*.xel");
                    using var reader = await command.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                        xml.Add(new XElement("record", new XAttribute("fileName", reader.GetString(0)),
                            new XAttribute("fileOffset", reader.GetInt64(1)), XElement.Parse(reader.GetString(2))));
                }
            }
            finally
            {
                await File.WriteAllTextAsync(Path.Combine(Evidence, _stem + "-xe.xml"), xml.ToString(), CancellationToken.None);
                if (_created)
                    await Fixture.Execute(_oracle, $"DROP EVENT SESSION [{_name}] ON SERVER;", token);
            }
        }
    }
}
