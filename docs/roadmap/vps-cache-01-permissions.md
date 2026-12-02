# VPS-CACHE-01 — Permissions Check Memory Cache Implementation Plan

> **For agentic workers:** Follow repository `AGENTS.md` and the current Owner request first. Use `superpowers:subagent-driven-development` or `superpowers:executing-plans` when those skills are available to execute this plan task by task. The present documentation request does not start runtime implementation.

**Goal:** Cache permission snapshots trên một native Host, giảm chi phí đọc quyền lặp lại và giữ nguyên hiệu lực grant/revoke của permission checks.

**Architecture:** Dedicated bounded `IMemoryCache` bọc `IPermissionStore` trong native Host, dùng SQL generation có thẩm quyền trước mỗi hit. Giữ nguyên `PermissionAuthorizationService` và các consumer dùng chung; session admission và transaction-bound authorization vẫn SQL trực tiếp.

**Tech Stack:** Server `net10.0`, SDK repo-pinned `10.0.404`, SQL Server, FluentMigrator, `Microsoft.Extensions.Caching.Memory`, xUnit v3; Desktop `net48` giữ HTTP contract hiện tại.

**Spec:** [Thiết kế permissions memory cache](../architecture/permissions-memory-cache.md); [Owner scope OWN-VPS-07](../decisions/OWN-VPS-07.md).

Source khảo sát: `3482ec458be91a66e97e96fcc190fa5ae3e5dea3` ngày 2026-12-01. Đây là sequence/acceptance plan; [roadmap index](README.md) là nơi duy nhất ghi live status. Rebase trên HEAD mới và đọc lại source liên quan trước mỗi increment.

## Global Constraints

- Một Host; không Redis, L2, backplane, multi-Host implementation/acceptance hoặc Catalog cache.
- Bao phủ shared checks: explicit permissions/check, `AuthorizationBehavior`, auth capabilities; không thu hẹp test chỉ vào controller check.
- Mọi cache hit cần generation committed từ SQL primary. Không có stale-grant grace, generation TTL hoặc stale-on-error fallback.
- Giữ policy actor/account/registry -> bound superuser -> direct Allow/Deny -> active-role grant và default deny. Giữ error/audit/correlation và current-user isolation.
- Không cache SQL session validation, refresh/revoke, password/token, transaction permission stores, operation journal/status/resolution hoặc business data.
- Thêm schema chỉ qua guarded FluentMigrator và exact fingerprints; bảo toàn dữ liệu/journals, không startup migration hoặc schema downgrade.
- `MYDMSVN_PERMISSION_CACHE=disabled` mặc định; TTL 300 giây (1..3600), ngân sách 16 MiB hạch toán (1..256), entry tối đa 16 KiB. TTL chỉ kiểm soát residency.
- Restore/replacement/history rewind hoặc maintenance đi vòng trigger phải drain/stop Host và bỏ cache trước khi phục vụ lại với target đã được kiểm tra.
- Tuân thủ OWN-VPS-06: A kiểm chứng trên final HEAD, B NOT REQUESTED khi chưa được yêu cầu; không yêu cầu lab vật lý như điều kiện thường trực của A.

## Review Focus

1. Role đổi làm quyền của nhiều user thay đổi, kể cả user không có `AssignmentRevision` mới: test mọi affected warm entry trong 01A/01C.
2. Old fill, rollback, lost ACK và CommitUnknown: barrier test chứng minh snapshot cũ không được gắn vào generation mới trong 01B/01C.
3. Shared DI ảnh hưởng admission/capabilities; session, transaction locks và audit không được bị bỏ qua: parity test cả ba consumer trong 01B/01C.
4. Marker/read-grant mất hoặc probe SQL lỗi khi entry đã warm: không authorize từ cache và không đổi hạ tầng lỗi thành deny giả trong 01A/01B. Trigger drift bị từ chối tại startup; bảo trì thay trigger phải drain/stop, không claim singleton probe phát hiện live trigger drift.
5. Trigger tạo global write contention, kể cả cache tắt; restore có generation trùng ở lịch sử khác: SQL concurrency/maintenance tests trong 01A/01C.

