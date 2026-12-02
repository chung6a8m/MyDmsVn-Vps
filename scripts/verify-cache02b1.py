"""Strict B1 screening evidence; NO-GO is an allowed measured result, not a failed test."""
import json
import math
import os
from pathlib import Path
import statistics
import xml.etree.ElementTree as ET

N = 200
FAMILIES = ("products", "warehouses")
PATTERNS = ("empty", "repeated", "unique", "mixed")
MODES = ("baseline-off", "candidate-off", "candidate-on")

def search(pattern, i):
    repeated = ("B2-", "B2-001", "literal%_[", "not-found")
    if pattern == "empty":
        return None
    if pattern == "repeated":
        return repeated[i % 4]
    if pattern == "unique":
        return f"B2-{i+1:03}"
    return f"B2-{i//4+2:03}" if i % 4 == 3 else repeated[(i//4) % 4]

def percentile(values, q):
    return sorted(values)[math.ceil(q * len(values))-1]

def validate_block(row, family, pattern, mode, round_no):
    assert (row["family"], row["pattern"], row["mode"], row["round"]) == (family, pattern, mode, round_no)
    assert row["count"] == row["expectedCount"] == len(row["samples"]) == N
    assert row["limit"] == 25 and row["pooling"] is True and row["traceEnabled"] is False
    assert row["tickFrequency"] > 0 and row["end"] > row["start"]
    assert row["allocations"] >= 0 and len(row["gc"]) == 3 and all(x >= 0 for x in row["gc"])
    seen, prior, durations = set(), row["start"], []
    sums = [0, 0, 0]
    enabled = mode == "candidate-on"
    for i, sample in enumerate(row["samples"]):
        term = search(pattern, i)
        assert sample["index"] == i and sample["search"] == term
        assert 0 <= sample["rows"] <= 25
        assert prior <= sample["start"] < sample["end"] <= row["end"]
        prior = sample["end"]
        first = term not in seen
        seen.add(term)
        expected = (2 if first else 1, int(first), int(first)) if enabled else (0, 1, 0)
        actual = tuple(sample[k] for k in ("probe", "raw", "published"))
        assert actual == expected, (family, pattern, mode, i, actual, expected)
        sums = [a+b for a,b in zip(sums, actual)]
        durations.append((sample["end"]-sample["start"])*1000/row["tickFrequency"])
    assert sums == [row[k] for k in ("probes", "raw", "published")]
    return {"mean": statistics.mean(durations), "p95": percentile(durations,.95),
            "p99": percentile(durations,.99), "throughput": N*row["tickFrequency"]/(row["end"]-row["start"]),
            "allocations": row["allocations"], "heapDelta": row["heapDelta"], "raw": row["raw"], "probe": row["probes"]}

def main():
    directory = Path("cache02b1")
    trx = ET.parse("cache02b1.trx")
    c = trx.find(".//{*}Counters").attrib
    assert c["total"] == c["executed"] == c["passed"] == "1" and c["failed"] == c["notExecuted"] == "0"
    results = trx.findall(".//{*}UnitTestResult")
    assert len(results) == 1 and "ScreenWarehouseAndSearchedLookupOnDisposableSql" in results[0].attrib["testName"]
    rows, order, apps, writer, inventory = {}, [], set(), {}, set()
    for round_no in range(1,4):
        for family in FAMILIES:
            for pattern in PATTERNS:
                for mode in MODES:
                    name = f"r{round_no}-{family}-{pattern}-{mode}.json"
                    inventory.add(name)
                    row = json.loads((directory/name).read_text())
                    assert row["app"].startswith("cache02b1_") and row["app"] not in apps
                    apps.add(row["app"])
                    order.append((row["order"], round_no, family, pattern, mode))
                    rows[round_no,family,pattern,mode] = validate_block(row,family,pattern,mode,round_no)
        for mode in MODES[:2]:
            name = f"r{round_no}-writer-{mode}.json"
            inventory.add(name)
            row = json.loads((directory/name).read_text())
            assert row["mode"] == mode and row["round"] == round_no
            assert len(row["samples"]) == 20 and all(math.isfinite(x) and x > 0 for x in row["samples"])
            assert row["after"] == (row["before"]+20 if mode == "candidate-off" else -1)
            assert row["before"] >= 0 if mode == "candidate-off" else row["before"] == -1
            writer[round_no,mode] = {"mean": statistics.mean(row["samples"]), "p95": percentile(row["samples"],.95)}
    assert {x.name for x in directory.glob("r*.json")} == inventory
    schedule = []
    for phase in ("baseline", "candidate"):
        for round_no in range(1,4):
            for family in FAMILIES:
                for pattern in PATTERNS[round_no-1:]+PATTERNS[:round_no-1]:
                    modes = ("baseline-off",) if phase == "baseline" else (
                        ("candidate-on","candidate-off") if (round_no+PATTERNS.index(pattern))%2==0 else ("candidate-off","candidate-on"))
                    schedule.extend((round_no,family,pattern,mode) for mode in modes)
    assert sorted(order) == [(i,*x) for i,x in enumerate(schedule,1)]
    comparisons = []
    for round_no in range(1,4):
        for family in FAMILIES:
            for pattern in PATTERNS:
                baseline, off, on = (rows[round_no,family,pattern,m] for m in MODES)
                comparisons.append({"round":round_no,"family":family,"pattern":pattern,"baseline":baseline,"off":off,"on":on,
                    "meanRatio":on["mean"]/off["mean"],"p95Ratio":on["p95"]/off["p95"],
                    "p99Ratio":on["p99"]/off["p99"],"throughputRatio":on["throughput"]/off["throughput"],
                    "allocationRatio":on["allocations"]/max(1,off["allocations"])})
    # Pinned conservative screening tolerances: all three repeated AND mixed
    # rounds improve mean >=10%, and no searched pattern has >20% p95,
    # >50% p99 or >25% allocation regression. Unique need not improve.
    # Warehouse writer overhead is evaluated against schema20 baseline.
    writers = [{"round":i,"baseline":writer[i,"baseline-off"],"candidate":writer[i,"candidate-off"],
                "meanRatio":writer[i,"candidate-off"]["mean"]/writer[i,"baseline-off"]["mean"],
                "p95Ratio":writer[i,"candidate-off"]["p95"]/writer[i,"baseline-off"]["p95"]} for i in range(1,4)]
    decisions = {}
    for family in FAMILIES:
        selected = [x for x in comparisons if x["family"]==family and x["pattern"]!="empty"]
        failures = []
        for x in selected:
            if x["pattern"] in ("repeated","mixed") and x["meanRatio"] > .9:
                failures.append([x["round"],x["pattern"],"mean benefit"])
            if x["p95Ratio"]>1.2 or x["p99Ratio"]>1.5 or x["allocationRatio"]>1.25:
                failures.append([x["round"],x["pattern"],"tail/allocation tolerance"])
        if family == "warehouses" and any(x["meanRatio"]>1.2 or x["p95Ratio"]>1.2 for x in writers):
            failures.append(["warehouse writer tolerance"])
        decisions[family] = {"disposition":"PROVISIONAL_NO_GO" if failures else "PROVISIONAL_GO", "reasons":failures}
    summary = {"reviewHead":os.environ["CACHE02_REVIEW_HEAD"], "checkout":os.environ["GITHUB_SHA"],
               "blocks":72,"reads":72*N,"writerSamples":120,"comparisons":comparisons,"writers":writers,
               "searchedMode":decisions,"scope":"synthetic sequential screening; not final qualification"}
    (directory/"summary.json").write_text(json.dumps(summary,indent=2))
    print(json.dumps({"blocks":72,"reads":72*N,"searchedMode":decisions}))

if __name__ == "__main__":
    main()
