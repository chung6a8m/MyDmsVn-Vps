# VPS-CACHE-01 — Thiết kế memory cache cho kiểm tra quyền

Ngày thiết kế: **2026-12-01**. Source khảo sát: `3482ec458be91a66e97e96fcc190fa5ae3e5dea3`.
Phạm vi Owner: [OWN-VPS-07](../decisions/OWN-VPS-07.md). Thực thi: [roadmap](../roadmap/vps-cache-01-permissions.md); trạng thái chỉ ghi tại [roadmap index](../roadmap/README.md).

## 1. Mục tiêu và phạm vi

Giảm chi phí lặp lại của permission checks bằng một cache có giới hạn trong bộ nhớ native Host. Giữ cùng policy quyết định quyền, error mapping và contract quan sát dữ liệu tại một thời điểm (point-in-time) như đường đọc SQL hiện hành; hit có thời điểm quan sát tại probe của chính nó. Một lần check bắt đầu sau khi thay đổi quyền đã COMMIT phải quan sát thay đổi đó; không chấp nhận TTL làm khoảng gia hạn quyền cũ.

Thiết kế chọn cache các đầu vào bất biến `PermissionSnapshot`, rồi chạy lại policy hiện có. Tích hợp dưới `IPermissionAuthorizationService` dùng chung trong native Host, bao phủ rõ ràng:

- `GET /api/v1/security/permissions/check` qua `CheckPermissionQueryHandler`.
- `AuthorizationBehavior` cho các application request có permission.
- Các check của `/api/v1/auth/capabilities`.

Thay đăng ký `IPermissionStore` trong native composition có ảnh hưởng tới cả ba consumer trên. Không mô tả đây là thay đổi chỉ ở endpoint UI. Các kiểm chứng phải chạy đủ ba consumer khi cache bật và tắt.

Không cache session/account-login admission, refresh token, password, audit outcome, journal/status/resolution/resend, authorization có SQL locks trong business transaction, Catalog lookup/detail/list, tồn kho hoặc giá vốn. Không thay wire DTO, không thêm cache phía Desktop. Không có Redis, L2 hoặc backplane; không thiết kế/kiểm chứng nhiều Host trong VPS-CACHE-01.

## 2. Cơ sở trong source hiện tại

| Source | Hành vi cần bảo toàn |
| --- | --- |
| [AuthorizationAbstractions](../../src/MyDmsVn.Server.Application/Security/AuthorizationAbstractions.cs) | `IPermissionStore.GetSnapshotAsync(int userId, string permissionKey, CancellationToken)` trả snapshot với các property chỉ đọc. |
| [PermissionAuthorizationService](../../src/MyDmsVn.Server.Application/Security/PermissionAuthorizationService.cs) | Kiểm tra actor, account, registry/lifecycle trước store; sau đó account active, bound superuser, direct decision, role grant. |
| [SqlIdentityStore](../../src/MyDmsVn.Server.Infrastructure/Identity/SqlIdentityStore.cs) | Một transaction SERIALIZABLE đọc user/binding/direct override/active role grant theo từng permission. |
| [AuthorizationBehavior](../../src/MyDmsVn.Server.Application/Security/AuthorizationBehavior.cs) | Audit và bind authorized actor diễn ra theo request; cache không bỏ qua pipeline. |
| [SecurityController](../../src/MyDmsVn.Server.AspNetCoreHost/Features/Security/SecurityController.cs), [AuthController](../../src/MyDmsVn.Server.AspNetCoreHost/Features/Auth/AuthController.cs) | Explicit permission check và capabilities cùng dùng authorization service. |
| [SqlSecurityAdministrationStore](../../src/MyDmsVn.Server.Infrastructure/Security/SqlSecurityAdministrationStore.cs) | Admin mutation/import và journal commit trong outer UoW; có writer ngoài endpoint check. |
| [SuperuserMaintenanceEngine](../../src/MyDmsVn.Server.DbMigrator/SecurityProvisioning/SuperuserMaintenanceEngine.cs), [SuperuserBootstrap](../../src/MyDmsVn.Server.DbMigrator/SecurityProvisioning/SuperuserBootstrap.cs) | Công cụ độc lập có thể đổi user/binding mà không đi qua callback Host. |
| [SqlWebOperationJournal](../../src/MyDmsVn.Server.Infrastructure/Operations/SqlWebOperationJournal.cs), [SqlMasterWriteJournal](../../src/MyDmsVn.Server.Infrastructure/Operations/SqlMasterWriteJournal.cs) | Có kiểm tra session/quyền gắn với SQL transaction và lock; giữ đọc SQL trực tiếp. |

