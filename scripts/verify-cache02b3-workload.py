#!/usr/bin/env python3
"""Strict B3 qualification receipts. Evidence validation is not performance acceptance."""
import json
import math
import pathlib
import re
import statistics
import xml.etree.ElementTree as ET

N = 2000
RATES = (0, 1, 10, 50, 100)
ROOT = pathlib.Path("cache02b3-workload")
TEST = ("MyDmsVn.Server.AspNetCoreHost.Tests.CatalogLookupCacheB3BenchmarkSqlTests."
        "WorkloadQualificationAndIncrementalWarehouseBenefit")


def matrix():
    for rnd in range(1, 5):
        for offset in range(2):
            mixed = (offset + rnd - 1) % 2 == 1
            scope = "mixed" if mixed else "warehouse"
            for rate_offset in range(len(RATES)):
                idx = (rate_offset + rnd - 1) % len(RATES)
                first = (rnd + idx + int(mixed)) % 2 == 0
                for on in (first, not first):
                    yield rnd, scope, RATES[idx], "on" if on else "off"


def stem(case):
    rnd, scope, rate, mode = case
    return f"round{rnd}-{scope}-{rate}-{mode}"


def finite_positive(value):
    return type(value) in (int, float) and math.isfinite(value) and value > 0


def stats(samples):
    if not samples:
        return None
    assert all(finite_positive(x) for x in samples)
    ordered = sorted(samples)
    return {"n": len(samples), "mean": statistics.mean(samples),
            **{f"p{p}": ordered[math.ceil(len(samples)*p/100)-1] for p in (50, 95, 99)}}


def trx(path, name, count):
    t = ET.parse(path)
    c = t.find(".//{*}Counters").attrib
    assert all(int(c[k]) == count for k in ("total", "executed", "passed"))
    assert int(c["failed"]) == int(c["notExecuted"]) == 0
    rs, ds, es = (t.findall(".//{*}" + tag) for tag in ("UnitTestResult", "UnitTest", "TestEntry"))
    assert len(rs) == len(ds) == len(es) == count
    assert all(x.get("outcome") == "Passed" for x in rs)
    assert len({x.get("executionId") for x in rs}) == count
    assert {(x.get("testId"), x.get("executionId")) for x in rs} == {
        (x.get("id"), x.find("{*}Execution").get("id")) for x in ds} == {
        (x.get("testId"), x.get("executionId")) for x in es}
    assert sum(x.get("testName") == name for x in rs) == 1


