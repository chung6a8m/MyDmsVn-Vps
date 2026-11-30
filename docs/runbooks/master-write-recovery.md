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

Catalog commands have no optimistic concurrency token. Updates retain the existing authorization and behavior when an object changes later. Status recovers the original affected ID, and Desktop loads current data from Catalog. Editor data and request bodies are excluded from the journal.

Use the native Host with Desktop API and WEB5 enabled and an explicitly prepared schema14 database. Use the shipped FluentMigrator CLI with `migrate schema14`, following the existing verified TLS, backup, principal and writer-drain procedure. Apply the Desktop endpoint grants with the maintained grant script. A fresh schema14 database also needs the usual Web runtime provisioning and superuser binding. The native Desktop API Host also admits schema13 for legacy traffic. Use the same package generation across all Host instances for the origin.

For coordinated Desktop operation, set `MYDMSVN_DESKTOP_OPERATION_MODE=master-write-v1`. Each protected write checks capability before creating a pending slot or sending the write. Existing Desktop modes preserve the legacy routes and recovery rules. Security writes in this increment use historical readback.

## Checking an UNKNOWN result

Sign in as the original actor and open **UNKNOWN write — review**. Select **Check server status**. The same authenticated actor must still have the operation permission. For COMMITTED, the Desktop validates the returned identity and result ID, removes the matching pending record, and displays the recovered ID. Closing the recovery dialog opens the relevant Catalog and loads its current state. The Desktop sends the original mutation at most once.

Keep the pending record if the result is missing, mismatched, unauthorized, expired or unavailable. An inaccessible/revoked actor does not get a special recovery path. A prior `readback` pending stays in its original protocol even after upgrade. A successful readback is an observation of current data. This increment supplies COMMITTED recovery and leaves every unresolved negative case UNKNOWN.

## HTTP and database contract

Authenticate as usual. For the existing WEB5 context and resolution GETs, send `X-MyDmsVn-Master-Write: master-write-v1` to select this contract. The context returns the deployment epoch, actor and exact supported operation kinds. The mutation uses the same protocol header, UUIDv4 `Idempotency-Key`, deployment epoch and lowercase intent fingerprint. The Host derives the actor, command kind and target independently and recomputes the typed fingerprint. The fields are encoded as length-prefixed strict UTF-8 or tagged little-endian primitives, including explicit null. Input JSON field ordering and escaping are irrelevant once bound. Spelling and whitespace in text values remain significant.

Status uses the WEB5 epoch/fingerprint headers and returns its own contract version, actor, operation ID, epoch, kind, method, route scope, request target, fingerprint, state and result ID. Original WEB5 responses are still available without the selector. SQL serializes any use of the UUID with an exclusive transaction-owned lock and a database primary key. The mutation and the journal insert commit together. A duplicate or a collision cannot run the update again. Expired results keep their UUID reservation.

B: NOT REQUESTED.