`Users.AssignmentRevision` riêng lẻ không đại diện đủ cho role grants, role activation và binding. `MAX` revision của roles cũng không nhận biết mọi thay đổi role hoặc membership. DML ngoài procedure có thể không tăng các revision này. Vì vậy thiết kế không dùng chúng, audit ID, `@@DBTS`, hoặc TTL làm chứng cứ duy nhất cho cache freshness.

## 3. Các phương án đã cân nhắc

| Phương án | Đánh đổi | Kết luận thiết kế |
| --- | --- | --- |
| Cache boolean/snapshot chỉ dựa TTL | Ít code nhưng có thể giữ allow đã bị thu hồi và deny đã được cấp lại. | Không đáp ứng yêu cầu giữ semantics. |
| Generation trong Host + callback sau commit | Có thể bỏ SQL permission read khi hit, nhưng không bao phủ CLI/SQL writer và có khoảng trống giữa COMMIT với callback. Muốn chặt hơn cần một gate bao phủ toàn bộ writer. | Không chọn cho source hiện tại. |
| Snapshot trong RAM + phiên bản Security có thẩm quyền ở SQL | Hit vẫn có một phép đọc nhỏ; có migration và thêm chi phí cho Security writes. Bao phủ các writer hợp lệ trong cùng DB mà không xây cache phân tán. | **Chọn cho VPS-CACHE-01.** |

Đây là lựa chọn kỹ thuật của roadmap, không phải phép đo hiệu năng đã hoàn tất. Hit thay truy vấn snapshot nhiều bảng và transaction của nó bằng probe phiên bản nhỏ. SQL session admission vẫn tồn tại; miss có thể tốn hơn baseline. Phải đo chi phí toàn request và Security writes trước khi kết luận lợi ích.

## 4. Phiên bản Security trong SQL

### 4.1. Capability schema mới

Thêm bảng singleton dự kiến `dbo.SecurityAuthorizationGeneration` với `Id = 1`, `Generation bigint NOT NULL`, giá trị ban đầu không âm. Generation tăng bằng UPDATE nguyên tử trong transaction đang thay đổi dữ liệu; không reset, không wrap khi tràn. Lỗi duy trì marker phải làm transaction tương ứng thất bại/rollback, không commit quyền với marker cũ.

Đăng ký sáu DML trigger theo tập bản ghi, bao phủ INSERT/UPDATE/DELETE ảnh hưởng dữ liệu trong:

1. `dbo.Users`.
2. `dbo.Roles`.
3. `dbo.UserRoles`.
4. `dbo.UserPermissions`.
5. `dbo.RolePermissions`.
6. `dbo.SystemSecuritySettings`.

Đợt đầu có thể tăng generation bảo thủ cho mọi DML có affected rows ở sáu bảng, kể cả cập nhật password/profile không thay quyết định quyền. Không tối ưu theo cột nếu làm hở coverage. Không đặt trigger ở `WebAuthSessions`/refresh tables: lưu lượng session không được vô hiệu hóa permission cache liên tục.

Một transaction có thể tăng nhiều lần; chỉ cần giá trị đã commit khác và không lặp. Không cần fan-out invalidation tới từng user khi role đổi. Bulk INSERT/UPDATE/DELETE có trigger phải xử lý theo tập, không giả định một row. Khẳng định coverage phải bao gồm normal admin, Apply Import, provisioning/maintenance CLI và DML được hỗ trợ từ kết nối độc lập.

