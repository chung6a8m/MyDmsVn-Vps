# VPS-07B — safe SQL Server migration operator runbook

Current Catalog rowversion package: explicitly run `dotnet MyDmsVn.Server.FluentMigrator.Cli.dll migrate schema18` with the same dedicated migration principal, TLS, writer drain, maintenance isolation and backup/restore prerequisites. The guarded migration accepts supported exact earlier states, including verified schema16 and schema17; schema18 adds the narrow durable conflict procedure to the pinned schema17 definition. Reapply the maintained runtime grants and verify exact schema18 before starting the new package. Schema17 alone remains a CI candidate target; neither the Host nor the launcher migrates on startup. No downgrade is supported. The original schema13 bridge examples below remain historical guidance.

**Lifecycle scope — 2026-11-30:** [OWN-VPS-06](../decisions/OWN-VPS-06.md) prospectively replaces the standing VPS-08/VPS-09 release obligations below. This remains migration reference material for the selected package/database in A, requested B or manual C; its SQL2022 observations are historical, not SQL Server 2017 or customer-production evidence. Role labels may be fulfilled by one solo developer and do not add a second-human prerequisite. Keep actual database authorization, distinct runtime/migration identities, read-only verification, writer drain, backup/restore, schema admission and failure checks unchanged. This policy does not authorize a migration or bypass the CLI safeguards.

