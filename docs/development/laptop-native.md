# VPS-DEV-01 — Native laptop development

[OWN-VPS-13](../decisions/OWN-VPS-13.md) makes this the A workflow on the Owner's Windows laptop. The [roadmap](../roadmap/README.md#vps-dev-01--native-laptop-development) owns live status. **This is an implementation contract, not a claim that the commands below exist.** At the documentation baseline, the profile exists; the new provider, wrappers and native fixture path are NOT_IMPLEMENTED. See the [implementation plan](../superpowers/plans/2026-12-13-vps-dev-01-laptop-native.md) and [acceptance matrix](../testing/vps-dev-01-acceptance.md).

## What selects the workflow

The operator or client wrapper passes `-ExecutionMode LaptopNative`. Each entry validates that selection before resolving processes or SQL. A Windows host does not select the mode implicitly. An unsupported or omitted mode is refused by these laptop entry points. Ordinary repository build/test commands remain available for source iteration without this orchestration layer.

| Work | Local execution | SQL prerequisite |
| --- | --- | --- |
| Unit, contract, library, SQL-free OpenAPI composition build | Existing SDK/restore/test configuration; no publish profile propagated into unrelated projects | None |
| Host Release publication, including client pin verification | Host-scoped SDK; matching `LaptopWinX64` restore/publish; explicit source SHA | None |
| Development login/business smoke | Native Windows Host; durable non-production Development DB | Explicit configured native instance, prepared schema and identities |
| Integration / client live probes | Native Windows Host; owned synthetic Integration DB and scenario manifest | Verified native instance; separate fixture preparation |
| Hosted CI | Existing workflow and its current Default/container/SQL settings | Existing workflow requirements |
| Requested B product trial | Existing source-pinned binary package and B runbook | Separate prepared trial DB; only if requested |

No laptop entry may invoke Docker, Compose, WSL, Testcontainers or a container probe, including through another script. Missing SQL stops SQL-backed work; build and unit work can continue. Do not discover a "working" endpoint by trying LocalDB, default ports or a series of local instances.

## Ownership across repositories and commits

