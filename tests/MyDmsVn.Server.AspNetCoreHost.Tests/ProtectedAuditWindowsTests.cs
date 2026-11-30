using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Win32.SafeHandles;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.HttpHost;
using MyDmsVn.Server.Infrastructure.Operations;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

// Compiled only on Windows. The Linux gate executes its complete assembly with
// zero skips; real Windows execution belongs to the dedicated Windows A job.
[SupportedOSPlatform("windows")]
[Collection("Protected audit Windows serial")]
public sealed class ProtectedAuditWindowsTests
{
    private const string Origin = "https://audit.example.test";
    private const string FailureMessage = "Protected security audit storage is unavailable.";
    private const string ChildRoot = "MYDMSVN_AUDIT_WINDOWS_TEST_CHILD_ROOT";
    private const string ChildIndex = "MYDMSVN_AUDIT_WINDOWS_TEST_CHILD_INDEX";
    private const int WorkerCount = 3;
    private const int RecordsPerWorker = 32;
    private static readonly DateTime Occurred = new(2026, 11, 30, 1, 2, 3, DateTimeKind.Utc);

    private static SecurityAuditEntry Entry(string? correlation = "windows_audit") => new(
        SecurityAuditAction.Authentication, SecurityAuditOutcome.Denied, 19, Occurred,
        documentType: "WebAuthRefresh", documentId: "secret-document-or-refresh-token",
        correlationId: correlation);

