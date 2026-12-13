using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace MyDmsVn.LaptopDev.SqlFixture;

internal sealed record SeedProof(string FixtureManifestSha256, IReadOnlyDictionary<string, int> Actors,
    IReadOnlyDictionary<string, int> Catalog);

internal static class FixtureSeeder
{
    internal static string Hash(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    internal static SeedProof Seed(SqlConnection connection, NativeConfig config, FixtureCatalog fixture, string fixturePath,
        string grantsRoot, ProductSecurity product, string runtimeLogin, string migrationLogin, string? oracleLogin)
    {
        var secrets = JsonSerializer.Deserialize<Dictionary<string, string>>(PrivateFile.Read(config.ActorPasswordFile));
        Check.That(secrets != null && secrets.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(fixture.Actors.Select(a => a.Name)) &&
            secrets.Values.Distinct(StringComparer.Ordinal).Count() == fixture.Actors.Length, "SyntheticActorCredentialsInvalid");
        Check.That(NativeSqlAdmission.ReadProperty(connection, NativeSqlAdmission.SeedProperty) == null, "AlreadySeeded");
        var actorsWithCredentials = fixture.Actors.Select(actor =>
            (Actor: actor, Credentials: product.PrepareActor(actor.Name, secrets![actor.Name]))).ToArray();
        var sql = File.ReadAllText(Path.Combine(grantsRoot, "Provision-MyDmsVnWebPrincipals.sql"))
            .Replace("$(WebRuntimeUser)", runtimeLogin, StringComparison.Ordinal)
            .Replace("$(MigrationUser)", migrationLogin, StringComparison.Ordinal);
        var desktop = File.ReadAllText(Path.Combine(grantsRoot, "Provision-MyDmsVnDesktopApiGrants.sql"))
            .Replace("$(WebRuntimeUser)", runtimeLogin, StringComparison.Ordinal);
        using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
        Check.That(NativeSqlAdmission.Number(connection, """
            SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.Users WITH (UPDLOCK,HOLDLOCK))
                OR EXISTS(SELECT 1 FROM dbo.SystemSecuritySettings WITH (UPDLOCK,HOLDLOCK))
                OR EXISTS(SELECT 1 FROM dbo.Products) OR EXISTS(SELECT 1 FROM dbo.Warehouses)
                OR EXISTS(SELECT 1 FROM dbo.Employees) OR EXISTS(SELECT 1 FROM dbo.Customers)
                OR EXISTS(SELECT 1 FROM dbo.StockLedger)
                THEN 1 ELSE 0 END;
            """, transaction) == 0, "NonEmptyOrPartialFixture");
        var actors = new Dictionary<string, int>(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in actorsWithCredentials)
        {
            var actor = entry.Actor;
            var (normalized, hash, algorithm) = entry.Credentials;
            using var command = NativeSqlAdmission.Command(connection, """
                INSERT dbo.Users (Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm,IsActive)
                OUTPUT INSERTED.UserId VALUES (@name,@normalized,@name,N'Local',@hash,N'',@algorithm,@active);
                """, transaction);
            command.Parameters.Add("@name", SqlDbType.NVarChar, 100).Value = actor.Name;
            command.Parameters.Add("@normalized", SqlDbType.NVarChar, 100).Value = normalized;
            command.Parameters.Add("@hash", SqlDbType.NVarChar, 255).Value = hash;
            command.Parameters.Add("@algorithm", SqlDbType.NVarChar, 32).Value = algorithm;
            command.Parameters.Add("@active", SqlDbType.Bit).Value = actor.Active;
            var id = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            actors.Add(actor.Name, id);
            names.Add(actor.Name, normalized);
            foreach (var permission in actor.Permissions)
            {
                using var grant = NativeSqlAdmission.Command(connection,
                    "INSERT dbo.UserPermissions(UserId,PermissionKey,Granted) VALUES (@id,@key,1);", transaction);
                grant.Parameters.Add("@id", SqlDbType.Int).Value = id;
                grant.Parameters.Add("@key", SqlDbType.NVarChar, 200).Value = permission;
                grant.ExecuteNonQuery();
            }
        }

        using (var binding = NativeSqlAdmission.Command(connection, """
            INSERT dbo.SystemSecuritySettings(Id,SuperuserUserId,BoundNormalizedUsername) VALUES (1,@id,@name);
            """, transaction))
        {
            binding.Parameters.Add("@id", SqlDbType.Int).Value = actors[fixture.Owner];
            binding.Parameters.Add("@name", SqlDbType.NVarChar, 100).Value = names[fixture.Owner];
            binding.ExecuteNonQuery();
        }

        var catalog = SeedCatalog(connection, transaction, config.Purpose == "Integration");
        NativeSqlAdmission.Execute(connection, sql, transaction);
        NativeSqlAdmission.Execute(connection, desktop, transaction);
        if (oracleLogin != null)
        {
            foreach (var table in fixture.OracleTables)
            {
                NativeSqlAdmission.Execute(connection, "GRANT SELECT ON dbo." + NativeSqlAdmission.Identifier(table) +
                    " TO " + NativeSqlAdmission.Identifier(oracleLogin) + ";", transaction);
            }
        }
        var proof = new SeedProof(Hash(fixturePath), actors, catalog);
        NativeSqlAdmission.AddProperty(connection, NativeSqlAdmission.SeedProperty,
            JsonSerializer.Serialize(proof, Program.Json), transaction);
        transaction.Commit();
        return proof;
    }

    private static Dictionary<string, int> SeedCatalog(SqlConnection connection, SqlTransaction transaction, bool integration)
    {
        int NewId(string table, string id, string code, string name)
        {
            // Identifiers are fixed by the caller. OUTPUT INTO also works on schemas with generation triggers.
            var extraColumn = table == "Products" ? ",Unit" : "";
            var extraValue = table == "Products" ? ",N'EA'" : "";
            using var command = NativeSqlAdmission.Command(connection,
                $"DECLARE @ids TABLE(Id int NOT NULL); INSERT dbo.{table}(Code,Name{extraColumn}) " +
                $"OUTPUT INSERTED.{id} INTO @ids(Id) VALUES (@code,@name{extraValue}); SELECT Id FROM @ids;", transaction);
            command.Parameters.Add("@code", SqlDbType.NVarChar, 32).Value = code;
            command.Parameters.Add("@name", SqlDbType.NVarChar, 256).Value = name;
            return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        var catalog = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["customerId"] = NewId("Customers", "CustomerId", "DEV-CUST", "Synthetic Customer"),
            ["warehouseId"] = NewId("Warehouses", "WarehouseId", "DEV-WH", "Synthetic Warehouse"),
            ["employeeId"] = NewId("Employees", "EmployeeId", "DEV-EMP", "Synthetic Employee"),
            ["productId"] = NewId("Products", "ProductId", "DEV-PROD", "Synthetic Product")
        };
        if (integration)
        {
            catalog.Add("fractionalWarehouseAId", NewId("Warehouses", "WarehouseId", "DEV-WH-A", "Synthetic Warehouse A"));
            catalog.Add("fractionalWarehouseBId", NewId("Warehouses", "WarehouseId", "DEV-WH-B", "Synthetic Warehouse B"));
        }
        return catalog;
    }
}
