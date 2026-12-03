# VPS-CACHE-02C.2 — Customer SQL generation and writer compatibility candidate

Base: `b70c0ae8cb467c89ae48f46004958e3e46c30569` (02C.1 closeout). [Main closeout](https://github.com/chung6a8m/MyDmsVn-Vps/pull/73#issuecomment-7370197871) and [screening review](https://github.com/chung6a8m/MyDmsVn-Vps/pull/73#issuecomment-7369781353). Only Customer empty-search is PROVISIONAL GO. Customer searched and both Employee modes remain NO-GO/DEFERRED.

## Candidate checkpoint (not schema admission)

- Two disposable schema21 databases, identical 500 synthetic Customers, verified TLS and restricted runtime login. Existing exact schema21 proof and both journals checked before candidate DDL.
- The isolated `022_CatalogLookupCustomerGeneration.candidate.sql` is the proposed immutable seed/NOCOUNT trigger. Test rollback between batches, then commit both batches together. Emit actual candidate full fingerprint, verify existing schema21 admission refuses candidate and both journals are still 21. The test-only DDL is deliberately not registered in production FluentMigrator or included in shipped packages; never use it against a customer database.
- Direct DML affected rows, multirow, zero-row, rollback, missing/exhausted generation, Product/Warehouse isolation, no Employee marker. Restricted role read-only marker grants, no ALTER. Actual native Customer repository create/update/profile/set-active, identity and rowversion, commit/rollback, active lookup, tagged SQL XE on both baseline and candidate.
- Three rotated pairs of 400 committed Customer profile updates, 50 warmups per block, pooled restricted login. No XE in timing blocks; raw samples, generation changes, independent verifier and exact nonempty TRX. Keep predeclared +20% mean/p95 per pair; any breach remains HOLD. Raw candidate receipts preserved even on failure.
- No native cache decorator/options/search/deployment default changes; no prior performance exception inherited. No local .NET or SQL runtime evidence.

## Mandatory work before C2 merge

Review the full fingerprint and raw SQL/XE/writer receipts on the final candidate, then promote byte-identical reviewed SQL to guarded migration 022 with full exact pinned schema22 fingerprint, prior-definition projection, exact journals, fresh/21 upgrade/re-entry/rollback/negative admission, restricted grants and all affected package/runbook selectors. Preserve schema21/older modes. Extend actual native HTTP mutation/journal/concurrency and bootstrap/writer inventories, cross-family race/deadlock/retry matrix and regression gates; verify final Full CI 12/12, raw TRX and packages. Do not merge this discovery-only checkpoint or treat it as a complete C2 implementation. Later C2/C3 runtime, recovery and mixed-workload qualification remain separate as appropriate. B NOT REQUESTED.
