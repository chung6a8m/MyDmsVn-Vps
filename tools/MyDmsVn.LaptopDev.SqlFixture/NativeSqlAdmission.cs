using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace MyDmsVn.LaptopDev.SqlFixture;

internal sealed record NativeConfig(int SchemaVersion, string ExecutionMode, string BackendSourceSha, string ToolsSha,
    string Purpose, string ExpectedSqlServerName, string ExpectedSqlDatabaseName, int ExpectedSqlProductMajorVersion,
    string ExpectedSqlEdition, string SqlConnectionStringFile, string? MigrationConnectionStringFile,
    string? OracleConnectionStringFile, string? ProvisioningConnectionStringFile, string? BackupVerificationConnectionStringFile,
    string? ActorPasswordFile,
    string FixtureProfile, string FixtureId, int SchemaTarget, string? BackupPath, string? MaintenanceAcknowledgement,
    string? SqlTlsMode)
{
    internal string TlsMode => SqlTlsMode ?? "Verified";

    internal static NativeConfig Read(string path)
    {
        var config = JsonSerializer.Deserialize<NativeConfig>(PrivateFile.Read(path), Program.Json);
        Check.That(config is { SchemaVersion: 1, ExecutionMode: "LaptopNative", ExpectedSqlProductMajorVersion: 14, ExpectedSqlEdition: "Developer" } &&
            IsSha(config.BackendSourceSha) && IsSha(config.ToolsSha) &&
            Regex.IsMatch(config.FixtureId, @"\A[a-f0-9]{32}\z", RegexOptions.CultureInvariant) &&
            !string.IsNullOrWhiteSpace(config.ExpectedSqlServerName), "NativeConfigInvalid");
        var expected = (config!.Purpose, config.SchemaTarget) switch
        {
            ("Development", 23) => ("MyDmsVn_LaptopDev_", "development-schema23"),
            ("Integration", 13) => ("MyDmsVn_LaptopIT_", "schema13-live"),
            ("Integration", 18) => ("MyDmsVn_LaptopIT_", "schema18-catalog"),
            ("Integration", 23) => ("MyDmsVn_LaptopIT_", "schema23-security"),
            _ => throw new FixtureRefusal("FixtureSelectionInvalid")
        };
        Check.That(config.ExpectedSqlDatabaseName == expected.Item1 + config.FixtureId &&
            config.FixtureProfile == expected.Item2, "DatabasePurposeMismatch");
        Check.That(config.TlsMode == "Verified" ||
            (config.TlsMode == "EncryptedLoopback" &&
             !string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase)),
            "SqlTlsPolicyScopeRefused");
        return config;
    }

    private static bool IsSha(string value) => Regex.IsMatch(value, @"\A[a-f0-9]{40}\z", RegexOptions.CultureInvariant);
}

internal static class PrivateFile
{
    internal static string Read(string? path)
    {
        Check.That(path != null && Path.IsPathFullyQualified(path) &&
            new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Fixed && File.Exists(path),
            "PrivateFileRequired");
        var file = new FileInfo(path!);
        NoReparse(file);
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User!;
        var acl = file.GetAccessControl();
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier));
        Check.That(acl.AreAccessRulesProtected && owner.Equals(acl.GetOwner(typeof(SecurityIdentifier))) &&
            rules.Count == 1 && rules[0] is FileSystemAccessRule rule && !rule.IsInherited &&
            owner.Equals(rule.IdentityReference) && rule.AccessControlType == AccessControlType.Allow &&
            rule.FileSystemRights == FileSystemRights.FullControl, "PrivateAclRequired");
        return File.ReadAllText(file.FullName).TrimEnd('\r', '\n');
    }

    private static void NoReparse(FileInfo file)
    {
        Check.That((file.Attributes & FileAttributes.ReparsePoint) == 0, "ReparsePointRefused");
        for (var dir = file.Directory; dir != null; dir = dir.Parent)
        {
            Check.That((dir.Attributes & FileAttributes.ReparsePoint) == 0, "ReparsePointRefused");
        }
    }
}

internal sealed record DatabaseIdentity(string Server, string Database, string ProductVersion, string Edition, int Id,
    string Created, string Collation, int Compatibility, string Login);

internal sealed record Ownership(string Id, string Purpose, string OriginalProfile, string OriginalSource,
    string OwnerSid, int DatabaseId, string Created, string? SqlTlsMode);

internal sealed class NativeSqlAdmission(NativeConfig config)
{
    internal const string OwnerProperty = "MyDmsVn.LaptopNative.Ownership.v1";
    internal const string SeedProperty = "MyDmsVn.LaptopNative.Seed.v1";
    internal const string ProofProperty = "MyDmsVn.LaptopNative.Migration.v1";
    private const string FixtureLock = "MyDmsVn.LaptopNative.Fixture.v1";

