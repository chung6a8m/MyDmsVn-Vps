#!/usr/bin/env python3
"""Strict offline reviewer for CACHE02A.1 focused diagnostic artifacts.

Keep raw timing samples and raw top-level XE. Never drop outliers, double-count
nested statements, relax a threshold after execution, or infer a cache speedup.
"""
import argparse
import hashlib
import json
import math
import statistics as st
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

OPS = ("limit25", "limit200", "createRollback", "updateRollback", "setActiveRollback")
METRICS = ("meanMs", "p95Ms", "p99Ms", "cpuUsPerOperation", "logicalReadsPerOperation")
FINGERPRINTS = {
    "19": "A00462D5AC834DCB80227DB185E424395D356F1463B51D7DAAA80D2691EE4D4A",
    "20": "C354F865C61A1DD1521AE94CD0DAC94D076BEF405904168ED70178ACB1FA1AC6",
}


def require(value, message):
    if not value:
        raise ValueError(message)


def load(path):
    return json.loads(path.read_text(encoding="utf-8"))


def number(x, *, positive=False):
    require(type(x) in (int, float) and math.isfinite(x)
            and (x > 0 if positive else x >= 0), f"Invalid numeric observation: {x!r}")
    return x


def metrics(values, cpu, reads, commands):
    require(bool(values), "Empty latency samples")
    data = sorted(number(x, positive=True) for x in values)
    n = len(data)
    require(commands >= n, "Insufficient top-level SQL completions for operation")
    return {
        "count": n, "meanMs": st.fmean(data),
        "p50Ms": data[math.ceil(n * .50) - 1],
        "p95Ms": data[math.ceil(n * .95) - 1],
        "p99Ms": data[math.ceil(n * .99) - 1],
        "maxMs": data[-1], "cpuUs": cpu, "logicalReads": reads, "commands": commands,
        "cpuUsPerOperation": cpu / n, "logicalReadsPerOperation": reads / n,
        "commandsPerOperation": commands / n,
    }


def tolerance(protocol, op, metric):
    key = ("lookupReadsPerOperation" if op.startswith("limit") else "writerReadsPerOperation") if metric == "logicalReadsPerOperation" else metric
    return protocol["tolerance"][key]


def compare(before, after, rule):
    absolute = number(rule["absolute"], positive=True)
    relative = number(rule["relative"], positive=True)
    allowed = max(absolute, relative * before)
    delta = after - before
    return {"baseline": before, "candidate": after, "delta": delta,
            "deltaPercent": 100 * delta / before if before else None,
            "allowedIncrease": allowed, "normalizedDelta": delta / allowed,
            "withinTolerance": delta <= allowed}


def validate_trx(path, method):
    root = ET.parse(path)
    c = root.find(".//{*}Counters")
    require(c is not None, f"{path.name}: missing counters")
    wanted = {"total": "1", "executed": "1", "passed": "1", "failed": "0", "notExecuted": "0"}
    require(all(c.get(k) == v for k, v in wanted.items()), f"{path.name}: counters {c.attrib}")
    rows = root.findall(".//{*}UnitTestResult")
    require(len(rows) == 1 and rows[0].get("outcome") == "Passed"
            and method in rows[0].get("testName", ""), f"{path.name}: incorrect result identity")


def field(event, kind, name):
    item = event.find(f"./{kind}[@name='{name}']/value")
    require(item is not None and item.text is not None, f"Missing XE {kind}.{name}")
    return item.text


