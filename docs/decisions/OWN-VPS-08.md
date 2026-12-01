# OWN-VPS-08 — Catalog lookup memory cache, single Host

- **Status:** APPROVED SCOPE; roadmap/design recorded, runtime implementation not established by this decision.
- **Decision date:** 2026-12-01 (Asia/Bangkok).
- **Owner authority:** Approval of the proposed VPS-CACHE-02/03 split and direct request to create and commit the VPS-CACHE-02 roadmap.

> Tôi đồng ý đề xuất trên. Bạn tạo roadmap cho VPS-CACHE-02 và commit vào repo

## Quyết định phạm vi

1. VPS-CACHE-01 tiếp tục dành cho permissions check theo [OWN-VPS-07](OWN-VPS-07.md). VPS-CACHE-02 nhận phần Catalog lookup pilot trước đây và triển khai trên **một native Host**.
2. Thứ tự VPS-CACHE-02: **02A Product lookup**, ưu tiên request phổ biến không có từ khóa; **02B Warehouse lookup**, hoàn thiện điều kiện query được cache; **02C Customer/Employee**, mở rộng riêng từng family khi số liệu chứng minh lợi ích.
3. Authentication, session, permission và validation vẫn diễn ra theo request. Giữ lookup active-only, SQL search/collation/order/limit, DTO và HTTP contracts hiện hữu.
4. Đọc chi tiết để chỉnh sửa, Catalog list/phân trang, đối chiếu/phục hồi sau ghi, transaction/journal/status/resolution, tồn kho, giá vốn và dữ liệu giao dịch tiếp tục đường SQL hiện hữu.
5. Giữ hiệu lực dữ liệu Catalog đã commit; không mặc định chấp nhận stale window dựa vào TTL. Metrics, memory bounds, concurrency tests, benchmark và runbook là phần của từng increment.
6. VPS-CACHE-03 giữ ý nghĩa cache phục vụ nhiều Host và ở trạng thái **DEFERRED**. Yêu cầu này không mở thiết kế/triển khai Redis, distributed cache, L2 hoặc backplane.
7. Yêu cầu hiện tại là tạo roadmap và commit tài liệu. Ưu tiên permissions trước Catalog; 02 không cần 01 bật cache như một dependency kỹ thuật. Runtime được thực hiện theo yêu cầu triển khai tiếp theo trên HEAD mới.

## Lựa chọn kỹ thuật của roadmap

[Thiết kế Catalog lookup cache](../architecture/catalog-lookup-memory-cache.md) chọn cache có giới hạn, chỉ bọc `LookupAsync` trong native composition, dùng SQL generation riêng từng Catalog family và kiểm tra trước khi dùng entry. Generation thay đổi cùng transaction với Catalog DML; không dùng Security generation hoặc rowversion của một row để đại diện cả tập lookup.

Schema mới phải giữ writer/identity/affected-row/rowversion contracts, gồm tương thích trigger với SQL `OUTPUT`, cùng guarded migration, restricted principal và exact-schema admission. Đây là các lựa chọn thiết kế để thực hiện phạm vi Owner đồng ý; không suy diễn rằng Owner đã tự chọn thuật toán, migration number hoặc thông số cache cụ thể.

[OWN-VPS-06](OWN-VPS-06.md) tiếp tục điều chỉnh A/B/C/D. B chỉ chạy khi được yêu cầu. [Roadmap index](../roadmap/README.md) là nơi duy nhất ghi trạng thái thực thi; [implementation plan](../roadmap/vps-cache-02-catalog-lookups.md) mô tả sequence và acceptance, không chứng minh runtime/SQL/performance đã PASS.
