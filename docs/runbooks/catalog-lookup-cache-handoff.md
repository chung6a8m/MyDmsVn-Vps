# Product lookup cache handoff — VPS-CACHE-02A

## Scope and admission

Single native ASP.NET Core Host, exact schema20, Product lookup only; no multi-host guarantee or change to Desktop net48, catalog list/detail/edit, operation recovery, inventory or costing. Schema20 full SHA256: `C354F865C61A1DD1521AE94CD0DAC94D076BEF405904168ED70178ACB1FA1AC6`. Use the existing primary read/write SQL connection with TLS validation and dedicated runtime principal (SELECT marker, supported trigger-compatible Product writes). Do not grant runtime control of markers, trigger DDL or additional writer permissions.

Default remains disabled, including the Windows trial launcher. Before considering opt-in, identify the exact package source SHA, manifest, final CI and A3 raw evidence. Obtain the existing operator-approved maintenance/backup admission for migration if required; no implicit migration or schema downgrade. Follow [product handoff](product-handoff.md), [database preparation](prepare-trial-database.md) and [migration instructions](vps-07b-sql-migration.md).

| Setting | Value / limit |
| --- | --- |
| MYDMSVN_CATALOG_LOOKUP_CACHE | disabled (default); enabled only after qualification and Owner deployment decision |
| MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES | products |
| MYDMSVN_CATALOG_LOOKUP_CACHE_SEARCH | disabled |
| MYDMSVN_CATALOG_LOOKUP_CACHE_TTL_SECONDS | 120 default; 1–3600 |
| MYDMSVN_CATALOG_LOOKUP_CACHE_SIZE_MIB | 16 default; 1–256 |

Keep existing coordinated web5, Desktop API, master-write, catalog rowversion, permission generation schema and catalog lookup generation schema admission settings. Permission cache enablement is independent. Keep existing HMAC key and SQL secret out of documents and evidence. Empty search only; nonempty search bypasses cache. Individual entry limit 64 KiB, fixed 64 stripes, 30-second cache path budget.

## Operation and recovery

Drain requests and stop the Host before changing cache settings, restoring/replacing/failing over a database, or any offline maintenance bypassing triggers. Check exact schema, trigger enablement, data history and principal grants; then restart with a new cache scope. Never reset a generation to force invalidation. Cache off is a Host configuration rollback, not a schema/trigger rollback. Probe failure is an error, not permission to serve stale data. Unknown writes use the existing [master write recovery](master-write-recovery.md), not cache inference or blind retry. For Linux, use the matching source runbook and exact Linux artifact/manifest; the Windows package carries this guide and remains cache-off.

## Qualification evidence

The candidate test uses disposable SQL Server 2022, loopback HTTP against actual native handlers, 250 synthetic Products, separate runtime and administrative identities and pooled connections for the measurement. Three rotated repetitions, 200 requests/block; schema19 and schema20 cache-off limits 25/200, schema20 cold/warm limits 25/200, mixed limits, unique search bypass, paired oversize-200 and mixed-write cache-off/on. Mixed-write workload commits 20 independent Product updates outside the returned pages, each transaction spans lookup initiation; measures reader and writer elapsed time and proves generation +20. Oversize names exceed 64 KiB accounting and are restored in the disposable fixture. Cold is a new test-only cache scope per request. Warm-200 requires admitted entries and actual XE proof of 200 generation probes and zero raw Product reads. Raw TRX, XML XE, per-request timings, per-category CPU/logical reads, GC/allocation/heap diagnostics and summary are preserved. XE overhead, loopback transport and synthetic fixture limit inference; no production latency/SLO claim or automatic performance acceptance. Separate correctness races exercise changed returned values, concurrent writers and oversized bypass. The reference candidate at 20ef045 passed CI and independent raw review; see PR #69 review comment 7347219780. Exact final package evidence remains required. Existing A1 writer baseline remains required.

The write-rate extension retains those 42 blocks and separately measures 0/0.1/1/5/10% Product writes across 2,000 mixed-limit HTTP reads/block: three rotated off/on pairs per rate without XE, then a separate off/on diagnostic sweep with XE. The writer is independent, uses an application-entry barrier (not proof of an actual SQL lock wait), and records SQL UPDATE, hold and COMMIT separately. Primary timing comparisons exclude trace overhead; XE measures command counts, CPU and logical reads. The low-rate writer sample is small; neither synthetic workload nor CI success alone constitutes production performance acceptance. Owner-approved F69-PERF scoped performance trade-off (OWN-VPS-10, 2026-12-02): Product empty-search cache targets read-dominant workloads, with 0–0.1% writes/reads as measured reference cases, not deployment thresholds. Mean and p95 improve in those cases; p99 varies and writer samples at 0.1% are sparse. At 1% p99 rises, at 5–10% p95 rises, and at 10% mean benefit is lost. Cold and oversize costs remain documented. Keep default disabled; enable only with a separate Owner deployment decision, use safe cache-off rollback if unsuitable. No auto-toggle, correctness waiver, production SLO or universal performance PASS.

Exact package bytes and final CI must be reviewed before acceptance. B (SQL2017 laptop): NOT REQUESTED. No production rollout, approval or automatic enablement.
