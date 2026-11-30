# Windows audit and source-free laptop trial implementation plan

> **For agentic workers:** Use bounded independent implementation tasks and review their integration. The Owner explicitly authorized implementation and an independent PR after merging PR #52; do not repeat the lifecycle approval.

**Goal:** Deliver the native Windows audit path and a complete source-free laptop product package.

**Architecture:** Host-owned platform-specific audit behind the existing interface; one immutable package and private persistent launcher state; existing migration/security tools for explicit database preparation.

**Tech Stack:** .NET SDK 10.0.404, Host net10.0, Desktop/security admin net48, Windows PowerShell 5.1-compatible runtime launcher, existing Python and GitHub Actions.

**Spec:** [Windows trial design](../specs/2026-11-30-windows-laptop-trial-design.md), [OWN-VPS-06](../../decisions/OWN-VPS-06.md) and the [B contract](../../runbooks/laptop-product-trial.md).

## Global constraints

- Start from merged PR #52 main de3d4982c1c5c705493aabbf55152a64a52db224 on an independent feature branch.
- Preserve Linux audit behavior, WEB6/auth/TLS/SQL permissions, schema and business/API contracts.
- B consumes binaries and declared runtimes; no source, SDK, Docker or WSL.
- Use a designated prepared schema13 nonproduction database; retain SQL data and pending operations across Stop/Resume.
- Test/CI stays in A; B remains NOT REQUESTED. Never promote skipped/unexecuted observations to PASS.
- Preserve repository encoding/EOL, frozen evidence/corpora and existing required CI.

## Review focus

- Junction/reparse/hard-link or ACL replacement must fail closed without redirecting or leaking an audit write.
- Concurrent processes must append complete unique durable records; cancellation while contended must not become storage-success.
- Tampered/extra/missing package files and unsafe paths must refuse execution.
- Reused/foreign PIDs, unexpected Host command lines and mismatched profile identities must never be terminated.
- Secrets must not reach Desktop or shared diagnostics; Stop/Resume must retain data and reject configuration/state drift.

## Task 1: Native Windows protected audit

**Files:** Host WindowsProtectedSecurityAuditSink.cs (and a focused native helper/formatter if needed), Composition/HostServiceCollectionExtensions.cs, Hosting/HostStartupChecks.cs; tests ProtectedAuditWindowsTests.cs and platform-specific compilation in the existing Host test csproj.

**Interface:** Existing ISecurityAuditSink and SecurityAuditWriter/readiness contract; current WebHostOptions audit root/path. No new package dependency.

- [ ] Write Windows tests first through existing composition; verify baseline Windows-positive cases fail at the existing Linux-only guard in hosted A CI.
- [ ] Implement handle-bound path/ACL/type/link/identity validation, cross-process lock, durable append and sanitized failure; keep Linux filesystem implementation unchanged.
- [ ] Run exact Windows test selection with nonempty executed totals and zero skips; run retained Linux audit/composition and Host suite. Inspect failures before claiming completion.

## Task 2: Product package and persistent launcher

**Files:** scripts/package/Publish-MyDmsVnLaptopTrial.ps1; scripts/laptop-trial/{Invoke-MyDmsVnLaptopTrial.ps1,LaptopTrial.Runtime.psm1,trial.example.json}; scripts/tests/Test-LaptopTrial.ps1; docs/runbooks/prepare-trial-database.md.

**Interface:** Builder accepts OutputDirectory/SourceSha and publishes all four components sequentially from the clean identified checkout. Caller-supplied prepublished directories are not admitted, so a source SHA cannot simply relabel unrelated payloads. Runtime exposes Initialize/Start/Stop/Resume/Verify with StateRoot; Initialize additionally accepts ConfigurationPath. Start/Resume may use NoDesktop for A smoke; Verify may use DesktopSmoke.

- [ ] Write behavioral manifest/configuration/refusal/state tests and observe failure before implementation.
- [ ] Implement exact inventory validation, private current-user state, child environment isolation, runtime checks, verified HTTPS startup and strict process ownership.
- [ ] Publish all four components from one source SHA and include actual migration/bootstrap/grant instructions; Start/Resume never perform database mutation.
- [ ] Run portable PowerShell tests plus Windows lifecycle/refusal tests; prove state retention and foreign-process safety.

## Task 3: CI, handoff and independent PR

**Files:** .github/workflows/windows-laptop-trial.yml; scripts/ci/Test-LaptopTrialArtifact.ps1; current roadmap, B/build/architecture handoff docs.

**Interface:** Consume Task 1's Windows test filter/counters and Task 2's actual published package. Existing workflows remain intact.

- [ ] Add hosted Windows audit tests and actual four-component package publication with exact source SHA.
- [ ] Test extracted artifacts outside source using runtime-only dotnet; execute native inventory, migrator refusal, Desktop --smoke-test and manifest refusal behavior.
- [ ] Update current docs to actual commands, delivered capability and precise remaining environmental limits.
- [ ] Run foundation/diff/runtime boundaries, review independent task scopes and whole branch, fix material findings and verify final-HEAD CI.
- [ ] Open the independent implementation PR and record validation in its body. Do not merge the new PR without a further request.

## Verification commands

- Existing foundation: python3 scripts/verify-vps-foundation.py --report <scratch report>; expected PASS.
- Host restore/test: run from src/MyDmsVn.Server.AspNetCoreHost using SDK10.0.404 and Vps04Server=true,Vps06bMediator=true, locked restore; expected applicable tests execute and pass with zero skips.
- Windows filter: FullyQualifiedName~ProtectedAuditWindowsTests; 38 cases; total/executed/passed=38 and failed/notExecuted=0.
- Launcher behavior: pwsh -NoProfile -File scripts/tests/Test-LaptopTrial.ps1; expected every named check passes.
- Artifact smoke: Windows PowerShell executes scripts/ci/Test-LaptopTrialArtifact.ps1 against extracted package and runtime-only dotnet.
- Final GitHub workflows must refer to the actual feature HEAD; protected/manual skips retain their scope.
