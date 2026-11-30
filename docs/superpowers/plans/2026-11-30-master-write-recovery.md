# Catalog and Security write recovery

1. Add a typed fingerprint test and a schema14 append-only journal. Add the optional `master-write-v1` variant to the existing WEB5 context and resolution routes. Check the current SQL session, deployment epoch and permission within the journal transaction. Serialize writers by database and UUID. Wire Product Update from Desktop through the existing application transaction and recover from the retained product ID. Exercise rollback and lost ACK in a disposable database.
2. Extend the same contract to the other 11 Catalog commands. Derive target identity and fingerprints from typed requests. Check created IDs, previously inactive and subsequently modified rows, grants and duplicate effects.
3. Extend the contract to typed Security user, role and import commands. Store a random public proof and a separate server HMAC of the typed intent, including secrets. Take the result ID and revision from the existing transaction, then test collisions, permission loss and revoked sessions.
4. Add operator-only terminal recording using the same transaction fence and a durable audit. Bind Desktop confirmation to the displayed identity, reread the same certificate and use the existing exact-record clear. Test operator ACK loss, late writes, pending replacement and historical readback.

Each increment has separate stacked PR evidence. Preserve the immutable 57-route inventory and the existing WEB4/WEB5 response shapes when the new protocol header is absent.