## File map

Các file mới dưới đây là deliverable dự kiến, chưa tồn tại do roadmap này. Tên migration `019_...` chỉ áp dụng nếu số 019 còn trống khi bắt đầu 01A.

| Khu vực | Files / trách nhiệm |
| --- | --- |
| SQL generation | Create `src/MyDmsVn.Server.DbMigrator/Scripts/019_SecurityAuthorizationGeneration.sql`; table + six set-based DML triggers. |
| Migration wiring | Modify `src/MyDmsVn.Server.FluentMigrator/HistoricalSqlMigrations.cs`, `MyDmsVn.Server.FluentMigrator.csproj`; `src/MyDmsVn.Server.FluentMigrator.Cli/Program.cs`, `Vps07bGuardedSession.cs`; giữ journals/guarded target. |
| Schema/principal | Modify `src/MyDmsVn.Server.Infrastructure/Operations/SqlWeb5SchemaCompatibilityChecker.cs`, `SqlWebRuntimePrincipalValidator.cs` và maintained grant scripts được [runbook DB](../runbooks/prepare-trial-database.md) trỏ tới; chỉ quyền đọc marker. |
| Cache implementation | Create `src/MyDmsVn.Server.AspNetCoreHost/Infrastructure/Security/Caching/{SqlPermissionGenerationReader,CachedPermissionStore,PermissionSnapshotMemoryCache,PermissionCacheOptions}.cs` (internal native Host module; `IPermissionGenerationReader` cùng file reader); raw SQL snapshot giữ trong Infrastructure `Identity/SqlIdentityStore.cs`. |
| DI/config | Native `Composition/HostServiceCollectionExtensions.cs` (raw Infrastructure registrations unchanged), `Configuration/HostOptionsRegistration.cs` và related immutable deployment options. |
| SQL-free tests | Extend `tests/MyDmsVn.Server.Application.Tests/PermissionAuthorizationTests.cs`; create native Host `PermissionCacheTests.cs`, `VpsPermissionCacheTests.cs`. |
| SQL tests | Create native Host `PermissionCacheGenerationSqlTests.cs`, `PermissionCacheSqlTests.cs`; modify `tests/MyDmsVn.Server.AspNetCoreHost.Tests/MyDmsVn.Server.AspNetCoreHost.Tests.csproj` để loại `PermissionCache*SqlTests.cs` khi `MasterWriteSql != true`; reuse restricted-login/ephemeral fixture patterns của Master Write tests. |
| CI | Update `.github/workflows/vps-07b-real-sql.yml` cho migration/SQL proof và `.github/workflows/vps-04a-linux.yml` cho SQL-free discovery; giữ các coverage hiện hành. |
| Binaries/runbooks | Update affected package manifest/launcher and `windows-laptop-trial.yml` khi schema capability đưa vào package; cập nhật DB/handoff runbooks trong chính increment có thay đổi. |

Không tạo project mới cho cache. Native-only registration giữ legacy net48 behavior/oracles. Nếu package reference mới cần thiết, dùng central version/lock convention và target graph của repo; không nâng dependency không liên quan.

## VPS-CACHE-01A — SQL authorization generation và coverage writer

**Deliverable:** Capability schema có phiên bản Security được duy trì nguyên tử, cùng real-SQL proof; cache vẫn chưa được bật.

**Interfaces:**

- Produces: `dbo.SecurityAuthorizationGeneration(Id = 1, Generation bigint NOT NULL)`; một phép đọc committed có kết quả duy nhất, không âm, không lặp trong lịch sử DB đang phục vụ.
- Produces: six DML triggers bao phủ `Users`, `Roles`, `UserRoles`, `UserPermissions`, `RolePermissions`, `SystemSecuritySettings`; mọi thay đổi quyền đã commit đều đổi generation.
- Produces: exact schema capability và read-only runtime grant được validator chấp nhận; số migration/fingerprint lấy từ HEAD và SQL proof thực tế.

