# VPS-CACHE-02 — Catalog Lookup Memory Cache Implementation Plan

> **For agentic workers:** Follow repository `AGENTS.md` and the current Owner request first. Use `superpowers:subagent-driven-development` or `superpowers:executing-plans` when available to execute this plan task by task. This documentation request does not start runtime implementation.

**Goal:** Cache Catalog lookup phổ biến trên một native Host, giữ quyền truy cập và dữ liệu SQL đã commit; mở rộng theo số liệu thực tế.

**Architecture:** Dedicated bounded memory cache bọc riêng `LookupAsync` của từng Catalog query service. SQL generation theo family được cập nhật nguyên tử và kiểm tra theo G0/lookup/G1; list/detail, transaction, recovery và journal giữ đường hiện hữu.

**Tech Stack:** Server `net10.0`, repo-pinned SDK `10.0.404`, SQL Server, FluentMigrator, LINQ-to-DB, `Microsoft.Extensions.Caching.Memory`, xUnit v3; Desktop `net48`, HTTP contracts giữ nguyên.

**Spec:** [Catalog lookup cache design](../architecture/catalog-lookup-memory-cache.md); [OWN-VPS-08](../decisions/OWN-VPS-08.md).

Source khảo sát: `55c8d0b8996f71eedde0acf51b8aa8fae72d35e0`, 2026-12-01. Đây là sequence/acceptance plan; [roadmap index](README.md) sở hữu live status. Bắt đầu mỗi increment từ fresh HEAD, đọc lại schema/query/writer/tooling; không dùng evidence cũ để đóng increment mới.

## Global Constraints

- Một native Host; Product -> Warehouse -> Customer/Employee theo evidence. VPS-CACHE-01 permissions có ưu tiên trước; 02 không yêu cầu 01 cache-enabled và không dùng Security generation.
- Chỉ `LookupAsync` được decorate. Authentication/session, permission, validation và correlation/envelope diễn ra mỗi request; không thêm generic cache behavior trước các bước này.
- Active-only, SQL search/collation, `ORDER BY Code, Id`, raw search validation <=256/no NUL, required canonical limit 1..200 và `[]` giữ nguyên. Normalize search chỉ như SQL service hiện hữu.
- Freshness dựa committed SQL family marker; TTL không cho phép stale reads. Không serve warm entry khi probe lỗi, không dùng read replica/stale snapshot hoặc relabel old fill.
- Catalog list/detail/edit rowversion, reconciliation/recovery, operations/journal/transactions, session, tồn kho, giá vốn và tài chính giữ SQL. Không Desktop cache hoặc wire changes.
- Cache default disabled; families mặc định products; search disabled; TTL 120 giây (1..3600), budget 16 MiB (1..256), cap entry 64 KiB, 64 coordination stripes, cache-path total budget <=30 giây. Các giá trị này theo spec, không phải benchmark outcome.
- Schema append-only qua guarded migration và exact admission; giữ hai journals, data, restricted grants và trigger-compatible writers. Không startup migration/reset/downgrade; không preassign migration 019.
- Cache-on pilot chỉ coordinated native schema18 lineage + exact implemented suffix; cache-off giữ supported old modes và qualified upgraded target. Giữ legacy schema13 scripts/binaries' compatibility boundaries.
- Metrics/memory/concurrency/performance/runbook thuộc từng increment. VPS-CACHE-03 nhiều Host DEFERRED. OWN-VPS-06 giữ A final-HEAD checks và B NOT REQUESTED khi không có trial request.

## Review Focus

1. Trigger mới làm bare OUTPUT hoặc identity/affected-row/result sets sai, kể cả cache off: actual writer/bootstrap tests và schema-off benchmark trong 02A; lặp theo family ở 02B/02C.
2. Old fill/waiter xen commit, independent SQL writer, rollback, lost ACK hoặc commit cleanup throw: barrier tests trong 02A; lặp writer matrix theo family.
3. Warm cache che permission revoke/binder error, hoặc dùng nhầm list/detail/recovery/ambient transaction: HTTP/DI/boundary tests trong 02A và cross-family ở 02B/02C.
4. Search/collation/limit sai, cached array bị mutate, successful empty che matching create, unique-search traffic làm đầy RAM: parity/ownership/capacity tests trong 02A; searched-query matrix trong 02B.
5. Schema/grant/trigger drift, restore/history reuse, cross-family contention và 01/02 capability combinations: guarded SQL/maintenance/budget tests trong từng increment, đúng linear lineage thực có.

