# VPS-CACHE-02C.3 — Native Customer empty-search cache candidate

Base main `305f1387bb8bf34f6e163fdb52852c14a4bdd864`, [02C.2 main closeout](https://github.com/chung6a8m/MyDmsVn-Vps/pull/74#issuecomment-7372518359). Customer empty-search PROVISIONAL GO from C1. Exact schema22 generation and cache-off writer qualification complete in A scope. Customer searched and both Employee modes NO-GO/DEFERRED.

Reuse the existing bounded cache protocol and storage; only Customer LookupAsync is decorated. All nonempty search and ineligible requests use existing SQL path. Explicit schema22 admission, canonical family selection, opt-in default disabled, existing Product/Warehouse behavior and scopes unchanged. No new schema/package defaults or inherited performance waiver. B NOT REQUESTED.

SQL-free native tests exercise all seven nonempty family combinations, old schema refusal, disabled selection, real Customer generated read handlers against substituted query/permission/session dependencies, validation/auth/correlation, searched bypass, list/detail/recovery and shared memory capacity. Final CI and actual SQL cache-on race, recovery, raw benchmark and package gates remain mandatory; this candidate is not qualified or merge-ready. No local .NET or SQL run claimed.

## Cache-on real SQL correctness candidate

Reuse the guarded disposable schema22 Upgrade fixture after C2's independent cache-off run. Eleven SQL cases cover actual restricted-writer commit/rollback, changed/empty results, deterministic old-fill and waiter crossing commit, observed DMV lock wait and cancellation, probe grant failure, offline history restart, literal search/limit parity, three-family isolation and actual HTTP mutation/journal/recovery. The shared mutation harness retains the C2 and B3 receipt formats and exports a distinct cache-on C3 JSONL with per-lookup generation probe/raw counters. Validate the 11 operations and 36 lookup receipts (18 pairs including warm-hit proof), plus exact nonempty TRX. Both C2 and C3 status remain mandatory; raw artifacts preserved on failure. Runtime results pending CI.
