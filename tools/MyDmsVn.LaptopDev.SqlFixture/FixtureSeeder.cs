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

    internal static void VerifyIntegrationRows(SqlConnection connection, FixtureCatalog fixture, SeedProof proof, ProductSecurity product)
    {
        foreach (var actor in fixture.Actors)
        {
            using var command = NativeSqlAdmission.Command(connection, """
                SELECT p.PermissionKey,p.Granted FROM dbo.Users u LEFT JOIN dbo.UserPermissions p ON p.UserId=u.UserId
                WHERE u.UserId=@id AND u.NormalizedUsername=@name AND u.IsActive=@active
                  AND NOT EXISTS(SELECT 1 FROM dbo.UserRoles r WHERE r.UserId=u.UserId);
                """);
            command.Parameters.Add("@id", SqlDbType.Int).Value = proof.Actors[actor.Name];
            command.Parameters.Add("@name", SqlDbType.NVarChar, 100).Value = product.Normalize(actor.Name);
            command.Parameters.Add("@active", SqlDbType.Bit).Value = actor.Active;
            using var rows = command.ExecuteReader();
            Check.That(rows.Read(), "SeedActorChanged");
            var permissions = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                if (!rows.IsDBNull(0))
                {
                    Check.That(rows.GetBoolean(1) && permissions.Add(rows.GetString(0)), "SeedActorGrantChanged");
                }
            }
            while (rows.Read());
            Check.That(permissions.SetEquals(actor.Permissions), "SeedActorGrantChanged");
        }

        foreach (var (key, table, idColumn, code) in CatalogRows(integration: true))
        {
            using var command = NativeSqlAdmission.Command(connection,
                $"SELECT COUNT(*) FROM dbo.{table} WHERE {idColumn}=@id AND Code=@code AND IsActive=1;");
            command.Parameters.Add("@id", SqlDbType.Int).Value = proof.Catalog[key];
            command.Parameters.Add("@code", SqlDbType.NVarChar, 32).Value = code;
            Check.That(Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1, "SeedCatalogChanged");
        }
    }

    private static IEnumerable<(string Key, string Table, string Id, string Code)> CatalogRows(bool integration)
    {
        yield return ("customerId", "Customers", "CustomerId", "DEV-CUST");
        yield return ("warehouseId", "Warehouses", "WarehouseId", "DEV-WH");
        yield return ("employeeId", "Employees", "EmployeeId", "DEV-EMP");
        yield return ("productId", "Products", "ProductId", "DEV-PROD");
        if (integration)
        {
            yield return ("fractionalWarehouseAId", "Warehouses", "WarehouseId", "DEV-WH-A");
            yield return ("fractionalWarehouseBId", "Warehouses", "WarehouseId", "DEV-WH-B");
        }
    }

    internal static SeedProof Seed(SqlConnection connection, NativeConfig config, FixtureCatalog fixture, string fixturePath,
        string grantsRoot, ProductSecurity product, string runtimeLogin, string migrationLogin, string? oracleLogin)
    {
        var secrets = JsonSerializer.Deserialize<Dictionary<string, string>>(PrivateFile.Read(config.ActorPasswordFile));
        Check.That(secrets != null && secrets.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(fixture.Actors.Select(a => a.Name)),
            "SyntheticActorCredentialsInvalid");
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
                DECLARE @ids TABLE(Id int NOT NULL);
                INSERT dbo.Users (Username,NormalizedUsername,DisplayName,Source,PasswordHash,PasswordSalt,PasswordAlgorithm,IsActive)
                OUTPUT INSERTED.UserId INTO @ids(Id) VALUES (@name,@normalized,@name,N'Local',@hash,N'',@algorithm,@active);
                SELECT Id FROM @ids;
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

        return CatalogRows(integration).ToDictionary(row => row.Key,
            row => NewId(row.Table, row.Id, row.Code, "Synthetic " + row.Code), StringComparer.Ordinal);
    }
}
