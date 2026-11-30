using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MyDmsVn.Contracts;

public static class MasterWriteProtocol
{
    public const string Version = "master-write-v1";
    public const string Header = "X-MyDmsVn-Master-Write";
    public const string ProductUpdate = "Catalog.products.Update";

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
        writer.Write(Version);
        writer.Write(kind);
        WriteValue(writer, target);
        foreach (var field in fields)
            WriteValue(writer, field);
        return stream.ToArray();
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
