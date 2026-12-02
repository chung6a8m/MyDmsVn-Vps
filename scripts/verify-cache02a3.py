"""Fail-closed validation of the isolated CACHE02A.3 qualification artifacts."""
import json
import math
import os
import pathlib
import re
import xml.etree.ElementTree as ET

root = pathlib.Path(os.environ["GITHUB_WORKSPACE"])
directory = root / "cache02a3"

PREFIX = "MyDmsVn.Server.AspNetCoreHost.Tests."
RACE_CASES = {PREFIX + "CatalogLookupCacheSqlTests." + case for case in (
    "CommittedProductChangesAreVisibleToNewLookups",
    "EmptyLookupSeesMatchingCreate",
    "LateOldFillCannotRestoreOldLookup",
    "WaiterReprobesAfterCommit",
    "RollbackLeavesWarmGenerationValidAndBlockedProbeCanCancel(cancel: False)",
    "RollbackLeavesWarmGenerationValidAndBlockedProbeCanCancel(cancel: True)",
    "WarmProbeGrantFailureDoesNotReturnCachedRows",
    "DatabaseHistoryChangeRequiresNewLookupScope",
    "SearchAndLimitsPreserveSqlCollationAndOversizeDoesNotPublish",
    "ListDetailRowVersionAndUnknownRecoveryStaySqlBacked",
)}
BENCHMARK_CASE = {PREFIX + "CatalogLookupCacheBenchmarkSqlTests.MeasureThreeRotatedNativeHttpRoundsWithActualSqlEvidence"}

def trx(name, cases):
    total = len(cases)
    tree = ET.parse(root / name)
    counters = tree.find(".//{*}Counters").attrib
    assert all(int(counters[k]) == total for k in ("total", "executed", "passed")), name
    assert int(counters["failed"]) == int(counters["notExecuted"]) == 0, name
    rows = tree.findall(".//{*}UnitTestResult")
    assert len(rows) == total and all(r.attrib["outcome"] == "Passed" for r in rows), name
    assert len({r.attrib["executionId"] for r in rows}) == total, name
    assert {r.attrib["testName"] for r in rows} == cases, name
    assert len({r.attrib["testId"] for r in rows}) == total, name
    definitions = tree.findall(".//{*}UnitTest")
    assert len(definitions) == total, name
    assert {(d.attrib["id"], d.find("{*}Execution").attrib["id"], d.attrib["name"]) for d in definitions} == {
        (r.attrib["testId"], r.attrib["executionId"], r.attrib["testName"]) for r in rows
    }, name

def value(event, typ, name):
    return event.findtext(f"{typ}[@name='{name}']/value") or ""

def category(sql):
    sql = sql.replace("[", "").replace("]", "")
    if re.search(r"\bUPDATE\s+(?:dbo\.)?Products\b", sql, re.I): return "writer"
    if "cataloglookupgeneration" in sql.lower(): return "probe"
    if re.search(r"\bFROM\s+(?:dbo\.)?Products\b", sql, re.I): return "product"
    if "webauthsessions" in sql.lower(): return "session"
    if re.search(r"\b(?:Users|UserPermissions|RolePermissions|UserRoles|Roles|SystemSecuritySettings)\b", sql, re.I): return "security"
    return "other"

seen_apps, seen_sessions = set(), set()

