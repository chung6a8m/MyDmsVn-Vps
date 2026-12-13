# Build foundation — commands and CI scopes

## Current development and product boundary

[OWN-VPS-06](../decisions/OWN-VPS-06.md) defines A as regular source/debug, tests/CI and publication of binary assets with their documentation. Use the existing [foundation workflow](../../.github/workflows/vps-foundation.yml), [Linux net10 workflow](../../.github/workflows/vps-04a-linux.yml) and other applicable repository workflows for the selected change. Hosted runners do not imply a requirement to reproduce Docker/WSL infrastructure on the laptop.

The [Windows product workflow](../../.github/workflows/windows-laptop-trial.yml) publishes one source-pinned package containing Desktop, native Host, FluentMigrator, security administration, SQL grant scripts and instructions. The separate [Desktop artifact workflow](../../.github/workflows/vps-03-desktop-artifact.yml) and [Linux Host publish workflow](../../.github/workflows/vps-08-linux-deploy.yml) retain their scopes. Use the [B runbook](../runbooks/laptop-product-trial.md) and [database preparation](../runbooks/prepare-trial-database.md) for on-demand use on the existing Windows laptop with real SQL Server 2017 Developer. No B session is required after every PR, merge or publication. C/D use the [handoff documentation](../runbooks/product-handoff.md).

## Owner laptop A workflow

[OWN-VPS-13](../decisions/OWN-VPS-13.md) requires explicit `LaptopNative` on the Owner laptop. All Host Release publications, including those called from client backend-pin verification, select `LaptopWinX64` as described below. Docker, Compose, WSL, Testcontainers and container fallback/probes are prohibited in this path. Hosted CI retains its current Default settings and environments.

Use the [native workflow contract](../development/laptop-native.md), [implementation plan](../superpowers/plans/2026-12-13-vps-dev-01-laptop-native.md) and [acceptance matrix](../testing/vps-dev-01-acceptance.md). New wrappers/native fixture tooling are NOT_IMPLEMENTED at this documentation baseline; the existing publication command below remains usable. A missing native fixture path is NOT_RUN, not authorization to invoke CI-only bootstrap or the simulation. Unit, library, contract and SQL-free OpenAPI composition builds retain their ordinary graph and require no SQL; only selected SQL-backed scenarios need Integration preflight.

## Development prerequisites

- Windows Desktop/legacy development: Visual Studio 2022 or Build Tools with **.NET Framework 4.8 reference assemblies** and MSBuild, plus the .NET SDK selected by root `global.json` (8.0.400/latestFeature). These build prerequisites belong to A, not the intended binary-only B entry point.
- Linux VPS-00B: Python 3 and Git for its historical **static-only** foundation lane.
- Linux VPS-04A: SDK **10.0.405** from `src/MyDmsVn.Server.AspNetCoreHost/global.json` for a separate `net10.0` Server graph and ASP.NET Core host. Windows Desktop and legacy HttpHost/DbMigrator remain `net48`.
- NuGet restored from root `NuGet.config` with pinned lock files. No local SQL Server or admin credentials are assumed for compile.

## Static guard (both local and CI)

```bash
python3 scripts/verify-vps-foundation.py --report foundation-report.json
```

The checker validates the tracked C# projects (60 at the OWN-VPS-06 documentation baseline), solution project targets, resolved in-tree ProjectReferences, literal MSBuild Import/HintPath boundaries, required docs, 13 SQL scripts, 178 frozen corpus Git blob SHAs and absence of git submodules/gitlinks. A green static check is **not** a build or unit test.

## Windows net48 compile commands

```powershell
$ErrorActionPreference = 'Stop'
$projects = @(
  'src/MyDmsVn.Desktop.App/MyDmsVn.Desktop.App.csproj',
  'src/MyDmsVn.Server.HttpHost/MyDmsVn.Server.HttpHost.csproj',
  'src/MyDmsVn.Server.DbMigrator/MyDmsVn.Server.DbMigrator.csproj'
)
foreach ($p in $projects) {
  dotnet restore $p --locked-mode
  if ($LASTEXITCODE -ne 0) { throw "Restore failed: $p" }
  dotnet build $p -c Release -f net48 --no-restore -v minimal
  if ($LASTEXITCODE -ne 0) { throw "Build failed: $p" }
}
```

