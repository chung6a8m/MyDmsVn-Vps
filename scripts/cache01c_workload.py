#!/usr/bin/env python3
"""Strict raw-evidence validation for the read-dominant SQL qualification.

Performance is reported, not auto-approved by a timing threshold.
No diagnostic timings are pooled with uninstrumented timing comparisons.
"""
import argparse
from collections import Counter, defaultdict
import json
import math
import os
from pathlib import Path
import re
import statistics
import xml.etree.ElementTree as ET

CHECKS = 2000
ACTORS = 8
KEY_COUNT = 16
WARMUP = 32
READERS = (1, 8)
RATES = (0, 1, 10, 50)
PATHS = ("warm-hit", "cold-refill", "coalesced-hit", "generation-mismatch")
METHOD = "PermissionCacheWorkloadSqlTests.QualifyReadDominantPermissionWorkload"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def integer(value):
    return type(value) is int


def distribution(values):
    require(bool(values) and all(math.isfinite(v) and v >= 0 for v in values), "Invalid latency values")
    ordered = sorted(values)
    p = lambda q: ordered[math.ceil(q * len(ordered)) - 1]
    return {"n": len(values), "meanMs": statistics.mean(values),
            "p50Ms": p(.50), "p95Ms": p(.95), "p99Ms": p(.99), "maxMs": ordered[-1]}


def expected_cases():
    matrix = [(readers, rate) for readers in READERS for rate in RATES]
    schedule = [(r, w, 1, on) for r, w in matrix for on in (False, True)]
    schedule += [(r, w, 2, on) for r, w in reversed(matrix) for on in (True, False)]
    schedule += [(r, w, 3, True) for r, w in matrix]
    return [
        {"caseId": f"r{r:02d}-w{w:03d}-rep{rep}-{'on' if on else 'off'}",
         "executionOrdinal": i, "readers": r, "writePermille": w, "repetition": rep,
         "cacheEnabled": on, "instrumented": rep == 3}
        for i, (r, w, rep, on) in enumerate(schedule)
    ]


def validate_metadata(meta):
    require(re.fullmatch(r"[0-9a-f]{40}", meta["sourceSha"]) is not None, "Missing full CI checkout SHA")
    if os.environ.get("GITHUB_SHA"):
        require(meta["sourceSha"] == os.environ["GITHUB_SHA"], "Wrong CI checkout")
    require(re.fullmatch(r"16\.\d+\.\d+\.\d+", meta["engine"]) is not None and
            meta["compatibility"] == 160 and meta["schema"] == 19, "Wrong disposable SQL engine/schema")
    require(meta["runtimePrincipal"].lower() == "cache01_runtime", "Restricted runtime principal missing")
    require(meta["pooling"] is True and meta["rateDenominator"] == "measured_permission_checks" and
            meta["writerKind"] == "independent-role-active-autocommit", "Changed workload contract")
    require((meta["checksPerCase"], meta["actors"], meta["keyCount"], meta["warmupReads"]) ==
            (CHECKS, ACTORS, KEY_COUNT, WARMUP), "Changed fixture size")
    require(meta["readerLevels"] == list(READERS) and meta["writePermille"] == list(RATES), "Changed matrix")
    require(integer(meta["tickFrequency"]) and meta["tickFrequency"] > 0, "Invalid monotonic clock")


def classify(trace):
    require(isinstance(trace, dict) and isinstance(trace["outcomes"], list) and
            all(isinstance(x, str) for x in trace["outcomes"]), "Missing raw outcome trace")
    c = Counter(trace["outcomes"])
    generations, raw = trace["generations"], trace["rawCalls"]
    require(isinstance(generations, list) and bool(generations) and
            all(integer(g) and g >= 0 for g in generations) and generations == sorted(generations),
            "Invalid observed generations")
    require(integer(raw) and raw >= 0 and c["probe"] == len(generations) and
            c["raw_snapshot"] == raw, "Actual call count disagrees with outcome metrics")
    waited = c["gate_waited"]
    require(waited in (0, 1), "Unexpected repeated gate wait")
    if c["hit"]:
        require(c == Counter({"probe": 1, "hit": 1}) and raw == 0, "Warm hit protocol mismatch")
        return "warm-hit"
    expected = Counter({"miss": 1})
    if waited:
        expected["gate_waited"] = 1
    if c["hit_after_miss"]:
        expected.update({"probe": 1 + waited, "hit_after_miss": 1})
        require(c == expected and raw == 0 and len(set(generations)) == 1, "Coalesced hit protocol mismatch")
        return "coalesced-hit"
    if c["generation_changed"]:
        expected["generation_changed"] = 1
        if waited and raw == 1:
            # Waiter detects a different generation before any fill.
            expected.update({"probe": 2, "raw_snapshot": 1})
        else:
            expected.update({"probe": 2 + waited, "raw_snapshot": 2})
            require(not waited or generations[1] == generations[0], "Waiter missed early mismatch")
        require(c == expected and generations[0] != generations[-1], "Generation mismatch protocol changed")
        return "generation-mismatch"
    # Tiny fixture and default 16 MiB limit: capacity/oversize is unexpected.
    # Do not label such a result a successful refill or silently discard it.
    expected.update({"probe": 2 + waited, "raw_snapshot": 1, "published": 1})
    require(c == expected and len(set(generations)) == 1, "Cold refill protocol mismatch")
    return "cold-refill"


