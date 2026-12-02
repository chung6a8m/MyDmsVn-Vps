using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using MyDmsVn.Contracts;

namespace MyDmsVn.Server.Infrastructure.Catalog.Caching;

internal sealed class CatalogLookupQueryCache
{
    private static readonly Meter Meter = new("MyDmsVn.CatalogLookupCache");
    private static readonly Counter<long> Outcomes = Meter.CreateCounter<long>("catalog_lookup_cache.operations");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("catalog_lookup_cache.duration", "ms");
    internal static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(30);
    private readonly CatalogLookupCacheEligibility _eligibility;
    private readonly ICatalogLookupGenerationReader _reader;
    private readonly CatalogLookupMemoryCache _memory;
    private readonly TimeSpan _budget;

    public CatalogLookupQueryCache(CatalogLookupCacheEligibility eligibility,
        ICatalogLookupGenerationReader reader, CatalogLookupMemoryCache memory)
        : this(eligibility, reader, memory, DefaultBudget) { }

    internal CatalogLookupQueryCache(CatalogLookupCacheEligibility eligibility,
        ICatalogLookupGenerationReader reader, CatalogLookupMemoryCache memory, TimeSpan budget)
    {
        if (budget <= TimeSpan.Zero || budget > DefaultBudget) throw new ArgumentOutOfRangeException(nameof(budget));
        _eligibility = eligibility;
        _reader = reader;
        _memory = memory;
        _budget = budget;
    }

    internal async Task<IReadOnlyList<CatalogLookupDto>> GetOrLoadAsync(CatalogLookupFamily family,
        CatalogLookupRequest request, Func<CancellationToken, Task<IReadOnlyList<CatalogLookupDto>>> load,
        CancellationToken cancellationToken)
    {
        var search = SqlCatalogPageReader.NormalizeSearch(request.Search);
        if (Transaction.Current != null || !_eligibility.IsEligible(family, search, request.Limit))
        {
            Count(family, "ineligible");
            return await Raw(family, load, cancellationToken, enforceBudget: false).ConfigureAwait(false);
        }

        var start = Stopwatch.GetTimestamp();
        using var deadline = new CancellationTokenSource(_budget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var token = linked.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            var g0 = await Probe(family, token).ConfigureAwait(false);
            var key = _memory.CreateKey(family, g0, search, request.Limit);
            token.ThrowIfCancellationRequested();
            if (_memory.TryGet(key, out var snapshot))
            {
                Count(family, "hit");
                return snapshot.Rows;
            }

            Count(family, "miss");
            var gate = _memory.Gate(key);
            var gateStart = Stopwatch.GetTimestamp();
            var immediate = gate.Wait(0, token);
            if (!immediate)
            {
                Count(family, "gate_waited");
                await gate.WaitAsync(token).ConfigureAwait(false);
            }
            try
            {
                Observe(family, "gate_wait", gateStart);
                // Waiting may cross a commit. Do not use a previously
                // observed generation after waiting, even on a cache hit.
                if (!immediate && await Probe(family, token).ConfigureAwait(false) != g0)
                    return await Bypass(family, load, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (_memory.TryGet(key, out snapshot))
                {
                    Count(family, "coalesced_hit");
                    return snapshot.Rows;
                }

                snapshot = new CatalogLookupSnapshot(await Raw(family, load, token).ConfigureAwait(false));
                var g1 = await Probe(family, token).ConfigureAwait(false);
                if (g0 != g1)
                    return await Bypass(family, load, token).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();
                Count(family, _memory.Publish(key, snapshot));
                return snapshot.Rows;
            }
            finally { gate.Release(); }
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            Count(family, "budget_exhausted");
            throw new TimeoutException("Catalog lookup cache-path budget exhausted.", error);
        }
        catch (OperationCanceledException)
        {
            Count(family, "cancelled");
            throw;
        }
        catch
        {
            Count(family, "error");
            throw;
        }
        finally { Observe(family, "lookup", start); }
    }

    private async Task<long> Probe(CatalogLookupFamily family, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Count(family, "probe");
        var started = Stopwatch.GetTimestamp();
        try
        {
            var generation = await _reader.ReadCurrentAsync(family, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (generation < 0) throw new InvalidOperationException("Invalid Catalog lookup generation.");
            return generation;
        }
        finally { Observe(family, "probe", started); }
    }

    private static async Task<IReadOnlyList<CatalogLookupDto>> Raw(CatalogLookupFamily family,
        Func<CancellationToken, Task<IReadOnlyList<CatalogLookupDto>>> load, CancellationToken token, bool enforceBudget = true)
    {
        if (enforceBudget) token.ThrowIfCancellationRequested();
        Count(family, "raw_lookup");
        var started = Stopwatch.GetTimestamp();
        try
        {
            var rows = await load(token).ConfigureAwait(false);
            if (enforceBudget) token.ThrowIfCancellationRequested();
            return rows;
        }
        finally { Observe(family, "raw_lookup", started); }
    }

    private static Task<IReadOnlyList<CatalogLookupDto>> Bypass(CatalogLookupFamily family,
        Func<CancellationToken, Task<IReadOnlyList<CatalogLookupDto>>> load, CancellationToken token)
    {
        Count(family, "generation_changed");
        return Raw(family, load, token);
    }

    private static void Count(CatalogLookupFamily family, string outcome) =>
        Outcomes.Add(1, new KeyValuePair<string, object?>("family", family.Token()),
            new KeyValuePair<string, object?>("outcome", outcome));
    private static void Observe(CatalogLookupFamily family, string stage, long start) =>
        Duration.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds,
            new KeyValuePair<string, object?>("family", family.Token()),
            new KeyValuePair<string, object?>("stage", stage));
}
