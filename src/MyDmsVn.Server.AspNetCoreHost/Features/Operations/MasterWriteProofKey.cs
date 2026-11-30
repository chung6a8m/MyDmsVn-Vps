using System;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using MyDmsVn.Contracts;

namespace MyDmsVn.Server.HttpHost.Features.Operations;

internal sealed class MasterWriteProofKey(byte[] key)
{
    internal static MasterWriteProofKey? Load(IConfiguration configuration)
    {
        var value = configuration["MYDMSVN_MASTER_WRITE_HMAC_KEY"];
        if (string.IsNullOrEmpty(value)) return null;
        Span<byte> buffer = stackalloc byte[32];
        if (!Convert.TryFromBase64String(value, buffer, out var count) || count != buffer.Length ||
            Convert.ToBase64String(buffer) != value)
            throw new InvalidOperationException("Master-write HMAC key must contain 32 bytes in canonical base64.");
        try { return new MasterWriteProofKey(buffer.ToArray()); }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    internal byte[] Compute(string kind, int? target, params object?[] fields)
    {
        var bytes = MasterWriteProtocol.CanonicalIntent(kind, target, fields);
        try { return HMACSHA256.HashData(key, bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