def check_block(schema, trial, mode):
    stem = f"schema{schema}-round{trial}-{mode}"
    row = json.loads((directory / (stem + ".json")).read_text())
    assert (row["schema"], row["round"], row["kind"], row["count"], row["expectedCount"]) == (str(schema), trial, mode, 200, 200), stem
    assert row["pooling"] and row["traceEnabled"], stem
    samples = row["samples"]
    assert len(samples) == 200 and all(math.isfinite(x) and x > 0 for x in samples), stem
    off = mode.startswith("off") or mode.endswith("-off")
    oversized = mode.startswith("oversize")
    mixed_write = mode.startswith("mixed-write")
    writes = row["writerSamples"]
    assert len(writes) == (20 if mixed_write else 0) and all(math.isfinite(x) and x > 0 for x in writes), stem
    assert row["generationAfter"] - row["generationBefore"] == len(writes), stem
    if mixed_write and not off: assert 20 <= row["raw"] <= 200, stem
    probes = 0 if off or mode == "searched" else 400 if mode.startswith("cold") or oversized else 200 + row["raw"] if mixed_write else 200
    raw = 200 if off or mode.startswith("cold") or oversized or mode == "searched" else row["raw"] if mixed_write else 0
    assert (row["probes"], row["raw"]) == (probes, raw), stem
    xe = ET.parse(directory / (stem + ".xml")).getroot()
    assert xe.attrib["application"] == row["app"] and xe.attrib["droppedEvents"] == xe.attrib["droppedBuffers"] == "0", stem
    session = xe.attrib["session"]
    assert row["app"] and session and row["app"] not in seen_apps and session not in seen_sessions, stem
    seen_apps.add(row["app"])
    seen_sessions.add(session)
    events = xe.findall(".//event")
    seq = [value(e, "action", "event_sequence") for e in events]
    assert events and all(seq) and len(set(seq)) == len(seq), stem
    stats = {}
    for e in events:
        assert e.attrib["name"] in ("rpc_completed", "sql_batch_completed"), stem
        assert value(e, "action", "client_app_name") == row["app"], stem
        assert value(e, "data", "result") == "0", stem
        kind = category(value(e, "data", "statement") or value(e, "data", "batch_text"))
        x = stats.setdefault(kind, dict(kind=kind, count=0, cpuUs=0, logicalReads=0))
        x["count"] += 1
        x["cpuUs"] += int(value(e, "data", "cpu_time") or 0)
        x["logicalReads"] += int(value(e, "data", "logical_reads") or 0)
    assert stats.get("probe", {}).get("count", 0) == probes, stem
    assert stats.get("product", {}).get("count", 0) == raw, stem
    assert stats.get("writer", {}).get("count", 0) == len(writes), stem
    assert stats == {x["kind"]: x for x in json.loads((directory / (stem + "-sql.json")).read_text())}, stem
    ordered = sorted(samples)
    return dict(schema=schema, round=trial, mode=mode, count=len(samples), meanMs=sum(samples)/len(samples),
                **{f"p{p}Ms": ordered[math.ceil(len(samples)*p/100)-1] for p in (50,95,99)},
                probes=probes, productReads=raw, sql=list(stats.values()), allocations=row["allocations"],
                heapDelta=row["heapDelta"], gc=row["gc"], writerSamples=writes,
                writerPercentiles={f"p{p}Ms": sorted(writes)[math.ceil(len(writes)*p/100)-1] for p in (50,95,99)} if writes else {})

trx("cache02a3-races.trx", RACE_CASES)
for schema in (19,20):
    trx(f"cache02a3-benchmark-{schema}.trx", BENCHMARK_CASE)
matrix = [(schema, trial, mode) for schema in (19,20) for trial in (1,2,3)
          for mode in (("off25","off200") if schema == 19 else ("off25","off200","cold25","cold200","warm25","warm200","mixed","searched","oversize200-off","oversize200-on","mixed-write-off","mixed-write-on"))]
assert len(matrix) == 42
expected_files = {f"schema{schema}-round{trial}-{mode}{suffix}"
                  for schema, trial, mode in matrix for suffix in (".json", ".xml", "-sql.json")}
assert {p.name for p in directory.iterdir() if p.name != "summary.json"} == expected_files, "raw receipt inventory"
blocks = [check_block(*case) for case in matrix]
(directory / "summary.json").write_text(json.dumps(dict(status="MEASURED_NOT_PERFORMANCE_ACCEPTED",
    checkout=os.environ["GITHUB_SHA"], reviewHead=os.environ["CACHE02_REVIEW_HEAD"],
    run=os.environ["GITHUB_RUN_ID"], attempt=os.environ["GITHUB_RUN_ATTEMPT"],
    blocks=blocks), indent=2))
print("CACHE02A3_RAW_VERIFIED: 10 races; 2 benchmark cases; 42 blocks; 8400 measured requests.")