def validate_case(case, spec, meta):
    for key, value in spec.items():
        require(type(case[key]) is type(value) and case[key] == value, f"Case identity mismatch: {key}")
    require(case["sourceSha"] == meta["sourceSha"], "Cell source mismatch")
    require(case["completed"] is True and case["pooling"] is True and case["retries"] == 0,
            "Incomplete or retried case")
    require(case["checksRequested"] == CHECKS and case["warmupCompleted"] == WARMUP, "Wrong measured or warmup count")
    rate, readers = spec["writePermille"], spec["readers"]
    expected_writes = CHECKS * rate // 1000
    windows = max(1, expected_writes)
    window_size = CHECKS // windows
    begin_gen, end_gen = case["startGeneration"], case["endGeneration"]
    require(integer(begin_gen) and integer(end_gen) and begin_gen >= 0 and
            end_gen - begin_gen == expected_writes, "Generation delta does not equal committed writes")
    wall = case["wallTicks"]
    require(integer(wall) and wall > 0, "Invalid wall clock")
    samples, writes = case["samples"], case["writes"]
    require(isinstance(samples, list) and len(samples) == CHECKS and
            isinstance(writes, list) and len(writes) == expected_writes, "Wrong read/write counts")
    tick_ms = 1000 / meta["tickFrequency"]
    read_ms, write_ms = [], []
    path_ms = {p: [] for p in PATHS}
    path_counts = {p: Counter() for p in PATHS}
    pre, post, overlap, affected_post, overlap_windows = 0, 0, 0, 0, 0
    timeline = []
    previous_window_end = 0

    def interval(row):
        a, b = row["startTick"], row["endTick"]
        require(integer(a) and integer(b) and 0 <= a < b <= wall, "Invalid interval")
        return a, b

    for window in range(windows):
        start = window * window_size
        end = start + window_size
        rows = samples[start:end]
        sentinel = rows[-1]
        sentinel_start, sentinel_end = interval(sentinel)
        before = expected_writes == 0 or window % 2 == 0
        after = expected_writes == 0 or not before
        before_gen = begin_gen + (window if expected_writes else 0)
        after_gen = before_gen + (1 if expected_writes else 0)
        bounds = [interval(row) for row in rows]
        first_read = min(a for a, _ in bounds)
        require(first_read >= previous_window_end and
                sentinel_start >= max(b for _, b in bounds[:-1]), "Window ordering or sentinel barrier violated")
        previous_window_end = sentinel_end
        if expected_writes:
            writer = writes[window]
            wa, wb = interval(writer)
            require(writer["window"] == window and writer["before"] is before and writer["after"] is after and
                    type(writer["affectedRows"]) is int and writer["affectedRows"] == 1,
                    "Writer receipt mismatch")
            require(first_read <= wa and wb <= sentinel_start, "Writer not bounded by reader start and postcommit sentinel")
            write_ms.append((wb - wa) * tick_ms)
        else:
            wa = wb = None
        lanes = defaultdict(list)
        overlap_this_window = 0
        for offset, (row, (a, b)) in enumerate(zip(rows, bounds)):
            index = start + offset
            is_sentinel = offset == window_size - 1
            key_index = (window % ACTORS) * 2 if is_sentinel else index % KEY_COUNT
            lane = -1 if is_sentinel else offset % readers
            require(row["index"] == index and row["window"] == window and row["reader"] == lane and
                    row["keyIndex"] == key_index, "Duplicate/missing read or changed worker/key schedule")
            require(row["actorMatches"] is True and row["isAccountActive"] is True and row["directDecision"] is None and
                    type(row["hasRoleGrant"]) is bool, "Actor/account/direct-decision mismatch")
            affected = key_index % 2 == 0
            actual = row["hasRoleGrant"]
            if not affected:
                require(actual is False, "Default-denied key was granted")
            expected = None
            if not expected_writes:
                expected = before
                pre += 1
            elif b <= wa:
                expected = before
                pre += 1
            elif a >= wb:
                expected = after
                post += 1
                affected_post += int(affected)
            else:
                overlap += 1
                overlap_this_window += 1
            if affected and expected is not None:
                require(actual is expected, "Stale or incorrect definitive pre/postcommit grant")
            if is_sentinel:
                require(affected and actual is after and (not expected_writes or a >= wb),
                        "Postcommit sentinel did not observe exact grant")
            latency = (b - a) * tick_ms
            read_ms.append(latency)
            timeline.extend(((a, 1), (b, -1)))
            lanes[lane].append((a, b))
            if spec["instrumented"]:
                trace = row["trace"]
                path = classify(trace)
                generations = trace["generations"]
                require(all(before_gen <= g <= after_gen for g in generations), "Probe generation outside writer window")
                if expected is not None:
                    definitive_gen = after_gen if expected_writes and a >= wb else before_gen
                    require(all(g == definitive_gen for g in generations), "Probe missed committed generation")
                if affected:
                    # Even in an overlapping invocation the traced generation
                    # identifies the legal snapshot (one mutation/window only).
                    traced_state = after if expected_writes and generations[-1] == after_gen else before
                    require(actual is traced_state, "Traced path returned stale grant")
                path_ms[path].append(latency)
                path_counts[path]["probes"] += len(generations)
                path_counts[path]["rawSnapshots"] += trace["rawCalls"]
                path_counts[path]["gateWaits"] += trace["outcomes"].count("gate_waited")
            else:
                require(row["trace"] is None, "Instrumentation contaminated primary timing run")
        overlap_windows += int(overlap_this_window > 0)
        for intervals in lanes.values():
            require(all(prev[1] <= nxt[0] for prev, nxt in zip(intervals, intervals[1:])),
                    "Concurrent calls in a serial reader lane")

    active = peak = 0
    for _, delta in sorted(timeline):
        active += delta
        require(active >= 0, "Invalid reader overlap")
        peak = max(peak, active)
    require(active == 0 and 1 <= peak <= readers and (readers == 1 or peak >= 2),
            "Requested concurrent readers were not observed")
    require(pre + post + overlap == CHECKS and affected_post >= expected_writes, "Incomplete permission oracle")
    duration_ms = wall * tick_ms
    result = dict(spec, sourceSha=case["sourceSha"], checks=CHECKS, committedWrites=expected_writes,
                  startGeneration=begin_gen, endGeneration=end_gen, observedReaderPeak=peak,
                  precommitReads=pre, postcommitReads=post, overlappingReads=overlap,
                  affectedPostcommitReads=affected_post, writesWithObservedOverlap=overlap_windows,
                  wallMs=duration_ms, readsPerSecond=CHECKS * 1000 / duration_ms,
                  operationsPerSecond=(CHECKS + expected_writes) * 1000 / duration_ms,
                  reader=distribution(read_ms), writer=distribution(write_ms) if write_ms else None)
    if spec["instrumented"]:
        if rate == 0:
            require(len(path_ms["warm-hit"]) == CHECKS, "Warm steady-state did not use only freshness probes")
        result["paths"] = {
            p: {"count": len(path_ms[p]), "share": len(path_ms[p]) / CHECKS,
                "latency": distribution(path_ms[p]) if path_ms[p] else None,
                "probes": path_counts[p]["probes"], "rawSnapshots": path_counts[p]["rawSnapshots"],
                "gateWaits": path_counts[p]["gateWaits"]}
            for p in PATHS
        }
        require(sum(x["count"] for x in result["paths"].values()) == CHECKS, "Missing outcome classification")
    return result


