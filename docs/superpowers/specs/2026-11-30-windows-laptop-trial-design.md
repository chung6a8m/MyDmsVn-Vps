# Native Windows laptop product trial design

**Authority:** OWN-VPS-06 and the Owner's 2026-11-30 instruction to merge PR #52 and implement the next step in an independent PR. This implements the already approved B contract; no new lifecycle approval or B session is requested.

## Goal and boundaries

A produces one source-pinned Windows product package. B can initialize a private profile, start, verify, stop and resume its published Desktop and native Host on the existing Windows laptop and designated SQL Server 2017 Developer database, without source checkout, SDK, Docker or WSL.

Keep Desktop net48/x86, native Host net10.0, Linux deployment support, existing API/schema/business contracts, protected WEB6 audit, TLS and restricted SQL. C/D use the package documentation and return incidents through the Owner. A/CI testing does not claim an attended B session or customer deployment.

## Implementation decisions

1. Add a Host-owned Windows protected audit sink. Select Linux/Windows explicitly in composition; unsupported systems fail closed. Preserve Linux filesystem behavior. Use framework APIs and Windows handle-based metadata/security checks, no new NuGet dependency and no legacy HTTP source links.
2. Open only preprovisioned audit objects. Require current-user ownership and restricted ACLs beneath a protected candidate root; reject reparse points, multiple hard links, unsafe paths and identity changes. Pin the traversed directories, serialize complete appends across processes, flush to disk before acknowledgment, and preserve cancellation and sanitized storage failure behavior.
3. Publish framework-dependent Host and FluentMigrator alongside Desktop and the existing net48 security administration executable. The latter is included for its interactive security commands; the launcher never invokes legacy DbUp migration.
4. Require an explicitly prepared supported schema13 trial database at Initialize. Ship both principal SQL scripts and exact fresh/upgrade/bootstrap instructions. Reusing the real migration and bootstrap commands avoids a second database provisioner. Start/Resume never migrate, reset credentials, seed data, create/drop databases or stop the shared SQL service.
5. Use an operator-supplied trusted localhost PFX and restricted encrypted SQL connection. Check both NETCore and ASP.NET Core 10 runtimes, net48 prerequisites and supported PowerShell; never require an SDK or disable certificate validation. Certificate preparation instructions use Windows tools, not SDK dev-certs.
6. Keep mutable profile state outside the package with private Windows ACLs and current-user DPAPI protection. Persist JWT/candidate identity and configuration across restarts. Verify manifest paths, inventory, lengths and hashes before consuming assets.
7. Reserve each HTTPS authority privately per user for the immutable profile/package/database identity and deployment epoch. Desktop pending operations use the user and authority, so changing database requires a distinct origin and deliberate recovery assessment. Serialize actions for each state profile with an OS mutex; Stop retains the reservation.
8. Bind process management to package identity, executable/Host DLL, owner SID, PID and start time. Refuse stale/reused/foreign processes. Desktop receives only its own origin/mode settings, not Host SQL/JWT/PFX secrets. Stop preserves SQL, audit, configuration and Desktop pending-write storage.

## Alternatives considered

- Reuse the Docker/WSL simulation: retains source/helper rebuilds and the laptop infrastructure burden, so it remains optional A tooling.
- Build a new general-purpose SQL provisioner: expands scope and duplicates existing guarded migration/security commands. This increment ships those commands and explicit preparation instructions.
- Disable audit/WEB6 or certificate verification for Windows: fails the existing product contract and is not used.

The prepared-database boundary and supplied certificate are implementation choices within the approved contract. They keep first-use preparation explicit while the regular Start/Stop/Resume path is source-free.

## Package and actions

Package: desktop/, host/, migrator/, security-admin/, sql/, docs/, config/trial.example.json, Invoke-MyDmsVnLaptopTrial.ps1, LaptopTrial.Runtime.psm1 and package-manifest.json.

A builder: scripts/package/Publish-MyDmsVnLaptopTrial.ps1. Runtime actions: Initialize (private configuration and state root), Start, Stop, Resume and Verify. No cleanup/reset command is introduced. A smoke can suppress Desktop launch or execute its existing --smoke-test; this is not GUI/business acceptance.

## Verification scope

Use real Windows A tests for audit ACLs, links, process locking, durability, cancellation, startup refusal and degraded readiness. Exercise packaging and refusal behavior using the actual PowerShell code. Build the four actual binaries on Windows, extract the package outside source and use a runtime-only dotnet installation for artifact smoke. Keep existing Linux tests/CI and immutable corpus checks.

A complete Windows plus SQL2017 trial is recorded only if actually executed. Source, runtime-only smoke, Linux SQL and attended B evidence remain distinct; B is NOT REQUESTED by this implementation task.