## File map và interfaces dùng chung

Files được ghi `Create` dưới đây là deliverable tương lai; chưa tồn tại do commit roadmap này. Các số migration được chọn khi triển khai trên HEAD mới.

| Khu vực | Files / trách nhiệm |
| --- | --- |
| Schema | Create next-number SQL scripts dưới `src/MyDmsVn.Server.DbMigrator/Scripts/`: suffix `CatalogLookupProductGeneration`, rồi `CatalogLookupWarehouseGeneration`; 02C chỉ thêm selected family. |
| Migration/tooling | Modify `src/MyDmsVn.Server.FluentMigrator/HistoricalSqlMigrations.cs`, `MyDmsVn.Server.FluentMigrator.csproj`, `Vps07bExecutionScope.cs`; `src/MyDmsVn.Server.FluentMigrator.Cli/Program.cs`, `Vps07bGuardedSession.cs`. |
| Admission/permissions | Modify `src/MyDmsVn.Server.Infrastructure/Operations/SqlWeb5SchemaCompatibilityChecker.cs`, `SqlSchemaDefinitionFingerprint.cs`, `SqlWebRuntimePrincipalValidator.cs` as needed; maintained provisioning/grant paths theo [DB runbook](../runbooks/prepare-trial-database.md). Preserve frozen definitions/checks. |
| Core cache | Create `src/MyDmsVn.Server.Infrastructure/Catalog/Caching/{CatalogLookupFamily,CatalogLookupCacheOptions,CatalogLookupCacheEligibility,CatalogLookupSnapshot,ICatalogLookupGenerationReader,SqlCatalogLookupGenerationReader,CatalogLookupMemoryCache,CatalogLookupQueryCache,CatalogLookupCacheRegistration}.cs`. |
| Decorators | Create `Catalog/Caching/CachedProductQueryService.cs` trong 02A, `CachedWarehouseQueryService.cs` trong 02B; Customer/Employee decorators chỉ cho selected family trong 02C. Existing raw query services giữ SQL semantics. |
| DI/config/build | Create opt-in extension trong `Catalog/Caching/CatalogLookupCacheRegistration.cs`; modify native `Composition/HostServiceCollectionExtensions.cs`, `Configuration/HostOptionsRegistration.cs` và relevant startup options/checks. Infrastructure csproj exclude `Catalog/Caching/**/*.cs` khỏi net48; thêm memory-cache package/reference qua `Directory.Packages.props` chỉ cho native graph nếu cần, update affected native locks, giữ legacy inputs/locks. |
| SQL-free tests | Create `tests/MyDmsVn.Server.AspNetCoreHost.Tests/CatalogLookupCacheTests.cs`, `VpsCatalogLookupCacheTests.cs`; extend `Vps10NativeCatalogTests.cs`, existing contract/DI tests khi cần. |
| SQL tests / harness | Create Host `CatalogLookupCacheGenerationSqlTests.cs`, `CatalogLookupCacheSqlTests.cs`; gate `CatalogLookupCache*SqlTests.cs` bằng `MasterWriteSql` trong Host test csproj. Reuse maintained restricted-principal/ephemeral patterns; update `tests/MyDmsVn.Vps04a.SqlBootstrap/Program.cs` và affected fixtures cho schema mới. |
| CI | `.github/workflows/vps-04a-linux.yml` SQL-free selectors; `vps-07b-real-sql.yml` guarded schema/races/runtime; `vps-04a-ci-sql.yml` affected bootstrap/HTTP regressions. Không suy diễn test mới tự chạy qua filter cũ. |
| Package/handoff | Affected binary manifest/launcher/schema targets, `windows-laptop-trial.yml`; [migration](../runbooks/vps-07b-sql-migration.md), [database](../runbooks/prepare-trial-database.md), [B trial](../runbooks/laptop-product-trial.md), [handoff](../runbooks/product-handoff.md) và [recovery](../runbooks/master-write-recovery.md) nếu contract của runbook bị tác động. |

