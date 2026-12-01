# VPS-CACHE-02 — Thiết kế memory cache cho Catalog lookup

Source khảo sát: `55c8d0b8996f71eedde0acf51b8aa8fae72d35e0`, ngày 2026-12-01. Phạm vi: [OWN-VPS-08](../decisions/OWN-VPS-08.md). Sequence: [implementation plan](../roadmap/vps-cache-02-catalog-lookups.md); live status: [roadmap index](../roadmap/README.md).

## 1. Mục tiêu và ranh giới

Giảm chi phí SQL search/sort/materialize của Catalog lookup được gọi lặp lại trên một native Host. Một warm hit vẫn có SQL generation probe, cộng session/permission checks hiện hữu; không hứa giảm số SQL round trips hoặc một tỷ lệ tăng tốc chưa đo.

| Increment | Dữ liệu được xét cache | Điều kiện |
| --- | --- | --- |
| 02A | Product lookup, normalized search rỗng, mọi limit hợp lệ 1..200 | Pilot hoàn chỉnh gồm schema, cache, races, benchmark và handoff. Đo request Desktop phổ biến limit 25 và 200. |
| 02B | Warehouse lookup với search rỗng; có thể thêm searched lookup có giới hạn cho Product/Warehouse | Warehouse đo limit 25. Searched mode chỉ mở khi workload lặp lại chứng minh lợi ích; mặc định tắt. |
| 02C | Customer và Employee lookup, quyết định riêng từng family | Có workload và phép đo tái lập chứng minh lợi ích; family chưa đủ bằng chứng tiếp tục SQL. |

Chỉ cache giá trị lookup `Id`, `Code`, `Name`, `IsActive`. Không cache HTTP response/envelope, Catalog `ListAsync`/`GetByIdAsync`, edit snapshot/rowversion, recovery reads, operations journal/status/resolution/resend, session/token, transaction authorization, tồn kho, giá vốn, Sales/Receipt hoặc dữ liệu tài chính. Không thêm Desktop cache hay thay contract UI. VPS-CACHE-03 nhiều Host tiếp tục deferred.

## 2. Contract hiện có phải giữ

| Source | Contract và hệ quả |
| --- | --- |
| [CatalogLookupController](../../src/MyDmsVn.Server.AspNetCoreHost/Features/Catalog/CatalogLookupController.cs), [query DTO](../../src/MyDmsVn.Server.AspNetCoreHost/Features/Catalog/CatalogLookupQuery.cs) | Bốn route `/api/v1/catalog/{products,warehouses,employees,customers}/lookup`; dispatch qua Mediator và dựng envelope/correlation mới mỗi request. |
| [V1QueryPolicy](../../src/MyDmsVn.Server.AspNetCoreHost/Http/Binding/V1QueryPolicy.cs), [Product validators](../../src/MyDmsVn.Server.Application/Catalog/ProductFeatures.cs), [other validators](../../src/MyDmsVn.Server.Application/Catalog/OtherCatalogFeatureRequests.cs) | Giữ thứ tự lỗi/binding; required canonical `limit` 1..200, search tối đa 256 ký tự, no NUL/duplicate/unknown query/GET body. Valid search không đủ điều kiện cache vẫn đi SQL, không trở thành lỗi API mới. |
| [SqlProductQueryService](../../src/MyDmsVn.Server.Infrastructure/Catalog/SqlProductQueryService.cs), [other query services](../../src/MyDmsVn.Server.Infrastructure/Catalog/SqlOtherCatalogQueryServices.cs), [normalizer](../../src/MyDmsVn.Server.Infrastructure/Catalog/SqlCatalogPageReader.cs) | `null`/empty/whitespace -> null, còn lại chỉ `Trim`; active-only, Code hoặc Name Contains theo SQL semantics, `ORDER BY Code, Id`, exact `Take(limit)`. Không CLR case/accent folding hoặc search/sort lại trong RAM. |
| [CatalogContracts](../../src/MyDmsVn.Contracts/CatalogContracts.cs) | Lookup DTO có get-only properties nhưng SQL trả array dưới `IReadOnlyList`; cache phải sở hữu immutable/read-only container không lộ mutable array. Giữ kết quả rỗng thành `[]`. |
| [CatalogLookupViewModel](../../src/MyDmsVn.Desktop.Application/CatalogLookupViewModel.cs), [GoodsReceiptProductOptionsViewModel](../../src/MyDmsVn.Desktop.Application/GoodsReceiptProductOptionsViewModel.cs) | Lookup thông thường limit 25; Product options nhập hàng limit 200. Đọc selected/inactive record theo ID vẫn dùng đường hiện hữu. |
| [Master Write recovery](../../src/MyDmsVn.Desktop.Infrastructure.Http/HttpDesktopOperations.MasterWrites.cs), [CatalogViewModel](../../src/MyDmsVn.Desktop.Application/CatalogViewModel.cs) | Recovery dùng resolution và fresh list/detail/rowversion; không chuyển sang lookup cache. |
| [SqlCatalogWriteRepository](../../src/MyDmsVn.Server.Infrastructure/Catalog/SqlCatalogWriteRepository.cs), [SqlUnitOfWorkFactory](../../src/MyDmsVn.Server.Infrastructure/Persistence/SqlUnitOfWorkFactory.cs) | Catalog writes và journal trong explicit SQL transaction; identity/affected-row/rowversion/conflict, rollback và commit uncertainty tiếp tục có thẩm quyền ở SQL. |

