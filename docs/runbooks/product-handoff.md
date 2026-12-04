# Product handoff and Owner feedback — C/D

**Authority:** [OWN-VPS-06](../decisions/OWN-VPS-06.md). A produces the product and documentation; B adds package-specific trial observations when requested. C/D consume those outputs. The Owner is responsible for collecting, assessing and analyzing customer incidents before routing a concrete request back to A and/or B.

## What A supplies

For a published product, identify its actual binary assets, version/source, supported runtime/schema assumptions, configuration names and entry points. Include the migration/helpers needed by the documented procedure, installation/upgrade/recovery guidance, and known limitations. Document only files and commands actually delivered by that package.

For the native Windows product package, use the [laptop trial runbook](laptop-product-trial.md) and [database preparation](prepare-trial-database.md). The package contains Desktop, Host, migration/security tools and instructions. Its manifest identifies one source and exact payload; keep the scoped CI report and any requested B result with it. Windows A audit/component checks do not establish SQL Server 2017 or customer execution.

B observations, if any, identify the package, engine and scenarios actually tested. If B has not been requested, say so; do not make it an automatic publication prerequisite. A/CI evidence and B observations describe their own scope, not a customer's future installation.

## Deployment documentation used by C

The Owner or customer performs manual deployment using the package and its instructions. Document the environment-specific values they must supply: SQL instance/database and identities, runtime/OS prerequisites, service account and file locations, hostname/certificates/network binding where required, and backup/upgrade/rollback procedures applicable to the package.

Use the [Linux hosting architecture](../architecture/linux-hosting.md), [Linux deployment reference](vps-08-linux-deployment.md), [migration runbook](vps-07b-sql-migration.md) and [UNKNOWN write recovery](issue-7-unknown-write-recovery.md) for existing product behavior and procedures. The old VPS-08/VPS-09 candidate authorization and signed-evidence process is optional historical tooling, not a standing C/D task imposed by ordinary development. Its executable checks still apply if that specific tooling is explicitly invoked.

C/D documentation must distinguish the operational steps needed to run the actual software from the former project-wide acceptance ceremony. Preserve authentication, TLS/identity validation, least-privilege runtime access, schema checks, protected audit and safe recovery. Changing the workflow policy does not change those runtime contracts.

## Operation and feedback used by D

End users use the product and supplied operating/troubleshooting instructions. On an incident, the Owner gathers the relevant package/version, environment, observed behavior, reproduction steps and useful sanitized logs/correlation IDs, evaluates the impact and analyzes available evidence.

The Owner then sends one concrete request:

- **To A:** a product defect, documentation correction, feature or bounded technical investigation, with the available evidence and expected outcome.
- **To B:** a requested reproduction or trial against an identified published package and the relevant scenarios.

The project does not automatically start monitoring, provision customer infrastructure, create a standing deployment-acceptance backlog or dispatch protected workflows in response to C/D activity. A updates the affected product documentation as part of the change, so the next handoff carries the corrected instructions.

Infrastructure limitations and CI failures whose cause is unresolved after investigation follow the scoped debt policy in OWN-VPS-06. Known product defects remain A work; customer reports are not automatically classified as infrastructure debt.

For an exact schema19, schema20, schema21, schema22 or schema23 native Host, see the [permission cache handoff and measurement guide](permission-cache-handoff.md). The current candidate Windows manifest selects schema23, with permission and Catalog lookup caching disabled by default. Product/Warehouse empty-search remain separately qualified opt-in modes; Customer and Employee lookups remain SQL-backed. See [Catalog lookup cache handoff](catalog-lookup-cache-handoff.md) for exact schema selection, candidate evidence and restart/restore rules. Any Linux opt-in requires acceptance evidence for that exact package. Cache-off does not roll back either schema or its triggers.

A Security revision rejection requires the matching durable certificate and a current authorized baseline. Review the target and, for membership changes, the related role before submitting a new command. Refresh an import preview before applying again. A missing certificate, unavailable baseline or changed session keeps the original write fenced.
