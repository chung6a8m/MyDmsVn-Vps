# VPS-DEV-01 acceptance contract

Authority: [OWN-VPS-13](../decisions/OWN-VPS-13.md). Design: [native laptop workflow](../development/laptop-native.md). Implementation sequence: [execution plan](../superpowers/plans/2026-12-13-vps-dev-01-laptop-native.md). The [roadmap](../roadmap/README.md#vps-dev-01--native-laptop-development) is the sole live status authority. This file defines acceptance; it is not an evidence report.

## Three distinct levels of evidence

| Level | Acceptance | Evidence source |
| --- | --- | --- |
| Policy and handoff | Root instructions, decision, build/test entry docs and executable-work plan agree on explicit LaptopNative, Host profile and native SQL ownership | Owner decision and source review |
| Wrapper/provider implementation | Source and meaningful positive/negative checks enforce the contract before side effects; existing CI remains applicable | SQL-free `Test-LaptopDev.ps1`, real publication receipts and required CI |
| Real native qualification | Exact Host source and tooling SHAs run the selected bounded scenarios on actual Windows and verified existing native SQL Server | `Test-LaptopDevSql.ps1` sidecar and client probe evidence |

Documentation readiness does not mean native workflow completion. Passing process doubles does not prove SQL2017 compatibility; successful Host compilation does not prove native start, TLS, privilege or fixture admission. B is NOT_REQUESTED unless the Owner separately requests a product trial.

## Wrapper and boundary cases

| ID | Check and expected outcome | Evidence |
| --- | --- | --- |
| DEV-01 | Missing/unknown execution mode, unsupported OS or contradictory config is refused before subprocess/SQL work; no OS auto-selection | Process invocation log and bounded refusal result |
| DEV-02 | Build/Host publication preflight succeeds without SQL configuration; SQL-required work with missing/unavailable SQL refuses without container fallback | SQL-free run plus missing-SQL negative case |
| DEV-03 | Publication at exact SourceSha from Host SDK directory uses matching Release/Vps04Server/Vps06bMediator/LaptopWinX64 restore/publish; evaluated RID win-x64, SelfContained false and laptop lock | Evaluated/imported profile path/hash, SDK, effective properties, command sequence, lock/artifact hashes |
| DEV-04 | Missing profile in a marked laptop publication, Debug, different RID, self-contained, wrong SDK, stale Default restore graph or tampered/incorrect lock are refused | Independent Host project guard on the marked publication path plus wrapper guard tests; older exact pins use the wrapper guard without source patching |
| DEV-05 | Wrong/dirty source, moving branch ref, tools SHA mismatch, artifact tamper, existing output and changed source/locks are refused or detected | Before/after Git status, source/artifact receipt checks |
| DEV-06 | Distinct ToolsSha and SourceSha work without using product assemblies/migrations from the tooling tree; unsupported source/fixture pair refuses | Pin-split test with distinguishable artifacts; exact artifact hashes in invocation |
| DEV-07 | Every laptop route and indirect child avoids Docker/Compose/WSL/Testcontainers, including discovery/fallback | Invocation seam rejects prohibited commands; static call-path review; real observed wrapper/child trace in DEV-17, with no machine-wide claim |
| DEV-08 | Wrong server/database/purpose, unsafe target or unexpected SQL version refuses before mutation. Verified mode requires a trusted certificate. [OWN-VPS-15](../decisions/OWN-VPS-15.md) permits EncryptedLoopback only for owned LaptopNative Development and Integration, with explicit encryption, a literal TCP loopback IP/port and a source migrator supporting the selected purpose. CI, B and production use Verified SQL TLS. | Negative endpoint, catalog, encryption, CI and normal migration admission cases with secret-free outputs |
| DEV-09 | Elevated runtime, writable oracle, wrong grants, unsafe public grants and mismatched fixture/epoch refuse; migrator retains dedicated-control, backup, drain and schema checks | Focused helper tests and actual SQL negative admissions |
| DEV-10 | CI-only bootstrap/fault paths and schema17 cannot be enabled through native configuration; fake CI markers are never created | Source guard comparison and refused native invocation |
| DEV-11 | Seed action requires owned compatible empty fixture and fixed scenario manifest; partial/repeated/mismatched seed does not overwrite durable data | Fixture transaction/receipt tests, refusal and recovery inspection |
| DEV-12 | Start does not create/migrate/seed/drop. Missing, expired, invalid or untrusted HTTPS inputs refuse. Reuse an existing trusted PFX outside the repository. Only a stopped Host can take a validated replacement. Bad receipt/audit path/origin/schema refuses and timeout cleans only the owned new process. | Bounded lifecycle tests and real HTTPS using the existing PFX with certificate validation |
| DEV-13 | Stop checks PID + creation time + executable/receipt binding; stale/foreign PID is untouched; repeated Stop preserves DB/state | Process ownership tests and restart receipt |
| DEV-14 | Secrets never enter argv, stdout/stderr, public JSON or source control; paths/ACL/reparse/symlink violations refuse | Scrubbed fake-secret tests; native ACL check |
| DEV-15 | Existing Default build/package calls and CI configuration remain unchanged; unit/contract/OpenAPI composition build receives no Host profile | Diff review and applicable existing checks |

## Bounded native Windows qualification

Run this after the implementation exists, on the explicit non-production native setup. The person/agent executing on the laptop records actual configuration; this documentation PR neither knows nor creates that instance.

| ID | Required observation | Boundary |
| --- | --- | --- |
| DEV-16 | Inspect expected and actual SQL server/database, engine product version and edition; intended setup is SQL2017 major 14 Developer with approved SQL TLS mode and reviewed collation/compatibility. Check native x64 Host runtimes and the existing HTTPS PFX. | A different engine is recorded/refused for SQL2017 qualification; it does not silently count as the intended setup |
| DEV-17 | Publish real exact-source Host with LaptopWinX64; native Start reaches checked HTTPS health and protected audit readiness without prohibited invocations in the observed wrapper/child process chain | Windows/native A evidence; not Linux, production or B acceptance |
| DEV-18 | On a uniquely owned Integration DB, create → backup/verify → official migrate → compatible seed → verify; required schema13/schema18/schema23 fixture profiles each get a minimal smoke when implemented | Use fresh separate DBs for incompatible schema scenarios; no CI-only schema17 path |
| DEV-19 | A selected normal login/read and one bounded write scenario produces expected native SQL effects through the SELECT-only oracle; wrong/elevated runtime and writable oracle refuse | Record actor/schema/scenario and exact counts; no claim of full historical route/AD-11 qualification |
| DEV-20 | Ordinary Stop/Start retains owned DB identity, signing/recovery state and selected business data; a new Development publication can use explicit compatible Verify without reseeding/recreating state; distinct fixture origin does not reuse another DB's state | One focused lifecycle run; preserve data needed for diagnosis |
| DEV-21 | Client AD-DEV-01 can consume the provider at recorded ToolsSha with its exact backend pin, publication receipt and fixture manifest; unsupported probes clearly NOT_RUN | Record client SHA separately; do not bump contract pin for tooling convenience |

If some selected fixture needs an unsupported native fault injection path, list that probe and reason as NOT_RUN and keep acceptance incomplete for that probe. Do not weaken the CI helper or claim a previous container result. Require full replay only when the actual change impacts that broader contract or an existing required gate demands it.

## Evidence record and PR checklist

Record base/head, backendSourceSha, toolsSha, clientSourceSha if applicable, environment, redacted configuration identity, actual commands, selected test discovery/executed/failed/skipped counts, effective profile/RID/lock, artifact/fixture hashes, SQL engine/schema proof, native-process trace, refusal cases, failures and CI run URLs. Use the `laptop-verification.json` sidecar and the PR/artifacts; keep existing strict capture formats intact. Missing environment or empty/required-skipped tests are NOT_RUN, never PASS.

- [ ] Scope distinguishes policy/docs, code and native qualification; roadmap updated only from observed evidence.
- [ ] No product/API/contract-pin change is hidden in workflow tooling.
- [ ] Exact-source publication and independent missing-profile guard verified.
- [ ] Host/migrator/product identity artifacts originate from the selected source, not merely the selected tools checkout.
- [ ] No laptop container/WSL/fallback call; SQL-free work remains SQL-free.
- [ ] Native fixture is supported explicitly; existing CI admission/fault protections unchanged.
- [ ] Native SQL/HTTPS TLS, least privilege, migration and state/cleanup boundaries retained.
- [ ] Actual Windows/SQL evidence and all NOT_RUN cases recorded separately from static/CI evidence.
- [ ] Existing workflow defaults/matrices/check names unchanged; applicable final-HEAD checks reviewed.
- [ ] B remains NOT_REQUESTED unless a distinct Owner request exists; no auto-merge or deployment claim.