Exact application interfaces giữ nguyên theo [CatalogQueryServices](../../src/MyDmsVn.Server.Application/Catalog/CatalogQueryServices.cs): `LookupAsync(CatalogLookupRequest, CancellationToken) : Task<IReadOnlyList<CatalogLookupDto>>`, cùng existing typed List/GetById signatures.

Interfaces mới trong Infrastructure:

- `CatalogLookupFamily`: fixed mapping tới lowercase tokens `products`, `warehouses`, `customers`, `employees`; không nhận SQL identifier tùy ý.
- `CatalogLookupCacheEligibility.IsEligible(CatalogLookupFamily family, string? normalizedSearch, int limit) : bool`: giao của immutable options và explicit compiled per-family/query-mode capability matrix đã qualified; một global flag không mở mode cho family chưa có evidence.
- `ICatalogLookupGenerationReader.ReadCurrentAsync(CatalogLookupFamily family, CancellationToken cancellationToken) : Task<long>`; fresh primary/autocommit, exactly one valid marker hoặc propagate failure.
- `CatalogLookupQueryCache.GetOrLoadAsync(CatalogLookupFamily family, CatalogLookupRequest request, Func<CancellationToken, Task<IReadOnlyList<CatalogLookupDto>>> load, CancellationToken cancellationToken) : Task<IReadOnlyList<CatalogLookupDto>>`; eligibility, total budget, G0/G1, stripes, read-only snapshot. Không giữ `load` ngoài call được await.
- `CatalogLookupMemoryCache`: singleton dedicated với key/sizing/TTL/64-stripe ownership theo spec; dispose theo Host lifetime. `CatalogLookupSnapshot` sở hữu read-only data.
- `AddCatalogLookupMemoryCache(this IServiceCollection services, CatalogLookupCacheOptions options) : IServiceCollection`: opt-in Infrastructure extension chỉ được native Host gọi sau raw registration. Register concrete inner SQL services để không resolve decorator đệ quy; raw legacy default không đổi. Options là public immutable type, không chứa credentials.

## VPS-CACHE-02A — Product lookup pilot hoàn chỉnh

**Deliverable:** Product empty-search lookup cache có thể bật/tắt trên exact supported schema, với SQL freshness, writer compatibility, race/performance evidence và handoff. Có thể tách PR theo tasks dưới đây; chưa gọi 02A COMPLETE trước khi hoàn tất toàn bộ.

### Task A1 — SQL Product generation và writer compatibility

**Files:** Schema, migration/tooling, admission/grants, bootstrap/affected fixtures và `CatalogLookupCacheGenerationSqlTests.cs` trong file map.

**Interfaces:** Produces `dbo.CatalogLookupGeneration` với row `products` và Products I/U/D trigger, exact schema capability/SELECT grant. Consumes actual previous migration target của fresh HEAD, không bắt buộc Security cache runtime.

- [ ] **1. Pin baseline/writers.** Ghi HEAD, schema/journals, supported flags và Product writer matrix; lưu benchmark baseline raw lookup limit 25/200 và create/update/set-active. Inventory bare OUTPUT, LINQ identity, direct DML và fixture sử dụng schema mới; pin workload/tolerance trước phép đo.
- [ ] **2. Add failing generation tests.** `ProductGenerationChangesAtomicallyWithDml`: assert INSERT/UPDATE/DELETE, multi-row/no-op UPDATE bump; zero-row mutation không bump; rollback giữ data+generation; missing/overflow marker fail transaction. `JournalOnlyConflictAndReplayDoNotChangeProductGeneration` giữ durable conflict/replay semantics.
- [ ] **3. Add failing compatibility tests.** `ProductTriggerPreservesActualWriters` chạy actual SQL bootstrap, restricted native create/update/set-active và observed LINQ SQL; assert identity, affected rows, single expected result shape, rowversion/audit và Master Write journal không đổi.
- [ ] **4. Implement schema/writer adaptations.** Append next migration; set-based NOCOUNT trigger, ownership path và constrained marker; adapt maintained bare-OUTPUT writers trên target mới, không sửa frozen scripts hoặc rewrite DAL. Nếu provider SQL không tương thích, sửa đúng affected writer và chứng minh contract.
- [ ] **5. Qualify upgrade and admission.** `CatalogGenerationFreshUpgradeReentryAndInjectedRollback` kiểm fresh, populated previous-schema upgrade, reentry và injected critical-batch failure với cả journals/full fingerprint. `CatalogGenerationAdmissionRejectsDriftAndUnsafeGrants` kiểm missing/wrong/disabled triggers, missing marker, altered definition, extra/unapproved suffix và actual restricted principal. Chứng minh runtime đọc marker/ghi Catalog qua trigger nhưng không sửa marker/DDL.
- [ ] **6. Verify off-mode costs.** `ConcurrentProductWritersKeepGenerationAtomic` kiểm direct DML + journal writes + probes, lock waits/deadlocks/rollback. Đo upgraded-schema cache-off, identity/count regressions và metadata/grant checks; cache flag chưa giải quyết trigger overhead.
- [ ] **7. Integrate and commit.** Thêm guarded target/fault-injection range/real-SQL selection, compile gate và affected preparation/package contracts; chạy non-empty SQL suite trên final task HEAD. Commit đề xuất: `feat: add SQL generation for product lookups`.

