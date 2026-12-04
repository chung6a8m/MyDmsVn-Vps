# OWN-VPS-12 — Customer lookup cache opt-in performance disposition

- **Status:** APPROVED — scoped performance trade-off (F75-03 and supplemental adverse observations through reviewed `016ad6f` OWNER ACCEPTED within documented scope); final-HEAD CI, correctness, performance evidence and package review remain mandatory.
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

## Supplemental Owner decision — 2026-12-04 (Asia/Bangkok)

**APPROVED — scoped performance trade-off through reviewed HEAD `016ad6f76e42cc2a4cfcf8f02fa235fb9c21c499`.** Owner explicitly replied "Tôi chấp thuận" to the selected recommendation to supplement OWN-VPS-12, complete PR #75 merge after qualification, verify Main Full CI and close out VPS-CACHE-02C.3. See [Owner approval record](https://github.com/chung6a8m/MyDmsVn-Vps/pull/75#issuecomment-7396713787) and [independent exact-HEAD review](https://github.com/chung6a8m/MyDmsVn-Vps/pull/75#issuecomment-7396602795). The original 2026-12-03 decision and its measured reference remain historical; this is an explicit additional disposition, not an inherited or prospective waiver.

- Accept the documented Customer-specific cold refill/oversize, reader-tail and writer-variance observations through `016ad6f`, including F75-05 and the historical adverse observations retained in [C3 evidence](../evidence/vps-cache-02c3-native-customer-candidate.md). At `016ad6f`, 30/30 workload pairs improve mean and throughput, 21/30 meet all C1 reference tolerances, 9/12 at 0–0.1%, 4/6 low-rate writer pairs and 6/6 warm focused pairs meet their reference limits. Customer-only R1 0.1% writer mean/p95 +50.90/+98.52% (off 1.8063, 1.5162 ms; on 3.5859, 1.4279 ms); mixed R1 +161.75/+327.19% (off 1.5452, 1.5445 ms; on 6.6010, 1.4864 ms). Customer-only R2 0% reader p99 5.2341→8.5967 ms (+64.24%); R3 5% p99 4.9339→13.6081 ms (+175.81%). Retain historical F75-05 +207.09% reader p99 and `01ca4ee` mixed R3 writer 214.055 ms, all original samples and red results.
- No further runtime optimization required solely for these observed trade-offs. F75-03 remains OWNER ACCEPTED; F75-05 and low-rate writer observations are OWNER ACCEPTED within documented scope / regression WATCH, not FIXED, not universal PASS, not proven runner noise or root-cause resolution. Two writer samples/mode at 0.1% do not establish a stable tail estimate. New material regression outside this measured disposition requires independent review and separate disposition; no blanket waiver.
- Single native Host, exact schema22, Customer empty-search only, read-dominant reference 0–0.1% committed Customer writes / total lookup reads. Keep default disabled, default family products, TTL 120s, budget 16 MiB, searched and Employee NO-GO/DEFERRED, no auto-toggle or multi-Host expansion. No implicit migration or deployment/enablement/production approval; B NOT REQUESTED.
- Full CI 12/12 and mandatory gates were verified at `016ad6f`: Desktop numeric 37/37 + date 18/18, Warehouse and C2 writer primary 3/3 each within unchanged +20% mean/p95, diagnostics/storage, C3 native 26/26, SQL 11/11, benchmark 2/2, 11 operation/36 lookup receipts, 116 blocks/48 pairs/26 raw XE, regression and exact packages. F75-01/F70 and F75-04 qualification PASS at that HEAD, historical root causes unresolved; F75-02 addressed. No waiver of correctness, security, generation, memory, recovery, executable writer/CI or package gates. The review's limits on older regression evidence and no local runtime rerun are retained.
- Owner authorizes merge only after the new documentation HEAD independently meets the existing final-HEAD gates and any new material performance observations are disposed of. No retry for green, threshold or source changes, or automatic merge of a failing PR. Main push CI, exact-tree/package evidence and A closeout remain separate after merge.

## Records

- [Decision register](README.md)
- [Customer qualification](../evidence/vps-cache-02c3-native-customer-candidate.md)
- [Catalog lookup cache handoff](../runbooks/catalog-lookup-cache-handoff.md)
- [Live roadmap](../roadmap/README.md)