**Files:** SQL/migration/schema/principal entries trong file map; `PermissionCacheGenerationSqlTests.cs`; `vps-07b-real-sql.yml`; affected migration/preparation runbooks.

- [ ] **1. Pin baseline.** Ghi source HEAD, exact schema hiện hữu, runtime grants, normal admin/import/CLI/direct-DML writer matrix. Đo permission SELECT hiện tại và Security writes trên cùng disposable fixture dùng cho so sánh sau; không đoán số liệu.
- [ ] **2. Characterize existing policy.** Chạy `PermissionAuthorizationTests` và các real-SQL identity/security/session tests liên quan. Ghi nhận precedence, errors và revocation behavior để oracle không được lấy từ cache implementation mới.
- [ ] **3. Add failing SQL tests.** `GenerationChangesOnlyWithCommittedAuthorizationDml`: từng bảng, INSERT/UPDATE/DELETE và nhiều rows; assert mutation + generation cùng commit/rollback. `SupportedWritersAdvanceGeneration`: admin, user/role imports, bootstrap/maintenance và kết nối SQL độc lập. `TriggersPreserveCallerRowsAndResultSets`: chạy actual CLI superuser rename và `SqlIdentityStore.TryReplacePasswordAsync`, giữ affected-row count chính xác và không có result set mới.
- [ ] **4. Implement guarded schema increment.** Tạo singleton/constraints và six triggers xử lý theo tập, `SET NOCOUNT ON`, không trả result set; overflow/missing marker phải fail transaction. Đăng ký migration đúng thứ tự, không sửa scripts cũ hoặc bật Host cache. Hoàn tất quyền đọc hẹp và checks theo supported schema mode.
- [ ] **5. Verify migration and privileges.** `GenerationSchemaFreshUpgradeReentryAndFaultRollback` kiểm fresh, exact previous upgrade, re-entry, injected rollback, preservation/journals và full fingerprint. `RuntimeCannotWriteGenerationOrDisableTriggers` kiểm restricted runtime; `GenerationCapabilityRejectsDrift` kiểm table/trigger definition, disabled/missing trigger và thiếu read grant.
- [ ] **6. Verify contention before accepting schema.** `ConcurrentSecurityWritersKeepGenerationAndMutationsAtomic` chạy admin/import/direct-DML xen kẽ với permission reads, phát hiện lock-order/deadlock regression. Ghi latency/locks khi cache tắt trên schema mới; sửa lỗi thực tế trước merge.
- [ ] **7. Integrate exact capability with guarded tooling.** Giữ schema cũ ở mode hợp lệ; nếu thay packaged target, cập nhật manifest/launcher/CLI và runbook cùng PR, không claim package cũ tự đọc schema mới. Không auto-migrate hoặc downgrade khi tắt cache.
- [ ] **8. Review and verify final HEAD.** Gate `PermissionCache*SqlTests.cs` bằng property `MasterWriteSql` trong Host test project: normal SQL-free discovery không chứa các SQL-only tests, disposable SQL job có non-empty selection. Lưu raw SQL outcome/fingerprint, restricted principal, failed/skipped counts và run URLs. Commit/PR review theo quy trình hiện hữu; merge chỉ sau applicable final-HEAD checks.

**Acceptance:** Không có business authorization mutation đã commit với generation không đổi trong writer matrix; rollback đồng thời cả hai; fresh/upgrade/permission/schema/concurrency tests thực chạy và không có product regression chưa xử lý. SQL engine được chạy ghi đúng là engine đó; không suy ra Windows/SQL2017 B PASS.

## VPS-CACHE-01B — Bounded permission cache trong native Host

