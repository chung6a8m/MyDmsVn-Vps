using System;

namespace MyDmsVn.Contracts;

/// <summary>Opaque SQL Server rowversion wire token, shared by net48 and net10.
/// Explicitly negotiated by the exact-schema17 Catalog runtime.</summary>
public static class CatalogRowVersion
{
    public const int ByteLength = 8;
    public const string Header = "X-MyDmsVn-Catalog-RowVersion";
    public const string Capability = "catalog-rowversion-v1";
    public const string ConflictCode = "Catalog.ConcurrencyConflict";
    public const string TerminalReason = "CatalogConcurrencyConflict";
    public static bool IsVersionedMutation(string kind) => kind is
        "Catalog.products.Update" or "Catalog.products.SetActive" or
        "Catalog.warehouses.Update" or "Catalog.warehouses.SetActive" or
        "Catalog.employees.Update" or "Catalog.employees.SetActive" or
        "Catalog.customers.Update" or "Catalog.customers.SetActive";
    public static string? EncodeOptional(byte[]? value) => value == null ? null : Encode(value);
    public const string FingerprintDomain = "catalog-rowversion-v1";

    public static string Encode(byte[] value)
    {
        if (value == null) throw new ArgumentNullException(nameof(value));
        if (value.Length != ByteLength) throw new ArgumentException("Expected eight rowversion bytes.", nameof(value));
        return Convert.ToBase64String(value);
    }

    // Require canonical padded Base64: no whitespace, aliases, hex, numbers or
    // alternative alphabets. No conversions to DateTime or signed integers.
    public static bool TryDecode(string? token, out byte[] value)
    {
        value = Array.Empty<byte>();
        if (token == null || token.Length != 12) return false;
        try
        {
            var decoded = Convert.FromBase64String(token);
            if (decoded.Length != ByteLength || !string.Equals(Encode(decoded), token, StringComparison.Ordinal))
                return false;
            value = decoded;
            return true;
        }
        catch (FormatException) { return false; }
    }

    // A new intent must bind the version the editor actually observed.
    // Never change historical master-write-v1 fingerprints or infer a token
    // from a later GET while recovering an existing operation.
    public static string VersionedFingerprint(string kind, int target, object request, string expectedRowVersion)
    {
        if (target <= 0) throw new ArgumentOutOfRangeException(nameof(target));
        if (!TryDecode(expectedRowVersion, out _))
            throw new ArgumentException("Invalid rowversion token.", nameof(expectedRowVersion));
        var fields = (kind, request) switch
        {
            ("Catalog.products.Update", SaveProductRequest p) =>
                new object?[] { FingerprintDomain, expectedRowVersion, p.Code, p.Name, p.Unit },
            ("Catalog.warehouses.Update", SaveWarehouseRequest w) =>
                new object?[] { FingerprintDomain, expectedRowVersion, w.Code, w.Name, w.Address },
            ("Catalog.employees.Update", SaveEmployeeRequest e) =>
                new object?[] { FingerprintDomain, expectedRowVersion, e.Code, e.Name, e.Phone, e.UserId },
            ("Catalog.customers.Update", SaveCustomerRequest c) =>
                new object?[] { FingerprintDomain, expectedRowVersion, c.Code, c.Name, c.Address, c.Phone, c.TaxCode },
            ("Catalog.products.SetActive", bool active) =>
                new object?[] { FingerprintDomain, expectedRowVersion, active },
            ("Catalog.warehouses.SetActive", bool active) =>
                new object?[] { FingerprintDomain, expectedRowVersion, active },
            ("Catalog.employees.SetActive", bool active) =>
                new object?[] { FingerprintDomain, expectedRowVersion, active },
            ("Catalog.customers.SetActive", bool active) =>
                new object?[] { FingerprintDomain, expectedRowVersion, active },
            _ => throw new ArgumentException("Unsupported versioned Catalog request.", nameof(request))
        };
        return MasterWriteProtocol.CatalogFingerprint(kind, target, fields);
    }
}