### Task A2 — Bounded Product cache và native integration

**Files:** Core cache, Product decorator, DI/config, SQL-free tests và existing raw Product query service nếu cần narrowly scoped hooks.

**Interfaces:** Consumes A1 generation/capability và raw `IProductQueryService`. Produces common interfaces ở trên; wrapper delegates List/GetById nguyên trạng. Only normalized null search + limit 1..200 eligible.

- [ ] **1. Add failing protocol tests.** `WarmLookupProbesGenerationAndSkipsRawQuery`; `ChangedGenerationInvalidatesEmptyAndNonEmptyResults`; `OldFillCannotPublishUnderNewGeneration`; `WaiterCrossingCommitBypassesOldKey`; `ChangedGenerationDuringFillUsesOneUncachedRead`. Assert exact call counts, captured-key equality, no retry loop.
- [ ] **2. Add failing ownership/budget tests.** `CachedRowsCannotBeMutatedByAnotherCaller`; `OversizeFullExpiredCacheReturnsSqlResult`; `Limit200WithLongValidNamesBypassesInsertionWithoutChangingRows`; `CancelledWaiterDoesNotPoisonOthers`; `CachePathSharesOneThirtySecondBudget`; `BudgetTimeoutIsNotClientCancellation`; `AmbientTransactionBypassesCache`; empty entries account key/metadata và stripe count luôn 64. `ProbeFailureNeverReturnsWarmRows` giữ lỗi, cancellation và không trả `[]` giả.
- [ ] **3. Implement protocol.** G0/read-only snapshot/G1, fixed stripes, re-probe sau wait và one uncached lookup khi generation đổi; không capture request scope trong singleton background task. Cache full/oversize giữ kết quả SQL hợp lệ; cache errors không làm mất underlying SQL errors.
- [ ] **4. Add native opt-in.** Bổ sung cả năm setting vào `HostOptionsRegistration.DeploymentKeys`; parse exact tokens/ranges/defaults theo spec. `enabled` yêu cầu coordinated flags/exact suffix; `SEARCH=enabled` và unsupported family từ chối ở 02A. Extension/caching directory/dependency chỉ native graph; build net48 với original lock để kiểm không kéo cache runtime vào legacy. Raw SQL registration giữ defaults; gate cache-on trước phục vụ.
- [ ] **5. Pin HTTP boundaries.** `WarmLookupStillRequiresCurrentSessionAndFamilyPermission`; `WarmLookupPreservesWireValidationPrecedence`; `EachLookupGetsFreshEnvelopeAndCorrelation`; `ListDetailAndRecoveryNeverUseLookupCache`. Prime cache rồi thử unauth/expired/revoked/denied/invalid request, assert zero Catalog probe/load khi pipeline từ chối. Cache-off giữ lookup routes trong cả Desktop API modes.
- [ ] **6. Add diagnostics and commit.** Low-cardinality family/outcome metrics, probe/raw-lookup counts và durations; không log search/PII/secrets. Wire non-empty SQL-free CI selection và retained contract oracles; commit đề xuất: `feat: cache native product lookups with SQL freshness`.

### Task A3 — Real-SQL races, benchmark và bàn giao Product

**Files:** `CatalogLookupCacheSqlTests.cs`, existing native Catalog/MasterWrite/HTTP regression owners, CI, affected package/runbooks.

