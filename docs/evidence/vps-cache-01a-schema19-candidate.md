# VPS-CACHE-01A — schema19 candidate, not acceptance

Base: `0dd7cd9ce8dc55bd8b8dd10d3b65a0a159cf2385`. Scope: [VPS-CACHE-01A](../roadmap/vps-cache-01-permissions.md).

The first draft implements the guarded CI-only schema19 migration and six set-based generation triggers. Existing schema18 Host admission is unchanged. No permission cache, production schema19 admission, deployment/package target, or database operation against a non-disposable target is introduced. Re-entry of schema19 is deliberately refused until the exact observed full fingerprint is independently reviewed and pinned. The migration grants only SELECT on the marker to the already-provisioned runtime role; provisioning/validator extension remains required before Host schema19 admission.

The added SQL gate requires fresh/upgrade hashes to match, injected rollback to leave schema18 and both journals intact, and four non-skipped real SQL tests (six-table DML/rollback/row counts; fingerprint/inventory; restricted password-replacement and tamper refusal; absent/exhausted marker rollback). Raw artifacts: `cache01-schema19-candidate`. The pre-existing test gates remain required. This is candidate discovery, not a full exact schema19 proof. No observed SQL fingerprint or CI result is claimed in this document.

Remaining before acceptance: independently pin observed exact full hash, guarded re-entry and drift/privilege rejection including maintained grants/validator, all admin/import/CLI writer coverage (including actual superuser rename and result sets), concurrent writers/readers and baseline/after latency/locks, package/runtime compatibility and runbooks, full final-HEAD CI and review. Do not merge an incomplete candidate or treat the candidate as schema19 production support. B: NOT REQUESTED.