def read_xe(root, stem, applications, *, allow_errors=False):
    health = load(root / f"{stem}-xe-health.json")
    require(health == {"dropped_event_count": 0, "dropped_buffer_count": 0}, f"{stem}: dropped XE events/buffers")
    require(len(set(applications.values())) == len(applications), f"{stem}: app tags not unique")
    inverse = {app: key for key, app in applications.items()}
    result = {key: {"cpu": 0, "reads": 0, "commands": 0, "errors": []} for key in applications}
    xe = ET.parse(root / f"{stem}-xe.xml").getroot()
    require(xe.tag == "xeRecords" and xe.get("session"), f"{stem}: bad XE root")
    records = xe.findall("record")
    require(bool(records), f"{stem}: empty XE")
    files, sequences = set(), set()
    for row in records:
        file = row.attrib["fileName"]
        offset = int(row.attrib["fileOffset"])
        # SQL Server file_offset identifies an event-file block, not an event;
        # several events share that offset. Sequence identifies each event.
        require(offset >= 0 and file, f"{stem}: invalid XE file/block offset")
        files.add(file)
        event = row.find("event")
        require(event is not None and event.get("timestamp"), f"{stem}: invalid event")
        seq = int(field(event, "action", "event_sequence"))
        require(seq > 0 and seq not in sequences, f"{stem}: duplicate XE sequence")
        sequences.add(seq)
        require(int(field(event, "action", "session_id")) > 0, f"{stem}: invalid session")
        app = field(event, "action", "client_app_name")
        require(app in inverse, f"{stem}: foreign app {app}")
        role = result[inverse[app]]
        if event.get("name") == "error_reported" and allow_errors:
            role["errors"].append({"number": int(field(event, "data", "error_number")),
                                  "severity": int(field(event, "data", "severity")),
                                  "message": field(event, "data", "message")})
        else:
            require(event.get("name") in ("rpc_completed", "sql_batch_completed"), f"{stem}: nested or unexpected event")
            role["cpu"] += number(int(field(event, "data", "cpu_time")))
            role["reads"] += number(int(field(event, "data", "logical_reads")))
            role["commands"] += 1
    # Loss-tolerant session mode is required by SQL Server for error_reported,
    # but observed event loss is never admissible. Health counters above reject
    # drops, and sequence continuity independently rejects holes in the export.
    require(min(sequences) == 1 and max(sequences) == len(sequences),
            f"{stem}: missing XE event sequence")
    require(0 < len(files) < 4, f"{stem}: rollover capacity reached; capture may be incomplete")
    require(all(x["commands"] > 0 for x in result.values()), f"{stem}: missing role SQL commands")
    return result, len(records)


def same_resource(a, b):
    return all(a[k] == b[k] for k in ("databaseId", "resourceType", "resourceId", "description"))