VPS-DEV-01 owns Host publication, native SQL preparation, synthetic fixture compatibility, native process lifecycle and its receipts. [Client AD-DEV-01](https://github.com/chung6a8m/MyDmsVn.AvaloniaDesktop/tree/docs/ad-dev-01-laptop-native) owns client publication and orchestration. The client supplies the exact backend contract/source SHA selected by its own contract manifest; the backend provider checks it before building or opening SQL.

Two explicit directories are permitted for this optional verification operation: a clean Git source checkout at the full `backendSourceSha` and the provider checkout at the full `toolsSha`. The v1 Host/Live provider accepts that verified checkout, not an arbitrary source archive; the client SQL-free OpenAPI tool retains its own Git-object/archive workflow. They may be the same checkout only when the SHAs match. There is no automatic sibling discovery, mutable `main` fallback or added sibling ProjectReference in ordinary product builds. Do not change the client backend pin solely to obtain these tools.

The provider publishes Host and migration/security artifacts from `SourcePath` at `SourceSha`, with their normal locked graphs. It records hashes of those artifacts. Fixture utilities at `ToolsSha` invoke those exact artifacts and, where needed, use exact product identity/security APIs from that source-pinned artifact set. They must not embed migration SQL or link product sources from the tooling checkout. Reject an unsupported source/schema/fixture combination rather than patching its source. Tracked source, lock files and contracts must remain unchanged by verification; ordinary ignored `bin`/`obj` build output is not a source modification.

## Planned public entry points

All files in this table are **future implementation**. Paths are contracts for laptop Codex, not executable links in this documentation PR. Use Windows PowerShell-compatible argument handling, checked exit codes and bounded operations. No connection string, password or token is a command-line argument.

| Entry under `scripts/dev/` | Required inputs and result |
| --- | --- |
| `Test-LaptopEnvironment.ps1` | `-ExecutionMode LaptopNative -Scope Build\|Integration -SourcePath <absolute> -SourceSha <full SHA> -ToolsSha <full SHA> -OutputPath <new receipt directory>`. Integration also requires `-ConfigPath <private JSON>`. Build verifies Windows, Git/source identity, selected SDK and profile without opening SQL. Integration adds native runtime, SQL identity/TLS/schema/privilege, certificate/origin and audit prerequisites. |
| `Publish-LaptopHost.ps1` | `-ExecutionMode LaptopNative -SourcePath -SourceSha -ToolsSha -OutputPath`. New output directory only; Host-only publication by default, no SQL dependency. Creates `host/`, a hashed publication manifest and a redacted receipt. Never silently falls back to Default. |
| `Initialize-LaptopDatabase.ps1` | `-ExecutionMode LaptopNative -ConfigPath -SourcePath -SourceSha -ToolsSha -OutputPath -Purpose Development\|Integration -SchemaTarget 13\|18\|23 -FixtureProfile <approved name> -Action Inspect\|Create\|Migrate\|Seed\|Verify`. Inspect is read-only; each mutation is explicit and separate. Create requires a new owned name; Migrate requires verified backup/maintenance acknowledgement. Seed is admitted only for the selected owned fixture and its permitted empty state. |
| `Start-LaptopBackend.ps1` | `-ExecutionMode LaptopNative -ConfigPath -SourcePath -SourceSha -ToolsSha -OutputPath <published directory>`. Rechecks source/artifact/DB/fixture receipts, TLS and bounded readiness; launches native Host with approved feature settings and private state. Produces owned PID/start-time/executable binding and health receipt. No provisioning or migration. |
| `Stop-LaptopBackend.ps1` | `-ExecutionMode LaptopNative -ConfigPath -SourceSha -ToolsSha -OutputPath`. Stops only the recorded process after identity verification, handles an already stopped process, preserves all DB/state/audit/recovery data. A stale or foreign PID is never killed. |

`OutputPath` is an absolute task-owned directory, outside tracked product content. Publication requires a new destination. Initialize/Start/Stop reuse only a verified receipt-owned destination; initialization reads its exact-source auxiliary artifact manifest and writes a separate fixture/preparation receipt under that owned output. Durable state remains at the configured stateRoot, not in a disposable publication directory. The preflight writes into its own task subdirectory, not into an existing publication. Refuse conflicting command/config values rather than preferring one silently. Errors use bounded codes and a remediation summary; raw SQL/credential-bearing exceptions are not output.

### Private configuration schema v1

An example without secret values belongs in the future `scripts/dev/laptop-native.example.json`; the real JSON and every referenced secret file are private, ignored and outside tracked source. No current machine-specific instance, certificate or password is assumed. Required fields are:

| Field | Meaning |
| --- | --- |
| `schemaVersion`, `executionMode` | `1`, `LaptopNative`; reject unknown incompatible versions/modes |
| `backendSourceSha`, `toolsSha`, `purpose` | Full source/provider SHAs; `Development` or `Integration`; exact agreement with invocation |
| `expectedSqlServerName`, `expectedSqlDatabaseName`, `expectedSqlProductMajorVersion`, `expectedSqlEdition` | Actual operator-selected native identity and explicit engine expectation; Owner setup expects major `14` / Developer. Compare with observed SQL server/catalog/version/edition; mismatch refuses qualification rather than being silently accepted |
| `sqlConnectionStringFile`, `migrationConnectionStringFile`, `oracleConnectionStringFile` | Protected files for restricted runtime, dedicated migration and SELECT-only oracle connections; migration file read only by initialization; oracle optional only when the selected scenario does not use it |
| `provisioningConnectionStringFile` | Optional privileged administration connection, used only by explicit Create to prepare the new selected DB/logins; never passed to Host or the migrator |
| `httpsOrigin`, `certificatePath`, `certificatePasswordFile` | Explicit loopback HTTPS endpoint, trusted PFX and protected password file |
| `stateRoot` | Private Windows path separate for each purpose and DB identity; owner SID/ACL, no reparse traversal |
| `schemaTarget`, `fixtureProfile`, `fixtureId` | Explicit selected scenario and owned instance identity. Fixture/DB identity stays immutable; schema target, compatibility profile and proof are versioned only by an explicit admitted Migrate/Verify action. Preserve earlier seed/receipt provenance; no "latest" selection or retrospective relabeling |
| `backupPath`, `maintenanceAcknowledgement` | Required only for a selected migration; unique server-side verified backup and the existing maintenance/backup acknowledgement |

Build-only preflight does not require this SQL configuration. A broad instance permission available to the preparation administrator is not proof that the runtime or oracle identity is acceptable. Preserve secret-file ACLs and omit private file contents from logs and reports.

## Host publication contract

Use the existing [Host publication commands](../build/build-and-ci.md#native-host-publication-profiles). The future wrapper executes in `src/MyDmsVn.Server.AspNetCoreHost` so its `global.json` selects SDK `10.0.405` at this baseline. The future wrapper passes `-p:ExecutionMode=LaptopNative -p:Configuration=Release -p:RuntimeIdentifier=win-x64 -p:SelfContained=false -p:Vps04Server=true -p:Vps06bMediator=true -p:PublishProfile=LaptopWinX64` explicitly on both restore and publish. Restore adds `--locked-mode`; publish adds `-c Release -f net10.0 --no-restore -warnaserror`. These values are not left to profile defaults. The evaluated profile must be Release / `win-x64` / `SelfContained=false` with `packages.laptop-win-x64.lock.json`.

The future Host project imports `LaptopNative.Publish.targets` independently of any pubxml. Its guard applies only to the marked Host publication path (`ExecutionMode=LaptopNative`) and refuses missing/wrong PublishProfile, configuration, RID or self-contained selection; ordinary unmarked build/test/CI graphs remain unchanged. The wrapper also validates these invariants before subprocess execution. An older exact source pin without that new target must still pass the independent wrapper guard; never transplant the new target into its source or force a contract-pin bump. Record which guard the pinned source supplies.

Check both command construction and evaluated/artifact results. Merely logging the string `LaptopWinX64` is insufficient. `LaptopWinX64.pubxml` rejects contradictory values only when imported; it cannot detect a caller that omits it. Serialize restore/publish for each source tree because `obj/project.assets.json` is shared. Reject a Default restore reused for laptop `--no-restore`, mismatched SDK/source/lock, dirty tracked input for an exact-source publication, nonempty output or a missing expected DLL/runtime configuration.

Publish auxiliary FluentMigrator and security administration artifacts only for explicit initialization, from the same source SHA with their existing project-specific settings. When a selected initialization action needs those artifacts and they are absent, publish them into a fresh owned subdirectory and record their manifest before opening the database; reuse existing artifacts only after hash/source verification. Read-only Inspect/Verify must use read-only compatibility checks and must not invoke a migration command as a substitute for inspection. Do not propagate the Host profile to their projects or force the complete four-component B package into each Dev iteration. Preserve the package builder's existing Default/CI behavior and its explicit laptop option.

## Native SQL preparation and fixture admission

The intended instance is the Owner's existing **SQL Server 2017 Developer**. Inspect actual server name, product version, edition, database identity, collation/compatibility and TLS before mutation. Configure trust/identity deliberately; connections require `Encrypt=True;TrustServerCertificate=False`. Never use `sqlcmd -C`, a certificate-validation callback or a Host permission bypass. Shared service, authentication-mode, network and certificate installation changes are outside automatic provisioning.

The [database preparation procedure](../runbooks/prepare-trial-database.md) supplies existing migration and least-privilege requirements, not permission to reuse its example B database. Fresh laptop DBs use the approved baseline collation and compatibility appropriate to SQL2017; migration visibility grants must match the actual engine. SQL2022-specific permission syntax is not assumed to work on SQL2017. Keep administration, dedicated database CONTROL migration, restricted runtime and scoped SELECT-only oracle identities distinct.

Creation has a separate read-only server/target/ownership admission before the database exists; prepared-schema/runtime/fixture checks apply to Integration Start/Verify after initialization. This prevents an impossible requirement to have the final schema before creating a fresh fixture.

`Create` refuses an existing name and system/customer/unowned databases, records an unguessable fixture ownership marker and DB identity, and never attaches/restores/replaces another database. Durable Development uses its own explicit DB and minimal development fixtures. Integration uses a unique `MyDmsVn_LaptopIT_<id>` name, independent origin and state root. Do not reuse fixed `MyDmsVnVps_Ci`, the simulation database or B trial names. `Inspect`/`Verify` may inspect an existing explicitly owned DB; a mismatch is a refusal, not a reset request.

`Migrate` invokes the exact source-pinned FluentMigrator CLI with its normal approval, exclusive lock, complete-drain, schema fingerprint and dual-journal checks. At the inspected baseline, fresh databases admit schema13, schema18 or schema23. Existing schema22/23 are admitted by target23; earlier supported databases require the explicit admitted sequence through schema20 → 21 → 22 → 23 where applicable. Do not invent a direct upgrade, use schema17's CI-only candidate mode, edit journals, or fall back to the legacy CI bootstrap. On failure retain the database and diagnostic state.

### Supported synthetic fixtures must be implemented

The future `tools/MyDmsVn.LaptopDev.SqlFixture/` provider is a separate native admission path. Existing `tests/MyDmsVn.Vps04a.SqlBootstrap/Program.cs` requires real GitHub CI markers, container-only scope, a fixed endpoint and `sa`; it is **not a native laptop seeder**. The existing local-simulation SQL utility also assumes its own fixed lab identity. Neither can be transplanted by changing flags.

| Planned fixture profile | Required compatibility |
| --- | --- |
| `development-schema23` | Durable non-production schema23, explicitly bootstrapped development owner and minimal selected sample data; no integration actor mutations on ordinary restart |
| `schema13-live` | Declared schema13 consumers such as AD-02A, AD-02B and AD-05B; named synthetic writer/reader identities, catalog/stock data and each probe's scoped read-only oracle |
| `schema18-catalog` | Declared schema18 consumers including AD-03A, AD-03B and AD-04A; source-pinned migration and versioned Catalog actors/permissions, including `vps106a_ci_read` / `vps106a_ci_write` or an explicit client adapter |
| `schema23-security` | Current catalog/security revision scenarios and `vps106b_ci_read`, `vps106b_ci_role`, `vps106b_ci_user` actor contract or an explicit client adapter; schema/feature flags selected together |

The exact registered per-probe schema/feature/actor manifest is authoritative; the examples above are not a complete coverage claim or a numeric AD-stage range. The adapter catalogs required `vps04a_ci_writer` and other probe actor/data outputs by scenario. Names containing `ci` are legacy application fixture identifiers, not permission to create fake environment markers. Seed credentials are synthetic and unique per owned DB; use the exact pinned product's username/password/security APIs, never a new password-hashing implementation or real business identities. Separate database SQL principals from application actors in the manifest.

Every fixture publishes a versioned, hashed manifest with source SHA, tools SHA, schema proof, owned DB/epoch, actor roles and supported probes. Client orchestration consumes that manifest and protected credential-file references. It must not infer that any initialized database supports every probe. CI-only fault operations remain unavailable; an unsupported native fault scenario is explicitly NOT_RUN until a separate bounded native implementation is reviewed. This increment need not replay all AD-11 acceptance scenarios.

## Start, stop and daily use

The future runner uses the Host's existing Windows protected audit implementation and current admission rules. Reuse the reviewed behavior in `scripts/laptop-trial/LaptopTrial.Runtime.psm1` for private ACL/DPAPI, process identity, verified TLS, audit readiness and origin binding where appropriate. Do not call that launcher with a fabricated four-component package manifest; extract a small shared helper only when needed and test its existing consumers.

Start validates the actual x64 core/ASP.NET runtimes, trusted loopback certificate, artifact hashes, DB identity/epoch, schema/feature compatibility, principal grants and audit readiness before announcing READY. Keep stable signing/recovery state bound to the DB identity/epoch, origin and owner, while publication/source hashes belong to each launch receipt. For a later Development source commit, stop the old Host, explicitly Verify the existing DB against the new exact-source schema/feature contract and record a new preparation receipt before Start; retain original seeding provenance and signing/recovery data. If migration is needed, use the separate Migrate action. Integration fixture/source mismatches remain refused; use a separately prepared owned fixture instead of relabeling an old one. Concurrent origins/state roots are locked; a new isolated DB gets a distinct origin. Start timeout cleans up only its newly owned process, retaining data for inspection. Stop never kills every `dotnet` process or removes stored client/backend recovery state.

The daily sequence after implementation is: select source/tools commits, run Build preflight, publish Host, inspect the explicit native configuration, initialize only if intentionally preparing new fixtures, run Integration preflight, Start, execute selected probes, collect receipts, Stop. Ordinary restart omits initialization. While the provider is absent, use only existing supported manual native steps and the build-guide publication command; report unavailable native scenarios as NOT_RUN. No container fallback is authorized.

## Evidence and PR review

Write `laptop-verification.json` as a new sidecar, separate from existing strict client capture schemas. Public fields include schema version, mode, source/tools SHAs, OS/SDK, evaluated configuration/profile/RID/selfContained, lock and artifact hashes, fixture profile/manifest hash, observed SQL version/edition and redacted identity, schema/DB binding, selected commands, process exit codes, scenario counts/status and prohibited-process observations limited to the wrapper and its observed child-process chain. Pair that trace with negative invocation tests and call-path review; do not claim machine-wide absence of Docker/WSL activity. Keep secrets, raw connections, user data and sensitive private paths out of it. The client adds its own source SHA in its own receipt without changing the meaning of backendSourceSha.

Before calling the code complete, review the [acceptance matrix](../testing/vps-dev-01-acceptance.md): negative wrapper checks, actual native SQL evidence and honest NOT_RUN/B status are separate requirements. Preserve existing CI checks and final-HEAD evidence. Do not relabel historical CI evidence or store a duplicate live status in this runbook.
