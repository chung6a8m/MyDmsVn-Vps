# Catalog and Security UNKNOWN recovery

## Product Update pilot

The pilot covers `PUT /api/v1/catalog/products/{id}` (`Catalog.products.Update`). It requires `Catalog.Products.Write` and a currently authenticated active session. The existing Product transaction updates Code, Name, Unit and the database audit owner/time. The request has an existing Product ID and no optimistic concurrency token. The retained outcome is the Product ID. No editor data or request body is stored in the journal.

Use the native Host with Desktop API and WEB5 enabled and an explicitly prepared schema14 database. Use the shipped FluentMigrator CLI with `migrate schema14`, following the existing verified TLS, backup, principal and writer-drain procedure. Apply the Desktop endpoint grants with the maintained grant script. A fresh schema14 database also needs the usual Web runtime provisioning and superuser binding. The native Desktop API Host also admits schema13 for legacy traffic. Use the same package generation across all Host instances for the origin.

For the coordinated Desktop pilot, set `MYDMSVN_DESKTOP_OPERATION_MODE=master-write-v1`. Product Update checks the capability before creating a pending slot or sending the write. Existing Desktop modes preserve the legacy routes and recovery rules. During the pilot, other Catalog and Security route behavior is unchanged.

## Checking an UNKNOWN result

Sign in as the original actor and open **UNKNOWN write — review**. Select **Check server status**. The same authenticated actor must still have the operation permission. For COMMITTED, the Desktop validates the returned identity and Product ID, removes the matching pending record, and displays the recovered ID. Refresh the Catalog from the current server state before continuing. The Desktop sends the original update at most once.

Keep the pending record if the result is missing, mismatched, unauthorized, expired or unavailable. An inaccessible/revoked actor does not get a special recovery path. A prior `readback` pending stays in its original protocol even after upgrade. A successful readback is an observation of current data. The pilot supplies COMMITTED recovery and leaves every unresolved negative case UNKNOWN.

## HTTP and database contract

Authenticate as usual. For the existing WEB5 context and resolution GETs, send `X-MyDmsVn-Master-Write: master-write-v1` to select this contract. The context returns the deployment epoch, actor and exact supported operation kinds. The mutation uses the same protocol header, UUIDv4 `Idempotency-Key`, deployment epoch and lowercase intent fingerprint. The Host derives the actor, command kind and target independently and recomputes the typed fingerprint. The fields are encoded as length-prefixed strict UTF-8 or tagged little-endian primitives, including explicit null. Input JSON field ordering and escaping are irrelevant once bound. Spelling and whitespace in text values remain significant.

Status uses the WEB5 epoch/fingerprint headers and returns its own contract version, actor, operation ID, epoch, kind, method, route scope, request target, fingerprint, state and result ID. Original WEB5 responses are still available without the selector. SQL serializes any use of the UUID with an exclusive transaction-owned lock and a database primary key. The mutation and the journal insert commit together. A duplicate or a collision cannot run the update again. Expired results keep their UUID reservation.

B: NOT REQUESTED.
