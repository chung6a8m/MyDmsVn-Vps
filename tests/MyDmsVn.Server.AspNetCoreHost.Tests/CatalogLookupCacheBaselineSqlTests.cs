using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Catalog;
using MyDmsVn.Server.Application.Persistence;
using MyDmsVn.Server.Domain.Catalog;
using MyDmsVn.Server.Infrastructure;
using Xunit;
using Fixture = MyDmsVn.Server.AspNetCoreHost.Tests.CatalogLookupCacheGenerationSqlTests;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class CatalogLookupCacheBaselineSqlTests(ITestOutputHelper output)
{
    // Pre-registered A1 diagnostic: 3 identical trials, 10 warmups, 100
    // samples per lookup limit and writer. No latency PASS is inferred.
    [Fact]
    public async Task MeasureRawProductLookupAndRolledBackWriters()
    {
        const int warmup = 10, samples = 100, trials = 3;
        var token = TestContext.Current.CancellationToken;
        var schema = Environment.GetEnvironmentVariable("MYDMSVN_CACHE02_BASELINE_SCHEMA");
        Assert.True(schema is "19" or "20");
        var runtime = Fixture.Connection("MYDMSVN_CACHE02_RUNTIME_SQL", Fixture.Upgrade, "cache02_runtime", pooling: true);
        await using var oracle = new SqlConnection(Fixture.Connection("MYDMSVN_CACHE02_UPGRADE_SQL", Fixture.Upgrade, "sa"));
        await oracle.OpenAsync(token);
        Assert.Equal(250, await Fixture.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.Products WHERE Code LIKE N'CACHE02-B%';", token));
        Assert.Equal(int.Parse(schema!), await Fixture.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.SchemaVersions;", token));
        var generation = schema == "20"
            ? await Fixture.Scalar<long>(oracle, "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';", token)
            : 0L;
        var existingId = await Fixture.Scalar<int>(oracle, "SELECT ProductId FROM dbo.Products WHERE Code=N'CACHE02-B001';", token);
        var existingVersion = await Fixture.Scalar<byte[]>(oracle, "SELECT RowVersion FROM dbo.Products WHERE ProductId=" + existingId + ";", token);
        var services = new ServiceCollection();
        services.AddSqlPersistence(runtime, catalogRowVersion: true);
        try
        {
            using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var query = scope.ServiceProvider.GetRequiredService<IProductQueryService>();
            var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
            async Task Read(int limit)
            {
                var rows = await query.LookupAsync(new CatalogLookupRequest(null, limit), token);
                Assert.Equal(limit, rows.Count);
                Assert.All(rows, row => Assert.True(row.IsActive));
            }
            async Task Write()
            {
                using var uow = factory.Create();
                uow.BeginTransaction();
                var row = new Product { Code = "CACHE02-BASELINE-ROLLBACK", Name = "Rolled back", Unit = "EA" };
                Assert.True(await uow.Repository<ICatalogWriteRepository>().InsertProductAsync(row, token) > 0);
                Assert.Equal(8, Assert.IsType<byte[]>(row.RowVersion).Length);
                uow.Rollback();
            }
            async Task Change(bool setActive)
            {
                using var uow = factory.Create();
                uow.BeginTransaction();
                var repository = uow.Repository<ICatalogWriteRepository>();
                if (setActive)
                    Assert.True(await ((ICatalogVersionedActiveRepository)repository).SetProductActiveAsync(existingId,
                        false, DateTime.UtcNow, null, existingVersion, token));
                else
                {
                    var row = new Product { Id = existingId, Code = "CACHE02-B001", Name = "Rolled back edit", Unit = "EA",
                        RowVersion = existingVersion, UpdatedAtUtc = DateTime.UtcNow };
                    Assert.IsType<Product>(await repository.UpdateProductAsync(row, token));
                }
                uow.Rollback();
            }
            for (var trial = 1; trial <= trials; trial++)
            {
                for (var i = 0; i < warmup; i++) { await Read(25); await Read(200); await Write(); await Change(false); await Change(true); }
                var r25 = new double[samples];
                var r200 = new double[samples];
                var writes = new double[samples];
                var updates = new double[samples];
                var active = new double[samples];
                for (var i = 0; i < samples; i++)
                {
                    var start = Stopwatch.GetTimestamp();
                    await Read(25);
                    r25[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    start = Stopwatch.GetTimestamp();
                    await Read(200);
                    r200[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    start = Stopwatch.GetTimestamp();
                    await Write();
                    writes[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    start = Stopwatch.GetTimestamp();
                    await Change(false);
                    updates[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    start = Stopwatch.GetTimestamp();
                    await Change(true);
                    active[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }
                object Metrics(double[] values)
                {
                    var sorted = values.OrderBy(x => x).ToArray();
                    double P(double p) => sorted[(int)Math.Ceiling(sorted.Length * p) - 1];
                    return new { p50 = P(.50), p95 = P(.95), p99 = P(.99), samples = values };
                }
                output.WriteLine("CACHE02_BASELINE_JSON: " + JsonSerializer.Serialize(new
                {
                    schema, trial, warmup, count = samples, cache = "disabled", pooling = true,
                    limit25 = Metrics(r25), limit200 = Metrics(r200), createRollback = Metrics(writes), updateRollback = Metrics(updates), setActiveRollback = Metrics(active)
                }));
            }
            Assert.Equal(0, await Fixture.Scalar<int>(oracle, "SELECT COUNT(*) FROM dbo.Products WHERE Code=N'CACHE02-BASELINE-ROLLBACK';", token));
            Assert.Equal(existingVersion, await Fixture.Scalar<byte[]>(oracle, "SELECT RowVersion FROM dbo.Products WHERE ProductId=" + existingId + ";", token));
            Assert.True(await Fixture.Scalar<bool>(oracle, "SELECT IsActive FROM dbo.Products WHERE ProductId=" + existingId + ";", token));
            Assert.Equal("Product 1", await Fixture.Scalar<string>(oracle, "SELECT Name FROM dbo.Products WHERE ProductId=" + existingId + ";", token));
            if (schema == "20")
                Assert.Equal(generation, await Fixture.Scalar<long>(oracle, "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';", token));
        }
        finally { using var pool = new SqlConnection(runtime); SqlConnection.ClearPool(pool); }
    }
}
