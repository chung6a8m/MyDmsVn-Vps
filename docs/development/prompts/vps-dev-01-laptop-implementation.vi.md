# Prompt giao Codex laptop — VPS-DEV-01

Đây là handoff từ lúc duyệt thiết kế. Xem [roadmap](../../roadmap/README.md#vps-dev-01--native-laptop-development) để biết phần đã triển khai và phần còn cần kiểm chứng, và [runbook hiện hành](../laptop-native.md) để lấy lệnh sử dụng.

Owner có thể dán nguyên phần dưới vào Codex đang chạy trên laptop, trong checkout `MyDmsVn-Vps`:

---

Triển khai **VPS-DEV-01: LaptopNative** theo quyết định đã được Owner phê duyệt tại `docs/decisions/OWN-VPS-13.md`. Mục tiêu là Codex dùng profile `LaptopWinX64` cho mọi lần publish Backend Host Release trên laptop, kể cả khi client gọi để kiểm chứng backend pin, và dùng SQL Server native có sẵn trên laptop cho Dev/Integration phù hợp.

## Đọc và xác định đúng nhánh

1. Đọc `AGENTS.md`, `docs/decisions/OWN-VPS-13.md`, `docs/roadmap/README.md`, `docs/development/laptop-native.md`, `docs/testing/vps-dev-01-acceptance.md` và `docs/superpowers/plans/2026-12-13-vps-dev-01-laptop-native.md`.
2. Kiểm tra Git status, remote và trạng thái PR của nhánh `docs/vps-dev-01-laptop-native`. Nếu PR tài liệu còn mở, fetch và tiếp tục code trên chính nhánh/PR đó; bảo toàn thay đổi không thuộc nhiệm vụ, không force push. Nếu PR tài liệu đã merge, lấy main mới và tạo nhánh/PR triển khai mới. Không tái mở PR đã merge, không tự merge/deploy.
3. Các skill thực thi/review là công cụ hỗ trợ nếu có. Nếu không có skill, ghi rõ rồi làm theo kế hoạch trực tiếp; không dừng chỉ vì thiếu skill và không hỏi lại việc Owner đã phê duyệt.

## Ràng buộc bắt buộc

- Chọn `-ExecutionMode LaptopNative` rõ ràng. Không tự chọn mode/profile theo Windows. Tuyệt đối không gọi Docker, Docker Compose, WSL, Testcontainers hoặc container probe/provision/fallback trong tuyến laptop, kể cả gián tiếp qua script cũ.
- Mọi publish Host Release dùng `LaptopWinX64`, Release, `win-x64`, `SelfContained=false`; restore/publish cùng profile và flags Host, SDK lấy từ thư mục Host và lock laptop tương ứng. Có guard project-scoped của Host nạp độc lập với pubxml cho publish được đánh dấu `ExecutionMode=LaptopNative`, đồng thời wrapper tự guard trước spawn; pin cũ chưa có target phải được wrapper kiểm soát mà không sửa source pin. Truyền rõ Release/RID/SelfContained/profile trên cả restore và publish; kiểm tra giá trị MSBuild thực tế, không chỉ ghi nhãn vào log.
- Build/unit/contract/OpenAPI composition thông thường giữ cấu hình hiện tại, không bị ép profile Host và không cần SQL. CI Default/workflow/matrix/check names giữ nguyên.
- Kết nối SQL native chỉ qua config riêng đã chỉ định. Dự kiến là SQL Server 2017 Developer của Owner: xác nhận server/database/version/edition thực tế, TLS, quyền và schema trước khi sửa DB. Không đoán instance/port/LocalDB, không tự cài SQL khác, không tự thay cấu hình service/network/authentication/certificate của instance dùng chung. Thiếu SQL thì dừng phần integration và ghi lý do; vẫn có thể làm phần SQL-free.
- Tách DB Development dùng lâu dài, Integration synthetic độc lập và DB B. Khởi tạo/migrate/seed là hành động tường minh. Start/Stop không migrate/reseed/reset/drop và không xóa dữ liệu/recovery state.
- Dùng Verified SQL TLS mặc định và cho CI, B, production. [OWN-VPS-15](../../decisions/OWN-VPS-15.md) cho phép `Encrypt=True;TrustServerCertificate=True` với `EncryptedLoopback` chỉ cho DB Development/Integration thuộc LaptopNative và endpoint TCP loopback IP tường minh. Giữ kiểm chứng HTTPS bằng PFX localhost đã tin cậy bên ngoài repo. Báo Owner nếu thiếu, hết hạn hoặc không hợp lệ. Giữ audit, runtime hạn quyền, migration identity riêng và oracle chỉ SELECT.
- Không sửa guard CI-only, không giả `CI=true`/`GITHUB_ACTIONS=true`, không gọi `provision-isolated-ci` như seeder laptop, không dùng schema17/fault CI. Phải có native fixture provider riêng, có ownership/schema/actor manifest tương thích probe đã chọn. Probe fault chưa hỗ trợ thì NOT_RUN, không báo PASS từ kết quả cũ.
- Phân biệt `backendSourceSha` với `toolsSha`. Khi client yêu cầu một pin, Host, FluentMigrator, migration SQL và product identity/security assemblies phải xuất phát từ đúng pin đó. Tooling checkout mới hơn không được thay runtime source. Không sửa source archive/pin hay bump backend contract pin của client chỉ để có tooling.
- Không đưa mật khẩu/connection string/token lên argv, log, JSON công khai hay Git. B vẫn NOT_REQUESTED; không biến native A smoke thành B hoặc replay toàn bộ AD-11 mặc định.

## Thực hiện

Làm theo các task trong execution plan: admission/config; Host publication; native fixture provider; Start/Stop; kiểm chứng native có giới hạn; cập nhật docs/evidence. Các entry dự kiến:

- `scripts/dev/Test-LaptopEnvironment.ps1`
- `scripts/dev/Publish-LaptopHost.ps1`
- `scripts/dev/Initialize-LaptopDatabase.ps1`
- `scripts/dev/Start-LaptopBackend.ps1`
- `scripts/dev/Stop-LaptopBackend.ps1`

Dùng các tham số thống nhất `-ExecutionMode`, `-SourcePath`, `-SourceSha`, `-ToolsSha`, `-OutputPath`, `-ConfigPath` và scope/purpose/schema/fixture rõ ràng như design. Không tạo abstraction lớn nếu helper nhỏ đủ. Fixture schema13/schema18/schema23 phải có actor/quyền/dữ liệu mà client live probe thực sự cần; bootstrap một tài khoản owner không thay thế được toàn bộ fixture.

Trước khi thao tác SQL, khai thác thông tin cấu hình có sẵn bằng kiểm tra chỉ đọc. Nếu vẫn thiếu endpoint/secret/certificate hoặc quyền chuẩn bị, nêu chính xác thông tin còn thiếu sau khi đã hoàn thành phần code/test không cần nó. Không in giá trị bí mật và không gọi container để tránh trở ngại.

## Kiểm chứng và bàn giao

Chạy negative tests có ý nghĩa: thiếu profile, sai source/tools SHA, sai RID/config/SDK/lock, SQL không sẵn sàng, sai DB/purpose/schema, TLS không tin cậy, runtime quá quyền, oracle ghi được, fixture/receipt bị đổi, PID của tiến trình khác, Start/Stop làm đổi dữ liệu. Kiểm chứng các refusal xảy ra trước side effect và không gọi Docker/WSL.

Sau đó chạy bounded smoke thật trên Windows và instance native đã được xác nhận: publish đúng pin/profile; tạo DB Integration có ownership/backup/migrate/seed đúng quy trình; login/read và một write/oracle case phù hợp; Stop/Start bảo toàn dữ liệu; xác nhận client orchestration dùng tools commit riêng và đúng backend pin. Không dùng build PASS, fake process test hoặc SQL2022 CI thay cho bằng chứng SQL2017.

Ghi `laptop-verification.json` sidecar tách khỏi strict capture schema hiện có; gồm source/tools SHA, effective profile/lock/artifact hashes, OS/SDK/SQL thực tế, fixture/scenario, test counts và kết quả. Mỗi phần chưa chạy phải ghi NOT_RUN cùng lý do. Cập nhật roadmap theo bằng chứng thật; giữ nguồn/historical evidence cũ nguyên nghĩa.

Chạy static checker, diff/encoding/link checks và các CI/test liên quan trên final HEAD. Review nội dung PR, sửa findings, rồi báo Owner: code đã thay đổi gì, commit tooling chính xác để client dùng, config riêng cần điền, lệnh đã chạy, kết quả/giới hạn thực tế và link PR. Không force push, tự merge hay triển khai khách hàng.

---

## Phối hợp với client

Backend đi trước ở phần provider và fixture contract. Client AD-DEV-01 có thể triển khai publication/orchestration độc lập, nhưng native end-to-end chỉ chạy khi Backend provider tồn tại tại một commit cụ thể. Giao cho client **full tools SHA**, cấu trúc config/receipt và danh sách fixture/probe đã được kiểm chứng; đường dẫn nhánh tài liệu chỉ phục vụ đọc kế hoạch, không là runtime tools pin.

Xem [kế hoạch phía client](https://github.com/chung6a8m/MyDmsVn.AvaloniaDesktop/blob/docs/ad-dev-01-laptop-native/docs/superpowers/plans/2026-12-13-ad-dev-01-laptop-native.md). Nếu interface thực tế cần đổi, cập nhật tài liệu của cả hai PR và giữ phân biệt source/tools SHA.
