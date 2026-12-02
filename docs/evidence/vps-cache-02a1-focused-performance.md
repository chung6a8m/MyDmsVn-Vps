# VPS-CACHE-02A.1 — Focused Performance Qualification

Scope: F67-PERF in [PR #67](https://github.com/chung6a8m/MyDmsVn-Vps/pull/67), based on reviewed HEAD 92e8064c354da663f679af9f1d90873f866a0528. The exact prior [review](https://github.com/chung6a8m/MyDmsVn-Vps/pull/67#issuecomment-7339388579) verifies correctness and packages, not resolution of the tail-latency finding. This new diagnostic supplements the original 13-case SQL generation gate, 2 baseline TRX and 3,000 samples. No production migration, schema fingerprint, Host, writer, permissions or cache runtime change. Live status belongs only to the [roadmap index](../roadmap/README.md).

## Pre-registered workload (before CI execution)

Machine-readable [protocol v1](cache02a1-focused-perf-protocol.json) is committed with the diagnostic, copied verbatim into its raw artifact and hashed with source HEAD, checkout tree, workflow run and attempt. The new test runs only on the approved disposable SQL2022 TLS container. It creates independent schema19 and schema20 databases from fresh schema19, populates both with exactly 250 active synthetic Products (stable Code/Name/Unit/ID ordering, fixed creation timestamp) and upgrades only the second database through the existing guarded migration. No downgrade, existing customer database or schema shortcuts. Both have maintained restricted runtime roles, identical relevant database options and fullscan Product statistics. Verify exact schema fingerprints, journals, logical fixture equality and per-database Product snapshots including rowversions before and after. Original DB admission checks remain unchanged.

| Parameter | Pinned value |
| --- | --- |
| Schema order | Six pairs, 19→20 / 20→19 repeated three times |
| Per block per operation | 50 warmups, 400 timed operations |
| Operations | Actual raw native Lookup limit25/200, Create/Update/SetActive via repository and rollback |
| Counts | 12 measured blocks × 5 operations × 400 = 24,000 timed samples; 3,000 warmup operations excluded by design |
| Cache/pooling | Both cache off; pooling enabled, unique application tag/pool per operation/block |
| Measurement | Stopwatch elapsed ms incl. pool checkout/transaction rollback; all samples retained |
| SQL work | Top-level RPC and SQL batch completions only; unique tags, raw XE XML/DDL, dropped-event/buffer counts, CPU microseconds, logical reads, commands per timed operation; no nested statement double counting |
| SQL work limitations | Includes driver/pool commands on the tagged connections; excludes unobserved transaction-manager/internal/background work; not whole SQL instance CPU/IO. XE instrumentation is symmetric. |
| Latency summary | Mean, p50, p95, p99 (nearest-rank), max and all pair/pooled observations; no outlier trimming |

The baseline is intentionally the same 250-row synthetic workload as the previous A1 runs; this is an attribution-oriented CI diagnostic, not a representative production SME dataset or endpoint benchmark. The real HTTP/cache-on/off/cold/warm and broader workload/memory qualification stays in A3.

## Tolerance pre-registration

This is a conservative engineering review guard for the new paired experiment, not a production SLA or retroactive waiver. No numeric performance tolerance had been approved earlier. The following proposed diagnostic tolerances are selected before the new execution to combine relative degradation with a small absolute allowance for sub-millisecond noise/trigger work. Allowed increase = max(absolute allowance, relative × schema19 value). Negative deltas are not evidence of cache benefit.

| Metric | Relative | Absolute allowance |
| --- | ---: | ---: |
| Mean elapsed | 10% | 0.25 ms |
| p95 elapsed | 15% | 0.50 ms |
| p99 elapsed | 20% | 1.00 ms |
| SQL CPU per operation | 25% | 250 microseconds |
| SQL logical reads per lookup | 10% | 2 pages |
| SQL logical reads per rolled-back writer | 30% | 12 pages |

Each operation/metric must meet both pooled tolerance and median of its six paired normalized deltas ≤1 (delta divided by allowed increase). Individual pair breaches are counted and preserved even if the aggregate guard meets tolerance; review the actual tail and repeatability before merging. Any pooled or median paired breach => REVIEW_REQUIRED and nonzero focused gate. Missing/malformed/incomplete evidence => EVIDENCE_INVALID and nonzero gate. No threshold adjustment on the basis of observed new results. Correctness, evidence integrity, and existing CI gates are never waived by a performance tolerance. The Owner can review the proposed tolerance separately; no performance exception or release approval is inferred.

## Mixed writer/probe contention

After the paired test (so it cannot alter baseline data), schema20 executes four deterministic scenarios against distinct Product rows with actual restricted SQL connections and native HTTP Master Write update:

| Direct writer | Journal writer | Expected final generation delta |
| --- | --- | ---: |
| COMMIT | COMMIT | +2 |
| COMMIT | Injected journal rollback | +1 |
| ROLLBACK | COMMIT | +1 |
| ROLLBACK | Injected journal rollback | 0 |

Hold the direct transaction after its trigger increments the marker. Start a separate fresh autocommit committed marker read (READCOMMITTEDLOCK) and the native journal writer. Before releasing the direct transaction, SQL must show both lock wait requests and the same exclusive marker resource (database ID, object/HoBT, type, resource description), with independent session IDs and a blocking chain reaching its owner. Preserve the actual DMV request/lock rows and marker partitions. No success based on a sleep alone. Release only after observing the barrier; verify allowed committed probe value, final generation, Product name and rowversion, journal count and absence of a terminal row. For injected rollback, identify SQL error 547 carrying the exact temporary journal CHECK constraint in the tagged raw XE (not merely a failed HTTP response). Reject deadlock/lock timeout; measure completion elapsed and observed top-level SQL work per role. These barrier-controlled elapsed times include the intentional hold, polling, HTTP and connection overhead, not production contention latency. No claim about all possible locks or workload sizes.

## Gate and preservation

Run the paired and mixed tests in sequence, one Fact each; require 1/1 per TRX and all four mixed cases in their raw evidence. Preserve the original schema20 candidate artifact and existing CACHE01 gates. New artifact name: cache02a1-focused-perf. Retain protocol, provenance, migration receipts, raw snapshots, all timing vectors, event-file XML with file block offsets/event sequence and XE health, lock DMV snapshots, mixed outcomes, TRX, evaluator JSON and exit receipt on success/failure. SQL Server file offsets identify file blocks and may repeat across events; use event sequence, not file offset uniqueness, for identity. No secrets/real customer payloads.

The Python evaluator independently rechecks completeness, computes metrics, matches marker owner and waiter resources/chain, verifies exact injected error and all outcome invariants, and applies only the pre-registered tolerance. Unit tests exercise thresholds, non-finite/missing samples, loss/misattributed/nested/duplicate XE events and resource identity. Actual final-HEAD execution and raw review are required; passing this diagnostic is not automatic A1 completion, cache enablement, B acceptance or permission to merge. B NOT REQUESTED.

## F67-08 / F67-09 remediation

Exact-HEAD review of `df417768d81672258aee89955f8e22b426586574` ([review](https://github.com/chung6a8m/MyDmsVn-Vps/pull/67#issuecomment-7339958569)) found 11/12 CI, original 13/13 SQL and 3,000 samples verified, paired 1/1 and 24,000 samples/57,600 raw RPC events verified with 25/25 comparisons independently within the unchanged pinned tolerance. Mixed test failed before its first case because `DB_ID()` returns SQL smallint, not the Int32 expected by the strict scalar helper. The focused combined gate was EVIDENCE_INVALID; mixed 0/4 NOT RUN. F67-08 explicitly converts only that scalar to int. F67-09 exports `paired-qualification.json` before evaluating mixed evidence; `qualification.json` retains paired metrics/findings plus separate pairedStatus/mixedStatus and remains EVIDENCE_INVALID/nonzero for failed/missing/invalid mixed evidence. A passing mixed test cannot waive a paired tolerance breach. Regression tests cover these failure boundaries including stale paired output. Protocol bytes/tolerance, production runtime and all prior correctness/acceptance gates are unchanged. New final-HEAD execution and independent raw review required, not a claim of PASS. B NOT REQUESTED.

## F67-10 — mixed XE session compatibility

On `9ee8daebd0e88fc5c901541bab82abcccdc04b4b`, 11/12 workflows succeeded. Original SQL 13/13 and baseline 3,000 samples verified; focused paired 1/1 with 24,000 samples, 57,600 raw RPC events, 25/25 pooled/median tolerance comparisons and 150/150 individual comparisons independently verified. Both `paired-qualification.json` and combined `qualification.json` retain the metrics. F67-08 and F67-09 verified: mixed setup progressed beyond the corrected scalar, and combined verdict remained EVIDENCE_INVALID when mixed failed. Mixed 0/4 NOT RUN; SQL Server rejected creating the mixed XE session because `sqlserver.error_reported` cannot be combined with `NO_EVENT_LOSS` ([run 46845374897](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46845374897), [raw artifact 15586761753](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46845374897/artifacts/15586761753)). This is a diagnostic harness error, not demonstrated runtime contention failure. Mixed trace alone now uses `ALLOW_SINGLE_EVENT_LOSS` to permit the error event; paired trace remains `NO_EVENT_LOSS`. No actual loss is accepted: the original zero dropped-event/buffer check and all four lock/rollback/error-547 predicates remain mandatory, and the evaluator additionally rejects missing initial/interior event sequence numbers. New unit test checks both dropped counters, missing sequence, and mixed-only error admission. Keep protocol/tolerance and all previous correctness gates unchanged. New exact-HEAD CI and raw review required before closeout. B NOT REQUESTED.
