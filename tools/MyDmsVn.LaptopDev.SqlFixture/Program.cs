using System;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace MyDmsVn.LaptopDev.SqlFixture;

internal static class Program
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record MigrationProof(int Target, string Source, string DualJournalSha256);

    private static int Main(string[] args)
    {
        try
        {
            Check.That(OperatingSystem.IsWindows() && Environment.Is64BitProcess && args.Length == 9 &&
                args[0] == "LaptopNative", "NativeFixtureArgumentsRequired");
            var action = args[1];
            Check.That(action is "Inspect" or "Create" or "Migrate" or "Seed" or "Verify" or "AdmitRuntime" or "ObserveSale" or "ValidateRuntimeConnection",
                "NativeFixtureActionRequired");
            var config = NativeConfig.Read(args[2]);
            Check.That(config.BackendSourceSha == args[6] && config.ToolsSha == args[7], "ConfigPinMismatch");
            var fixture = FixtureCatalog.Read(args[3], config);
            var admission = new NativeSqlAdmission(config);
            var runtime = admission.ConnectionSettings(config.SqlConnectionStringFile);
            if (action == "ValidateRuntimeConnection")
            {
                Console.WriteLine(JsonSerializer.Serialize(new { status = "VALIDATED", sqlTlsMode = config.TlsMode }, Json));
                return 0;
            }
            var product = new ProductSecurity(args[4]);
            var oracle = fixture.OracleTables.Length == 0 ? null : admission.ConnectionSettings(config.OracleConnectionStringFile);
            if (oracle != null)
            {
                NativeSqlAdmission.CheckPeers(runtime, oracle);
            }

            object result = action switch
            {
                "Create" => Create(config, admission, runtime, oracle, args[5]),
                "Migrate" => Migrate(config, admission, runtime, oracle, args[5], args[8]),
                "Seed" => Seed(config, fixture, admission, product, runtime, oracle, args[3], args[5]),
                "Inspect" => Inspect(config, admission, product, runtime),
                "ObserveSale" => ObserveSale(admission, config, fixture, oracle, args[8]),
                _ => Verify(config, fixture, admission, product, runtime, oracle, args[3], verifyBothJournals: action == "Verify")
            };
            Console.WriteLine(JsonSerializer.Serialize(result, Json));
            return 0;
        }
        catch (FixtureRefusal refusal)
        {
            Console.Error.WriteLine("LaptopNative." + refusal.Message);
        }
        catch (SqlException sql)
        {
            // SQL and transport exceptions can include credentials, paths and SQL text.
            Console.Error.WriteLine("LaptopNative.SqlError" + Math.Abs((long)sql.Number).ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception error) when (error is FileNotFoundException or MissingMemberException or TypeLoadException)
        {
            Console.Error.WriteLine("LaptopNative.PinnedProductApiUnsupported");
        }
        catch (Exception)
        {
            Console.Error.WriteLine("LaptopNative.SqlFixtureFailed");
        }
        return 1;
    }

    private static object ObserveSale(NativeSqlAdmission admission, NativeConfig config, FixtureCatalog fixture,
        SqlConnectionStringBuilder? oracle, string saleId)
    {
        Check.That(long.TryParse(saleId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 &&
            config.Purpose == "Integration" && oracle != null, "SmokeSaleIdentityRequired");
        using var connection = admission.Open(oracle!, out _);
        NativeSqlAdmission.AssertOracle(connection, fixture.OracleTables);
        using var command = NativeSqlAdmission.Command(connection, """
            SELECT COUNT(*) FROM dbo.SalesReceipts s
            JOIN dbo.SalesReceiptLines l ON l.SaleId=s.SaleId
            WHERE s.SaleId=@id AND s.Status='Draft' AND s.PostedAtUtc IS NULL
            AND l.[LineNo]=1 AND l.Qty=1.25 AND l.UnitPrice=2 AND l.IsGift=0;
            """);
        command.Parameters.Add("@id", SqlDbType.BigInt).Value = id;
        var matches = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        Check.That(matches == 1, "OracleSaleMismatch");
        return new { status = "OBSERVED", matchingRows = matches };
    }

    private static object Create(NativeConfig config, NativeSqlAdmission admission, SqlConnectionStringBuilder runtime,
        SqlConnectionStringBuilder? oracle, string migratorRoot)
    {
        var migration = admission.ConnectionSettings(config.MigrationConnectionStringFile);
        AssertPeers(runtime, migration, oracle);
        if (migration.TrustServerCertificate)
        {
            RequireLoopbackMigrator(Path.Combine(migratorRoot, "MyDmsVn.Server.FluentMigrator.Cli.dll"), config.Purpose);
        }
        var admin = admission.ConnectionSettings(config.ProvisioningConnectionStringFile, admin: true);
        using var master = admission.Open(admin, out var identity);
        Check.That(admin.DataSource.Equals(runtime.DataSource, StringComparison.OrdinalIgnoreCase) &&
            !new[] { runtime.UserID, migration.UserID, oracle?.UserID }.Contains(identity.Login, StringComparer.OrdinalIgnoreCase),
            "ProvisioningPrincipalOverlap");
        NativeSqlAdmission.Lock(master, create: true, config.ExpectedSqlDatabaseName);
        using var existing = NativeSqlAdmission.Command(master, "SELECT DB_ID(@db);");
        existing.Parameters.Add("@db", SqlDbType.NVarChar, 128).Value = config.ExpectedSqlDatabaseName;
        Check.That(existing.ExecuteScalar() is DBNull, "DatabaseNameAlreadyUsed");
        var users = oracle == null ? new[] { runtime, migration } : new[] { runtime, migration, oracle };
        foreach (var principal in users)
        {
            CheckExistingLogin(admission, principal, principal == migration);
        }

        var name = NativeSqlAdmission.Identifier(config.ExpectedSqlDatabaseName);
        NativeSqlAdmission.Execute(master, $"CREATE DATABASE {name} COLLATE SQL_Latin1_General_CP1_CI_AS;");
        NativeSqlAdmission.Execute(master, $"ALTER DATABASE {name} SET COMPATIBILITY_LEVEL = 140;");
        var target = new SqlConnectionStringBuilder(admin.ConnectionString) { InitialCatalog = config.ExpectedSqlDatabaseName };
        using var database = admission.Open(target, out var info);
        using var user = WindowsIdentity.GetCurrent();
        var owner = new Ownership(config.FixtureId, config.Purpose, config.FixtureProfile, config.BackendSourceSha,
            user.User!.Value, info.Id, info.Created, config.TlsMode);
        using var transaction = database.BeginTransaction();
        foreach (var login in users)
        {
            var identifier = NativeSqlAdmission.Identifier(login.UserID);
            NativeSqlAdmission.Execute(database, $"CREATE USER {identifier} FOR LOGIN {identifier};", transaction);
        }
        NativeSqlAdmission.Execute(database, "GRANT CONTROL TO " + NativeSqlAdmission.Identifier(migration.UserID) + ";", transaction);
        NativeSqlAdmission.Execute(database, "GRANT VIEW DEFINITION TO " + NativeSqlAdmission.Identifier(runtime.UserID) + ";", transaction);
        NativeSqlAdmission.AddProperty(database, NativeSqlAdmission.OwnerProperty, JsonSerializer.Serialize(owner, Json), transaction);
        transaction.Commit();
        return Summary("CREATED", info, owner, null, null);
    }

    private static void CheckExistingLogin(NativeSqlAdmission admission, SqlConnectionStringBuilder login, bool migration)
    {
        var master = new SqlConnectionStringBuilder(login.ConnectionString) { InitialCatalog = "master" };
        using var connection = admission.Open(master, out var info);
        Check.That(info.Login.Equals(login.UserID, StringComparison.OrdinalIgnoreCase) &&
            NativeSqlAdmission.Number(connection, """
                SELECT CASE WHEN ISNULL(IS_SRVROLEMEMBER('sysadmin'),1)<>0
                    OR EXISTS (SELECT 1 FROM sys.fn_my_permissions(NULL,'SERVER') WHERE permission_name NOT IN
                    (N'CONNECT SQL',N'VIEW ANY DATABASE',N'VIEW SERVER STATE',N'VIEW ANY DEFINITION'))
                    THEN 1 ELSE 0 END;
                """) == 0, "UnsafePreparedSqlLogin");
        var capabilities = NativeSqlAdmission.Number(connection, """
            SELECT ISNULL(HAS_PERMS_BY_NAME(NULL,NULL,'VIEW SERVER STATE'),0) +
                ISNULL(HAS_PERMS_BY_NAME(NULL,NULL,'VIEW ANY DEFINITION'),0);
            """);
        Check.That(migration ? capabilities == 2 : capabilities == 0, "Sql2017LoginVisibilityMismatch");
    }

    private static object Inspect(NativeConfig config, NativeSqlAdmission admission, ProductSecurity product,
        SqlConnectionStringBuilder runtime)
    {
        using var connection = admission.Open(runtime, out var info);
        NativeSqlAdmission.AssertRestricted(connection);
        var owner = admission.AdmitOwned(connection, info);
        var seed = NativeSqlAdmission.ReadProperty(connection, NativeSqlAdmission.SeedProperty);
        if (seed == null)
        {
            return Summary("OWNED", info, owner, null, null);
        }
        product.CheckSchema(runtime.ConnectionString, config.SchemaTarget);
        return Summary("SEEDED", info, owner, Epoch(connection), seed);
    }

    private static object Verify(NativeConfig config, FixtureCatalog fixture, NativeSqlAdmission admission,
        ProductSecurity product, SqlConnectionStringBuilder runtime, SqlConnectionStringBuilder? oracle, string fixturePath,
        bool verifyBothJournals)
    {
        using var connection = admission.Open(runtime, out var info);
        NativeSqlAdmission.AssertRestricted(connection);
        var owner = admission.AdmitOwned(connection, info);
        var seed = NativeSqlAdmission.ReadProperty(connection, NativeSqlAdmission.SeedProperty);
        Check.That(seed != null, "FixtureNotSeeded");
        var proof = JsonSerializer.Deserialize<SeedProof>(seed!, Json);
        Check.That(proof != null && proof.FixtureManifestSha256 == FixtureSeeder.Hash(fixturePath) &&
            proof.Actors.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(fixture.Actors.Select(a => a.Name)), "SeedProofMismatch");
        var officialProof = AssertExactJournal(connection, config);
        if (verifyBothJournals)
        {
            var migration = admission.ConnectionSettings(config.MigrationConnectionStringFile);
            AssertPeers(runtime, migration, oracle);
            using var maintenance = admission.Open(migration, out var observed);
            NativeSqlAdmission.AssertMigration(maintenance);
            Check.That(admission.AdmitOwned(maintenance, observed) == owner &&
                DualJournalDigest(maintenance, config.SchemaTarget) == officialProof.DualJournalSha256, "DualJournalProofChanged");
        }
        product.CheckRuntime(runtime.ConnectionString, config.SchemaTarget, fixture.Owner);
        if (config.Purpose == "Integration")
        {
            FixtureSeeder.VerifyIntegrationRows(connection, fixture, proof!, product);
        }
        if (oracle != null)
        {
            using var observer = admission.Open(oracle, out var observed);
            Check.That(observed.Id == info.Id && observed.Created == info.Created &&
                !string.Equals(observed.Login, info.Login, StringComparison.OrdinalIgnoreCase), "OracleIdentityMismatch");
            NativeSqlAdmission.AssertOracle(observer, fixture.OracleTables);
        }
        return new { status = "VERIFIED", sql = Summary("VERIFIED", info, owner, Epoch(connection), seed), fixture,
            actors = proof!.Actors, catalog = proof.Catalog, dualJournalSha256 = officialProof.DualJournalSha256 };
    }

    private static object Seed(NativeConfig config, FixtureCatalog fixture, NativeSqlAdmission admission,
        ProductSecurity product, SqlConnectionStringBuilder runtime, SqlConnectionStringBuilder? oracle,
        string fixturePath, string grantsRoot)
    {
        var migration = admission.ConnectionSettings(config.MigrationConnectionStringFile);
        AssertPeers(runtime, migration, oracle);
        using (var connection = admission.Open(migration, out var info))
        {
            NativeSqlAdmission.AssertMigration(connection);
            NativeSqlAdmission.Lock(connection);
            _ = admission.AdmitOwned(connection, info);
            if (oracle != null)
            {
                using var reader = admission.Open(oracle, out _);
                NativeSqlAdmission.AssertOracle(reader, Array.Empty<string>());
            }
            using (var restricted = admission.Open(runtime, out _))
            {
                NativeSqlAdmission.AssertRestricted(restricted);
            }
            var officialProof = AssertExactJournal(connection, config);
            Check.That(officialProof.Source == config.BackendSourceSha &&
                DualJournalDigest(connection, config.SchemaTarget) == officialProof.DualJournalSha256, "DualJournalProofChanged");
            product.CheckSchema(migration.ConnectionString, config.SchemaTarget);
            _ = FixtureSeeder.Seed(connection, config, fixture, fixturePath, grantsRoot, product,
                runtime.UserID, migration.UserID, oracle?.UserID);
        }
        return Verify(config, fixture, admission, product, runtime, oracle, fixturePath, verifyBothJournals: true);
    }

    private static object Migrate(NativeConfig config, NativeSqlAdmission admission, SqlConnectionStringBuilder runtime,
        SqlConnectionStringBuilder? oracle, string migratorRoot, string targetString)
    {
        Check.That(int.TryParse(targetString, NumberStyles.None, CultureInfo.InvariantCulture, out int target) &&
            (target == config.SchemaTarget || (config.Purpose == "Development" && target is 20 or 21 or 22)),
            "NativeMigrationTargetUnsupported");
        var backup = config.BackupPath;
        Check.That(config.MaintenanceAcknowledgement == "approved-maintenance-and-verified-backup" &&
            backup != null && Regex.IsMatch(backup, @"\A[A-Za-z]:\\[^:<>|?*\r\n]+\.bak\z", RegexOptions.IgnoreCase) &&
            backup.Length <= 240, "ExplicitBackupAcknowledgementRequired");
        var migration = admission.ConnectionSettings(config.MigrationConnectionStringFile);
        AssertPeers(runtime, migration, oracle);
        var verifier = admission.ConnectionSettings(config.BackupVerificationConnectionStringFile, admin: true);
        string dll = Path.Combine(migratorRoot, "MyDmsVn.Server.FluentMigrator.Cli.dll");
        Check.That(File.Exists(dll), "PinnedMigratorRequired");
        if (migration.TrustServerCertificate)
        {
            RequireLoopbackMigrator(dll, config.Purpose);
        }
        DatabaseIdentity info;
        Ownership owner;
        using (var database = admission.Open(migration, out info))
        {
            NativeSqlAdmission.AssertMigration(database, maintenance: true);
            NativeSqlAdmission.Lock(database);
            owner = admission.AdmitOwned(database, info);
            using var verify = admission.Open(verifier, out var observed);
            Check.That(verifier.DataSource.Equals(migration.DataSource, StringComparison.OrdinalIgnoreCase) &&
                !new[] { runtime.UserID, migration.UserID, oracle?.UserID }.Contains(observed.Login, StringComparer.OrdinalIgnoreCase),
                "BackupVerifierOverlap");
            Check.That(NativeSqlAdmission.Number(verify, """
                SELECT CASE WHEN ISNULL(HAS_PERMS_BY_NAME(NULL,NULL,'CREATE ANY DATABASE'),0)=1
                    OR ISNULL(HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','CREATE DATABASE'),0)=1 THEN 1 ELSE 0 END;
                """) == 1, "BackupVerifierPermissionRequired");
            using (var exists = BackupCommand(database, """
                SELECT CASE WHEN file_exists=0 AND file_is_a_directory=0 AND parent_directory_exists=1 THEN 1 ELSE 0 END
                FROM sys.dm_os_file_exists(@file);
                """, backup!))
            {
                Check.That(exists.ExecuteScalar() is int status && status == 1, "BackupFileAlreadyExistsOrUnavailable");
            }
            var name = NativeSqlAdmission.Identifier(info.Database);
            using (var write = BackupCommand(database, $"BACKUP DATABASE {name} TO DISK=@file WITH COPY_ONLY,CHECKSUM,NOINIT,NOFORMAT;", backup!))
            {
                write.ExecuteNonQuery();
            }
            using var read = BackupCommand(verify, "RESTORE VERIFYONLY FROM DISK=@file WITH FILE=1,CHECKSUM;", backup!);
            read.ExecuteNonQuery();
        }

        // The official tool must see a drained target. The orchestrator holds the local
        // operation lock, and the official CLI takes the server-side schema migration lock.
        RunMigration(dll, target, migration, config, owner.OriginalSource);
        using (var database = admission.Open(migration, out var after))
        {
            NativeSqlAdmission.AssertMigration(database, maintenance: true);
            NativeSqlAdmission.Lock(database);
            Check.That(admission.AdmitOwned(database, after) == owner && after.Id == info.Id, "DatabaseChangedDuringMigration");
            string proof = JsonSerializer.Serialize(new MigrationProof(target, config.BackendSourceSha, DualJournalDigest(database, target)), Json);
            if (NativeSqlAdmission.ReadProperty(database, NativeSqlAdmission.ProofProperty) == null)
            {
                NativeSqlAdmission.AddProperty(database, NativeSqlAdmission.ProofProperty, proof);
            }
            else
            {
                using var update = NativeSqlAdmission.Command(database, "EXEC sys.sp_updateextendedproperty @name=@name,@value=@value;");
                update.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = NativeSqlAdmission.ProofProperty;
                update.Parameters.Add("@value", SqlDbType.NVarChar, 3750).Value = proof;
                update.ExecuteNonQuery();
            }
        }
        return Summary("MIGRATED", info, owner, null, null);
    }

    private static SqlCommand BackupCommand(SqlConnection connection, string sql, string path)
    {
        var command = NativeSqlAdmission.Command(connection, sql, timeout: 120);
        command.Parameters.Add("@file", SqlDbType.NVarChar, 260).Value = path;
        return command;
    }

    private static ProcessStartInfo MigrationProcess(string dll)
    {
        var dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        var info = new ProcessStartInfo(dotnet)
        {
            WorkingDirectory = Path.GetDirectoryName(dll)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        foreach (string key in info.Environment.Keys.ToArray())
        {
            if (key.StartsWith("VPS07B_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("MYDMSVN_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase))
            {
                info.Environment.Remove(key);
            }
        }
        info.ArgumentList.Add(dll);
        return info;
    }

    private static void RequireLoopbackMigrator(string dll, string purpose)
    {
        Check.That(File.Exists(dll), "PinnedMigratorRequired");
        var probe = MigrationProcess(dll);
        bool development = purpose == "Development";
        probe.ArgumentList.Add(development ? "--describe-laptop-native-development-loopback-sql" : "--describe-laptop-native-loopback-sql");
        string expected = development ? "LaptopNative.DevelopmentEncryptedLoopbackSql.v1" : "LaptopNative.EncryptedLoopbackSql.v1";
        using var child = Process.Start(probe)!;
        var response = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        if (!child.WaitForExit(10_000))
        {
            child.Kill(entireProcessTree: true);
            throw new FixtureRefusal("PinnedMigratorCapabilityTimedOut");
        }
        _ = errors.GetAwaiter().GetResult();
        Check.That(child.ExitCode == 0 && response.GetAwaiter().GetResult().Trim() == expected,
            "PinnedMigratorRequiresVerifiedSqlTls");
    }

    private static void RunMigration(string dll, int target, SqlConnectionStringBuilder connection, NativeConfig config, string originalSource)
    {
        var info = MigrationProcess(dll);
        info.ArgumentList.Add("migrate");
        info.ArgumentList.Add("schema" + target.ToString(CultureInfo.InvariantCulture));
        info.Environment["VPS07B_SQL_CONNECTION_STRING"] = connection.ConnectionString;
        info.Environment["VPS07B_OPERATOR_APPROVAL"] = "approved-maintenance-and-verified-backup";
        if (connection.TrustServerCertificate)
        {
            info.Environment["VPS07B_LAPTOP_NATIVE_SQL_TLS"] = "EncryptedLoopback";
            info.Environment["VPS07B_LAPTOP_NATIVE_FIXTURE_ID"] = config.FixtureId;
            info.Environment["VPS07B_LAPTOP_NATIVE_SOURCE_SHA"] = originalSource;
            info.Environment["VPS07B_LAPTOP_NATIVE_SQL_SERVER"] = config.ExpectedSqlServerName;
            info.Environment["VPS07B_LAPTOP_NATIVE_PURPOSE"] = config.Purpose;
        }
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(360_000))
        {
            process.Kill(entireProcessTree: true);
            throw new FixtureRefusal("PinnedMigrationTimedOut");
        }
        Check.That(process.ExitCode == 0 &&
            stdout.GetAwaiter().GetResult().Contains("VPS07B_SQL_VERIFIED: target=schema" + target + ";", StringComparison.Ordinal),
            "PinnedMigrationRefused");
        _ = stderr.GetAwaiter().GetResult();
    }

    private static void AssertPeers(SqlConnectionStringBuilder runtime, SqlConnectionStringBuilder migration,
        SqlConnectionStringBuilder? oracle)
    {
        NativeSqlAdmission.CheckPeers(oracle == null ? new[] { runtime, migration } : new[] { runtime, migration, oracle });
    }

    private static MigrationProof AssertExactJournal(SqlConnection connection, NativeConfig config)
    {
        var marker = NativeSqlAdmission.ReadProperty(connection, NativeSqlAdmission.ProofProperty);
        var proof = marker == null ? null : JsonSerializer.Deserialize<MigrationProof>(marker, Json);
        Check.That(proof != null && proof.Target == config.SchemaTarget && Regex.IsMatch(proof.Source, @"\A[a-f0-9]{40}\z") &&
            Regex.IsMatch(proof.DualJournalSha256, @"\A[a-f0-9]{64}\z") &&
            (config.Purpose == "Development" || proof.Source == config.BackendSourceSha) &&
            NativeSqlAdmission.Number(connection, "SELECT COUNT(*) FROM dbo.SchemaVersions;") == config.SchemaTarget,
            "ExactMigrationProofRequired");
        return proof!;
    }

    private static string DualJournalDigest(SqlConnection connection, int version)
    {
        Check.That(NativeSqlAdmission.ReadProperty(connection, "MyDmsVn.FluentMigratorBridge") == "vps07b-v1",
            "FluentMigratorBridgeMarkerRequired");
        using var query = NativeSqlAdmission.Command(connection, """
            SELECT ScriptName FROM dbo.SchemaVersions ORDER BY Id;
            SELECT Version,Description,AppliedOn FROM dbo.FluentMigratorVersionInfo ORDER BY Version;
            """);
        using var rows = query.ExecuteReader();
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        const string prefix = "MyDmsVn.Server.DbMigrator.Scripts.";
        var scripts = new string[version];
        for (var index = 0; index < version; index++)
        {
            Check.That(rows.Read(), "LegacyJournalCountMismatch");
            var script = rows.GetString(0);
            Check.That(script.StartsWith(prefix, StringComparison.Ordinal), "LegacyJournalNameMismatch");
            scripts[index] = script[prefix.Length..];
            writer.Write(script);
        }
        Check.That(!rows.Read() && rows.NextResult(), "LegacyJournalCountMismatch");
        for (var index = 0; index < version; index++)
        {
            Check.That(rows.Read() && rows.GetInt64(0) == index + 1 && !rows.IsDBNull(1) &&
                rows.GetString(1) == scripts[index] && !rows.IsDBNull(2), "FluentMigratorJournalMismatch");
            writer.Write(rows.GetDateTime(2).Ticks);
        }
        Check.That(!rows.Read(), "FluentMigratorJournalMismatch");
        writer.Flush();
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes.ToArray()));
    }

    private static string Epoch(SqlConnection database)
    {
        using var command = NativeSqlAdmission.Command(database, "SELECT DeploymentEpoch FROM dbo.WebDeploymentState WHERE Id=1;");
        Check.That(command.ExecuteScalar() is Guid guid && guid != Guid.Empty, "DeploymentEpochRequired");
        return ((Guid)command.ExecuteScalar()!).ToString("D");
    }

    private static object Summary(string status, DatabaseIdentity info, Ownership owner, string? epoch, string? seed) => new
    {
        status, info.ProductVersion, info.Edition, info.Id, info.Created, info.Collation, info.Compatibility,
        fixtureId = owner.Id, owner.OriginalProfile, owner.OriginalSource, epoch, sqlTlsMode = owner.SqlTlsMode ?? "Verified",
        seedSha256 = seed == null ? null : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed)))
    };
}