**Deliverable:** Một đường permission cache hoàn chỉnh, có thể bật/tắt, áp dụng cho shared authorization service với version-validated hits.

**Interfaces:**

- Consumes: generation/capability đã chứng minh ở 01A và raw `SqlIdentityStore`.
- Produces: internal `IPermissionGenerationReader.ReadCurrentAsync(CancellationToken) : Task<long>`; mỗi call đọc current-primary committed state độc lập, reject row missing/invalid và propagate failure/cancellation.
- Produces: `CachedPermissionStore : IPermissionStore`, giữ nguyên `GetSnapshotAsync(int, string, CancellationToken) : Task<PermissionSnapshot>`.
- Produces: `PermissionSnapshotMemoryCache` singleton dedicated, bounded accounting và absolute expiration; key gồm Host DB scope/generation/user ID/ordinal permission key. Options và ba environment settings đúng spec.
- Preserves: `PermissionAuthorizationService` policy, `IUserStore`/`IUserAccountValidator` raw registration, transaction-specific stores, session admission, audit/correlation.

**Files:** Cache/DI/config/test entries trong file map; Application policy tests; `vps-04a-linux.yml`; exact admission/config tests và affected package documentation.

- [ ] **1. Add failing protocol tests.** `WarmHitReadsCurrentGenerationAndSkipsRawSnapshot`; `ChangedGenerationInvalidatesAllowAndDeny`; `OldFillNeverPublishesUnderNewGeneration`; `WaiterCrossingCommitReprobesAndBypassesOldGeneration`; `GenerationChangesDuringFillUsesOneUncachedRead`; `ProbeFailureNeverReturnsWarmSnapshot`.
- [ ] **2. Implement cache/probe/decorator.** Áp dụng G0/snapshot/G1 trong spec, re-probe sau chờ miss coordination, equality trước publish, mismatch trả một fresh uncached snapshot. Không giữ khóa marker xuyên snapshot query, không retry loop hoặc stale fallback.
- [ ] **3. Verify capacity and lifetime.** `OversizeOrFullCacheReturnsFreshSqlSnapshot`; `CancelledWaiterDoesNotPoisonOtherChecks`; `ExpiredEntriesAndMissCoordinationAreBounded`; kiểm negative/allow entries cùng policy, không cache exception, không giữ disposed scope trong detached task.
- [ ] **4. Wire native-only opt-in.** Thêm settings vào `DeploymentKeys`; validate ranges/value. `disabled` resolve raw store; `enabled` yêu cầu đúng schema/grants. Chỉ bọc `IPermissionStore`; giữ IUserStore/IUserAccountValidator raw và các SQL transaction implementations độc lập. Preserve original Mediator ordering.
- [ ] **5. Run policy and consumer parity.** `SharedConsumersKeepPolicyOnWarmHits` chạy explicit check, application admission và capabilities. Phủ account inactive, actor mismatch, unknown/retired/ordinal key, bound superuser, direct deny/allow, active role union/default deny. So sánh với raw store và policy oracle hiện hữu.
- [ ] **6. Verify boundary parity.** `WarmCacheDoesNotBypassSessionRevocation`; `TransactionalAuthorizationNeverResolvesCachedStore`; `AuditAndCorrelationRemainPerRequest`; bảo toàn response/errors và feature-enabled/disabled contracts.
- [ ] **7. Add low-cardinality diagnostics.** Đếm hit/miss/bypass/oversize/probe/raw-snapshot/error và durations bằng hooks/metrics phù hợp hiện có. Không log payload quyền, username, key material hoặc token; không label theo từng user/permission.
- [ ] **8. Review and verify final HEAD.** Chạy SQL-free và targeted real-SQL smoke của cache + existing regressions; locked restore/build, Linux native tests, required Windows/net48 checks và runtime dependency guards theo workflow. Cache default vẫn disabled; không suy ra performance PASS từ unit tests.

