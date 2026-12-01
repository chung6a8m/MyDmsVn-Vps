using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.Infrastructure.Identity;
using MyDmsVn.Server.Infrastructure.Operations;
using MyDmsVn.Server.Infrastructure.Persistence;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class PermissionCacheBaselineSqlTests(ITestOutputHelper output)
{
    private const int Warmup = 10;
    private const int Samples = 100;
    private static string Connection(string variable)
    {
        var source = Environment.GetEnvironmentVariable(variable);
        Assert.False(string.IsNullOrEmpty(source), "Disposable SQL baseline is required.");
        var builder = new SqlConnectionStringBuilder(source) { Pooling = false };
        Assert.Equal("localhost,1433", builder.DataSource, ignoreCase: true);
        Assert.Equal("MyDmsVnVps07bCiPermissionUpgrade", builder.InitialCatalog);
        Assert.False(builder.TrustServerCertificate);
        Assert.Equal("True", builder.Encrypt.ToString());
        Assert.Equal("true", Environment.GetEnvironmentVariable("CI"));
        Assert.Equal("approved-container-only", Environment.GetEnvironmentVariable("VPS07B_CI_EPHEMERAL_SQL"));
        return builder.ConnectionString;
    }

    // This same test and fixture are invoked immediately before and after
    // migration, without enabling a permission cache. No arbitrary latency
    // threshold or claim of a production speedup.
    [Fact]
    public async Task MeasureRawPermissionSnapshotAndRolledBackSecurityWrite()
    {
        var token = TestContext.Current.CancellationToken;
        var schema = Environment.GetEnvironmentVariable("MYDMSVN_CACHE01_BASELINE_SCHEMA");
        Assert.True(schema is "18" or "19");
        var modern = schema == "19";
        await using var db = new SqlConnection(Connection("MYDMSVN_CACHE01_UPGRADE_SQL"));
        await db.OpenAsync(token);
        Assert.True((await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(db, token,
            requireCatalogConflict: true, requirePermissionGeneration: modern)).IsCompatible);
        async Task<T> Scalar<T>(string sql)
        {
            using var command = new SqlCommand(sql, db) { CommandTimeout = 15 };
            return Assert.IsType<T>(await command.ExecuteScalarAsync(token));
        }

        var engine = await Scalar<string>("SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion'));");
        var compatibility = await Scalar<int>("SELECT CONVERT(int,compatibility_level) FROM sys.databases WHERE database_id=DB_ID();");
        var actor = await Scalar<int>("SELECT UserId FROM dbo.Users WHERE NormalizedUsername=N'CACHE01-PRESERVED';");
        var role = await Scalar<int>("SELECT RoleId FROM dbo.Roles WHERE NormalizedRoleName=N'CACHE01-BASELINE';");
        var before = modern ? await Scalar<long>("SELECT Generation FROM dbo.SecurityAuthorizationGeneration WHERE Id=1;") : 0L;
        var runtimeString = Connection("MYDMSVN_CACHE01_RUNTIME_SQL");
        var snapshotString = new SqlConnectionStringBuilder(runtimeString)
        {
            Pooling = true,
            ApplicationName = "CACHE01A baseline raw snapshot"
        }.ConnectionString;
        var store = new SqlIdentityStore(new SqlConnectionFactory(snapshotString));
        await using var runtime = new SqlConnection(runtimeString);
        await runtime.OpenAsync(token);

        async Task<(long Cpu, long LogicalReads)> Counters()
        {
            using var command = new SqlCommand("SELECT CONVERT(bigint,cpu_time),logical_reads FROM sys.dm_exec_sessions WHERE session_id=@@SPID;", runtime);
            using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            return (reader.GetInt64(0), reader.GetInt64(1));
        }

        async Task Read()
        {
            var snapshot = await store.GetSnapshotAsync(actor, PermissionKeys.SecurityRolesManage, token);
            Assert.True(snapshot.IsAccountActive);
            Assert.Equal(true, snapshot.DirectDecision);
        }

        async Task Write()
        {
            using var tx = runtime.BeginTransaction();
            using var cmd = new SqlCommand("dbo.ApplySecurityAdministration", runtime, tx)
            {
                CommandType = System.Data.CommandType.StoredProcedure,
                CommandTimeout = 15
            };
            cmd.Parameters.AddWithValue("@Target", "Role");
            cmd.Parameters.AddWithValue("@Operation", "SetActive");
            cmd.Parameters.AddWithValue("@ActorUserId", actor);
            cmd.Parameters.AddWithValue("@TargetId", role);
            cmd.Parameters.AddWithValue("@ExpectedRevision", 0L);
            cmd.Parameters.AddWithValue("@IsActive", false);
            cmd.Parameters.AddWithValue("@CorrelationId", Guid.NewGuid());
            using (var reader = await cmd.ExecuteReaderAsync(token))
            {
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(1L, reader.GetInt64(0));
                Assert.True(reader.GetBoolean(1));
                Assert.False(await reader.ReadAsync(token));
                Assert.False(await reader.NextResultAsync(token));
            }
            tx.Rollback();
        }

        try
        {
            for (var i = 0; i < Warmup; i++) { await Read(); await Write(); }
            var reads = new double[Samples];
            var writes = new double[Samples];
            var initialCounters = await Counters();
            for (var i = 0; i < Samples; i++)
            {
                var start = Stopwatch.GetTimestamp();
                await Read();
                reads[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                start = Stopwatch.GetTimestamp();
                await Write();
                writes[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            var finalCounters = await Counters();
            Assert.Equal(0L, await Scalar<long>("SELECT AssignmentRevision FROM dbo.Roles WHERE NormalizedRoleName=N'CACHE01-BASELINE';"));
            Assert.True(await Scalar<bool>("SELECT IsActive FROM dbo.Roles WHERE NormalizedRoleName=N'CACHE01-BASELINE';"));
            if (modern)
                Assert.Equal(before, await Scalar<long>("SELECT Generation FROM dbo.SecurityAuthorizationGeneration WHERE Id=1;"));
            object Metrics(double[] samples)
            {
                var sorted = samples.OrderBy(x => x).ToArray();
                double P(double p) => sorted[(int)Math.Ceiling(p * sorted.Length) - 1];
                return new { p50 = P(.50), p95 = P(.95), p99 = P(.99), samples };
            }
            output.WriteLine("CACHE01_BASELINE_JSON: " + JsonSerializer.Serialize(new
            {
                schema, engine, compatibility, actor, role, warmup = Warmup, count = Samples,
                cache = "disabled",
                snapshot = Metrics(reads), securityWriteRollback = Metrics(writes),
                writerSessionCpuMs = finalCounters.Cpu - initialCounters.Cpu,
                writerSessionLogicalReads = finalCounters.LogicalReads - initialCounters.LogicalReads
            }));
        }
        finally
        {
            // The next guarded migration requires all writer sessions drained.
            using var poolKey = new SqlConnection(snapshotString);
            SqlConnection.ClearPool(poolKey);
        }
    }
}
