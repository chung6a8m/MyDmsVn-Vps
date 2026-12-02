"""Strict raw receipt validation; measures, never grants performance acceptance."""
import json
import math
import os
import pathlib
import re
import statistics
import xml.etree.ElementTree as ET

N = 2000
RATES = (0, 1, 10, 50, 100)  # per 1000 reads
LIMITS = (25, 50, 100, 200)
TEST_NAME = "MyDmsVn.Server.AspNetCoreHost.Tests.CatalogLookupCacheBenchmarkSqlTests.MeasureProductLookupWriteRateQualification"


def matrix():
    out = []
    for rnd in (1, 2, 3):
        k = (rnd - 1) * 2 % len(RATES)
        for rate in RATES[k:] + RATES[:k]:
            first = (rnd + RATES.index(rate)) % 2 == 0
            out.extend((rnd, rate, "on" if enabled else "off", "timing") for enabled in (first, not first))
    for rate in reversed(RATES):
        first = RATES.index(rate) % 2 == 0
        out.extend((4, rate, "on" if enabled else "off", "xe") for enabled in (first, not first))
    return out


def stem(case):
    rnd, rate, mode, phase = case
    return f"r{rnd}-w{rate}-{mode}-{phase}"


def check_trx(path):
    tree = ET.parse(path)
    counters = tree.find(".//{*}Counters").attrib
    assert all(int(counters[k]) == 1 for k in ("total", "executed", "passed")), path
    assert int(counters["failed"]) == int(counters["notExecuted"]) == 0, path
    result, = tree.findall(".//{*}UnitTestResult")
    definition, = tree.findall(".//{*}UnitTest")
    assert result.attrib["outcome"] == "Passed" and result.attrib["testName"] == TEST_NAME, path
    assert (definition.attrib["id"], definition.find("{*}Execution").attrib["id"], definition.attrib["name"]) == (
        result.attrib["testId"], result.attrib["executionId"], TEST_NAME), path


def finite_positive(x):
    return type(x) in (int, float) and math.isfinite(x) and x > 0


def stats(samples):
    if not samples:
        return None
    assert all(math.isfinite(x) and x >= 0 for x in samples)
    ordered = sorted(samples)
    return dict(n=len(samples), mean=statistics.mean(samples),
                **{f"p{p}": ordered[math.ceil(len(samples) * p / 100) - 1] for p in (50, 95, 99)})


