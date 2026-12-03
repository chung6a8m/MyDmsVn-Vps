# OWN-VPS-12 — Customer lookup cache opt-in performance disposition

- **Status:** APPROVED — scoped performance trade-off (F75-03 OWNER ACCEPTED within measured scope); final-HEAD CI, correctness, performance evidence and package review remain mandatory.
- **Decision date:** 2026-12-03 (Asia/Bangkok).
- **Owner authority:** Direct reply "Tôi đồng ý chấp thuận" to the selected recommendation to dispose of F75-03 by an Owner decision accepting the measured scope and performance limits instead of another runtime optimization increment.
- **ID allocation:** next available decision ID; OWN-VPS-10 and OWN-VPS-11 remain family-specific.

## Quyết định

1. Chấp thuận Customer empty-search lookup memory cache opt-in cho một native Host trên exact schema22, theo [OWN-VPS-08](OWN-VPS-08.md). Workload mục tiêu read-dominant; tỷ lệ tham chiếu 0–0.1% committed Customer writes / total lookup reads, không phải production telemetry, SLO, ngưỡng hòa vốn, ngưỡng cấu hình hay ngưỡng tự bật/tắt. Mixed off retains Product/Warehouse caches; mixed on adds Customer.
2. **F75-03 = OWNER ACCEPTED — scoped performance trade-off.** Chấp nhận giới hạn đã định lượng tại HEAD `5ed1a5b`: cold refill/oversize costs, tail latency và writer variance kể cả hai cặp chưa đạt toàn bộ tolerance trong workload 0–0.1%, và chi phí workload 1/5/10% đã công bố. Không bắt buộc tối ưu runtime để thắng mọi workload. Không gọi finding FIXED hay universal performance PASS; không loại bỏ mẫu hoặc gán nguyên nhân runner noise khi chưa chứng minh. Regression mới ngoài phạm vi đã đo vẫn cần review và disposition riêng.
3. Giữ cache default disabled, default family products, TTL 120s, budget 16 MiB, searched mode NO-GO, Employee NO-GO/DEFERRED; không auto-toggle, không mở rộng multi-Host, không thay đổi schema/runtime/defaults. Customer chỉ opt-in sau qualification và quyết định deployment riêng.
4. Không waiver correctness, security, generation freshness, bounded memory, fail-on-probe-error, races, rollback, journal/terminal/lost ACK recovery, package provenance hoặc bất kỳ executable gate nào. F75-01 là retained Warehouse writer gate, độc lập với F75-03: tại `5ed1a5b` 3/3 pairs within unchanged +20% mean/p95; giữ lịch sử FAIL và root cause unresolved, sáu diagnostics và gate không đổi. F75-02 independent SQL execution/aggregate addressed tại reviewed HEAD; giữ mandatory fail-closed aggregation.
5. PR #75 remains subject to final-HEAD independent review: Full CI 12/12, native 26/26, C3 SQL 11/11, benchmark SQL 2/2, 11 operation/36 lookup receipts, 116 blocks/48 pairs/26 raw XE, six Warehouse diagnostic blocks/6 XE, retained regression gates and exact packages. Requalify after this documentation commit; do not substitute historical evidence, relax thresholds, or automatically merge a failing PR. Main CI and A closeout remain separate after merge. B NOT REQUESTED; no production release or enablement approval. OWN-VPS-06 governs A/B/C/D.

## Reference evidence — exact reviewed HEAD, not future HEAD acceptance

[Independent review of 5ed1a5b](https://github.com/chung6a8m/MyDmsVn-Vps/pull/75#issuecomment-7375581497); [Real SQL run 47080753049](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/47080753049). At that HEAD: 12/12 CI, 11/11 SQL correctness, 26/26 native, 11 operation and 36 lookup receipts, 116/116 blocks (80 workload +36 focused), 48/48 pairs (30 workload +18 focused), 26 XE, 167,200 reads and 5,152 writes; 234/234 Windows and 61/61 Linux manifest entries independently checked. [Customer raw evidence](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/47080753049/artifacts/15706728057).

| Writes/total reads | Customer-only mean | Customer-only p95 | Customer-only p99 | Block throughput |
| --- | --- | --- | --- | --- |
| 0% | -16.5..-15.6% | -20.6..-15.9% | -15.1..-12.3% | +18.1..+19.5% |
| 0.1% | -18.6..-15.2% | -18.3..-14.1% | -39.7..-12.8% | +17.6..+22.5% |
| 1% | -16.8..-15.1% | -18.2..-7.6% | -36.9..-7.0% | +17.2..+19.7% |
| 5% | -15.7..-13.3% | +13.4..+16.7% | -7.8..+7.0% | +14.6..+17.4% |
| 10% | -12.0..-11.8% | +15.7..+18.5% | -6.2..+9.7% | +11.9..+12.1% |

| Writes/total reads | Mixed Customer mean | Mixed Customer p95 | Mixed Customer p99 | Whole-block throughput |
| --- | --- | --- | --- | --- |
| 0% | -16.2..-8.6% | -20.1..-16.5% | -18.9..+279.5% | +1.5..+9.9% |
| 0.1% | -19.2..-15.6% | -19.5..-16.4% | -68.9..-11.9% | +9.2..+14.6% |
| 1% | -15.7..-12.8% | -17.3..+6.1% | +4.4..+47.4% | +5.2..+9.0% |
| 5% | -11.5..-6.7% | +13.6..+20.3% | +0.5..+121.8% | +1.2..+6.3% |
| 10% | -7.9..-7.0% | +11.9..+20.3% | -41.3..+12.4% | +4.4..+5.1% |

Three untraced rounds per rate and scope; observed ranges are not confidence intervals. Mean and throughput improve 30/30, 21/30 meet all C1 reference limits, 10/12 at 0–0.1%. Mixed R2 0% Customer p99 4.934→18.725 ms (+279.5%); Customer-only R1 0.1% writer mean +104.0%, p95 +198.3% (two writes per block, unstable tail estimate); mixed R2 1% writer mean +61.1%, p95 +559.7%. Warm focused 6/6 within reference limits; cold mean +19.4..+24.1% at limit25 and +15.2..+31.6% at limit200; oversized +17.3..+21.7%; searched bypass -1.6..+2.4%. Allocation fell 30.6..36.7% isolated and 15.7..22.4% mixed. Example traced 0% raw Customer reads 2,000→0, replaced by 2,000 probes; category logical reads 126,000→4,000, not full request SQL. Full writer ranges, raw references and limitations are in the linked independent review. SQL2022 synthetic loopback, sequential writes before reads, not concurrent lock-latency or production telemetry; no SQL2017 B.

## Records

- [Decision register](README.md)
- [Customer qualification](../evidence/vps-cache-02c3-native-customer-candidate.md)
- [Catalog lookup cache handoff](../runbooks/catalog-lookup-cache-handoff.md)
- [Live roadmap](../roadmap/README.md)