def check_mixed(root, case):
    stem = f"mixed-{case}"
    lock = load(root / f"{stem}-locks.json")
    outcome = load(root / f"{stem}-outcome.json")
    require(lock["waitProved"] is True, f"{stem}: no deterministic lock barrier")
    apps = {x: lock[x + "App"] for x in ("direct", "journal", "probe")}
    owner = lock["matched"]
    marker = lock["markerObjectId"]
    database = lock["databaseId"]
    require(marker > 0 and database > 0, f"{stem}: invalid marker/database")
    hobts = {p["hobt_id"] for p in lock["markerPartitions"] if p["object_id"] == marker}
    require(bool(hobts), f"{stem}: missing marker partitions")

    def marker_resource(row):
        return row["databaseId"] == database and row["isMarker"] is True and (
            row["resourceType"] == "OBJECT" and row["resourceId"] == marker
            or row["resourceType"] in ("KEY", "PAGE", "RID", "HOBT") and row["resourceId"] in hobts)

    require(owner in lock["locks"] and marker_resource(owner)
            and owner["application"] == apps["direct"] and owner["sessionId"] == lock["directId"]
            and owner["status"] == "GRANT" and owner["mode"] == "X"
            and owner["ownerType"] == "TRANSACTION", f"{stem}: no attributed exclusive marker owner")
    requests = {x["sessionId"]: x for x in lock["requests"]}
    waiter_ids = set()
    for role, modes in (("probe", {"S"}), ("journal", {"U", "X"})):
        rows = [x for x in lock["locks"] if x["application"] == apps[role]
                and marker_resource(x) and same_resource(x, owner)
                and x["status"] in ("WAIT", "CONVERT") and x["mode"] in modes]
        require(bool(rows), f"{stem}: no {role} wait on exact marker resource")
        sid = rows[0]["sessionId"]
        waiter_ids.add(sid)
        request = requests.get(sid, {})
        require(request.get("application") == apps[role]
                and (request.get("waitType") or "").startswith("LCK_M_")
                and request.get("blockingSessionId", 0) > 0, f"{stem}: missing SQL wait for {role}")
        # Require the captured blocking chain to reach the X owner, possibly
        # via the other waiter (lock queue), not an unrelated session.
        seen = {sid}
        blocker = request["blockingSessionId"]
        while blocker != owner["sessionId"] and blocker in requests and blocker not in seen:
            seen.add(blocker)
            blocker = requests[blocker]["blockingSessionId"]
        require(blocker == owner["sessionId"], f"{stem}: unrelated blocking chain for {role}")
    require(len(waiter_ids | {owner["sessionId"]}) == 3, f"{stem}: non-independent sessions")
    direct, journal = (x == "commit" for x in case.split("-"))
    require(outcome["commitDirect"] is direct and outcome["commitJournal"] is journal, f"{stem}: wrong disposition")
    before = outcome["generationBefore"]
    final = before + int(direct) + int(journal)
    require(outcome["expectedFinal"] == outcome["finalGeneration"] == final
            and outcome["observed"] in (before + int(direct), final), f"{stem}: dirty/stale generation")
    require((outcome["status"] == 200) == journal
            and outcome["journalCount"] == outcome["anyJournal"] == int(journal)
            and outcome["terminalCount"] == 0, f"{stem}: wrong journal disposition")
    for role, commit in (("direct", direct), ("journal", journal)):
        require(outcome[role + "AfterName"] == outcome[role + ("Name" if commit else "Before")], f"{stem}: wrong Product state")
        old, new = outcome[role + "VersionBefore"], outcome[role + "VersionAfter"]
        require(len(bytes.fromhex(old)) == len(bytes.fromhex(new)) == 8
                and (old != new) == commit, f"{stem}: wrong rowversion")
    number(outcome["probeElapsedMs"], positive=True)
    number(outcome["journalElapsedMs"], positive=True)
    work, event_count = read_xe(root, stem, apps, allow_errors=True)
    errors = [(role, e) for role, item in work.items() for e in item["errors"] if e["severity"] >= 11]
    require(not any(e["number"] in (1205, 1222) for _, e in errors), f"{stem}: deadlock/lock timeout")
    if journal:
        require(not errors, f"{stem}: unexpected SQL errors")
    else:
        require(all(role == "journal" for role, _ in errors)
                and any(e["number"] == 547 and outcome["constraint"].lower() in e["message"].lower()
                        for _, e in errors), f"{stem}: missing attributed injected journal failure")
    return {"case": case, "markerOwner": owner, "outcome": outcome, "sqlWork": work, "xeEvents": event_count}