    internal SqlConnectionStringBuilder ConnectionSettings(string? path, bool admin = false)
    {
        var settings = new SqlConnectionStringBuilder(PrivateFile.Read(path));
        Check.That(settings.ShouldSerialize("Encrypt") && settings.Encrypt == SqlConnectionEncryptOption.Mandatory &&
            settings.ShouldSerialize("TrustServerCertificate") &&
            settings.ServerCertificate.Length == 0 && settings.HostNameInCertificate.Length == 0 &&
            settings.DataSource.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase) &&
            settings.DataSource.Length > 4 && !settings.DataSource.Contains("localdb", StringComparison.OrdinalIgnoreCase) &&
            settings.AttachDBFilename.Length == 0 && settings.FailoverPartner.Length == 0 &&
            settings.ApplicationIntent == ApplicationIntent.ReadWrite &&
            settings.InitialCatalog == (admin ? "master" : config.ExpectedSqlDatabaseName),
            "VerifiedSqlTlsAndCatalogRequired");
        Check.That(config.TlsMode == "EncryptedLoopback"
            ? settings.TrustServerCertificate && LoopbackEndpointPort(settings.DataSource) > 0
            : !settings.TrustServerCertificate,
            "SqlTlsPolicyScopeRefused");
        if (!admin)
        {
            Identifier(settings.UserID);
            Check.That(!settings.IntegratedSecurity && settings.Password.Length > 0 &&
                settings.Authentication is SqlAuthenticationMethod.NotSpecified or SqlAuthenticationMethod.SqlPassword,
                "DedicatedSqlLoginRequired");
        }
        settings.Pooling = false;
        settings.PersistSecurityInfo = false;
        settings.ConnectTimeout = 5;
        settings.ConnectRetryCount = 0;
        return settings;
    }

    internal SqlConnection Open(SqlConnectionStringBuilder settings, out DatabaseIdentity info)
    {
        var connection = new SqlConnection(settings.ConnectionString);
        try
        {
            connection.Open();
            using var command = Command(connection, """
                SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')), DB_NAME(),
                    CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion')), CONVERT(nvarchar(128),SERVERPROPERTY('Edition')),
                    CONVERT(int,DB_ID()), CONVERT(varchar(33),d.create_date,126), d.collation_name, d.compatibility_level, ORIGINAL_LOGIN(),
                    CONVERT(nvarchar(40),CONNECTIONPROPERTY('net_transport')), CONVERT(int,SERVERPROPERTY('ProductMajorVersion')),
                    CONVERT(int,SERVERPROPERTY('EngineEdition')), d.is_read_only, d.state,
                    CONVERT(nvarchar(48),CONNECTIONPROPERTY('client_net_address')),
                    CONVERT(nvarchar(48),CONNECTIONPROPERTY('local_net_address')),
                    CONVERT(int,CONNECTIONPROPERTY('local_tcp_port'))
                FROM sys.databases d WHERE d.database_id=DB_ID();
                """);
            using var row = command.ExecuteReader();
            Check.That(row.Read(), "SqlIdentityUnavailable");
            info = new DatabaseIdentity(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
                row.GetInt32(4), row.GetString(5), row.GetString(6), row.GetByte(7), row.GetString(8));
            Check.That(string.Equals(info.Server, config.ExpectedSqlServerName, StringComparison.OrdinalIgnoreCase) &&
                info.Database == settings.InitialCatalog && row.GetString(9) == "TCP" &&
                (!settings.TrustServerCertificate ||
                    (LoopbackAddress(row, 14) && LoopbackAddress(row, 15) && !row.IsDBNull(16) &&
                     row.GetInt32(16) == LoopbackEndpointPort(settings.DataSource))) &&
                (settings.UserID.Length == 0 || info.Login.Equals(settings.UserID, StringComparison.OrdinalIgnoreCase)) &&
                row.GetInt32(10) == config.ExpectedSqlProductMajorVersion && row.GetInt32(11) == 3 &&
                info.Edition.StartsWith(config.ExpectedSqlEdition + " Edition", StringComparison.Ordinal) &&
                (settings.InitialCatalog == "master" || (info.Id > 4 && info.Compatibility == 140 &&
                    info.Collation == "SQL_Latin1_General_CP1_CI_AS" && !row.GetBoolean(12) && row.GetByte(13) == 0)),
                "SqlIdentityOrEngineMismatch");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal static void CheckPeers(params SqlConnectionStringBuilder[] peers) =>
        Check.That(peers.Select(p => p.UserID).Distinct(StringComparer.OrdinalIgnoreCase).Count() == peers.Length &&
            peers.Select(p => p.DataSource).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1,
            "SqlPrincipalsOrEndpointsOverlap");

    internal Ownership AdmitOwned(SqlConnection connection, DatabaseIdentity info)
    {
        var value = ReadProperty(connection, OwnerProperty);
        Check.That(value != null, "UnownedDatabase");
        var marker = JsonSerializer.Deserialize<Ownership>(value!, Program.Json);
        using var user = WindowsIdentity.GetCurrent();
        Check.That(marker != null && marker.Id == config.FixtureId && marker.Purpose == config.Purpose &&
            marker.DatabaseId == info.Id && marker.Created == info.Created && marker.OwnerSid == user.User!.Value &&
            marker.OriginalProfile == config.FixtureProfile && (marker.SqlTlsMode ?? "Verified") == config.TlsMode &&
            (config.Purpose == "Development" || marker.OriginalSource == config.BackendSourceSha),
            "FixtureOwnershipMismatch");
        return marker!;
    }

    private static bool LoopbackAddress(SqlDataReader row, int column) =>
        !row.IsDBNull(column) && row.GetString(column) is "127.0.0.1" or "::1";

    private static int LoopbackEndpointPort(string dataSource)
    {
        var match = Regex.Match(dataSource, @"\Atcp:(?:127\.0\.0\.1|\[::1\]),([1-9][0-9]{0,4})\z",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        return match.Success && ushort.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            ? port : 0;
    }

    internal static void AssertMigration(SqlConnection connection, bool maintenance = false)
    {
        var status = Number(connection, """
            SELECT CASE WHEN ISNULL(IS_SRVROLEMEMBER('sysadmin'),1)=0
                AND USER_NAME()<>N'dbo'
                AND ISNULL(HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','CONTROL'),0)=1
                AND ISNULL(HAS_PERMS_BY_NAME(NULL,NULL,'ALTER ANY LOGIN'),0)=0
                AND ISNULL(HAS_PERMS_BY_NAME(NULL,NULL,'CONTROL SERVER'),0)=0
                AND ISNULL(HAS_PERMS_BY_NAME(NULL,NULL,'CREATE ANY DATABASE'),0)=0
                AND ISNULL(HAS_PERMS_BY_NAME(NULL,NULL,'VIEW SERVER STATE'),0)=1
                AND ISNULL(HAS_PERMS_BY_NAME(NULL,NULL,'VIEW ANY DEFINITION'),0)=1
                THEN CASE WHEN ISNULL(IS_ROLEMEMBER(N'db_owner'),1)=0 THEN 1
                          WHEN EXISTS(SELECT 1 FROM sys.databases WHERE database_id=DB_ID() AND user_access=2) THEN 2
                          ELSE 0 END
                ELSE 0 END;
            """);
        Check.That(status == 1 || (status == 2 && maintenance), "DedicatedMigrationGrantsRequired");
    }

    internal static void AssertRestricted(SqlConnection connection)
    {
        Check.That(Number(connection, """
            SELECT CASE WHEN ISNULL(IS_SRVROLEMEMBER('sysadmin'),1)<>0 OR USER_NAME() IN(N'dbo',N'guest')
                OR EXISTS (SELECT 1 FROM sys.fn_my_permissions(NULL,'SERVER')
                   WHERE permission_name NOT IN(N'CONNECT SQL',N'VIEW ANY DATABASE'))
                OR EXISTS (SELECT 1 FROM sys.database_role_members rm
                    JOIN sys.database_principals r ON r.principal_id=rm.role_principal_id
                    WHERE r.is_fixed_role=1 AND IS_ROLEMEMBER(r.name)=1)
                OR EXISTS (SELECT 1 FROM sys.fn_my_permissions(NULL,'DATABASE') WHERE
                    permission_name NOT IN(N'CONNECT',N'VIEW DEFINITION',N'VIEW ANY COLUMN MASTER KEY DEFINITION',
                       N'VIEW ANY COLUMN ENCRYPTION KEY DEFINITION'))
                OR EXISTS (SELECT 1 FROM sys.schemas s CROSS APPLY sys.fn_my_permissions(QUOTENAME(s.name),'SCHEMA') p
                    WHERE p.permission_name NOT IN(N'VIEW DEFINITION'))
                OR EXISTS (SELECT 1 FROM sys.database_permissions p JOIN sys.user_token t ON t.principal_id=p.grantee_principal_id
                    WHERE p.state='W' OR (p.class_desc='DATABASE_PRINCIPAL' AND p.state='G'))
                OR EXISTS (SELECT 1 FROM sys.server_permissions p JOIN sys.login_token t ON t.principal_id=p.grantee_principal_id
                    WHERE p.state='W' OR (p.state='G' AND p.permission_name IN(N'IMPERSONATE',N'TAKE OWNERSHIP',N'ALTER',N'CONTROL')))
                OR EXISTS (SELECT 1 FROM sys.database_permissions p
                    WHERE p.grantee_principal_id=DATABASE_PRINCIPAL_ID(N'public') AND p.state IN(N'G',N'W')
                    AND (p.class=3 OR (p.class=1 AND OBJECTPROPERTY(p.major_id,N'IsMSShipped')=0)
                         OR (p.class=0 AND p.permission_name NOT IN(N'CONNECT',N'VIEW ANY COLUMN ENCRYPTION KEY DEFINITION',
                                                                   N'VIEW ANY COLUMN MASTER KEY DEFINITION'))))
                THEN 1 ELSE 0 END;
            """) == 0, "SqlPrincipalOverprivileged");
    }

    internal static void AssertOracle(SqlConnection connection, string[] tables)
    {
        AssertRestricted(connection);
        using var command = Command(connection, """
            SELECT OBJECT_SCHEMA_NAME(o.object_id), o.name, p.permission_name
            FROM sys.objects o CROSS APPLY sys.fn_my_permissions(
                QUOTENAME(OBJECT_SCHEMA_NAME(o.object_id))+N'.'+QUOTENAME(o.name), N'OBJECT') p
            WHERE o.is_ms_shipped=0 AND o.parent_object_id=0;
            """);
        using var rows = command.ExecuteReader();
        var actual = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read())
        {
            var permission = rows.GetString(2);
            if (permission == "VIEW DEFINITION" || permission == "REFERENCES")
            {
                Check.That(permission == "VIEW DEFINITION", "OracleNotSelectOnly");
                continue;
            }
            Check.That(rows.GetString(0) == "dbo" && permission == "SELECT" &&
                tables.Contains(rows.GetString(1), StringComparer.Ordinal), "OracleNotSelectOnly");
            actual.Add(rows.GetString(1));
        }
        Check.That(actual.SetEquals(tables), "OracleSelectGrantsMissing");
        rows.Close();
        Check.That(Number(connection, """
            SELECT COUNT(*) FROM sys.database_permissions p
            JOIN sys.user_token t ON t.principal_id=p.grantee_principal_id
            JOIN sys.objects o ON p.class=1 AND p.major_id=o.object_id AND o.is_ms_shipped=0
            WHERE p.minor_id>0 AND p.state IN(N'G',N'W');
            """) == 0, "OracleColumnGrantRefused");
    }

    internal static void Lock(SqlConnection connection, bool create = false, string? target = null)
    {
        using var command = Command(connection, """
            DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@key, @LockMode=N'Exclusive',
                @LockOwner=N'Session', @LockTimeout=0;
            SELECT @r;
            """);
        command.Parameters.Add("@key", SqlDbType.NVarChar, 255).Value = FixtureLock + (create ? "." + target : "");
        Check.That(Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) >= 0, "FixtureBusy");
    }

    internal static string? ReadProperty(SqlConnection connection, string property, SqlTransaction? transaction = null)
    {
        using var command = Command(connection,
            "SELECT CONVERT(nvarchar(3750),value) FROM sys.extended_properties WHERE class=0 AND name=@name;", transaction);
        command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = property;
        return command.ExecuteScalar() as string;
    }

    internal static void AddProperty(SqlConnection connection, string property, string value, SqlTransaction? transaction = null)
    {
        using var command = Command(connection, "EXEC sys.sp_addextendedproperty @name=@name,@value=@value;", transaction);
        command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = property;
        command.Parameters.Add("@value", SqlDbType.NVarChar, 3750).Value = value;
        command.ExecuteNonQuery();
    }

    internal static string Identifier(string name)
    {
        Check.That(Regex.IsMatch(name, @"\A[A-Za-z][A-Za-z0-9_]{0,124}\z", RegexOptions.CultureInvariant) &&
            !string.Equals(name, "sa", StringComparison.OrdinalIgnoreCase), "UnsafeSqlIdentifier");
        return "[" + name + "]";
    }

    internal static SqlCommand Command(SqlConnection connection, string sql, SqlTransaction? transaction = null, int timeout = 30) =>
        new(sql, connection, transaction) { CommandTimeout = timeout };

    internal static void Execute(SqlConnection connection, string sql, SqlTransaction? transaction = null)
    {
        using var command = Command(connection, sql, transaction);
        command.ExecuteNonQuery();
    }

    internal static int Number(SqlConnection connection, string sql, SqlTransaction? transaction = null)
    {
        using var command = Command(connection, sql, transaction);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
