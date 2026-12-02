# OWN-VPS-10 — Product lookup cache opt-in performance disposition

- **Status:** APPROVED — scoped performance trade-off (F69-PERF OWNER ACCEPTED).
- **Decision date:** 2026-12-02 (Asia/Bangkok).
- **Owner authority:** Direct approval ("Tôi đồng ý thực hiện") of the proposed disposition in section 6 of the independent final-HEAD qualification review: record F69-PERF, complete PR #69 and close out all VPS-CACHE-02A before starting VPS-CACHE-02B.
- **ID allocation:** OWN-VPS-10 is the next available decision ID; OWN-VPS-08 governs Catalog scope and OWN-VPS-09 remains the separate permission-cache disposition.

## Quyết định

1. Chấp thuận Product empty-search lookup memory cache opt-in cho một native Host, theo [OWN-VPS-08](OWN-VPS-08.md), với workload read-dominant. 0–0.1% Product writes / lookup reads là phạm vi tham chiếu đã đo, không phải production telemetry, ngưỡng hòa vốn, ngưỡng cấu hình hay ngưỡng tự bật/tắt.
2. **F69-PERF = OWNER ACCEPTED — scoped performance trade-off.** Chấp nhận giới hạn performance đã công bố: p99 dao động tại 0–0.1%, mẫu writer thưa ở 0.1%, p99 tăng tại 1%, p95 tăng tại 5–10%, mất lợi ích mean tại 10%, cold/oversize và forced-overlap contention. Không bắt buộc tối ưu thêm 02A để cache thắng mọi workload. Đây là hạn chế được chấp thuận, không phải regression đã sửa, universal performance PASS hay waiver cho regression mới ngoài phạm vi đo.
3. Giữ `MYDMSVN_CATALOG_LOOKUP_CACHE=disabled` mặc định, `products` và search disabled; không auto-toggle theo write rate. Opt-in chỉ có chủ đích theo [handoff](../runbooks/catalog-lookup-cache-handoff.md) và quyết định deployment riêng. Không đổi runtime, schema, migration, default settings hoặc mở rộng sang Warehouse/searched/multi-Host trong quyết định này.
4. Giữ nguyên toàn bộ correctness/security gates và dữ liệu evidence: committed SQL generation, G0/read/G1, waiter re-probe, fresh raw on mismatch, fail on probe error, bounded memory/cancellation, auth/session/permissions/wire boundaries, writer/journal/rollback/recovery, exact TRX, 82 benchmark blocks, XE, A1/A2 regressions và exact package provenance. Không waiver failed/skipped/empty required tests hoặc missing artifacts. Kết quả mới cần được review thực tế.
5. Cho phép merge PR #69 sau review và đủ CI/evidence/package trên final HEAD, sau đó xác minh main CI và ghi closeout VPS-CACHE-02A theo phạm vi A. VPS-CACHE-02B vẫn NOT STARTED cho đến closeout và yêu cầu triển khai tiếp theo; 02C có điều kiện; 03 deferred. [OWN-VPS-06](OWN-VPS-06.md) tiếp tục điều chỉnh A/B/C/D. B NOT REQUESTED; không phải chấp thuận production release/enablement.

## Evidence and accepted limitations

Reference reviewed HEAD [20ef045](https://github.com/chung6a8m/MyDmsVn-Vps/commit/20ef045d569a8f388437970383e80bd9724861c9); [independent review and full evidence links](https://github.com/chung6a8m/MyDmsVn-Vps/pull/69#issuecomment-7347219780), [Real SQL run 46889597171](https://github.com/chung6a8m/MyDmsVn-Vps/actions/runs/46889597171). Full CI 12/12, exact correctness 10/10, benchmark 82/82, 15/15 new timing comparisons, 52/52 XE captures (212,876 events), 88,400 reads and 2,696 writes; F69-EVID CLOSED at that HEAD. Windows 234/234 and Linux 61/61 manifest files checked independently. These are reference results at that SHA only, not automatic PASS on a later commit.

| Product writes / reads | Mean latency change | Throughput change | p95 latency change | p99 latency change |
| --- | --- | --- | --- | --- |
| 0% | -40.2% to -10.8% | +11.7% to +71.5% | -42.9% to -15.4% | -38.8% to +55.6% |
| 0.1% | -15.9% to -12.2% | +13.2% to +17.8% | -18.3% to -10.4% | -17.1% to +6.4% |
| 1% | -12.9% to -11.6% | +11.7% to +14.3% | -9.6% to -5.1% | +11.7% to +16.4% |
| 5% | -8.5% to -4.1% | +3.7% to +8.2% | +19.2% to +22.7% | +15.3% to +26.0% |
| 10% | +0.04% to +3.7% | -3.6% to +0.2% | +23.0% to +25.9% | -1.1% to +22.3% |

Three untraced paired timing rounds per rate; a separate XE pair shows Catalog logical-read reductions of 98.94%, 98.54%, 94.89%, 78.68%, 58.42% respectively. Traced retained forced-overlap 10% benchmark p95 +81.4% to +122.1%; retained cold and oversize regressions remain recorded. The two harnesses do not isolate XE overhead as a controlled causal effect. SQL2022, schema20, one sequential reader, 250 synthetic Products, four limits, independent writer outside returned pages, application-entry overlap (not SQL lock-wait attribution), loopback HTTP. Two writes/block at 0.1%; no production SLO, SQL2017 B or customer acceptance.

## Records

- [Decision register](README.md)
- [Product cache qualification evidence](../evidence/vps-cache-02a3-product-qualification.md)
- [Catalog lookup cache handoff](../runbooks/catalog-lookup-cache-handoff.md)
- [Live roadmap](../roadmap/README.md)