**Acceptance:** Mọi warm result có authoritative generation check; policy và ba consumer đúng như baseline; memory/lifetime/failure boundaries đúng; shared DI không thay thế transaction/session authorization. Đường cache off trên supported old schema giữ baseline, cache on ở incompatible schema bị từ chối trước phục vụ.

## VPS-CACHE-01C — SQL races, đo hiệu quả và bàn giao

**Deliverable:** Full consumer/writer acceptance matrix, benchmark có raw evidence, cấu hình/package/runbook hoàn chỉnh cho cache một Host. Tests và fixes/tuning thực tế thuộc PR này, không chỉ chép lại evidence cũ.

**Interfaces:** Consumes 01A/01B; produces verified cache mode trên exact schema/package, metrics/benchmark record và hướng dẫn enable/disable/maintenance. Không mở multi-Host hoặc Catalog scope.

**Files:** `PermissionCacheSqlTests.cs`; existing security/session/Master Write regression owners; CI selectors/artifact checks; affected package/DB/handoff runbooks; roadmap index.

- [ ] **1. Add independent SQL oracle matrix.** Warm allow/deny rồi thay direct grant/deny, role grant/active, membership, imports, account active và superuser binding qua cả Host và independent SQL/CLI. Bắt đầu các check xác nhận sau khi mutation COMMIT, so sánh với raw SQL identity/policy và kiểm không trả stale grant hoặc stale deny. Các check đã quan sát trước concurrent commit tuân theo point-in-time contract trong spec.
- [ ] **2. Add deterministic interleavings.** `OldPermissionFillAcrossCommittedRevoke` pause fill bằng barrier; `RollbackKeepsPermissionAndGeneration`; `LostAckAndCommitUnknownUseCommittedGeneration`; `GenerationProbeFailureWithWarmAllowFailsNormally`. Bound waits; không dùng arbitrary sleep làm oracle.
- [ ] **3. Verify shared consumers and transaction recheck.** Cùng warmed actor/key chạy explicit check, real protected command và capabilities. Thu hồi quyền giữa admission và SQL business transaction; existing in-transaction authorization phải chặn đúng như contract. Giữ journal, UNKNOWN, audit và session behavior.
- [ ] **4. Verify restart/maintenance.** `DatabaseHistoryChangeRequiresNewCacheScope` mô phỏng hai lịch sử cùng numeric generation nhưng khác quyền; Host restart/drain phải loại bỏ mọi entry cũ. Kiểm startup drift/missing marker và documented trigger-bypassing maintenance refusal/preconditions; không thêm API flush công khai.
- [ ] **5. Measure comparable workloads.** Chạy cùng fixture/HEAD cho off, cold, warm; N=200 checks lặp lại sau warm một user/key, không mutation/eviction, phải thấy 200 freshness probes và 0 raw snapshot query trong vùng đo. Thêm nhiều permission, users, role fan-out và simultaneous Security writes; thực hiện ba lượt đo, lưu từng lượt, không chỉ trung bình thuận lợi.
- [ ] **6. Report costs and tune within scope.** Báo HTTP p50/p95/p99, session/probe/snapshot call counts, SQL logical reads/CPU và lock duration, writer contention/deadlock, RAM/GC, hit/miss/bypass. So sánh schema mới cache-off để tách trigger cost khỏi L1 benefit. Không hứa giảm số HTTP/session SQL trips; sửa correctness regressions và các performance regressions chưa được Owner chấp thuận trước merge. Ngoại lệ hẹp duy nhất cho F66-PERF được ghi tại [OWN-VPS-09](../decisions/OWN-VPS-09.md); không thay thế bất kỳ gate kỹ thuật nào.
- [ ] **7. Complete operational instructions.** Ghi exact package/schema/flag settings; default disabled và cách opt-in; tắt cache quay về live permission SQL nhưng trigger/schema còn nguyên. Restore/replacement/history rewind hoặc bypass-trigger maintenance cần drain/stop, verify schema và restart sạch. B chạy theo yêu cầu Owner; không tự tạo customer deployment task.
- [ ] **8. Final verification and closeout.** Review diff/fixes, applicable Full CI trên final HEAD, raw SQL evidence/benchmarks, package identity và main verification sau merge. Cập nhật live status một lần bằng links tới PR/artifacts; không tạo chuỗi evidence-only PR. Chỉ nêu benefit được số đo hỗ trợ; nếu chưa có benefit thì giữ opt-in default off và ghi kết quả thật.

