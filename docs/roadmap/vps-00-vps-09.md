# VPS-00..09 — historical incremental implementation plan

**Baseline:** One-time source import pinned in `docs/import/README.md`. **Original Owner decisions:** [OWN-VPS-01..03](../decisions/README.md), approved 2026-11-16. This page preserves the original scope, sequence and acceptance design, not current implementation status. The [roadmap index](README.md) is the only live status authority.

**Prospective policy from 2026-11-30:** [OWN-VPS-06](../decisions/OWN-VPS-06.md) governs regular A development/tests/CI/publication, B only on Owner request, and C/D consumption of product/documentation. The VPS-08/VPS-09 physical closeout sequence below is historical/optional specialized tooling, not a standing predecessor of A completion, on-demand B or every publication. Its retained executable checks still apply when that tooling is explicitly invoked. Preserve recorded results and the product's actual authentication, SQL, transaction, recovery and compatibility behavior.

## Sequencing and rationale

`VPS-00 -> VPS-01 -> VPS-02 -> VPS-03 -> VPS-04 -> VPS-05 / VPS-06 / VPS-07 -> VPS-08 -> VPS-09`

At the import baseline, Desktop net48 referenced Server net48 directly. Retargeting Server to net10.0 before HTTP cutover would have broken Desktop and mixed test projects. Test and contract baseline precede API/server changes; Serializer/Mediator/migration switches are isolated to avoid conflated regressions.

| Increment | Original scope / split | Original exit criteria |
| --- | --- | --- |
| VPS-00A | Import pinned source, 13 SQL scripts, tests, vendor snapshot. Exclude AppCore, submodules, inherited active governance. | Immutable import manifest, zero missing relative project refs, independent parity verification. **Completed for static integrity only.** |
| VPS-00B | Fresh README, AGENTS, AI_CONTEXT, Owner ADRs, architecture, inventory, roadmap, test policy, CI and build runbook. | Static path guard, Windows Desktop + legacy Server + DbMigrator build evidence, known baseline failures documented honestly, Windows/Linux CI on final HEAD. |
| VPS-01 | xUnit v3 test executable/discovery migration; frozen HTTP and JSON corpus. | Windows test count/discovery, focused UI, server and contract tests. Real required SQL tests cannot silently skip. |
| VPS-02A | Catalog CRUD, lookup, filter, paging parity in legacy host. | Each Desktop catalog operation has an endpoint with positive/negative, auth and concurrency tests. |
| VPS-02B | Identity, security admin, Sales, Goods Receipt, Inventory and remaining feature parity. | Full feature matrix and explicit error/session semantics tested; no undescribed missing endpoint. |
| VPS-03A | net48 typed HTTP transport/session/token-refresh/error mapping/cancellation. | Real HTTP cases, token expiry/rotation/logout, failure mapping and safe retry policy. |
| VPS-03B | Replace Desktop feature Local composition, remove Server/SQL references in production. | Windows Desktop -> HTTPS -> host -> SQL E2E; no Local/SQL fallback or Server dependency. |
| VPS-04A | Server Domain/Application/Infrastructure net10.0, ASP.NET Core HttpHost port; SDK 10.0.404. | Linux restore/build, core API parity; test topology no Desktop mix. |
| VPS-04B | Middleware, DI scopes, authorization/session, portable audit and Linux hosting. | Real Linux runtime, no OWIN/System.Web/Windows ACL server dependency, security regression. |
| VPS-05 | Separate Desktop Newtonsoft from Server System.Text.Json, typed DTO/converters. | Golden-wire snapshots: null/optional, decimals, long integers, dates, strict validation, idempotency fingerprints. |
| VPS-06 | Replace MediatR with Mediator.Abstractions + Mediator.SourceGenerator 3.x. | All handlers generated/resolved; exception, authorization, validation order and transactions unchanged. |
| VPS-07A | Convert immutable historical SQL 001–013 to FluentMigrator versions. | Exact script compatibility, transaction/batch behavior, no double-apply. |
| VPS-07B | Journal bridge, schema fingerprint, supported upgrade-path matrix. | Real SQL fresh + approved existing states, concurrency/interruption/retry and backup/restore. |
| VPS-08 | systemd, reverse proxy, TLS, secrets, logging, health, deploy/rollback. | Linux staged deployment with real restart/recovery, proxy trust and SQL connectivity. |
| VPS-09 | Integrated Desktop Windows -> Linux HttpHost -> real SQL Server and closeout. [Operator runbook](../runbooks/vps-09-integrated-acceptance.md) and [14-gate registry](../testing/vps-09-gates.json) implement fail-closed evidence review. | Source/ledger, stock/COGS, auth, rollback, migration, recovery, audit, attended GUI, verified 57-route live SQL matrix and explicit signed Owner release decision; source-only tests cannot close the gate. |

## Implementation invariants

- Preserve business semantics: auth/permissions, SQL transactions, stock ledger, moving-average costing, idempotency and concurrency.
- Preserve wire contracts until compatibility tests prove intentional changes.
- Do not inherit previous repository's CI PASS, test exception, SQL compatibility, quality gate or production approval.
- Do not put Desktop runtime on Linux. Linux VPS hosts Server; SQL Server can run elsewhere.
- FluentMigrator uses a new journal/bridge only after schema fingerprints and historic DbUp journal validation. No default destructive Down.
- Scope external packages using version pins and locked restore; no sibling checkout as build input.

## Review and evidence

Use reviewable A changes, source review, applicable tests and final-HEAD CI. Record exact test selection, discovered/executed/skipped counts, environment and CI URLs once in the PR/generated artifacts and link them from the live roadmap; routine work does not require repeated evidence-only PRs. Historical `docs/evidence/` records retain their original scope. Mark an observed gate PASS only when proven; absent a B request use NOT REQUESTED, not a blocked A increment. Roles do not automatically require a second human, two runners or delayed operational sign-off. See the current [test policy](../testing/test-policy.md), [architecture](../architecture/dependency-boundaries.md) and historical [acceptance matrix](../testing/acceptance-matrix.md).

## Subsequent development — VPS-10

[OWN-VPS-05](../decisions/OWN-VPS-05.md), approved on 2026-11-26, adds [VPS-10 — Native ASP.NET Core Host & Typed HTTP Contracts](vps-10-native-aspnetcore-host.md). The approved design moved the net10 Host from its compatibility bridge toward native controllers and typed binding; Desktop remains `net48` and can be upgraded with the Host. The full existing 57-route WEB2–WEB6/Desktop surface and persisted operation contracts are preserved in this first wave.

VPS-10 is a separate source-development track. OWN-VPS-06 now removes the older standing physical closeout obligations from regular A/B and binary publication, without retroactively closing Issues #11/#12 or claiming their missing evidence. Keep applicable product tests in A, select B scenarios on request and provide C/D with the [handoff documentation](../runbooks/product-handoff.md). Windows audit and complete B packaging are follow-up A work. This VPS-00..09 plan retains its historical scope.
