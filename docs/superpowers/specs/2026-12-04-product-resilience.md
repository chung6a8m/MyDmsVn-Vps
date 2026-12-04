# Product resilience — approved scope, 2026-12-04

Owner instruction: "Tôi đồng ý triển khai 3 mục này", referring to the recommended first three priorities: credential/session lifecycle, certified deterministic rejections, and crash-persistent Sales drafts. This authorizes implementation and reviewable feature PRs. OWN-VPS-06 governs A/B/C/D; B is NOT REQUESTED. No deployment, runtime credential reset, production database mutation, or main merge is part of this implementation request.

## Goals

1. An administrative password reset or superuser recovery ends the target's pre-existing session families. A concurrent login verified against an obsolete credential cannot create a usable session after reset. Ordinary successful password rehash remains a login operation, not a user-requested reset.
2. A genuine Security revision conflict can produce a durable, narrowly authorized NOT_EXECUTED outcome. Desktop validates the exact certificate and authorized current baseline before releasing its write fence. All uncertified or transport-ambiguous outcomes remain UNKNOWN.
3. Unsent Sales editor work survives a process restart at its last successful durable checkpoint. Restore/review is explicit and bound to the original service origin and actor. Draft persistence never authorizes a mutation or automatic resend. A submitted revision cannot reopen as an unsent new Sale after a crash between HTTP acknowledgment and editor cleanup.

## Boundaries

- Preserve Desktop net48, native Server net10.0, Linux deployment direction, and existing supported database/wire contracts except the explicit additive Security terminal capability.
- Keep historical migration scripts and fixture corpus immutable. Any new schema is additive, guarded, explicitly selected, and verified with an observed full fingerprint; no guessed digest or startup migration.
- Reuse existing transaction, authorization, session, operation identity, DPAPI/ACL and evidence infrastructure. Never weaken principal grants, certificate checks, pending fences or fail-closed behavior to make tests pass.
- Scope certified rejection to actual Security revision conflicts first. Raw HTTP 400/409, journal absence, timeout, cancellation, lost ACK and generic SQL failures do not prove NOT_EXECUTED.
- Scope draft persistence to Sales, including dirty edits of existing Drafts. Other editors, automatic offline submission, post-Posted correction, package lifecycle and customer operations are outside this change.
- Keep data-loss, corrupt storage and unsupported-version failures visible. Do not silently remove another actor/editor's draft or automatically rebase an existing document's expected version.
- No inherited PASS from earlier commits. Report actual local/CI results, source SHAs, environment, non-empty discovery, failures and skips. AI source review is not independent human operational acceptance.

## Delivery

Use three reviewable PRs. The Security terminal PR may depend on the credential PR; the Sales draft PR may depend on those shared HTTP changes. Keep each feature's changes and tests in its own commits. Source implementation, focused review, applicable CI and affected runbook updates belong to A. The live roadmap is the only current-status authority.
