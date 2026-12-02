#!/usr/bin/env python3
"""Reconcile mixed workload timing/metrics with scoped raw SQL XE (not a speed gate)."""
import argparse
from collections import Counter
from datetime import datetime
import json
import math
from pathlib import Path
import statistics
import xml.etree.ElementTree as ET


BLOCKS = {"u0": (False, False), "p0": (True, False), "u1": (False, True), "p1": (True, True)}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def nonnegative(value):
    return type(value) in (int, float) and math.isfinite(value) and value >= 0


def percentile(values, p):
    return sorted(values)[math.ceil(len(values) * p) - 1]


def distribution(values):
    require(bool(values) and all(nonnegative(v) for v in values), "Invalid timing distribution")
    return {"n": len(values), "meanMs": statistics.mean(values),
            "p50Ms": percentile(values, .50), "p95Ms": percentile(values, .95),
            "p99Ms": percentile(values, .99), "maxMs": max(values)}


def time(value):
    return datetime.fromisoformat(value.replace("Z", "+00:00"))


def field(event, kind, name, child="value"):
    return event.findtext(f"{kind}[@name='{name}']/{child}")


def validate_sample(row):
    require(row["completed"] is True and nonnegative(row["elapsedMs"]), "Incomplete read")
    require(time(row["startedUtc"]) <= time(row["endedUtc"]), "Invalid read timestamps")
    stages = {}
    for event in row["stages"]:
        require(nonnegative(event["ms"]), "Invalid stage duration")
        stages.setdefault(event["name"], []).append(event["ms"])
    n = lambda name: len(stages.get(name, []))
    total = lambda name: sum(stages.get(name, []))
    outcomes = Counter(row["outcomes"])
    probes, raw = n("probe_call"), n("raw_call")
    require(raw == n("raw_open") == len(row["rawSessionIds"]), "Raw calls/open/SPID mismatch")
    require(probes == len(row["generations"]), "Probe/generation count mismatch")
    require(all(type(g) is int and g >= 0 for g in row["generations"]), "Invalid generation")
    if not row["cacheEnabled"]:
        require(raw == 1 and probes == 0 and not outcomes and n("check") == 0, "Off path changed")
        path = "off"
    else:
        require(probes == outcomes["probe"] == n("probe") == n("probe_open") == n("probe_sql"), "Probe phase counts mismatch")
        require(raw == outcomes["raw_snapshot"] == n("raw_snapshot"), "Raw metric count mismatch")
        require(n("check") == 1 and outcomes["error"] == outcomes["cancelled"] == 0, "Cached check incomplete")
        # One serial reader; no other caller uses this cache during the race.
        require(outcomes["gate_waited"] == 0, "Unexpected concurrent cache miss waiter in serial reader")
        if outcomes["hit"] == 1:
            require((probes, raw, n("gate_wait"), outcomes["miss"]) == (1, 0, 0, 0), "Warm hit protocol mismatch")
            path = "hit"
        else:
            require(outcomes["miss"] == 1 and n("gate_wait") == 1 and probes == 2, "Miss protocol mismatch")
            if outcomes["generation_changed"] == 1:
                require(raw == 2 and row["generations"][0] != row["generations"][1], "Bypass protocol mismatch")
                path = "generation-changed"
            else:
                require(raw == 1 and row["generations"][0] == row["generations"][1] and
                        sum(outcomes[k] for k in ("published", "capacity", "oversize")) == 1, "Fill protocol mismatch")
                path = "fill"
    require(total("probe_call") + total("raw_call") + total("gate_wait") <= row["elapsedMs"] + .05, "Overlapping stage timings")
    return {"round": row["round"], "index": row["index"], "cacheEnabled": row["cacheEnabled"],
            "path": path, "elapsedMs": row["elapsedMs"], "probeCalls": probes, "rawCalls": raw,
            "probeMs": total("probe_call"), "probeOpenMs": total("probe_open"), "probeSqlMs": total("probe_sql"),
            "rawMs": total("raw_call"), "rawOpenMs": total("raw_open"), "gateMs": total("gate_wait"),
            "otherMs": max(0, row["elapsedMs"] - total("probe_call") - total("raw_call") - total("gate_wait"))}


