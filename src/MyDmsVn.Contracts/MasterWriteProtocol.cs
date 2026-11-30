using System;
using System.IO;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace MyDmsVn.Contracts;

public static class MasterWriteProtocol
{
    public const string Version = "master-write-v1";
    public const string Header = "X-MyDmsVn-Master-Write";
    public const string ProductUpdate = "Catalog.products.Update";

    private static readonly string[] CatalogFamilies = { "products", "warehouses", "employees", "customers" };

    public static IReadOnlyList<string> CatalogKinds { get; } = Array.AsReadOnly(
        CatalogFamilies.SelectMany(family => new[] { "Create", "Update", "SetActive" }
            .Select(action => "Catalog." + family + "." + action)).ToArray());

    public static MasterWriteScope? Scope(string kind)
    {
        if (!CatalogKinds.Contains(kind, StringComparer.Ordinal)) return SecurityWriteProtocol.Scope(kind);
        var parts = kind.Split('.');
        var route = "/api/v1/catalog/" + parts[1];
        return parts[2] switch
        {
            "Create" => new MasterWriteScope("POST", route, false),
            "Update" => new MasterWriteScope("PUT", route + "/{id}", true),
            "SetActive" => new MasterWriteScope("PUT", route + "/{id}/active", true),
            _ => null
        };
    }

    public static string CatalogRequestFingerprint(string kind, int? target, object request) =>
        CatalogFingerprint(kind, target, request switch
        {
            SaveProductRequest p => new object?[] { p.Code, p.Name, p.Unit },
            SaveWarehouseRequest w => new object?[] { w.Code, w.Name, w.Address },
            SaveEmployeeRequest e => new object?[] { e.Code, e.Name, e.Phone, e.UserId },
            SaveCustomerRequest c => new object?[] { c.Code, c.Name, c.Address, c.Phone, c.TaxCode },
            bool active => new object?[] { active },
            _ => throw new ArgumentException("Unsupported Catalog request.", nameof(request))
        });

    public static string CatalogFingerprint(string kind, int? target, params object?[] fields)
    {
        using var hash = SHA256.Create();
        return BitConverter.ToString(hash.ComputeHash(CanonicalIntent(kind, target, fields)))
            .Replace("-", "").ToLowerInvariant();
    }

    // BinaryWriter uses little-endian integers and length-prefixed UTF-8. Field order
    // belongs to each operation kind. Whitespace and Unicode spelling remain significant.
    public static byte[] CanonicalIntent(string kind, int? target, params object?[] fields)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, new UTF8Encoding(false, true));
        try
        {
            writer.Write(Version);
            writer.Write(kind);
            WriteValue(writer, target);
            foreach (var field in fields)
                WriteValue(writer, field);
            return stream.ToArray();
        }
        finally { Array.Clear(stream.GetBuffer(), 0, (int)stream.Length); }
    }

    private static void WriteValue(BinaryWriter writer, object? value)
    {
        switch (value)
        {
            case null: writer.Write((byte)0); break;
            case string text: writer.Write((byte)1); writer.Write(text); break;
            case int number: writer.Write((byte)2); writer.Write(number); break;
            case bool flag: writer.Write((byte)3); writer.Write(flag); break;
            case long number: writer.Write((byte)4); writer.Write(number); break;
            default: throw new ArgumentException("Unsupported operation intent field.", nameof(value));
        }
    }
}

public sealed class MasterWriteScope(string method, string route, bool requiresTarget)
{
    public string Method { get; } = method;
    public string Route { get; } = route;
    public bool RequiresTarget { get; } = requiresTarget;
    public string RouteFor(long? target) => Route.Replace("{id}", target?.ToString(CultureInfo.InvariantCulture) ?? "");
}