**Interfaces:** Consumes A1/A2; produces exact target/package opt-in instructions và reproducible raw evidence. Không tạo operational monitoring/physical trial requirement mới.

- [ ] **1. Exercise real writer matrix.** `CommittedProductChangesAreVisibleToNewLookups` prime rồi create/rename/update/set-active hai chiều/delete/multi-row từ independent SQL connection. `EmptyLookupSeesMatchingCreate` giữ negative-cache correctness; verify actual native write/journal/replay/conflict.
- [ ] **2. Exercise deterministic races.** Barrier cases `CommitBeforeLookupStartUsesNewGeneration`, `LateOldFillCannotRestoreOldLookup`, `WaiterReprobesAfterCommit`, `RollbackLeavesWarmGenerationValid`, `LostAckAndCommitCleanupFailureUseCommittedSqlState`; không dùng sleep để đoán thứ tự. Probe grant mất/failure/cancel lúc warm phải giữ error contract.
- [ ] **3. Verify parity and recovery.** Dùng independent SQL oracle cho active rows/order/limits và existing search fixtures. `ListDetailRowVersionAndUnknownRecoveryStaySqlBacked` kiểm actual resolution + fresh re-read flow. `DatabaseHistoryChangeRequiresNewLookupScope` kiểm reused numeric generation với DB history khác, restart/drain và startup drift. Không coi marker probe là live trigger-drift detector.
- [ ] **4. Benchmark off/cold/warm.** Ba runs cùng fixture/HEAD, cả baseline-schema off và upgraded-schema off; Product null search limit25/200, mixed valid limits, concurrent writes và unique searched bypass. Warm N=200 dùng admitted key verified <=64 KiB sau prime, không expiry/churn, assert 200 Catalog probes/0 raw lookup calls. Oversized limit200 đo riêng với expected insertion bypass/SQL parity; report endpoint p50/p95/p99, SQL reads/CPU, auth/session separately, writer cost, RAM/GC và cache outcomes.
- [ ] **5. Resolve findings and hand off.** Sửa correctness/performance regressions; nếu không có net benefit, giữ default disabled và report kết quả. Hoàn thiện exact package/schema/flags, known writer compatibility, restart/restore, cache-off rollback và data preservation trong cùng increment. Không database downgrade.
- [ ] **6. Review final HEAD and commit.** Independent source review, applicable Linux/native + Windows/net48 checks, actual SQL artifacts/counts/fingerprint và run URLs; sau merge ghi main receipt theo scope thực chạy. Commit đề xuất: `test: verify product lookup cache races and performance`.

**02A acceptance:** Product cache có freshness/permission/wire/boundary parity; trigger-compatible writer/migration/principal/rollback/races đã chạy; cache budget và cancellation có bound; raw measurements và exact package instructions đầy đủ. Completion của source implementation không tự bật cache cho customer hoặc chứng minh SQL2017 B đã chạy.

## VPS-CACHE-02B — Warehouse lookup và bounded searched mode

**Deliverable:** Warehouse empty-search cache qua cùng protocol; searched mode là phần mở có điều kiện, mặc định disabled. 02B vẫn có kết quả hoàn chỉnh nếu benchmark quyết định không mở searched mode.

**Files:** Next Warehouse migration/marker/trigger, `CachedWarehouseQueryService.cs`, core eligibility/options khi mở search, generation/cache/native tests, affected writers/CI/package/runbooks trong file map.

**Interfaces:** Consumes accepted 02A cache interfaces; adds `warehouses` family và raw `IWarehouseQueryService.LookupAsync`. List/GetById tiếp tục raw. Search nếu mở: normalized length 1..64 UTF-16 units + limit1..200, 65..256 bypass SQL.

