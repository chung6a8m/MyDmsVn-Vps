using System;
using System.Data;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using MyDmsVn.Contracts;
using MyDmsVn.Server.Infrastructure.Operations;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

[Collection("MasterWriteSql")]
public sealed class MasterWriteCatalogRowVersionSqlTests
{
    [Fact]
    public async Task Candidate_preserves_existing_catalog_rows_and_rejects_stale_sql_writes()
    {
        var token = TestContext.Current.CancellationToken;
        var source = Environment.GetEnvironmentVariable("MYDMSVN_MASTER_WRITE_A_SQL");
        Assert.False(string.IsNullOrEmpty(source));
        var builder = new SqlConnectionStringBuilder(source) { Pooling = false };
        Assert.True(builder.InitialCatalog.StartsWith("MyDmsVnVps07bCiMasterWrite", StringComparison.Ordinal)
            || builder.InitialCatalog.StartsWith("MyDmsVn_MasterWrite_A_", StringComparison.Ordinal));
        await using var sql = new SqlConnection(builder.ConnectionString);
        await sql.OpenAsync(token);
        Assert.True((await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(
            sql, token, acceptMasterWrites: true, requireTerminalWrites: true)).IsCompatible);

        // Only the explicitly disposable A database is admitted. DDL, seed
        // rows and all writes roll back together, so schema16 stays admitted
        // for the other tests in this collection.
        await using var tx = (SqlTransaction)await sql.BeginTransactionAsync(token);
        try
        {
            async Task<object?> Scalar(string query, int? id = null, byte[]? expected = null, string? code = null)
            {
                await using var command = new SqlCommand(query, sql, tx);
                if (id.HasValue) command.Parameters.Add("@id", SqlDbType.Int).Value = id.Value;
                if (expected != null) command.Parameters.Add("@expected", SqlDbType.Binary, 8).Value = expected;
                if (code != null) command.Parameters.Add("@code", SqlDbType.NVarChar, 32).Value = code;
                return await command.ExecuteScalarAsync(token);
            }

            var families = new[]
            {
                (Table: "Products", Id: "ProductId", Columns: ",Unit", Values: ",N'kg'"),
                (Table: "Warehouses", Id: "WarehouseId", Columns: "", Values: ""),
                (Table: "Employees", Id: "EmployeeId", Columns: "", Values: ""),
                (Table: "Customers", Id: "CustomerId", Columns: "", Values: "")
            };
            var ids = new int[families.Length];
            var suffix = Guid.NewGuid().ToString("N")[..16];
            var before = new long[families.Length];
            for (var i = 0; i < families.Length; ++i)
            {
                var f = families[i];
                ids[i] = (int)(await Scalar(
                    $"INSERT dbo.{f.Table}(Code,Name{f.Columns}) OUTPUT INSERTED.{f.Id} VALUES(@code,N'before'{f.Values});",
                    code: "rv-" + suffix))!;
                before[i] = (long)(await Scalar($"SELECT COUNT_BIG(*) FROM dbo.{f.Table};"))!;
            }

            using var script = typeof(MasterWriteCatalogRowVersionSqlTests).Assembly.GetManifestResourceStream(
                "CatalogRowVersion.Candidate.sql") ?? throw new InvalidOperationException("Missing candidate SQL fixture.");
            using var reader = new StreamReader(script);
            await using (var migrate = new SqlCommand(await reader.ReadToEndAsync(token), sql, tx))
                await migrate.ExecuteNonQueryAsync(token);

            for (var i = 0; i < families.Length; ++i)
            {
                var f = families[i];
                var id = ids[i];
                Assert.Equal(before[i], (long)(await Scalar($"SELECT COUNT_BIG(*) FROM dbo.{f.Table};"))!);
                Assert.Equal("before", await Scalar($"SELECT Name FROM dbo.{f.Table} WHERE {f.Id}=@id;", id));
                Assert.Equal(1, await Scalar($@"SELECT COUNT(*) FROM sys.columns
WHERE object_id=OBJECT_ID(N'dbo.{f.Table}',N'U') AND name=N'RowVersion'
AND system_type_id=189 AND max_length=8 AND is_nullable=0;"));
                var original = Assert.IsType<byte[]>(await Scalar($"SELECT RowVersion FROM dbo.{f.Table} WHERE {f.Id}=@id;", id));
                Assert.Equal(CatalogRowVersion.ByteLength, original.Length);

                var updated = Assert.IsType<byte[]>(await Scalar($@"UPDATE dbo.{f.Table} SET Name=N'first'
OUTPUT INSERTED.RowVersion WHERE {f.Id}=@id AND RowVersion=@expected;", id, original));
                Assert.NotEqual(CatalogRowVersion.Encode(original), CatalogRowVersion.Encode(updated));

                // A second editor, holding the original version, cannot
                // overwrite either business fields or active state.
                Assert.Null(await Scalar($@"UPDATE dbo.{f.Table} SET Name=N'stale'
OUTPUT INSERTED.RowVersion WHERE {f.Id}=@id AND RowVersion=@expected;", id, original));
                Assert.Null(await Scalar($@"UPDATE dbo.{f.Table} SET IsActive=0
OUTPUT INSERTED.RowVersion WHERE {f.Id}=@id AND RowVersion=@expected;", id, original));
                Assert.Equal("first", await Scalar($"SELECT Name FROM dbo.{f.Table} WHERE {f.Id}=@id;", id));
                Assert.Equal(true, await Scalar($"SELECT IsActive FROM dbo.{f.Table} WHERE {f.Id}=@id;", id));

                var inactive = Assert.IsType<byte[]>(await Scalar($@"UPDATE dbo.{f.Table} SET IsActive=0
OUTPUT INSERTED.RowVersion WHERE {f.Id}=@id AND RowVersion=@expected;", id, updated));
                Assert.NotEqual(CatalogRowVersion.Encode(updated), CatalogRowVersion.Encode(inactive));
                Assert.Equal(false, await Scalar($"SELECT IsActive FROM dbo.{f.Table} WHERE {f.Id}=@id;", id));
                Assert.Null(await Scalar($@"UPDATE dbo.{f.Table} SET IsActive=1
OUTPUT INSERTED.RowVersion WHERE {f.Id}=@id AND RowVersion=@expected;", id, updated));
                var reactivated = Assert.IsType<byte[]>(await Scalar($@"UPDATE dbo.{f.Table} SET IsActive=1
OUTPUT INSERTED.RowVersion WHERE {f.Id}=@id AND RowVersion=@expected;", id, inactive));
                Assert.NotEqual(CatalogRowVersion.Encode(inactive), CatalogRowVersion.Encode(reactivated));

                var fresh = Assert.IsType<byte[]>(await Scalar($@"INSERT dbo.{f.Table}(Code,Name{f.Columns})
OUTPUT INSERTED.RowVersion VALUES(@code,N'after'{f.Values});", code: "new-" + suffix));
                Assert.Equal(CatalogRowVersion.ByteLength, fresh.Length);
                Assert.NotEqual(CatalogRowVersion.Encode(reactivated), CatalogRowVersion.Encode(fresh));
            }
        }
        finally { await tx.RollbackAsync(CancellationToken.None); }

        Assert.True((await SqlWeb5SchemaCompatibilityChecker.CheckConnectionAsync(
            sql, token, acceptMasterWrites: true, requireTerminalWrites: true)).IsCompatible);
    }
}
