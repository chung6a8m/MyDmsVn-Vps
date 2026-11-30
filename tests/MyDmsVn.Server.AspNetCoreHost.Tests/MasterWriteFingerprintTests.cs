using MyDmsVn.Contracts;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

public sealed class MasterWriteFingerprintTests
{
    [Fact]
    public void Typed_fields_preserve_boundaries_and_nulls()
    {
        var first = MasterWriteProtocol.CatalogFingerprint(MasterWriteProtocol.ProductUpdate, 3, "A", "B\nC", "kg");
        Assert.Equal(64, first.Length);
        Assert.Equal(first, MasterWriteProtocol.CatalogFingerprint(MasterWriteProtocol.ProductUpdate, 3, "A", "B\nC", "kg"));
        Assert.NotEqual(first, MasterWriteProtocol.CatalogFingerprint(MasterWriteProtocol.ProductUpdate, 4, "A", "B\nC", "kg"));
        Assert.NotEqual(first, MasterWriteProtocol.CatalogFingerprint(MasterWriteProtocol.ProductUpdate, 3, "A\nB", "C", "kg"));
        Assert.NotEqual(MasterWriteProtocol.CatalogFingerprint(MasterWriteProtocol.ProductUpdate, 3, (string?)null),
            MasterWriteProtocol.CatalogFingerprint(MasterWriteProtocol.ProductUpdate, 3, ""));
    }
}
