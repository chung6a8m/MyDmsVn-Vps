# Tests — MyDmsVn-Vps independent baseline

For Owner-laptop A work, follow [OWN-VPS-13](../docs/decisions/OWN-VPS-13.md) and the [VPS-DEV-01 acceptance contract](../docs/testing/vps-dev-01-acceptance.md): explicit LaptopNative, no Docker/WSL/container fallback, native SQL only for selected SQL-backed scenarios. Ordinary unit/contract builds stay SQL-free. The future native fixture provider is not implemented by the documentation PR; CI-only `provision-isolated-ci` must not be repurposed with fake CI markers.

This README replaces active operational instructions imported from the previous source repository. Its historical tests and fixtures remain in source form, but source-repo plans, accepted exceptions and evidence do **not** apply here.

See [test policy](../docs/testing/test-policy.md), [acceptance matrix](../docs/testing/acceptance-matrix.md), [build/CI commands](../docs/build/build-and-ci.md) and [VPS-00B evidence](../docs/evidence/vps-00b-baseline.md).

## Lifecycle scope

[OWN-VPS-06](../docs/decisions/OWN-VPS-06.md) keeps applicable source tests, CI and review in A. B is an Owner-requested trial of selected binaries on the existing Windows laptop with real SQL Server 2017 Developer; it is not required after every PR, merge or publication. If no trial is requested, B is **NOT REQUESTED**. A requested but unexecuted scenario remains NOT RUN. C/D consume the product and documentation, with incidents assessed by the Owner before returning to A/B.

The source and evidence checks for retained specialized runners below remain tested in A. Explicitly invoking a historical physical runner still requires its actual environment and valid evidence; those runner prerequisites do not become standing gates for ordinary A work. SQL2022/disposable observations and schema 001–013 must not be relabeled as SQL Server 2017 execution.

## Test targets and historical baseline

VPS-01 migrated 12 net48 xUnit test suites to `xunit.v3 3.2.2` as executable projects; VPS-03 adds a thirteenth opt-in acceptance suite. The separate CrashHost remains a helper executable, not an xUnit suite. **Compilation or discovery is not proof of SQL, GUI, or VPS-03 acceptance.** SQL/UI/acceptance owner suites are compiled and discovered only in unattended CI. Windows has the .NET Framework 4.8 runtime and, for UI tests, desktop/STA capabilities; Linux does not run the legacy assemblies.

SQL-free baseline smoke candidates: `MyDmsVn.Server.Application.Tests`, `MyDmsVn.Architecture.Tests`, `MyDmsVn.Desktop.Session.Tests` and `MyDmsVn.Server.HttpHost.Tests`. Inspect their TRX test counts: zero executed is not PASS. The SQL owners include `Infrastructure.Catalog`, `Foundation`, `Inventory`, `Security`, `Migrations` and shared `Infrastructure.IntegrationTests`; not all of their cases are SQL-free.

For SQL tests use only an explicitly configured, non-production `MYDMSVN_TEST_SQLSERVER_CONNECTION_STRING` (master initial catalog), with authorized create/drop and appropriate privileges. Missing connection makes SQL-dependent cases NOT RUN even if xUnit marks them skipped; it is not a valid mandatory SQL acceptance result.

Canonical WEB2–WEB6 request/response test fixtures are local in [contracts corpora](../docs/contracts/README.md); they are test data, not inherited operational instructions.

Claims of GUI/native/125%-scale scenario execution require attended Windows evidence. Headless GitHub Actions compile/tests cannot substitute. Do not run destructive SQL integration against a production instance. See the test policy for focused examples and detailed rules.

## VPS-03 Issue #7 acceptance runner

This retained runner implements the historical candidate-specific Issue #7 protocol. Its complete execution is not required for every A change or binary publication under OWN-VPS-06; the checks below apply when that runner is explicitly selected.

`scripts/Invoke-Vps03Issue7Acceptance.ps1` is the only aggregate Issue #7
runner. It requires a clean 40-hex HEAD and writes only beneath
`TestResults/vps03-issue7/<HEAD>`. Its modes are:

- `-PreflightOnly`: validate the clean HEAD, Windows/net48 capability, and the
  15-case Issue #7 manifest without executing acceptance cases.
- `-CrashOnly`: execute the non-empty crash (2) and file-security (4) groups;
  each TRX must have exact totals and zero failed/skipped/not-executed cases.
- `-LiveOnly`: require the operator-approved SQL/TLS environment, publish exact
  Desktop/host packages, and execute the seven live authority cases.
- `-AttendedOnly`: publish the same exact packages and execute the single Native
  walkthrough, including `VPS03.GUI.UNKNOWN-RECOVERY`.
- With no mode switch, execute the SQL-free groups and aggregate exact-HEAD
  `-LiveResult` and `-AttendedResult` records into sanitized JSON/Markdown.

Full PASS also requires child/IIS/SQL/intent cleanup facts and matching package
hashes. A missing external gate, SHA mismatch, empty group, skip, failure,
unresolved owned intent, or uncertain cleanup is an error, never PASS. Never
place connection strings, passwords, tokens, cookies, JWTs, request bodies, or
raw errors in the evidence directory.

## VPS-01 commands and nonempty gates

`python3 scripts/verify-vps-01.py` checks package/project topology and pinned HTTP route metadata on Linux (static only).

On Windows 2022, run each of the four SQL-free suites with `dotnet test <csproj> -c Release -f net48 --no-restore --logger "trx;LogFileName=<id>.trx"`; independently inspect the TRX total/executed/passed/not-executed. Their minimum actual execution counts are 13 (Architecture), 212 (Desktop.Session), 363 (Application) and 640 (HttpHost). Nine additional suites, including `MyDmsVn.Vps03.Acceptance.Tests`, use `dotnet test <csproj> -c Release -f net48 --no-build --no-restore --list-tests` to prove that the xUnit v3 runner discovers cases **without running them**. Missing test output or fewer than expected selected cases is not PASS; discovery of the VPS-03 suite is specifically not Issue #8 execution evidence.

See [VPS-01 evidence](../docs/evidence/vps-01-foundation.md). Selected SQL/attended GUI scenarios remain NOT RUN without their appropriate environments; an unrequested B session is recorded separately as NOT REQUESTED. `tests/Directory.Build.targets` lists narrowly scoped legacy analyzer debts `xUnit1051` and `xUnit3003`; it does not suppress build, test, runtime or product warnings.