This compiles Desktop, legacy Server.HttpHost and legacy DbMigrator as **separate** evidence paths. For broader code changes, additionally run `dotnet restore MyDmsVn.sln --locked-mode` followed by `dotnet build MyDmsVn.sln -c Release --no-restore` and appropriate tests.

## GitHub Actions: VPS foundation

`.github/workflows/vps-foundation.yml` runs on PRs and pushes to `main` plus manual dispatch.

- `static-foundation` — Ubuntu runner, Python checker with JSON artifact. Cross-platform repository integrity **only**.
- `windows-net48` — Windows 2022 matrix for Desktop.App, Server.HttpHost, DbMigrator. Pinned SDK and .NET Framework reference pack; locked restore; Release net48 build.
- `windows-smoke` — Windows 2022, SQL-free xUnit v3 smoke tests from named projects, TRX artifacts and nonempty fully passed / no-skipped gate. It does not run SQL integration or attended GUI tests.

No job may hide failure through `continue-on-error`. CI must be evaluated on the **last** PR HEAD after fixes. If a baseline restore or compilation problem exists, preserve red status and document exact error, owner and follow-up; do not label it PASS. Use the PR and generated CI/test artifacts for the current result; the [VPS-00B evidence](../evidence/vps-00b-baseline.md) remains the historical baseline. OWN-VPS-06 permits scoped infrastructure/unresolved-CI debt after investigation while preserving the actual failure; it does not authorize bypassing required checks. VPS-04A now has separate [Linux net10 source/route CI](../../.github/workflows/vps-04a-linux.yml) and [self-contained real HTTPS→SQL13 CI](../../.github/workflows/vps-04a-ci-sql.yml), independent from the historical VPS-00B static lane.

## Boundaries of automated safety

SQL integrations require explicit `MYDMSVN_TEST_SQLSERVER_CONNECTION_STRING` for a non-production instance; absent environment means NOT RUN. GUI native focus/125%-scaling needs attended Windows and is NOT RUN by headless CI. VPS-04A disposable Linux HTTPS→SQL13 tests provide bounded runtime/stock/rollback evidence, **not protected staging**. Portable Linux WEB6 audit, VPS deployment tooling, FluentMigrator and integrated acceptance tooling now have source increments; consult the [roadmap](../roadmap/README.md) for their actual scope and recorded results. Their existence does not prove customer deployment or SQL Server 2017 execution. The separate Windows product lane validates actual packaging and its explicitly named component/runtime scope. Existing protected jobs remain opt-in; retain their checks when explicitly using them.

## Linux net10 commands and evidence

