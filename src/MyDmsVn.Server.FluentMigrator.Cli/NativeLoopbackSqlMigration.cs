using System;
using System.Data;
using System.Globalization;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace MyDmsVn.Server.FluentMigrator.Cli;

internal sealed record NativeLoopbackSqlMigration(string FixtureId, string SourceSha, string ExpectedServer, int Port)
{
    internal const string DescribeArgument = "--describe-laptop-native-loopback-sql";
    internal const string Capability = "LaptopNative.EncryptedLoopbackSql.v1";

    internal static NativeLoopbackSqlMigration? Read(SqlConnectionStringBuilder connection, int target)
    {
        if (!connection.TrustServerCertificate)
            return null;
        if (Environment.GetEnvironmentVariable("VPS07B_LAPTOP_NATIVE_SQL_TLS") != "EncryptedLoopback")
            throw new Vps07bRefusal("Migration.VerifiedSqlTlsRequired");

        var fixture = Environment.GetEnvironmentVariable("VPS07B_LAPTOP_NATIVE_FIXTURE_ID") ?? "";
        var source = Environment.GetEnvironmentVariable("VPS07B_LAPTOP_NATIVE_SOURCE_SHA") ?? "";
        var server = Environment.GetEnvironmentVariable("VPS07B_LAPTOP_NATIVE_SQL_SERVER") ?? "";
        var endpoint = Regex.Match(connection.DataSource, @"\Atcp:(?:127\.0\.0\.1|\[::1\]),([1-9][0-9]{0,4})\z",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        if (!OperatingSystem.IsWindows() || target is not (13 or 18 or 23) ||
            !Regex.IsMatch(fixture, @"\A[a-f0-9]{32}\z") || !Regex.IsMatch(source, @"\A[a-f0-9]{40}\z") ||
            !Regex.IsMatch(server, @"\A[A-Za-z0-9][A-Za-z0-9_.\\-]{0,127}\z") ||
            !endpoint.Success || !ushort.TryParse(endpoint.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            connection.InitialCatalog != "MyDmsVn_LaptopIT_" + fixture ||
            connection.IntegratedSecurity || string.IsNullOrEmpty(connection.UserID) ||
            string.Equals(connection.UserID, "sa", StringComparison.OrdinalIgnoreCase) ||
            connection.AttachDBFilename.Length != 0 || connection.FailoverPartner.Length != 0 ||
            connection.ServerCertificate.Length != 0 || connection.HostNameInCertificate.Length != 0 ||
            connection.ApplicationIntent != ApplicationIntent.ReadWrite ||
            Environment.GetEnvironmentVariable("CI") == "true" || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
            throw new Vps07bRefusal("Migration.NativeLoopbackSqlScopeRefused");

        return new NativeLoopbackSqlMigration(fixture, source, server, port);
    }

    internal void AssertOwned(SqlConnection connection, int target)
    {
        if (!OperatingSystem.IsWindows())
            throw new Vps07bRefusal("Migration.NativeLoopbackSqlScopeRefused");

        using var identity = WindowsIdentity.GetCurrent();
        using var command = new SqlCommand("""
            SELECT COUNT(*)
            FROM sys.extended_properties p
            CROSS JOIN sys.databases d
            CROSS APPLY (SELECT CASE WHEN ISJSON(CONVERT(nvarchar(3750),p.value))=1
                THEN CONVERT(nvarchar(3750),p.value) ELSE N'{}' END AS marker) json
            WHERE p.class=0 AND p.name=N'MyDmsVn.LaptopNative.Ownership.v1'
              AND d.database_id=DB_ID() AND d.database_id>4
              AND DB_NAME()=@catalog AND UPPER(CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')))=UPPER(@server)
              AND CONVERT(int,SERVERPROPERTY('ProductMajorVersion'))=14
              AND CONVERT(nvarchar(128),SERVERPROPERTY('Edition')) LIKE N'Developer Edition%'
              AND CONVERT(nvarchar(48),CONNECTIONPROPERTY('net_transport'))=N'TCP'
              AND CONVERT(nvarchar(48),CONNECTIONPROPERTY('client_net_address')) IN(N'127.0.0.1',N'::1')
              AND CONVERT(nvarchar(48),CONNECTIONPROPERTY('local_net_address')) IN(N'127.0.0.1',N'::1')
              AND CONVERT(int,CONNECTIONPROPERTY('local_tcp_port'))=@port
              AND JSON_VALUE(json.marker,'$.id')=@fixture AND JSON_VALUE(json.marker,'$.purpose')=N'Integration'
              AND JSON_VALUE(json.marker,'$.originalSource')=@source AND JSON_VALUE(json.marker,'$.originalProfile')=@profile
              AND JSON_VALUE(json.marker,'$.sqlTlsMode')=N'EncryptedLoopback'
              AND JSON_VALUE(json.marker,'$.ownerSid')=@owner
              AND TRY_CONVERT(int,JSON_VALUE(json.marker,'$.databaseId'))=d.database_id
              AND JSON_VALUE(json.marker,'$.created')=CONVERT(varchar(33),d.create_date,126);
            """, connection) { CommandTimeout = 5 };
        command.Parameters.Add("@catalog", SqlDbType.NVarChar, 128).Value = "MyDmsVn_LaptopIT_" + FixtureId;
        command.Parameters.Add("@server", SqlDbType.NVarChar, 128).Value = ExpectedServer;
        command.Parameters.Add("@fixture", SqlDbType.NVarChar, 32).Value = FixtureId;
        command.Parameters.Add("@source", SqlDbType.NVarChar, 40).Value = SourceSha;
        command.Parameters.Add("@port", SqlDbType.Int).Value = Port;
        command.Parameters.Add("@owner", SqlDbType.NVarChar, 184).Value = identity.User!.Value;
        command.Parameters.Add("@profile", SqlDbType.NVarChar, 64).Value = target switch
        {
            13 => "schema13-live",
            18 => "schema18-catalog",
            _ => "schema23-security"
        };
        if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 1)
            throw new Vps07bRefusal("Migration.NativeLoopbackSqlOwnershipRefused");
    }
}