def validate_block(row, case, order):
    rnd, rate, mode, phase = case
    label = stem(case)
    assert (row["schema"], row["round"], row["rate"], row["mode"], row["phase"], row["order"]) == (20, rnd, rate, mode, phase, order), label
    assert row["traceEnabled"] is (phase == "xe") and row["pooling"] is True, label
    assert row["count"] == row["expectedCount"] == N and len(row["reads"]) == N, label
    expected_writes = N * rate // 1000
    assert row["expectedWrites"] == len(row["writes"]) == expected_writes, label
    assert row["generationAfter"] - row["generationBefore"] == expected_writes, label
    assert type(row["writerSpid"]) is int and (row["writerSpid"] > 0 if expected_writes else row["writerSpid"] == 0), label
    freq = row["tickFrequency"]
    assert type(freq) is int and freq > 0, label
    assert type(row["blockStarted"]) is int and type(row["blockEnded"]) is int and row["blockEnded"] > row["blockStarted"], label
    def ms(a, b):
        return (b - a) * 1000 / freq
    stride = N // expected_writes if expected_writes else 0
    schedule = list(range(stride // 2, N, stride)) if stride else []
    assert [w["readIndex"] for w in row["writes"]] == schedule, label
    write_by_index = {w["readIndex"]: w for w in row["writes"]}
    warmed = set(LIMITS)
    counts = [0, 0]
    latencies, overlaps, refills, warm = [], [], [], []
    previous = row["blockStarted"]
    for i, read in enumerate(row["reads"]):
        limit = LIMITS[i % len(LIMITS)]
        assert (read["index"], read["limit"]) == (i, limit), label
        assert type(read["started"]) is int and type(read["ended"]) is int, label
        assert previous <= read["started"] < read["ended"] <= row["blockEnded"], label
        assert finite_positive(read["httpMs"]) and read["httpMs"] <= ms(read["started"], read["ended"]), label
        if i in write_by_index:
            warmed.clear()
            overlaps.append(read["httpMs"])
            w = write_by_index[i]
            chronology = [previous, w["began"], w["updateStarted"], w["updateEnded"], read["started"],
                          w["lookupEntered"], w["commitStarted"], w["commitEnded"], row["blockEnded"]]
            assert all(type(x) is int for x in chronology) and chronology == sorted(chronology), label
            assert w["lookupEntered"] <= read["ended"] and w["affected"] == 1, label
            assert w["updateEnded"] > w["updateStarted"] and w["commitEnded"] > w["commitStarted"], label
            previous = max(read["ended"], w["commitEnded"])
        else:
            previous = read["ended"]
        hit = mode == "on" and limit in warmed
        probe, raw = (1 if hit else 2, 0 if hit else 1) if mode == "on" else (0, 1)
        assert (read["probes"], read["raw"]) == (probe, raw), label
        counts[0] += probe
        counts[1] += raw
        warmed.add(limit)
        latencies.append(read["httpMs"])
        if mode == "on":
            (warm if hit else refills).append(read["httpMs"])
    assert tuple(counts) == (row["probes"], row["raw"]), label
    assert counts == ([N + expected_writes * len(LIMITS), expected_writes * len(LIMITS)] if mode == "on" else [0, N]), label
    assert type(row["allocations"]) is int and row["allocations"] >= 0 and type(row["heapDelta"]) is int, label
    assert len(row["gc"]) == 3 and all(type(x) is int and x >= 0 for x in row["gc"]), label
    duration = ms(row["blockStarted"], row["blockEnded"])
    write_stats = {
        key: stats([ms(w[a], w[b]) for w in row["writes"]])
        for key, a, b in (
            ("beginMs", "began", "updateStarted"),
            ("updateMs", "updateStarted", "updateEnded"),
            ("holdBeforeCommitMs", "updateEnded", "commitStarted"),
            ("commitMs", "commitStarted", "commitEnded"),
            ("transactionMs", "began", "commitEnded"),
        )
    }
    return dict(round=rnd, rate=rate, mode=mode, phase=phase, order=order, durationMs=duration,
                readsPerSecond=N * 1000 / duration, latency=stats(latencies), overlappingLatency=stats(overlaps),
                warmHitLatency=stats(warm), refillLatency=stats(refills), writer=write_stats,
                probes=row["probes"], raw=row["raw"], writes=expected_writes,
                allocations=row["allocations"], heapDelta=row["heapDelta"], gc=row["gc"])


def value(event, typ, name):
    return event.findtext(f"{typ}[@name='{name}']/value") or ""


def category(sql):
    sql = sql.replace("[", "").replace("]", "")
    if re.search(r"\bUPDATE\s+(?:dbo\.)?Products\b", sql, re.I):
        return "writer"
    if "cataloglookupgeneration" in sql.lower():
        return "probe"
    if re.search(r"\bFROM\s+(?:dbo\.)?Products\b", sql, re.I):
        return "product"
    if "webauthsessions" in sql.lower():
        return "session"
    if re.search(r"\b(?:Users|UserPermissions|RolePermissions|UserRoles|Roles|SystemSecuritySettings)\b", sql, re.I):
        return "security"
    return "other"


def validate_xe(path, row, seen_sessions):
    root = ET.parse(path).getroot()
    assert root.attrib["application"] == row["app"] and root.attrib["droppedEvents"] == root.attrib["droppedBuffers"] == "0", path
    assert root.attrib["session"] and root.attrib["session"] not in seen_sessions, path
    seen_sessions.add(root.attrib["session"])
    events = root.findall(".//event")
    assert events, path
    sequences, stats_by_kind = set(), {}
    writer_elapsed = []
    for e in events:
        seq = value(e, "action", "event_sequence")
        assert seq and seq not in sequences, path
        sequences.add(seq)
        assert e.attrib["name"] in ("rpc_completed", "sql_batch_completed"), path
        assert value(e, "action", "client_app_name") == row["app"] and value(e, "data", "result") == "0", path
        spid = int(value(e, "action", "session_id"))
        assert spid > 0, path
        sql = value(e, "data", "statement") or value(e, "data", "batch_text")
        kind = category(sql)
        if kind == "writer":
            assert spid == row["writerSpid"], path
            writer_elapsed.append(int(value(e, "data", "duration")) / 1000)
        elif kind in ("probe", "product", "session", "security"):
            assert spid != row["writerSpid"], path
        entry = stats_by_kind.setdefault(kind, dict(kind=kind, count=0, cpuUs=0, logicalReads=0))
        entry["count"] += 1
        for name, field in (("cpu_time", "cpuUs"), ("logical_reads", "logicalReads")):
            amount = int(value(e, "data", name) or 0)
            assert amount >= 0, path
            entry[field] += amount
    for kind, count in (("probe", row["probes"]), ("product", row["raw"]), ("writer", row["expectedWrites"])):
        assert stats_by_kind.get(kind, {}).get("count", 0) == count, path
    observed = json.loads(path.with_name(path.stem + "-sql.json").read_text())
    assert len(observed) == len(stats_by_kind) and stats_by_kind == {x["kind"]: x for x in observed}, path
    return dict(events=len(events), categories=list(stats_by_kind.values()), writerStatementMs=stats(writer_elapsed))


def comparison(off, on):
    def pct(a, b):
        return (b / a - 1) * 100 if a else None
    return dict(round=off["round"], rate=off["rate"], latencyChangePct={
        k: pct(off["latency"][k], on["latency"][k]) for k in ("mean", "p50", "p95", "p99")},
        throughputChangePct=pct(off["readsPerSecond"], on["readsPerSecond"]),
        allocationChangePct=pct(off["allocations"], on["allocations"]),
        writerChangePct={key: {k: pct(off["writer"][key][k], on["writer"][key][k])
                              for k in ("mean", "p50", "p95", "p99")}
                         for key in off["writer"] if off["writer"][key] is not None})


def main():
    root = pathlib.Path(os.environ["GITHUB_WORKSPACE"])
    directory = root / "cache02a3-workload"
    check_trx(root / "cache02a3-workload.trx")
    cases = matrix()
    expected = {stem(case) + suffix for case in cases
                for suffix in ((".json", ".xml", "-sql.json") if case[3] == "xe" else (".json",))}
    assert {p.name for p in directory.iterdir() if p.name != "summary.json"} == expected, "workload raw inventory"
    assert len(cases) == 40 and len(expected) == 60
    blocks, apps, sessions = [], set(), set()
    for order, case in enumerate(cases, 1):
        name = stem(case)
        row = json.loads((directory / (name + ".json")).read_text())
        assert row["app"] and row["app"] not in apps, name
        apps.add(row["app"])
        block = validate_block(row, case, order)
        if case[3] == "xe":
            block["xe"] = validate_xe(directory / (name + ".xml"), row, sessions)
        blocks.append(block)
    primary = {(b["round"], b["rate"], b["mode"]): b for b in blocks if b["phase"] == "timing"}
    pairs = [comparison(primary[rnd, rate, "off"], primary[rnd, rate, "on"])
             for rnd in (1, 2, 3) for rate in RATES]
    assert len(primary) == 30 and len(pairs) == 15 and len(sessions) == 10
    assert sum(b["latency"]["n"] for b in blocks) == 80000 and sum(b["writes"] for b in blocks) == 2576
    summary = dict(status="MEASURED_NOT_PERFORMANCE_ACCEPTED", checkout=os.environ["GITHUB_SHA"],
                   reviewHead=os.environ["CACHE02_REVIEW_HEAD"], run=os.environ["GITHUB_RUN_ID"],
                   attempt=os.environ["GITHUB_RUN_ATTEMPT"], blocks=blocks, timingPairs=pairs)
    (directory / "summary.json").write_text(json.dumps(summary, indent=2, allow_nan=False))
    print("CACHE02A3_WORKLOAD_RAW_VERIFIED: 1 SQL case; 30 timing + 10 XE blocks; 15 pairs; 80000 reads; 2576 writes.")


if __name__ == "__main__":
    main()