def validate_block(row, case, order):
    rnd, scope, rate, mode = case
    label = stem(case)
    mixed, on = scope == "mixed", mode == "on"
    expected_families = ("products,warehouses" if on else "products") if mixed else ("warehouses" if on else "")
    assert (row["schema"], row["round"], row["scope"], row["ratePerMille"], row["mode"], row["sequence"]) == (21, rnd, scope, rate, mode, order), label
    assert row["families"] == expected_families and row["traceEnabled"] is (rnd == 4)
    assert row["pooling"] is True and row["complete"] is True
    assert re.fullmatch(r"cache02b3w_[0-9a-f]{32}", row["app"])
    assert row["expectedCount"] == len(row["samples"]) == N
    writes = N * rate // 1000
    w_reads, p_reads = (N//2, N//2) if mixed else (N, 0)
    w_writes, p_writes = (writes//2, writes//2) if mixed else (writes, 0)
    assert len(row["writers"]) == writes
    assert (row["w1"] - row["w0"], row["p1"] - row["p0"]) == (w_writes, p_writes)
    assert (row["warehouseProbes"], row["productProbes"], row["warehouseRaw"], row["productRaw"]) == (
        w_reads+w_writes if on else 0, p_reads+p_writes if mixed else 0,
        w_writes if on else w_reads, p_writes if mixed else 0), label
    read_times = {"warehouses": [], "products": []}
    writer_times = {"warehouses": [], "products": []}
    for i, sample in enumerate(row["samples"]):
        family = "products" if mixed and i % 2 else "warehouses"
        assert (sample["index"], sample["family"]) == (i, family)
        assert finite_positive(sample["ms"])
        read_times[family].append(sample["ms"])
    w, p = row["w0"], row["p0"]
    for j, writer in enumerate(row["writers"]):
        family = "products" if mixed and j % 2 else "warehouses"
        assert (writer["index"], writer["family"]) == (j*(N//writes), family)
        assert finite_positive(writer["ms"])
        assert (writer["wBefore"], writer["pBefore"]) == (w, p)
        w += family == "warehouses"
        p += family == "products"
        assert (writer["wAfter"], writer["pAfter"]) == (w, p)
        writer_times[family].append(writer["ms"])
    assert (w, p) == (row["w1"], row["p1"])
    assert type(row["allocations"]) is int and row["allocations"] >= 0
    assert type(row["heapDelta"]) is int
    assert len(row["gc"]) == 3 and all(type(x) is int and x >= 0 for x in row["gc"])
    all_reads = [x["ms"] for x in row["samples"]]
    all_writes = [x["ms"] for x in row["writers"]]
    assert finite_positive(row["elapsedMs"]) and row["elapsedMs"] >= sum(all_reads) + sum(all_writes) - 0.01
    return {"reader": stats(all_reads), "writer": stats(all_writes),
            "readerByFamily": {k: stats(v) for k, v in read_times.items()},
            "writerByFamily": {k: stats(v) for k, v in writer_times.items()},
            "lookupOnlyReadsPerSecond": 1000*N/sum(all_reads),
            "blockReadsPerSecondIncludingOracle": 1000*N/row["elapsedMs"],
            "allocatedBytes": row["allocations"], "heapDelta": row["heapDelta"], "gc": row["gc"]}


def validate_xe(path, row):
    root = ET.parse(path).getroot()
    assert root.attrib["application"] == row["app"]
    assert root.attrib["droppedEvents"] == root.attrib["droppedBuffers"] == "0"
    seen, summary = set(), {}
    def value(event, typ, name):
        e = event.find(f"{typ}[@name='{name}']/value")
        return e.text if e is not None else None
    for e in root.findall(".//event"):
        assert value(e, "action", "client_app_name") == row["app"]
        seq = value(e, "action", "event_sequence")
        assert seq and seq not in seen
        seen.add(seq)
        sql = (value(e, "data", "statement") or value(e, "data", "batch_text") or "").replace("[", "").replace("]", "")
        if "cataloglookupgeneration" in sql.lower():
            kind = "probe"
        elif re.search(r"\bFROM\s+(?:dbo\.)?Warehouses\b", sql, re.I):
            kind = "warehouse"
        elif re.search(r"\bFROM\s+(?:dbo\.)?Products\b", sql, re.I):
            kind = "product"
        elif "webauthsessions" in sql.lower():
            kind = "session"
        elif re.search(r"\b(?:Users|UserPermissions|RolePermissions|UserRoles|Roles|SystemSecuritySettings)\b", sql, re.I):
            kind = "security"
        else:
            kind = "other"
        r = summary.setdefault(kind, {"count": 0, "logicalReads": 0, "cpuUs": 0})
        r["count"] += 1
        for key, field in (("logicalReads", "logical_reads"), ("cpuUs", "cpu_time")):
            raw = value(e, "data", field)
            assert raw is not None and int(raw) >= 0, (path, field)
            r[key] += int(raw)
    assert seen
    for kind, expected in (("probe", row["warehouseProbes"] + row["productProbes"]),
                           ("warehouse", row["warehouseRaw"]), ("product", row["productRaw"])):
        assert summary.get(kind, {}).get("count", 0) == expected, (path, kind, summary)
    return summary


def validate_recovery(path):
    entries = [json.loads(line) for line in path.read_text().splitlines() if line.strip()]
    operations = [e for e in entries if e["type"] == "operation"]
    lookups = [e for e in entries if e["type"] == "lookup"]
    assert len(entries) == len(operations) + len(lookups)
    cases = {
        "create": (1, 1, 0, "initial", None),
        "create-resolution": (1, 1, 0, "initial", "COMMITTED"),
        "update-resolution": (4, 1, 0, None, "COMMITTED"),
        "terminal-Update": (4, 0, 1, None, "NOT_EXECUTED"),
        "terminal-SetActive": (4, 0, 1, None, "NOT_EXECUTED"),
        "terminal-certificate-fault": (4, 0, 0, None, None),
        "journal-rollback": (4, 0, 0, None, None),
        "lost-ack": (5, 1, 0, "committed lost ACK", None),
        "lost-ack-resolution": (5, 1, 0, "committed lost ACK", "COMMITTED"),
        "post-commit-cleanup": (6, 1, 0, "committed cleanup failure", None),
        "post-commit-cleanup-resolution": (6, 1, 0, "committed cleanup failure", "COMMITTED")}
    assert len(operations) == len(cases) and {e["scenario"] for e in operations} == cases.keys()
    by_case = {e["scenario"]: e for e in operations}
    first = by_case["create"]
    for e in entries:
        assert (e["actor"], e["epoch"], e["code"]) == (first["actor"], first["epoch"], first["code"])
    winner = by_case["update-resolution"]["observed"]["rows"][0]["Name"]
    assert winner in ("left", "right")
    for e in operations:
        scenario, expected, observed = e["scenario"], e["expected"], e["observed"]
        delta, journal, terminal, name, state = cases[scenario]
        name = name or winner
        assert expected == dict(delta=delta, journal=journal, terminal=terminal, name=name, state=state)
        assert e["target"] == first["target"]
        assert observed["markerBefore"] == first["observed"]["markerBefore"]
        assert observed["productBefore"] == first["observed"]["productBefore"] == observed["productMarker"]
        assert observed["marker"] - observed["markerBefore"] == delta
        assert all(isinstance(observed[k], list) for k in ("journal", "terminal", "rows"))
        assert len(observed["journal"]) == journal and len(observed["terminal"]) == terminal
        row, = observed["rows"]
        assert (row["WarehouseId"], row["Code"], row["Name"], row["IsActive"]) == (e["target"], e["code"], name, True)
        assert isinstance(row["RowVersion"], str) and re.fullmatch(r"[0-9A-Fa-f]{16}", row["RowVersion"]), (scenario, "RowVersion must be exactly eight SQL bytes in hex")
        if journal:
            j, = observed["journal"]
            assert j["OperationId"].lower() == e["operation"].lower()
            assert j["ActorUserId"] == e["actor"] and j["DeploymentEpoch"].lower() == e["epoch"].lower()
            assert j["ResultId"] == e["target"]
            assert re.fullmatch(r"[0-9A-Fa-f]{64}", j["PublicProof"])
        if terminal:
            t, = observed["terminal"]
            assert t["OperationId"].lower() == e["operation"].lower()
            # SQL terminal audit reason is not the public HTTP error code.
            assert t["ReasonCode"] == "CatalogConcurrencyConflict" and t["OperatorDatabaseUser"] == "cache02b2_runtime", (scenario, "SQL terminal audit")
        if state:
            result = observed["resolution"]
            assert observed["status"] == 200 and result["state"] == state
            assert result["operationId"].lower() == e["operation"].lower()
            if journal:
                assert result["resultId"] == e["target"]
                assert result["requestFingerprint"].lower() == j["PublicProof"].lower()
            else:
                assert result["requestTargetId"] == e["target"]
                assert result["rejectionCode"] == "Catalog.ConcurrencyConflict", (scenario, "HTTP rejection code")
        if scenario in ("journal-rollback", "post-commit-cleanup"):
            assert observed["status"] != 200
        if scenario == "terminal-certificate-fault":
            assert observed["status"] != 409
    for a,b in (("create", "create-resolution"), ("lost-ack", "lost-ack-resolution"),
                ("post-commit-cleanup", "post-commit-cleanup-resolution")):
        assert by_case[a]["operation"] == by_case[b]["operation"]
        assert by_case[a]["observed"]["rows"] == by_case[b]["observed"]["rows"]
    for scenario in ("terminal-Update", "terminal-SetActive", "terminal-certificate-fault", "journal-rollback"):
        assert by_case[scenario]["observed"]["rows"] == by_case["update-resolution"]["observed"]["rows"]
    # Each AssertLookup call emits cold/warm observations. Pin all 18
    # calls in the real matrix, including the deactivated-row checks.
    lookup_names = ([None]*2 + ["initial"]*2 + [winner]*2 + [None]*2
                    + [winner]*5 + ["committed lost ACK"]*3
                    + ["committed cleanup failure"]*2)
    assert len(lookups) == 2*len(lookup_names) == 36
    for i,e in enumerate(lookups):
        name = lookup_names[i//2]
        assert e["attempt"] == i % 2 and e["status"] == 200
        assert e["expectedName"] == name and e["expectedPresent"] is (name is not None)
        assert isinstance(e["observed"], list)
        assert len(e["observed"]) == int(e["expectedPresent"])
        if e["expectedPresent"]:
            r, = e["observed"]
            assert (r["id"], r["code"], r["name"], r["isActive"]) == (first["target"], e["code"], e["expectedName"], True)
    return {"operations": len(operations), "lookupReceipts": len(lookups)}


def validate_workload():
    trx("cache02b3-workload.trx", TEST, 1)
    cases = list(matrix())
    assert len(cases) == len(set(cases)) == 80
    assert {p.stem for p in ROOT.glob("round*.json")} == {stem(c) for c in cases}
    assert {p.stem for p in ROOT.glob("round*.xml")} == {stem(c) for c in cases if c[0] == 4}
    rows, xe, apps = {}, {}, set()
    total_reads = total_writes = 0
    for order, case in enumerate(cases):
        label = stem(case)
        row = json.loads((ROOT/(label+".json")).read_text())
        assert row["app"] not in apps
        apps.add(row["app"])
        rows[case] = validate_block(row, case, order)
        total_reads += len(row["samples"])
        total_writes += len(row["writers"])
        if case[0] == 4:
            xe[label] = validate_xe(ROOT/(label+".xml"), row)
    assert (total_reads,total_writes,len(xe)) == (160000,5152,20)
    pairs = []
    for rnd in (1,2,3):
        for scope in ("warehouse","mixed"):
            for rate in RATES:
                off,on = (rows[(rnd,scope,rate,mode)] for mode in ("off","on"))
                change = {k: 100*(on["reader"][k]/off["reader"][k]-1) for k in ("mean","p50","p95","p99")}
                pairs.append({"round":rnd,"scope":scope,"ratePerMille":rate,"baseline":off,"candidate":on,"readerChangePct":change})
    return {"blocks":80,"timingBlocks":60,"reads":total_reads,"writerSamples":total_writes,
            "pairs":pairs,"xe":xe,
            "performanceDisposition":"PENDING_INDEPENDENT_REVIEW"}


def main():
    workload_path = ROOT/"workload-summary.json"
    combined_path = ROOT/"review-summary.json"
    # Do not retain a previously successful report when a rerun fails.
    for path in (workload_path, combined_path):
        path.unlink(missing_ok=True)
    report = validate_workload()
    # A validated workload may be useful even if recovery fails. This
    # diagnostic report is explicitly not correctness/merge acceptance.
    workload_path.write_text(json.dumps(dict(report,
        recoveryDisposition="NOT_VERIFIED_BY_THIS_REPORT"),indent=2)+"\n")
    print("CACHE02B3 workload: 80/80 blocks, 30 timing pairs, 160000 reads, 5152 writes, 20 XE captures; recovery not yet verified.")
    trx("cache02b3.trx", "MyDmsVn.Server.AspNetCoreHost.Tests.CatalogLookupCacheB3SqlTests.ActualWarehouseJournalRecoveryAndLostAckKeepLookupFresh", 11)
    recovery = validate_recovery(pathlib.Path("cache02b3-recovery.jsonl"))
    # Only all passing gates produce a combined summary; failures still
    # propagate to CI with a nonzero exit.
    combined_path.write_text(json.dumps(dict(report,recovery=recovery,
        recoveryDisposition="VERIFIED"),indent=2)+"\n")
    print("CACHE02B3 recovery: 11 operation receipts, 36 lookup receipts; performance disposition pending independent review.")


if __name__ == "__main__":
    main()
