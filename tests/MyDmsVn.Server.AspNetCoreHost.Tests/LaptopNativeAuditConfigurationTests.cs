using System;
using System.Collections.Generic;
using MyDmsVn.Server.HttpHost;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

public sealed class LaptopNativeAuditConfigurationTests
{
    [Fact]
    public void ProtectedAuditKeepsWeb6DisabledAndRequiresWindowsLoopback()
    {
        const string loopback = "https://localhost:50443";
        var settings = new Dictionary<string, string?>
        {
            ["MYDMSVN_WEB_ORIGIN"] = loopback,
            ["MYDMSVN_WEB_JWT_ISSUER"] = loopback,
            ["MYDMSVN_WEB_JWT_AUDIENCE"] = "laptop-native",
            ["MYDMSVN_WEB_JWT_ACTIVE_KID"] = "test",
            ["MYDMSVN_WEB_JWT_KEYS"] = "test:" + Convert.ToBase64String(new byte[32]),
            ["MYDMSVN_WEB_OPERATION_MODE"] = "web5",
            ["MYDMSVN_WEB_SQL_CONNECTION_STRING"] = "Server=localhost;Database=composition_only;Encrypt=True",
            ["MYDMSVN_WEB_SUPERUSER_USERNAME"] = "composition-user",
            ["ASPNETCORE_URLS"] = loopback,
            ["MYDMSVN_LAPTOP_NATIVE_AUDIT_ROOT"] = @"C:\laptop-native-test\audit",
            ["MYDMSVN_WEB_SECURITY_AUDIT_PATH"] = @"C:\laptop-native-test\audit\security.jsonl"
        };
        HostDeploymentOptions Read() => HostOptionsRegistration.Read(
            HostOptionsRegistration.Snapshot(key => settings.GetValueOrDefault(key)));

        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<InvalidOperationException>(Read);
            return;
        }

        var options = Read().Web;
        Assert.NotNull(options.SecurityAuditPath);
        Assert.False(options.Web6ResendEligibilityEnabled);

        settings["MYDMSVN_WEB_ORIGIN"] = "https://app.example.test";
        Assert.Throws<InvalidOperationException>(Read);
    }
}
