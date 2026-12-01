using System;
using MyDmsVn.Contracts;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

public sealed class CatalogRowVersionTests
{
    [Fact]
    public void Canonical_base64_round_trips_all_eight_bytes()
    {
        var bytes = new byte[] { 0, 1, 2, 127, 128, 253, 254, 255 };
        var encoded = CatalogRowVersion.Encode(bytes);
        Assert.Equal(Convert.ToBase64String(bytes), encoded);
        Assert.True(CatalogRowVersion.TryDecode(encoded, out var decoded));
        Assert.Equal(bytes, decoded);
        Assert.Throws<ArgumentException>(() => CatalogRowVersion.Encode(new byte[7]));
        Assert.Throws<ArgumentException>(() => CatalogRowVersion.Encode(new byte[9]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AAAAAAAAAAA")]
    [InlineData("AAAAAAAAAAA==")]
    [InlineData("AAAAAAAAAAB=")]
    [InlineData("AAAAAAAAAA =")]
    [InlineData("__________8=")]
    [InlineData("AAAAAAAAAAAA")]
    [InlineData("0000000000000000")]
    public void Invalid_or_noncanonical_tokens_are_rejected(string? token)
    {
        Assert.False(CatalogRowVersion.TryDecode(token, out var decoded));
        Assert.Empty(decoded);
    }

    [Fact]
    public void Every_existing_row_mutation_binds_the_observed_token_without_rewriting_legacy_intent()
    {
        var requests = new (string Kind, object Body)[]
        {
            ("Catalog.products.Update", new SaveProductRequest("P", "Product", "kg")),
            ("Catalog.warehouses.Update", new SaveWarehouseRequest("W", "Warehouse", null)),
            ("Catalog.employees.Update", new SaveEmployeeRequest("E", "Employee", null, null)),
            ("Catalog.customers.Update", new SaveCustomerRequest("C", "Customer", null, null, null)),
            ("Catalog.products.SetActive", false),
            ("Catalog.warehouses.SetActive", false),
            ("Catalog.employees.SetActive", false),
            ("Catalog.customers.SetActive", false)
        };
        const string a = "AAAAAAAAAAA=";
        const string b = "AAAAAAAAAAE=";
        foreach (var (kind, body) in requests)
        {
            var legacy = MasterWriteProtocol.CatalogRequestFingerprint(kind, 42, body);
            var first = CatalogRowVersion.VersionedFingerprint(kind, 42, body, a);
            Assert.Equal(first, CatalogRowVersion.VersionedFingerprint(kind, 42, body, a));
            Assert.NotEqual(first, CatalogRowVersion.VersionedFingerprint(kind, 42, body, b));
            Assert.NotEqual(first, CatalogRowVersion.VersionedFingerprint(kind, 43, body, a));
            Assert.NotEqual(first, legacy);
            Assert.Equal(legacy, MasterWriteProtocol.CatalogRequestFingerprint(kind, 42, body));
        }
        Assert.Throws<ArgumentException>(() => CatalogRowVersion.VersionedFingerprint(
            "Catalog.products.Create", 42, requests[0].Body, a));
        Assert.Throws<ArgumentException>(() => CatalogRowVersion.VersionedFingerprint(
            "Catalog.products.Update", 42, requests[1].Body, a));
        Assert.Throws<ArgumentException>(() => CatalogRowVersion.VersionedFingerprint(
            "Catalog.products.Update", 42, requests[0].Body, "invalid"));
    }
}