def sql_for_read(row, result, events, apps):
    # The test has exactly one sequential measured reader, app names are
    # unique per block, and CI SQL runs on the same host clock. Do not assign
    # events outside the recorded read window to it. Exact statement counts
    # independently prove the window association; ambiguous windows fail.
    lo, hi = time(row["startedUtc"]), time(row["endedUtc"])
    selected = [e for e in events if lo <= time(e.attrib["timestamp"]) <= hi]
    for family, app, statement, expected in (
        ("raw", apps[0], "FROM dbo.Users AS u", result["rawCalls"]),
        ("probe", apps[1], "FROM dbo.SecurityAuthorizationGeneration WITH (READCOMMITTEDLOCK)", result["probeCalls"]),
    ):
        matched = [e for e in selected if field(e, "action", "client_app_name") == app and
                   e.attrib["name"] in ("sql_statement_completed", "sp_statement_completed") and
                   statement.lower() in (field(e, "data", "statement") or "").lower()]
        adhoc = [e for e in matched if e.attrib["name"] == "sql_statement_completed"]
        proc = [e for e in matched if e.attrib["name"] == "sp_statement_completed"]
        require(len(adhoc) in (0, expected) and len(proc) in (0, expected) and
                (len(adhoc) == expected or len(proc) == expected),
                f"{family} XE counts mismatch at {row['round']}/{row['index']}: {len(adhoc)}/{len(proc)} expected {expected}")
        actual = adhoc if len(adhoc) == expected else proc
        if family == "raw":
            require(Counter(int(field(e, "action", "session_id")) for e in actual) == Counter(row["rawSessionIds"]),
                    "Raw XE SPIDs do not match actual opened connections")
        result[family + "SqlDurationMs"] = sum(int(field(e, "data", "duration")) for e in actual) / 1000
        result[family + "SqlCpuUs"] = sum(int(field(e, "data", "cpu_time")) for e in actual)
        result[family + "SqlLogicalReads"] = sum(int(field(e, "data", "logical_reads")) for e in actual)
        waits = Counter()
        for e in selected:
            if e.attrib["name"] == "wait_info" and field(e, "action", "client_app_name") == app:
                require(field(e, "data", "opcode") == "1", "Unexpected wait opcode")
                name = field(e, "data", "wait_type", "text")
                require(bool(name), "Missing wait type mapping")
                waits[name] += int(field(e, "data", "duration"))
        result[family + "WaitMsByType"] = dict(waits)
        result[family + "LockWaitMs"] = sum(v for k, v in waits.items() if k.startswith("LCK_M_"))
    return result


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8"))


