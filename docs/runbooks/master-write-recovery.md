# Catalog and Security UNKNOWN recovery

## Catalog coverage

All twelve Catalog mutations use their existing transaction and require an active session and the family-specific Write permission. The journal retains only the affected ID and identity metadata. The normal success envelope remains the entity DTO for Create/Update and Unit for SetActive.

| Family and base route | Required permission | Write fields and sensitive data |
| --- | --- | --- |
| Products `/api/v1/catalog/products` | `Catalog.Products.Write` | Code, name, unit |
| Warehouses `/api/v1/catalog/warehouses` | `Catalog.Warehouses.Write` | Code, name, optional address |
| Employees `/api/v1/catalog/employees` | `Catalog.Employees.Write` | Code, name, optional phone and linked user ID |
| Customers `/api/v1/catalog/customers` | `Catalog.Customers.Write` | Code, name, optional address, phone and tax code |

For each family the operation kinds are `Catalog.<family>.Create`, `Catalog.<family>.Update` and `Catalog.<family>.SetActive`. The family name uses the lowercase URL segment.

| Operation | Method and path after base | Identity and transaction |
| --- | --- | --- |
| Create | POST at the base | No request target. Insert assigns the result ID and creation audit. |
| Update | PUT `/{id}` | Target is the existing ID. Update preserves active status and creation audit, sets updated time/actor, and retains existing duplicate-code and reference conflicts. |
| SetActive | PUT `/{id}/active` | Target is the existing ID and intent includes the exact boolean. The existing update sets active status and updated time/actor. |

In coordinated schema18 mode, existing-row Catalog writes carry the original canonical rowversion in `X-MyDmsVn-Catalog-RowVersion`; the version is bound into the operation fingerprint. Create has no expected version. A stale atomic update may record a durable `NOT_EXECUTED` terminal with `Catalog.ConcurrencyConflict`, but only in the admitted transaction, after SQL independently confirms a real stale row. The runtime can execute only the narrow conflict procedure; it cannot insert into the terminal audit directly. The audit identifies the runtime SQL principal, not a human operator, and the fixed conflict reason distinguishes this path. Desktop verifies the exact terminal identity, reason, and current readable rowversion before releasing its pending fence. A bare HTTP 409, mismatched certificate, or unavailable baseline leaves the outcome UNKNOWN. Reload and review the affected record before another edit or active-state change; do not retry or overwrite automatically. Status recovers the original affected ID, and Desktop loads current data from Catalog. Editor data and request bodies are excluded from the journal. Historical schema13–16 modes retain their original behavior.

Use the native Host with Desktop API and WEB5 enabled and an explicitly prepared schema18 database for Catalog, Security and terminal reconciliation. Schema14 offers Catalog COMMITTED only. Schema15 offers Catalog and configured Security COMMITTED only. Use the shipped FluentMigrator CLI with `migrate schema18`, following the existing verified TLS, backup, principal and writer-drain procedure. Apply the Desktop endpoint grants with the maintained grant script. A fresh schema18 database also needs the usual Web runtime provisioning and superuser binding. The native Desktop API Host also admits schema13 for legacy traffic when the coordinated mode is disabled. Set `MYDMSVN_MASTER_WRITE_REQUIRED=enabled` and `MYDMSVN_CATALOG_ROWVERSION=enabled` with WEB5 and Desktop API to require exact schema18 and a Host proof key at startup. With rowversion mode disabled, coordinated Master Write retains its exact schema16 mode; schema17 is only the intermediate CI migration candidate, not a production Host admission. The packaged Windows launcher does this and supplies a domain-separated key from its protected instance state. Startup never applies the migration. Use the same package generation across all Host instances for the origin.

For coordinated Desktop operation, set `MYDMSVN_DESKTOP_OPERATION_MODE=master-write-v1`. Each protected write checks capability before creating a pending slot or sending the write. Existing Desktop modes preserve the legacy routes and recovery rules.

## Security coverage

The existing Security administration SQL transaction performs the business write, revision checks and changed-row audit in `SecurityAuditEvents`. The outer unit of work adds the journal before committing. The original HTTP result contains assignment revision, optional related revision and changed status. The journal additionally retains the affected ID. Apply Import retains the target revision, added count and changed status.

| Kind | POST route | Target and concurrency | Permission and intent |
| --- | --- | --- | --- |
| `Security.User.Create` | `/api/v1/security/mutations` | New user; no request target or revision | Users.Manage; name, display name, optional email/active status, password |
| `Security.User.Update` | same | User ID and expected revision | Users.Manage; name, display name, optional email |
| `Security.User.SetActive` | same | User ID and expected revision | Users.Manage; active flag |
| `Security.User.SetPassword` | same | User ID and expected revision | Users.Manage; password |
| `Security.User.SetMembership` | same | User ID, related role ID, both expected revisions | Users.Manage; membership flag and existing role/business checks |
| `Security.User.SetPermission` | same | User ID and expected revision | Users.Manage; canonical permission and Allow/Deny/Inherit |
| `Security.Role.Create` | same | New role; no request target or revision | Roles.Manage; name and optional active status |
| `Security.Role.Update` | same | Role ID and expected revision | Roles.Manage; name |
| `Security.Role.SetActive` | same | Role ID and expected revision | Roles.Manage; active flag |
| `Security.Role.SetPermission` | same | Role ID and expected revision | Roles.Manage; canonical permission and assignment flag |
| `Security.User.Import` | `/api/v1/security/import/apply` | User ID, expected target revision and catalog digest | Users.Manage; exact import field text is part of the intent |
| `Security.Role.Import` | `/api/v1/security/import/apply` | Role ID, expected target revision and catalog digest | Roles.Manage; exact import field text is part of the intent |