From `src/MyDmsVn.Server.AspNetCoreHost` with pinned SDK 10.0.405, use the current [Linux workflow](../../.github/workflows/vps-04a-linux.yml) restore/build/test commands and conditional graph, including `-p:Vps04Server=true -p:Vps06bMediator=true` and locked restore. The [Host publication workflow](../../.github/workflows/vps-08-linux-deploy.yml) publishes framework-dependent `net10.0` with `UseAppHost=false` and verifies its artifact manifest/runtime boundary. The [VPS-04A evidence](../evidence/vps-04a-replatform.md) preserves the commands/results of that historical increment; do not use its older graph flags as a substitute for the current workflow. The [self-contained SQL runbook](../runbooks/vps-04a-selfcontained-ci.md) is an explicitly isolated GitHub Actions lane with verified TLS, restricted runtime and independent read-only SQL oracle. The historical protected `approved-linux-sql` job remains **SKIPPED / NOT RUN** and is deferred to [VPS-08](https://github.com/chung6a8m/MyDmsVn-Vps/issues/11).

## Native Host publication profiles

The 2026-12-13 Owner request selects `LaptopWinX64` for local Release publications of `src/MyDmsVn.Server.AspNetCoreHost/MyDmsVn.Server.AspNetCoreHost.csproj`. This is an explicit host profile; it does not change the repository-wide build defaults.

| Invocation | Configuration | Runtime identifier | Self-contained | Dependency lock |
| --- | --- | --- | --- | --- |
| Laptop: `-p:PublishProfile=LaptopWinX64` | Release | `win-x64` | `false` | `packages.laptop-win-x64.lock.json` |
| CI: Default, omit `PublishProfile` | Existing workflow setting | Existing workflow setting (currently portable Host) | Existing SDK/workflow setting | `packages.vps06b.lock.json` |

Default is the existing invocation without a publish profile, not a `Default.pubxml` file. CI keeps its publish commands, including `UseAppHost=false` where already specified, and its check names. Native SDK setup/assertions move together to `10.0.405`; retained check names that contain `10.0.404` are historical identifiers, not the installed SDK. Root SDK 8 and Desktop `net48` remain on their existing build path. Historical evidence naming the older SDK is preserved.

For a laptop Release, start at the repository root in PowerShell; the commands enter the Host directory to select its SDK:

```powershell
Push-Location .\src\MyDmsVn.Server.AspNetCoreHost
try {
    dotnet --version # Must report 10.0.405.
    dotnet restore MyDmsVn.Server.AspNetCoreHost.csproj `
        -p:Configuration=Release -p:Vps04Server=true -p:Vps06bMediator=true `
        -p:RuntimeIdentifier=win-x64 -p:SelfContained=false `
        -p:PublishProfile=LaptopWinX64 --locked-mode
    if ($LASTEXITCODE -ne 0) { throw 'LaptopWinX64.RestoreFailed' }
    dotnet publish MyDmsVn.Server.AspNetCoreHost.csproj `
        -c Release -f net10.0 -p:Vps04Server=true -p:Vps06bMediator=true `
        -p:RuntimeIdentifier=win-x64 -p:SelfContained=false `
        -p:PublishProfile=LaptopWinX64 --no-restore -warnaserror
    if ($LASTEXITCODE -ne 0) { throw 'LaptopWinX64.PublishFailed' }
} finally { Pop-Location }
```

The default output is `bin/Release/net10.0/win-x64/publish/` under the Host project. The SDK emits the Windows apphost and the runtime-specific dependency assets without bundling the .NET shared runtime. This reduces the payload relative to a self-contained publication; the actual size depends on the selected graph and output. It does not establish a Windows runtime, SQL or GUI test result.

The profile rejects Debug, a different RID, or `SelfContained=true` when imported. A caller that omits the profile does not execute that guard; VPS-DEV-01 therefore requires an independent marked-laptop publication guard plus effective profile/import/lock and artifact evidence. This obligation also applies to publication initiated by the client repository at its exact backend pin. Do not combine a Default restore with `LaptopWinX64 --no-restore` publication. Each profile needs its own matching restore because the shared `obj/project.assets.json` represents the most recently restored graph. The dedicated laptop lock prevents that RID restore from rewriting the Default/CI lock. For hosted CI or separately authorized non-laptop publication, Default means omitting `PublishProfile`, running the existing locked restore and then the existing command. This is not a fallback for laptop Host Release publication. Ordinary laptop build/test work still uses its documented non-publication graph. Test commands retain their current graph and flags.

### SDK and cryptography servicing

SDK `10.0.405` includes .NET and ASP.NET Core runtime `10.0.16` ([Microsoft release notes](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.16/10.0.16.md)). `Microsoft.Bcl.Cryptography 10.0.0` through `10.0.15` are affected by [GHSA-jhxf-6qff-p2jg / CVE-2026-128145](https://github.com/dotnet/runtime/security/advisories/GHSA-jhxf-6qff-p2jg); `10.0.16` is the patched 10.0 package.

The native graph centrally pins `Microsoft.Bcl.Cryptography` to `10.0.16` to override IdentityModel/SqlClient's transitive minimums. The legacy HttpHost and standalone Web2 preflight opt out of central package management, so they explicitly pin the same patch; their dependent locks are regenerated too. Unaffected legacy graphs resolving 8.0.0 keep their current packages. Updating the SDK alone cannot repair a standalone package pinned in a NuGet lockfile. Keep NuGet audit enabled and inspect the resolved/published dependency version, not just the package declaration.

The two historical `packages.vps04a.lock.json` snapshots under Host and Host.Tests remain unchanged for source-integrity checks. Current projects select `packages.vps06b.lock.json`, with only the laptop Host profile selecting its dedicated lock. The patch claim applies to active restore/publication graphs; the old snapshots are not current dependency inputs and are not instructions for a new restore.

The first Windows CI run also exposed `System.Text.Json 10.0.3` in the vendored SourceGrid and legacy SqlClient graphs. The same advisory and [GHSA-mr7c-36pq-2g89](https://github.com/dotnet/runtime/security/advisories/GHSA-mr7c-36pq-2g89) require standalone JSON `10.0.16`. The legacy central pin, CPM-disabled HttpHost/preflight and vendor's own central pin are serviced together, with NuGet-generated consumer locks. Native Host continues using System.Text.Json from its patched shared framework. NuGet audit and warnings-as-errors stay enabled; the Windows CI failure and subsequent final-HEAD results remain in PR #79.

A follow-up audit of the same active legacy graphs found `System.Security.Cryptography.Pkcs 8.0.1`. Legacy and vendor boundaries now pin the minimal servicing patch `8.0.2` for [GHSA-846f-f764-76mx](https://github.com/dotnet/runtime/security/advisories/GHSA-846f-f764-76mx) and [GHSA-2fmv-rv2c-59x7](https://github.com/dotnet/runtime/security/advisories/GHSA-2fmv-rv2c-59x7). The native graph retains its already-patched `10.0.13`; no crypto major-version migration is introduced. The vendor-only net8 Windows compatibility graph also services `System.Security.Cryptography.Xml 8.0.4` to `8.0.5` for [GHSA-c399-9853-6jmj](https://github.com/dotnet/runtime/security/advisories/GHSA-c399-9853-6jmj) and its related October 2026 advisories; its required Pkcs `8.0.2` is the same patched version.

Because laptop output is framework-dependent, machines running it need **x64 `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` 10.0.16 or a newer 10.0 servicing release**. Check `dotnet --list-runtimes` using the installation/account that actually launches the Host. An x64 SDK `10.0.405` installation includes those runtimes. Copying the publish folder does not install them. Update the runtime and restart the deployed Host as part of the requested deployment; this source increment does not perform customer deployment. The optional WSL simulation installer also pins the patched 10.0.16 runtime for new installations; existing private simulation runtimes require a deliberate upgrade and are not replaced automatically.

## Complete Windows product publication in A

On a clean Windows checkout, install the root SDK 8.0.400 and the pinned native SDK 10.0.405 plus the net48 targeting/build prerequisites. Run:

```powershell
.\scripts\package\Publish-MyDmsVnLaptopTrial.ps1 -OutputDirectory C:\artifacts\mydmsvn-trial -SourceSha (git rev-parse HEAD) -HostPublishProfile LaptopWinX64
```

The output directory must be new. The builder performs locked restores and sequential Release publication of all four real components from that clean source. `-HostPublishProfile LaptopWinX64` selects the Host's dedicated Release/RID lock for restore, clean and publish. The complete package keeps `UseAppHost=false` because its launcher executes the Host DLL; direct Host publication uses the SDK's Windows apphost default. Other components retain their existing publication settings. CI omits this parameter, whose default is `Default`, and keeps its existing package graph. The builder excludes source files and debug symbols, checks Desktop/native Host dependency boundaries and writes an exact inventory/hash manifest. This builder belongs to A and is not a B dependency.

The Windows workflow runs real Windows protected-audit tests and Windows PowerShell 5.1 behavior/DPAPI/ACL/process tests. It archives the product, extracts it outside source, constructs a .NET 10 runtime directory with no SDK, executes the actual native 57-route inventory, the guarded migrator refusal, security-admin permission catalog and Desktop login-form smoke, and checks a tampered binary is refused. Its artifact includes the ZIP and scoped JSON report. Existing Linux, SQL, Windows and frozen-contract workflows remain required for their applicable scope; [PR #53](https://github.com/chung6a8m/MyDmsVn-Vps/pull/53) records exact HEAD, commands, counts and run links.

These Windows checks do not claim successful full Host/SQL2017 startup, business workflows or attended GUI behavior. Missing an unrequested B environment does not block A; record a requested unexecuted scenario as NOT RUN.
