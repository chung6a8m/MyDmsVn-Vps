# Permission cache handoff — VPS-CACHE-01C candidate

Authority: [OWN-VPS-07](../decisions/OWN-VPS-07.md), [design](../architecture/permissions-memory-cache.md), [roadmap](../roadmap/vps-cache-01-permissions.md). One native .NET 10 Host only. The Windows launcher explicitly pins cache-off and the packaged docs include this guide; no Desktop or database migration behavior changes in this increment.

## Admission and package identity

Select a reviewed binary from the successful exact-SHA [Linux package workflow](https://github.com/chung6a8m/MyDmsVn-Vps/actions/workflows/vps-08-linux-deploy.yml) or [Windows package workflow](https://github.com/chung6a8m/MyDmsVn-Vps/actions/workflows/windows-laptop-trial.yml). Record full source SHA, manifest digest, SQL engine and schema19 fingerprint, restricted principal and CI/benchmark artifact links. Use the existing [Linux deployment](vps-08-linux-deployment.md), [database preparation](prepare-trial-database.md) and [Windows trial](laptop-product-trial.md) procedures. The 01C branch is a candidate, not an approved package; record actual artifact identity at final review. Never edit the extracted package or store secrets in the manifest.

## Enable/disable on Linux

Keep disabled until the exact candidate's correctness, measurement and handoff gates are verified and the operator chooses opt-in. Drain/stop the Host; verify schema19 and maintained read-only runtime grants through the guarded tooling. The native Host requires the coordinated schema19 flags and validates capability/principal before listening. No migration or downgrade on startup.

Use the private systemd runtime environment (not a public example or a command line containing secrets):

| Setting | Default | Opt-in |
| --- | --- | --- |
| MYDMSVN_PERMISSION_GENERATION_SCHEMA | deployment-specific | enabled on exact schema19 |
| MYDMSVN_PERMISSION_CACHE | disabled | enabled |
| MYDMSVN_PERMISSION_CACHE_TTL_SECONDS | 300 | integer 1..3600 |
| MYDMSVN_PERMISSION_CACHE_SIZE_MIB | 16 | integer 1..256 |

Restart and verify service identity, health, login/session, explicit permission check, protected command and capabilities using a controlled test account. Perform grant/revoke only in a designated non-production test database. Check that new requests after commit see the new permission. Never use a protected/production system as the disposable CI test target. TTL controls residence, not freshness; size is accounting, not RSS.

To disable, drain, set MYDMSVN_PERMISSION_CACHE=disabled and restart. The runtime returns to the raw SQL authorization store; schema19 and its triggers remain. Do not downgrade schema. Failed startup/probe is an error, not permission denial or a reason to use cached grants. Use sanitized correlation IDs and the existing security/audit procedures.

## Restore, target change and maintenance

Drain and stop all requests before history rewind, restore, database replacement, or maintenance that can bypass triggers. Do not retain the old cache, switch live targets, disable triggers while serving, or manually reset the generation. Verify backup/restore and exact schema, enabled triggers, singleton, restricted grants and target identity. Restart with a fresh Host scope only after successful validation. No public flush endpoint. The disposable history simulation is not a physical backup/restore rehearsal.

## Measurement evidence and limits

The dedicated 01C SQL test gate requires exactly 11 executed/passed tests with zero failures or skips and preserves cache01c-acceptance.trx and cache01c-store-benchmark.json in the schema19 candidate artifact. Each of three rotated rounds measures 200 checks per mode against the same restricted SQL target and actor/key: off (0 probes, 200 raw snapshots), cold (400 probes, 200 raw snapshots), warm after one fill (200 probes, 0 raw snapshots). Scope allocation is outside the cold timing; managed memory/allocation/GC counters describe the process, not cache-only RSS. Preserve every sample and report p50/p95/p99 by round. The separate existing schema18/schema19 cache-off baseline records trigger/write costs. No thresholds assert a speedup.

A second benchmark records cache01c-http-benchmark.json: real Kestrel loopback requests with HTTPS admission rewrite and restricted SQL, including 200 off/warm checks and one first cold request per round. It counts actual delegated session validations, probes and snapshots; first-cold is a startup observation, not a robust percentile distribution. The CLI provisioning suite checks warm snapshots across actual bootstrap/rename/recovery and pre-listen cache-on composition. The existing simultaneous admin/import/DML writer test now alternates cache-off and cache-on rounds across multiple users/keys and records individual reader/writer durations and writer-session CPU/logical-read deltas in CACHE01_CONTENTION_JSON in cache01-generation.trx. These DMV deltas include counter-read overhead and do not measure exact lock duration.

The dedicated SQL diagnostic test captures actual production probe/snapshot statement CPU (microseconds), logical page reads and elapsed microseconds via SQL Server Extended Events, separately from latency timing. Marker capture covers both its table object ID and heap/B-tree (HoBT) IDs: KEY exclusive locks can report object_id=0 with the HoBT in associated_object_id, so an object-only filter misses them and can retain only table intention-exclusive locks. The nine off/cold/warm records must retain each true exclusive acquisition/release pair, including event sequences, timestamps and full resource, transaction, owner and lockspace identity. Unmatched events fail acceptance. An independently observed DMV blocking relationship gates rollback and must corroborate the paired marker resource. SQL tracing remains restricted to the disposable CI server and generated fixture app names.

The raw diagnostic bundle preserves metadata, exact session DDL, primary and writer-diagnostic event XML, and capture context before assertions, with a final preservation attempt on failure where capture is available. CI uploads this bundle before container cleanup. A separate always-run exporter writes available store, HTTP, XE and recovery arrays plus cache01c-evidence-summary.json before validation, including after a failed test command. It then enforces the exact 11/11 test gate, all nine expected round/mode pairs in each measurement family, sample/call-count and XE checks, and both recovery outcomes. Missing or malformed evidence returns failure; one invalid family must not suppress valid unrelated records. Preserved exports alone do not establish candidate acceptance.

The new same-Host Security mutation/import test warms both member entries, drops the selected real HTTP response at Kestrel after the committed handler, and verifies SQL journal/audit identity plus outcome lookup. A separate real SQL session termination at the commit boundary tests the uncertain error/rolled-back case, with no false terminal conclusion. It does not simulate a lost TDS COMMIT acknowledgement after commit. Both are distinct from the earlier post-COMMIT SQL error and simulated history tests. Applicable CI on the final candidate HEAD, raw diagnostic/recovery artifacts, and exact-source package identities must be inspected before closeout. No production benefit is asserted without the actual evidence. B: NOT REQUESTED; C/D deployment is not authorized by this candidate.
