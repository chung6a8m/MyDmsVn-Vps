using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Catalog;
using MyDmsVn.Server.Application.Persistence;
using MyDmsVn.Server.Domain.Catalog;
using MyDmsVn.Server.Infrastructure;
using MyDmsVn.Server.Infrastructure.Operations;
using Xunit;
using Admission = MyDmsVn.Server.AspNetCoreHost.Tests.CatalogLookupCacheGenerationSqlTests;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class CatalogLookupCacheB2SqlTests
{
    private const string Fresh = "MyDmsVnVps07bCiCache02B2Fresh";
    private const string Upgrade = "MyDmsVnVps07bCiCache02B2Upgrade";
    private const string Baseline = "MyDmsVnVps07bCiCache02B2Baseline";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Admin(string db) => Admission.Connection(
        db == Fresh ? "MYDMSVN_CACHE02B2_FRESH_SQL" : db == Upgrade ? "MYDMSVN_CACHE02B2_UPGRADE_SQL" : "MYDMSVN_CACHE02B2_BASELINE_SQL", db, "sa");
    private static string Runtime(string db) => Admission.Connection(db == Upgrade ? "MYDMSVN_CACHE02B2_RUNTIME_SQL" : "MYDMSVN_CACHE02B2_BASELINE_RUNTIME_SQL",
        db, "cache02b2_runtime", pooling: true);
    private static Task<long> Generation(SqlConnection db, string family, SqlTransaction? tx = null) =>
        Admission.Scalar<long>(db, family == "products" ?
            "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';" :
            "SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='warehouses';", Token, tx);
    private static Task<int> Exec(SqlConnection db, string sql, SqlTransaction? tx = null) => Admission.Execute(db, sql, Token, tx);
    private static string Evidence => Path.Combine(Environment.GetEnvironmentVariable("GITHUB_WORKSPACE")
        ?? throw new InvalidOperationException("CI workspace required"), "cache02b2");
    private static void Save(string file, object value)
    {
        Directory.CreateDirectory(Evidence);
        File.WriteAllText(Path.Combine(Evidence, file), JsonSerializer.Serialize(value,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
    }

    [Fact]
    public async Task ExactCandidateAndJournalProofRejectsDrift()
    {
        string? fingerprint = null;
        foreach (var name in new[] { Fresh, Upgrade })
        {
            await using var db = new SqlConnection(Admin(name));
            await db.OpenAsync(Token);
            var actual = await SqlSchemaDefinitionFingerprint.ReadCatalogLookupWarehouseCandidateAsync(db, Token);
            Assert.NotNull(actual);
            fingerprint ??= actual;
            Assert.Equal(fingerprint, actual);
            Assert.Equal(21, await Admission.Scalar<int>(db, "SELECT COUNT(*) FROM dbo.SchemaVersions;", Token));
            Assert.Equal(21, await Admission.Scalar<int>(db, "SELECT COUNT(*) FROM dbo.FluentMigratorVersionInfo;", Token));
            Assert.Equal(SchemaCompatibilityStatus.TooNew,
                (await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(db, Token, requireCatalogLookupGeneration: true)).Status);
            async Task Refuse(string change, string restore)
            {
                await Exec(db, change);
                try { Assert.Null(await SqlSchemaDefinitionFingerprint.ReadCatalogLookupWarehouseCandidateAsync(db, Token)); }
                finally { await Admission.Execute(db, restore, CancellationToken.None); }
                Assert.Equal(actual, await SqlSchemaDefinitionFingerprint.ReadCatalogLookupWarehouseCandidateAsync(db, Token));
            }
            await Refuse("DISABLE TRIGGER dbo.TR_Warehouses_CatalogLookupGeneration ON dbo.Warehouses;",
                "ENABLE TRIGGER dbo.TR_Warehouses_CatalogLookupGeneration ON dbo.Warehouses;");
            await Refuse("DISABLE TRIGGER dbo.TR_Products_CatalogLookupGeneration ON dbo.Products;",
                "ENABLE TRIGGER dbo.TR_Products_CatalogLookupGeneration ON dbo.Products;");
            await Refuse("CREATE TABLE dbo.Cache02B2Unexpected(Id int NOT NULL);", "DROP TABLE dbo.Cache02B2Unexpected;");
            var generation = await Generation(db, "warehouses");
            await Refuse("DELETE dbo.CatalogLookupGeneration WHERE Family='warehouses';",
                "INSERT dbo.CatalogLookupGeneration(Family,Generation) VALUES('warehouses'," + generation.ToString(CultureInfo.InvariantCulture) + ");");
            await Refuse("INSERT dbo.CatalogLookupGeneration(Family,Generation) VALUES('employees',0);",
                "DELETE dbo.CatalogLookupGeneration WHERE Family='employees';");
        }
        Save("fingerprint.json", new { schema = 21, fingerprint, productionAdmission = "REFUSED", sourceSchema = 20 });
    }

    [Fact]
    public async Task WarehouseAndProductDmlAreIndependentAndAtomic()
    {
        await using var db = new SqlConnection(Admin(Fresh));
        await db.OpenAsync(Token);
        var p = await Generation(db, "products");
        var w = await Generation(db, "warehouses");
        Assert.Equal(2, await Exec(db, "INSERT dbo.Warehouses(Code,Name) VALUES(N'B2-GEN-A',N'first'),(N'B2-GEN-B',N'second');"));
        Assert.Equal(w+1, await Generation(db,"warehouses"));
        Assert.Equal(p, await Generation(db,"products"));
        Assert.Equal(2, await Exec(db,"UPDATE dbo.Warehouses SET Name=Name WHERE Code IN(N'B2-GEN-A',N'B2-GEN-B');"));
        Assert.Equal(0, await Exec(db,"UPDATE dbo.Warehouses SET Name=Name WHERE 1=0;"));
        Assert.Equal(w+2, await Generation(db,"warehouses"));
        using (var tx = db.BeginTransaction())
        {
            Assert.Equal(1,await Exec(db,"INSERT dbo.Products(Code,Name,Unit) VALUES(N'B2-GEN-P',N'Product',N'EA');",tx));
            Assert.Equal(2,await Exec(db,"UPDATE dbo.Warehouses SET IsActive=0 WHERE Code IN(N'B2-GEN-A',N'B2-GEN-B');",tx));
            Assert.Equal(p+1,await Generation(db,"products",tx));
            Assert.Equal(w+3,await Generation(db,"warehouses",tx));
            tx.Rollback();
        }
        Assert.Equal(p,await Generation(db,"products"));
        Assert.Equal(w+2,await Generation(db,"warehouses"));
        Assert.Equal(2,await Admission.Scalar<int>(db,"SELECT COUNT(*) FROM dbo.Warehouses WHERE IsActive=1 AND Code IN(N'B2-GEN-A',N'B2-GEN-B');",Token));
        using (var tx = db.BeginTransaction())
        {
            Assert.Equal(2,await Exec(db,"DELETE dbo.Warehouses WHERE Code IN(N'B2-GEN-A',N'B2-GEN-B');",tx));
            Assert.Equal(1,await Exec(db,"INSERT dbo.Products(Code,Name,Unit) VALUES(N'B2-GEN-P',N'Product',N'EA');",tx));
            tx.Commit();
        }
        Assert.Equal(w+3,await Generation(db,"warehouses"));
        Assert.Equal(p+1,await Generation(db,"products"));
        Assert.Equal(0,await Exec(db,"DELETE dbo.Warehouses WHERE Code=N'B2-GEN-A';"));
        Assert.Equal(w+3,await Generation(db,"warehouses"));
    }

    [Theory]
    [InlineData("DELETE dbo.CatalogLookupGeneration WHERE Family='warehouses';")]
    [InlineData("UPDATE dbo.CatalogLookupGeneration SET Generation=9223372036854775807 WHERE Family='warehouses';")]
    public async Task MissingOrExhaustedWarehouseMarkerFailsTransaction(string fault)
    {
        await using var db = new SqlConnection(Admin(Fresh));
        await db.OpenAsync(Token);
        var before = await Generation(db,"warehouses");
        using(var tx=db.BeginTransaction())
        {
            await Exec(db,fault,tx);
            try
            {
                var error=await Assert.ThrowsAsync<SqlException>(()=>Exec(db,"INSERT dbo.Warehouses(Code,Name) VALUES(N'B2-FAIL',N'never committed');",tx));
                Assert.Contains(error.Errors.Cast<SqlError>(),e=>e.Number==51821);
            }
            finally { if(tx.Connection!=null)tx.Rollback(); }
        }
        Assert.Equal(before,await Generation(db,"warehouses"));
        Assert.Equal(0,await Admission.Scalar<int>(db,"SELECT COUNT(*) FROM dbo.Warehouses WHERE Code=N'B2-FAIL';",Token));
    }

    [Fact]
    public async Task RestrictedNativeWarehouseWritersPreserveIdentityRowversionAndAffectedRows()
    {
        var runtime=Runtime(Upgrade);
        await using var oracle=new SqlConnection(Admin(Upgrade));
        await oracle.OpenAsync(Token);
        var validator=new SqlWebRuntimePrincipalValidator(requireResolution:true,requireDesktopApi:true,requireCatalogLookupGeneration:true);
        await validator.ValidateAsync(runtime,Token);
        await using(var db=new SqlConnection(runtime))
        {
            await db.OpenAsync(Token);
            Assert.Equal(1,await Admission.Scalar<int>(db,"SELECT HAS_PERMS_BY_NAME(N'dbo.CatalogLookupGeneration',N'OBJECT',N'SELECT');",Token));
            foreach(var permission in new[]{"INSERT","UPDATE","DELETE","ALTER","CONTROL"})
                Assert.Equal(0,await Admission.Scalar<int>(db,"SELECT ISNULL(HAS_PERMS_BY_NAME(N'dbo.CatalogLookupGeneration',N'OBJECT',N'"+permission+"'),0);",Token));
            await Assert.ThrowsAsync<SqlException>(()=>Exec(db,"UPDATE dbo.CatalogLookupGeneration SET Generation=0;"));
            int id;
            using(var command=new SqlCommand(MyDmsVn.Vps04a.SqlBootstrap.CatalogBootstrapWarehouseSql.InsertReturningId,db))
            {
                command.Parameters.AddWithValue("@code","B2-BOOTSTRAP");
                command.Parameters.AddWithValue("@name","Bootstrap Warehouse");
                using var reader=await command.ExecuteReaderAsync(Token);
                Assert.True(await reader.ReadAsync(Token));
                Assert.Equal(1,reader.FieldCount);
                id=reader.GetInt32(0);
                Assert.False(await reader.ReadAsync(Token));
                Assert.False(await reader.NextResultAsync(Token));
            }
            Assert.Equal(id,await Admission.Scalar<int>(oracle,"SELECT WarehouseId FROM dbo.Warehouses WHERE Code=N'B2-BOOTSTRAP';",Token));
        }
        await using var trace=await CatalogLookupProductWriterTrace.StartAsync(oracle,Token,"Warehouses","cache02b2/writer-xe");
        var tagged=new SqlConnectionStringBuilder(runtime){ApplicationName=trace.ApplicationName}.ConnectionString;
        var before=await Generation(oracle,"warehouses");
        var products=await Generation(oracle,"products");
        var services=new ServiceCollection();
        services.AddSqlPersistence(tagged,catalogRowVersion:true);
        using var provider=services.BuildServiceProvider();
        using var scope=provider.CreateScope();
        var factory=scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        var query=scope.ServiceProvider.GetRequiredService<IWarehouseQueryService>();
        var warehouse=new Warehouse{Code="B2-NATIVE",Name="Original"};
        int warehouseId;
        using(var uow=factory.Create())
        {
            uow.BeginTransaction();
            var repository=uow.Repository<ICatalogWriteRepository>();
            warehouseId=await repository.InsertWarehouseAsync(warehouse,Token);
            Assert.True(warehouseId>0);
            warehouse.Id=warehouseId;
            var original=Assert.IsType<byte[]>(warehouse.RowVersion);
            Assert.Equal(8,original.Length);
            warehouse.Name="Updated";
            warehouse.UpdatedAtUtc=DateTime.UtcNow;
            var updated=Assert.IsType<Warehouse>(await repository.UpdateWarehouseAsync(warehouse,Token));
            var version=Assert.IsType<byte[]>(updated.RowVersion);
            Assert.NotEqual(Convert.ToHexString(original),Convert.ToHexString(version));
            Assert.True(await ((ICatalogVersionedActiveRepository)repository).SetWarehouseActiveAsync(warehouseId,false,DateTime.UtcNow,null,version,Token));
            uow.Commit();
        }
        Assert.Equal(before+3,await Generation(oracle,"warehouses"));
        Assert.Equal(products,await Generation(oracle,"products"));
        var persisted=Assert.IsType<WarehouseDto>(await query.GetByIdAsync(warehouseId,Token));
        Assert.Equal("Updated",persisted.Name);
        Assert.False(persisted.IsActive);
        Assert.NotNull(persisted.RowVersion);
        Assert.Empty(await query.LookupAsync(new CatalogLookupRequest("B2-NATIVE",25),Token));
        await trace.AssertWriterCommandsAsync(Token);
    }

    [Fact]
    public async Task RuntimeGrantDriftRefused()
    {
        await using var db=new SqlConnection(Admin(Upgrade));
        await db.OpenAsync(Token);
        var runtime=Runtime(Upgrade);
        var validator=new SqlWebRuntimePrincipalValidator(requireResolution:true,requireDesktopApi:true,requireCatalogLookupGeneration:true);
        async Task Refuse(string change,string restore,string code)
        {
            await Exec(db,change);
            try
            {
                var error=await Assert.ThrowsAsync<DesktopStartupException>(()=>validator.ValidateAsync(runtime,Token));
                Assert.Equal(code,error.Code);
            }
            finally { await Admission.Execute(db,restore,CancellationToken.None); }
            await validator.ValidateAsync(runtime,Token);
        }
        await Refuse("REVOKE SELECT ON OBJECT::dbo.CatalogLookupGeneration FROM MyDmsVnWebRuntimeRole;",
            "GRANT SELECT ON OBJECT::dbo.CatalogLookupGeneration TO MyDmsVnWebRuntimeRole;","Security.WebRuntimePrincipalUnderprivileged");
        await Refuse("GRANT UPDATE ON OBJECT::dbo.CatalogLookupGeneration TO cache02b2_runtime;",
            "REVOKE UPDATE ON OBJECT::dbo.CatalogLookupGeneration FROM cache02b2_runtime;","Security.WebRuntimePrincipalOverprivileged");
        await Refuse("GRANT ALTER ON OBJECT::dbo.Warehouses TO cache02b2_runtime;",
            "REVOKE ALTER ON OBJECT::dbo.Warehouses FROM cache02b2_runtime;","Security.WebRuntimePrincipalOverprivileged");
    }

    [Fact]
    public async Task IndependentWarehouseWriterDoesNotBlockProductWriter()
    {
        await using var oracle=new SqlConnection(Admin(Upgrade));
        await using var a=new SqlConnection(Runtime(Upgrade));
        await using var b=new SqlConnection(Runtime(Upgrade));
        await oracle.OpenAsync(Token);
        await a.OpenAsync(Token);
        await b.OpenAsync(Token);
        var p=await Generation(oracle,"products");
        var w=await Generation(oracle,"warehouses");
        using(var tx=a.BeginTransaction())
        {
            Assert.Equal(1,await Exec(a,"UPDATE dbo.Warehouses SET Name=Name WHERE Code=N'B2-W001';",tx));
            // Must complete while the other family holds its own marker lock.
            Assert.Equal(1,await Exec(b,"UPDATE dbo.Products SET Name=Name WHERE Code=N'B2-P001';"));
            tx.Rollback();
        }
        Assert.Equal(w,await Generation(oracle,"warehouses"));
        Assert.Equal(p+1,await Generation(oracle,"products"));
    }

    [Fact]
    public async Task PairedWarehouseWriterPerformanceWithCommittedUpdates()
    {
        const int warmup=50, count=400;
        await using var baseline=new SqlConnection(Admin(Baseline));
        await using var candidate=new SqlConnection(Admin(Upgrade));
        await baseline.OpenAsync(Token);
        await candidate.OpenAsync(Token);
        var rounds=new List<object>();
        for(var round=1;round<=3;round++)
        {
            foreach(var schema in round%2==1?new[]{20,21}:new[]{21,20})
            {
                var oracle=schema==20?baseline:candidate;
                await using var db=new SqlConnection(Runtime(schema==20?Baseline:Upgrade));
                await db.OpenAsync(Token);
                var p=await Generation(oracle,"products");
                var w=schema==21?await Generation(oracle,"warehouses"):-1;
                var samples=new List<double>(count);
                try
                {
                    for(var i=-warmup;i<count;i++)
                    {
                        var begin=Stopwatch.GetTimestamp();
                        using var tx=db.BeginTransaction();
                        using var cmd=new SqlCommand("UPDATE dbo.Warehouses SET Name=@name WHERE Code=N'B2-W040';",db,tx);
                        cmd.Parameters.Add("@name",System.Data.SqlDbType.NVarChar,256).Value="B2 Writer "+i.ToString(CultureInfo.InvariantCulture);
                        Assert.Equal(1,await cmd.ExecuteNonQueryAsync(Token));
                        await tx.CommitAsync(Token);
                        if(i>=0)samples.Add(Stopwatch.GetElapsedTime(begin).TotalMilliseconds);
                    }
                }
                finally
                {
                    var after=schema==21?await Generation(oracle,"warehouses"):-1;
                    var productAfter=await Generation(oracle,"products");
                    Save($"writer-r{round}-schema{schema}.json",new {round,schema,warmup,count,samples,generationBefore=w,generationAfter=after,productBefore=p,productAfter});
                    await Exec(oracle,"UPDATE dbo.Warehouses SET Name=N'Warehouse 40' WHERE Code=N'B2-W040';");
                    Assert.Equal(p,productAfter);
                    Assert.Equal(schema==21?w+warmup+count:-1,after);
                }
                Assert.Equal(count,samples.Count);
            }
        }
    }
}
