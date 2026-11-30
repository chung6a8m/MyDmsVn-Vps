using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using MyDmsVn.Testing.Sql;
using Microsoft.Data.SqlClient;
using MyDmsVn.Server.DbMigrator;
using MyDmsVn.Server.Infrastructure.Operations;
using MyDmsVn.Server.DbMigrator.SecurityProvisioning;
using Xunit;

namespace MyDmsVn.Server.Infrastructure.IntegrationTests;

public sealed class DatabaseMigratorCommandTests
{
    [SqlServerFact(SqlTestCategory.MigrationSchema)]
    public async Task Unknown_command_exits_without_modifying_the_database()
    {
        var database = await SqlTestDatabase.CreateAsync(
            Environment.GetEnvironmentVariable(SqlTestDatabase.ConnectionStringEnvironmentVariable)!);
        try
        {
            var executable = Path.Combine(
                AppContext.BaseDirectory,
                "MyDmsVn.Server.DbMigrator.exe");
            Assert.True(File.Exists(executable), "DbMigrator executable was not copied to test output.");
            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = "permissions sycn --dry-run",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            startInfo.EnvironmentVariables[
                SqlConnectionConfigurationLoader.MigrationConnectionStringEnvironmentVariable] =
                database.ConnectionString;

            using var process = Process.Start(startInfo);
            Assert.NotNull(process);
            var standardOutput = process!.StandardOutput.ReadToEndAsync();
            var standardError = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15000))
            {
                process.Kill();
                Assert.Fail("Unknown-command subprocess did not exit within 15 seconds.");
            }

            var output = await standardOutput;
            var error = await standardError;
            Assert.Equal(2, process.ExitCode);
            Assert.Equal(string.Empty, output);
            Assert.Contains("PermissionCatalog.InvalidArguments", error, StringComparison.Ordinal);

