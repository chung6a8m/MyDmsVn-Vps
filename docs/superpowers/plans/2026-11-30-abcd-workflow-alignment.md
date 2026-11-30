# A/B/C/D workflow alignment implementation plan

> **For agentic workers:** Use superpowers:executing-plans for this documentation-only change and one independent whole-diff review. The Owner already approved implementation in an independent PR; continue without another planning approval. Current Owner scope takes precedence over historical closeout plans.

**Goal:** Make all active project entry points apply regular A, requested B and documentation-only C/D handoff with Owner-routed feedback.

**Architecture:** One authoritative Owner decision, existing live roadmap, and linked build/test/trial/handoff documentation. Preserve historical evidence and executable safeguards.

**Tech Stack:** Markdown; existing Python static/link validation; unchanged GitHub Actions.

**Spec:** [OWN-VPS-06](../../decisions/OWN-VPS-06.md), recording the Owner's approved requirements from 2026-11-30.

## Global constraints

- Documentation-only PR; no source, schema, test, workflow, package or script changes.
- A is regular; B runs only on request against published binaries and real SQL Server 2017 Developer on the Windows laptop.
- C/D consume A/B documentation; Owner collects, assesses and analyzes incidents before requests reenter A/B.
- Preserve Linux deployment target, Desktop net48, native Host net10, product contracts and honest test/CI outcomes.
- Windows protected audit and complete B packaging remain follow-up implementation. No B execution or deployment is authorized by this documentation PR.

## Review focus

Check B is not made mandatory, old physical gates cannot block ordinary A, historical evidence is not relabeled, CI-unknown is not a blanket waiver, and planned Windows/SQL2017 support is not described as verified. Retained specialized tooling must keep its actual executable contract.

## Tasks

- [x] Record OWN-VPS-06 and update decision register, AGENTS and context navigation.
- [x] Align roadmap, test/build policy, acceptance/architecture references, optional lab and C/D handoff docs; preserve historical observations and mark superseded execution instructions explicitly.
- [x] Stage Markdown, run the existing foundation guard and relevant documentation assertions, inspect normalized diff/scope/links, perform independent review and fix findings.

After validation, publish the independent PR and record exact validation and final-HEAD CI state in its description. No merge is requested; the PR itself is the publication record.

## Verification

Run `python3 scripts/verify-vps-foundation.py --report <temporary-report>` after staging linked new files; expect PASS and no broken governance links. Run the existing simulation runbook-path assertion if that runbook changes. Use `git diff --check` and confirm the changed-path list contains only Markdown. Inspect every changed/new relative link; compare historical evidence bodies and executable files to the base commit. CI results are reported as observed on the PR HEAD, never inferred from this plan.

No new test is added to mirror prose. The PR description carries verification results and review disposition; the [roadmap index](../../roadmap/README.md) remains the only live project-status file.
