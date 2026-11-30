# OWN-VPS-06 — Development, on-demand product trials and documentation handoff

- **Status:** APPROVED
- **Decision date:** 2026-11-30 (Asia/Bangkok)
- **Owner authority:** Direct clarification of the A/B/C/D lifecycle and approval to implement the first, documentation-only step in an independent PR.
- **Implementation scope of this PR:** Decision, instructions, roadmap, test policy and related documentation. Native Windows protected audit and binary-only laptop tooling are follow-up implementation, not delivered by this decision.

## Owner direction

> A là thường xuyên, B là khi có nhu cầu, C và D chỉ sử dụng tài liệu của A và B, nếu có sự cố tôi là người chịu trách nhiệm thu thập, đánh giá, phân tích để đưa nhu cầu quay trở lại A và B.

The Owner approved the proposed first step with: "Tôi đồng ý với đề xuất này. Bắt đầu mục đầu tiên trên PR độc lập". This record captures that approval; it does not require the same lifecycle decision to be interviewed or approved again.

## Lifecycle and outputs

| Area | Cadence and scope | Output and completion boundary |
| --- | --- | --- |
| **A — Development** | Regular source work, debug, review, tests/CI and Release publication. | Source and applicable tests/review/CI for the identified change; binary assets are the product output when publication is in scope, with relevant configuration, migration and documentation. Ordinary A completion does not require a new B session or a C/D environment. |
| **B — Product trial** | Only when the Owner requests a trial, with the selected package and scenarios. Run published binaries on the Windows laptop with the existing real **SQL Server 2017 Developer** instance. | Observed results for that package, engine and scenario scope. B is not a mandatory step after every PR, merge or publication. A B request does not silently expand into an exhaustive deployment rehearsal. |
| **C — Handoff/deployment** | Owner or customer deploys manually using the A/B product and documentation. | Deployment instructions and environment-specific choices are consumed outside the regular development loop. No standing project duty to provision customer infrastructure, dispatch protected staging or collect operational sign-off. |
| **D — End-user operation** | End users operate the delivered product using A/B documentation. | The Owner collects, assesses and analyzes incidents and decides which concrete request returns to A and/or B. Agents do not independently start recurring monitoring or operational acceptance work. |

Updating installation, upgrade, recovery and troubleshooting documentation is A work when the product change affects it. C/D consume that documentation; they are not automatic predecessor gates of A or B.

## Environments and product guarantees

- Keep OWN-VPS-01..03 and OWN-VPS-05 product direction: Linux VPS deployment target, Windows Desktop `net48`, native ASP.NET Core `net10.0`, SQL Server, fresh and verified existing database paths, and the existing HTTP/business contracts.
- Develop around the existing Windows laptop. A may use appropriate hosted Windows/Linux CI, including isolated SQL containers on CI runners. That does not require equivalent Docker/WSL infrastructure on the laptop.
- B consumes published assets and the declared runtime prerequisites. Preparing B automation is A development work; executing a B session requires the Owner's actual need. B must not silently rebuild helpers from source or require the old Docker/WSL simulation as its default entry point.
- The current full-stack simulation is optional A diagnostic tooling. Its source/SDK/Docker/WSL dependencies and its own execution checks remain real if it is explicitly used.
- Native Windows protected audit, complete B packaging and SQL Server 2017 trial execution are **not implemented or verified by this documentation change**. See the [laptop trial contract](../runbooks/laptop-product-trial.md).
- "SQL13" in older runbooks generally identifies the schema/scripts 001–013, not a SQL Server engine release. SQL2022 CI evidence must not be relabeled as SQL Server 2017 execution.
- Preserve authentication, permissions, transaction atomicity, inventory/costing, concurrency, idempotency/recovery, schema and wire contracts, protected audit and transport checks. These are product behavior, not disposable infrastructure ceremony.

## Review, evidence and roles

Roles in documentation assign responsibility and identify places for later review by additional team members. One solo developer may perform multiple roles. Source review remains part of A; a role label alone does not require a second human, two physical runners, a 24-hour wait or a signed operational acceptance packet. AI/source review is not represented as independent human operational review.

Keep existing applicable test/CI selection, nonempty discovery and failure reporting. Fix review findings and verify the final A change as required by its tests/CI. This decision does not alter workflow files, branch settings, executable verifiers, fixture oracles or runtime checks.

Use the PR and generated CI/test artifacts as the primary A evidence. Record the source/package version, environment, command or run URL, outcome and any relevant failure/skip once; link it from the live roadmap instead of creating repeated evidence-only PRs. A B record identifies the chosen binary version and the scenarios actually exercised. Earlier B observations remain valid historical observations of those binaries; a later commit neither inherits their PASS nor creates an automatic obligation to repeat B.

When no B request exists, record **B: NOT REQUESTED**, not BLOCKED or PASS. For a requested B session use actual PASS/FAIL/NOT RUN and identify any blocker for that requested scope. A product defect found in B returns to A and remains visible.

## Technical debt and failures

New deferrals are limited to infrastructure requirements and CI problems whose cause remains unresolved after investigation. Each record identifies the affected scope, observed failure or missing environment, investigation already performed and follow-up. Do not label an unexplained CI failure as proven infrastructure failure. An accepted deferral leaves the actual CI result visible and does not itself authorize disabling checks, changing required-check settings, merging a failing PR or issuing a blanket waiver for later commits.

Known product defects, broken tests caused by the implementation, authorization/data-integrity failures and lost/duplicate operations remain A findings to fix. Missing execution is not PASS; a synthetic or build-only result is not real runtime evidence. The decision does not assert any customer deployment, SQL Server 2017 execution or production acceptance.

## Prospective precedence and retained history

This decision governs regular A/B work from 2026-11-30 and supersedes contrary lifecycle/role/closeout requirements in earlier plans and instructions. In particular:

- The two-runner, delayed second-pass and signed-packet process in OWN-VPS-04 is historical/optional tooling policy, not a default condition for A completion, B requests or publishing binary assets. Its earlier approval, scope and observations remain recorded.
- VPS-08/VPS-09 infrastructure provisioning and physical closeout no longer form standing prerequisites for normal development. C/D use the handoff documentation and route issues through the Owner.
- The VPS-10.8 instruction to supply a Windows/WSL2/Docker/SQL lab before further source work is superseded. Follow-up A work can proceed within the Owner's requested scope.
- Existing scripts, workflows and `vps-09-gates.json` retain their historical executable contracts. If someone explicitly invokes that specialized tooling, its admission, signature and safety checks still apply; this documentation decision is not permission to forge evidence or bypass them. Their source tests remain part of A while those tools are retained.
- Preserve historical evidence values and their named commits/environments. Do not retroactively close Issues #11, #12 or #45, replace unexecuted observations with PASS or relabel a prior source-only acceptance as physical acceptance.

Issue #11's infrastructure requirements become deferred infrastructure/reference material. Issue #12 mixes product verification with deployment closeout: keep product tests in A and select B scenarios when requested; use deployment guidance for C. Issue #45's pending-operation, authorization, upgrade/recovery and cleanup risks remain product concerns; the old lab requirement is not an A blocker. The [roadmap](../roadmap/README.md) owns current disposition and follow-up, including any newly identified product defect.

## Handoff

Use the [build/CI guide](../build/build-and-ci.md), [laptop trial contract](../runbooks/laptop-product-trial.md) and [product handoff guide](../runbooks/product-handoff.md). This decision authorizes the documentation alignment requested now. Windows audit support and binary-only B tooling belong to the separately scoped implementation step; no B run or deployment is requested by this PR.
