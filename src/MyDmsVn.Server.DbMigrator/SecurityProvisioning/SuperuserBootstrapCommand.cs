using System;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Data.SqlClient;
using MyDmsVn.Server.Infrastructure.Identity;
using MyDmsVn.Server.Infrastructure.Operations;

namespace MyDmsVn.Server.DbMigrator.SecurityProvisioning;

public static class SuperuserBootstrapCommand
{
    public static int Run(
        string[] arguments,
        SqlConnectionConfigurationLoader configurationLoader,
        IProvisioningSecretReader secretReader,
        TextWriter output,
        TextWriter error,
        DateTime utcNow) =>
        Run(
            arguments,
            configurationLoader,
            new SuperuserConfigurationLoader(),
            secretReader,
            Console.In,
            output,
            error,
            utcNow,
            SqlTargetSession.Open);

    internal static int Run(
        string[] arguments,
        SqlConnectionConfigurationLoader configurationLoader,
        SuperuserConfigurationLoader superuserLoader,
        IProvisioningSecretReader secretReader,
        TextReader input,
        TextWriter output,
        TextWriter error,
        DateTime utcNow,
        Func<SqlConnectionStringBuilder, ITargetSession> openTarget)
    {
        try
        {
            var (server, database) = ParseTarget(arguments);
            var configuration = configurationLoader.LoadMigrationForBootstrap();
            var builder = new SqlConnectionStringBuilder(configuration.ConnectionString)
            {
                // Keep the verified physical session through confirmation and enrollment.
                Pooling = false,
                ConnectRetryCount = 0,
            };
            if (!string.Equals(builder.InitialCatalog, database, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The selected database does not match the maintenance connection catalog.");
            }

            if (!string.IsNullOrEmpty(builder.AttachDBFilename) || builder.UserInstance)
            {
                throw new InvalidOperationException("Bootstrap requires an existing database and refuses attached databases or user instances.");
            }

            var username = superuserLoader.Load();
            if (username.Any(char.IsControl))
            {
                throw new InvalidOperationException("The configured superuser name contains an invalid control character.");
            }
            if (!secretReader.IsInteractive)
            {
                throw new InvalidOperationException("Interactive masked input is required for enrollment.");
            }

            output.WriteLine("Migration connection source: " + configuration.Source);
            using var session = VerifyTarget(builder, server, database, openTarget);
            var confirmation = server + " / " + database;
            output.WriteLine("Verified SQL target: " + confirmation);
            output.WriteLine("Configured superuser: " + username);
            output.Write("Type the verified SQL target to confirm: ");
            if (!string.Equals(input.ReadLine(), confirmation, StringComparison.Ordinal))
            {
                output.WriteLine("Bootstrap cancelled; no changes were made.");
                return 1;
            }

            string password;
            try
            {
                password = secretReader.ReadSecret("New superuser password: ", output);
            }
            catch (OperationCanceledException)
            {
                output.WriteLine("Bootstrap cancelled; no changes were made.");
                return 1;
            }

            var userId = session.Bootstrap(username, password, utcNow);
            output.WriteLine("Superuser bootstrap completed for user ID " + userId + ".");
            return 0;
        }
        catch (SqlException)
        {
            error.WriteLine("SecurityBootstrap.Failed: database operation failed; details are omitted.");
            return 2;
        }
        catch (Exception exception) when (
            exception is ArgumentException ||
            exception is InvalidOperationException ||
            exception is OperationalConfigurationException ||
            exception is DatabaseMigrationAuthorizationException)
        {
            error.WriteLine("SecurityBootstrap.Failed: " + exception.Message);
            return 2;
        }
    }

    private static ITargetSession VerifyTarget(
        SqlConnectionStringBuilder builder,
        string server,
        string database,
        Func<SqlConnectionStringBuilder, ITargetSession> openTarget)
    {
        ITargetSession? session = null;
        var verified = false;
        try
        {
            (string? Server, string? Database) actual;
            try
            {
                session = openTarget(builder);
                actual = session.ReadIdentity();
            }
            catch (Exception exception) when (
                exception is SqlException ||
                exception is ArgumentException ||
                exception is InvalidOperationException)
            {
                throw new InvalidOperationException("The SQL instance and database identity could not be verified. Check connectivity and the maintenance configuration.");
            }

            if (string.IsNullOrWhiteSpace(actual.Server) || string.IsNullOrWhiteSpace(actual.Database))
            {
                throw new InvalidOperationException("The SQL instance and database identity could not be verified.");
            }

            if (!string.Equals(actual.Server, server, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(actual.Database, database, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The connected SQL instance or database differs from the selected target. Verify SERVERPROPERTY('ServerName') and DB_NAME().");
            }

            verified = true;
            return session;
        }
        finally
        {
            if (!verified)
            {
                session?.Dispose();
            }
        }
    }

    private static (string Server, string Database) ParseTarget(string[] arguments)
    {
        if (arguments == null || arguments.Length != 4 ||
            !string.Equals(arguments[0], "--server", StringComparison.Ordinal) ||
            !IsTargetName(arguments[1]) ||
            !string.Equals(arguments[2], "--target", StringComparison.Ordinal) ||
            !IsTargetName(arguments[3]))
        {
            throw new ArgumentException("Usage: security bootstrap-superuser --server <instance-name> --target <database-name>");
        }

        return (arguments[1].Trim(), arguments[3].Trim());
    }

    private static bool IsTargetName(string value) =>
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    internal interface ITargetSession : IDisposable
    {
        (string? Server, string? Database) ReadIdentity();

        int Bootstrap(string username, string password, DateTime utcNow);
    }

    private sealed class SqlTargetSession : ITargetSession
    {
        private readonly SqlConnection _connection;

        private SqlTargetSession(SqlConnection connection) => _connection = connection;

        public static SqlTargetSession Open(SqlConnectionStringBuilder builder)
        {
            var connection = new SqlConnection(builder.ConnectionString);
            try
            {
                connection.Open();
                return new SqlTargetSession(connection);
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        public (string? Server, string? Database) ReadIdentity()
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')), DB_NAME();";
            using var reader = command.ExecuteReader();
            if (!reader.Read() || reader.IsDBNull(0) || reader.IsDBNull(1))
            {
                return (null, null);
            }

            return (reader.GetString(0), reader.GetString(1));
        }

        public int Bootstrap(string username, string password, DateTime utcNow) =>
            new SuperuserBootstrapEngine(new BcryptPasswordHasher())
                .BootstrapOnOpenConnectionAsync(
                    _connection, username, username, password, utcNow, CancellationToken.None)
                .GetAwaiter()
                .GetResult();

        public void Dispose() => _connection.Dispose();
    }
}
