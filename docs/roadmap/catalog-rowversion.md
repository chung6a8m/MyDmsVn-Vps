# Catalog rowversion — implementation sequence

Owner request: 2026-12-01. Base: `529063673120b91bd2f950d74fe0b14baecfae20` (PR #60 merged).
Scope: Products, Warehouses, Employees and Customers. A work; B NOT REQUESTED.

## RV-01 — SQL and wire foundation (CI VERIFIED on 58a5767)

- Proposed schema17 adds exactly one SQL Server-generated, non-null, eight-byte
  rowversion column per Catalog table. Existing business data stays intact.
- The candidate SQL is embedded in a test assembly ONLY. The dedicated disposable
  schema16 A test applies it transactionally and rolls it back; the runtime,
  guarded migrator, schema admission and packaged launcher remain unchanged.
- Shared Contracts helper encodes opaque canonical padded Base64 and binds the
  expected version into a domain-separated fingerprint for the eight existing-row
  mutations. Create has no expected version. Historical master-write-v1
  fingerprints and existing journal rows are not rewritten.
- Added unit tests and the SQL candidate oracle to the existing master-write SQL
  CI selection. No compile, runtime or SQL PASS is claimed before inspecting
  actual final-HEAD CI.

## RV-02A — guarded schema17 migration and SQL fingerprint candidate

CI VERIFIED on `309e01617a3508e91dc11a6bb5988a4712ea63c6`: 12/12 workflows,
4/4 existing master-write SQL and 2/2 schema17 candidate tests. [SQL proof](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46558723350/job/142340336841). Actual RV-01 proof: 12/12 workflow success,
1274/1274 Host tests and 4/4 dedicated master-write SQL tests on `58a5767`:
[real SQL run](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46556401689).
No B trial requested.

The version17 migration is registered in FluentMigrator and appends to both journals.
The CLI permits schema17 ONLY in the existing disposable TLS SQL CI environment.
Host schema admission remains unchanged; no deployed database may be upgraded by this draft.
CI verifies fresh, exact16 upgrade, forced fault rollback, re-entry, preservation of all
four Catalog rows, equal full fingerprints, and explicit Host refusal of schema17.
The candidate discovery proof checks all four rowversion column definitions and
compares the rest of the schema to the immutable schema16 fingerprint. It emits the full
schema17 fingerprint for pinning; it is not a replacement for the full runtime fingerprint.
No guessed fingerprint is accepted. The first CI run on `1b2ac90` observed
`BB47BE514AB4EE1035D6B644DDECA9F697C93735B4F310A319564AA885E38F2D` for the fresh schema17 path, but failed before the upgrade path at
SQL error 1934 (sqlcmd QUOTED_IDENTIFIER OFF during Employees seed).
[Original SQL log](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46557743045/job/142336972011).
The review fix pins this observed candidate hash (not Host admission), makes seed
DML atomic with the required SQL SET profile, requires the actual injected SQL
51750 rollback result and exact schema16 recheck, adds non-CI refusal evidence
and a schema-drift negative test. The final-head run confirmed all three migration paths, the injected 51750 rollback,
non-CI refusal and drift rejection.

## RV-02B — activate schema18 and end-to-end Catalog concurrency

Initial versioned runtime HEAD `9af0363`: 12/12 workflows SUCCESS. PR #63 now
includes the terminal conflict completion and package cutover; the new final HEAD
must pass Full CI and review before the stacked chain is merged.

Schema17 remains immutable. Migration 018 adds a narrow SQL terminal conflict
procedure. Exact schema18 admission checks the pinned schema17 fingerprint and
the exact reviewed procedure definition and metadata; the full schema18 fingerprint
is now pinned to `5F3D0B4A2CD9B904B8A48A1F6C3F2BBAEFC2918D4E0AF7D4B679E9716568451C` from [real SQL fresh/upgrade/re-entry evidence](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46564910125/job/142361375259) at intermediate HEAD `410d236`. The final-HEAD run must reproduce it. The guarded CLI
can explicitly migrate to schema18; the Windows package declares schema18 and
enables coordinated Master Write and Catalog rowversion. No startup migration.

All four Catalog families return rowVersion and use an atomic key-and-version
predicate. The eight existing-row mutations bind the expected token to their
operation identity. Only a genuinely stale zero-row mutation in the admitted
transaction can record the fixed terminal conflict reason; audit DML and the
general operator procedure remain unavailable to the restricted runtime. Desktop
releases its fence only after verifying exact terminal identity and readable
current rowversion; wrong/unavailable proof stays UNKNOWN. Dirty edits retain
their original token until explicit reload/review. There is no automatic resend.

New tests exercise the real restricted SQL login, all four families, terminal
replay and rollback, invalid proof, exact schema admission and migration, and
Desktop certificate mismatch/lost ACK/editor reload behavior. These additions
are not PASS until the new final HEAD is verified. B NOT REQUESTED.

Required before enabling the feature:

1. Register the verified migration in the guarded FluentMigrator path. Prove
   fresh schema18 and exact schema16-to-17-to-18 with real SQL, including both journals,
   existing rows, runtime privilege checks, invalid/partial schema rejection and
   the exact definition fingerprint. Never guess the fingerprint or relax it.
   Update deployment/package capability, launcher, preflight and rollback
   documentation. Do not migrate implicitly from Host or Start/Resume.
2. Map rowversion as server-generated binary(8); do not insert/set it.
   Catalog detail and editable list DTOs include rowVersion. Insert returns
   the database-generated version; update returns the persisted version.
   Lookup-only contracts remain unchanged unless a consumer edits from them.
3. Update/SetActive require the original canonical token for a version-capable
   coordinated client. Reject missing, malformed or old-protocol writes
   before mutation on the new schema; do not silently allow last-writer-wins.
   Preserve historical schema/contract modes until coordinated cutover.
   In SQL the mutation predicate is primary key AND expected rowversion,
   in the same transaction as journal admission/completion. Distinguish
   missing record from stale version without permitting a check-then-write race.
   Return a stable 409 Catalog.ConcurrencyConflict for stale writes, not
   duplicate-code, ambiguous timeout or falsely COMMITTED. Keep original
   authorization and validation ordering.
4. Desktop net48 carries the original token with its editor snapshot.
   List refresh never silently re-bases dirty data. On conflict keep edits,
   offer explicit reload/review, then allow a new Save using a freshly observed
   version and new operation identity. No automatic retry or force overwrite.
   SetActive must use the same version guard. Refresh version after success or require an explicit reload when a Unit response does not carry the new token.
5. Negotiate support explicitly. Bind version into the exact original
   operation fingerprint on both serializers. Preserve historical resolution
   of committed/terminal pending operations, including across upgrade;
   GET/status alone never certifies NOT_EXECUTED. Conflict is a known
   rejection only with proof of no mutation; transport ambiguity remains UNKNOWN.

## RV-02 acceptance matrix

- Four families: create/read, valid edit, stale edit, valid deactivate/activate,
  stale status change, missing/invalid version, missing row, permission denial,
  duplicate code and employee user link conflicts.
- Two independent connections/clients from the same observed token: exactly one
  commit; one deterministic conflict; no journal success for the loser.
- Lost ACK after commit, another edit before resolution, restart and exact pending
  clear; recovery returns original outcome and refreshes current editor state.
- Fault after mutation/before journal commit rolls back both; original version
  remains readable. Operation replay with changed expected version is rejected.
- Strict STJ/Newtonsoft parity and unchanged legacy fixture fingerprints.
- Windows Desktop session/GUI regression: no draft loss or silent overwrite.
- Real SQL migration/compatibility tests, final-HEAD CI and review; B remains
  NOT REQUESTED unless Owner asks. No production release or schema admission
  is approved by this draft.

RV-01 and RV-02A deliberately do not protect production Catalog writes yet. Do not mark
the Owner request complete until RV-02B is integrated and verified.