- [ ] **1. Pin Warehouse/search workload.** Đo cache-off Warehouse limit25, Product/Warehouse repeated/unique/mixed search trên fixture đại diện; pin workload/tolerance. Dùng disposable candidate harness/branch cho searched off/on trials, ghi SHA/config/data và provisional go/no-go trước khi ship; go phải được đo lại trên final implementation ở bước 5. Không lấy hit ratio Product empty search làm chứng cứ cho mọi search.
- [ ] **2. Add failing family tests.** `WarehouseChangesDoNotInvalidateProductGeneration`; `ProductChangesDoNotInvalidateWarehouseGeneration`; `FamilySearchLimitAndDatabaseScopesDoNotCollide`; reuse A1 writer/OUTPUT/identity/rowversion/grant/upgrade matrix cho Warehouses. `CrossFamilyTransactionsKeepMarkerUpdatesAtomic` kiểm commit/rollback/lock-order với hai marker.
- [ ] **3. Implement Warehouse capability.** Append exact migration + narrow grants, add decorator/allowed-family configuration; không auto-add warehouse vào default enabled families. Qualify actual combined 01/02 suffix nếu tồn tại ở HEAD, không yêu cầu 01 bật.
- [ ] **4. Implement searched eligibility only after go.** Ghi per-family/query-mode matrix trong `CatalogLookupCacheEligibility`; `GlobalSearchFlagCannotEnableUnqualifiedFamilyMode` chứng minh flag chỉ thu hẹp capability. `TrimOnlySearchKeysPreserveSqlCollationAndLiteralCharacters` dùng Unicode/case/accent và `%`, `_`, `[` với oracle SQL. `SearchOverCacheLimitUsesRawSqlWithoutApiChange`; `UniqueSearchTrafficKeepsMemoryAndCoordinationBounded`; null/whitespace/raw invalid-length validation giữ nguyên. Nếu không family nào search-go, giữ `SEARCH=enabled` unsupported/rejected và không thêm dead code.
- [ ] **5. Verify full Warehouse behavior.** Reuse A2/A3 HTTP/permission/session/races/recovery tests với quyền riêng Warehouse; active->inactive, empty->create, rollback/lost ACK/direct DML. Đo ba runs, N200 warm command proof và mixed-family churn; search mode có benchmark riêng nếu được thực hiện.
- [ ] **6. Review and hand off.** Sửa findings, cập nhật exact target/package/runbook/flag choices, chạy applicable final-HEAD CI/SQL và main receipt sau merge. Commit đề xuất: `feat: extend lookup cache to warehouses`; searched support tách commit khi có go.

**02B acceptance:** Hai family độc lập về invalidation, giữ contracts và write/recovery parity, có evidence/operating bounds riêng. Quyết định searched mode được ghi rõ cùng số liệu; không chuyển phần kiểm chứng này sang 02C.

## VPS-CACHE-02C — Customer/Employee theo hiệu quả đo được

**Deliverable:** Go/no-go record riêng cho `customers` và `employees`, và implementation đầy đủ cho family đạt điều kiện. Không yêu cầu phải cache cả hai để đạt một quota hạng mục.

**Files:** Existing raw Customer/Employee query services, selected decorators/migrations, shared tests/options/CI/package/runbooks; không ship schema/config/module cho no-go family. Disposable candidate harness phục vụ quyết định ở bước 1 không phải accepted product implementation.

**Interfaces:** Reuse accepted 02A/02B signatures. Selected family gets own marker/trigger; Employee nullable `UserId` và write validation, Customer fields, List/GetById/RowVersion giữ nguyên.

- [ ] **1. Screen and measure each candidate family.** Trước hết ghi cache-off lookup repetition/data size/write rate, query modes và fixed workload/tolerance. Candidate off/on dùng disposable prototype/harness trên isolated branch, pin SHA/config/data và ba trials; chưa đưa schema/module vào product package. Provisional go cần reproducible reduction ở tổng lookup SQL work hoặc endpoint latency, không material regression về endpoint/write latency/memory; thiếu dữ liệu/lợi ích là no-go. Bước 4 phải lặp trên final implementation, không gọi prototype là production acceptance.
- [ ] **2. Add failing selected-family tests.** Family-specific auth/validation/empty/search/limit/order, independence với Product/Warehouse/other selected family; đầy đủ trigger-compatible writer/identity/count/rowversion/grant/migration/races matrix. `EmptyOnlyCustomerOrEmployeeBypassesSearchWhenGlobalFlagEnabled` kiểm capability matrix với search-go Product/Warehouse. Employee linkage edits và Customer profile edits có thể conservative bump, không thay business validation.
- [ ] **3. Implement only selected families.** Từng family là changeset review được: next guarded migration, exact capability/grants, decorator, allowed token. Không thêm new family vào deployment defaults; search chỉ được dùng nếu mode và workload của family đã qualified.
- [ ] **4. Verify and publish scoped evidence.** Full parity/SQL/races/memory/benchmark/recovery cho mỗi selected family trên final HEAD; security regression khi sharing payload, không log tên/mã/search. Cập nhật package/runbooks trong cùng PR, ghi go/no-go và source/CI/main receipts tại live index.