Không thêm một cache behavior trước permission/validation. Current lookup rows không phân biệt user sau khi đã qua quyền đọc family, nên có thể dùng chung payload trong cùng database scope; mỗi request vẫn kiểm quyền. Nếu source mới có row-level/user scope, phải bổ sung đầy đủ partition hoặc bypass trước khi cache, không giả định mọi actor nhận cùng dữ liệu.

## 3. Điểm tích hợp

Tạo decorator riêng cho từng `IProductQueryService`, `IWarehouseQueryService`, `ICustomerQueryService`, `IEmployeeQueryService` được mở trong increment. Chỉ `LookupAsync(CatalogLookupRequest, CancellationToken)` dùng cache; `ListAsync` và `GetByIdAsync` chuyển thẳng tới concrete SQL service, giữ `CatalogConcurrencyMode` và `RowVersion` nguyên trạng.

Native [composition](../../src/MyDmsVn.Server.AspNetCoreHost/Composition/HostServiceCollectionExtensions.cs) gọi extension Infrastructure trong `Catalog/Caching/CatalogLookupCacheRegistration.cs` sau `AddSqlPersistence`. Shared [registration](../../src/MyDmsVn.Server.Infrastructure/DependencyInjection.cs) và legacy net48 vẫn mặc định SQL-only. Cache directory và memory-cache dependency chỉ compile/reference trong `Vps04Server=true` net10 graph; giữ net48 compile inputs/locks. Không decorate UoW repositories, session store hoặc permission store trong 02. 01 và 02 có cache, flags, budgets và SQL generation độc lập; test kết hợp nếu 01 đã có runtime tại HEAD triển khai.

Cache và 64 coordination stripes là singleton dedicated; decorators scoped. Loader được await trong scope của request, không lưu delegate/scoped service/connection/UoW/cancellation token trong entry hoặc background task. Không tự tạo generic query-cache framework hay project mới.

## 4. Freshness có thẩm quyền ở SQL

### 4.1. Generation theo family

Thêm `dbo.CatalogLookupGeneration(Family varchar(16) PRIMARY KEY, Generation bigint NOT NULL CHECK (Generation >= 0))`, family chỉ thuộc `products`, `warehouses`, `customers`, `employees`. Family dùng binary collation và CHECK exact token/length, không nhận case alias hoặc trailing spaces; startup kiểm đúng seed keys của target. 02A chỉ seed row `products` từ 0 và tạo trigger trên `dbo.Products`; 02B thêm Warehouse, 02C chỉ thêm family có quyết định go từ phép đo. Không đưa trigger/grant/module cache cho family no-go vào shipped migration/package để dự phòng.

Mỗi bảng tham gia có một set-based `AFTER INSERT, UPDATE, DELETE` trigger: nếu DML có affected rows, tăng đúng một generation row của family trong cùng transaction, kể cả multi-row và no-op UPDATE; không affected rows thì không bump. Missing marker, overflow hoặc update marker không đúng một row phải fail/rollback mutation. Không reset/wrap generation trong lịch sử DB đang phục vụ. Triggers dùng `SET NOCOUNT ON`, không trả result set và không UPDATE lại Catalog row.