    private static IConfiguration Configuration(string root, string path) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MYDMSVN_WEB_ORIGIN"] = Origin,
            ["MYDMSVN_WEB_JWT_ISSUER"] = Origin,
            ["MYDMSVN_WEB_JWT_AUDIENCE"] = "windows-audit-tests",
            ["MYDMSVN_WEB_JWT_ACTIVE_KID"] = "test-key",
            ["MYDMSVN_WEB_JWT_KEYS"] = "test-key:" + Convert.ToBase64String(new byte[32]),
            ["MYDMSVN_WEB_OPERATION_MODE"] = "web5",
            ["MYDMSVN_WEB_SQL_CONNECTION_STRING"] =
                "Server=localhost;Database=audit_composition_only;Encrypt=True;TrustServerCertificate=False",
            ["MYDMSVN_WEB_SUPERUSER_USERNAME"] = "audit-composition",
            ["MYDMSVN_WEB6_RESEND_ELIGIBILITY"] = "receipt-v1",
            ["MYDMSVN_WEB6_CANDIDATE_ID"] = "windows-audit-tests",
            ["MYDMSVN_WEB6_CANDIDATE_ROOT"] = root,
            ["MYDMSVN_WEB_SECURITY_AUDIT_PATH"] = path
        }).Build();

    private static ServiceProvider Services(string root, string path)
    {
        Assert.True(OperatingSystem.IsWindows(), "Protected audit acceptance must execute on real Windows.");
        return new ServiceCollection().AddVps10HostServices(Configuration(root, path))
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task PrivateDestinationAppendsExactAllowlistedJsonAcrossRestartWithoutTruncation()
    {
        using var destination = new Destination();
        using (var services = destination.Services())
        {
            var sink = services.GetRequiredService<ISecurityAuditSink>();
            Assert.Empty(File.ReadAllBytes(destination.Path));
            await sink.WriteAsync(Entry(), CancellationToken.None);
            await sink.WriteAsync(new SecurityAuditEntry(
                (SecurityAuditAction)999, (SecurityAuditOutcome)999, -1, Occurred,
                "secret-category", "secret-document", "secret\r\ncorrelation"), CancellationToken.None);
        }
        using (var reopened = destination.Services())
            await reopened.GetRequiredService<ISecurityAuditSink>().WriteAsync(
                new SecurityAuditEntry(SecurityAuditAction.Authentication, SecurityAuditOutcome.Succeeded,
                    null, Occurred, "WebAuthLogout"), CancellationToken.None);

        var expected =
            "{\"category\":\"WebAuthRefresh\",\"action\":\"Authentication\",\"outcome\":\"Denied\",\"userId\":19,\"correlationId\":\"windows_audit\",\"utc\":\"2026-11-30T01:02:03.0000000Z\"}\n" +
            "{\"category\":\"Application\",\"action\":\"Unknown\",\"outcome\":\"Unknown\",\"userId\":null,\"correlationId\":null,\"utc\":\"2026-11-30T01:02:03.0000000Z\"}\n" +
            "{\"category\":\"WebAuthLogout\",\"action\":\"Authentication\",\"outcome\":\"Succeeded\",\"userId\":null,\"correlationId\":null,\"utc\":\"2026-11-30T01:02:03.0000000Z\"}\n";
        Assert.Equal(Encoding.UTF8.GetBytes(expected), File.ReadAllBytes(destination.Path));
        Assert.DoesNotContain("secret", File.ReadAllText(destination.Path));
    }

    [Fact]
    public async Task ExplicitSystemAndAdministratorsAccessRemainPrivateAndSupported()
    {
        using var destination = new Destination();
        foreach (var target in new[] { "root", "nested", "file" })
        {
            destination.AddRule(target, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl);
            destination.AddRule(target, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl);
        }
        var before = destination.Descriptor("file");
        using var services = destination.Services();
        await services.GetRequiredService<ISecurityAuditSink>().WriteAsync(Entry(), CancellationToken.None);
        Assert.Single(File.ReadAllLines(destination.Path));
        Assert.Equal(before, destination.Descriptor("file"));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("file")]
    [InlineData("directory-file")]
    public void StartupRefusesMissingOrNonFileDestinationWithoutCreatingStorage(string kind)
    {
        using var destination = new Destination();
        File.Delete(destination.Path);
        if (kind == "root") Directory.Delete(destination.Root, recursive: true);
        if (kind == "directory-file") Directory.CreateDirectory(destination.Path);
        using var services = destination.Services();
        AssertStorageFailure(Assert.Throws<IOException>(() => services.GetRequiredService<ISecurityAuditSink>()));
        Assert.False(File.Exists(destination.Path));
        if (kind == "root") Assert.False(Directory.Exists(destination.Root));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("nested")]
    [InlineData("file")]
    public void StartupRejectsBroadAclWithoutRepairingIt(string target)
    {
        using var destination = new Destination();
        destination.AddRule(target, new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read);
        var before = destination.Descriptor(target);
        using var services = destination.Services();
        AssertStorageFailure(Assert.Throws<IOException>(() => services.GetRequiredService<ISecurityAuditSink>()));
        Assert.Equal(before, destination.Descriptor(target));
        Assert.Empty(File.ReadAllBytes(destination.Path));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("nested")]
    [InlineData("file")]
    public async Task RuntimeAclDriftRefusesTheNextWriteWithoutLeakingStorageDetails(string target)
    {
        using var destination = new Destination();
        using var services = destination.Services();
        var sink = services.GetRequiredService<ISecurityAuditSink>();
        destination.AddRule(target, new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read);
        var before = destination.Descriptor(target);
        AssertStorageFailure(await Assert.ThrowsAsync<IOException>(() =>
            sink.WriteAsync(Entry(), CancellationToken.None)));
        Assert.Equal(before, destination.Descriptor(target));
        Assert.Empty(File.ReadAllBytes(destination.Path));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("nested")]
    [InlineData("file")]
    public void StartupRejectsAnOwnerOtherThanTheCurrentUser(string target)
    {
        using var destination = new Destination();
        var otherOwner = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        Assert.NotEqual(destination.Owner, otherOwner);
        destination.SetOwner(target, otherOwner);
        using var services = destination.Services();
        AssertStorageFailure(Assert.Throws<IOException>(() => services.GetRequiredService<ISecurityAuditSink>()));
        Assert.Equal(otherOwner, destination.Security(target).GetOwner(typeof(SecurityIdentifier)));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("file")]
    public void StartupRejectsANullDacl(string target)
    {
        using var destination = new Destination();
        var descriptor = new RawSecurityDescriptor("O:" + destination.Owner.Value + "D:NO_ACCESS_CONTROL");
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        var security = destination.Security(target);
        security.SetSecurityDescriptorBinaryForm(bytes, AccessControlSections.Access | AccessControlSections.Owner);
        destination.SetSecurity(target, security);
        using (var handle = CreateFile(destination.Target(target), 0x20080, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero))
        {
            Assert.False(handle.IsInvalid);
            var descriptorPointer = IntPtr.Zero;
            try
            {
                Assert.Equal(0u, GetSecurityInfo(handle, 1, 4, out _, out _, out var dacl, out _, out descriptorPointer));
                Assert.Equal(IntPtr.Zero, dacl);
            }
            finally
            {
                if (descriptorPointer != IntPtr.Zero) _ = LocalFree(descriptorPointer);
            }
        }
        using var services = destination.Services();
        AssertStorageFailure(Assert.Throws<IOException>(() => services.GetRequiredService<ISecurityAuditSink>()));
    }

    [Fact]
    public void StartupRequiresThePrivateRootToDisableParentAclInheritance()
    {
        using var destination = new Destination();
        var security = destination.Security("root");
        security.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
        destination.SetSecurity("root", security);
        using var services = destination.Services();
        AssertStorageFailure(Assert.Throws<IOException>(() => services.GetRequiredService<ISecurityAuditSink>()));
        Assert.False(destination.Security("root").AreAccessRulesProtected);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("nested")]
    [InlineData("file")]
    public void StartupRejectsReparsePointsAtEveryProtectedPathLevel(string target)
    {
        using var destination = new Destination();
        var path = destination.Target(target);
        var actual = path + "-actual";
        if (target == "file") File.Move(path, actual);
        else Directory.Move(path, actual);
        try
        {
            if (target == "file") File.CreateSymbolicLink(path, actual);
            else Directory.CreateSymbolicLink(path, actual);
            using var services = destination.Services();
            AssertStorageFailure(Assert.Throws<IOException>(() => services.GetRequiredService<ISecurityAuditSink>()));
            Assert.Empty(File.ReadAllBytes(target == "file" ? actual :
                System.IO.Path.Combine(actual, target == "root" ? @"nested\audit.jsonl" : "audit.jsonl")));
        }
        finally
        {
            if (target == "file")
            {
                if (File.Exists(path)) File.Delete(path);
                File.Move(actual, path);
            }
            else
            {
                if (Directory.Exists(path)) Directory.Delete(path);
                Directory.Move(actual, path);
            }
        }
    }

    [Fact]
    public void StartupRejectsHardLinkedAuditFiles()
    {
        using var destination = new Destination();
        var alias = System.IO.Path.Combine(destination.Root, "hard-link.jsonl");
        Assert.True(CreateHardLink(alias, destination.Path, IntPtr.Zero), "The real NTFS hard-link fixture must be created.");
        using var services = destination.Services();
        AssertStorageFailure(Assert.Throws<IOException>(() => services.GetRequiredService<ISecurityAuditSink>()));
        Assert.Empty(File.ReadAllBytes(alias));
    }

    [Fact]
    public async Task RuntimeHardLinkDriftRefusesWriteThroughEitherName()
    {
        using var destination = new Destination();
        using var services = destination.Services();
        var sink = services.GetRequiredService<ISecurityAuditSink>();
        var alias = System.IO.Path.Combine(destination.Root, "hard-link.jsonl");
        Assert.True(CreateHardLink(alias, destination.Path, IntPtr.Zero), "The real NTFS hard-link fixture must be created.");
        AssertStorageFailure(await Assert.ThrowsAsync<IOException>(() =>
            sink.WriteAsync(Entry(), CancellationToken.None)));
        Assert.Empty(File.ReadAllBytes(destination.Path));
        Assert.Empty(File.ReadAllBytes(alias));
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("unc")]
    [InlineData("device")]
    [InlineData("stream")]
    [InlineData("parent")]
    [InlineData("reserved")]
    [InlineData("trailing-dot")]
    [InlineData("outside")]
    public void ConfigurationRejectsNonCanonicalOrEscapingWindowsPaths(string kind)
    {
        using var destination = new Destination();
        var path = kind switch
        {
            "relative" => "audit.jsonl",
            "unc" => @"\\localhost\share\audit.jsonl",
            "device" => @"\\?\" + destination.Path,
            "stream" => destination.Path + ":hidden",
            "parent" => destination.Root + @"\..\audit.jsonl",
            "reserved" => destination.Root + @"\NUL",
            "trailing-dot" => destination.Path + ".",
            _ => destination.Root + "-outside\\audit.jsonl"
        };
        Assert.Throws<InvalidOperationException>(() => Services(destination.Root, path));
        Assert.Empty(File.ReadAllBytes(destination.Path));
    }

    [Fact]
    public async Task AlreadyCanceledWriteAppendsNothing()
    {
        using var destination = new Destination();
        using var services = destination.Services();
        var sink = services.GetRequiredService<ISecurityAuditSink>();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sink.WriteAsync(Entry(), cancellation.Token));
        Assert.Empty(File.ReadAllBytes(destination.Path));
    }

    [Fact]
    public async Task IndependentSinkInstancesSerializeCompleteRecords()
    {
        using var destination = new Destination();
        using var first = destination.Services();
        using var second = destination.Services();
        var sinks = new[] { first.GetRequiredService<ISecurityAuditSink>(), second.GetRequiredService<ISecurityAuditSink>() };
        var writes = Enumerable.Range(0, 48).Select(index => Task.Run(() =>
            sinks[index % 2].WriteAsync(Entry("instance_" + index), CancellationToken.None))).ToArray();
        await Task.WhenAll(writes).WaitAsync(TimeSpan.FromSeconds(30));
        AssertCorrelations(destination.Path, Enumerable.Range(0, 48).Select(index => "instance_" + index));
    }

    [Fact]
    public async Task WaitingForAnotherProcessCompatibleFileLockRemainsCancelable()
    {
        using var destination = new Destination();
        using var services = destination.Services();
        var sink = services.GetRequiredService<ISecurityAuditSink>();
        using var guard = new NativeFileLock(destination.Path);
        using var cancellation = new CancellationTokenSource();
        var write = Task.Run(() => sink.WriteAsync(Entry(), cancellation.Token));
        try
        {
            await WaitUntilPinned(destination.Path, write);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            cancellation.Cancel();
            guard.Release();
            try { await write.WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (OperationCanceledException) { }
        }
        Assert.Empty(File.ReadAllBytes(destination.Path));
        await sink.WriteAsync(Entry("after_cancel"), CancellationToken.None);
        AssertCorrelations(destination.Path, new[] { "after_cancel" });
    }

    [Fact]
    public async Task OpenHandlesPreventFileAndParentReplacementDuringAContendedAppend()
    {
        using var destination = new Destination();
        using var services = destination.Services();
        var sink = services.GetRequiredService<ISecurityAuditSink>();
        using var guard = new NativeFileLock(destination.Path);
        var write = Task.Run(() => sink.WriteAsync(Entry("pinned_identity"), CancellationToken.None));
        try
        {
            await WaitUntilPinned(destination.Path, write);
            Assert.Throws<IOException>(() => File.Move(destination.Path, destination.Path + "-moved"));
            Assert.Throws<IOException>(() => Directory.Move(destination.Nested, destination.Nested + "-moved"));
            Assert.Throws<IOException>(() => Directory.Move(destination.Root, destination.Root + "-moved"));
        }
        finally
        {
            guard.Release();
            await write.WaitAsync(TimeSpan.FromSeconds(15));
        }
        AssertCorrelations(destination.Path, new[] { "pinned_identity" });
    }

    [Fact]
    public async Task SeparateProcessesAppendWithoutLostOrInterleavedRecords()
    {
        var childRoot = Environment.GetEnvironmentVariable(ChildRoot);
        if (childRoot != null)
        {
            Assert.True(int.TryParse(Environment.GetEnvironmentVariable(ChildIndex), NumberStyles.None,
                CultureInfo.InvariantCulture, out var worker) && worker >= 0 && worker < WorkerCount);
            using var services = Services(childRoot, System.IO.Path.Combine(childRoot, "nested", "audit.jsonl"));
            var sink = services.GetRequiredService<ISecurityAuditSink>();
            File.WriteAllText(System.IO.Path.Combine(childRoot, "ready-" + worker), "ready");
            await WaitFor(() => File.Exists(System.IO.Path.Combine(childRoot, "start-workers")), TimeSpan.FromSeconds(30));
            for (var index = 0; index < RecordsPerWorker; index++)
                await sink.WriteAsync(Entry("worker_" + worker + "_record_" + index), CancellationToken.None);
            return;
        }

        using var destination = new Destination();
        using (var preflight = destination.Services())
            _ = preflight.GetRequiredService<ISecurityAuditSink>();
        var executable = System.IO.Path.ChangeExtension(typeof(ProtectedAuditWindowsTests).Assembly.Location, ".exe");
        Assert.True(File.Exists(executable), "The native Windows xUnit apphost is required.");
        var workers = new List<(Process Process, Task<string> Output, Task<string> Error, string Report)>();
        try
        {
            for (var index = 0; index < WorkerCount; index++)
            {
                var report = System.IO.Path.Combine(destination.Root, "worker-" + index + ".xml");
                var start = new ProcessStartInfo(executable)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = System.IO.Path.GetDirectoryName(executable)!
                };
                start.ArgumentList.Add("-method");
                start.ArgumentList.Add(typeof(ProtectedAuditWindowsTests).FullName + "." +
                    nameof(SeparateProcessesAppendWithoutLostOrInterleavedRecords));
                start.ArgumentList.Add("-parallel");
                start.ArgumentList.Add("none");
                start.ArgumentList.Add("-xml");
                start.ArgumentList.Add(report);
                start.Environment[ChildRoot] = destination.Root;
                start.Environment[ChildIndex] = index.ToString(CultureInfo.InvariantCulture);
                var process = Process.Start(start) ?? throw new InvalidOperationException("Audit worker did not start.");
                workers.Add((process, process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync(), report));
            }
            await WaitFor(() =>
            {
                Assert.All(workers, worker => Assert.False(worker.Process.HasExited, "Audit worker exited before the common start gate."));
                return Enumerable.Range(0, WorkerCount).All(index =>
                    File.Exists(System.IO.Path.Combine(destination.Root, "ready-" + index)));
            }, TimeSpan.FromSeconds(30));
            File.WriteAllText(System.IO.Path.Combine(destination.Root, "start-workers"), "start");
            await Task.WhenAll(workers.Select(worker => worker.Process.WaitForExitAsync())).WaitAsync(TimeSpan.FromSeconds(45));
            foreach (var worker in workers)
            {
                var output = await worker.Output + await worker.Error;
                Assert.True(worker.Process.ExitCode == 0, output);
                var result = Assert.Single(XDocument.Load(worker.Report).Descendants("assembly"));
                Assert.Equal("1", result.Attribute("total")?.Value);
                Assert.Equal("1", result.Attribute("passed")?.Value);
                Assert.Equal("0", result.Attribute("failed")?.Value);
                Assert.Equal("0", result.Attribute("skipped")?.Value);
            }
            AssertCorrelations(destination.Path, Enumerable.Range(0, WorkerCount).SelectMany(worker =>
                Enumerable.Range(0, RecordsPerWorker).Select(index => "worker_" + worker + "_record_" + index)));
        }
        finally
        {
            foreach (var worker in workers)
            {
                if (!worker.Process.HasExited)
                {
                    worker.Process.Kill(entireProcessTree: true);
                    await worker.Process.WaitForExitAsync();
                }
                worker.Process.Dispose();
            }
        }
    }

    [Fact]
    public async Task RepeatedTraversalFailureDoesNotLeakNativeHandles()
    {
        using var destination = new Destination();
        using var services = destination.Services();
        var sink = services.GetRequiredService<ISecurityAuditSink>();
        var moved = destination.Nested + "-moved";
        Directory.Move(destination.Nested, moved);
        try
        {
            using var process = Process.GetCurrentProcess();
            var before = process.HandleCount;
            for (var index = 0; index < 80; index++)
                AssertStorageFailure(await Assert.ThrowsAsync<IOException>(() =>
                    sink.WriteAsync(Entry(), CancellationToken.None)));
            process.Refresh();
            Assert.InRange(process.HandleCount - before, -8, 12);
        }
        finally
        {
            Directory.Move(moved, destination.Nested);
        }
    }

    [Fact]
    public async Task MissingRealAuditDestinationRefusesStartupBeforeAnyListener()
    {
        using var destination = new Destination();
        File.Delete(destination.Path);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
            Args = Array.Empty<string>()
        });
        Program.RequireScopeValidation(builder);
        builder.Services.AddVps10HostServices(Configuration(destination.Root, destination.Path));
        var probe = new StartupProbe();
        builder.Services.Replace(ServiceDescriptor.Singleton<ISchemaCompatibilityChecker>(probe));
        builder.Services.Replace(ServiceDescriptor.Singleton<IRuntimeSqlPrincipalValidator>(probe));
        builder.Services.Replace(ServiceDescriptor.Singleton<ISuperuserBindingValidator>(probe));
        builder.Services.AddSingleton<IHostedService>(probe);
        AssertStorageFailure(await Assert.ThrowsAsync<IOException>(() =>
            Program.BuildAndValidateAsync(builder, CancellationToken.None)));
        Assert.Equal(new[] { "schema", "principal", "superuser" }, probe.Visits);
        Assert.False(probe.Started);
        Assert.False(File.Exists(destination.Path));
    }

    [Fact]
    public async Task RealStorageFailureRefusesAdmissionAndMakesHealth503WithoutSecrets()
    {
        using var destination = new Destination();
        using var services = destination.Services();
        _ = services.GetRequiredService<ISecurityAuditSink>();
        destination.AddRule("file", new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read);
        using (var scope = services.CreateScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<RequestIdentityAdmission>();
            identity.BeginCorrelation("windows_admission");
            identity.Admit(CurrentUser.Anonymous);
            var writer = scope.ServiceProvider.GetRequiredService<ISecurityAuditWriter>();
            await Assert.ThrowsAsync<SecurityAuditUnavailableException>(() => writer.WriteAsync(
                new SecurityAuditEntry(SecurityAuditAction.Authentication, SecurityAuditOutcome.Succeeded,
                    19, Occurred, "WebAuthRefresh", "secret-document"), false, CancellationToken.None));
        }
        Assert.Equal(SecurityAuditReadinessStatus.Degraded,
            services.GetRequiredService<ISecurityAuditReadiness>().Snapshot.Status);
        Assert.Empty(File.ReadAllBytes(destination.Path));
        using var healthScope = services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = healthScope.ServiceProvider };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("audit.example.test");
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/api/v1/health";
        context.Request.Headers["X-Correlation-ID"] = "windows_health";
        context.Request.Body = Stream.Null;
        using var response = new MemoryStream();
        context.Response.Body = response;
        var invoked = false;
        await CoreApiBoundary.HandleAsync(context, () =>
        {
            invoked = true;
            return Task.CompletedTask;
        });
        Assert.False(invoked);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        var body = Encoding.UTF8.GetString(response.ToArray());
        Assert.Contains("SecurityAudit.Unavailable", body);
        Assert.Contains("windows_health", body);
        Assert.DoesNotContain(destination.Root, body);
        Assert.DoesNotContain("secret", body);
    }

    private static void AssertStorageFailure(IOException failure)
    {
        Assert.Equal(FailureMessage, failure.Message);
        Assert.Null(failure.InnerException);
    }

    private static void AssertCorrelations(string path, IEnumerable<string> expected)
    {
        var expectedValues = expected.OrderBy(value => value, StringComparer.Ordinal).ToArray();
        var bytes = File.ReadAllBytes(path);
        Assert.NotEmpty(bytes);
        Assert.Equal((byte)'\n', bytes[^1]);
        var actual = File.ReadAllLines(path).Select(line =>
        {
            using var json = JsonDocument.Parse(line);
            Assert.Equal(new[] { "category", "action", "outcome", "userId", "correlationId", "utc" },
                json.RootElement.EnumerateObject().Select(property => property.Name).ToArray());
            return json.RootElement.GetProperty("correlationId").GetString()!;
        }).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedValues, actual);
        Assert.Equal(actual.Length, actual.Distinct(StringComparer.Ordinal).Count());
    }

    private static async Task WaitUntilPinned(string path, Task write)
    {
        await WaitFor(() =>
        {
            Assert.False(write.IsCompleted, "A contended audit write must wait for the file lock.");
            using var probe = CreateFile(path, 0x10000, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            return probe.IsInvalid && Marshal.GetLastWin32Error() == 32;
        }, TimeSpan.FromSeconds(10));
    }

    private static async Task WaitFor(Func<bool> condition, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < timeout, "The bounded audit synchronization condition was not reached.");
            await Task.Delay(20);
        }
    }

    private sealed class Destination : IDisposable
    {
        internal Destination()
        {
            Assert.True(OperatingSystem.IsWindows(), "Protected audit acceptance must execute on real Windows.");
            using var identity = WindowsIdentity.GetCurrent();
            Owner = identity.User ?? throw new InvalidOperationException("The Windows test owner is required.");
            Root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mydmsvn-native-audit-" + Guid.NewGuid().ToString("N"));
            Nested = System.IO.Path.Combine(Root, "nested");
            Path = System.IO.Path.Combine(Nested, "audit.jsonl");
            new DirectoryInfo(Root).Create(PrivateDirectory());
            new DirectoryInfo(Nested).Create(PrivateDirectory());
            using (new FileInfo(Path).Create(FileMode.CreateNew, FileSystemRights.FullControl,
                FileShare.Read, 4096, FileOptions.None, PrivateFile())) { }
        }

        internal SecurityIdentifier Owner { get; }
        internal string Root { get; }
        internal string Nested { get; }
        internal string Path { get; }
        internal ServiceProvider Services() => ProtectedAuditWindowsTests.Services(Root, Path);
        internal string Target(string name) => name switch { "root" => Root, "nested" => Nested, _ => Path };
        internal FileSystemSecurity Security(string target) => target == "file"
            ? new FileInfo(Path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner)
            : new DirectoryInfo(Target(target)).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        internal byte[] Descriptor(string target) => Security(target).GetSecurityDescriptorBinaryForm();

        internal void SetSecurity(string target, FileSystemSecurity security)
        {
            if (target == "file") new FileInfo(Path).SetAccessControl((FileSecurity)security);
            else new DirectoryInfo(Target(target)).SetAccessControl((DirectorySecurity)security);
        }

        internal void AddRule(string target, SecurityIdentifier owner, FileSystemRights rights)
        {
            var security = Security(target);
            security.AddAccessRule(new FileSystemAccessRule(owner, rights, AccessControlType.Allow));
            SetSecurity(target, security);
        }

        internal void SetOwner(string target, SecurityIdentifier owner)
        {
            var security = Security(target);
            security.SetOwner(owner);
            SetSecurity(target, security);
        }

        private DirectorySecurity PrivateDirectory()
        {
            var security = new DirectorySecurity();
            security.SetOwner(Owner);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(Owner, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            return security;
        }

        private FileSecurity PrivateFile()
        {
            var security = new FileSecurity();
            security.SetOwner(Owner);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(Owner, FileSystemRights.FullControl, AccessControlType.Allow));
            return security;
        }

        public void Dispose()
        {
            if (!Directory.Exists(Root)) return;
            new DirectoryInfo(Root).SetAccessControl(PrivateDirectory());
            if (Directory.Exists(Nested)) new DirectoryInfo(Nested).SetAccessControl(PrivateDirectory());
            if (File.Exists(Path)) new FileInfo(Path).SetAccessControl(PrivateFile());
            Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class NativeFileLock : IDisposable
    {
        private readonly FileStream _file;
        private NativeOverlappedData _overlapped;
        private bool _locked;

        internal NativeFileLock(string path)
        {
            _file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            _locked = LockFileEx(_file.SafeFileHandle, 3, 0, uint.MaxValue, uint.MaxValue, ref _overlapped);
            if (!_locked) _file.Dispose();
            Assert.True(_locked, "The real Windows cross-process-compatible file lock must be acquired.");
        }

        internal void Release()
        {
            if (!_locked) return;
            var unlocked = UnlockFileEx(_file.SafeFileHandle, 0, uint.MaxValue, uint.MaxValue, ref _overlapped);
            _locked = false;
            _file.Dispose();
            Assert.True(unlocked);
        }

        public void Dispose()
        {
            Release();
            _file.Dispose();
        }
    }

    private sealed class StartupProbe : ISchemaCompatibilityChecker, IRuntimeSqlPrincipalValidator,
        ISuperuserBindingValidator, IHostedService
    {
        internal List<string> Visits { get; } = new();
        internal bool Started { get; private set; }
        public Task<SchemaCompatibilityResult> CheckAsync(CancellationToken cancellationToken)
        {
            Visits.Add("schema");
            return Task.FromResult(new SchemaCompatibilityResult(SchemaCompatibilityStatus.Compatible,
                "Schema.Test", "Synthetic SQL admission; real Windows audit."));
        }
        public Task ValidateAsync(string connectionString, CancellationToken cancellationToken)
        {
            Visits.Add("principal");
            return Task.CompletedTask;
        }
        public Task ValidateAsync(string connectionString, string configuredUsername, CancellationToken cancellationToken)
        {
            Visits.Add("superuser");
            return Task.CompletedTask;
        }
        public Task StartAsync(CancellationToken cancellationToken) { Started = true; return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeOverlappedData
    {
        internal UIntPtr Internal, InternalHigh;
        internal uint Offset, OffsetHigh;
        internal IntPtr Event;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string name, string existingName, IntPtr attributes);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, uint objectType, uint securityInformation,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockFileEx(SafeFileHandle file, uint flags, uint reserved,
        uint lowLength, uint highLength, ref NativeOverlappedData overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnlockFileEx(SafeFileHandle file, uint reserved,
        uint lowLength, uint highLength, ref NativeOverlappedData overlapped);
}

[CollectionDefinition("Protected audit Windows serial", DisableParallelization = true)]
public sealed class ProtectedAuditWindowsSerialCollection;
