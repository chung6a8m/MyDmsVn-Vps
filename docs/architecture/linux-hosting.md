# Linux VPS hosting — VPS-08 source-only merged, deployment NOT VERIFIED

**Decision:** [OWN-VPS-01](../decisions/OWN-VPS-01.md). **Implementation (source-only merged 2026-11-18):** [VPS-08 PR #27](https://github.com/chung6a8m/MyDmsVn-Vps/pull/27). **Evidence authority:** [VPS-08 ledger](../evidence/vps-08-linux-deployment.md). No server, SQL13 staging or release approval is implied by these checked-in templates.

## Reference topology

`Windows Desktop net48 -> HTTPS/JSON -> Nginx :443 (validated TLS) -> 127.0.0.1:5080 Kestrel ASP.NET Core net10 -> restricted SQL Server with verified TLS`.

- Only the explicit `MYDMSVN_VPS08_PROXY_MODE=loopback-nginx-v1` enables reverse proxy deployment. Require exact localhost binding, single trusted loopback Nginx peer, exact Host, one `X-Forwarded-Proto=https`, one client IP, private proxy token, and a fixed `KnownProxies` allowlist. Reject unknown forwarding; do not enable global forwarded-header shortcuts. Default direct HTTPS remains unchanged.
- Nginx terminates TLS, **overwrites** rather than appends client-supplied forwarding, strips unknown variants and uses a root-only proxy token include. Public Kestrel port exposure and insecure `TrustServerCertificate=True` are prohibited.
- Dedicated unprivileged systemd identity with `ProtectSystem=strict`, bounded capabilities and `LoadCredential`. The wrapper presents SQL/JWT/proxy secrets to the legacy environment parser; root and the service identity remain trusted, so do not co-host untrusted processes.
- Durable protected WEB6 audit on a pre-provisioned private `0700` directory/`0600` inode with no-follow, lock and fsync. Journal is separate from audit and must not be confused with a cryptographic tamper-evident log.
- `GET /api/v1/health` is anonymous and SQL/schema is admitted on startup, with protected-audit degraded health 503. It is **not** a continuous independent SQL readiness/Oracle probe. Deployment documentation must distinguish process liveness from independent SQL readiness/Oracle checks; any customer monitoring arrangement is a C/D environment choice, not a recurring project task.
- Release binary, SHA-bound manifest (not a digital signature), versioned root-owned release folders, atomic current symlink and binary-only rollback. No schema reverse migration.

## Deployment reference and optional historical acceptance

[OWN-VPS-06](../decisions/OWN-VPS-06.md) governs the current lifecycle. C uses this topology and the [deployment runbook](../runbooks/vps-08-linux-deployment.md) as handoff documentation. Ordinary A development and binary publication do not require provisioning a VPS lab, protected staging or an independent human operator. B is requested separately for the selected Windows laptop binaries and scenarios; it does not automatically require this Linux topology.

The historical VPS-08/VPS-09 candidate protocol covered protected SQL13 staging, GitHub Environment admission/reviewer/admin-bypass restrictions, TLS and SQL identity, real Nginx/systemd restart/process-loss, reboot, audit durability, failed deployment and compatible rollback, plus integrated Windows Desktop E2E and signed review. Its physical observations remain scoped to their recorded candidates. These are not newly satisfied by this policy; retained tooling continues to enforce its admission, signature and safety checks if explicitly invoked.

Keep the runtime protections in the reference topology. Their presence in templates is not customer deployment evidence. The [handoff guide](../runbooks/product-handoff.md) defines how the Owner assesses customer incidents and sends a concrete request back to A and/or B.

SQL Server placement, VPS provider, domain, certificate authority and production release date remain deployment-specific choices; none is silently assumed.