Không dùng Security generation, `MAX(RowVersion)` hoặc `@@DBTS` thay cho family marker. Rowversion dùng cho optimistic write conflict; nó không tự đại diện đầy đủ việc thêm/xóa/thay đổi thành viên của một tập lookup. DML ảnh hưởng Products không làm mất Warehouse cache. Transaction nhiều family có thể lock nhiều marker: phải kiểm concurrency/lock order, không mặc định rằng tách family loại hết contention.

Trigger bao phủ supported native writes và DML từ connection khác, gồm INSERT/UPDATE/DELETE nhiều row. Journal-only conflict/replay không phải Catalog DML. Catalog mutation rollback cũng rollback generation; commit thành công nhưng mất ACK hoặc cleanup throw vẫn được nhận biết qua committed marker. Không phụ thuộc callback COMMIT của Host và không dùng cache để xác nhận journal outcome.

### 4.2. Tương thích writer và schema

SQL Server không cho DML dùng bare `OUTPUT` trên target có enabled trigger. [SQL bootstrap](../../tests/MyDmsVn.Vps04a.SqlBootstrap/Program.cs) và nhiều fixture có pattern này. Mỗi lần thêm family trigger phải inventory và điều chỉnh các maintained writer chạy trên schema mới sang trigger-compatible `OUTPUT ... INTO ...; SELECT ...` hoặc cách lấy identity scope-safe đã được kiểm chứng. Kiểm SQL thực do LINQ-to-DB phát ra; không chỉ kiểm source method `InsertWithInt32IdentityAsync`. Giữ count, identity, result-set shape, rowversion và audit; không sửa frozen scripts/fixtures đang cố ý pin schema cũ.

Schema đổi có tác động tới writer và contention ngay cả khi cache flag tắt. Supported external writer phải tương thích trigger trước khi áp dụng schema. Tắt cache không gỡ trigger hoặc hạ schema.

Chọn migration number kế tiếp từ fresh HEAD; không giữ trước số 019 vì [VPS-CACHE-01](../roadmap/vps-cache-01-permissions.md) cũng có schema increment đang được lên kế hoạch. Mỗi bước append-only qua guarded FluentMigrator, hai journals và full schema fingerprint. Giữ frozen schema13 `Scripts` và legacy migration path; không đưa capability mới vào danh sách cũ bằng wildcard hoặc nới fingerprint chung.

Cache-on đợt đầu hỗ trợ coordinated native deployment: WEB5 + Desktop API + required Master Write + Catalog rowversion, schema18 lineage với exact approved suffix của HEAD triển khai. Cache-off giữ mọi mode/schema đang được hỗ trợ và thêm exact upgraded target được kiểm chứng; không suy ra binary cũ chấp nhận target mới. Khi 01 và 02 cùng tồn tại, qualify đúng linear migration history thực tế và flags on/off; không tạo các schema combinations giả chưa có migration path. Host/Start/Resume không migrate, reset hoặc downgrade.

Runtime chỉ nhận SELECT marker và metadata visibility cần cho exact startup checks; không direct marker DML, disable trigger, ALTER hoặc TRUNCATE. Trigger ghi marker qua ownership/module permission path được chứng minh bằng actual restricted runtime principal; không cấp quyền schema-wide để làm test pass. Schema admission kiểm đủ row/family, constraints, trigger definition/events/enabled state và grants.

### 4.3. G0 / lookup / G1

1. Cache off, family/query không đủ điều kiện, hoặc ambient transaction xuất hiện: chuyển tới raw SQL query service, không probe/read/write cache. Transaction-scoped business reads tiếp tục các repository hiện hữu, không được tự chuyển sang owned lookup connection.
2. Sau admission/permission/validation, đọc committed family generation **G0** từ primary trên fresh autocommit connection. Probe/fill phải cùng primary/database, không NOLOCK, replica, local memoized generation hoặc ambient/stale snapshot. Không giữ marker lock xuyên lượt lookup.
3. Key: `(HostDatabaseScope, Family, G0, NormalizedSearchOrdinal, Limit, ProjectionVersion=1)`. Scope opaque khởi tạo khi Host start, gắn với configured database; không chứa connection string/credentials.
4. Hit -> trả immutable lookup snapshot. Miss -> chờ một trong **64 fixed semaphore stripes**, có cancellation; sau chờ đọc lại marker. Nếu khác G0, bỏ key cũ, gọi raw lookup một lần và trả uncached. Nếu bằng G0, recheck cache rồi mới fill.
5. Fill bằng `LookupAsync` SQL hiện hữu, materialize toàn bộ rồi probe **G1**. Chỉ publish dưới captured G0 khi `G0 == G1`. Nếu khác, bỏ fill, gọi raw lookup một lần và trả uncached; không retry/re-key loop.
6. Probe/loader lỗi hoặc cancellation đi theo error/cancellation mapping hiện hữu; không dùng warm entry, không giả `[]`, không cache exception. Không retry khi probe lỗi. Oversize/capacity refusal vẫn trả kết quả SQL hợp lệ. Release stripe trong `finally`; một request cancel không làm hỏng các request khác.