def evaluate_paired(root, protocol_path):
    protocol = load(protocol_path)
    require(protocol["version"] == 1 and protocol["pairs"] == 6
            and protocol["fixtureRows"] == 250
            and protocol["samplesPerOperation"] == 400 and protocol["warmupPerOperation"] == 50
            and tuple(protocol["operations"]) == OPS, "Protocol workload changed")
    order = [[19, 20], [20, 19]] * 3
    require(protocol["order"] == order, "Protocol order changed")
    require((root / "protocol.json").read_bytes() == protocol_path.read_bytes(), "Protocol artifact differs from pinned source")
    manifest = load(root / "provenance.json")
    require(manifest["protocolSha256"] == hashlib.sha256(protocol_path.read_bytes()).hexdigest(), "Protocol hash mismatch")
    for key in ("reviewHead", "checkoutSha", "checkoutTree"):
        require(len(bytes.fromhex(manifest[key])) == 20, "Invalid provenance " + key)
    validate_trx(root / "paired.trx", "AlternateEquivalentSchemaPairsWithServerWorkEvidence")
    fixture = load(root / "fixture.json")
    require(fixture["rows"] == len(fixture["logicalFixture"]) == 250 and fixture["fingerprints"] == FINGERPRINTS
            and fixture["pooling"] is True and fixture["cache"] == "disabled", "Fixture metadata mismatch")
    logical = [(root / f"fixture-{schema}-logical.json").read_bytes() for schema in (19, 20)]
    require(logical[0] == logical[1] and hashlib.sha256(logical[0]).hexdigest().upper() == fixture["logicalFixtureSha256"]
            and json.loads(logical[0]) == fixture["logicalFixture"], "Logical fixture byte/hash mismatch")
    for schema in (19, 20):
        before = (root / f"fixture-{schema}-before.json").read_bytes()
        after = (root / f"fixture-{schema}-after.json").read_bytes()
        require(before == after and hashlib.sha256(before).hexdigest().upper() == fixture["stateHashes"][str(schema)],
                f"schema{schema}: rollback state drift")
    require([row["Code"] for row in fixture["logicalFixture"]] == [f"CACHE02-B{i:03d}" for i in range(1, 251)]
            and all(row["IsActive"] is True for row in fixture["logicalFixture"]), "Fixture rows not equivalent to pinned dataset")
    n = protocol["samplesPerOperation"]
    done = load(root / "paired-complete.json")
    require(done == {"pairs": 6, "blocks": 12, "samples": 24000, "fixtureUnchanged": True,
                     "generation20Unchanged": True}, "Missing complete paired receipt")
    blocks, raw, all_apps, expected_files = {}, {}, set(), set()
    total_events = 0
    for pair, schemas in enumerate(order, 1):
        for position, schema in enumerate(schemas, 1):
            stem = f"pair-{pair}-position-{position}-schema-{schema}"
            expected_files.add(stem + "-samples.json")
            row = load(root / (stem + "-samples.json"))
            require((row["pair"], row["position"], row["schema"], row["warmup"], row["count"]) ==
                    (pair, position, schema, 50, n) and row["cache"] == "disabled" and row["pooling"] is True,
                    f"{stem}: workload mismatch")
            require(set(row["samples"]) == set(row["applications"]) == set(OPS), f"{stem}: operation inventory mismatch")
            apps = set(row["applications"].values())
            require(len(apps) == 5 and not all_apps.intersection(apps), f"{stem}: reused app tag")
            all_apps.update(apps)
            work, count = read_xe(root, stem, row["applications"])
            total_events += count
            blocks[pair, schema] = {}
            for op in OPS:
                values = row["samples"][op]
                require(len(values) == n, f"{stem}/{op}: missing samples")
                w = work[op]
                blocks[pair, schema][op] = metrics(values, w["cpu"], w["reads"], w["commands"])
                raw.setdefault((schema, op), []).extend(values)
    require({x.name for x in root.glob("pair-*-samples.json")} == expected_files, "Unexpected/missing paired blocks")
    pooled = {}
    for schema in (19, 20):
        pooled[str(schema)] = {}
        for op in OPS:
            summaries = [blocks[pair, schema][op] for pair in range(1, 7)]
            values = raw[schema, op]
            require(len(values) == 6 * n, f"schema{schema}/{op}: pooled count")
            pooled[str(schema)][op] = metrics(values, sum(x["cpuUs"] for x in summaries),
                                              sum(x["logicalReads"] for x in summaries), sum(x["commands"] for x in summaries))
    comparisons, findings = [], []
    for op in OPS:
        for metric in METRICS:
            rule = tolerance(protocol, op, metric)
            overall = compare(pooled["19"][op][metric], pooled["20"][op][metric], rule)
            pairs = [compare(blocks[pair, 19][op][metric], blocks[pair, 20][op][metric], rule) for pair in range(1, 7)]
            median = st.median(x["normalizedDelta"] for x in pairs)
            qualified = overall["withinTolerance"] and median <= 1
            item = {"operation": op, "metric": metric, "pooled": overall, "paired": pairs,
                    "medianPairedNormalizedDelta": median, "pairedBreaches": sum(not x["withinTolerance"] for x in pairs),
                    "withinTolerance": qualified}
            comparisons.append(item)
            if not qualified:
                findings.append({"operation": op, "metric": metric, "pooledDelta": overall["delta"],
                                 "allowedIncrease": overall["allowedIncrease"], "medianPairedNormalizedDelta": median})
    return {"status": "REVIEW_REQUIRED" if findings else "WITHIN_PINNED_TOLERANCE",
            "provenance": manifest, "scope": "A1 paired cache-off raw native repository diagnostic only; mixed evidence not evaluated",
            "sampleCount": sum(len(x) for x in raw.values()), "pairedXeEvents": total_events,
            "pooled": pooled, "blocks": [{"pair": pair, "schema": schema, "operations": value}
                                        for (pair, schema), value in blocks.items()],
            "comparisons": comparisons, "findings": findings}