Mọi trigger phải `SET NOCOUNT ON`, không SELECT trả result set và không thay output contract của câu DML gọi nó. `SqlIdentityStore.TryReplacePasswordAsync` và CLI rename kiểm tra `ExecuteNonQueryAsync` trả đúng một affected row; UPDATE marker không được cộng thêm row count làm các caller này báo sai hoặc rollback. Kiểm chứng bằng đúng caller thực tế, gồm password rehash và hai UPDATE của superuser rename, ngoài phép kiểm tra generation.

### 4.2. Migration, quyền và contention

- Base được khảo sát có schema18. Dự kiến migration kế tiếp là `019_SecurityAuthorizationGeneration.sql`; trước khi thực thi phải rebase và chọn số kế tiếp chưa dùng. Tên capability/table/interface giữ nguyên nếu số migration thay đổi.
- Đi qua FluentMigrator và hai migration journals hiện có; giữ nguyên scripts lịch sử. Fresh và upgrade từ các schema được hỗ trợ phải được kiểm chứng trên SQL thật. Fingerprint đầy đủ phải được tạo/đối chiếu từ kết quả thực tế, không đoán hash.
- Runtime chỉ nhận quyền đọc marker cần thiết. Không cấp UPDATE/DELETE marker, ALTER/DISABLE trigger, quyền schema rộng hoặc `db_owner`. Cập nhật allowlist/grant/checker tương ứng và kiểm chứng trigger thực thi với restricted principal bằng cơ chế quyền được review.
- Native Host chọn capability schema19 bằng `MYDMSVN_PERMISSION_GENERATION_SCHEMA=enabled` (cùng WEB5, Desktop API, Master Write và Catalog rowversion). Đây là lựa chọn schema độc lập với flag cache sau này. Package Windows mới chọn schema19; các mode cũ giữ nguyên khi setting thiếu/disabled. Cache bật yêu cầu exact schema có đủ table, trigger definitions/enabled state và quyền đọc marker. Schema được hỗ trợ trước đó vẫn chạy đường cũ khi cache tắt. Host/Start/Resume không tự migrate.
- Trigger drift được kiểm tra tại startup/admission của capability. Probe singleton mỗi check chỉ phát hiện marker/read-grant/probe failure, không tự phát hiện DBA disable/drop trigger trong lúc Host đang phục vụ nếu marker vẫn đọc được. Việc đổi trigger khi Host đang phục vụ nằm ngoài protocol hỗ trợ; bảo trì thay trigger phải theo drain/stop ở mục 4.3. Không claim runtime fail-closed cho drift này nếu chưa có cơ chế phát hiện riêng.
- Global marker tạo thêm shared write contention giữa Security mutations. Cache flag tắt **không** bỏ chi phí trigger trên schema mới. Kiểm chứng deadlock/lock order, transaction nhiều câu lệnh, imports và rollback ngay trong increment schema, trước khi đưa capability vào sử dụng.
- Probe không giữ khóa marker xuyên qua truy vấn snapshot. Đây là lý do chọn hai probe độc lập bao quanh snapshot, tránh thêm thứ tự giữ khóa marker rồi đọc toàn bộ bảng quyền ngược với writer.

### 4.3. Restore và bảo trì

Generation chỉ có ý nghĩa trong cùng lịch sử database. Restore, thay database/target, recovery/failover có thể quay lui generation hoặc tiếp tục một nhánh lịch sử khác. Trước khi phục vụ từ target đó phải drain/stop Host, loại bỏ toàn bộ cache và khởi tạo Host scope mới; không tái sử dụng RAM cũ. Cache flag tắt chỉ có hiệu lực nếu việc chuyển mode cũng hủy cache cũ; cấu hình ban đầu áp dụng qua restart.

