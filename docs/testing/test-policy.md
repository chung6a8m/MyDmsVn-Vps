# Test and evidence policy — MyDmsVn-Vps

This is the **independent** policy of MyDmsVn-Vps. Archived/source-repository test policy, accepted exceptions, PASS counts and production releases are not binding. [OWN-VPS-06](../decisions/OWN-VPS-06.md) governs the current A/B/C/D lifecycle. The repository uses xUnit v3 for its `net48` and `net10.0` suites; the VPS-00B/v3-migration sections below preserve their historical baselines. Current project definitions and workflow selection are authoritative for an actual run.

## Current scope: regular A, requested B, documentation for C/D

- **A:** Keep applicable source review, build, contract, integration and CI checks. Fix findings and verify the final change using the existing workflow/test requirements. Hosted Windows/Linux CI can provide its declared environments without requiring an equivalent WSL/Docker lab on the Owner's laptop.
- **B:** Run an identified published package on the existing Windows laptop and real SQL Server 2017 Developer only when the Owner requests selected scenarios. With no request, use **B: NOT REQUESTED**, not BLOCKED or PASS. A PR, merge or publication does not automatically require B, a second machine, a delayed review or an operational evidence packet.
- **C/D:** Supply product, deployment, upgrade/recovery and troubleshooting documentation. The Owner collects and analyzes incidents and returns concrete requests to A and/or B; customer deployment or operation does not create a standing physical-acceptance obligation in the development loop.

Role labels identify responsibilities that a solo developer may perform. Source review remains required by its actual scope; it is not represented as independent human operational review. Native Windows protected audit and complete binary-only B tooling are follow-up A work, not delivered or verified by this policy update. See the [B contract](../runbooks/laptop-product-trial.md) and [handoff guide](../runbooks/product-handoff.md).

## LaptopNative A qualification

[OWN-VPS-13](../decisions/OWN-VPS-13.md) governs A execution on the Owner laptop. Select LaptopNative explicitly; Host Release publication uses LaptopWinX64 with matching restore and exact source identity. Do not propagate that publication profile into ordinary unit/contract/library/OpenAPI composition builds, and do not make SQL a prerequisite for SQL-free work.

SQL-backed laptop scenarios use the configured existing native instance. Docker/Compose/WSL/Testcontainers, container probes and fallback are prohibited. Missing prerequisites mean NOT_RUN for the affected scenario. Native fixture tooling must preserve TLS, least privilege, exact-source migration and CI-only admission; never simulate GitHub CI markers to use a CI seeder. Durable Dev, synthetic Integration and B databases remain separate.

