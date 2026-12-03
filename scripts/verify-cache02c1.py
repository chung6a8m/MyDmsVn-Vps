"""Strict C1 screening evidence; NO-GO is an allowed measured result, not a failed test."""
import hashlib
import json
import math
import os
from pathlib import Path
import statistics
import xml.etree.ElementTree as ET

N = 200
FAMILIES = ("customers", "employees")
PATTERNS = ("empty", "repeated", "unique", "mixed")
MODES = ("baseline-off", "candidate-off", "candidate-on")

def search(pattern, i):
    repeated = ("C2-", "C2-001", "literal%_[", "not-found")
    if pattern == "empty":
        return None
    if pattern == "repeated":
        return repeated[i % 4]
    if pattern == "unique":
        return f"C2-{i+1:03}"
    return f"C2-{i//4+2:03}" if i % 4 == 3 else repeated[(i//4) % 4]

def percentile(values, q):
    return sorted(values)[math.ceil(q * len(values))-1]

def expected_rows(fixture, term):
    return [r for r in fixture if r["isActive"] and
            (term is None or term in r["code"] or term in r["name"])][:25]

def fingerprint(rows):
    return hashlib.sha256("".join(f'{r["id"]}\t{r["code"]}\t{r["name"]}\t{int(r["isActive"])}\n'
                                    for r in rows).encode("utf-8")).hexdigest()

def accounted(rows, term):
    # Fixed synthetic ASCII fixture; UTF-16 length equals len().
    return 384 + 2*len(term or "") + sum(136 + 2*(len(r["code"])+len(r["name"])) for r in rows)

def validate_fixture(fixture, family):
    n = 500 if family == "customers" else 40
    singular = "Customer" if family == "customers" else "Employee"
    assert len(fixture) == n
    assert len({r["id"] for r in fixture}) == n
    for i, r in enumerate(fixture, 1):
        assert type(r["id"]) is int and r["id"] > 0
        assert r["code"] == f"C2-{i:03}"
        assert r["name"] == ("literal%_[" if i == 1 else f"{singular} {i}")
        assert r["isActive"] is (i % 10 != 0)

def validate_block(row, family, pattern, mode, round_no, fixture):
    assert (row["family"], row["pattern"], row["mode"], row["round"]) == (family, pattern, mode, round_no)
    assert row["count"] == row["expectedCount"] == len(row["samples"]) == N
    assert row["limit"] == 25 and row["pooling"] is True and row["traceEnabled"] is False
    assert row["tickFrequency"] > 0 and row["end"] > row["start"]
    assert row["allocations"] >= 0 and len(row["gc"]) == 3 and all(x >= 0 for x in row["gc"])
    assert row["generationBefore"] == row["generationAfter"]
    generation = row["generationBefore"]
    assert generation["products"] >= 0 and generation["warehouses"] >= 0
    expected_generation = -1 if mode == "baseline-off" else 101*(round_no-1)
    assert generation["customers"] == generation["employees"] == expected_generation
    seen, prior, durations = set(), row["start"], []
    sums = [0, 0, 0, 0]
    enabled = mode == "candidate-on"
    for i, sample in enumerate(row["samples"]):
        term = search(pattern, i)
        assert sample["index"] == i and sample["search"] == term
        expected_result = expected_rows(fixture, term)
        assert sample["rows"] == len(expected_result)
        assert sample["responseSha256"] == fingerprint(expected_result)
        assert prior <= sample["start"] < sample["end"] <= row["end"]
        prior = sample["end"]
        first = term not in seen
        seen.add(term)
        size = accounted(expected_result, term) if enabled and first else 0
        assert size <= 65536
        expected = (2 if first else 1, int(first), int(first), size) if enabled else (0, 1, 0, 0)
        actual = tuple(sample[k] for k in ("probe", "raw", "published", "accountedBytes"))
        assert actual == expected, (family, pattern, mode, i, actual, expected)
        sums = [a+b for a,b in zip(sums, actual)]
        durations.append((sample["end"]-sample["start"])*1000/row["tickFrequency"])
    assert sums == [row[k] for k in ("probes", "raw", "published", "accountedBytes")]
    warmup_bytes = sum(accounted([], f"c1-unmeasured-warmup-{i}") for i in range(5)) if enabled else 0
    assert row["warmupAccountedBytes"] == warmup_bytes
    assert warmup_bytes + row["accountedBytes"] <= 16*1024*1024
    return {"mean": statistics.mean(durations), "p95": percentile(durations,.95),
            "p99": percentile(durations,.99), "throughput": N*row["tickFrequency"]/(row["end"]-row["start"]),
            "allocations": row["allocations"], "heapDelta": row["heapDelta"], "raw": row["raw"], "probe": row["probes"],
            "accountedBytes": row["accountedBytes"]}

def disposition(comparisons, writers):
    # Pinned before running SQL: benefit and tolerances evaluated independently
    # by family and mode. A writer regression bars both modes for that family.
    decisions = {}
    for family in FAMILIES:
        family_rows = [x for x in comparisons if x["family"] == family]
        family_writers = [x for x in writers if x["family"] == family]
        assert len(family_rows) == 12 and len(family_writers) == 3
        writer_failed = any(x["meanRatio"] > 1.2 or x["p95Ratio"] > 1.2 for x in family_writers)
        decisions[family] = {}
        for mode in ("empty","searched"):
            failures = []
            selected = [x for x in family_rows if (x["pattern"] == "empty") == (mode == "empty")]
            for x in selected:
                if x["pattern"] != "unique" and x["meanRatio"] > .9:
                    failures.append([x["round"],x["pattern"],"mean benefit"])
                if x["p95Ratio"] > 1.2 or x["p99Ratio"] > 1.5 or x["allocationRatio"] > 1.25:
                    failures.append([x["round"],x["pattern"],"tail/allocation tolerance"])
            if writer_failed:
                failures.append(["writer tolerance"])
            decisions[family][mode] = {"disposition":"PROVISIONAL_NO_GO" if failures else "PROVISIONAL_GO","reasons":failures}
    return decisions

def main():
    directory = Path("cache02c1")
    trx = ET.parse("cache02c1.trx")
    c = trx.find(".//{*}Counters").attrib
    assert c["total"] == c["executed"] == c["passed"] == "1" and c["failed"] == c["notExecuted"] == "0"
    results = trx.findall(".//{*}UnitTestResult")
    assert len(results) == 1 and "ScreenCustomerAndEmployeeOnDisposableSql" in results[0].attrib["testName"]
    assert results[0].attrib["outcome"] == "Passed"
    fixture = json.loads((directory/"fixture.json").read_text())
    final = json.loads((directory/"final.json").read_text())
    assert fixture["schema"] == 21 and fixture["engine"].startswith("16.")
    assert fixture["collation"] == "SQL_Latin1_General_CP1_CI_AS"
    assert (fixture["ttlSeconds"],fixture["sizeBytes"],fixture["entryCap"],fixture["stripes"]) == (120,16*1024*1024,65536,64)
    initial = fixture["initialGeneration"]
    assert set(initial) == {"products","warehouses","customers","employees"}
    assert initial["products"] >= 0 and initial["warehouses"] >= 0
    assert initial["customers"] == initial["employees"] == -1
    assert final["generation"] == dict(initial, customers=303, employees=303)
    for family in FAMILIES:
        validate_fixture(fixture[family],family)
        assert final[family] == fixture[family]
    rows, order, apps, writer, inventory = {}, [], set(), {}, {"fixture.json","final.json"}
    for round_no in range(1,4):
        for family in FAMILIES:
            for pattern in PATTERNS:
                for mode in MODES:
                    name = f"r{round_no}-{family}-{pattern}-{mode}.json"
                    inventory.add(name)
                    row = json.loads((directory/name).read_text())
                    assert row["app"].startswith("cache02c1_") and row["app"] not in apps
                    apps.add(row["app"])
                    order.append((row["order"], round_no, family, pattern, mode))
                    assert all(row["generationBefore"][f] == initial[f] for f in ("products","warehouses"))
                    rows[round_no,family,pattern,mode] = validate_block(row,family,pattern,mode,round_no,fixture[family])
        for mode in MODES[:2]:
            for family in FAMILIES:
                name = f"r{round_no}-{family}-writer-{mode}.json"
                inventory.add(name)
                row = json.loads((directory/name).read_text())
                assert (row["family"],row["mode"],row["round"]) == (family,mode,round_no)
                assert len(row["samples"]) == 100 and all(math.isfinite(x) and x > 0 for x in row["samples"])
                generation = -1 if mode == "baseline-off" else 101*(round_no-1)
                expected = dict(initial, customers=generation, employees=generation)
                if mode == "candidate-off" and family == "employees":
                    expected["customers"] += 101
                assert row["before"] == expected
                expected_after = dict(expected)
                expected_restored = dict(expected)
                if mode == "candidate-off":
                    expected_after[family] += 100
                    expected_restored[family] += 101
                assert row["after"] == expected_after and row["restored"] == expected_restored
                writer[round_no,family,mode] = {"mean": statistics.mean(row["samples"]), "p95": percentile(row["samples"],.95)}
    assert {x.name for x in directory.glob("*.json") if x.name != "summary.json"} == inventory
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
    writers = [{"round":i,"family":family,"baseline":writer[i,family,"baseline-off"],"candidate":writer[i,family,"candidate-off"],
                "meanRatio":writer[i,family,"candidate-off"]["mean"]/writer[i,family,"baseline-off"]["mean"],
                "p95Ratio":writer[i,family,"candidate-off"]["p95"]/writer[i,family,"baseline-off"]["p95"]}
               for family in FAMILIES for i in range(1,4)]
    decisions = disposition(comparisons,writers)
    summary = {"reviewHead":os.environ["CACHE02_REVIEW_HEAD"], "checkout":os.environ["GITHUB_SHA"],
               "blocks":72,"reads":72*N,"writerSamples":1200,"comparisons":comparisons,"writers":writers,
               "engine":fixture["engine"],"schema":fixture["schema"],"responseFingerprintsVerified":72*N,
               "candidateModes":decisions,"scope":"synthetic sequential screening; not final qualification"}
    (directory/"summary.json").write_text(json.dumps(summary,indent=2))
    print(json.dumps({"blocks":72,"reads":72*N,"candidateModes":decisions}))

if __name__ == "__main__":
    main()