**Status:** VPS-07B migration procedure independently reviewed and exercised on **disposable SQL2022** ([PR #26](https://github.com/chung6a8m/MyDmsVn-Vps/pull/26)); **not approved for real business databases, protected staging or production**. Owner decision [OWN-VPS-02](../decisions/OWN-VPS-02.md) mandates fresh and independently proven existing-database paths. Protected staging is VPS-08 and release authorization belongs to VPS-09.

## Preconditions and trust boundary

1. Obtain explicit Owner/operator authorization for the exact deployment SHA, database identity, target schema and maintenance window. **No migration automatically runs when HttpHost starts.** The existing net48 DbUp command stays available for legacy tests; never run DbUp and FM independently against the same already-cutover database.
2. Provision a dedicated **database CONTROL** migration identity, **not** the API runtime identity or read-only oracle. SQL Server RESTRICTED_USER requires temporary membership in `db_owner` (or an independently approved equivalent restricted-access server role); this membership must be granted only for maintenance and revoked afterward. Do not use a normal `sysadmin` login for production migration. Original writer-drain validation additionally requires read-only server DMV visibility: `VIEW SERVER STATE`, `VIEW ANY DEFINITION` and on SQL Server 2022+ `VIEW SERVER PERFORMANCE STATE`; an explicitly authorized DBA must approve these grants and their revocation schedule. Do not use the sysadmin login as the normal production migration principal.
3. Confirm an *application database*, never `master`, `model`, `msdb`, or `tempdb`. The SQL client connection must specify `Initial Catalog`, `Encrypt=True`, `TrustServerCertificate=False`, a trusted certificate chain and matching hostname. Database secrets must be injected by an approved secret manager, never placed in command arguments, source control, screenshots or CI logs.
4. Stop or drain all application services, desktop API writers and operator jobs. Set and independently verify `RESTRICTED_USER` under DBA supervision. The CLI **does not** kill sessions, change database access modes, elevate itself, provision login rights or relax maintenance checks. A short bounded (up to three 200 ms) repeat of the **same** read-only DMV admission is allowed only for a transient `Migration.WritersNotDrained` race under the existing migration application lock; an active writer still blocks all attempts. It does not wait for a maintenance window, suppress an error or mutate journals. Independently verify no outstanding transactions or active writers.
5. Take an off-host protected SQL backup and a tested restore before touching historical data. Example for the DBA's already-approved database and path, not an automatic script:

```sql
BACKUP DATABASE [ApprovedAppDatabase]
TO DISK = N'<approved off-host backup path>'
WITH COPY_ONLY, INIT, CHECKSUM;
RESTORE VERIFYONLY FROM DISK = N'<approved off-host backup path>'
WITH CHECKSUM;
```

Record backup media ID, cryptographic digest, restore destination, operator and timestamp in private release evidence. A disposable Docker `BACKUP/RESTORE` CI rehearsal does **not** substitute for a production backup.

## Exact admission policy

| Source state | Allowed operation |
| --- | --- |
| Truly empty app DB with no user objects or migration journals | Fresh, explicitly target schema10/12/13 |
| Exact DbUp schema9/10/11/12 (native frozen fingerprint, ordered original `SchemaVersions`, writer drain) | Bridge *only completed versions*, then run forward to explicitly selected target |
| Exact DbUp schema13 | Bridge 1..13, then verified no-op; journal history never rewritten |
| Exact matching dual journal already present | Verified forward-only migration or no-op |
| Unknown, partial, missing/duplicate/reordered/future journal, altered object/permission or insufficient maintenance visibility | **REFUSE** without intentional schema mutation |
| Failed/interrupted upgrade | STOP; reconcile source rows, ledger/value balances, both journals and native schema hash before retry or backup restore |

Native schema fingerprinting excludes **only** the specifically proven `dbo.FluentMigratorVersionInfo` table signature. A database-scope extended-property marker `MyDmsVn.FluentMigratorBridge=vps07b-v1` is written atomically with the initial FM journal; missing/forged markers and deleted FM journal **must be treated as corruption**, never auto-restamped. The original `dbo.SchemaVersions` table and scripts 001–013 remain untouched. PUBLIC grants on application objects, inherited from `SCHEMA::dbo`, or at database scope are refused before mutation. A valid DbUp `SchemaVersions.ScriptName` must use the complete original `MyDmsVn.Server.DbMigrator.Scripts.*` resource name; bare aliases are not trusted migration history.

## Command and release gates

Only after all prerequisites and independent approval:

```bash
export VPS07B_SQL_CONNECTION_STRING='<secret-manager-provided verified SQL connection>'
export VPS07B_OPERATOR_APPROVAL='approved-maintenance-and-verified-backup'
dotnet MyDmsVn.Server.FluentMigrator.Cli.dll migrate schema13
```

Choose `schema10` or `schema12` only when explicitly intended. Exit 0 means the guarded CLI completed and verified both journals and native schema; 2 denotes invalid options/operator approval, 4 preflight refusal, and 1 unresolved migration failure. **Exit 0 is not a production release approval**: separately compare read-only SQL row counts, source/stock ledger, valuation/COGS, sessions, protected operation records and owned application grants. Record exact SHA, SQL version, journal hashes, backup, stop/start timestamps and independent reviewer. Do not expose raw SQL error/row data in shared logs.

For failure: keep writers stopped, capture sanitized error code and database state, do not truncate/drop either journal, do not use `Down()` or manually backfill versions. **Interrupted fresh installation at versions 0–8 is deliberately NOT retryable on the same database** because no approved native fingerprints cover those partial schemas. A DBA must verify the database was never used, then replace it with a new empty database; otherwise restore a verified protected backup. Independent DBA must decide whether a verified retry is safe or restore the tested backup. Re-run schema and HTTP admission before restarting services. Production release, systemd, reverse proxy, secrets and rollback remain blocked on VPS-08/VPS-09.

## VPS-CACHE-01A schema19 qualification (CI-only)

Schema19 is a guarded candidate restricted to the disposable permission CI database. Do not select it for a laptop, production or customer package yet. The normal packaged target remains schema18. The candidate adds six DML triggers and a singleton Security authorization generation. Runtime grants remain read-only on this marker; do not grant marker mutation or trigger alteration. Existing database upgrades require actual SQL-login mapped maintenance/runtime identities and the original restricted-user/drain/backup proof; do not substitute a WITHOUT LOGIN user. Fresh hash observation alone is not upgrade or deployment acceptance. The qualification PR records exact fresh/upgrade/re-entry, rollback, privileges, contention and remaining gates before promoting schema19.