**Acceptance:** Toàn bộ correctness/race/error/privilege matrix có thực thi; no unresolved correctness or other product regression; only the measured F66-PERF performance trade-off is OWNER ACCEPTED under OWN-VPS-09; benchmark phân biệt session/probe/snapshot và trigger overhead; affected package/runbook có thể kiểm tra được. B, real customer deployment và multi-Host không phải kết quả được claim từ A.

### Workload-based Performance Qualification (Owner direction 2026-12-02)

The Owner confirmed the expected DMS workload is strongly read-dominant: Security writes are far less frequent than permission checks. This is a workload premise, not measured production telemetry, a performance waiver, a cache-enable decision or a change to OWN-VPS-07. Continue on PR #66 from the independently reviewed `f7d6f6a` reader-reuse candidate. Preserve F66-PERF and every existing correctness, mixed-writer, raw XE, recovery, package and final-HEAD gate.

- Add a separate real-SQL 1/1 qualification test (no changes to the existing 9/9, 2/2, 11/11 selectors). Pooled store-only closed-loop workload, one shared Host memory scope per case, 8 synthetic actors × 2 keys (one role-granted key, one default-denied key), same SQL database/role/keyset across cases. Restricted runtime reads; independent real role-active autocommit writer; generation triggers remain enabled.
- Measure 2,000 permission checks per case, 1 and 8 concurrent reader workers, rates 0, 1, 10, 50 writes per 1,000 measured checks (0%, 0.1%, 1%, 5%; respectively 0, 2, 20, 100 writes). Each write window releases readers together; a real writer starts after the first measured invocation begins. Record actual overlaps rather than assuming overlap. Each window ends with one measured post-commit sentinel on an affected key; no unmeasured refills between windows.
- Prime the same number of pooled connections and 32 store checks outside every timed region. Fresh cache per case; the even number of writes returns the same fixture to the initial active role. Keep two untraced timing repetitions, off/on then on/off with reversed matrix order (32 cases, 64,000 checks). Run a separate instrumented cache-on pass (8 cases, 16,000 checks) using test-only low-cardinality outcome listener and actual session call ledger. Do not mix diagnostic timings into main comparisons.
- Retain individual monotonic ticks, key/reader/window identities, writer receipts, snapshot results and call outcomes. Verify every definitively pre/post-commit read, account/actor/deny invariants, exact generation delta, actual concurrency, counts and no retries. Concurrent overlaps may return either committed point in time; deterministic races remain independently gated.
- Report nearest-rank p50/p95/p99, mean, throughput including writer/windows, writer latency, observed concurrency/overlap, probe/raw counts and warm hit, cold refill, coalesced waiter and generation-mismatch distributions (zero observations explicitly reported). Compare each repetition separately across rates and reader levels. Identify the measured region where read benefit outweighs mutation costs; do not interpolate an unmeasured production break-even or impose an invented SLO.
- Export and validate in an always-run step, including partial cells on failure. Retain raw receipts, test TRX and summary in the existing schema19 artifact. Strictly require all 40 cases, exact test identity, zero failed/skipped tests, source provenance and valid raw evidence. Missing/corrupt evidence or incorrect permission results fail the gate; timing comparisons inform an explicit disposition, not an auto-pass performance threshold.

