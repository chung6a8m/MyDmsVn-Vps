# On-demand laptop product trial — B

**Authority:** [OWN-VPS-06](../decisions/OWN-VPS-06.md). **This page defines the B contract; it is not an executable runbook for a capability already completed.** Current implementation/follow-up is tracked only in the [roadmap](../roadmap/README.md).

## When to use B

Run B when the Owner requests a trial of an identified released package and a concrete set of scenarios. An ordinary PR, merge, CI run or publication does not create a B request. With no request, B is **NOT REQUESTED**, which does not block A.

The intended environment is the existing Windows laptop and its real **SQL Server 2017 Developer** instance. Use a designated non-production trial database; existing data needed for repeat trials should survive ordinary stop/start. Database initialization, migration and cleanup must identify their owned database explicitly. No default destructive reset or silent use of a customer database.

B consumes the binary assets from A with declared runtime prerequisites. It must not require source checkout, an SDK to rebuild helpers, Docker, WSL, Nginx or systemd as its default laptop path. Transport/authentication requirements of the application still apply; this is not authorization to disable certificate validation or product checks.

## Current gaps — follow-up implementation in A

1. `HostServiceCollectionExtensions` and `PortableProtectedSecurityAuditSink` currently reject protected audit on non-Linux systems. A Windows implementation must preserve the required audit and WEB6 behavior before full native-Windows B can be claimed. Turning off WEB6/audit is not an equivalent trial.
2. The [existing simulation](local-fullstack-simulation.md) uses SQL2022 in Docker and Host/Nginx/systemd in WSL. Even the prebuilt pair path builds SQL tooling and depends on its owning checkout. It remains optional A tooling, not the B implementation described here.
3. A complete package must include the compatible Desktop, Host, migrator/helpers actually needed, configuration examples and instructions, with declared runtime and schema support. The exact packaging command/entry point is follow-up work; this document invents no runnable command.
4. Existing SQL2022 CI results and historical schema-13 observations are not SQL Server 2017 execution evidence. Record that engine/version when a requested B run actually uses it.

These gaps can be implemented and tested as A work. They do not require a B session after each implementation change. A requested scenario that depends on an unimplemented gap is recorded accurately for that scope.

## Contract for a future requested trial

| Step | Expected behavior |
| --- | --- |
| Select product | Identify the published package/version and requested scenarios. Use the same package throughout the trial. |
| Configure | Read the user-designated SQL instance/database and package settings. Keep secrets outside source and logs. |
| Prepare | Use the packaged migration/configuration tools for the selected fresh or supported existing trial database; preserve data outside the owned scope. |
| Run | Start the packaged native Host and Desktop on Windows. Ordinary stop/start retains the chosen trial data. |
| Verify | Execute the requested workflows and related automated checks against the real database; observe the actual result. |
| Report | Record package identity, Windows/SQL engine, scenarios, PASS/FAIL/NOT RUN and useful sanitized logs or correlation IDs. |

The report is one record of this requested session. It need not reproduce all CI output, old deployment receipts or a signed operational packet. A later package does not inherit the result, and publishing it does not automatically schedule another B session.

If a failure occurs, preserve the data/logs needed for the selected investigation and return a concrete defect or investigation request to A. Recovery, pending operations, permissions and transaction correctness remain product responsibilities. For handoff and customer-originated feedback, use the [product handoff guide](product-handoff.md).