Successful hit quan sát dữ liệu tại G0; lookup bắt đầu sau Catalog COMMIT phải đọc generation mới. Lookup quan sát trước một write đang xen kẽ có thể kết thúc sau write, như contract đọc tại một thời điểm. Không tuyên bố giữ khóa dữ liệu cho toàn HTTP request. Old fill chỉ có thể mang generation cũ và không được relabel thành generation mới. Successful empty array cũng dùng cùng protocol để matching create không bị che bởi negative cache.

Cache path có tổng budget tối đa 30 giây, nối với request cancellation, bao gồm chờ stripe/probes/fill/fallback; mỗi SQL call phải tôn trọng phần budget còn lại. Không cộng nhiều timeout 30 giây liên tiếp. Budget hết khi request chưa bị hủy đi theo lỗi hạ tầng hiện hữu, không giả client cancellation; test phân biệt hai trường hợp. Bypass/off giữ đường đọc và timeout hiện hữu.

### 4.4. Lịch sử DB và maintenance

Restore/replacement/retarget/failover có thể quay lại một numeric generation đã từng thấy. Drain/stop Host, bỏ cache và khởi tạo scope mới trước phục vụ từ lịch sử đó. `TRUNCATE`, bulk không fire trigger, table switch hoặc disable/drop trigger là maintenance offline: drain/stop, thực hiện qua quyền quản trị được kiểm soát, xác minh target/schema/marker rồi restart sạch.

Startup phát hiện trigger/schema drift. Probe marker mỗi request không thể phát hiện DBA vừa disable trigger nhưng giữ marker đọc được. Không mô tả TTL hoặc probe là cơ chế tự phát hiện mọi bảo trì live; không thêm public flush endpoint.

## 5. Options, eligibility và memory

Các thông số sau là lựa chọn khởi đầu của thiết kế, không phải số liệu performance đã đo. Đọc qua immutable deployment snapshot; cấu hình đổi qua restart.

| Setting / bound | Giá trị và hành vi |
| --- | --- |
| `MYDMSVN_CATALOG_LOOKUP_CACHE` | `disabled` mặc định; `enabled` opt-in; giá trị khác từ chối startup. |
| `MYDMSVN_CATALOG_LOOKUP_CACHE_FAMILIES` | Mặc định `products`; danh sách comma-separated ordinal tokens sau Trim, không empty/duplicate/unknown. Chỉ chấp nhận family đã được thực hiện và qualified trên schema; 02C không tự bật family mới. |
| `MYDMSVN_CATALOG_LOOKUP_CACHE_SEARCH` | `disabled` mặc định. 02A reject `enabled`; từ 02B chỉ hỗ trợ `enabled` khi bounded-search implementation và evidence được chấp nhận. Global flag chỉ áp dụng cho các family đã qualified searched mode trong capability matrix. |
| `MYDMSVN_CATALOG_LOOKUP_CACHE_TTL_SECONDS` | 120, range 1..3600, absolute expiration; retention, không phải freshness allowance. |
| `MYDMSVN_CATALOG_LOOKUP_CACHE_SIZE_MIB` | 16, range 1..256, tổng accounting budget cho Catalog cache, tách permission cache. |
| Per-entry cap | 64 KiB accounted, gồm key/string/container/metadata, kể cả `[]`; oversize bypass insertion. Accounting không phải hard RSS limit. |
| Miss coordination | 64 fixed semaphore stripes; không dictionary key/lock tăng vô hạn, không detached fill. |

02A chỉ cache normalized null search với limit 1..200. `CatalogLookupCacheEligibility` giữ explicit compiled capability matrix `(family, empty-search/searched)` khớp evidence của implementation; enabled families và global search flag chỉ thu hẹp matrix, không mở một mode chưa qualified. Ví dụ global search bật cho Product/Warehouse nhưng Customer chỉ được chấp nhận empty-search thì mọi Customer searched request vẫn SQL. Không suy ra search qualification từ việc family có trigger/decorator.

