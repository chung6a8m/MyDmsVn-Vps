# On-demand laptop product trial — B

**Authority:** [OWN-VPS-06](../decisions/OWN-VPS-06.md). Use the published native Windows package and the commands below for a requested B session. The [roadmap](../roadmap/README.md) owns live implementation status; the implementation [PR #53](https://github.com/chung6a8m/MyDmsVn-Vps/pull/53) and follow-up [PRs #55](https://github.com/chung6a8m/MyDmsVn-Vps/pull/55), [#56](https://github.com/chung6a8m/MyDmsVn-Vps/pull/56) and [#54](https://github.com/chung6a8m/MyDmsVn-Vps/pull/54) record scoped A validation and package artifacts.

## When to use B

Run B when the Owner requests an identified package and concrete scenarios. A PR, merge, CI run or publication does not create a B request. Without that request, B is **NOT REQUESTED**, which does not block A.

The intended environment is the existing Windows laptop and real **SQL Server 2017 Developer**, using a designated non-production database. Start, Stop and Resume retain that database, audit, signing identity and Desktop pending operations. Customer databases and the shared SQL service are not managed by the launcher.

The package contains Desktop `net48/x86`, native Host `net10.0`, the FluentMigrator CLI, the existing security administration executable, principal SQL scripts and instructions. B requires declared runtimes, Windows PowerShell and a prepared database/certificate; it does not build from source or require an SDK, Docker, WSL, Nginx or systemd. The [Docker/WSL simulation](local-fullstack-simulation.md) remains optional A tooling.

## Select and prepare once

1. Download the `mydmsvn-laptop-product-<source SHA>` artifact from the selected successful [Windows product workflow](../../.github/workflows/windows-laptop-trial.yml). Extract the inner `mydmsvn-laptop-<source SHA>.zip` into a new local directory. Keep the source SHA, manifest and scoped CI report with the chosen product.
2. Install .NET Framework 4.8 and both x64 .NET 10 shared runtimes: `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App`. Use 64-bit Windows PowerShell 5.1 or supported PowerShell on Windows. The runtime launcher checks these prerequisites without calling an SDK.
3. Follow [database and private configuration preparation](prepare-trial-database.md). It covers a fresh named database or supported existing schema, distinct migration/runtime principals, the actual packaged migration and bootstrap commands, verified SQL TLS, a trusted TLS server PFX whose DNS or IP SAN matches the selected loopback origin and private configuration ACLs. Initialize requires a prepared schema23 database; it does not migrate or provision one.
4. Select a new absolute local state directory outside the package, for example `C:\private\trial-state`. Each trial database/profile uses its own HTTPS authority/port. Initialization persists an origin/database reservation because Desktop pending-operation storage is scoped to the Windows user and HTTPS authority.

The manifest detects changed, missing, extra and unsafe payload paths, and saved state pins its exact hash. Obtain the initial package from the selected trusted CI artifact; a hash manifest alone is not a publisher signature. Leave the package unchanged and keep secrets in private files outside it.

## Runtime commands

From the extracted package directory:

```powershell
.\Invoke-MyDmsVnLaptopTrial.ps1 -Action Initialize -ConfigurationPath C:\private\trial.json -StateRoot C:\private\trial-state
.\Invoke-MyDmsVnLaptopTrial.ps1 -Action Start -StateRoot C:\private\trial-state
.\Invoke-MyDmsVnLaptopTrial.ps1 -Action Verify -StateRoot C:\private\trial-state
.\Invoke-MyDmsVnLaptopTrial.ps1 -Action Stop -StateRoot C:\private\trial-state
.\Invoke-MyDmsVnLaptopTrial.ps1 -Action Resume -StateRoot C:\private\trial-state
```

| Action | Behavior |
| --- | --- |
| Initialize | Validate package, runtimes, private configuration, PFX private key, validity, TLS server use, trust and origin identity, plus actual SQL identity. Reserve the origin/database binding and finish the protected profile. Retry a provably owned incomplete initialization with the same inputs. |
| Start / Resume | Revalidate the saved package/configuration/database; run the Host's schema, restricted-principal, superuser and protected-audit admission before listening. Require verified HTTPS health on a loopback port owned by that Host, then launch Desktop. |
| Verify | Check package, process ownership, database identity and HTTPS/audit readiness. Report SQL version and edition from the current observation. Refuse an unavailable database or unresolved process receipt. |
| Stop | Ask the owned Desktop to close, then stop the owned Host. Retain database, configuration, audit and pending operations. Refuse a process identity mismatch. |

Use an HTTPS origin on `localhost` (DNS SAN) or `127.0.0.1` (IP address SAN). A certificate refusal leaves the selected state directory and origin reservation uncreated. See [database and certificate preparation](prepare-trial-database.md) for the safe error codes and corrections.

`Start`/`Resume -NoDesktop` runs only the Host for a selected automated check. `Verify -DesktopSmoke` additionally opens and closes the login form; it is not an attended GUI, login or business test. Commands for the same state are serialized. If Desktop has an open confirmation/dialog, close it normally and retry Stop.

There is no automatic migration, seed, credential reset, cleanup or database deletion in these actions. Resume keeps the same package, database identity/epoch, origin and signing identity. Replacing a package or switching a database in place is refused; an upgrade/recovery exercise requires its own explicit preparation and requested scenarios.

## Retry after a launcher state failure

If Initialize reports `InitializationAdmissionFailed`, correct the storage or permissions problem in the parent directory and rerun Initialize with the same inputs once the selected state path is available. The launcher stages a private preparation receipt in a sibling directory and publishes it together with the selected state directory before reserving the origin. An interruption can leave a `.mydmsvn-initialize-*` sibling. Keep it for diagnosis and use the originally selected path for the retry. Preserve a directory already present at that selected path and report it for investigation if the launcher cannot establish its ownership.

If Initialize reports `InitializationIncomplete` or `InitializationStateWriteFailed`, correct the storage or permissions problem and rerun Initialize with the same package, state root, configuration, certificate and database. The launcher uses its private preparation receipt and the matching origin reservation to finish the existing profile. It retains the signing identity, PFX and audit bytes. A completed profile returns `StateAlreadyExists`. If the original preparation receipt is missing, an existing reservation conflicts, or a resource is missing from an already reserved profile, keep all files for diagnosis. This includes partial profiles created by an older launcher without a preparation receipt.

If Start or Resume reports a process receipt error, restore access to the existing private state and retry Resume to continue, or Stop to close the owned processes. The launcher records a launch identifier before creating a Host or Desktop, then saves the observed process identity. A failed receipt write rolls back only the child created by that call. If a child survives an interruption, the next Resume or Stop first reconciles its launch identifier, Windows owner and executable. Ambiguous ownership or unavailable state prevents a new launch. Keep the state and logs when the launcher refuses recovery.

## Requested scenarios and useful results

After Start, sign in with the prepared application account and run the requested workflows. Retain existing transaction, permissions, idempotency and pending-operation recovery behavior. Stopping a Host during an HTTP operation can leave an UNKNOWN outcome; keep the normal pending state and resolve it through the application rather than deleting it or the origin reservation.

Record one concise session result: package/source/manifest identity, Windows and SQL engine/version, requested scenarios, PASS/FAIL/NOT RUN and useful sanitized logs or correlation IDs. Logs are under the private state's `logs` directory; protected audit is `audit\security.jsonl`. Do not include connection strings, passwords or signing keys in a report.

A later package does not inherit this result, and publishing it does not automatically schedule another B session. Actual Windows audit tests, PowerShell safety tests and source-free binary smoke are A evidence. Linux SQL2022 tests do not establish Windows/SQL2017 operation. A requested scenario that was not run remains NOT RUN.

On failure, retain the selected database, state and relevant logs and return a concrete defect or investigation to A. For manual customer handoff and customer-originated feedback, use the [handoff guide](product-handoff.md).

## Recover a Sales draft after signing in

If a session refresh fails before a Sales Save is sent, keep Desktop running and sign in again as the same application user. This also covers a refresh that another request starts while Sales is checking the operation context or waiting to save. Open Sales after Desktop checks the current permissions. If you still have Sales read and write access, the editor can show **Draft restored** and **Unsaved changes**. Review the draft and click **Save** once when you are ready to submit it. Desktop keeps this draft in memory during reauthentication and a restart discards it.

If Desktop shows **UNKNOWN** or a pending write blocks Save, keep the pending intent and follow the [UNKNOWN write recovery runbook](issue-7-unknown-write-recovery.md). An error or cancellation after a Sales request may have reached the Host leaves its outcome unresolved. Keep the package identity, refresh result and available correlation IDs when reporting the failure. The cause of the original incident remains under investigation. [Issue #45](https://github.com/chung6a8m/MyDmsVn-Vps/issues/45).
