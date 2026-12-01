# OWN-VPS-07 — Permissions check memory cache, single Host

- **Status:** APPROVED SCOPE; roadmap/design recorded, runtime implementation not established by this decision.
- **Decision date:** 2026-12-01 (Asia/Bangkok).
- **Owner authority:** Direct request to change VPS-CACHE-01 to permissions check and commit its roadmap.

> Tôi muốn VPS-CACHE-01 dành cho permissions check, chưa cần cache cho Nhiều Host. Bạn điều chỉnh lại và tạo roadmap commit vào repo

## Quyết định phạm vi

1. VPS-CACHE-01 ưu tiên memory cache cho kiểm tra quyền của native Server ASP.NET Core 10.
2. Phạm vi triển khai và kiểm chứng là một Host. Không đưa Redis, distributed cache, backplane hoặc vận hành nhiều Host vào increment này.
3. Đề xuất Product/Warehouse lookup pilot trước đó trong hội thoại được thay thế đối với VPS-CACHE-01. Catalog lookup, tồn kho, giá vốn và dữ liệu giao dịch không thuộc increment này.
4. Giữ kiến trúc Server net10.0, Desktop net48, SQL Server và các HTTP/business contracts hiện có. Không mặc định cho phép một khoảng thời gian tiếp tục dùng quyền đã thu hồi.
5. Yêu cầu hiện tại là điều chỉnh thiết kế, tạo roadmap và commit tài liệu. Các bước runtime trong roadmap chưa được thực thi bởi commit tài liệu này.

## Thiết kế cụ thể trong roadmap

[Thiết kế permissions cache](../architecture/permissions-memory-cache.md) chọn cache `PermissionSnapshot` bên dưới `IPermissionAuthorizationService` dùng chung. Phạm vi consumer được ghi rõ: `CheckPermissionQuery`, `AuthorizationBehavior` và auth capabilities trong native Host. Đây là lựa chọn thiết kế để thực hiện phạm vi Owner yêu cầu; không suy diễn rằng Owner đã chọn riêng một thuật toán hoặc thông số cache.

Để giữ hiệu lực thu hồi quyền dù có writer qua công cụ quản trị/SQL, thiết kế dùng một phiên bản Security cập nhật cùng SQL transaction, được đọc trước mỗi cache hit. Bản thân cache chỉ nằm trong bộ nhớ của một Host. Thêm capability schema qua guarded migration là một bước triển khai tương lai trong roadmap, không phải một migration đã được chạy hoặc một thay đổi database được thực hiện bởi quyết định này.

Phiên đăng nhập, refresh/revoke, SQL authorization bên trong transaction, journal/status/resolution, audit và thứ tự quyết định quyền hiện hành tiếp tục là các ranh giới bắt buộc. TTL quản lý thời gian giữ entry, không thay thế kiểm tra dữ liệu quyền hiện hành.

## Lifecycle và bằng chứng

[OWN-VPS-06](OWN-VPS-06.md) tiếp tục điều hành A/B/C/D. A gồm source review và các kiểm chứng áp dụng trên final HEAD; B chỉ thực hiện khi Owner yêu cầu, hiện **B: NOT REQUESTED**. Không phát sinh nghĩa vụ triển khai customer environment hoặc nghiệm thu production từ roadmap này.

[Roadmap triển khai](../roadmap/vps-cache-01-permissions.md) quy định các increment và tiêu chí kiểm chứng. [Roadmap index](../roadmap/README.md) là nơi duy nhất ghi trạng thái thực thi hiện hành. Không ghi nhận runtime, SQL, CI hoặc performance PASS khi chưa có kết quả thực tế trên đúng commit.
