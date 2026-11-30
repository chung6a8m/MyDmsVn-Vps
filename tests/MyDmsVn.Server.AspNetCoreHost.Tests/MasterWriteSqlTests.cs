using System;
using System.Data;
using System.Net;
using System.Text.Json;
using LiveFixture = MyDmsVn.Server.AspNetCoreHost.Tests.Vps05cDesktopRouteLiveParityTests.DesktopLiveFixture;
using System.Threading;
using System.Threading.Tasks;
using Mediator;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Application;
using MyDmsVn.Server.Application.Catalog;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Application.Operations;
using MyDmsVn.Server.Application.Persistence;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.HttpHost;
using MyDmsVn.Server.Infrastructure;
using MyDmsVn.Server.Infrastructure.Operations;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class MasterWriteSqlTests
{
    [Fact]
    public async Task Product_update_rolls_back_if_journal_insert_fails_and_one_concurrent_send_commits()
    {
        var test = TestContext.Current.CancellationToken;
        var source = Environment.GetEnvironmentVariable("MYDMSVN_MASTER_WRITE_A_SQL");
        Assert.SkipWhen(string.IsNullOrEmpty(source), "Requires a dedicated schema14 A database.");
        var connectionString = new SqlConnectionStringBuilder(source) { Pooling = false };
        Assert.True(connectionString.InitialCatalog.StartsWith("MyDmsVn_MasterWrite_A_", StringComparison.Ordinal) ||
            connectionString.InitialCatalog.StartsWith("MyDmsVnVps07bCiMasterWrite", StringComparison.Ordinal));
        await using var oracle = new SqlConnection(connectionString.ConnectionString);
        await oracle.OpenAsync(test);
        Assert.True((await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(oracle, test, acceptMasterWrites: true)).IsCompatible);
        var suffix = Guid.NewGuid().ToString("N")[..16];
        var username = "mw-" + suffix;
        var productCode = "mw-" + suffix;
        var session = Guid.NewGuid();
        var failedId = Guid.NewGuid();
        var operationId = Guid.NewGuid();

        async Task<object?> Sql(string query, params (string Name, object Value)[] parameters)
        {
            await using var command = new SqlCommand(query, oracle);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            return await command.ExecuteScalarAsync(test);
        }

        var actor = (int)(await Sql(@"
INSERT dbo.Users(Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm)
OUTPUT INSERTED.UserId VALUES(@name,UPPER(@name),@name,N'Local',N'test',N'test',N'test');", ("@name", username)))!;
        await Sql(@"
INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES(@actor,@permission,1);
INSERT dbo.WebAuthSessions(SessionId,UserId,CreatedAtUtc,AbsoluteExpiresAtUtc,IdleExpiresAtUtc)
VALUES(@session,@actor,SYSUTCDATETIME(),DATEADD(hour,2,SYSUTCDATETIME()),DATEADD(hour,1,SYSUTCDATETIME()));",
            ("@actor", actor), ("@session", session), ("@permission", PermissionKeys.CatalogProductsWrite));
        var product = (int)(await Sql(@"
INSERT dbo.Products(Code,Name,Unit) OUTPUT INSERTED.ProductId VALUES(@code,N'initial',N'kg');",
            ("@code", productCode)))!;
        var epoch = (Guid)(await Sql("SELECT DeploymentEpoch FROM dbo.WebDeploymentState WHERE Id=1;"))!;

        ServiceProvider CreateHostServices()
        {
            var services = new ServiceCollection();
            services.AddScoped<ICurrentUserAccessor>(_ => new HttpCurrentUserAccessor(
                CurrentUser.Authenticated(actor, username, username, true)));
            services.AddServerApplication().AddProductionGeneratedMediator();
            services.AddSqlPersistence(connectionString.ConnectionString);
            return services.BuildServiceProvider();
        }

        var proof = Convert.FromHexString(MasterWriteProtocol.CatalogFingerprint(
            MasterWriteProtocol.ProductUpdate, product, productCode, "updated", "kg"));

        async Task<ErrorOr.ErrorOr<ProductDto>> Update(ServiceProvider services, Guid id)
        {
            await using var scope = services.CreateAsyncScope();
            var command = new UpdateProductCommand(product, new SaveProductRequest(productCode, "updated", "kg"))
            {
                Operation = new MasterWriteIntent(new MasterWriteIdentity(id, epoch, MasterWriteProtocol.ProductUpdate, product, proof), session)
            };
            return await scope.ServiceProvider.GetRequiredService<IMediator>().Send(command, test);
        }

        // The constraint rejects only the chosen journal INSERT after the real
        // Product UPDATE. The persisted product and row count are the oracles.
        var constraint = "CK_MasterWrite_Test_" + suffix;
        await Sql($"ALTER TABLE dbo.MasterWriteJournal WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK (OperationId<>'{failedId:D}');");
        using (var services = CreateHostServices())
        {
            try
            {
                Assert.True((await Update(services, failedId)).IsError);
                Assert.Equal("initial", await Sql("SELECT Name FROM dbo.Products WHERE ProductId=@id;", ("@id", product)));
                Assert.Equal(0, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@id;", ("@id", failedId)));
            }
            finally
            {
                await Sql($"ALTER TABLE dbo.MasterWriteJournal DROP CONSTRAINT [{constraint}];");
            }

            using var otherInstance = CreateHostServices();
            var replies = await Task.WhenAll(Task.Run(() => Update(services, operationId), test),
                Task.Run(() => Update(otherInstance, operationId), test));
            Assert.Single(replies, result => !result.IsError);
            Assert.Equal("Idempotency.KeyConflict", Assert.Single(replies, result => result.IsError).FirstError.Code);
            Assert.Equal("updated", await Sql("SELECT Name FROM dbo.Products WHERE ProductId=@id;", ("@id", product)));
            Assert.Equal(1, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@id;", ("@id", operationId)));
        }

        // New process services and a new SQL connection can read the exact
        // durable result without issuing any mutation.
        using var restarted = CreateHostServices();
        await using var request = restarted.CreateAsyncScope();
        async Task<MasterWriteResult> Read()
        {
            using var unit = await request.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>().CreateAsync(test);
            unit.BeginTransaction();
            var result = await unit.Repository<IMasterWriteJournal>().ReadAsync(operationId, epoch, proof, actor, session, test);
            unit.Commit();
            return result;
        }
        Assert.Equal(product, (await Read()).ResultId);

        var createKind = "Catalog.products.Create";
        var createId = Guid.NewGuid();
        var createCode = "new-" + suffix;
        var create = new SaveProductRequest(createCode, "created", "kg");
        var createProof = Convert.FromHexString(MasterWriteProtocol.CatalogRequestFingerprint(createKind, null, create));
        MasterWriteIntent Intent(string kind, Guid id, int? target, object body) =>
            new(new MasterWriteIdentity(id, epoch, kind, target,
                Convert.FromHexString(MasterWriteProtocol.CatalogRequestFingerprint(kind, target, body))), session);
        var mediator = request.ServiceProvider.GetRequiredService<IMediator>();
        var created = await mediator.Send(new CreateProductCommand(create)
        {
            Operation = Intent(createKind, createId, null, create)
        }, test);
        Assert.False(created.IsError);
        var createdId = created.Value.Id;
        var activeKind = "Catalog.products.SetActive";
        var activeId = Guid.NewGuid();
        var changed = await mediator.Send(new SetProductActiveCommand(createdId, false)
        {
            Operation = Intent(activeKind, activeId, createdId, false)
        }, test);
        Assert.False(changed.IsError);
        var collision = await mediator.Send(new SetProductActiveCommand(createdId, true)
        {
            Operation = Intent(activeKind, activeId, createdId, true)
        }, test);
        Assert.Equal("Idempotency.KeyConflict", collision.FirstError.Code);
        Assert.Equal(false, await Sql("SELECT IsActive FROM dbo.Products WHERE ProductId=@id;", ("@id", createdId)));
        Assert.Equal(1, await Sql("SELECT COUNT(*) FROM dbo.Products WHERE Code=@code;", ("@code", createCode)));
        using (var unit = await request.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>().CreateAsync(test))
        {
            unit.BeginTransaction();
            var recovered = await unit.Repository<IMasterWriteJournal>().ReadAsync(createId, epoch, createProof, actor, session, test);
            Assert.Equal(createdId, recovered.ResultId);
            Assert.Null(recovered.TargetId);
            unit.Commit();
        }
        // The existing uniqueness conflict must roll back without a journal result.
        var conflictingUpdate = new SaveProductRequest(createCode, "conflict", "kg");
        var conflictId = Guid.NewGuid();
        var conflict = await mediator.Send(new UpdateProductCommand(product, conflictingUpdate)
        {
            Operation = Intent(MasterWriteProtocol.ProductUpdate, conflictId, product, conflictingUpdate)
        }, test);
        Assert.Equal("Product.DuplicateCode", conflict.FirstError.Code);
        Assert.Equal(0, await Sql("SELECT COUNT(*) FROM dbo.MasterWriteJournal WHERE OperationId=@id;", ("@id", conflictId)));
        Assert.Equal("updated", await Sql("SELECT Name FROM dbo.Products WHERE ProductId=@id;", ("@id", product)));
        await Sql("UPDATE dbo.MasterWriteJournal SET ExpiresAtUtc=DATEADD(second,-1,SYSUTCDATETIME()) WHERE OperationId=@id;", ("@id", operationId));
        Assert.Equal("Operation.ResultExpired", (await Assert.ThrowsAsync<WebOperationException>(Read)).Code);
        Assert.Equal("Operation.ResultExpired", (await Update(restarted, operationId)).FirstError.Code);
        var live = (connectionString.ConnectionString, CurrentUser.Authenticated(actor, username, username, true), session);
        var httpId = Guid.NewGuid().ToString("D");
        var httpBody = new SaveProductRequest(productCode, "native-http", "kg");
        var httpProof = MasterWriteProtocol.CatalogRequestFingerprint(MasterWriteProtocol.ProductUpdate, product, httpBody);
        await using (var native = await LiveFixture.StartAsync(web45Enabled: true, realSql: live))
        {
            using var context = await native.SendAsync("GET", "/api/v2/operations/context", null, masterWriteProtocol: MasterWriteProtocol.Version);
            Assert.Equal(HttpStatusCode.OK, context.StatusCode);
            using var commit = await native.SendAsync("PUT", "/api/v1/catalog/products/" + product,
                JsonSerializer.Serialize(new { code = httpBody.Code, name = httpBody.Name, unit = httpBody.Unit }),
                operationKey: httpId, operationEpoch: epoch.ToString("D"), operationFingerprint: httpProof,
                masterWriteProtocol: MasterWriteProtocol.Version);
            Assert.Equal(HttpStatusCode.OK, commit.StatusCode);
            // Discard the response body and stop this native Host before resolution.
        }
        await using (var native = await LiveFixture.StartAsync(web45Enabled: true, realSql: live))
        {
            using var recovered = await native.SendAsync("GET", "/api/v2/operations/" + httpId + "/resolution", null,
                operationEpoch: epoch.ToString("D"), operationFingerprint: httpProof, masterWriteProtocol: MasterWriteProtocol.Version);
            Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
            using var json = JsonDocument.Parse(await recovered.Content.ReadAsStringAsync(test));
            var data = json.RootElement.GetProperty("data");
            Assert.Equal("COMMITTED", data.GetProperty("state").GetString());
            Assert.Equal(product, data.GetProperty("resultId").GetInt32());
            Assert.Equal(httpId, data.GetProperty("operationId").GetString());
        }
        Assert.Equal("native-http", await Sql("SELECT Name FROM dbo.Products WHERE ProductId=@id;", ("@id", product)));
        await Sql("UPDATE dbo.UserPermissions SET Granted=0 WHERE UserId=@actor;", ("@actor", actor));
        Assert.Equal("Auth.Forbidden", (await Assert.ThrowsAsync<WebOperationException>(Read)).Code);
    }
}
