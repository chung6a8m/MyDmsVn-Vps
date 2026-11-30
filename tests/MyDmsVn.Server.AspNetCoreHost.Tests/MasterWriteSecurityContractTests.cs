using System;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using MyDmsVn.Server.Application.Security;
using LiveFixture = MyDmsVn.Server.AspNetCoreHost.Tests.Vps05cDesktopRouteLiveParityTests.DesktopLiveFixture;
using MyDmsVn.Contracts;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

public sealed class MasterWriteSecurityContractTests
{
    [Fact]
    public async Task Native_password_write_keeps_public_proof_and_binds_secret_only_to_server_digest()
    {
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        await using var fixture = await LiveFixture.StartAsync(web45Enabled: true, masterWriteKey: key);
        var proof = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var operation = Guid.NewGuid().ToString("D");
        var epoch = Guid.NewGuid().ToString("D");
        async Task<MutateSecurityAdministrationCommand> Send(string secret)
        {
            using var reply = await fixture.SendAsync("POST", "/api/v1/security/mutations",
                JsonSerializer.Serialize(new { target = 0, operation = 3, targetId = 2, password = secret, expectedRevision = 5 }),
                operationKey: operation, operationEpoch: epoch, operationFingerprint: proof, masterWriteProtocol: MasterWriteProtocol.Version);
            Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
            return Assert.IsType<MutateSecurityAdministrationCommand>(fixture.LastRequest);
        }
        var one = await Send(Guid.NewGuid().ToString("N"));
        var two = await Send(Guid.NewGuid().ToString("N"));
        Assert.Equal("Security.User.SetPassword", one.JournalIntent!.Identity.Kind);
        Assert.Equal(2, one.JournalIntent.Identity.TargetId);
        Assert.Equal(proof, Convert.ToHexStringLower(one.JournalIntent.Identity.Proof));
        Assert.True(one.JournalIntent.Identity.Proof.SequenceEqual(two.JournalIntent!.Identity.Proof));
        Assert.False(one.JournalIntent.ServerDigest!.SequenceEqual(two.JournalIntent.ServerDigest!));
    }

    [Fact]
    public void Supported_security_kinds_are_distinct_from_preview_and_have_exact_scopes()
    {
        Assert.Equal(12, SecurityWriteProtocol.Kinds.Count);
        Assert.Equal(12, SecurityWriteProtocol.Kinds.Distinct(StringComparer.Ordinal).Count());
        Assert.Null(SecurityWriteProtocol.MutationKind(1, 3));
        Assert.Null(SecurityWriteProtocol.MutationKind(1, 4));
        Assert.Equal("Security.User.SetPassword", SecurityWriteProtocol.MutationKind(0, 3));
        Assert.Equal("Security.Role.SetPermission", SecurityWriteProtocol.MutationKind(1, 5));
        Assert.False(MasterWriteProtocol.Scope("Security.User.Create")!.RequiresTarget);
        Assert.True(MasterWriteProtocol.Scope("Security.User.SetPassword")!.RequiresTarget);
        Assert.Equal("/api/v1/security/import/apply", MasterWriteProtocol.Scope("Security.Role.Import")!.Route);
        Assert.Null(MasterWriteProtocol.Scope("Security.Role.Preview"));
    }
}