            using var connection = new SqlConnection(database.ConnectionString);
            Assert.Null(await connection.ExecuteScalarAsync<int?>(
                "SELECT OBJECT_ID(N'dbo.SchemaVersions', N'U');"));
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    [Fact]
    public void Superuser_bootstrap_rejects_command_line_password_without_loading_configuration()
    {
        var loader = new SqlConnectionConfigurationLoader(
            _ => throw new InvalidOperationException("configuration must not be loaded"),
            _ => throw new InvalidOperationException(),
            _ => "unused");
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = SuperuserBootstrapCommand.Run(
            new[] { "--server", "LAB", "--target", "MyDmsVn", "--password", "DoNotEcho!456" },
            loader,
            new NonInteractiveSecretReader(),
            output,
            error,
            new DateTime(2026, 10, 14, 3, 0, 0, DateTimeKind.Utc));

        Assert.Equal(2, exitCode);
        Assert.Contains("SecurityBootstrap.Failed", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("DoNotEcho", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public void Bootstrap_refuses_competing_environment_sources_without_reading_the_file()
    {
        var environment = new Dictionary<string, string?>
        {
            [SqlConnectionConfigurationLoader.MigrationConnectionStringEnvironmentVariable] =
                "Server=old-instance;Initial Catalog=MyDmsVn;User ID=old;Password=old-secret",
            [SqlConnectionConfigurationLoader.MigrationConnectionStringFileEnvironmentVariable] = "private.file",
        };
        var loader = new SqlConnectionConfigurationLoader(
            name => environment.TryGetValue(name, out var value) ? value : null,
            _ => throw new Xunit.Sdk.XunitException("An ambiguous connection source must not load a file."),
            _ => throw new Xunit.Sdk.XunitException("An ambiguous connection source must not use fallback."));
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = SuperuserBootstrapCommand.Run(
            new[] { "--server", "LAB\\SQL", "--target", "MyDmsVn" },
            loader, new NonInteractiveSecretReader(), output, error, DateTime.UtcNow);

        Assert.Equal(2, exitCode);
        Assert.Contains(SqlConnectionConfigurationLoader.MigrationConnectionStringEnvironmentVariable, error.ToString(), StringComparison.Ordinal);
        Assert.Contains(SqlConnectionConfigurationLoader.MigrationConnectionStringFileEnvironmentVariable, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("old-secret", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public void Bootstrap_requires_explicit_server_before_loading_configuration()
    {
        var loader = new SqlConnectionConfigurationLoader(
            _ => throw new Xunit.Sdk.XunitException("A database-only target must not load configuration."),
            _ => throw new Xunit.Sdk.XunitException("A database-only target must not load a file."),
            _ => throw new Xunit.Sdk.XunitException("A database-only target must not use fallback."));
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = SuperuserBootstrapCommand.Run(
            new[] { "--target", "MyDmsVn" },
            loader, new NonInteractiveSecretReader(), output, error, DateTime.UtcNow);

        Assert.Equal(2, exitCode);
        Assert.Contains("--server", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Theory]
    [InlineData("OTHER\\SQL", "MyDmsVn", "differs")]
    [InlineData("LAB\\SQL", "OtherDatabase", "differs")]
    [InlineData(null, "MyDmsVn", "could not be verified")]
    [InlineData("LAB\\SQL", null, "could not be verified")]
    public void Bootstrap_refuses_unverified_live_identity_before_prompt_or_write(
        string? observedServer, string? observedDatabase, string diagnostic)
    {
        using var fixture = new BootstrapFixture(observedServer, observedDatabase);
        Assert.Equal(2, fixture.Run("LAB\\SQL / MyDmsVn"));
        Assert.Contains(diagnostic, fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-secret", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Type the verified SQL target", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, fixture.Session.Observations);
        Assert.Equal(0, fixture.Secrets.Reads);
        Assert.Equal(0, fixture.Session.Writes);
        Assert.True(fixture.Session.Disposed);
    }

    [Fact]
    public void Bootstrap_refuses_configured_catalog_mismatch_before_opening_sql()
    {
        using var fixture = new BootstrapFixture("LAB\\SQL", "MyDmsVn", catalog: "OtherDatabase");
        Assert.Equal(2, fixture.Run("LAB\\SQL / MyDmsVn"));
        Assert.Contains("maintenance connection catalog", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, fixture.Opens);
        Assert.Equal(0, fixture.Secrets.Reads);
        Assert.Equal(0, fixture.Session.Writes);
    }

    [Fact]
    public void Bootstrap_refuses_attach_file_before_opening_sql()
    {
        using var fixture = new BootstrapFixture("LAB\\SQL", "MyDmsVn", attachFile: "private.mdf");
        Assert.Equal(2, fixture.Run("LAB\\SQL / MyDmsVn"));
        Assert.Contains("attached database", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("private.mdf", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, fixture.Opens);
        Assert.Equal(0, fixture.Secrets.Reads);
        Assert.Equal(0, fixture.Session.Writes);
    }

    [Fact]
    public void Bootstrap_requires_interactive_enrollment_before_opening_sql()
    {
        using var fixture = new BootstrapFixture("LAB\\SQL", "MyDmsVn");
        fixture.Secrets.IsInteractive = false;
        Assert.Equal(2, fixture.Run("LAB\\SQL / MyDmsVn"));
        Assert.Contains("Interactive masked input", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, fixture.Opens);
        Assert.Equal(0, fixture.Secrets.Reads);
        Assert.Equal(0, fixture.Session.Writes);
    }

    [Fact]
    public void Bootstrap_refuses_database_only_confirmation_before_password_or_write()
    {
        using var fixture = new BootstrapFixture("LAB\\SQL", "MyDmsVn");
        Assert.Equal(1, fixture.Run("MyDmsVn"));
        Assert.Contains("Verified SQL target: LAB\\SQL / MyDmsVn", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, fixture.Session.Observations);
        Assert.Equal(0, fixture.Secrets.Reads);
        Assert.Equal(0, fixture.Session.Writes);
        Assert.True(fixture.Session.Disposed);
    }

    [Fact]
    public void Bootstrap_uses_selected_file_and_verified_session_after_full_confirmation()
    {
        using var fixture = new BootstrapFixture("lab\\sql", "MyDmsVn");
        Assert.Equal(0, fixture.Run("LAB\\SQL / MyDmsVn"));
        Assert.Contains("Migration connection source: EnvironmentFile", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Contains("Verified SQL target: LAB\\SQL / MyDmsVn", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-secret", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("private.file", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-endpoint", fixture.Output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, fixture.Error.ToString());
        Assert.Equal(1, fixture.Opens);
        Assert.Equal(1, fixture.FileReads);
        Assert.Equal(1, fixture.Session.Observations);
        Assert.Equal(1, fixture.Secrets.Reads);
        Assert.Equal(1, fixture.Session.Writes);
        Assert.Equal("trial_owner", fixture.Session.EnrolledUsername);
        Assert.True(fixture.Session.Disposed);
    }

    [Fact]
    public void Missing_migration_configuration_returns_safe_actionable_error()
    {
        var loader = new SqlConnectionConfigurationLoader(
            _ => null,
            _ => throw new FileNotFoundException("sensitive installation path"),
            _ => "sensitive installation path");
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = DatabaseMigratorCommand.Run(loader, output, error);

        Assert.Equal(2, exitCode);
        Assert.Contains("Startup.DatabaseConfigurationMissing", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive installation path", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Password", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public void Runtime_setting_is_never_used_as_migration_fallback()
    {
        var environment = new Dictionary<string, string?>
        {
            [SqlConnectionConfigurationLoader.RuntimeConnectionStringEnvironmentVariable] =
                "Server=runtime-only;Database=MyDmsVn;User ID=runtime;Password=runtime-secret",
        };
        var loader = new SqlConnectionConfigurationLoader(
            name => environment.TryGetValue(name, out var value) ? value : null,
            _ => throw new FileNotFoundException(),
            _ => "missing");
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = DatabaseMigratorCommand.Run(loader, output, error);

        Assert.Equal(2, exitCode);
        Assert.Contains("Startup.DatabaseConfigurationMissing", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("runtime-secret", error.ToString(), StringComparison.Ordinal);
    }

    private sealed class BootstrapFixture : IDisposable
    {
        private readonly SqlConnectionConfigurationLoader _loader;

        public BootstrapFixture(
            string? server, string? database, string catalog = "MyDmsVn", string? attachFile = null)
        {
            Session = new TargetSession(server, database);
            _loader = new SqlConnectionConfigurationLoader(
                name => name == SqlConnectionConfigurationLoader.MigrationConnectionStringFileEnvironmentVariable ? "private.file" : null,
                path =>
                {
                    Assert.Equal("private.file", path);
                    FileReads++;
                    var builder = new SqlConnectionStringBuilder(
                        "Server=fixture-endpoint;UID=fixture-user;Password=fixture-secret;Pooling=true;ConnectRetryCount=9")
                    {
                        InitialCatalog = catalog,
                        AttachDBFilename = attachFile ?? string.Empty,
                    };
                    return builder.ConnectionString;
                },
                _ => throw new Xunit.Sdk.XunitException("An explicit file must not use fallback."));
        }

        public int FileReads { get; private set; }
        public int Opens { get; private set; }
        public TargetSession Session { get; }
        public RecordingSecretReader Secrets { get; } = new();
        public StringWriter Output { get; } = new();
        public StringWriter Error { get; } = new();

        public int Run(string confirmation)
        {
            using var input = new StringReader(confirmation);
            return SuperuserBootstrapCommand.Run(
                new[] { "--server", "LAB\\SQL", "--target", "MyDmsVn" },
                _loader,
                new SuperuserConfigurationLoader(_ => "trial_owner"),
                Secrets, input, Output, Error, DateTime.UtcNow,
                builder =>
                {
                    Assert.Equal("fixture-endpoint", builder.DataSource);
                    Assert.False(builder.Pooling);
                    Assert.Equal(0, builder.ConnectRetryCount);
                    Opens++;
                    return Session;
                });
        }

        public void Dispose()
        {
            Output.Dispose();
            Error.Dispose();
        }
    }

    private sealed class TargetSession(string? server, string? database) : SuperuserBootstrapCommand.ITargetSession
    {
        public int Observations { get; private set; }
        public int Writes { get; private set; }
        public string? EnrolledUsername { get; private set; }
        public bool Disposed { get; private set; }

        public (string? Server, string? Database) ReadIdentity()
        {
            Observations++;
            return (server, database);
        }

        public int Bootstrap(string username, string password, DateTime utcNow)
        {
            Assert.Equal(1, Observations);
            Assert.False(Disposed);
            Assert.Equal("enrollment-fixture", password);
            Assert.Equal(DateTimeKind.Utc, utcNow.Kind);
            Writes++;
            EnrolledUsername = username;
            return 42;
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class RecordingSecretReader : IProvisioningSecretReader
    {
        public bool IsInteractive { get; set; } = true;
        public int Reads { get; private set; }

        public string ReadSecret(string prompt, TextWriter output)
        {
            Reads++;
            return "enrollment-fixture";
        }
    }

    private sealed class NonInteractiveSecretReader : IProvisioningSecretReader
    {
        public bool IsInteractive => false;

        public string ReadSecret(string prompt, TextWriter output)
        {
            throw new InvalidOperationException("Secret input must not be requested.");
        }
    }
}