def review_block(directory, label, pooling, diagnose):
    block = read_json(directory / f"{label}-block.json")
    require(block["label"] == label and block["pooling"] is pooling and block["diagnose"] is diagnose, "Block identity mismatch")
    require(block["completed"] is True and block["generationDelta"] == 32 and block["retries"] == 0, "Block correctness incomplete")
    require(block["rounds"] == 8 and block["permissionReadsPerRound"] == 9 and len(block["samples"]) == 8, "Incorrect workload size")
    require(len(block["elapsedMs"]) == 8, "Missing whole round timings")
    modes = {}
    for enabled in (False, True):
        readers, whole, writers = [], [], [[], [], []]
        for i, sample in enumerate(block["samples"]):
            require(sample["round"] == i and sample["cacheEnabled"] is (i % 4 >= 2) and sample["active"] is (i % 2 != 0), "Round schedule changed")
            require(len(sample["readerMs"]) == 9 and len(sample["writerMs"]) == 3, "Missing reader/writer samples")
            if sample["cacheEnabled"] == enabled:
                readers.extend(sample["readerMs"])
                whole.append(block["elapsedMs"][i])
                for j, values in enumerate(writers):
                    values.append(sample["writerMs"][j])
        modes["on" if enabled else "off"] = {"reader": distribution(readers), "wholeRound": distribution(whole),
                                                "writers": [distribution(v) for v in writers]}
    result = {"label": label, "pooling": pooling, "diagnostic": diagnose, "sourceSha": block["sourceSha"], "modes": modes}
    if diagnose:
        rows = read_json(directory / f"{label}-readers.json")
        require(len(rows) == 72, "Missing per-read traces")
        status = read_json(directory / f"{label}-xe-status.json")
        require(status == {"droppedEvents": 0, "droppedBuffers": 0, "error": None}, "XE capture incomplete")
        events = ET.parse(directory / f"{label}-xe.xml").findall("./record/event")
        require(bool(events), "Missing raw XE")
        per_read = []
        previous_end = None
        for i, row in enumerate(rows):
            require((row["round"], row["index"]) == divmod(i, 9) and
                    row["cacheEnabled"] is (row["round"] % 4 >= 2), "Duplicate or incorrect trace key")
            require(row["elapsedMs"] == block["samples"][row["round"]]["readerMs"][row["index"]], "Trace/timing mismatch")
            if previous_end is not None:
                require(previous_end <= time(row["startedUtc"]), "Overlapping sequential read windows")
            previous_end = time(row["endedUtc"])
            per_read.append(sql_for_read(row, validate_sample(row), events, (block["rawApp"], block["probeApp"])))
        (directory / f"{label}-attributed.json").write_text(json.dumps(per_read, indent=2) + "\n", encoding="utf-8")
        result["xeEvents"] = len(events)
        result["paths"] = {}
        for path in sorted({r["path"] for r in per_read}):
            values = [r for r in per_read if r["path"] == path]
            result["paths"][path] = {"n": len(values), "timing": distribution([v["elapsedMs"] for v in values]),
                "meanMsByStage": {k: statistics.mean(v[k] for v in values) for k in
                  ("probeMs", "probeOpenMs", "probeSqlMs", "rawMs", "rawOpenMs", "gateMs", "otherMs", "rawSqlDurationMs",
                   "probeSqlDurationMs", "rawLockWaitMs", "probeLockWaitMs")}}
        result["slowestOn"] = sorted((r for r in per_read if r["cacheEnabled"]), key=lambda r: r["elapsedMs"], reverse=True)[:5]
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--directory", type=Path, required=True)
    parser.add_argument("--trx", type=Path, required=True)
    args = parser.parse_args()
    args.directory.mkdir(parents=True, exist_ok=True)
    errors, reports = [], []
    try:
        root = ET.parse(args.trx)
        counters = root.find(".//{*}Counters").attrib
        require(all(counters.get(k) == v for k, v in (("total", "9"), ("executed", "9"), ("passed", "9"),
                    ("failed", "0"), ("notExecuted", "0"))), "Original SQL generation/provisioning/concurrency gate must pass 9/9")
        test = [r for r in root.findall(".//{*}UnitTestResult") if "AdminImportIndependentDmlAndPermissionReadersCommitConsistently" in r.get("testName", "")]
        require(len(test) == 1 and test[0].get("outcome") == "Passed", "Missing exact contention test PASS")
    except (ValueError, OSError, ET.ParseError, AttributeError) as exc:
        errors.append(f"TRX: {exc}")
    for label, (pooling, diagnose) in BLOCKS.items():
        try:
            reports.append(review_block(args.directory, label, pooling, diagnose))
        except (ValueError, OSError, ET.ParseError, KeyError, TypeError, AttributeError, IndexError) as exc:
            errors.append(f"{label}: {exc}")
    shas = {r["sourceSha"] for r in reports}
    if len(shas) != 1 or None in shas:
        errors.append("All blocks must identify one actual CI checkout")
    summary = {"validationPassed": not errors, "blocks": reports, "errors": errors,
               "limits": "Untraced timings are the comparison; traced timings include instrumentation. XE waits are observed non-preemptive completed worker waits, not additive wall time; zero observed waits is not proof of no waits. 36 reader samples per mode per block; not a production SLO."}
    (args.directory / "summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    for block in reports:
        print("CACHE01C_CONTENTION_BLOCK: " + json.dumps(block, separators=(",", ":")))
    print("CACHE01C_CONTENTION_VALIDATION: " + ("FAIL" if errors else "PASS") + "; " + "; ".join(errors))
    return 1 if errors else 0


if __name__ == "__main__":
    raise SystemExit(main())
