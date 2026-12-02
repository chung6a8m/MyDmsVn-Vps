# OWN-VPS-09 — Permissions cache opt-in performance disposition

- **Status:** APPROVED — scoped performance trade-off (F66-PERF OWNER ACCEPTED).
- **Decision date:** 2026-12-02 (Asia/Bangkok).
- **Owner authority:** Direct approval ("Tôi đồng ý") of the proposed decision to accept the measured read-dominant opt-in performance envelope, record the decision and complete PR #66 rather than require additional VPS-CACHE-01C optimization.
- **ID allocation:** The proposal called this OWN-VPS-08; that ID is already assigned to the Catalog lookup roadmap. OWN-VPS-09 preserves that decision without changing the newly approved substance.

## Quyết định

1. Chấp thuận kiến trúc permissions memory cache hiện tại cho **một native Host**, theo [OWN-VPS-07](OWN-VPS-07.md), hướng tới workload read-dominant. Tỷ lệ 0% và 0.1% Security writes trên permission checks là các kịch bản tham chiếu đã đo, không phải tỷ lệ production được quan sát, ngưỡng tự bật/tắt hay điểm hòa vốn đã xác lập.
2. **F66-PERF = OWNER ACCEPTED — scoped performance trade-off.** Chấp nhận giới hạn hiệu năng đã công bố khi Security writes tăng, gồm tail latency tại 0.1% với một reader, tại 1%, suy giảm reader performance tại 5% và mixed-writer contention. Không bắt buộc tiếp tục tối ưu VPS-CACHE-01C để đạt lợi ích ở mọi workload.
3. Giữ `MYDMSVN_PERMISSION_CACHE=disabled` mặc định; opt-in có chủ đích theo runbook và điều kiện deployment. Không có auto-toggle, thay đổi runtime, SQL schema, migration, default config hay mở rộng phạm vi nhiều Host/Catalog theo quyết định này.
4. Giữ toàn bộ correctness gates: authoritative generation trước hit, G0/raw/G1 và fresh raw khi mismatch, fail normally on probe error (no stale fallback), SQL isolation/transaction authorization, session/authentication, journal/recovery, writer/rollback/privilege/race tests, raw XE và benchmark evidence. Không waiver failed/skipped/empty required tests, missing artifacts hoặc correctness/security regressions. Các regression khác và kết quả mới phải được đánh giá theo evidence thực tế; ngoại lệ không bao phủ chúng.
5. Cho phép hoàn tất merge PR #66 sau khi review và xác nhận đầy đủ CI, raw evidence và package provenance trên final HEAD theo [AGENTS](../../AGENTS.md) và roadmap. Sau merge xác minh main CI riêng; không tuyên bố source merged hoặc A complete trước khi có kết quả. [OWN-VPS-06](OWN-VPS-06.md) tiếp tục điều chỉnh A/B/C/D; **B: NOT REQUESTED**, không chấp thuận production deployment.

## Evidence and accepted limitations

Reference candidate: [a6ffa302231b798a71627926c47d5696fcba87d9](https://github.com/chung6a8m/MyDmsVn-Vps/commit/a6ffa302231b798a71627926c47d5696fcba87d9). [Independent review](https://github.com/chung6a8m/MyDmsVn-Vps/pull/66#issuecomment-7336908893), [Real SQL run](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46821660335), [raw SQL artifact](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46821660335/artifacts/15575084789). Full CI 12/12; 9/9 generation, 2/2 smoke, 11/11 acceptance, 1/1 workload; 40 cases, 16 comparisons, 80,000 permission checks and 1,220 Security writes; raw XE, recovery and package evidence verified in that review. These results are reference evidence for that SHA, not automatic PASS on any later SHA.

| Writes/checks | Observed reader performance (two repetitions, 1/8 readers) |
| --- | --- |
| 0% | Mean decreases ~67–72%; throughput increases ~199–258%; p95/p99 improve. |
| 0.1% | Mean decreases ~64–70%; throughput increases ~179–233%; p95 improves; one-reader p99 increases ~21–24% (~0.2 ms absolute). |
| 1% | Mean decreases ~44–47%; throughput increases ~71–81%; p95/p99 worsen. |
| 5% | Mean increases ~24–44%; throughput decreases ~19–29%; tails worsen. |

Stable HTTP warm p50 2.4685 → 1.9341 ms (~21.65% reduction); session validation remains. Mixed pooled RP0/RP2 p95 2.899 → 4.944 ms and 2.699 → 3.724 ms. F66-PERF is an accepted documented limitation, not fixed, erased or a universal performance PASS.

The workload uses SQL Server 2022, schema19, restricted pooled store reads, eight synthetic actors, sixteen keys, one writer and two untraced repetitions. Diagnostic cases are separate. No production SLO, capacity claim, observed customer traffic, SQL2017 B or C/D acceptance. The low-write cells have only two mutations each. Review actual deployment needs before opt-in; disable using the existing safe procedure if unsuitable.

## Records

- [Decision register](README.md)
- [Permission cache architecture](../architecture/permissions-memory-cache.md)
- [VPS-CACHE-01 implementation roadmap](../roadmap/vps-cache-01-permissions.md)
- [Permission cache handoff](../runbooks/permission-cache-handoff.md)
- [Live status](../roadmap/README.md)