02B searched mode, nếu được triển khai và opt-in cho family đã qualified, chỉ nhận normalized search dài 1..64 UTF-16 code units; 65..256 vẫn SQL, giữ nguyên API validation. Không normalize case/accent hoặc truncate search. Mode này cần benchmark repeated/unique/mixed search, churn và allocation; nếu không có lợi thì giữ disabled, không cache mọi chuỗi người dùng nhập để tăng hit count giả.

Dedicated cache do ứng dụng sở hữu; không áp `SizeLimit` lên instance `IMemoryCache` dùng chung của framework. Không giữ entities/connection/UoW hoặc array mutable. Kết quả phân biệt family/search/limit/database; hạn chế eviction interference bằng ngân sách riêng với permissions. Một cache-full/expired/evicted state vẫn có đường SQL hợp lệ.

## 6. Bằng chứng và tiêu chí mở rộng

Mỗi increment có correctness/race/SQL/HTTP tests, review và applicable CI trên final HEAD của chính nó. Cần đo bốn trạng thái: baseline schema cache-off, upgraded schema cache-off, cold cache và warm cache; tách trigger cost khỏi lợi ích lookup cache. Giữ cùng source/workload/data, chạy ba lần và lưu mọi raw kết quả.

Warm functional probe: sau prime một key hợp lệ **đã xác nhận được admit và accounted size <=64 KiB**, chạy tuần tự **N=200** lookup đã được cấp quyền, không có mutation/expiration/eviction; assert 200 generation probes và 0 raw lookup calls trong measured interval. Một result 200 rows với chuỗi dài hợp lệ có thể quá cap: đo/test riêng oversized limit200 giữ SQL parity và bypass insertion, không đòi zero raw calls cho workload đó. Đây là chứng cứ bỏ phần query nặng, không tự chứng minh HTTP nhanh hơn. Đo p50/p95/p99 endpoint, raw lookup/probe/session/permission counts, SQL logical reads/CPU, writer latency/locks/deadlocks, hit/miss/bypass, memory/GC và concurrent churn.

Mở rộng searched mode và mỗi Customer/Employee family cần record workload lặp lại, so sánh off/on có thể tái lập, giảm tổng chi phí lookup SQL hoặc latency endpoint, và không có regression đáng kể về endpoint/write latency hoặc memory. Trước chạy benchmark, ghi workload, số mẫu và tolerance theo baseline; không chọn threshold sau khi xem kết quả. Sàng lọc từ cache-off workload trước; phép đo candidate off/on dùng isolated disposable harness/branch với prototype cache/trigger, pin SHA/config/data, chưa đủ điều kiện đóng gói/phục vụ. Chỉ đưa candidate go vào implementation chính thức, rồi lặp benchmark trên final HEAD; no-go không ship candidate schema/code/grants. Không đủ dữ liệu/lợi ích thì ghi no-go, giữ SQL/default disabled; không nới freshness để đạt benchmark.

Metrics chỉ có family/outcome/mode có cardinality thấp. Không ghi raw search, tên/mã Catalog, user/token/correlation IDs làm label, connection string hoặc payload. Dùng fixture/dữ liệu tổng hợp cho phép đo; không phát sinh customer monitoring task. Package/runbook ghi đúng schema/flags/writer compatibility; rollback bằng cache-off trên qualified schema không phải database downgrade. B theo [OWN-VPS-06](../decisions/OWN-VPS-06.md).

## 7. Tài liệu nền

- [ASP.NET Core 10 IMemoryCache](https://learn.microsoft.com/en-us/aspnet/core/performance/caching/memory?view=aspnetcore-10.0): dedicated cache, size accounting, expiration và concurrent misses.
- [SQL Server multi-row DML triggers](https://learn.microsoft.com/en-us/sql/relational-databases/triggers/create-dml-triggers-to-handle-multiple-rows-of-data?view=sql-server-ver17): trigger phải xử lý theo tập.
- [SQL OUTPUT clause](https://learn.microsoft.com/en-us/sql/t-sql/queries/output-clause-transact-sql?view=sql-server-ver17): target enabled trigger và ảnh hưởng tới OUTPUT/identity/result-set compatibility.
- [SQL rowversion](https://learn.microsoft.com/en-us/sql/t-sql/data-types/rowversion-transact-sql?view=sql-server-ver17): version-stamp của row, khác generation của cả lookup family.
