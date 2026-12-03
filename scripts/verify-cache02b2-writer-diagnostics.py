"""F75-01: verify separate committed Warehouse writer attribution, never waive F70."""
import json
import math
import re
import statistics
import xml.etree.ElementTree as ET
from pathlib import Path

FOLDER = "cache02b2-writer-diagnostics"
FINGERPRINT = {
    20: "C354F865C61A1DD1521AE94CD0DAC94D076BEF405904168ED70178ACB1FA1AC6",
    21: "306D35438763717A5DBD66FCC1304E184B736B72CC03505F4BB4D773D12C03A9",
}
WARMUP, COUNT = 50, 100


def require(condition, message):
    if not condition:
        raise ValueError(message)


def integer(x):
    return type(x) is int and x >= 0


def stats(values):
    require(len(values) == COUNT and all(math.isfinite(v) and v >= 0 for v in values), "invalid phase samples")
    values = sorted(values)
    return {"mean": statistics.mean(values), "p50": values[math.ceil(.5 * len(values)) - 1],
            "p95": values[math.ceil(.95 * len(values)) - 1], "p99": values[math.ceil(.99 * len(values)) - 1]}


def phase_stats(receipt):
    f = receipt["tickFrequency"]
    require(integer(f) and f > 0, "invalid stopwatch frequency")
    rows = receipt["samples"]
    require(len(rows) == WARMUP + COUNT, "missing diagnostic samples")
    phases = {k: [] for k in ("beginAndSetup", "execute", "commit", "total")}
    previous = -1
    for i, row in enumerate(rows, -WARMUP):
        ticks = [row[k] for k in ("beginTicks", "executeTicks", "commitTicks", "endTicks")]
        require(row["index"] == i and all(integer(x) for x in ticks)
                and previous <= ticks[0] <= ticks[1] <= ticks[2] < ticks[3], "sample identity/chronology")
        previous = ticks[3]
        if i >= 0:
            for name, delta in zip(phases, (ticks[1]-ticks[0], ticks[2]-ticks[1],
                                            ticks[3]-ticks[2], ticks[3]-ticks[0])):
                phases[name].append(delta * 1000 / f)
    return {k: stats(v) for k, v in phases.items()}


def wait_deltas(before, after):
    def read(rows):
        result = {}
        for row in rows:
            key = row["type"]
            v = tuple(row[k] for k in ("tasks", "waitMs", "signalMs"))
            require(isinstance(key, str) and key and key not in result and all(integer(x) for x in v)
                    and v[2] <= v[1], "invalid wait snapshot")
            result[key] = v
        return result
    a, b = read(before), read(after)
    require(a.keys() <= b.keys(), "session wait counters disappeared")
    deltas = {}
    for key, values in b.items():
        delta = tuple(x-y for x, y in zip(values, a.get(key, (0, 0, 0))))
        require(all(integer(x) for x in delta) and delta[2] <= delta[1], "session wait counters reset")
        deltas[key] = dict(zip(("tasks", "waitMs", "signalMs"), delta))
    return deltas


def verify_trace(path, receipt):
    root = ET.parse(path).getroot()
    require(root.get("application") == receipt["application"]
            and root.get("droppedEvents") == root.get("droppedBuffers") == "0", "XE identity/drops")
    events = root.findall(".//event")
    def value(e, kind, name):
        return e.findtext(f"{kind}[@name='{name}']/value") or ""
    seq = [value(e, "action", "event_sequence") for e in events]
    require(events and all(x.isdigit() for x in seq) and len(seq) == len(set(seq)), "XE event identity")
    require(all(value(e, "action", "client_app_name") == receipt["application"]
                and value(e, "action", "session_id") == str(receipt["spid"]) for e in events), "XE attribution")
    def sql(e):
        return value(e, "data", "statement").replace("[", "").replace("]", "")
    rpc = [e for e in events if e.get("name") == "rpc_completed"
           and re.search(r"\bUPDATE\s+dbo\.Warehouses\s+SET\s+Name\s*=", sql(e), re.I)]
    marker = [e for e in events if e.get("name") == "sp_statement_completed"
              and re.search(r"\bUPDATE\s+dbo\.CatalogLookupGeneration\b[\s\S]*Family\s*=\s*'warehouses'", sql(e), re.I)]
    require(len(rpc) == WARMUP + COUNT, "missing committed diagnostic RPCs")
    require(len(marker) == (WARMUP + COUNT if receipt["schema"] == 21 else 0)
            and all(value(e, "data", "row_count") == "1" for e in marker), "wrong marker statement work")
    def work(items):
        result = {}
        for k in ("duration", "cpu_time", "logical_reads", "writes"):
            values = [value(e, "data", k) for e in items]
            require(all(v.isdigit() for v in values), f"missing SQL work {k}")
            result[k] = sum(map(int, values))
        return result
    # Inclusive RPC and nested marker work are NOT additive.
    return {"events": len(events), "updateRpc": len(rpc), "nestedMarkerStatements": len(marker),
            "inclusiveRpcWork": work(rpc), "nestedMarkerWork": work(marker)}