Các thao tác có thể bỏ qua DML triggers (TRUNCATE, disable/drop trigger, bulk mode không chạy trigger, table switching) chỉ thực hiện trong bảo trì đã drain Host; khôi phục exact schema/capability và restart trước khi bật phục vụ. Chỉ flush một lần trước bảo trì trong khi Host vẫn nhận request là không đủ. Không mở một endpoint flush công khai hoặc dùng polling TTL để thay thế điều kiện này.

## 5. Luồng kiểm tra và cache

### 5.1. Thứ tự policy giữ nguyên

Mỗi lần gọi authorization tiếp tục kiểm tra actor đã xác thực, active, đúng user ID và permission key có lifecycle Active trong registry. So sánh key giữ ordinal; không trim/lowercase để làm một permission không hợp lệ trở thành hợp lệ.

Policy tiếp tục xét: account active trong snapshot -> bound superuser hợp lệ theo `SuperuserIdentityPolicy` -> direct Allow/Deny nếu có -> grant từ active role -> deny mặc định. Cache không tự tạo policy thứ hai, không giữ riêng một boolean Allow bỏ qua các kiểm tra bên ngoài. `AuthorizationBehavior` vẫn audit/bind actor theo request. Explicit `CheckPermissionQuery` không tự nhiên trở thành audited request chỉ vì có cache.

### 5.2. Protocol G0 / snapshot / G1

Decorator thực hiện cùng signature `IPermissionStore.GetSnapshotAsync`:

1. Nếu cache tắt, gọi `SqlIdentityStore.GetSnapshotAsync` hiện hữu.
2. Đọc `G0` từ SQL primary hiện tại, trên kết nối/command committed độc lập, không dùng `NOLOCK`, read replica, ambient transaction snapshot cũ hoặc memoize generation trong request/RAM.
3. Tạo key `(HostDatabaseScope, G0, UserId, PermissionKeyOrdinal)`. Nếu có entry hợp lệ, trả snapshot rồi policy hiện hữu đánh giá nó.
4. Nếu miss, phối hợp tải theo key có giới hạn. Sau khi chờ, đọc lại generation: nếu khác G0, bỏ fill cũ, gọi một lần raw SQL snapshot để trả kết quả và không publish; nếu bằng G0, kiểm tra lại cache key cũ rồi mới bắt đầu fill. Không lặp re-key/retry khi quyền liên tục thay đổi.
5. Đọc snapshot bằng `SqlIdentityStore.GetSnapshotAsync` SERIALIZABLE hiện hữu, rồi đọc `G1` bằng probe committed độc lập.
6. Chỉ publish snapshot dưới generation đã capture khi `G0 == G1`. Không relabel snapshot cũ bằng G1 mới. Nếu generation đổi, đọc một lần SQL snapshot hiện hữu để trả kết quả và không cache kết quả đó; không retry loop vô hạn.
7. Probe/snapshot lỗi hoặc cancellation phải đi theo error/cancellation hiện có; không trả warm entry, không trả cached Allow/Deny như fallback và không biến lỗi hạ tầng thành một quyết định deny giả. Cache insertion bị từ chối vì capacity/oversize vẫn trả snapshot SQL đã đọc hợp lệ.

Hit có thời điểm quan sát tại probe generation. Check đã quan sát trước một revocation đang chạy có thể hoàn tất sau nó, giống tính chất point-in-time hiện hữu. Check bắt đầu sau COMMIT phải đọc generation mới. Đây không phải cam kết khóa quyền suốt cả HTTP request; SQL authorization trong business transaction tiếp tục làm nhiệm vụ của nó.

Nếu fill của generation cũ hoàn tất sau commit, nó chỉ có thể nằm dưới key cũ, không dùng được bởi probe mới. Rollback khôi phục cả business change lẫn generation. Lost ACK/CommitUnknown được xử lý bằng trạng thái SQL đã commit, không dựa vào nhận được callback Host. Kết quả journal/UNKNOWN không được cache bởi cơ chế này.

### 5.2.1. Reader connection reuse (VPS-CACHE-01C remediation)

