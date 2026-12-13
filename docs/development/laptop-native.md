# VPS-DEV-01 — Native laptop development

[OWN-VPS-13](../decisions/OWN-VPS-13.md) governs this A workflow on the Owner's Windows laptop. [OWN-VPS-15](../decisions/OWN-VPS-15.md) governs SQL TLS selection and HTTPS certificate reuse. The [roadmap](../roadmap/README.md#vps-dev-01--native-laptop-development) tracks which scenarios have been exercised. See the [implementation plan](../superpowers/plans/2026-12-13-vps-dev-01-laptop-native.md) and [acceptance matrix](../testing/vps-dev-01-acceptance.md).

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

The current AD-DEV-01 backend pin `69a50c73468fc4536fc203503412c89548d4a14b` supports Host publication with independent tooling. Its Host lacks the Windows Native audit capability, so Start returns `PinnedHostNativeAuditUnsupported` for either SQL TLS selection before reading fixture material or connecting to SQL. Its migrator also returns `PinnedMigratorRequiresVerifiedSqlTls` before Create with `EncryptedLoopback`. DEV-21 live remains NOT_RUN on this pin. To qualify live, the Owner can approve a change to a backend contract pin containing the native capabilities or authorize a compatibility backport and pin its resulting commit. Either path requires exact-pin publication and live evidence. [PR #80 receipts](https://github.com/chung6a8m/MyDmsVn-Vps/pull/80)

## Public entry points

Run the entries from the exact tooling checkout with Windows PowerShell 5.1 or PowerShell 7. Supply secrets through the private configuration files.

| Entry under `scripts/dev/` | Required inputs and result |
| --- | --- |
| [Test-LaptopEnvironment.ps1](../../scripts/dev/Test-LaptopEnvironment.ps1) | `-ExecutionMode LaptopNative -Scope Build\|Integration -SourcePath <absolute> -SourceSha <full SHA> -ToolsSha <full SHA> -OutputPath <new receipt directory>`. Integration also requires `-ConfigPath <private JSON>` and `-PublicationPath <prepared publication directory>`. Build verifies Windows, source identity and selected SDK/profile files. Integration adds native runtime, SQL identity, TLS, schema, grants, certificate and audit prerequisites. |
| [Publish-LaptopHost.ps1](../../scripts/dev/Publish-LaptopHost.ps1) | `-ExecutionMode LaptopNative -SourcePath -SourceSha -ToolsSha -OutputPath`. Creates a new output directory with `host/`, `publication.json`, an owner-protected seal and `laptop-verification.json`. This command is SQL-free. |
| [Initialize-LaptopDatabase.ps1](../../scripts/dev/Initialize-LaptopDatabase.ps1) | `-ExecutionMode LaptopNative -ConfigPath -SourcePath -SourceSha -ToolsSha -OutputPath -Purpose Development\|Integration -SchemaTarget 13\|18\|23 -FixtureProfile <approved name> -Action Inspect\|Create\|Migrate\|Seed\|Verify`. Inspect and Verify read SQL. Create, Migrate and Seed are separate explicit actions. Development can select intermediate upgrade steps with `-MigrationTarget 20\|21\|22`. |
| [Start-LaptopBackend.ps1](../../scripts/dev/Start-LaptopBackend.ps1) | `-ExecutionMode LaptopNative -ConfigPath -SourcePath -SourceSha -ToolsSha -OutputPath <published directory>`. Rechecks publication, fixture, TLS and read-only runtime admission. Records the owned process identity and HTTPS readiness. |
| [Stop-LaptopBackend.ps1](../../scripts/dev/Stop-LaptopBackend.ps1) | `-ExecutionMode LaptopNative -ConfigPath -SourceSha -ToolsSha -OutputPath`. Checks the recorded launch before stopping its exact process. Retains the database, audit log, signing material and recovery data. |

`OutputPath` is an absolute task-owned directory, outside tracked product content. Publication requires a new destination. Initialize/Start/Stop reuse only a verified receipt-owned destination; initialization reads its exact-source auxiliary artifact manifest and writes a separate fixture/preparation receipt under that owned output. Durable state remains at the configured stateRoot, not in a disposable publication directory. The preflight writes into its own task subdirectory, not into an existing publication. Refuse conflicting command/config values rather than preferring one silently. Errors use bounded codes and a remediation summary; raw SQL/credential-bearing exceptions are not output.

### Private configuration schema v1

Copy the [example configuration](../../scripts/dev/laptop-native.example.json) to a private directory outside the source and tooling trees. Use an owner-only protected ACL for the real JSON, PFX and each secret file. Keep the configuration and secret files outside the publication and state directories.

| Field | Meaning |
| --- | --- |
| `schemaVersion`, `executionMode` | `1`, `LaptopNative`; reject unknown incompatible versions/modes |
| `backendSourceSha`, `toolsSha`, `purpose` | Full source/provider SHAs; `Development` or `Integration`; exact agreement with invocation |
| `expectedSqlServerName`, `expectedSqlDatabaseName`, `expectedSqlProductMajorVersion`, `expectedSqlEdition` | Actual operator-selected native identity and explicit engine expectation; Owner setup expects major `14` / Developer. Compare with observed SQL server/catalog/version/edition; mismatch refuses qualification rather than being silently accepted |
| `sqlTlsMode` | Defaults to `Verified`. [OWN-VPS-15](../decisions/OWN-VPS-15.md) permits opt-in `EncryptedLoopback` for owned Development and Integration with the endpoint and migrator capability restrictions below. |
| `sqlConnectionStringFile`, `migrationConnectionStringFile`, `oracleConnectionStringFile` | Restricted runtime, dedicated migration and SELECT-only oracle connections. Specify the exact target catalog in each file. Integration requires the oracle file. Create, Migrate, Seed and explicit Verify read the migration file. |
| `provisioningConnectionStringFile` | Administration connection to `master` for Create. SQL logins must already exist. Create maps them into the new DB and grants that DB's migration CONTROL and runtime metadata visibility. |
| `backupVerificationConnectionStringFile` | Separate connection to `master` with permission to verify backup media. Migrate uses this connection to run `RESTORE VERIFYONLY`. The pinned CLI receives the dedicated database migration connection. |
| `actorPasswordFile` | Private JSON object mapping each selected manifest actor name to a synthetic password. The same password may be assigned to an actor group required by a legacy probe. Generate credentials unique to the owned fixture. |
| `httpsOrigin`, `certificatePath`, `certificatePasswordFile` | Explicit loopback HTTPS endpoint, existing trusted localhost PFX and protected password file outside the repository |
| `stateRoot` | Private Windows path separate for each purpose and DB identity; owner SID/ACL, no reparse traversal |
| `schemaTarget`, `fixtureProfile`, `fixtureId` | Explicit selected scenario and owned instance identity. Fixture/DB identity stays immutable; schema target, compatibility profile and proof are versioned only by an explicit admitted Migrate/Verify action. Preserve earlier seed/receipt provenance; no "latest" selection or retrospective relabeling |
| `backupPath`, `maintenanceAcknowledgement` | Required only for a selected migration; unique server-side verified backup and the existing maintenance/backup acknowledgement |

Build-only preflight does not require this SQL configuration. A broad instance permission available to the preparation administrator is not proof that the runtime or oracle identity is acceptable. Preserve secret-file ACLs and omit private file contents from logs and reports.

## Host publication contract

Use the [Host publication wrapper](../build/build-and-ci.md#native-host-publication-profiles). It executes in `src/MyDmsVn.Server.AspNetCoreHost` so its `global.json` selects SDK `10.0.405`. The wrapper explicitly passes `-p:ExecutionMode=LaptopNative -p:Configuration=Release -p:RuntimeIdentifier=win-x64 -p:SelfContained=false -p:Vps04Server=true -p:Vps06bMediator=true -p:PublishProfile=LaptopWinX64` to both commands. Restore uses `--locked-mode`. Publish uses `-c Release -f net10.0 --no-restore -warnaserror`. The wrapper verifies that the evaluated profile selects `packages.laptop-win-x64.lock.json`.

The Host imports `LaptopNative.Publish.targets` independently of the profile. Its guard checks marked commands for missing or mismatched PublishProfile, configuration, RID and self-contained selection. The wrapper independently verifies those properties and records which guard the pinned source supplies. Older pins continue to use the wrapper guard with the original tracked source.

The wrapper serializes publication for each source checkout and puts the restore/build intermediates under the new output directory. The tooling target keeps library references on their RID-free locked graphs. The wrapper verifies the Host RID assets, source and tooling checkouts, input hashes and the actual x64/FDD Host payload.

Publish auxiliary FluentMigrator and security administration artifacts only for explicit initialization, from the same source SHA with their existing project-specific settings. When a selected initialization action needs those artifacts and they are absent, publish them into a fresh owned subdirectory and record their manifest before opening the database; reuse existing artifacts only after hash/source verification. Read-only Inspect/Verify must use read-only compatibility checks and must not invoke a migration command as a substitute for inspection. Do not propagate the Host profile to their projects or force the complete four-component B package into each Dev iteration. Preserve the package builder's existing Default/CI behavior and its explicit laptop option.

## Native SQL preparation and fixture admission

The intended instance is the Owner's existing **SQL Server 2017 Developer**. Inspect actual server name, product version, edition, database identity, collation, compatibility and transport before mutation. `Verified` uses `Encrypt=True;TrustServerCertificate=False` and is required for CI, B and production. For `EncryptedLoopback`, use `Encrypt=True;TrustServerCertificate=True` and an explicit `tcp:127.0.0.1,<port>` or `tcp:[::1],<port>` endpoint on every selected SQL connection. The ownership marker and receipts record the selected policy when preparing the DB. Use that policy for subsequent operations on the owned DB. Before Create or Migrate, the exact-source CLI must advertise `LaptopNative.DevelopmentEncryptedLoopbackSql.v1` for Development or `LaptopNative.EncryptedLoopbackSql.v1` for Integration.

The [database preparation procedure](../runbooks/prepare-trial-database.md) supplies existing migration and least-privilege requirements, not permission to reuse its example B database. Fresh laptop DBs use the approved baseline collation and compatibility appropriate to SQL2017; migration visibility grants must match the actual engine. SQL2022-specific permission syntax is not assumed to work on SQL2017. Keep administration, dedicated database CONTROL migration, restricted runtime and scoped SELECT-only oracle identities distinct.

Creation has a separate read-only server/target/ownership admission before the database exists; prepared-schema/runtime/fixture checks apply to Integration Start/Verify after initialization. This prevents an impossible requirement to have the final schema before creating a fresh fixture.

`Create` refuses an existing name and system/customer/unowned databases, records an unguessable fixture ownership marker and DB identity, and never attaches/restores/replaces another database. Durable Development uses its own explicit DB and minimal development fixtures. Integration uses a unique `MyDmsVn_LaptopIT_<id>` name, independent origin and state root. Do not reuse fixed `MyDmsVnVps_Ci`, the simulation database or B trial names. `Inspect`/`Verify` may inspect an existing explicitly owned DB; a mismatch is a refusal, not a reset request.

`Migrate` invokes the exact source-pinned FluentMigrator CLI with its normal approval, exclusive lock, complete-drain, schema fingerprint and dual-journal checks. At the inspected baseline, fresh databases admit schema13, schema18 or schema23. Existing schema22/23 are admitted by target23; earlier supported databases require the explicit admitted sequence through schema20 → 21 → 22 → 23 where applicable. Do not invent a direct upgrade, use schema17's CI-only candidate mode, edit journals, or fall back to the legacy CI bootstrap. On failure retain the database and diagnostic state.

### Synthetic fixture profiles

The standalone [native provider](../../tools/MyDmsVn.LaptopDev.SqlFixture/MyDmsVn.LaptopDev.SqlFixture.csproj) uses the published Host's identity APIs and grants from the selected source. The protected CI bootstrap and its fault scenarios continue to use their existing CI-only admission.

| Fixture profile | Scenario contract |
| --- | --- |
| `development-schema23` | Durable non-production schema23, explicitly bootstrapped development owner and minimal selected sample data; no integration actor mutations on ordinary restart |
| `schema13-live` | Synthetic writer and Catalog-only reader for the selected AD-02A/B flows. AD-05B requires separately posting stock through the supported receipt API before taking its two-warehouse baseline. |
| `schema18-catalog` | Declared schema18 consumers including AD-03A, AD-03B and AD-04A; source-pinned migration and versioned Catalog actors/permissions, including `vps106a_ci_read` / `vps106a_ci_write` or an explicit client adapter |
| `schema23-security` | Current catalog/security revision scenarios and `vps106b_ci_read`, `vps106b_ci_role`, `vps106b_ci_user` actor contract or an explicit client adapter; schema/feature flags selected together |

The exact registered per-probe schema/feature/actor manifest is authoritative; the examples above are not a complete coverage claim or a numeric AD-stage range. The adapter catalogs required `vps04a_ci_writer` and other probe actor/data outputs by scenario. Names containing `ci` are legacy application fixture identifiers, not permission to create fake environment markers. Seed credentials are synthetic and unique per owned DB; use the exact pinned product's username/password/security APIs, never a new password-hashing implementation or real business identities. Separate database SQL principals from application actors in the manifest.

Every fixture publishes a versioned, hashed manifest with source SHA, tools SHA, schema proof, owned DB/epoch, actor roles and supported probes. Client orchestration consumes that manifest and protected credential-file references. It must not infer that any initialized database supports every probe. CI-only fault operations remain unavailable; an unsupported native fault scenario is explicitly NOT_RUN until a separate bounded native implementation is reviewed. This increment need not replay all AD-11 acceptance scenarios.

## Start, stop and daily use

The runner uses the Host's Windows protected audit implementation and the laptop trial module's ACL, DPAPI, process identity and certificate helpers. The pinned Host advertises Windows Native audit support before launch. Its private audit root is independent of WEB6 resend eligibility, so the Native fixture can preserve its selected WEB5 and Desktop API flags. Native state and the B launcher keep separate receipts and reservations.

Start validates the actual x64 core/ASP.NET runtimes, trusted loopback certificate, artifact hashes, DB identity/epoch, schema/feature compatibility, principal grants and audit readiness before announcing READY. Keep stable signing/recovery state bound to the DB identity/epoch, origin and owner, while publication/source hashes belong to each launch receipt. For a later Development source commit, stop the old Host, explicitly Verify the existing DB against the new exact-source schema/feature contract and record a new preparation receipt before Start; retain original seeding provenance and signing/recovery data. If migration is needed, use the separate Migrate action. Integration fixture/source mismatches remain refused; use a separately prepared owned fixture instead of relabeling an old one. Concurrent origins/state roots are locked; a new isolated DB gets a distinct origin. Start timeout cleans up only its newly owned process, retaining data for inspection. Stop never kills every `dotnet` process or removes stored client/backend recovery state.

On first Start, the runner writes the protected state in a private sibling directory and moves it into place only after the write succeeds. Retry the same Start after correcting the write failure. Abrupt interruption can leave a private staging directory for diagnosis while a retry uses a fresh one. An already existing state root with a missing or unreadable record is refused and retained for inspection.

### Reuse and renew the HTTPS PFX

Point the private config to the Owner's existing trusted localhost PFX and protected password file outside the repository. Preflight and Start verify the private key, dates, server-authentication use, subject alternative name and trust chain. HTTPS health uses normal Windows certificate validation. `CertificateFileRequired`, `CertificatePasswordFileRequired`, `CertificateExpired`, `CertificateNotYetValid`, `CertificateInvalid`, `CertificateOriginMismatch` and `CertificateNotTrusted` identify prerequisites the Owner must resolve. Keep Windows trust setup outside the laptop workflow.

For renewal, stop the Host, provide the already trusted replacement PFX and password file, then Start with the same origin and state root. Start verifies the new bytes before replacing the protected Host PFX copy. A running Host with different checked bytes returns `StopHostBeforeCertificateRenewal`. The database and signing/recovery state persist through this operation.

Run Build preflight and Publish after selecting the exact commits. For a new owned database, run Create, Migrate, Seed and Verify explicitly. Use Inspect to read existing owned state. Run Integration preflight, Start, the selected probe and Stop against the same publication. Ordinary restart only needs Stop and Start.

### Bounded SQL smoke

Provide the actual TCP endpoint and SQL Server identity, distinct prepared SQL principals, an existing trusted loopback HTTPS PFX and an unused SQL-service backup path. Use a random 32-character lowercase GUID for `fixtureId`. The [example config](../../scripts/dev/laptop-native.example.json) selects `EncryptedLoopback` for Integration with `MyDmsVn_LaptopIT_<fixtureId>`. For Development select `purpose=Development`, `fixtureProfile=development-schema23`, `schemaTarget=23` and `MyDmsVn_LaptopDev_<fixtureId>` and omit the Integration oracle field. Configure an independent loopback port and private state root for each owned DB. Match the HTTPS origin to the certificate SAN.

For supported populated upgrades, follow the [migration runbook](../runbooks/vps-07b-sql-migration.md) for writer drain, temporary DB-local maintenance membership and RESTRICTED_USER. Choose a new backup path for each explicit step. Verify the data and restore plan before resuming ordinary access. The wrapper records the exact migrator proof and a digest over both journals. Explicit Verify checks both journals against that proof and Start checks the runtime-visible schema, marker and prepared receipt.

```powershell
powershell.exe -NoProfile -File scripts/tests/Test-LaptopDevSql.ps1 `
    -ExecutionMode LaptopNative -ConfigPath C:\private\native-integration.json `
    -SourcePath C:\source\exact-backend -SourceSha <full-source-sha> `
    -ToolsSha <full-tools-sha> -OutputPath C:\artifacts\native-smoke
```

One invocation prepares one new Integration fixture, authenticates, reads operation context, creates a synthetic sales draft and checks it with the SELECT-only oracle. It restarts Host, checks the retained login, epoch and draft, then stops Host. The output includes the publication, fixture and verification receipts. The database, backup, audit log and recovery data remain available after the run.

For a client caller, read `publication.json` and `fixture.json` only after the matching wrappers return success. Use the actor names and IDs in the matching [fixture manifest](../../scripts/dev/fixtures), the catalog IDs in the receipt and the private password and oracle files given to the same invocation. The seed product code is `DEV-PROD`. The pinned AD-03A/B probes share one password value for the two Catalog actors. AD-08 shares one value for its scoped Security actors. Read each manifest's deferred probes before claiming coverage.

## Evidence and PR review

Write `laptop-verification.json` as a new sidecar, separate from existing strict client capture schemas. Public fields include schema version, mode, source/tools SHAs, OS/SDK, evaluated configuration/profile/RID/selfContained, lock and artifact hashes, fixture profile/manifest hash, observed SQL version/edition and redacted identity, schema/DB binding, selected commands, process exit codes, scenario counts/status and prohibited-process observations limited to the wrapper and its observed child-process chain. Pair that trace with negative invocation tests and call-path review; do not claim machine-wide absence of Docker/WSL activity. Keep secrets, raw connections, user data and sensitive private paths out of it. The client adds its own source SHA in its own receipt without changing the meaning of backendSourceSha.

Before calling the code complete, review the [acceptance matrix](../testing/vps-dev-01-acceptance.md): negative wrapper checks, actual native SQL evidence and honest NOT_RUN/B status are separate requirements. Preserve existing CI checks and final-HEAD evidence. Do not relabel historical CI evidence or store a duplicate live status in this runbook.
