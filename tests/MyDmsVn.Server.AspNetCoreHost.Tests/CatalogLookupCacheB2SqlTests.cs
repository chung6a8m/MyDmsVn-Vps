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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application.Catalog;
using MyDmsVn.Server.Application.Persistence;
using MyDmsVn.Server.Domain.Catalog;
using MyDmsVn.Server.Infrastructure;
using MyDmsVn.Server.HttpHost;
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
    private const string Perf21 = "MyDmsVnVps07bCiCache02B2Perf21";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Admin(string db) => Admission.Connection(
        db == Fresh ? "MYDMSVN_CACHE02B2_FRESH_SQL" : db == Upgrade ? "MYDMSVN_CACHE02B2_UPGRADE_SQL" :
        db == Perf21 ? "MYDMSVN_CACHE02B2_PERF21_SQL" : "MYDMSVN_CACHE02B2_BASELINE_SQL", db, "sa");
    private static string Runtime(string db) => Admission.Connection(db == Upgrade ? "MYDMSVN_CACHE02B2_RUNTIME_SQL" :
        db == Perf21 ? "MYDMSVN_CACHE02B2_PERF21_RUNTIME_SQL" : "MYDMSVN_CACHE02B2_BASELINE_RUNTIME_SQL",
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
            var actual = await SqlSchemaDefinitionFingerprint.ReadCatalogLookupWarehouseGenerationSchemaAsync(db, Token);
            Assert.NotNull(actual);
            fingerprint ??= actual;
            Assert.Equal(SqlSchemaDefinitionFingerprint.Schema21, actual);
            Assert.Equal(fingerprint, actual);
            Assert.True((await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(db, Token,
                requireWarehouseGeneration: true)).IsCompatible);
            Assert.Equal(21, await Admission.Scalar<int>(db, "SELECT COUNT(*) FROM dbo.SchemaVersions;", Token));
            Assert.Equal(21, await Admission.Scalar<int>(db, "SELECT COUNT(*) FROM dbo.FluentMigratorVersionInfo;", Token));
            Assert.Equal(SchemaCompatibilityStatus.TooNew,
                (await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(db, Token, requireCatalogLookupGeneration: true)).Status);
            async Task Refuse(string change, string restore)
            {
                await Exec(db, change);
                try
                {
                    Assert.Null(await SqlSchemaDefinitionFingerprint.ReadCatalogLookupWarehouseGenerationSchemaAsync(db, Token));
                    Assert.Equal(SchemaCompatibilityStatus.Partial,
                        (await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(db, Token, requireWarehouseGeneration: true)).Status);
                }
                finally { await Admission.Execute(db, restore, CancellationToken.None); }
                Assert.Equal(actual, await SqlSchemaDefinitionFingerprint.ReadCatalogLookupWarehouseGenerationSchemaAsync(db, Token));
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
            const string full = "MyDmsVn.Server.DbMigrator.Scripts.021_CatalogLookupWarehouseGeneration.sql";
            await Exec(db, "UPDATE dbo.SchemaVersions SET ScriptName=N'021_CatalogLookupWarehouseGeneration.sql' WHERE ScriptName=N'"+full+"';");
            try
            {
                Assert.Equal(SchemaCompatibilityStatus.UnknownHistory,
                    (await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(db,Token,requireWarehouseGeneration:true)).Status);
            }
            finally
            {
                await Admission.Execute(db,"UPDATE dbo.SchemaVersions SET ScriptName=N'"+full+"' WHERE ScriptName=N'021_CatalogLookupWarehouseGeneration.sql';",CancellationToken.None);
            }
            Assert.True((await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(db,Token,requireWarehouseGeneration:true)).IsCompatible);
        }
        var runtime = Runtime(Upgrade);
        Assert.True((await new SqlWeb5SchemaCompatibilityChecker(runtime, requireWarehouseGeneration:true).CheckAsync(Token)).IsCompatible);
        Assert.Equal(SchemaCompatibilityStatus.TooNew,
            (await new SqlWeb5SchemaCompatibilityChecker(runtime, requireCatalogLookupGeneration:true).CheckAsync(Token)).Status);
        Assert.Equal(SchemaCompatibilityStatus.TooOld,
            (await new SqlWeb5SchemaCompatibilityChecker(Runtime(Baseline), requireWarehouseGeneration:true).CheckAsync(Token)).Status);
        Assert.True((await new SqlWeb5SchemaCompatibilityChecker(Runtime(Baseline), requireCatalogLookupGeneration:true).CheckAsync(Token)).IsCompatible);
        await new SqlWebRuntimePrincipalValidator(requireResolution:true,requireDesktopApi:true,requireCatalogLookupGeneration:true)
            .ValidateAsync(runtime,Token);
        // The real composition maps the explicit selector to the exact
        // schema gate. Check both SQL identities and both cache states; no
        // customer data, superuser bootstrap or pre-listen bypass is implied.
        foreach (var (database, mode, expected) in new[]
        {
            (Upgrade, "schema21", SchemaCompatibilityStatus.Compatible),
            (Upgrade, "enabled", SchemaCompatibilityStatus.TooNew),
            (Baseline, "schema21", SchemaCompatibilityStatus.TooOld),
            (Baseline, "enabled", SchemaCompatibilityStatus.Compatible)
        })
        {
            foreach(var enabled in new[]{false,true})
            {
                var settings=VpsCatalogLookupCacheTests.Settings(coordinated:true);
                settings["MYDMSVN_WEB_SQL_CONNECTION_STRING"]=Runtime(database);
                settings["MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA"]=mode;
                settings["MYDMSVN_CATALOG_LOOKUP_CACHE"]=enabled?"enabled":"disabled";
                settings["MYDMSVN_PERMISSION_CACHE"]=enabled?"enabled":"disabled";
                var services=new ServiceCollection();
                services.AddVps10HostServices(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
                using var provider=services.BuildServiceProvider();
                var proof=await provider.GetRequiredService<ISchemaCompatibilityChecker>().CheckAsync(Token);
                Assert.Equal(expected,proof.Status);
                if(proof.IsCompatible)
                    await provider.GetRequiredService<IRuntimeSqlPrincipalValidator>().ValidateAsync(Runtime(database),Token);
            }
        }
        Save("fingerprint.json", new { schema = 21, fingerprint, exactAdmission = "COMPATIBLE", wrongMode = "REFUSED", sourceSchema = 20,
            compositionCases=8 });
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
    public async Task ActualWarehouseJournalConflictReplayAndRollbackPreserveBothMarkers() =>
        await MasterWriteCatalogRuntimeSqlTests.RunCatalogMutationMatrix(
            "warehouses", "Warehouses", "WarehouseId", "Warehouses", productGeneration: false, warehouseCandidate: true);

    [Fact]
    public async Task WarehouseMarkerContentionRollbackAndReverseFamilyIsolation()
    {
        await using var oracle = new SqlConnection(Admin(Upgrade));
        await using var first = new SqlConnection(Runtime(Upgrade));
        await using var second = new SqlConnection(Runtime(Upgrade));
        await oracle.OpenAsync(Token);
        await first.OpenAsync(Token);
        await second.OpenAsync(Token);
        var firstSpid = await Admission.Scalar<int>(first, "SELECT CONVERT(int,@@SPID);", Token);
        var secondSpid = await Admission.Scalar<int>(second, "SELECT CONVERT(int,@@SPID);", Token);
        var p = await Generation(oracle, "products");
        var w = await Generation(oracle, "warehouses");
        using (var reverse = first.BeginTransaction())
        {
            Assert.Equal(1, await Exec(first, "UPDATE dbo.Products SET Name=Name WHERE Code=N'B2-P001';", reverse));
            Assert.Equal(1, await Exec(second, "UPDATE dbo.Warehouses SET Name=Name WHERE Code=N'B2-W001';"));
            reverse.Rollback();
        }
        Assert.Equal(p, await Generation(oracle, "products"));
        Assert.Equal(w+1, await Generation(oracle, "warehouses"));
        w++;
        using var tx = first.BeginTransaction();
        Assert.Equal(1, await Exec(first, "UPDATE dbo.Warehouses SET Name=N'Uncommitted' WHERE Code=N'B2-W001';", tx));
        var start = Stopwatch.GetTimestamp();
        var pending = Exec(second, "UPDATE dbo.Warehouses SET Name=Name WHERE Code=N'B2-W002';");
        string? wait = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            while (!pending.IsCompleted)
            {
                using var cmd = new SqlCommand("SELECT wait_type FROM sys.dm_exec_requests WHERE session_id=@waiter AND blocking_session_id=@owner;", oracle);
                cmd.Parameters.AddWithValue("@waiter", secondSpid);
                cmd.Parameters.AddWithValue("@owner", firstSpid);
                wait = await cmd.ExecuteScalarAsync(deadline.Token) as string;
                if (wait?.StartsWith("LCK_M_", StringComparison.Ordinal) == true) break;
                await Task.Delay(20, deadline.Token);
            }
            Assert.NotNull(wait);
            Assert.StartsWith("LCK_M_", wait, StringComparison.Ordinal);
            Assert.False(pending.IsCompleted);
        }
        finally { if (tx.Connection != null) tx.Rollback(); }
        Assert.Equal(1, await pending);
        Assert.Equal(w+1, await Generation(oracle, "warehouses"));
        Assert.Equal(p, await Generation(oracle, "products"));
        Assert.Equal("Warehouse 1", await Admission.Scalar<string>(oracle, "SELECT Name FROM dbo.Warehouses WHERE Code=N'B2-W001';", Token));
        Save("warehouse-contention.json", new {firstSpid, secondSpid, wait, generationBefore=w, generationAfter=w+1,
            productGeneration=p, firstRolledBack=true, secondCommitted=true, elapsedMs=Stopwatch.GetElapsedTime(start).TotalMilliseconds});
    }

    [Fact]
    public async Task OppositeOrderFamilyWritersDeadlockVictimRollsBackAndExplicitRetryCommits()
    {
        await using var oracle = new SqlConnection(Admin(Upgrade));
        await oracle.OpenAsync(Token);
        Assert.Equal(1, await Exec(oracle, "INSERT dbo.Products(Code,Name,Unit) VALUES(N'B2-P002',N'Product 2',N'EA');"));
        await using var a = new SqlConnection(Runtime(Upgrade));
        await using var b = new SqlConnection(Runtime(Upgrade));
        await a.OpenAsync(Token);
        await b.OpenAsync(Token);
        await Exec(a, "SET DEADLOCK_PRIORITY NORMAL;");
        await Exec(b, "SET DEADLOCK_PRIORITY LOW;");
        var aSpid = await Admission.Scalar<int>(a, "SELECT CONVERT(int,@@SPID);", Token);
        var bSpid = await Admission.Scalar<int>(b, "SELECT CONVERT(int,@@SPID);", Token);
        var p = await Generation(oracle, "products");
        var w = await Generation(oracle, "warehouses");
        using var ta = a.BeginTransaction();
        using var tb = b.BeginTransaction();
        Task<int>? waiting = null;
        string? waitType = null;
        try
        {
            Assert.Equal(1, await Exec(a, "UPDATE dbo.Products SET Name=N'Winner product' WHERE Code=N'B2-P001';", ta));
            Assert.Equal(1, await Exec(b, "UPDATE dbo.Warehouses SET Name=N'Victim warehouse' WHERE Code=N'B2-W001';", tb));
            waiting = Exec(a, "UPDATE dbo.Warehouses SET Name=N'Winner warehouse' WHERE Code=N'B2-W002';", ta);
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                while (!waiting.IsCompleted)
                {
                    using var cmd = new SqlCommand("SELECT wait_type FROM sys.dm_exec_requests WHERE session_id=@a AND blocking_session_id=@b;", oracle);
                    cmd.Parameters.AddWithValue("@a", aSpid);
                    cmd.Parameters.AddWithValue("@b", bSpid);
                    waitType = await cmd.ExecuteScalarAsync(deadline.Token) as string;
                    if (waitType?.StartsWith("LCK_M_", StringComparison.Ordinal) == true) break;
                    await Task.Delay(20, deadline.Token);
                }
            }
            Assert.NotNull(waitType);
            Assert.StartsWith("LCK_M_", waitType, StringComparison.Ordinal);
            Assert.False(waiting.IsCompleted);
            var error = await Assert.ThrowsAsync<SqlException>(() =>
                Exec(b, "UPDATE dbo.Products SET Name=N'Victim product' WHERE Code=N'B2-P002';", tb));
            Assert.Equal(1205, error.Number);
            Assert.Equal(1, await waiting);
            ta.Commit();
        }
        finally
        {
            if (tb.Connection != null)
            {
                try { tb.Rollback(); } catch (InvalidOperationException) { /* SQL already rolled back deadlock victim */ }
            }
            if (waiting != null && !waiting.IsCompleted)
            {
                try { await waiting; } catch (SqlException) { /* original assertion remains failure */ }
            }
            if (ta.Connection != null) ta.Rollback();
        }
        Assert.Equal(p+1, await Generation(oracle, "products"));
        Assert.Equal(w+1, await Generation(oracle, "warehouses"));
        Assert.Equal("Warehouse 1", await Admission.Scalar<string>(oracle,"SELECT Name FROM dbo.Warehouses WHERE Code=N'B2-W001';",Token));
        Assert.Equal("Product 2", await Admission.Scalar<string>(oracle,"SELECT Name FROM dbo.Products WHERE Code=N'B2-P002';",Token));
        Assert.Equal("Winner product", await Admission.Scalar<string>(oracle,"SELECT Name FROM dbo.Products WHERE Code=N'B2-P001';",Token));
        Assert.Equal("Winner warehouse", await Admission.Scalar<string>(oracle,"SELECT Name FROM dbo.Warehouses WHERE Code=N'B2-W002';",Token));
        // Explicit fresh transaction after confirmed rollback; never auto-retry
        // a possibly committed operation. Same synthetic intent, one commit.
        using (var retry = b.BeginTransaction())
        {
            Assert.Equal(1,await Exec(b,"UPDATE dbo.Warehouses SET Name=N'Victim warehouse' WHERE Code=N'B2-W001';",retry));
            Assert.Equal(1,await Exec(b,"UPDATE dbo.Products SET Name=N'Victim product' WHERE Code=N'B2-P002';",retry));
            retry.Commit();
        }
        Assert.Equal(p+2, await Generation(oracle,"products"));
        Assert.Equal(w+2, await Generation(oracle,"warehouses"));
        Assert.Equal("Victim product", await Admission.Scalar<string>(oracle,"SELECT Name FROM dbo.Products WHERE Code=N'B2-P002';",Token));
        Assert.Equal("Victim warehouse", await Admission.Scalar<string>(oracle,"SELECT Name FROM dbo.Warehouses WHERE Code=N'B2-W001';",Token));
        Save("cross-family-deadlock.json",new {aSpid,bSpid,waitType,victimError=1205,productBefore=p,warehouseBefore=w,
            productAfterWinner=p+1,warehouseAfterWinner=w+1,productAfterRetry=p+2,warehouseAfterRetry=w+2,
            victimRollbackVerified=true,retryCommitted=true});
        // Other correctness cases share this isolated database and its original
        // fixture names; restore them without resetting marker history.
        await Exec(oracle,"UPDATE dbo.Products SET Name=N'Product 1' WHERE Code=N'B2-P001'; DELETE dbo.Products WHERE Code=N'B2-P002'; UPDATE dbo.Warehouses SET Name=CASE Code WHEN N'B2-W001' THEN N'Warehouse 1' ELSE N'Warehouse 2' END WHERE Code IN(N'B2-W001',N'B2-W002');");
        await Exec(b,"SET DEADLOCK_PRIORITY NORMAL;");
    }

    [Fact]
    public async Task AttributeNativeWarehouseWriterWorkOnBothSchemas()
    {
        // Diagnostic, not the direct committed-DML F70 timing gate. Trace
        // actual repository create/update/set-active in a rolled-back transaction.
        const int n = 12;
        foreach (var schema in new[] {20,21})
        {
            var database = schema==20 ? Baseline : Perf21;
            await using var oracle = new SqlConnection(Admin(database));
            await oracle.OpenAsync(Token);
            var p = await Generation(oracle,"products");
            var w = schema==21 ? await Generation(oracle,"warehouses") : -1;
            var samples = new List<double>(n);
            var directory = "cache02b2/native-xe-schema"+schema;
            await using var trace = await CatalogLookupProductWriterTrace.StartAsync(oracle,Token,"Warehouses",directory);
            var tagged = new SqlConnectionStringBuilder(Runtime(database)){ApplicationName=trace.ApplicationName}.ConnectionString;
            var services = new ServiceCollection();
            services.AddSqlPersistence(tagged,catalogRowVersion:true);
            using var provider=services.BuildServiceProvider();
            try
            {
                for (var i=0;i<n;i++)
                {
                    var begin=Stopwatch.GetTimestamp();
                    using var scope=provider.CreateScope();
                    var factory=scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
                    using var uow=factory.Create();
                    uow.BeginTransaction();
                    var repo=uow.Repository<ICatalogWriteRepository>();
                    var warehouse=new Warehouse{Code="B2-DIAG",Name="Original"};
                    warehouse.Id=await repo.InsertWarehouseAsync(warehouse,Token);
                    Assert.True(warehouse.Id>0);
                    var original=Assert.IsType<byte[]>(warehouse.RowVersion);
                    warehouse.Name="Updated";
                    warehouse.UpdatedAtUtc=DateTime.UtcNow;
                    var updated=Assert.IsType<Warehouse>(await repo.UpdateWarehouseAsync(warehouse,Token));
                    var version=Assert.IsType<byte[]>(updated.RowVersion);
                    Assert.NotEqual(Convert.ToHexString(original),Convert.ToHexString(version));
                    Assert.True(await ((ICatalogVersionedActiveRepository)repo).SetWarehouseActiveAsync(warehouse.Id,false,DateTime.UtcNow,null,version,Token));
                    uow.Rollback();
                    samples.Add(Stopwatch.GetElapsedTime(begin).TotalMilliseconds);
                }
            }
            finally
            {
                var pAfter=await Generation(oracle,"products");
                var wAfter=schema==21?await Generation(oracle,"warehouses"):-1;
                Save($"native-schema{schema}.json",new {schema,transactions=n,samples,application=trace.ApplicationName,
                    productBefore=p,productAfter=pAfter,warehouseBefore=w,warehouseAfter=wAfter});
            }
            Assert.Equal(n,samples.Count);
            Assert.Equal(p,await Generation(oracle,"products"));
            if(schema==21)Assert.Equal(w,await Generation(oracle,"warehouses"));
            Assert.Equal(0,await Admission.Scalar<int>(oracle,"SELECT COUNT(*) FROM dbo.Warehouses WHERE Code=N'B2-DIAG';",Token));
            await trace.AssertWriterCommandsAsync(Token);
            using var pool=new SqlConnection(tagged);
            SqlConnection.ClearPool(pool);
        }
    }


    // F75-01: correlate the mandatory untraced timing with its own session and
    // file/GC counters. Do not attach XE or issue a diagnostic SQL command
    // inside the 450-write loop. Counters cover warmup + measured commits.
    private readonly record struct PrimaryPhase(int Index, long BeginTicks, long ExecuteTicks, long CommitTicks, long EndTicks);
    private sealed record PrimaryWait(string Type, long Tasks, long WaitMs, long SignalMs);
    private sealed record PrimaryObservation(long ObservedTicks, int Spid, Guid ConnectionId, JsonElement Sql,
        PrimaryWait[] Waits, int[] GcCollections, long AllocatedBytes);

    private static async Task<PrimaryObservation> ObservePrimaryWriter(SqlConnection oracle, SqlConnection writer, CancellationToken token)
    {
        var spid = writer.ServerProcessId;
        var connectionId = writer.ClientConnectionId;
        Assert.NotEqual(Guid.Empty, connectionId);
        using (var identity = new SqlCommand(@"SELECT COUNT(*) FROM sys.dm_exec_sessions
WHERE session_id=@spid AND original_login_name=N'cache02b2_runtime' AND database_id=DB_ID();", oracle))
        {
            identity.Parameters.AddWithValue("@spid", spid);
            Assert.Equal(1, Assert.IsType<int>(await identity.ExecuteScalarAsync(token)));
        }
        using var command = new SqlCommand(@"SELECT (SELECT
    CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion')) AS engine,
    d.database_id AS databaseId, d.name AS databaseName,
    d.recovery_model_desc AS recoveryModel, d.delayed_durability_desc AS delayedDurability,
    d.compatibility_level AS compatibilityLevel, d.is_read_committed_snapshot_on AS readCommittedSnapshot,
    d.snapshot_isolation_state_desc AS snapshotIsolation, d.log_reuse_wait_desc AS logReuseWait,
    JSON_QUERY((SELECT f.file_id AS fileId, f.type_desc AS [type], f.size AS sizePages,
        f.growth AS growth, f.is_percent_growth AS percentGrowth,
        v.num_of_reads AS [reads], v.num_of_bytes_read AS bytesRead, v.io_stall_read_ms AS readStallMs,
        v.num_of_writes AS [writes], v.num_of_bytes_written AS bytesWritten, v.io_stall_write_ms AS writeStallMs
        FROM sys.database_files f JOIN sys.dm_io_virtual_file_stats(DB_ID(),NULL) v
        ON f.file_id=v.file_id ORDER BY f.file_id FOR JSON PATH)) AS files
    FROM sys.databases d WHERE d.database_id=DB_ID() FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);", oracle);
        using var doc = JsonDocument.Parse(Assert.IsType<string>(await command.ExecuteScalarAsync(token)));
        // Read the DMV directly so a successful zero-row result serializes as
        // an explicit empty array, not a missing JSON property. The writer is
        // idle and remains open on both sides of the observed block.
        using var waitCommand = new SqlCommand(@"SELECT wait_type,waiting_tasks_count,wait_time_ms,signal_wait_time_ms
FROM sys.dm_exec_session_wait_stats WHERE session_id=@spid ORDER BY wait_type;", oracle);
        waitCommand.Parameters.AddWithValue("@spid", spid);
        var waits = new List<PrimaryWait>();
        using (var rows = await waitCommand.ExecuteReaderAsync(token))
            while (await rows.ReadAsync(token))
                waits.Add(new(rows.GetString(0), rows.GetInt64(1), rows.GetInt64(2), rows.GetInt64(3)));
        Assert.Equal(spid, writer.ServerProcessId);
        Assert.Equal(connectionId, writer.ClientConnectionId);
        return new(Stopwatch.GetTimestamp(), spid, connectionId, doc.RootElement.Clone(), waits.ToArray(),
            new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) },
            GC.GetTotalAllocatedBytes(precise: true));
    }

    [Fact]
    public async Task PairedWarehouseWriterPerformanceWithCommittedUpdates()
    {
        const int warmup=50, count=400;
        await using var baseline=new SqlConnection(Admin(Baseline));
        await using var candidate=new SqlConnection(Admin(Perf21));
        await baseline.OpenAsync(Token);
        await candidate.OpenAsync(Token);
        const string fixtureSql = "SELECT (SELECT WarehouseId,Code,Name,Address,IsActive FROM dbo.Warehouses ORDER BY WarehouseId FOR JSON PATH, INCLUDE_NULL_VALUES);";
        var baselineFixture = await Admission.Scalar<string>(baseline, fixtureSql, Token);
        var candidateFixture = await Admission.Scalar<string>(candidate, fixtureSql, Token);
        Assert.Equal(baselineFixture, candidateFixture);
        Assert.Equal(40, await Admission.Scalar<int>(baseline, "SELECT COUNT(*) FROM dbo.Warehouses;", Token));
        Assert.Equal(SqlSchemaDefinitionFingerprint.Schema20, await SqlSchemaDefinitionFingerprint.ReadAsync(baseline, Token));
        var fingerprint = await SqlSchemaDefinitionFingerprint.ReadCatalogLookupWarehouseGenerationSchemaAsync(candidate, Token);
        Assert.NotNull(fingerprint);
        Save("writer-fixtures.json", new {baseline = JsonDocument.Parse(baselineFixture).RootElement,
            candidate = JsonDocument.Parse(candidateFixture).RootElement, schema20 = SqlSchemaDefinitionFingerprint.Schema20, schema21 = fingerprint});
        for(var round=1;round<=3;round++)
        {
            foreach(var schema in round%2==1?new[]{20,21}:new[]{21,20})
            {
                var oracle=schema==20?baseline:candidate;
                await using var db=new SqlConnection(Runtime(schema==20?Baseline:Perf21));
                await db.OpenAsync(Token);
                var p=await Generation(oracle,"products");
                var w=schema==21?await Generation(oracle,"warehouses"):-1;
                var samples=new List<double>(count);
                var phases=new List<PrimaryPhase>(warmup+count);
                // SqlClient can defer the pool reset until the first SQL command.
                // Force it on the writer, before the initial observation and all
                // 50 warmups, identically for both schemas. Do not subtract waits
                // from an earlier checkout of the same physical session.
                var writerSpid=await Admission.Scalar<int>(db,"SELECT CONVERT(int,@@SPID);",Token);
                Assert.Equal(db.ServerProcessId,writerSpid);
                var preflight=new {spid=writerSpid,connectionId=db.ClientConnectionId,readyTicks=Stopwatch.GetTimestamp()};
                var before=await ObservePrimaryWriter(oracle,db,Token);
                Assert.Equal(preflight.spid,before.Spid);
                Assert.Equal(preflight.connectionId,before.ConnectionId);
                PrimaryObservation? observationAfter=null;
                long? after=null, productAfter=null;
                var complete=false;
                try
                {
                    for(var i=-warmup;i<count;i++)
                    {
                        var begin=Stopwatch.GetTimestamp();
                        using var tx=db.BeginTransaction();
                        using var cmd=new SqlCommand("UPDATE dbo.Warehouses SET Name=@name WHERE Code=N'B2-W040';",db,tx);
                        cmd.Parameters.Add("@name",System.Data.SqlDbType.NVarChar,256).Value="B2 Writer "+i.ToString(CultureInfo.InvariantCulture);
                        var execute=Stopwatch.GetTimestamp();
                        var affected=await cmd.ExecuteNonQueryAsync(Token);
                        var commit=Stopwatch.GetTimestamp();
                        Assert.Equal(1,affected);
                        await tx.CommitAsync(Token);
                        var end=Stopwatch.GetTimestamp();
                        if(i>=0)samples.Add(Stopwatch.GetElapsedTime(begin,end).TotalMilliseconds);
                        phases.Add(new(i,begin,execute,commit,end));
                    }
                    complete=true;
                }
                finally
                {
                    try
                    {
                        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
                        observationAfter=await ObservePrimaryWriter(oracle,db,deadline.Token);
                        after=schema==21?await Admission.Scalar<long>(oracle,"SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='warehouses';",deadline.Token):-1;
                        productAfter=await Admission.Scalar<long>(oracle,"SELECT Generation FROM dbo.CatalogLookupGeneration WHERE Family='products';",deadline.Token);
                    }
                    finally
                    {
                        // Preserve measured samples even if observation or a later assertion fails.
                        try
                        {
                            Save($"writer-r{round}-schema{schema}.json",new {round,schema,warmup,count,samples,
                                generationBefore=w,generationAfter=after,productBefore=p,productAfter,
                                complete,tickFrequency=Stopwatch.Frequency,phases,preflight,observationBefore=before,observationAfter,
                                sourceSha=Environment.GetEnvironmentVariable("CACHE02_REVIEW_HEAD"),
                                checkoutSha=Environment.GetEnvironmentVariable("GITHUB_SHA"),
                                runnerImage=Environment.GetEnvironmentVariable("ImageVersion")});
                        }
                        finally
                        {
                            await Admission.Execute(oracle,"UPDATE dbo.Warehouses SET Name=N'Warehouse 40' WHERE Code=N'B2-W040';",CancellationToken.None);
                        }
                    }
                }
                Assert.Equal(p,productAfter!.Value);
                Assert.Equal(schema==21?w+warmup+count:-1,after!.Value);
                Assert.Equal(count,samples.Count);
                Assert.Equal(warmup+count,phases.Count);
                Assert.NotNull(observationAfter);
                Assert.Equal(before.Spid,observationAfter.Spid);
                Assert.Equal(before.ConnectionId,observationAfter.ConnectionId);
            }
        }
    }
}