Candidate runtime reuses a check-local primary SQL connection (Enlist=false, ReadWrite)
for G0, raw snapshot, G1 and the fresh raw read on mismatch, not the result of any
previous command. Each raw snapshot still owns its own SERIALIZABLE transaction;
each marker probe is an autocommit READCOMMITTEDLOCK statement outside that
transaction. The table hint overrides session isolation for that table; do not
hold a marker lock across the snapshot. Dispose the data reader before starting
the next command. Release the connection before waiting for a contested miss
gate, then reopen for the required waiter probe. A check never shares its SQL
connection with another check, request, user/session store or business UoW.
Preserve the existing separate-connection path for ambient transactions and
the cache-off path. No retry, TTL grace, weaker isolation or schema change.

The original four mixed workload diagnostic blocks remain as controls; four
matched reuse blocks add separate untraced and traced measurements. Four
additional untraced blocks repeat both pooling comparisons in candidate-first
order. A real SQL one-slot-pool waiter test checks that the pool remains
available during gate wait, the committed grant is observed and no stale
snapshot is published; an ambient-scope check preserves the old read path.
Raw XE
must reconcile statement count, app, order and actual SQL SPID, including the
same session for G0/raw/G1 and any mismatch read within each uncontended check.
Original nine marker-lock XE rows retain the same statement counts, lock-pair
and DMV blocking gates; cold/warm exercise the optimized reader and expect
its shared application identity. The separate-connection mixed blocks are
same-HEAD protocol/performance controls.
The candidate must remain HOLD until exact-head CI, recovery and raw evidence
are verified and repeated untraced latency supports an explicit performance disposition. [OWN-VPS-09](../decisions/OWN-VPS-09.md) records the scoped Owner acceptance of the measured F66-PERF trade-off; it does not establish exact-HEAD CI or package acceptance.

### 5.3. SQL authorization và DI

Đăng ký decorator `IPermissionStore` chỉ trong native Host composition. `IUserStore` và `IUserAccountValidator` vẫn resolve raw `SqlIdentityStore`; giữ legacy net48 registrations/oracles. Mediator tiếp tục scoped với thứ tự exception -> authorization -> validation.

`TransactionPermissionStore`, các authorization query/procedure của `SqlWebOperationJournal`, `SqlMasterWriteJournal`, Security administration/import và status/resolution tiếp tục SQL trực tiếp trong transaction hiện hữu. Không thay các snapshot/locks đó bằng cache đã được xác nhận ở một thời điểm trước transaction.

Cache là singleton, decorator/probe theo lifetime thích hợp và không capture `HttpContext`, current user accessor, connection/UoW hoặc service scoped trong công việc bị detach. Một request hủy không được poison entry hoặc hủy các waiter độc lập. Chọn phối hợp tải có bounded key/lock lifetime và kiểm chứng disposal/cancellation.

## 6. Giới hạn và cấu hình

Các giá trị dưới đây là mặc định thiết kế, sẽ được đo trong A:

| Setting | Giá trị/contract |
| --- | --- |
| `MYDMSVN_PERMISSION_CACHE` | `disabled` mặc định; `enabled` là opt-in; giá trị khác bị từ chối ở startup. |
| `MYDMSVN_PERMISSION_CACHE_TTL_SECONDS` | Mặc định 300; hợp lệ 1..3600. Absolute expiration, không chỉ sliding. |
| `MYDMSVN_PERMISSION_CACHE_SIZE_MIB` | Mặc định 16; hợp lệ 1..256. Giới hạn hạch toán entry, không phải cam kết RSS. |
| Snapshot tối đa | 16 KiB hạch toán, gồm key/strings/metadata; quá giới hạn thì bypass lưu. |
| Cache implementation | Dedicated `MemoryCache` trong module Infrastructure của native ASP.NET Core Host, sử dụng shared framework .NET 10; không áp `SizeLimit` vào instance DI chung của framework. Không đưa dependency ASP.NET Core/caching vào Infrastructure dùng chung hoặc migrator. |
| Entry | `PermissionSnapshot` bất biến, generation, scope và key chuẩn. Có thể cache cả direct deny/no-role-grant với cùng freshness protocol. |
| Registry/config | Registry và superuser policy vẫn được kiểm tra hiện hành; thay deployment config cần restart và cache scope mới. |

