# VPS-CACHE-02A.1 — schema20 candidate evidence boundary

Baseline: `e62751a5728b677b3ae4c3ac2bd5130698da139d` (schema19, CACHE-01C closeout). Scope: [roadmap](../roadmap/vps-cache-02-catalog-lookups.md) Task A1. Live status remains solely in the [roadmap index](../roadmap/README.md).

## Candidate implementation

- Append-only 020 with a Product-only seed, binary-collated exact family tokens, nonnegative marker and a set-based I/U/D trigger. No rows affected means no bump; missing or exhausted marker fails the mutation. NOCOUNT preserves initiating DML count.
- Schema20 CLI is intentionally **CI-only**: verified-TLS localhost, SQL sa, existing ephemeral CI safeguards, and exactly the two named Catalog lookup candidate databases. Legacy DbUp and the native Host retain their existing schema admission. No operator schema20 migration or cache enablement.
- Guarded fresh/upgrade/rollback/re-entry qualification emits a candidate full definition hash from SQL, requires the independent fresh receipt on re-entry, and rejects disabled triggers. A subsequent change must pin the actual hash and implement exact supported admission; never use the discovered hash as a production expected value.
- Existing SQL bootstrap Product insert is adapted to OUTPUT INTO with an explicit returned identity. Actual restricted LINQ-to-DB repository create/update/set-active and raw query paths are exercised against the candidate. Other schema-pinned historical fixtures are unchanged.

## Pre-registered cache-off baseline

The same source and 250 active synthetic Products are used before and after the trigger migration. Pooling enabled; actual raw repository, no lookup cache; 3 trials each schema, 10 warmups and 100 timed samples of each limit 25 and 200 read plus create/rollback per trial. Raw timings and p50/p95/p99 are retained. No arbitrary performance threshold or latency PASS is inferred from this A1 diagnostic. It is not a replacement for the final A3 endpoint/workload/writer/CPU/lock qualification. Any material regression needs review before supported schema20 admission.

## Candidate gates

`CatalogLookupCacheGenerationSqlTests`: 8 expected cases including fresh/upgraded hash, dual journals and old Host refusal; multirow/no-op/zero-row/rollback; missing/overflow; exact family aliases; actual restricted native writer and marker grant. `CatalogLookupCacheBaselineSqlTests`: one case per schema, six raw trials total. The CI step verifies non-empty TRX and saves raw evidence even on failure. The 8 and 6 figures are planned discovery counts, not a claim of passing execution.

Not yet established: actual SQL full fingerprint, final HEAD CI, full writer inventory and observed provider SQL, journal-only replay/conflict, supported schema/principal and packaging, Product cache implementation, HTTP permission/validation parity, deterministic cache races, contention and off/cold/warm qualification. B NOT REQUESTED. No database outside the disposable workflow is modified.