Use `powershell.exe -NoProfile -File scripts/tests/Test-LaptopDev.ps1 -Group All` for SQL-free admission, publication-guard, config and process/receipt checks. [Test-LaptopDevSql](../../scripts/tests/Test-LaptopDevSql.ps1) is an explicit native A smoke that creates one documented new Integration fixture, verifies its backup, runs the pinned migrator and retains the seeded database. Follow the [native runbook](../development/laptop-native.md#bounded-sql-smoke) before invoking it.

The [VPS-DEV-01 matrix](vps-dev-01-acceptance.md) requires distinct policy review, wrapper negative checks and bounded actual Windows/native SQL evidence. Documentation readiness, build-only tests, process doubles and old SQL2022 CI do not establish native SQL2017 execution. Record source SHA, tools SHA, effective profile/RID/lock, fixture compatibility and observed SQL engine/schema. Unsupported fault scenarios are NOT_RUN; do not automatically replay the full AD-11 suite without impact. Existing CI scopes and B NOT_REQUESTED are unchanged.

## Non-negotiable evidence rule

A gate is PASS only after running it in the correct environment on an identified commit and inspecting actual execution. Record command, SHA, runner OS, SDK/Framework, test discovery, executed/failed/skipped counts, SQL instance class if relevant (not credentials), output/CI URL and failure disposition. Empty test selection, skipped-required tests, build-only, statics-only or a green prior commit is **not** a substitute.

Use the PR and generated test/CI artifacts as the primary A record. Record each result once with its source/package identity and relevant environment, command/run URL, counts and failure/skip disposition; link that record rather than requiring recurring evidence-only PRs. A requested B session has its own selected-package/scenario record. Older observations remain valid for the named package and environment, but are not inherited by a later version and do not require automatic B repetition.

New deferrals are limited to infrastructure requirements and CI problems unresolved after investigation, as scoped in OWN-VPS-06. Preserve the actual red/unknown result and the investigation/follow-up; this is not permission to disable required checks, merge a failing PR or waive known product defects.

## Historical VPS-00B scope

| Gate | Environment | Requirement |
| --- | --- | --- |
| Source tree / project references | Linux Python 3 stdlib, Git checkout | Verify tracked local projects, solution refs, 13 embedded SQL scripts, 178 frozen corpus Git blobs, no gitlinks/submodules or escaping literal build paths |
| Desktop compile | Windows 2022 + .NET Framework 4.8 targeting pack + .NET SDK 8.0.400 | Locked restore + Release net48 build of Desktop.App |
| Legacy HttpHost compile | Same Windows runner | Locked restore + Release net48 build of Server.HttpHost |
| Legacy DbMigrator compile | Same Windows runner | Locked restore + Release net48 build of Server.DbMigrator |
| SQL-free smoke | Windows runner | Focused existing assemblies (Application, Architecture, Desktop.Session, HttpHost); non-empty TRX and no failed/skipped/not-executed selected tests |
| SQL integration | Explicit isolated SQL Server | Deferred to separately provisioned gate, **NOT RUN** if environment absent |
| GUI/native 100%/125% | Attended Windows session | Deferred; headless runner success cannot substitute |
| ASP.NET Core 10 on Linux | Actual Linux runtime | Not applicable until VPS-04; static check is not a Linux Server build |

## Commands and isolation

Use `dotnet restore <project> --locked-mode` before building or testing with `--no-restore`; never update package locks silently in CI. Test example:

```powershell
$test = 'tests/MyDmsVn.Server.Application.Tests/MyDmsVn.Server.Application.Tests.csproj'
dotnet restore $test --locked-mode
if ($LASTEXITCODE -ne 0) { throw 'Restore failed' }
dotnet test $test -c Release -f net48 --no-restore --logger 'trx;LogFileName=application.trx' --results-directory TestResults
if ($LASTEXITCODE -ne 0) { throw 'Tests failed' }
```

Review the resulting TRX `Counters.total` and `Counters.executed`; both must be positive before calling a selected test run PASS. Results with skipped required cases are not complete evidence.

## SQL safety and engine scope

The only approved test connection variable in the imported harness is `MYDMSVN_TEST_SQLSERVER_CONNECTION_STRING`. Tests may create/drop uniquely owned databases on an **operator-designated non-production** SQL Server. Use a reviewed `master` initial catalog and required privileges. Never point tests at production; never default to localdb, print secrets, or invent a SQL URL. If absent, `SqlServerFact` may skip: record **NOT RUN**, not PASS. Execute SQL integration sequentially where tests share instance resources.

B uses an explicitly designated non-production database on the Owner's existing SQL Server 2017 Developer instance. Retain data needed by repeat trials across ordinary stop/start; initialization, migration and cleanup must stay within the explicitly owned scope. Existing disposable SQL2022 CI is A evidence for that engine and scenario, not proof of SQL Server 2017 execution. In older procedures, "SQL13" identifies the schema/scripts 001–013, not an engine version. Do not infer full native-Windows B readiness from the current Linux Host results.

## Frozen fixture corpus

The first CI run exposed missing imported WEB2–WEB6 fixture assets. VPS-00B recovers them as **local, immutable** technical files under `docs/contracts/`, with an independent provenance register. Existing HttpHost tests read those paths; never fetch them from upstream at test time. Preserve their exact input/output JSON until a separately accepted contract migration.

## Contract, concurrency and retained acceptance tooling

The historical increments define product coverage: VPS-01 HTTP fixtures; VPS-02/03 endpoint/Desktop behavior; VPS-05 serializer/fingerprint parity; VPS-06 permission/pipeline/transaction parity; VPS-07 real SQL migration, interruption, concurrency and unknown-state behavior; and VPS-09 integrated scenarios. Keep the applicable automated coverage in A. Select actual binary trial scenarios in B when requested. Missing execution is never PASS, and an unresolved product correctness issue remains visible A work.

OWN-VPS-04 records the older single-candidate Issues #11/#12 process: exact-SHA physical evidence, two distinct hash-bound runners, a 24-hour delayed second pass, Ed25519 packet verification, all 11 workflows and zero required skips, with `NO_INDEPENDENT_HUMAN_REVIEW`. Under OWN-VPS-06 that process is historical/optional specialized tooling, not a default prerequisite for A completion, B or binary publication. Existing scripts, workflow admission and registries still enforce those contracts if explicitly invoked; this documentation change neither bypasses them nor alters their source tests. Historical source-only/physical outcomes retain their original scope.

## VPS-01 — xUnit v3 migration and discovery contract

The **12** VPS-01 net48 xUnit projects and the VPS-03 opt-in acceptance project build as 13 executable net48 test projects using `xunit.v3 3.2.2`, `xunit.runner.visualstudio 3.1.5` and `Microsoft.NET.Test.Sdk 17.14.1` (VSTest; not Microsoft.Testing.Platform). Two isolated net10 suites cover the ASP.NET Core Host and VPS-09 external acceptance orchestrator. The remaining seven test-area projects are explicitly non-xUnit helpers/oracles. Net48 tests continue to use the pinned SDK **8.0.400**; SDK 10.0.405 is selected only by the scoped net10 Host/acceptance entry points.

The Windows smoke workflow executes **four** SQL-free suites and checks their actual TRX totals against the independent VPS-00B floors: Architecture >=13, Desktop.Session >=212, Server.Application >=363, HttpHost >=640. A missing TRX, empty selection, skipped smoke case or fewer discovered/executed cases **fails** the gate. The VPS-01 workflow builds and **discovers without running** nine other suites on Windows, including Desktop GUI, SQL owners and the VPS-03 acceptance suite. Discovery only is never reported as SQL/GUI/VPS-03 acceptance PASS. The Linux topology gate verifies all fifteen xUnit project definitions plus seven non-test helpers and the route/fixture inventory; it does not execute net48 assemblies.

xUnit v3 custom SQL Fact/Theory category traits use `Xunit.v3.ITraitAttribute.GetTraits()`; the missing-SQL skip behavior is preserved. Test-only `tests/Directory.Build.targets` suppresses exactly two newly introduced analyzer diagnostics: `xUnit1051` (legacy tests intentionally choose cancellation tokens as the test oracle) and `xUnit3003` (custom legacy Fact/Theory subclasses omit optional source-file metadata). These are documented **static analyzer migration debts**, not waivers for failing tests or SQL integration. Production `src/` analyzers and warnings-as-errors remain active. Review these suppressions separately in future test modernization; do not broaden them.

New contract gates compare the 29 source-declared controller route signatures against `docs/contracts/vps-01-route-inventory.json`, verify 178 local frozen WEB2-WEB6 fixture names and pin representative Newtonsoft success/error envelopes including decimal/int64 lexical forms and HTTP 401. The 29-row inventory is a **source map**, not evidence of live endpoint parity. Route coverage, Desktop HTTP parity, permission and SQL-backed effects remain VPS-02/03 gates.

See [VPS-01 evidence](../evidence/vps-01-foundation.md) and [route inventory](../contracts/vps-01-route-inventory.json).

### Windows discovery floors (VPS-01 plus VPS-03 acceptance topology)

Run `dotnet test --list-tests` on each `net48` executable and count only indented `MyDmsVn.*` fully qualified test-case lines (not VSTest diagnostics). Windows-2022 VPS-01 reference run [#43850012712](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/43850012712) discovered: Desktop **813**, Desktop.Ui **382**, SQL Catalog **17**, SQL Foundation **66**, SQL Harness **59**, SQL Inventory **127**, SQL Migrations **107**, SQL Security **1,684** — **3,255** listed legacy cases total. VPS-03 adds a separate floor of **38** discoverable acceptance cases; the Issue #8 documentation-HEAD local check listed **40** before runtime theory expansion. The CI matrix fails if any suite drops below its floor; intentional changes require a reviewed inventory update. **These cases are discovered-only, not executed tests.**


## VPS-02 contract additions and admission

VPS-01's 29 signatures and 178 golden fixture blobs stay frozen. VPS-02 has
its own 28-route additive inventory and 46-method Desktop client mapping.
The reflection test checks all 57 attribute-route signatures. The new hosted OWIN
tests use fake Application handlers: their PASS is NOT real SQL validation.
MYDMSVN_WEB_DESKTOP_API must be explicitly enabled together with a
MyDmsVnDesktopApiRuntimeRole grant; no elevated SQL principal or unapproved
server/production SQL connection may substitute. SQL mutation and least-privilege
negative checks on an operator-owned isolated database remain mandatory.