No production runtime, freshness protocol, SQL isolation, migration, package defaults or cache settings are changed by this qualification. Synthetic store timing is not HTTP/session end-to-end timing or a customer capacity estimate; the existing HTTP and high-contention benchmarks remain. The 0.1% and other rates are scenario assumptions to measure, not traffic observations. Keep PR HOLD until exact-head Full CI, raw evidence, explicit performance disposition and package identity are confirmed. B remains NOT REQUESTED.

### Owner performance disposition — 2026-12-02

[OWN-VPS-09](../decisions/OWN-VPS-09.md) records explicit acceptance of the measured F66-PERF trade-off at `a6ffa302231b798a71627926c47d5696fcba87d9` ([independent review](https://github.com/chung6a8m/MyDmsVn-Vps/pull/66#issuecomment-7336908893)). Intended workload is read-dominant; 0% and 0.1% writes/checks are measured reference scenarios, not an automatic threshold or production telemetry. At 1%, mean/throughput improve but reader tails worsen; at 5% and high contention, adverse reader performance remains documented. Additional 01C runtime tuning is not a merge prerequisite for this scoped finding alone. Cache remains disabled by default. Final-HEAD CI, unchanged correctness/SQL/race/recovery/XE/benchmark gates, raw artifacts, package identity and main verification remain required; new failures or unrelated regressions are not accepted.

## Verification commands và test ownership

Các lệnh dưới đây là entry points cho lúc triển khai, không phải bằng chứng tests đã chạy trong commit roadmap. Chạy từ `src/MyDmsVn.Server.AspNetCoreHost` để dùng SDK scoped; restore trước test, giữ lock conventions của repo.

```bash
dotnet restore ../../tests/MyDmsVn.Server.Application.Tests/MyDmsVn.Server.Application.Tests.csproj -p:Vps04Server=true --locked-mode
dotnet test ../../tests/MyDmsVn.Server.Application.Tests/MyDmsVn.Server.Application.Tests.csproj -p:Vps04Server=true -c Release -f net10.0 --no-restore --filter 'FullyQualifiedName~PermissionAuthorizationTests'
dotnet restore ../../tests/MyDmsVn.Server.AspNetCoreHost.Tests/MyDmsVn.Server.AspNetCoreHost.Tests.csproj -p:Vps04Server=true --locked-mode
dotnet test ../../tests/MyDmsVn.Server.AspNetCoreHost.Tests/MyDmsVn.Server.AspNetCoreHost.Tests.csproj -p:Vps04Server=true -c Release -f net10.0 --no-restore --filter 'FullyQualifiedName~PermissionCacheTests|FullyQualifiedName~VpsPermissionCacheTests'
```

SQL selections dùng existing disposable TLS provisioning của `vps-07b-real-sql.yml` với `Vps04Server=true`, `Vps06bMediator=true`, `MasterWriteSql=true` khi required bởi fixture. Sau restore đúng properties, thêm filter `PermissionCacheGenerationSqlTests|PermissionCacheSqlTests` và kiểm non-empty discovery/TRX/actual counts. Không đổi connection tới production hoặc mặc định suy đoán LocalDB. Các filter riêng không thay các required workflow hiện hành.

Regression owners cần giữ: `PermissionAuthorizationTests`, `Vps10SecurityTests`, `Vps10SecuritySqlTests`, `IdentityStoreIntegrationTests`, `WebAuthSessionSqlTests`, `SuperuserBootstrapTests`, `MasterWriteSecuritySqlTests`, `WebOperationResolutionTests`, native Auth/capabilities và legacy wire/oracle suites. Engine/environment và mọi failed/skipped/not-run được ghi đúng theo [test policy](../testing/test-policy.md).

## Hoàn tất của yêu cầu tài liệu hiện tại

Phạm vi commit roadmap: decision record, architecture, sequence và links tại hai index. Không sửa production source, SQL scripts, package locks, workflow hoặc cấu hình vận hành. Kiểm chứng tương ứng là review tài liệu, source-path/link validation, UTF-8/CRLF, `git diff --check` và repository foundation guard; không gọi đó là runtime/SQL/cache performance PASS.