**02C disposition:** Selected family chỉ COMPLETE sau applicable acceptance. No-go được ghi là DEFERRED với căn cứ số liệu/thiếu workload, không ghi IMPLEMENTED hoặc PASS; 02A/02B vẫn có thể hoàn thành độc lập.

## Lệnh kiểm chứng và evidence khi triển khai

Chạy từ `src/MyDmsVn.Server.AspNetCoreHost` để dùng repo-pinned SDK. Lệnh mẫu bên dưới cần đúng restore properties hiện hành; filter chỉ hợp lệ sau khi test file đã được thực hiện.

```bash
dotnet restore MyDmsVn.Server.AspNetCoreHost.csproj -p:Vps04Server=true -p:Vps06bMediator=true --locked-mode
dotnet build MyDmsVn.Server.AspNetCoreHost.csproj -p:Vps04Server=true -p:Vps06bMediator=true -c Release --no-restore
dotnet restore ../../tests/MyDmsVn.Server.AspNetCoreHost.Tests/MyDmsVn.Server.AspNetCoreHost.Tests.csproj -p:Vps04Server=true -p:Vps06bMediator=true --locked-mode
dotnet test ../../tests/MyDmsVn.Server.AspNetCoreHost.Tests/MyDmsVn.Server.AspNetCoreHost.Tests.csproj -p:Vps04Server=true -p:Vps06bMediator=true -c Release -f net10.0 --no-restore --filter 'FullyQualifiedName~CatalogLookupCacheTests|FullyQualifiedName~VpsCatalogLookupCacheTests|FullyQualifiedName~Vps10NativeCatalogTests'
```

Real SQL dùng existing disposable verified-TLS workflow `vps-07b-real-sql.yml`, `Vps04Server=true`, `Vps06bMediator=true`, `MasterWriteSql=true` khi fixture yêu cầu. Thêm selector `CatalogLookupCacheGenerationSqlTests|CatalogLookupCacheSqlTests`, kiểm non-empty discovery/TRX và thực thi upgrade/fixture trên đúng target mới. Giữ affected `MasterWriteCatalogRuntimeSqlTests`, `MasterWriteCatalogRowVersionSqlTests`, `MasterWriteCatalogConflictSchemaSqlTests`, `Vps10CatalogCrudSqlTests` và existing auth/session regressions. Native SQL-free `Compile Remove` gate phải loại cache SQL tests khi `MasterWriteSql != true`.

[CatalogLinqMigrationTests](../../tests/MyDmsVn.Server.Infrastructure.Catalog.Tests/CatalogLinqMigrationTests.cs), [ProductPilotParityTests](../../tests/MyDmsVn.Server.Infrastructure.Catalog.Tests/ProductPilotParityTests.cs), [CatalogBackendIntegrationTests](../../tests/MyDmsVn.Server.Infrastructure.Catalog.Tests/CatalogBackendIntegrationTests.cs), Desktop lookup/options/session tests và [UnitOfWorkExceptionalCleanupTests](../../tests/MyDmsVn.Server.Infrastructure.Foundation.Tests/UnitOfWorkExceptionalCleanupTests.cs) là existing oracle/coverage owners; compile/discovery không thay thế actual SQL execution. Windows/net48 checks giữ đúng environment và scope, không claim attended B hoặc SQL2017 từ SQL2022 CI.

PR/artifacts ghi base/head/schema/engine/command, actual pass/fail/skips/counts, raw measurements/fingerprint, review fixes và final-HEAD CI URLs; main receipt riêng khi merge. Không hardcode test totals chưa chạy, không tạo evidence-only PR lặp hoặc suy ra production enablement.

## Phạm vi commit roadmap

Commit tài liệu gồm OWN-VPS-08, design, implementation plan, decision register và live roadmap index. Không sửa runtime, SQL scripts, package/lock/workflow hoặc deployment flags. Verification hiện tại: review tài liệu, source/link checks, UTF-8/CRLF, `git diff --check` và foundation guard; không gọi đó là runtime/SQL/cache performance PASS.
