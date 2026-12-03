# OWN-VPS-11 — Warehouse lookup cache opt-in performance disposition

- **Status:** APPROVED — scoped performance trade-off (F72-PERF OWNER ACCEPTED within measured scope); final-HEAD correctness, performance requalification and package review remain mandatory.
- **Decision date:** 2026-12-03 (Asia/Bangkok).
- **Owner authority:** Direct instruction "Thực hiện" in response to the selected recommendation to fix F72-RECOVERY on PR #72, record a separate Owner decision for F72-PERF, and independently verify Full CI 12/12 and all raw evidence on final HEAD before merge.
- **ID allocation:** next available decision ID; OWN-VPS-10 remains Product-specific.

## Quyết định

1. Chấp thuận Warehouse empty-search lookup memory cache opt-in cho một native Host trên exact schema21, theo [OWN-VPS-08](OWN-VPS-08.md). Workload mục tiêu read-dominant, tỷ lệ tham chiếu đã đo 0–0.1% Warehouse writes / lookup reads; không phải production telemetry, ngưỡng hòa vốn, ngưỡng cấu hình hay ngưỡng tự bật/tắt. Product-only vs Product+Warehouse là phép đo lợi ích bổ sung riêng.
2. **F72-PERF = OWNER ACCEPTED — scoped performance trade-off.** Chấp nhận giới hạn đã định lượng trong phạm vi fixture: cold refill, p99 dao động/tăng tại 1%, p95/p99 tăng tại 5–10%, mixed tail latency và writer variance đã công bố; mẫu writer ở 0.1% quá thưa để suy luận tail. Không bắt buộc tối ưu runtime để thắng mọi workload. Đây không phải regression FIXED hay universal performance PASS. Nếu final HEAD phát sinh regression mới ngoài phạm vi đã đo, giữ HOLD và đánh giá riêng, không tự mở rộng chấp thuận.
3. Giữ mặc định cache disabled, products-only, searched mode NO-GO, TTL 120 và budget 16 MiB; chỉ opt-in có chủ đích sau qualification và quyết định deployment riêng. Không auto-toggle, không thay đổi runtime/schema/defaults, không mở rộng Customer/Employee hoặc multi-Host.
4. **F72-RECOVERY là finding độc lập, không waiver.** Giữ toàn bộ security/correctness/SQL generation, G0/read/G1, fail-on-probe-error, bounded memory, rowversion, journal, terminal, rollback, lost ACK, post-COMMIT cleanup, lookup freshness, exact TRX và package provenance gates. Cần 11/11 B3 correctness, đủ 11 operation receipts và 36 lookup receipts, 24 retained benchmark blocks/6 XE và 80 workload blocks/30 pairs/20 XE trên final HEAD. Không coi CI PASS hay historical evidence là nghiệm thu thay cho raw validation.
5. Cho phép merge PR #72 chỉ sau khi sửa F72-RECOVERY, review độc lập, Full CI 12/12 và raw evidence/package trên final HEAD đạt; xác minh main CI và closeout trong phạm vi A sau merge. B NOT REQUESTED; không phải production release/enablement approval. OWN-VPS-06 tiếp tục điều chỉnh A/B/C/D.

## Reference evidence — historical, not final acceptance

[Independent review of 4c3f423](https://github.com/chung6a8m/MyDmsVn-Vps/pull/72#issuecomment-7363802251) and [SQL run 47003176593](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/47003176593) verified 80/80 workload blocks (160,000 reads, 5,152 writes), 30/30 untraced pairs, 20/20 workload XE (283,220 events), 24/24 retained benchmark blocks/6 XE and exact packages (Windows 234/234, Linux 61/61). Full CI was **11/12**, B3 SQL correctness **10/11**, recovery **0/11 operation receipts**; that failure is retained and is not accepted by this decision.

Three timing repetitions per rate, observed ranges (percent change on/off; negative latency improves). Throughput is whole-block read rate including oracle, not a production SLO.

| Writes/reads | Warehouse-only mean | Warehouse-only p95 | Warehouse-only p99 | Block throughput |
| --- | --- | --- | --- | --- |
| 0% | -34.1 to -10.6% | -30.7 to -9.6% | -30.0 to -10.0% | +11.7 to +53.5% |
| 0.1% | -11.7 to -9.8% | -14.3 to -9.3% | -11.5 to -9.2% | +10.5 to +13.1% |
| 1% | -10.9 to -9.3% | -12.9 to -5.5% | +1.8 to +18.2% | +9.9 to +12.0% |
| 5% | -8.9 to -8.0% | +4.7 to +7.0% | +15.7 to +17.9% | +8.3 to +9.4% |
| 10% | -7.6 to -7.3% | +13.5 to +15.2% | +7.6 to +17.2% | +7.3 to +7.6% |

| Writes/reads | Mixed Warehouse mean | Mixed Warehouse p95 | Mixed Warehouse p99 | Whole-block throughput |
| --- | --- | --- | --- | --- |
| 0% | -10.4 to -9.2% | -9.1 to -8.6% | -10.5 to -6.9% | +4.9 to +6.1% |
| 0.1% | -10.4 to -9.1% | -9.7 to -7.9% | -10.6 to -3.5% | +4.9 to +6.4% |
| 1% | -10.3 to -8.5% | -10.4 to -7.9% | -21.8 to +31.1% | +5.2 to +6.1% |
| 5% | -9.2 to -8.4% | +5.3 to +7.1% | -12.9 to +15.4% | +4.1 to +5.4% |
| 10% | -6.9 to -5.7% | +14.8 to +16.2% | +12.0 to +20.9% | +2.7 to +4.1% |

Warehouse mean improved in 30/30 pairs; p95 18/30, p99 14/30. Warehouse-only Catalog logical reads fell 96.15/96.05/95.12/90.96/85.77% across the five rates. Whole-block allocation fell 31.1–38.1% (Warehouse-only) and 19.2–23.6% (mixed). Product mean changed -1.4 to +0.5% with unchanged Product probe/raw counts in mixed. Original mixed p95 worsened +6.64/+2.88/+18.21% and cold mean increased +17.59/+26.53/+15.91%. These are SQL2022/schema21 synthetic sequential single-reader loopback Kestrel results (40 Warehouses, limits 25/1, writers outside returned rows); no production SLO, lock-wait attribution, SQL2017 B or automatic enablement.

## Records

- [Decision register](README.md)
- [Warehouse qualification](../evidence/vps-cache-02b3-native-warehouse-candidate.md)
- [Catalog lookup cache handoff](../runbooks/catalog-lookup-cache-handoff.md)
- [Live roadmap](../roadmap/README.md)
