# F67-PERF — Writer performance attribution (pre-registered diagnostic)

Base: reviewed `8549d4e535880cf226b762aa3ecebe897686444f`, [review](https://github.com/chung6a8m/MyDmsVn-Vps/pull/67#issuecomment-7341995734). Correctness and mixed marker proof were verified; Full CI 11/12, original paired 21/25 aggregate criteria, 121/150 individual comparisons. F67-PERF stays OPEN. No production change or Owner exception. Retain every prior run/artifact; see [original protocol](cache02a1-focused-perf-protocol.json).

## Raw evidence already observed

Independently read [64267d6 raw artifact 15590815545](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46852727723/artifacts/15590815545) and [8549d4e artifact 15591368826](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46855252126/artifacts/15591368826). Each has 24,000 client samples, 57,600 RPCs; correlate within each isolated sequential app-tagged pool by sorted event_sequence and exact reset+exec pattern (2 commands for lookup/set-active, 3 create/update), all 24,000 matches per run, same session within each group. No outlier removal. At 8549d4e schema19→20:

| Operation | Mean RPC ms | p99 RPC ms | p99 client ms | p99 signed residual ms |
| --- | --- | --- | --- | --- |
| Create | .3693→.4606 | .576→.673 | 7.5691→16.8406 | 6.9481→16.1588 |
| Update | .3591→.4456 | .524→.654 | 10.2074→13.9771 | 9.6703→13.4001 |
| SetActive | .0908→.1747 | .153→.279 | 6.6068→9.7478 | 6.4978→9.4468 |

Residual = individual client sample minus sum of that operation's observed RPC durations; compute percentiles separately (not subtraction of percentile values). SQL transaction-manager packets and client/driver/transport/scheduling are not fully captured by RPC completion, so residual is not proof of runner noise or client CPU. On 64267d6 mean RPC schema19→20 create .3062→.3869, update .2825→.3626, set-active .0860→.1612 ms. There is repeatable extra SQL work, but the large tail spike needs attribution.

## Pinned follow-up

[Protocol](cache02a1-writer-attribution-protocol.json) is fixed before the new run. Preserve the existing 6-pair 24,000-sample benchmark, 25 tolerance criteria, mixed 4-case gate and source/runtime unchanged. Run a separate real-SQL Fact after paired and before mixed mutates Product state, using the same two disposable SQL2022 fixtures, restricted role, actual repository methods and rollback. Four AB/BA pairs, 24 operation blocks, 20 warmups + 200 measured per block, 4,800 phase samples (800 per operation/schema). No trimming. Verify exact fingerprints, original Product snapshots and unchanged generation. Distinct application pool per block.

- Per-operation Stopwatch phases: factory/Create + BeginTransaction, repository resolution + actual write, Rollback, Dispose. Sum equals total; no instrumentation inside original Run. RPC duration/CPU/reads correlated by unique tag, sequence and exact command shape; no nested double-counting. Retain signed residuals and client-tail subgroup summaries.
- Trigger-specific cached stats from sys.dm_exec_trigger_stats and sys.dm_exec_query_plan: exact object/DB, plan handle, cached_time, execution count, total worker/elapsed time, logical reads/writes and cached plan XML before/after. Require stable plan identities and 200 executions per measured schema20 block; missing/recompiled/evicted plan is inconclusive/invalid, not zero overhead. Schema19 marker trigger absent. Cached plans are not actual operator runtime plans.
- Tagged sqlos.wait_info End events, raw XE metadata and duration/signal-duration in milliseconds, zero observed dropped events/buffers and contiguous sequence. Preserve per-type observed waits incl. WRITELOG/SOS_SCHEDULER_YIELD if present; this trace excludes external/unattributed waits, and does not assign every transaction-manager wait to a particular operation. Collect log-file IO counters and SQL scheduler runnable/pending counts at block boundaries. Log IO is database-wide, not precise per-operation cost.
- Before/after Linux runner wall/process CPU, GC counts, /proc/stat, load, CPU pressure, cgroup cpu.stat including throttling when present; missing optional runner counters explicitly null. These are correlations, not proof of host contention, and trace/phase instrumentation may perturb performance. No use of customer environment.
- Separate report writer-attribution-report.json, TRX, protocol bytes/hash, 24 raw block receipts, XE DDL/health/XML, wait metadata and completion receipt. Retain diagnostic errors and original paired/mixed reports regardless of failure. Diagnostic success requires evidence completeness, not a new numerical tolerance or a performance PASS. Original evaluator and all criteria remain authoritative; no rerun-until-green.

References: [SQL trigger DMV](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-views/sys-dm-exec-trigger-stats-transact-sql), [SQL Server wait_info](https://techcommunity.microsoft.com/blog/sqlserversupport/how-it-works-extended-event-sqlos-wait-info/316224). A scope only; B NOT REQUESTED. Actual CI, raw evidence review and cause disposition pending.
