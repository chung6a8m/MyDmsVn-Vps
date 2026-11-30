# Dependency boundaries and transition policy

**Current scope:** [OWN-VPS-06](../decisions/OWN-VPS-06.md) governs the A/B/C/D lifecycle. Baseline debt and transition sequencing below describe their original checkpoints; do not replay them as new work or infer a current defect from an old inventory. Keep the actual dependency constraints and source/CI guards; the [roadmap](../roadmap/README.md) alone records current implementation and follow-up.

## Imported baseline, measured from VPS-00 project files (historical)

- Production `src/`: 11 C# projects; every project targets `net48`.
- `Desktop.App` explicitly references `Desktop.Infrastructure.Local`, `Desktop.WinForms` **and** `Server.Infrastructure`.
- `Desktop.Infrastructure.Local` references `Server.Application`.
- `Server.HttpHost` references `Contracts`, `Server.Application` and `Server.Infrastructure`; it is not the ASP.NET Core host.
- WinForms uses vendored `MyDmsVn.BootstrapSourceGrid` under `vendor/`, whose SourceGrid dependency is also vendored.
- Test projects contain cross-layer fixture dependencies. Do not retarget Server while these remain.
- No Git submodules. The VPS-00A independent source-integrity check established 44 local projects and zero unresolved relative ProjectReferences (see `docs/import/README.md`).

## Repository integrity rules and historical VPS-00B scope

- Each `.sln` and `.csproj` ProjectReference must point to an existing local file within this repository, not a sibling checkout or absolute location.
- No Git gitlink, `.gitmodules`, literal escaping/absolute MSBuild Import or HintPath, or required source fetch. Property-derived SDK/package imports remain subject to successful locked restore/build. NuGet packages may come from `NuGet.config`.
- At the VPS-00B checkpoint, legacy Desktop -> Server edges were recorded transition debt. The later VPS-03 production Desktop boundary prohibits those edges; preserve its applicable architecture tests.
- The original VPS-00B task was documentation/build foundation only. Later implementation follows the current Owner request and increment scope, not that historical task restriction.

## Target enforceable rules (activated incrementally)

| Consumer | Allowed target | Gate |
| --- | --- | --- |
| Desktop net48 | Desktop.Application, Desktop.Http, neutral Contracts, vendored Windows UI | VPS-03 |
| Desktop production | No Server.*, SQL provider, local persistence or direct database access | VPS-03 |
| Server.HttpHost net10.0 | Server.Application, Server.Infrastructure, Contracts | VPS-04 |
| Server.Application net10.0 | Server.Domain, Contracts, SharedKernel | VPS-04 |
| Server.Domain net10.0 | SharedKernel only, no HTTP/UI/SQL | VPS-04 |
| Server.Infrastructure net10.0 | Application/Domain, SQL and portable OS interfaces | VPS-04 |
| Server.DbMigrator net10.0 | FluentMigrator migrations, restricted database admin path | VPS-07 |
| Contracts | Neutral DTOs, no server runtime dependency | VPS-03/VPS-05 |

Avoid a premature move of `Contracts` to `netstandard2.0` until Newtonsoft converter behavior is inventoried and verified. Architecture tests may move in different phases; failures inherited from legacy source must be recorded, not suppressed.

## VPS-10 native-host target (activated per increment)

The table above records the original transition gates; the production net10 entry point is named Server.AspNetCoreHost. At VPS-10 planning, its source-level HTTP bridge was measured transition debt, not OWIN running inside Kestrel. [OWN-VPS-05](../decisions/OWN-VPS-05.md) and the [native-host design](native-aspnetcore10-host.md) define the native boundary; use the roadmap and current source guards for implementation status.

- Native controller DTOs and binding/serialization live in `Server.AspNetCoreHost`; Application/Domain do not depend on ASP.NET Core, HttpContext, UI cultures or JSON DOM to execute business use cases.
- Desktop stays `net48`, can evolve with the Host, and has no Server project/SQL dependency. Client wire DTOs and Json.NET converters belong in `Desktop.Infrastructure.Http`; host-only DateOnly DTOs do not force a shared net48 retarget.
- Existing string int64/decimal, date/UTC, null/error, canonicalization and replay contracts remain stable. All 57 current route pairs across v1/v2/v3 have exactly one active implementation during coexistence.
- Final net10 production has zero legacy HttpHost source links, fake Web API/OWIN types, WireDom and reflection action dispatcher. Keep the standalone net48 host and immutable test oracles for differential verification.
- Update transition-specific static checks atomically when their guarded shape changes. In particular, replace the old wildcard-link-required assertion in `scripts/verify-vps04b-runtime-boundary.py` with the native target boundary; retain published dependency prohibitions and real route/corpus coverage.

No rule above is marked achieved by this documentation change. [VPS-10 increments](../roadmap/vps-10-native-aspnetcore-host.md) own activation and evidence; the [roadmap index](../roadmap/README.md) owns progress.
