# Product resilience implementation plan

Spec: [approved scope](../specs/2026-12-04-product-resilience.md).
Base: main `a6e22a055f89f348bffc4416b9bff688180978e1`.

## Global Constraints

- Owner explicitly authorized implementation of all three tasks on 2026-12-04. Work in isolated feature branches; publish reviewable PRs, do not merge main or operate deployed systems.
- OWN-VPS-06 remains authoritative. B: NOT REQUESTED. Missing local Windows/SQL environments is not permission to claim runtime PASS or skip existing CI gates.
- Preserve existing authorization, transaction, journal/idempotency, inventory/costing and wire behavior except the explicit feature changes; Desktop stays net48 and native Host net10.0.
- Historical SQL migrations and golden fixtures remain immutable. New schema capability requires an additive migration, explicit selection, least-privilege admission and an observed exact fingerprint.
- Never clear a pending fence from a bare error/status, missing journal, timeout or cancellation. Never automatically resend a draft or unknown operation.
- Respect repository encodings/line endings. Keep secrets and sensitive payloads out of diagnostics, PRs and artifacts.
- Add meaningful behavioral tests for the changed safety properties. Keep final-HEAD CI and non-empty test discovery; preserve all real failures and skips.

## Task 1 — VPS-RESILIENCE-01: credential and session lifecycle

Implement administrative SetPassword and recover-superuser revocation in the same transaction as the credential write. Existing sessions are the authoritative family boundary, so revoke active target families (and their refresh rows consistently where appropriate), clamp timestamps to schema invariants, preserve other users, and preserve rollback. Reuse current grants and schema; no migration is expected for these product entry points.

Prevent the verified-old-password/issue-new-session race. Carry an internal, non-wire verified-credential proof from LoginCommandHandler to session issuance, and compare the exact tuple under the existing user lock before issuing. Bind proof to its user identity. Do not log, serialize or place the proof into JWT claims. Remove any product issuance path that bypasses this check. Normal successful rehash passes its replacement tuple; CAS-loss follows the existing revalidation policy. Update native, retained legacy and Local adapter callers without changing their public wire output.

Read the full reset, login, rehash, session issuance and rotation call chains before editing. Keep lock order compatible with Users -> session -> refresh. A partially failed revocation must roll back the credential change. Existing disable/re-enable and refresh-replay handling remain unchanged.

Tests: multiple old sessions fail access/refresh after reset and recovery; unrelated user unaffected; new credential can login; pre-reset verified proof rejected after commit; login issuance before reset is revoked; reset rollback retains old credential and sessions; ordinary rehash and CAS-loss behavior; no proof leakage in native/legacy responses. Wire focused real-SQL cases into an existing disposable CI job with non-empty TRX evidence; do not report skipped SQL as pass.

Update the Security administration runbook and live roadmap with exact feature state. Implement and self-review, commit task changes, and write task report with commands/results and all limitations. Root coordinates PR/CI and independent review.

## Task 2 — VPS-RESILIENCE-02: certified Security revision rejection

Cover non-create Security mutations and permission-import apply operations that actually fail with the existing SQL Security revision conflict. Preserve both target and related-role expected revisions for membership operations. Keep current permission and target validation ordering.

Introduce a guarded additive schema23 capability using the existing Catalog conflict certificate pattern. Historical scripts 001-022 remain unchanged. After an actual mapped revision failure and confirmed rollback, a fresh certifying transaction must reacquire the operation identity lock, revalidate the active actor/session and exact current permission, check epoch and competing dispositions, and prove the relevant staleness independently under ordered locks before recording a fixed Security.RevisionConflict NOT_EXECUTED terminal. Alternatively use a reviewed same-transaction sentinel design if it preserves immutable history and authorization; do not weaken evidence requirements. If any proof fails, retain UNKNOWN. Never overwrite a competing COMMITTED or terminal disposition.

The runtime receives execute permission only on the narrow procedure; do not grant general operator or terminal/audit DML rights. Extend journal/read/HTTP response rejection metadata and exact schema admission, grants, guarded migration, package selection and affected runbooks. Measure full schema23 fingerprint from fresh/upgrade/reentry disposable SQL; pin only the observed value and rerun final gates. Keep supported older schema behavior coherent.

Desktop must validate exact protocol/operation/epoch/actor/proof/kind/method/route/case and rejection reason, then obtain the authorized current baseline before clearing the same pending record under unchanged session identity. Support immediate rejection and restart recovery. Keep dirty edits; require explicit reload/review/new intent. Membership reload includes related role; import preview is invalidated appropriately. No blanket error-to-NOT_EXECUTED conversion.

Tests: genuine stale user/role/related role/import; matching revision, missing target, revoked permission/session and invalid identity cannot certify; no business mutation/security-generation bump on rejection; transaction rollback; concurrent retry/disposition; lost ACK and restart; restricted-principal denial; fresh/upgrade/reentry/fault rollback/drift; Desktop wrong certificate, changed session, unavailable baseline and timeout remain fenced. Retain Catalog and cache regression gates.

Commit task changes and write report with observed schema/evidence and limitations. Root coordinates staged PR qualification when the fingerprint requires CI execution.

## Task 3 — VPS-RESILIENCE-03: durable Sales editor drafts

Implement a versioned Sales editor checkpoint separate from the HTTP pending operation store. Bind it to canonical configured origin, exact actor identity and Windows owner. Use CurrentUser DPAPI, private ACL/reparse defenses, bounded input, same-directory durable atomic replacement and multi-process coordination following established pending-store conventions. Serialize editor state, including original SaleId/row version/line IDs and uncommitted editable values; do not require valid totals or force numeric/date parsing to save a draft. Persist only dirty work, not initial empty or clean loaded documents.

Capture snapshots on the UI thread. Checkpoint first-dirty and coalesced changes within a bounded interval while typing, and before navigation/dispatch/scrub. State clearly that recovery reaches the last successful durable checkpoint. Storage failures must be visible and must not silently claim protection. Prevent stale background writes or deletes from replacing a newer editor's draft; make a competing editor's retained draft explicit.

Offer explicit restore/review, discard or later after original-user authentication and current permission checks. Do not automatically restore on control activation or leak another actor's draft existence on the login screen. Preserve original document version for existing dirty Drafts; do not rebase on fresh server data automatically. Switching actor hides other drafts. Apply actual completed close/discard/logout decisions atomically; canceled navigation must not discard. Failed/unknown saves retain enough review state.

Before any mutating dispatch, durably transition the matching draft revision to submitted/review-only state, preferably bound to the assigned operation identity. Failure to record that barrier blocks dispatch. A crash after the HTTP layer clears a committed pending intent but before editor acknowledgment must never reopen that snapshot as a new unsent Sale. Only positive not-dispatched evidence can undo the submission barrier. Actual success retires only the submitted revision; preserve a newer edited revision. Existing UNKNOWN/recovery remains authoritative and restoration sends no HTTP mutations.

Tests: process crash and restart after a durable checkpoint; raw invalid numeric/date buffers; same actor restore, cross actor/origin isolation; unsupported/corrupt/tampered/reparse/ACL failures; successful/discard cleanup and canceled navigation retention; stale writes/deletes and two instances; original version conflict retained; crashes before send, after submitted barrier and after HTTP acknowledgment before UI cleanup; no automatic resend or duplicate Create. Execute Windows DPAPI/process tests through the existing appropriate CI job with exact non-empty selection. Update Sales recovery runbook and live roadmap.

Commit task changes and report actual commands, outcomes, risks and evidence; root performs task review and final combined review.