Thêm các setting vào snapshot `HostOptionsRegistration.DeploymentKeys`. Tắt cache quay về permission store cũ, nhưng không hoàn tác migration/trigger đã áp dụng. Không có tự động downgrade database.

Không cache password/hash, bearer/refresh token, session ID, HMAC proof hoặc HTTP envelope. Metrics dùng tên component/outcome có cardinality thấp, không label theo user, permission key, token hoặc connection string.

## 7. Kiểm chứng và quan sát

Nhóm bắt buộc: policy parity và actor isolation; warm allow -> revoked; warm deny -> granted; role fan-out/membership/active changes; import; user disable/re-enable; superuser rename/rebind/CLI và password rehash giữ affected-row/result-set contract; DML từ connection khác; transaction rollback/lost ACK/unknown commit; old fill hoặc waiter qua commit; lỗi/cancel khi cache nóng; schema/grant/trigger drift; restore/history rewind; bounded memory và cancellation; audit/correlation/session/journal parity trên cả ba consumer.

SQL tests phải dùng restricted runtime principal và một writer độc lập có quyền đúng phạm vi. Deterministic race tests dùng barrier có timeout, không dựa vào sleep để xác nhận thứ tự. Không bypass trigger để dựng đường happy-path rồi gọi đó là mutation coverage.

Đo off/cold/warm trên cùng dữ liệu và cùng HEAD: p50/p95/p99 HTTP, snapshot/probe SQL count, logical reads/CPU, thời gian khóa và Security write contention, hit/miss/bypass, RAM/GC. Tách chi phí session khỏi phần snapshot. Với một cặp user/key đã warm, không có mutation/eviction/error, N checks phải có N freshness probes và 0 lần chạy raw snapshot query. Các session/transaction authorization khác vẫn chạy như thiết kế.

Nếu số đo chưa chứng minh lợi ích, giữ opt-in mặc định tắt và ghi rõ kết quả; không bỏ freshness để làm benchmark đẹp. Bất kỳ sai quyết định quyền, race hoặc SQL regression về tính đúng đắn thực tế phải được sửa trước khi merge increment tương ứng, không chuyển thành technical debt được chấp nhận. Chỉ riêng đánh đổi hiệu năng F66-PERF đã đo và ghi tại [OWN-VPS-09](../decisions/OWN-VPS-09.md) được Owner chấp thuận có phạm vi; không suy rộng sang regression khác hoặc bật mặc định.

## 8. Tham chiếu

- [ASP.NET Core 10 IMemoryCache](https://learn.microsoft.com/en-us/aspnet/core/performance/caching/memory?view=aspnetcore-10.0): dedicated size-limited cache, concurrent misses và lưu object reference.
- [Cache-aside pattern](https://learn.microsoft.com/en-us/azure/architecture/patterns/cache-aside): freshness/nguồn dữ liệu có thẩm quyền; cache security không được dùng độc lập.
- [DML triggers](https://learn.microsoft.com/en-us/sql/relational-databases/triggers/dml-triggers?view=sql-server-ver17) và [multirow triggers](https://learn.microsoft.com/en-us/sql/relational-databases/triggers/create-dml-triggers-to-handle-multiple-rows-of-data?view=sql-server-ver17): phạm vi transaction và xử lý theo tập.
- [SQL transaction isolation](https://learn.microsoft.com/en-us/sql/t-sql/statements/set-transaction-isolation-level-transact-sql?view=sql-server-ver17): các probe phải thấy committed state hiện tại.

Tham chiếu giải thích lựa chọn kỹ thuật, không cấp quyền nâng SDK/package hoặc chạy migration. [OWN-VPS-06](../decisions/OWN-VPS-06.md) giữ A thường xuyên, B theo yêu cầu và các giới hạn bằng chứng hiện hành.
