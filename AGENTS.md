# Repository instructions — MyDmsVn-Vps

These instructions are scoped ONLY to this repository. Do not inherit plans, tool-specific instructions, agents, active tasks, archived decisions, CI evidence, or release approvals from MyDmsVn or any other repository. Source links in [docs/import](docs/import/README.md) are immutable provenance, not operational dependencies.

## Authority and current stage

1. [docs/decisions/README.md](docs/decisions/README.md): approved Owner decisions. [OWN-VPS-06](docs/decisions/OWN-VPS-06.md), approved on 2026-11-30, governs the current A/B/C/D workflow and prospectively supersedes conflicting lifecycle/role/closeout instructions. OWN-VPS-01..03 and OWN-VPS-05 retain the product direction; OWN-VPS-04 retains its historical, scoped candidate protocol. A change to Owner direction requires an explicit Owner decision.
2. [docs/roadmap/README.md](docs/roadmap/README.md): **only** live task-status authority. Historical implementation plans and evidence remain scoped to their named changes; they do not recreate superseded operational prerequisites.
3. [docs/architecture/dependency-boundaries.md](docs/architecture/dependency-boundaries.md): distinguish existing dependency debt from the required future target.
4. [docs/testing/test-policy.md](docs/testing/test-policy.md): test scope, non-empty discovery, and evidence rules.
5. [docs/import/README.md](docs/import/README.md): pinned source provenance, not inherited acceptance.

## Current A/B/C/D workflow

- **A is frequent:** source, debug, review, applicable tests/CI, and published binary assets with relevant documentation when publication is in scope. Binary assets are the product output.
- **B is on demand:** run an identified published package and requested scenarios on the existing Windows laptop with real SQL Server 2017 Developer. No automatic B requirement after a PR, merge or publication. Without a request, B is NOT REQUESTED, not BLOCKED or PASS.
- **C/D consume A/B product and documentation:** manual customer deployment and end-user operation. The Owner collects, assesses and analyzes incidents, then brings a concrete request back to A and/or B. Do not autonomously provision customer environments or start operational evidence/monitoring work.
- Documentation roles allocate responsibility; a solo developer can hold several roles. A role label does not require a second human, two runners, a 24-hour wait or a signed operational packet. Keep source review; do not describe AI review as independent human operational review.
- The existing Docker/WSL full-stack simulation is optional A diagnostic tooling. The native Windows path uses the Host-owned Windows protected audit sink and the source-pinned laptop product package; use the [B runbook](docs/runbooks/laptop-product-trial.md), [database preparation](docs/runbooks/prepare-trial-database.md) and [handoff guide](docs/runbooks/product-handoff.md). Keep actual Windows audit/PowerShell/artifact A checks distinct from a requested Windows/SQL2017 B session. Start/Resume must retain data and never perform implicit migration, reset or cleanup.
- Retained protected workflows and signed-packet verifiers keep their actual contracts if explicitly invoked. Their historical physical closeout process is not a standing prerequisite for ordinary A work. No executable checks or repository settings are changed by OWN-VPS-06.
- Keep new technical debt limited to infrastructure requirements and CI failures whose cause remains unresolved after investigation. Record the real result and investigation; this is not permission to waive failing checks, disable tests or defer known product defects.

## Non-negotiable execution rules

- Native Host Release publication on the development laptop explicitly uses `-p:PublishProfile=LaptopWinX64` (`RuntimeIdentifier=win-x64`, `SelfContained=false`) with SDK `10.0.405`. Use Release configuration (`-p:Configuration=Release` for restore, `-c Release` for publish) and the same profile/`-p:Vps04Server=true -p:Vps06bMediator=true` flags for both commands. CI uses Default (no `PublishProfile`) and retains its current RID/apphost/publication flags. Never auto-select the laptop profile by OS. See [Host publication profiles](docs/build/build-and-ci.md#native-host-publication-profiles).
- Preserve current authentication, permissions, SQL transaction semantics, inventory and costing, idempotency, JSON wire behavior and schema compatibility until an explicit increment introduces changes with tests.
- Historical VPS-00B and VPS-02..04 sequencing describes those completed/planned increment boundaries, not the current work authorization. Follow the current Owner request and live roadmap; do not replay an old increment or infer that a future target has passed.
- Retain the approved Desktop net48 / native Server net10.0 / Linux deployment / SQL Server direction, including fresh and supported existing databases. This workflow decision does not change business/API contracts or authorize unrelated runtime work.
- VPS-10 is a post-migration Host modernization increment governed by [OWN-VPS-05](docs/decisions/OWN-VPS-05.md), the [target design](docs/architecture/native-aspnetcore10-host.md), and its [roadmap](docs/roadmap/vps-10-native-aspnetcore-host.md). The first wave preserves existing WEB2–WEB6 and Desktop HTTP contracts and permits coordinated Desktop changes on `net48`. The design approval grants no runtime, deployment, or release acceptance.
- Import/package references must resolve inside this Git tree, except external packages acquired from declared NuGet feeds. Never require a sibling checkout, git submodule, private mapped drive, upstream repository or machine-specific local package.
- For each PR, record base/head SHA, applicable commands/environment, test discovery and outcomes, failures/skips, review findings and CI run URLs in the PR or generated artifacts. Link that record; do not duplicate it through repeated evidence-only PRs. A skipped SQL test or empty filter is NOT PASS.
- Make smallest reviewable changes; run CI on the final HEAD after findings are fixed. Never mark production-ready based on successful static validation or compilation alone.
- Claim Linux runtime, SQL integration or attended Windows GUI behavior only for the actual environment, version and scenarios executed. Missing B/C/D environments do not block ordinary A completion; a requested test that was not run remains NOT RUN. Preserve all historical observations and actual failing results.

Maintain root source under UTF-8/CRLF where required by repository attributes; respect existing encoding for vendor snapshots and generated files. Treat secrets as unavailable in CI unless explicitly provisioned; never print SQL connection strings or tokens.
