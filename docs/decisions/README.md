# Owner decision register — MyDmsVn-Vps

Initial decision date: **2026-11-16**. These are explicit Owner choices recorded independently in this repository. OWN-VPS-06 records the approved A/B/C/D workflow from 2026-11-30; OWN-VPS-07 records the single-Host permissions-cache scope selected on 2026-12-01. OWN-VPS-08 records the approved single-Host Catalog lookup sequence and defers multi-Host caching. OWN-VPS-09 records the Owner-approved, scoped permissions-cache performance trade-off on 2026-12-02. Earlier decisions retain their product direction and historical approval scope.

| ID | Status | Decision | Record |
| --- | --- | --- | --- |
| OWN-VPS-01 | APPROVED | Linux VPS deployment for HTTP host | [OWN-VPS-01](OWN-VPS-01.md) |
| OWN-VPS-02 | APPROVED | SQL Server; both existing and fresh database paths | [OWN-VPS-02](OWN-VPS-02.md) |
| OWN-VPS-03 | APPROVED | Keep only Desktop net48 | [OWN-VPS-03](OWN-VPS-03.md) |
| OWN-VPS-04 | APPROVED — historical scoped protocol | Single-Owner VPS-08/VPS-09 candidate process; ordinary A/B workflow now governed by OWN-VPS-06 | [OWN-VPS-04](OWN-VPS-04.md) |
| OWN-VPS-05 | APPROVED | Native ASP.NET Core Host on .NET 10 with existing HTTP contract compatibility and coordinated Desktop net48 updates | [OWN-VPS-05](OWN-VPS-05.md) |
| OWN-VPS-06 | APPROVED | Frequent A development, on-demand binary B trial, C/D documentation handoff and Owner-routed feedback | [OWN-VPS-06](OWN-VPS-06.md) |
| OWN-VPS-07 | APPROVED SCOPE | VPS-CACHE-01 permissions check memory cache for a single Host; roadmap/design recording, no multi-Host scope | [OWN-VPS-07](OWN-VPS-07.md) |
| OWN-VPS-08 | APPROVED SCOPE | VPS-CACHE-02 single-Host Catalog lookups: Product, Warehouse, evidence-based Customer/Employee; VPS-CACHE-03 deferred | [OWN-VPS-08](OWN-VPS-08.md) |
| OWN-VPS-09 | APPROVED — scoped performance trade-off | VPS-CACHE-01C opt-in read-dominant single-Host permission cache; F66-PERF OWNER ACCEPTED; default disabled; all correctness and final-HEAD gates retained | [OWN-VPS-09](OWN-VPS-09.md) |

OWN-VPS-01..03 and OWN-VPS-05 retain the approved product/runtime direction and contract constraints. OWN-VPS-04 granted a narrow candidate exception, not runtime or production approval. OWN-VPS-06 prospectively replaces conflicting lifecycle, role and physical-closeout obligations for ordinary A/B work; it preserves historical results and the actual contracts of retained specialized tooling. OWN-VPS-07 selects permissions check as the scope of VPS-CACHE-01 for one Host. OWN-VPS-08 adds the scoped VPS-CACHE-02 Catalog lookup roadmap and keeps VPS-CACHE-03 deferred; both cache plans record design without claiming runtime implementation. OWN-VPS-09 is a narrow performance disposition for VPS-CACHE-01C, not a correctness waiver, enable-by-default decision or change to OWN-VPS-08. Approval of documentation is not evidence of an unexecuted implementation, B session or customer deployment. Applicable A tests/CI and honest failure reporting remain required. The [roadmap](../roadmap/README.md) tracks current execution; any later change to Owner direction must record its rationale, date and explicit authority.
