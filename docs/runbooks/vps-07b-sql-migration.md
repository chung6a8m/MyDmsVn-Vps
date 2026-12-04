# VPS-07B — safe SQL Server migration operator runbook

For an explicitly selected schema19 package: run `dotnet MyDmsVn.Server.FluentMigrator.Cli.dll migrate schema19` with the same dedicated migration principal, verified TLS, writer drain, maintenance isolation and backup/restore prerequisites. Schema19 extends exact schema18 with the singleton Security authorization generation and six DML triggers. Reapply maintained runtime grants and verify exact schema19 before starting the new package. Older explicitly supported targets remain available; schema17 alone remains an isolated CI target. Neither Host nor launcher auto-migrates, and no downgrade is supported.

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

## VPS-CACHE-01A schema19 operation

The coordinated native Host selects schema19 with `MYDMSVN_PERMISSION_GENERATION_SCHEMA=enabled`, alongside WEB5, Desktop API, Master Write proof/required and Catalog rowversion settings. The schema19 package sets that capability explicitly; the schema20 package requires the additional Catalog-generation capability below. Older exact schema modes remain supported when the new setting is absent or disabled; selecting schema18 on schema19 (or schema19 on schema18) is refused. This setting is **not** a permission cache switch. Restore, replacement, history rewind or maintenance bypassing triggers requires draining/stopping the Host, verified schema/grants and restart; do not grant marker DML, disable triggers during service, or reuse a cache across database history. SQL2022 CI proof does not claim SQL2017 B or production acceptance. No in-place launcher package replacement/upgrade is implied; preserve existing state and pending recovery per the handoff runbook.

## VPS-CACHE-02A.1 schema20 Product generation

After review and exact-package qualification, explicitly execute `dotnet MyDmsVn.Server.FluentMigrator.Cli.dll migrate schema20` under the same guarded dedicated maintenance identity, verified SQL TLS, backup, drained writers and maintenance isolation. Schema20 adds only the Product lookup generation marker and trigger to schema19; the pinned full definition fingerprint is `C354F865C61A1DD1521AE94CD0DAC94D076BEF405904168ED70178ACB1FA1AC6`. Reapply the maintained runtime grants after migration and confirm exact admission. The matching Host requires `MYDMSVN_PERMISSION_GENERATION_SCHEMA=enabled` and `MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA=enabled` with the coordinated WEB5/Desktop/Master Write/rowversion flags. These are schema selectors, not switches to enable cache. The Windows candidate package selects both and leaves permission caching disabled. Product lookups remain SQL-only until A2 qualification. Never apply this migration to a live serving database; preserve pending operation journals and existing business data. No auto-migration or downgrade.

## VPS-CACHE-02B.2 schema21 Warehouse generation

The matching candidate package selects schema21. After verifying exact final source/package and obtaining separate maintenance/backup authorization, run `dotnet MyDmsVn.Server.FluentMigrator.Cli.dll migrate schema21`. Only fresh and verified exact20/21 paths are admitted; earlier populated schemas must first complete their supported explicit schema20 path. Full schema21 fingerprint is `306D35438763717A5DBD66FCC1304E184B736B72CC03505F4BB4D773D12C03A9`. Migration 021 adds only the Warehouse marker and trigger; no cache enablement. The guarded CLI requires a dedicated database CONTROL principal (the ordinary sysadmin refusal remains), verified TLS, both exact journals, maintenance isolation and writer drain. Reapply existing grants, including SELECT-only on the shared marker table; do not grant marker mutation or trigger DDL. Host selector `MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA=schema21` explicitly selects exact21; `enabled` retains exact20. Permission-generation schema selector remains enabled in both. Cache-off does not downgrade database or remove triggers. Do not run the candidate on customer systems before final CI and separate authorization.

## VPS-CACHE-02C.2 schema22 Customer generation

The schema22 candidate adds only the Customer marker and NOCOUNT trigger to schema21. The reviewed pinned full SHA256 is `A77406B75FB049E1FEB0BE51555AF80AB4B7184F4214DD85AA9D741046E5CC53`. The actual migration runner additionally requires both journals, exact definition/marker/ownership proof, the existing guarded maintenance identity with database CONTROL, verified TLS, explicit approval, backup and drained writers. With the verified matching package, explicitly run `dotnet MyDmsVn.Server.FluentMigrator.Cli.dll migrate schema22` only on a fresh database or verified exact schema21/22. Older populated databases must first finish the supported preceding explicit migration paths. Do not edit journals or use automatic downgrade. Reapply maintained SELECT-only marker and other runtime grants, without DDL or direct marker mutation privileges. Set `MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA=schema22` with the coordinated schema19 and existing WEB5/Desktop/Master Write/rowversion flags. `enabled` and `schema21` retain their exact previous meanings. Both caches remain disabled by default; Customer lookup is still uncached and Employee is deferred. Preserve backups, journal recovery and package identity. This is a source candidate, not deployment authorization. See [candidate evidence](../evidence/vps-cache-02c2-customer-generation-candidate.md).

## Schema23 Security revision conflicts

Use the coordinated package and `migrate schema23` with the same maintenance principal, writer drain and backup requirements. The guarded paths are fresh, exact schema22 upgrade, and exact schema23 re-entry. The full SHA256 is `1E33ECF44A7C1B5709022AF00B42EE9649D8C59B3AB868C87DB2F192964AE03F`. Reapply the maintained Web and Desktop API grants. The runtime needs EXECUTE on `dbo.RecordSecurityRevisionConflict`, alongside its existing read and mutation privileges. Select `MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA=schema23` in the coordinated Host. See [database preparation](prepare-trial-database.md) and [product handoff](product-handoff.md).
