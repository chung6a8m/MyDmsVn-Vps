# VPS-DEV-01 Native Laptop Development Implementation Plan

> **For agentic workers:** Use `superpowers:subagent-driven-development` or `superpowers:executing-plans` when available to implement this plan task by task. Skills are workflow aids, not execution prerequisites: if unavailable, follow the same steps directly, record that fact and continue authorized work. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make daily Windows A development and client backend-pin verification explicitly use LaptopNative, LaptopWinX64 Host publication and the configured existing native SQL instance, with bounded refusal behavior and evidence.

**Architecture:** Five small PowerShell entry points delegate shared admission/publication/lifecycle work to a narrowly scoped helper. A separate native SQL fixture utility performs explicitly owned preparation and scenario seeding using exact source-pinned product/migration artifacts. Provider and runtime source can be at different recorded SHAs. Existing product runtime, CI defaults and CI-only helpers remain unchanged.

**Tech stack:** Windows PowerShell 5.1-compatible orchestration (also test on installed PowerShell 7 where used by the client), pinned .NET SDK/Host net10.0, Microsoft.Data.SqlClient, existing FluentMigrator/security administration, native SQL Server 2017 Developer, current Windows audit/ACL/process primitives.

**Spec:** [OWN-VPS-13](../../decisions/OWN-VPS-13.md), [design/runbook](../../development/laptop-native.md), [acceptance matrix](../../testing/vps-dev-01-acceptance.md). Live status belongs to the [roadmap](../../roadmap/README.md#vps-dev-01--native-laptop-development).

**Baseline:** documentation authored against backend `69a50c73468fc4536fc203503412c89548d4a14b`. This is context, not a replacement for a client's selected backend pin or a later implementation commit. Code is NOT_STARTED at this plan's documentation baseline. No new scripts/SQL/fixtures have run.

## Global constraints

- Select `-ExecutionMode LaptopNative` explicitly. Never launch/probe Docker, Compose, WSL, Testcontainers or a container fallback. Do not use OS detection as mode selection.
- All Host Release publications from the laptop use exact-source `LaptopWinX64`, Release, win-x64, SelfContained false, matching locked restore and Host-scoped SDK. Other build/test/harness graphs retain existing settings.
- Build/unit/Host publish preflight needs no SQL. Integration uses explicit native configuration and records expected/actual identity/version; intended SQL2017 is major 14 Developer.
- No source-pin bump solely for tools. Keep SourcePath/SourceSha and provider ToolsSha explicit; immutable source and hash-bound artifacts; no sibling dependency for ordinary application builds.
- No fake CI markers, `provision-isolated-ci` transplant, schema17 enablement, guard/TLS/least-privilege weakening, hand-edited migration journals or invented credentials/instance.
- No destructive cleanup, automatic restore, schema downgrade, reset or data deletion. Start/Stop retain recovery data. CI defaults/workflows/check names and B NOT_REQUESTED stay unchanged.
- Do not implement broad product features or replay all AD-11 scenarios without a concrete impact. Failures/unsupported scenarios remain visible, with NOT_RUN where applicable.

## Review focus

Missing profile must fail even when pubxml was never imported. A receipt label must match evaluated properties and real artifact hashes. Most subtle risks are mismatched restore graphs, tools-SHA migrations used against a source pin, seed actor/schema incompatibility, accidental mutation of durable Dev/B state, SQL2017/2022 grant differences, secret leakage, foreign process termination and CI fallback hidden behind another helper. Review these at the relevant task rather than adding a new global approval gate.

## Task 1 — Establish explicit native admission and configuration

**Create:** `scripts/dev/Test-LaptopEnvironment.ps1`, `scripts/dev/laptop-native.example.json`, `scripts/dev/LaptopNative.Runtime.psm1`, `scripts/tests/Test-LaptopDev.ps1`.

**Read first:** root `AGENTS.md`, `docs/build/build-and-ci.md`, `scripts/laptop-trial/LaptopTrial.Runtime.psm1`, `scripts/tests/Test-LaptopTrial.ps1`, `scripts/tests/Test-LaptopTrialRecovery.ps1`, `.gitattributes`, `.editorconfig`. Keep the helper small; split only if actual responsibilities make review materially clearer.

- [ ] Inspect current main/PR state and source guard topology. Continue this documentation PR branch if open; if already merged, branch from fresh main for implementation. Preserve unrelated work and do not force push.
- [ ] Implement the exact entry/config schema in the design: explicit mode; full source/tools SHAs; absolute SourcePath/OutputPath; Build vs Integration scope. Refuse contradictory inputs and mutation outside owned output/state.
- [ ] Separate pure argument/config checks from effectful process/SQL calls. Use a narrow injectable command runner in tests so invocation assertions are real behavioral checks. Runtime code rejects prohibited command families before dispatch, including nested orchestration selections.
- [ ] Implement Build checks for native Windows, clean exact-source publication input, provider identity, Host global.json/SDK/profile/lock presence and output admission without reading SQL secrets or connecting to SQL.
- [ ] Implement Integration read-only checks for configured native server/catalog/TLS, intended engine/edition, certificate/origin, required runtimes and principal/schema admission. Read private files only in the action needing them; reject unsafe ACL/reparse paths. Do not print raw connections or exception messages.
- [ ] Add focused tests for omitted mode, bad OS, wrong source/tools SHA, moving refs, unsafe output, secret leakage, Build without SQL and Integration missing/unavailable SQL. Assert no SQL/process effect on early refusal and zero container invocations.
- [ ] Run `powershell.exe -NoProfile -File scripts/tests/Test-LaptopDev.ps1 -Group Admission`; check positive executed count and no required skips. If using PowerShell 7 in the client, also run `pwsh -NoProfile -File scripts/tests/Test-LaptopDev.ps1 -Group Admission`.

**Expected:** actionable admission failures; SQL-free work passes without SQL. Commit a reviewable admission slice once tests pass. No SQL provisioning occurs in this task.

## Task 2 — Enforce exact Host publication independently of pubxml

**Create:** `scripts/dev/Publish-LaptopHost.ps1`, `src/MyDmsVn.Server.AspNetCoreHost/LaptopNative.Publish.targets`.

**Modify:** `scripts/dev/LaptopNative.Runtime.psm1`, `scripts/tests/Test-LaptopDev.ps1`, `src/MyDmsVn.Server.AspNetCoreHost/MyDmsVn.Server.AspNetCoreHost.csproj` (Host-only target import).

**Read:** `src/MyDmsVn.Server.AspNetCoreHost/{global.json,MyDmsVn.Server.AspNetCoreHost.csproj,packages.laptop-win-x64.lock.json}`, `src/MyDmsVn.Server.AspNetCoreHost/Properties/PublishProfiles/LaptopWinX64.pubxml`, `Directory.Build.props`, `scripts/package/Publish-MyDmsVnLaptopTrial.ps1`.

- [ ] Add a Host-only project target imported independently of pubxml, conditioned on the explicit `ExecutionMode=LaptopNative` publication marker. Reject omitted/wrong profile, configuration, RID and SelfContained. Scope it to the marked publication path, leaving ordinary build/test/CI unmarked graphs unchanged. Also validate the complete command in the wrapper before spawning; do not depend only on a profile that may not be imported. For older exact pins that lack this target, enforce the independent wrapper guard and record that source capability without patching the pin or forcing an upgrade.
- [ ] Run dotnet from the exact source Host directory, assert its pinned SDK, and evaluate effective Release/profile/RID/SelfContained/NuGetLockFilePath. Record imported profile path/hash and lock hash, not just the requested profile label.
- [ ] Pass explicit `-p:ExecutionMode=LaptopNative -p:Configuration=Release -p:RuntimeIdentifier=win-x64 -p:SelfContained=false -p:PublishProfile=LaptopWinX64 -p:Vps04Server=true -p:Vps06bMediator=true` on both restore and publish, with the existing locked-restore/publish options. Execute matching locked restore and sequential publish with all conditional Host flags. Prevent concurrent graph mutation in the same SourcePath and a Default-assets `--no-restore` shortcut. Fail every nonzero exit; do not rewrite locks to recover.
- [ ] Check expected DLL/runtimeconfig/deps and manifest inventory, exact source identity, effective win-x64/FDD result and unchanged tracked input. Write new hashed publication manifest plus `laptop-verification.json` sidecar into a new output directory. A failed publication never emits READY/PASS.
- [ ] Add meaningful negative cases for missing profile, Debug, wrong RID, SelfContained=true, SDK mismatch, wrong/stale restore graph, changed locks and output tampering; assert no subprocess runs after early refusal. Verify Default/CI callers are untouched.
- [ ] Run `powershell.exe -NoProfile -File scripts/tests/Test-LaptopDev.ps1 -Group Publication`. On the laptop, execute Build preflight and a real Host publication through the new wrapper at a full recorded source SHA; inspect evaluated properties/artifacts. SQL must remain unnecessary.

**Expected:** DEV-03..07 and DEV-15 evidence for the publication boundary. Preserve existing B packaging Default behavior; if reusing a helper there, test the actual existing package consumer and do not alter workflow invocation.

## Task 3 — Implement a supported native fixture path

**Create:** `scripts/dev/Initialize-LaptopDatabase.ps1`, `tools/MyDmsVn.LaptopDev.SqlFixture/MyDmsVn.LaptopDev.SqlFixture.csproj`, `tools/MyDmsVn.LaptopDev.SqlFixture/{Program.cs,NativeSqlAdmission.cs,FixtureCatalog.cs,FixtureSeeder.cs,packages.lock.json}`, `scripts/dev/fixtures/schema13-live.json`, `scripts/dev/fixtures/schema18-catalog.json`, `scripts/dev/fixtures/schema23-security.json`, `scripts/dev/fixtures/development-schema23.json`.

**Modify:** `scripts/dev/LaptopNative.Runtime.psm1`, `scripts/tests/Test-LaptopDev.ps1`; update project inventories/static guard only where the intentionally added tool requires it. No new workflow/default/matrix/check name is necessary.

**Read:** `docs/runbooks/prepare-trial-database.md`, `docs/SECURITY_ADMINISTRATION_RUNBOOK.md`, `src/MyDmsVn.Server.FluentMigrator.Cli/{Program.cs,Vps07bGuardedSession.cs}`, `src/MyDmsVn.Server.DbMigrator/SecurityProvisioning/`, `deployment/sql/`, `tests/MyDmsVn.Vps04a.SqlBootstrap/{Program.cs,MyDmsVn.Vps04a.SqlBootstrap.csproj,CatalogBootstrapCustomerSql.cs,CatalogBootstrapProductSql.cs,CatalogBootstrapWarehouseSql.cs}`, `tools/MyDmsVn.LocalSimulation/{LocalSimulationSettings.cs,SqlLifecycle.cs}`. Read the client live-probe requirements at its explicit checkout/commit as an integration input; do not add a runtime sibling dependency.

- [ ] Inventory each selected client fixture's schema, flags, actor names/permissions, catalog/stock rows, oracle table grants and optional fault requirements. Commit versioned manifests; no assumption that a trial-owner bootstrap supplies integration actors.
- [ ] Define `SqlFixture` as an explicit native tool with Inspect/Create/Seed/Verify operations and private configuration input. Its own locked build uses the pinned SDK. Keep it out of normal application ProjectReferences. No linked/embedded product migration source from its own tree.
- [ ] Invoke the exact source-pinned FluentMigrator/security artifacts for Migrate/bootstrap. For additional synthetic accounts, use the exact pinned product identity/security API (for example, load verified product assemblies in an isolated helper process); do not duplicate hashing or silently load tooling-tree assemblies. Hash-bound `ProductArtifactsPath` is a runtime input, not an escaping build reference. Reject unsupported binary/API combinations before writes.
- [ ] Implement native SQL admission with explicit expected server/catalog, actual engine/version/edition, verified TLS, purpose/ownership marker and separate admin/migration/runtime/oracle identities. SQL2017 visibility grants follow the existing migration procedure, not SQL2022 syntax by assumption.
- [ ] Separate server/new-target admission for Create from prepared DB/schema/fixture admission for Start/Verify. Create only a new designated Dev or unique Integration DB. Record immutable ownership/identity and original seed scenario; version target/proof only through explicit admitted Migrate/Verify; refuse existing/system/unowned/B/customer targets. Do not modify shared SQL service/network/authentication settings. Keep creation/admin credentials out of Host/migrator execution.
- [ ] Migrate only after explicit verified backup/maintenance acknowledgement; invoke the exact official CLI supported target/sequence. Fresh 13/18/23 paths are distinct; existing upgrades honor source version, locks, drain, dual journals and fingerprints. Preserve failure state; no automatic rollback/restore/drop.
- [ ] Seed only within the admitted compatible owned fixture, transactionally where supported. Seed synthetic application actors/data using selected product APIs; give the oracle only required SELECT grants and runtime only the Host-approved grants. Repeated/partial/mismatched seed is inspectable/refused, never silently overwritten. Emit a hash-bound fixture manifest with credential-file references kept private.
- [ ] Keep CI `provision-isolated-ci`, fake `CI`/`GITHUB_ACTIONS`, CI fault flags and schema17 inaccessible. Mark unsupported fault probes NOT_RUN. Do not copy old LocalDB/`sqlcmd -C` examples into the native route.
- [ ] Add refusal tests for unsafe targets, mismatched purpose/fixture/source, unsupported schema/API, TLS bypass, privilege confusion, reused name, partial seed and fake CI flags. Use test doubles for effects until the explicit native qualification task.
- [ ] Run `powershell.exe -NoProfile -File scripts/tests/Test-LaptopDev.ps1 -Group Fixtures`; run the existing static checker after intentional project inventory changes. Review source/tooling split with distinguishable artifacts to prove the migrator was not sourced from ToolsSha.

**Expected:** a supported native provider with the same selected scenario semantics, not a relaxed CI helper. Real SQL proof remains a separate task.

## Task 4 — Add native Host lifecycle with retained state

**Create:** `scripts/dev/Start-LaptopBackend.ps1`, `scripts/dev/Stop-LaptopBackend.ps1`.

**Modify:** `scripts/dev/LaptopNative.Runtime.psm1`, `scripts/tests/Test-LaptopDev.ps1`.

**Read:** `scripts/laptop-trial/LaptopTrial.Runtime.psm1`, existing laptop trial process/recovery tests, Host Windows audit and feature admission paths. Reuse proven private state/process/TLS semantics without faking a B package; extract shared helpers only if justified and retain their existing consumer tests.

- [ ] Require valid publication/fixture/config receipts with matching source, tools, profile, DB identity/epoch, schema/feature settings, origin and artifact hashes before Start. Do not implicitly call initialization.
- [ ] Create protected per-instance state and stable signing/recovery material; bind it to origin/DB identity+epoch/owner. Keep publication/source hash in the per-launch receipt. A new Development source commit requires the old Host stopped and an explicit schema/feature Verify receipt; it must not recreate the durable DB or signing material. Retain original seed provenance; any actual migration remains an explicit separate action. Integration source/fixture mismatches are refused. Native Windows audit readiness is mandatory. Do not expose secrets in process arguments or logs.
- [ ] Launch only the exact verified Host with the explicit restricted runtime connection. Wait a bounded interval for verified HTTPS health and audit admission. Record executable/PID/start time and distinguish new owned process from preexisting process.
- [ ] Stop only that bound process; idempotent Stop preserves state/database/audit and pending-write recovery. Refuse stale or foreign PID/changed executable; timeout cleanup touches only the newly created owned process.
- [ ] Add focused state/certificate/ACL/audit/readiness/foreign-process/concurrency/restart tests. Run `powershell.exe -NoProfile -File scripts/tests/Test-LaptopDev.ps1 -Group Lifecycle`; run affected existing laptop trial tests if shared primitives changed.

**Expected:** no provisioning hidden in Start/Stop; DEV-12..14 and preserved runtime security boundary.

## Task 5 — Qualify selected native Windows/SQL scenarios and client adapter

**Create:** `scripts/tests/Test-LaptopDevSql.ps1` for explicitly selected bounded live checks; no automatic SQL execution from ordinary unit test discovery.

**Modify:** fixture manifests/adapter only as actual scenario compatibility requires; `docs/development/laptop-native.md`, `docs/testing/vps-dev-01-acceptance.md` with verified operational commands, and the PR evidence. Keep raw secrets/state in ignored private paths.

- [ ] Ask for missing configuration only after read-only available evidence is exhausted; never invent native SQL identity/credentials. Record actual Windows/SDK/x64 runtime and SQL major version/edition. Refuse unexpected SQL for the intended SQL2017 qualification and do not install a fallback.
- [ ] Run wrapper tests across Admission/Publication/Fixtures/Lifecycle groups and inspect real positive counts and negative refusal effects. Record exact final implementation/source/tools SHAs.
- [ ] Use a new explicitly owned Integration DB per schema profile, verified backup and real exact-source migrator, then seed/verify compatible fixtures. Run a minimal login/read and bounded write/oracle case plus runtime/oracle privilege and TLS negative checks. Preserve data after completion; cleanup is not automatic.
- [ ] Run native Start/Stop/Start and verify retained DB identity, signing/recovery state and business data with no migration/reseed. Capture wrapper/child process evidence showing no prohibited invocation within that observed path, backed by negative tests and call-path review. Do not claim absence of machine-wide activity.
- [ ] Coordinate the documented AD-DEV-01 caller: exact backend pin, independent ToolsSha, explicit native config and fixture manifest. Verify source mismatch refuses before SQL/build; keep client OpenAPI composition/build SQL-free and profile-free.
- [ ] Execute `powershell.exe -NoProfile -File scripts/tests/Test-LaptopDevSql.ps1 -ExecutionMode LaptopNative -ConfigPath <private-config> -SourcePath <exact-source> -SourceSha <full-sha> -ToolsSha <full-sha> -OutputPath <owned-evidence>` only after the named setup is admitted. Record each selected profile/scenario, real test counts and NOT_RUN cases. The command is a future interface, not a test executed by this documentation PR.

**Expected:** DEV-16..21 evidence for the selected native scope. SQL2022/container CI, build-only success or fixture doubles cannot satisfy this task. B stays NOT_REQUESTED; a full AD-11 campaign is required only by actual impact or an existing gate.

## Task 6 — Complete reviewable delivery

**Modify:** root `AGENTS.md`, `docs/roadmap/README.md`, `docs/build/build-and-ci.md`, `docs/testing/test-policy.md`, the design/acceptance/handoff if the verified interface changed. Preserve all historical evidence and original Owner decisions.

- [ ] Reconcile implementation with DEV-01..21 and the PR checklist; keep any missing native qualification explicitly NOT_RUN. Do not mark COMPLETE from wrapper tests alone.
- [ ] Run `python3 scripts/verify-vps-foundation.py --report foundation-report.json` and `git diff --check`; verify intentional project counts and local Markdown links. Follow backend UTF-8/CRLF Markdown attributes, not another repository's encoding rule.
- [ ] Review source/default/workflow diff, exact source-vs-tools origins, no prohibited call paths, no CI marker/guard changes and no credential artifacts. Run only affected tests plus existing required gates; do not broaden testing without an unresolved risk.
- [ ] Record final-head CI links, commands, test counts and remaining scope in the PR. If extending the still-open documentation PR, update its description to reflect implemented code before review; if documentation already merged, open the separate implementation PR. Do not force push, auto-merge or deploy.
- [ ] Update roadmap truthfully from observed evidence. Provide the Owner the exact provider commit and required configuration/receipt paths for the client task; do not tell the client to consume a moving branch.

The implementation handoff is [available in Vietnamese](../../development/prompts/vps-dev-01-laptop-implementation.vi.md). User authorization covers this planned coding work when assigned to laptop Codex; absent optional skills are not a reason to stop. Real missing environment/access or an action beyond these boundaries must be stated precisely rather than worked around.