def evaluate_mixed(root, protocol_path):
    protocol = load(protocol_path)
    validate_trx(root / "mixed.trx", "DirectWriterJournalWriterAndCommittedProbeContendOnSameMarker")
    mixed_cases = ["commit-commit", "commit-rollback", "rollback-commit", "rollback-rollback"]
    require(protocol["mixedCases"] == mixed_cases, "Mixed case protocol changed")
    mixed = [check_mixed(root, case) for case in mixed_cases]
    complete = load(root / "mixed-complete.json")
    require(complete["cases"] == 4 and complete["fingerprint"] == FINGERPRINTS["20"]
            and all(x["markerOwner"]["databaseId"] == complete["databaseId"] for x in mixed), "Incomplete mixed proof")
    return mixed


def invalid(exc):
    return {"status": "EVIDENCE_INVALID", "error": f"{type(exc).__name__}: {exc}"}


def evaluate(root, protocol_path):
    # F67-09: publish paired evidence before inspecting mixed TRX/locks.
    # A partial report is diagnostic only and never satisfies the combined gate.
    try:
        paired = evaluate_paired(root, protocol_path)
    except Exception as exc:
        paired = invalid(exc)
    (root / "paired-qualification.json").write_text(
        json.dumps(paired, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    report = {**paired, "scope": "A1 isolated cache-off raw native repository diagnostic, not A3/production acceptance",
              "pairedStatus": paired["status"], "mixedStatus": "NOT_VERIFIED"}
    if paired["status"] == "EVIDENCE_INVALID":
        return report
    try:
        mixed = evaluate_mixed(root, protocol_path)
    except Exception as exc:
        report.update(invalid(exc), mixedStatus="EVIDENCE_INVALID")
        return report
    report.update(mixed=mixed, mixedStatus="VERIFIED")
    # Preserve REVIEW_REQUIRED when the paired tolerance fails even if mixed passes.
    return report


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", type=Path, required=True)
    parser.add_argument("--protocol", type=Path, required=True)
    args = parser.parse_args()
    args.root.mkdir(parents=True, exist_ok=True)
    try:
        report = evaluate(args.root, args.protocol)
    except Exception as exc:
        report = invalid(exc)
    (args.root / "qualification.json").write_text(json.dumps(report, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    print(f"CACHE02_FOCUSED: {report['status']}")
    if report["status"] == "EVIDENCE_INVALID":
        print(report["error"], file=sys.stderr)
    for finding in report.get("findings", []):
        print(json.dumps(finding, allow_nan=False))
    return 0 if report["status"] == "WITHIN_PINNED_TOLERANCE" else 1


if __name__ == "__main__":
    sys.exit(main())
