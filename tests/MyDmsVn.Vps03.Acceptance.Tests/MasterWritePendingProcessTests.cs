using System;
using MyDmsVn.Contracts;
using MyDmsVn.Desktop.Infrastructure.Http;
using Xunit;

namespace MyDmsVn.Vps03.Acceptance.Tests;

public sealed class MasterWritePendingProcessTests
{
    [Fact]
    public void Master_write_pending_survives_a_process_kill_and_requires_exact_clear()
    {
        using var fixture = Vps03PendingStoreFixture.Create(new HttpPendingWriteRecord
        {
            OperationId = Guid.NewGuid().ToString("D"),
            ActorUserId = 27,
            Protocol = MasterWriteProtocol.Version,
            Kind = "Security.User.SetPassword",
            Method = "POST",
            Route = "/api/v1/security/mutations",
            TargetId = 57,
            DeploymentEpoch = Guid.NewGuid().ToString("D"),
            Fingerprint = new string('b', 64),
            CreatedUtc = DateTime.UtcNow
        });
        fixture.SaveInChild();
        var loaded = fixture.LoadInChild();
        Assert.Equal(fixture.Record.OperationId, loaded.OperationId);
        Assert.Equal(fixture.Record.Fingerprint, loaded.Fingerprint);
        var stale = fixture.CloneRecord();
        stale.TargetId++;
        Assert.Throws<InvalidOperationException>(() => fixture.Clear(stale));
        Assert.True(fixture.IntentExists);
        fixture.Clear(fixture.Record);
        Assert.False(fixture.IntentExists);
    }
}
