using System;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.Infrastructure.Identity;

namespace MyDmsVn.Server.HttpHost.Security.Caching;

internal sealed class CachedPermissionStore : IPermissionStore
{
    private static readonly Meter Meter = new("MyDmsVn.PermissionCache");
    private static readonly Counter<long> Outcomes = Meter.CreateCounter<long>("permission_cache.operations");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("permission_cache.duration", "ms");
    private readonly Func<IPermissionCheckSession> _createSession;
    private readonly PermissionSnapshotMemoryCache _cache;

    internal CachedPermissionStore(IPermissionStore raw, IPermissionGenerationReader reader,
        PermissionSnapshotMemoryCache cache)
        : this(() => new SeparatePermissionCheckSession(raw, reader), cache) { }

    internal CachedPermissionStore(Func<IPermissionCheckSession> createSession, PermissionSnapshotMemoryCache cache)
    {
        _createSession = createSession;
        _cache = cache;
    }

    public async Task<PermissionSnapshot> GetSnapshotAsync(int userId, string permissionKey,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            await using var session = _createSession();
            var g0 = await Probe(session, cancellationToken).ConfigureAwait(false);
            var key = _cache.CreateKey(g0, userId, permissionKey);
            cancellationToken.ThrowIfCancellationRequested();
            if (_cache.TryGet(key, out var cached))
            {
                Count("hit");
                return cached;
            }

            Count("miss");
            var gate = _cache.Gate(key);
            var gateStarted = Stopwatch.GetTimestamp();
            var immediate = gate.Wait(0, cancellationToken);
            if (!immediate)
            {
                Count("gate_waited");
                // Do not occupy a pool slot or SQL session while waiting for
                // another fill. Reopen lazily for the mandatory waiter probe.
                await session.ReleaseConnectionAsync().ConfigureAwait(false);
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            try
            {
                // Observe only after entering the release-protected region.
                Observe("gate_wait", gateStarted);
                // A waiter may have crossed a committed grant/revocation.
                // Never use the previous generation's result in that case.
                if (!immediate && await Probe(session, cancellationToken).ConfigureAwait(false) != g0)
                    return await Bypass(session, userId, permissionKey, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (_cache.TryGet(key, out cached))
                {
                    Count("hit_after_miss");
                    return cached;
                }

                var snapshot = await Raw(session, userId, permissionKey, cancellationToken).ConfigureAwait(false);
                var g1 = await Probe(session, cancellationToken).ConfigureAwait(false);
                if (g0 != g1)
                    return await Bypass(session, userId, permissionKey, cancellationToken).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();
                Count(_cache.Publish(key, snapshot));
                return snapshot;
            }
            finally { gate.Release(); }
        }
        catch (OperationCanceledException)
        {
            Count("cancelled");
            throw;
        }
        catch
        {
            Count("error");
            throw;
        }
        finally { Observe("check", started); }
    }

    private async Task<long> Probe(IPermissionCheckSession session, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        Count("probe");
        try
        {
            var generation = await session.ReadCurrentAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (generation < 0)
                throw new InvalidOperationException("Invalid permission generation.");
            return generation;
        }
        finally { Observe("probe", started); }
    }

    private async Task<PermissionSnapshot> Raw(IPermissionCheckSession session, int userId, string permissionKey, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        Count("raw_snapshot");
        try
        {
            var snapshot = await session.GetSnapshotAsync(userId, permissionKey, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return snapshot;
        }
        finally { Observe("raw_snapshot", started); }
    }

    private Task<PermissionSnapshot> Bypass(IPermissionCheckSession session, int userId, string permissionKey, CancellationToken token)
    {
        Count("generation_changed");
        return Raw(session, userId, permissionKey, token);
    }

    private static void Count(string outcome) =>
        Outcomes.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
    internal static void Observe(string stage, long start) =>
        Duration.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds,
            new KeyValuePair<string, object?>("stage", stage));
}

internal static class PermissionCacheRegistration
{
    // Only native Host composition calls this; preserve all other registrations
    // and the raw store for authentication and transaction-owned authorization.
    public static IServiceCollection AddNativePermissionCache(this IServiceCollection services,
        PermissionCacheOptions options, string connectionString)
    {
        if (!options.Enabled) return services;
        services.AddSingleton(_ => new PermissionSnapshotMemoryCache(options));
        services.AddSingleton<IPermissionGenerationReader>(_ => new SqlPermissionGenerationReader(connectionString));
        services.Replace(ServiceDescriptor.Scoped<IPermissionStore>(provider =>
        {
            var raw = provider.GetRequiredService<SqlIdentityStore>();
            var reader = provider.GetRequiredService<IPermissionGenerationReader>();
            return new CachedPermissionStore(
                () => reader is SqlPermissionGenerationReader sql
                    ? sql.CreateCheckSession(raw)
                    : new SeparatePermissionCheckSession(raw, reader),
                provider.GetRequiredService<PermissionSnapshotMemoryCache>());
        }));
        return services;
    }
}
