#if NET10_0_OR_GREATER
using System;
using System.Globalization;

namespace MyDmsVn.Server.Infrastructure.Security.Caching;

public sealed class PermissionCacheOptions
{
    public PermissionCacheOptions(bool enabled, int ttlSeconds = 300, int sizeMiB = 16)
    {
        if (ttlSeconds is < 1 or > 3600 || sizeMiB is < 1 or > 256)
            throw new InvalidOperationException("Invalid permission cache limits.");
        Enabled = enabled;
        AbsoluteExpiration = TimeSpan.FromSeconds(ttlSeconds);
        SizeBytes = sizeMiB * 1024L * 1024L;
    }

    public bool Enabled { get; }
    public TimeSpan AbsoluteExpiration { get; }
    public long SizeBytes { get; }

    public static PermissionCacheOptions Read(Func<string, string?> read)
    {
        var mode = read("MYDMSVN_PERMISSION_CACHE");
        if (mode is not (null or "disabled" or "enabled"))
            throw new InvalidOperationException("Invalid permission cache mode.");
        return new PermissionCacheOptions(mode == "enabled",
            ReadNumber("MYDMSVN_PERMISSION_CACHE_TTL_SECONDS", 300),
            ReadNumber("MYDMSVN_PERMISSION_CACHE_SIZE_MIB", 16));

        int ReadNumber(string name, int fallback)
        {
            var value = read(name);
            if (value == null) return fallback;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                throw new InvalidOperationException("Invalid permission cache numeric setting.");
            return parsed;
        }
    }
}
#endif