def validate_trx(path):
    root = ET.parse(path)
    c = root.find(".//{*}Counters")
    require(c is not None and all(c.attrib.get(k) == v for k, v in
            (("total", "1"), ("executed", "1"), ("passed", "1"), ("failed", "0"), ("notExecuted", "0"))),
            "Qualification requires exact 1/1 executed PASS with no skip")
    tests = root.findall(".//{*}UnitTestResult")
    require(len(tests) == 1 and tests[0].get("testName", "").endswith(METHOD) and
            tests[0].get("outcome") == "Passed", "Missing exact qualification test identity")


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8"))


def comparison_reports(results):
    pairs = {}
    for row in results:
        if not row["instrumented"]:
            pairs.setdefault((row["readers"], row["writePermille"], row["repetition"]), {})[row["cacheEnabled"]] = row
    comparisons = []
    for (readers, rate, rep), pair in sorted(pairs.items()):
        if set(pair) != {False, True}:
            continue
        off, on = pair[False], pair[True]
        def change(before, after):
            return (after / before - 1) * 100
        comparisons.append({
            "readers": readers, "writePermille": rate, "repetition": rep,
            "offCase": off["caseId"], "onCase": on["caseId"],
            "offReader": off["reader"], "onReader": on["reader"],
            "offReadsPerSecond": off["readsPerSecond"], "onReadsPerSecond": on["readsPerSecond"],
            "meanChangePercent": change(off["reader"]["meanMs"], on["reader"]["meanMs"]),
            "p95ChangePercent": change(off["reader"]["p95Ms"], on["reader"]["p95Ms"]),
            "p99ChangePercent": change(off["reader"]["p99Ms"], on["reader"]["p99Ms"]),
            "throughputChangePercent": change(off["readsPerSecond"], on["readsPerSecond"]),
            "writerMeanChangePercent": (change(off["writer"]["meanMs"], on["writer"]["meanMs"])
                                        if off["writer"] and on["writer"] else None),
        })
    tradeoffs = []
    for readers in READERS:
        for rate in RATES:
            rows = [x for x in comparisons if x["readers"] == readers and x["writePermille"] == rate]
            if len(rows) != 2:
                continue
            tradeoffs.append({"readers": readers, "writePermille": rate,
                "bothRepetitionsMeanAndThroughputImproved": all(x["meanChangePercent"] < 0 and x["throughputChangePercent"] > 0 for x in rows),
                "bothRepetitionsP95Improved": all(x["p95ChangePercent"] < 0 for x in rows),
                "bothRepetitionsP99Improved": all(x["p99ChangePercent"] < 0 for x in rows)})
    return comparisons, tradeoffs


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--directory", type=Path, required=True)
    parser.add_argument("--trx", type=Path, required=True)
    args = parser.parse_args()
    args.directory.mkdir(parents=True, exist_ok=True)
    errors, results = [], []
    failures = (ValueError, OSError, ET.ParseError, KeyError, TypeError, AttributeError, IndexError)
    try:
        validate_trx(args.trx)
    except failures as exc:
        errors.append(f"TRX: {exc}")
    meta = None
    try:
        candidate = read_json(args.directory / "metadata.json")
        validate_metadata(candidate)
        meta = candidate
    except failures as exc:
        errors.append(f"metadata: {exc}")
    specs = expected_cases()
    expected_files = {s["caseId"] + ".json" for s in specs}
    actual_files = {p.name for p in args.directory.glob("*.json")} - {"metadata.json", "summary.json"}
    for filename in sorted(expected_files - actual_files):
        errors.append(f"Missing cell: {filename}")
    for filename in sorted(actual_files - expected_files):
        errors.append(f"Unexpected cell: {filename}")
    if meta is not None:
        for spec in specs:
            case_id = spec["caseId"]
            if case_id + ".json" not in actual_files:
                continue
            try:
                result = validate_case(read_json(args.directory / (case_id + ".json")), spec, meta)
                if results and result["executionOrdinal"] == results[-1]["executionOrdinal"] + 1:
                    require(result["startGeneration"] == results[-1]["endGeneration"], "Unexpected mutation between cases")
                results.append(result)
            except failures as exc:
                errors.append(f"{case_id}: {exc}")
    comparisons, tradeoffs = comparison_reports(results)
    summary = {
        "validationPassed": not errors and len(results) == 40 and len(comparisons) == 16,
        "metadata": meta, "expectedCases": len(specs), "completeCases": len(results),
        "measuredChecks": sum(r["checks"] for r in results),
        "committedWrites": sum(r["committedWrites"] for r in results),
        "cases": results, "comparisons": comparisons, "observedTradeoffs": tradeoffs, "errors": errors,
        "limits": ("Synthetic pooled closed-loop store-only workload; rates are writes per measured permission checks. "
                   "One synthetic role and 16 keys, one writer, no customer telemetry or HTTP/session timing. "
                   "Primary timings have no trace listener; diagnostic outcomes/timings are separate. "
                   "Overlap means invocation intervals intersect, not proof of a SQL lock wait. "
                   "No interpolated break-even or production SLO; latency/throughput changes inform explicit review.")
    }
    (args.directory / "summary.json").write_text(json.dumps(summary, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    for row in comparisons:
        print("CACHE01C_WORKLOAD_COMPARISON: " + json.dumps(row, separators=(",", ":")))
    for row in tradeoffs:
        print("CACHE01C_WORKLOAD_TRADEOFF: " + json.dumps(row, separators=(",", ":")))
    print("CACHE01C_WORKLOAD_VALIDATION: " + ("PASS" if summary["validationPassed"] else "FAIL") +
          f"; {len(results)}/40 cases; {len(comparisons)}/16 comparisons; " + "; ".join(errors))
    return 0 if summary["validationPassed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
