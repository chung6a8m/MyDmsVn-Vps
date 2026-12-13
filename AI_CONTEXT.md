# MyDmsVn-Vps — context map

Repository: `chung6a8m/MyDmsVn-Vps`, default branch `main`. Independent Git history, one-time source import, no upstream synchronization. This file is a navigation map; [AGENTS.md](AGENTS.md) contains repository instructions and the [roadmap](docs/roadmap/README.md) is the **only live task-status authority**.

## Product and lifecycle

The product direction remains Windows Desktop `net48` (Desktop.AppCore stays excluded), native ASP.NET Core Host `net10.0`, Linux deployment and SQL Server, with fresh and verified existing database migration paths. Production Desktop uses the HTTP adapter; Local/legacy Host code remains for its documented validation scope. VPS-10 source integration, remaining work and commit-specific acceptance belong in the roadmap, not a second status list here.

[OWN-VPS-06](docs/decisions/OWN-VPS-06.md), approved 2026-11-30, defines:

- **A frequently:** source, debug, review, tests/CI, binary publication and relevant documentation.
- **B when requested:** the selected binaries on the Owner's existing Windows laptop with actual SQL Server 2017 Developer, for the requested scenarios. An ordinary PR, merge or publication does not request B.
- **C/D consume product and documentation:** the Owner collects, assesses and analyzes incidents and decides which concrete request returns to A and/or B.

[OWN-VPS-13](docs/decisions/OWN-VPS-13.md) additionally requires explicit LaptopNative for laptop A: LaptopWinX64 for every local Host Release publication, configured native SQL for SQL-backed work, and no Docker/Compose/WSL/Testcontainers/fallback. The [native workflow](docs/development/laptop-native.md) and [implementation handoff](docs/development/prompts/vps-dev-01-laptop-implementation.vi.md) describe future VPS-DEV-01 tooling, not completed code. Windows audit/product-package results retain their recorded scopes; ordinary build/unit/OpenAPI composition work stays SQL-free. Role labels do not require another person, two physical runners, a 24-hour delay or an operational signature for ordinary A/B. Retained specialized acceptance scripts still enforce their own contracts when explicitly invoked.

## Read in order

1. [Repository instructions](AGENTS.md) and [OWN-VPS-06](docs/decisions/OWN-VPS-06.md).
2. [Live roadmap](docs/roadmap/README.md) and [Owner decision register](docs/decisions/README.md).
3. [Architecture](docs/architecture/overview.md) and [build/CI guide](docs/build/build-and-ci.md).
4. [Test policy](docs/testing/test-policy.md), [B trial contract](docs/runbooks/laptop-product-trial.md) and [C/D handoff](docs/runbooks/product-handoff.md).
5. [Source inventory](docs/build/source-inventory.md) and [immutable import provenance](docs/import/README.md) when investigating inherited code.

## Evidence boundaries and history

Keep applicable tests/CI and final-HEAD review evidence. A missing environment or skipped case is NOT RUN, not PASS. With no Owner trial request, B is **NOT REQUESTED**, not a blocker for A. Static validation, compilation, real SQL execution and attended GUI observations describe different scopes. SQL schema/scripts 001–013 do not identify the SQL engine version. SQL2022 evidence does not establish SQL Server 2017 execution.

The imported baseline had Desktop/Server `net48`, OWIN/Web API 2, DbUp, MediatR, Newtonsoft and a Local Desktop adapter. Those are historical boundaries, not current implementation instructions. Source-repository approvals and old package observations do not transfer to a later product automatically.

Historical VPS-03 [Issue #8](https://github.com/chung6a8m/MyDmsVn-Vps/issues/8) records Windows/HTTPS/SQL 46/46 method parity, 86/86 native core and 1/1 attended GUI on pinned SHA `4c0b1be`; [Issue #7](https://github.com/chung6a8m/MyDmsVn-Vps/issues/7) records 15/15 crash/recovery/authorization/attended/cleanup gates on `6baa1e8`. The [Desktop cutover evidence](docs/evidence/vps-03-desktop-http-cutover.md) and [Issue #7 closeout](docs/evidence/vps-03-issue-7-closeout.md) retain those package-specific observations. They do not imply Linux deployment, later-candidate or production acceptance.