def validate_block(folder, r, schema):
    name = f"r{r}-schema{schema}"
    d = json.loads((folder / f"{name}.json").read_text(encoding="utf-8"))
    require(d["round"] == r and d["schema"] == schema and d["complete"] is True
            and d["warmup"] == WARMUP and d["count"] == COUNT, "diagnostic block identity")
    require(d["fingerprint"] == FINGERPRINT[schema] and isinstance(d["engine"], str) and d["engine"].startswith("16."),
            "wrong schema/engine")
    require(integer(d["spid"]) and d["spid"] > 0 and re.fullmatch(r"cache02_[0-9a-f]{32}_writer", d["application"]),
            "wrong SQL session")
    require(integer(d["productBefore"]) and d["productBefore"] == d["productAfter"], "Product generation changed")
    g0, g1 = d["generationBefore"], d["generationAfter"]
    require((integer(g0) and g1 == g0 + WARMUP + COUNT) if schema == 21 else (g0 == g1 == -1), "Warehouse generation")
    phases = phase_stats(d)
    waits = wait_deltas(d["waitsBefore"], d["waitsAfter"])
    trace = verify_trace(folder / name / "writer-events.xml", d)
    return {"round": r, "schema": schema, "engine": d["engine"], "application": d["application"],
            "measuredPhaseMs": phases, "sessionWaitDeltas": waits, "traceIncludingWarmup": trace}


def verify(root):
    root = Path(root)
    trx = ET.parse(root / (FOLDER + ".trx")).getroot()
    c = trx.find(".//{*}Counters")
    results = trx.findall(".//{*}UnitTestResult")
    require(c is not None and all(c.get(k) == v for k, v in
            {"total": "1", "executed": "1", "passed": "1", "failed": "0", "notExecuted": "0"}.items())
            and len(results) == 1 and results[0].get("outcome") == "Passed"
            and "AttributeCommittedWarehouseUpdatesWithoutReplacingPrimaryGate" in results[0].get("testName", ""),
            "missing or failing diagnostic TRX")
    folder = root / FOLDER
    names = {f"r{r}-schema{s}" for r in range(1, 4) for s in (20, 21)}
    require({p.stem for p in folder.glob("r*.json")} == names
            and {p.parent.name for p in folder.glob("*/writer-events.xml")} == names,
            "incomplete/extra diagnostic inventory")
    blocks = [validate_block(folder, r, s) for r in range(1, 4) for s in (20, 21)]
    require(len({d["application"] for d in blocks}) == 6 and len({d["engine"] for d in blocks}) == 1, "mixed trace identity")
    result = {"scope": "separate traced attribution; not primary untraced timing",
              "warmupWrites": 6 * WARMUP, "measuredWrites": 6 * COUNT, "rawXe": 6,
              "blocks": blocks, "disposition": "DIAGNOSTIC_ONLY_NO_F70_WAIVER"}
    (folder / "summary.json").write_text(json.dumps(result, indent=2), encoding="utf-8")
    print("PASS F75-01 attribution receipts: 6 blocks, 600 measured + 300 warmup commits, 6 XE; F70 unchanged")


if __name__ == "__main__":
    verify(Path.cwd())
