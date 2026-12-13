# OWN-VPS-13 — Native laptop development and mandatory Host publication profile

[OWN-VPS-14](OWN-VPS-14.md) adds a prospective SQL certificate-validation exception scoped to owned LaptopNative Integration fixtures over Windows loopback.

**Status:** APPROVED — policy and implementation scope.

**Decision date:** 2026-12-13.

**Authority:** the Owner's instruction to use `LaptopWinX64`, avoid Docker in daily laptop development, use the existing laptop SQL Server, and approval to prepare the two documentation PRs so laptop Codex can implement the code.

The Owner approved the proposed direction and requested: “Tôi đồng ý với đề xuất trên. Bạn triển khai 2 PR tài liệu cần thiết, để tôi giao codex laptop triển khai code”. This decision records that authorization. The documentation PR delivers policy, design, acceptance criteria and a handoff; it does not implement or qualify the future tools.

## Decision

1. Daily A development and local integration verification on the Owner's Windows laptop select **`LaptopNative` explicitly**. Codex must read the root instructions and select the mode before invoking local orchestration. Windows detection is a validation step, never an implicit profile or mode selector.
2. All local Release publications of `MyDmsVn.Server.AspNetCoreHost`, including publications initiated by the Avalonia client repository for backend-pin verification, use **`LaptopWinX64`, Release, `win-x64`, `SelfContained=false`**. Restore and publish use the same Host flags, the Host-scoped SDK and laptop lock. Ordinary library, unit-test, contract and SQL-free OpenAPI composition builds retain their existing configurations.
3. `LaptopNative` invokes **no Docker, Docker Compose, WSL, Testcontainers or container provisioning**. This includes availability probes, indirect script calls and fallback paths. If native prerequisites are missing, stop the affected integration operation with an actionable refusal; do not create a replacement SQL environment.
4. SQL-backed local work uses the explicitly configured existing native SQL Server instance. The intended engine is SQL Server 2017 Developer; observe its real identity, version, edition and TLS configuration. Do not guess `localhost`, a named instance, LocalDB, credentials or a database. SQL-free build/unit work does not require SQL to be available.
5. Keep durable Development, isolated synthetic Integration and on-demand B trial databases, state roots and origins separate. Initialization is explicit. Start/Stop must never migrate, reseed, reset or drop a database. Existing customer/production databases are outside the work scope.
6. Keep verified SQL and HTTPS TLS, the Host's least-privilege and audit admission, separate migration/runtime/SELECT-only oracle identities, official migration fingerprints/journals and bootstrap guards. The CI-only `provision-isolated-ci` entry and CI fault injection stay CI-only. No forged CI markers, weakened guards, modified pinned source or TLS bypass may substitute for a supported native fixture provider.
7. Backend owns native SQL provisioning/fixtures and the Host runner. Client AD-DEV-01 orchestrates that provider and refuses the wrong exact backend source SHA. An explicitly recorded **tooling SHA may differ from the runtime source SHA**. Host, migrator, schema scripts and product identity/security assemblies must come from the selected runtime source; tooling must not silently substitute its own product tree. A documentation/tooling change alone does not require a client backend-contract pin bump.
8. Existing hosted CI workflows, defaults, matrices and check names retain their current execution model. This decision does not request B; **B remains NOT REQUESTED**. It does not relabel past container/Linux/SQL2022 evidence as native Windows/SQL2017 evidence or require a full prior acceptance campaign on every development change.

## Relationship to earlier decisions

[OWN-VPS-06](OWN-VPS-06.md) continues to govern A/B/C/D. This decision prospectively replaces its optional Docker/WSL diagnostic permission **for A execution on the Owner's laptop**. Historical simulation documentation remains available for its separately selected non-laptop scope; it is not an allowed laptop fallback. Existing protected workflows retain their actual admission contracts.

The Host publication profile already delivered by VPS-BUILD-01 remains the implementation of that MSBuild profile. A profile only validates a command that imports it; its existence does not prove every caller selected it. VPS-DEV-01 adds a planned explicit entry path, refusal checks and evidence connecting the selected mode to the actual publication and SQL provider.

## Delivery and evidence boundary

The [roadmap](../roadmap/README.md#vps-dev-01--native-laptop-development) is the live status authority. At this decision's documentation baseline, code is **NOT_STARTED**, native workflow tooling is **NOT_IMPLEMENTED**, and real native Windows/SQL qualification is **NOT_RUN**.

- [Design and daily workflow](../development/laptop-native.md) define the provider contract.
- [Execution plan](../superpowers/plans/2026-12-13-vps-dev-01-laptop-native.md) defines the code work to hand to laptop Codex.
- [Acceptance matrix](../testing/vps-dev-01-acceptance.md) distinguishes policy, wrapper tests and native SQL evidence.
- [Vietnamese implementation handoff](../development/prompts/vps-dev-01-laptop-implementation.vi.md) preserves the open-PR and source/tooling pin rules.

Policy is effective with this approval. Until the wrappers exist, Codex follows the approved Host command in the build guide and performs only independently supported native actions; an unavailable fixture path is NOT_RUN, not permission to use the CI bootstrap or simulation.
