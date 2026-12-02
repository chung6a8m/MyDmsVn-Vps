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

## Initial candidate receipt and review fixes

Initial HEAD: `20a6932b8dbe08c886a2a52d5bd5e7686a6a2f76`, PR #67, [SQL run 46831973827](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46831973827), [raw ZIP 15581540158](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46831973827/artifacts/15581540158). 12/12 workflows succeeded, 8/8 generation cases and 1/1 cache-off baseline case per schema passed. ZIP SHA256 verified as `a4a904c36bdea76e6585d40c0a2f1c99946f5e50a5e2e2ec61627b0cfedef2c3`. Fresh/upgrade/re-entry all observed the full fingerprint `C354F865C61A1DD1521AE94CD0DAC94D076BEF405904168ED70178ACB1FA1AC6`; the injected fault preserved exact schema19 and both journals. Independent calculation from all 1,800 raw timing samples:

| Operation | schema19 mean/p50/p95/p99 ms | schema20 mean/p50/p95/p99 ms |
| --- | --- | --- |
| lookup limit25 | 1.3834/1.2612/1.6078/3.4436 | 1.2902/1.2172/1.4660/2.7629 |
| lookup limit200 | 2.3683/2.3174/2.8820/3.1567 | 2.1672/2.0521/2.6533/3.0484 |
| create/rollback | 2.8072/2.6807/3.4284/3.6275 | 2.8487/2.7198/3.3081/4.0417 |

Writer mean +1.48%; pooled writer p99 +11.4%; first trial p99 3.8929 to 10.6544 ms. No causal lookup speedup or performance acceptance inferred: schema19 was measured first; no concurrent workload in that baseline. Existing TRX proves the native repository writes, not actual provider SQL text. Review findings F67-01..06 therefore require additional evidence.

Review-fix implementation replaces discovery with a fixed, observed schema20 proof, retaining Security generation state checks and exact older schema paths. Explicit `MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA=enabled` requires the coordinated schema19 lineage; it selects exact schema20 and does not enable a lookup cache. Standalone migration uses ordinary guarded operator admission; Windows candidate manifest selects schema20, no implicit migration. Maintained SQL grants remain SELECT-only for both markers. New SQL cases verify drift/seed/privilege refusal, observed writer XE (raw event XML), actual bootstrap identity result, two-writer contention and journal replay/conflict/rollback generation behavior. Benchmark expands to five operations including update and set-active rollback. Planned final suite: 13 SQL generation cases, 1 baseline per schema with 3 trials each and 3,000 samples total. Review and final CI required; these new cases have not passed merely by being added. B: NOT REQUESTED.

## F67-07 verification and F67-PERF hold

Reviewed `92e8064c354da663f679af9f1d90873f866a0528`: Full CI 12/12; 13/13 generation SQL cases; both original baseline tests passed, all 3,000 timing samples retained and independently recomputed; 195 raw writer XE events; exact schema20 fingerprint unchanged; Windows 233/233 and Linux 61/61 payload hashes checked. F67-07 test-only remediation is verified; Master Write replay remains HTTP 409/Idempotency.KeyConflict, recovery returns COMMITTED, and Product/journal/generation remain unchanged. See [exact-HEAD review with artifact IDs and measurements](https://github.com/chung6a8m/MyDmsVn-Vps/pull/67#issuecomment-7339388579).

The original benchmark used fixed schema19→schema20 order. Lookup25 pooled p99 increased 66.10% on this HEAD (2.7006→4.4857 ms), largely in the first trial; prior review HEAD had a 138.89% increase. The writer p99 changes were mixed across HEADs and the last writer mean increase was 0.022–0.073 ms. No causal attribution, performance waiver or merge approval. The scoped direct-writer contention proof did not establish the exact marker resource or simultaneous journal writer/probe waits. Owner requested [focused performance qualification](vps-cache-02a1-focused-performance.md) in the same PR. Source-only new diagnostic, pending CI and review. Keep all original gates and results; no A2 work or B request.

## Source closeout — 2026-12-02

PR [#67](https://github.com/chung6a8m/MyDmsVn-Vps/pull/67) merged as `1877672bab8347393737b0936aef2bab8ee77cbf`. Final reviewed HEAD `57166f814e2a763d3f3af3a96daca7a2bc29d49b` and merge commit both have tree `72f6e6ba5e65b2feb893e165a6c84b7a289fd51f`; GitHub compare returned zero changed files. [Final review and disposition](https://github.com/chung6a8m/MyDmsVn-Vps/pull/67#issuecomment-7343044022) records the prior independent raw ZIP/TRX/XE verification and 12/12 PR workflows, with one bounded Desktop retry (37/37 numeric, 17/17 date); initial failure remains historical, root cause unknown. F67-PERF CLOSED within pinned tolerance, not an exception; F67-12 CLOSED as not reproduced, F67-11 CLOSED, F67-07 verified.

Rechecked current workflow API and job logs: all 11 push workflows on the exact main SHA succeeded; 33 successful jobs, 6 conditional skips, zero failures. [Native gate](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46865184285) includes 1329/1329 Host tests, 32/32 composition, 28/28 permission-cache protocol and 34/34 lookup tests, 57/57 native routes. [Windows product](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46865184445/artifacts/15595651534) and [Linux package](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46865184387/artifacts/15595618884) were uploaded on the exact main SHA. No claim of rehashing main ZIPs in this closeout. VPS-07B does not run on push: [final PR SQL run](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46859601097/job/143385053285) rechecked, 13/13 generation and 2/2 baseline, exact schema20 fingerprint, paired/mixed/attribution each 1/1. Prior [raw schema20](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46859601097/artifacts/15592837712) and [focused evidence](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46859601097/artifacts/15593512142) review: 3,000 baseline samples, 195 writer XE events, 24,000 paired samples, 25/25 aggregate criteria, 149/150 individual, mixed 4/4, 4,800 attribution samples. The exact-tree comparison binds these prior PR results to the merged source, not a second SQL execution on main. Earlier variance retained; no tolerance or correctness waiver.

A1 source closeout COMPLETE; live status in roadmap index. A2 and A3 separate. Cache runtime not implemented by A1, no cache enablement/customer change or production release. B NOT REQUESTED.