Permissions above have the `Security.` prefix. Import Preview has no mutation or journal. The Desktop proof for Security is an independent 256-bit random value. The Host verifies typed identity and separately uses HMAC-SHA256 with the protected Host key, version, deployment and UUID to bind all typed fields, including password. Set `MYDMSVN_MASTER_WRITE_HMAC_KEY` to a canonical base64-encoded random 32-byte key through the Host's protected configuration. Use the same value across restarts and all Host instances serving the deployment. Store its backup separately from the SQL database. Without the key, Host advertises Catalog capability only. The Desktop, status payload and logs receive no digest or key. The journal excludes passwords, personal detail values and import bodies. Duplicate responses do not disclose whether a supplied secret matched. A new record using legacy Security readback also uses a random proof.

## Checking an UNKNOWN result

Sign in as the original actor and open **UNKNOWN write — review**. Select **Check server status**. The same authenticated actor must still have the operation permission. For COMMITTED, the Desktop validates the returned identity and result ID, removes the matching pending record, and displays the recovered ID. Closing the recovery dialog opens the relevant Catalog and loads its current state. The Desktop sends the original mutation at most once.

Keep the pending record if the result is missing, mismatched, unauthorized, expired or unavailable. An inaccessible/revoked actor does not get a special recovery path. A prior `readback` pending stays in its original protocol even after upgrade. A successful readback is an observation of current data. A terminal case follows the operator procedure below. All other unresolved negative cases remain UNKNOWN.

## Certified NOT_EXECUTED

Use a separate SQL identity in `MyDmsVnWebOperationOperatorRole`. Start by identifying the exact pending version, operation ID, deployment epoch, actor, kind, target and public proof over a trusted support channel. Independently establish that the original operation did not affect business data. The supported evidence categories are `VerifiedRollback` and `VerifiedPreDispatchStop`. Keep the evidence in the support case and supply its immutable reference. A missing journal, target, reply or log entry is insufficient on its own.

Run `dbo.InspectMasterWriteResolution` in an explicit transaction with `@operation,@epoch,@actor,@kind,@target,@proof` (`@proof` is the 32 decoded bytes). A retained disposition is authoritative for the submitted identity. An INDETERMINATE response keeps UNKNOWN. Once independent evidence establishes a negative outcome, use an explicit transaction to run `dbo.RecordMasterWriteNotExecuted` with those six values plus a new UUIDv4 `@decision`, a case ID `@case`, an allowed `@reason` and the `@evidence` reference. Commit, then reread independently as operator. After a lost ACK, inspect first. Do not derive a certificate from the lost ACK and do not overwrite an existing disposition.

Use a new operator connection for the durable reread, especially after a timeout or disconnect. For example, with typed variables bound from the case:

```sql
BEGIN TRANSACTION;
EXEC dbo.InspectMasterWriteResolution
    @operation=@operation, @epoch=@epoch, @actor=@actor, @kind=@kind,
    @target=@target, @proof=@proof;
COMMIT;
```

The operator transaction acquires the same UUID/epoch fence as the business transaction. Any previously committed result blocks certification. A terminal row includes its audit evidence reference and prevents subsequent commits with the same UUID. The HTTP runtime has read authority for the audit, with no operator procedure authority. The HTTP response exposes only the decision ID, case ID and timestamp from that audit.

In Desktop, select **Check server status** and confirm the exact displayed decision. At confirmation the app reauthenticates the result against the displayed identity and retrieves current authorized data before clearing the original record. A changed pending, changed certificate, network failure, denied read, and unavailable baseline preserve the fence. Continue from the current baseline with a new intent and UUID.

## HTTP and database contract

Authenticate as usual. For the existing WEB5 context and resolution GETs, send `X-MyDmsVn-Master-Write: master-write-v1` to select this contract. The context returns the deployment epoch, actor and exact supported operation kinds. The mutation uses the same protocol header, UUIDv4 `Idempotency-Key`, deployment epoch and a lowercase 64-character proof. The Host derives actor, command kind and target independently. It recomputes the Catalog fingerprint and binds Security intent through the separate server HMAC. The fields are encoded as length-prefixed strict UTF-8 or tagged little-endian primitives, including explicit null. Input JSON field ordering and escaping are irrelevant once bound. Spelling and whitespace in text values remain significant.

Status uses the WEB5 epoch/fingerprint headers and returns its own contract version, actor, operation ID, epoch, kind, method, route scope, request target, fingerprint, state and result ID. Original WEB5 responses are still available without the selector. SQL serializes any use of the UUID with an exclusive transaction-owned lock and a database primary key. The mutation and the journal insert commit together. A duplicate or a collision cannot run the update again. Expired results keep their UUID reservation.

B: NOT REQUESTED.
