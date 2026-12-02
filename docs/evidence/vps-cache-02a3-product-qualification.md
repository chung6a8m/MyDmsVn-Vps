# VPS-CACHE-02A.3 — Product cache qualification candidate

Base: `ef17061d8cf5136b8eb65c38469229bc7b4a0e96`, A2 closeout. Source candidate only; no local .NET or SQL execution. Final CI and independent inspection of raw artifacts required.

- Correctness: planned 10 real-SQL cases (committed writer visibility, negative cache, late fill, waiter re-probe, rollback/cancellation, probe grant failure, history-scope change, search/oversize, cache-on list/detail and actual journal recovery). Lost ACK is an actual HTTP abort; postcommit cleanup failure is injected after actual SQL commit, not a claim of reproducing provider-specific disposal failure.
- Benchmarks: planned 2 tests, 30 blocks, 6000 HTTP requests; exact schema19 and schema20 off/cold/warm, mixed limits and search bypass, raw XE and independent summary. Concurrent-write and oversized latency blocks still required for full A3 qualification; existing real-SQL correctness and A1 writer baselines are not substitutes.
- CI: retain A1 generation and performance gates; require all new TRX and raw XE, preserve artifacts even on failure. No performance waiver; F68-01 history preserved. Final-HEAD package bytes, correctness results and performance disposition pending. See [handoff](../runbooks/catalog-lookup-cache-handoff.md).
- Windows trial remains disabled by explicit configuration. No new migrations, public cache-reset endpoint, customer DB change or multi-host claim. B: NOT REQUESTED.
