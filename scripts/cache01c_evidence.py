#!/usr/bin/env python3
"""Preserve available CACHE01C evidence before enforcing the acceptance gates."""
import argparse
import json
import math
from pathlib import Path
import xml.etree.ElementTree as ET


PREFIXES = {
    "store": "CACHE01C_SAMPLE_JSON: ",
    "http": "CACHE01C_HTTP_JSON: ",
    "xe": "CACHE01C_SQL_XE_JSON: ",
    "lostHttpAck": "CACHE01C_LOST_HTTP_ACK_JSON: ",
    "commitFailure": "CACHE01C_COMMIT_FAILURE_JSON: ",
}
FILES = {
    "store": "cache01c-store-benchmark.json",
    "http": "cache01c-http-benchmark.json",
    "xe": "cache01c-sql-xe.json",
    "recovery": "cache01c-recovery.json",
}


def reject_nonfinite(value):
    raise ValueError("Non-finite JSON number")


def finite_float(value):
    parsed = float(value)
    if not math.isfinite(parsed):
        reject_nonfinite(value)
    return parsed


def extract(trx, errors):
    records = {family: [] for family in PREFIXES}
    counters = {}
    tests = []
    try:
        root = ET.parse(trx).getroot()
    except (OSError, ET.ParseError) as error:
        errors.append({"scope": "trx", "message": f"Cannot read {trx.name}: {error}"})
        return records, counters, tests
    counter_node = root.find(".//{*}Counters")
    if counter_node is not None:
        counters = dict(counter_node.attrib)
    for result in root.findall(".//{*}UnitTestResult"):
        test = {"name": result.get("testName"), "outcome": result.get("outcome")}
        error_info = result.find(".//{*}ErrorInfo")
        if error_info is not None:
            test["error"] = "".join(error_info.itertext()).strip()
        tests.append(test)
    decoder = json.JSONDecoder(parse_constant=reject_nonfinite, parse_float=finite_float)
    for output_number, output in enumerate(root.findall(".//{*}StdOut"), start=1):
        for line_number, line in enumerate("".join(output.itertext()).splitlines(), start=1):
            for family, prefix in PREFIXES.items():
                if prefix not in line:
                    continue
                try:
                    row, _ = decoder.raw_decode(line.split(prefix, 1)[1].lstrip())
                    records[family].append(row)
                except ValueError as error:
                    errors.append({
                        "scope": family,
                        "message": f"Malformed JSON in StdOut {output_number}, line {line_number}: {error}",
                    })
    return records, counters, tests


def require(condition, scope, message, errors):
    if not condition:
        errors.append({"scope": scope, "message": message})
    return condition


def nonnegative(value):
    return (type(value) is int and value >= 0) or (
        type(value) is float and math.isfinite(value) and value >= 0
    )


def count(row, key, expected, scope, label, errors):
    require(type(row.get(key)) is int and row[key] == expected, scope,
            f"{label}: expected {key}={expected}.", errors)


def sample_array(value, expected, scope, label, errors):
    if require(isinstance(value, list), scope, f"{label}: expected a sample array.", errors):
        require(len(value) == expected, scope, f"{label}: expected {expected} samples; found {len(value)}.", errors)
        require(all(nonnegative(item) for item in value), scope,
                f"{label}: samples must be finite nonnegative numbers.", errors)


def measured_rows(rows, modes, scope, errors):
    require(len(rows) == 9, scope, f"Expected 9 measurement rows; found {len(rows)}.", errors)
    expected_pairs = {(round_number, mode) for round_number in (1, 2, 3) for mode in modes}
    pairs = []
    valid_rows = []
    for index, row in enumerate(rows):
        label = f"row {index + 1}"
        if not require(isinstance(row, dict), scope, f"{label}: expected an object.", errors):
            continue
        if not require(type(row.get("round")) is int and isinstance(row.get("mode"), str),
                       scope, f"{label}: round and mode are missing or invalid.", errors):
            continue
        pair = (row["round"], row["mode"])
        pairs.append(pair)
        if not require(pair in expected_pairs, scope, f"{label}: unexpected round/mode {pair}.", errors):
            continue
        valid_rows.append((row, f"round {pair[0]} / {pair[1]}"))
    require(set(pairs) == expected_pairs and len(pairs) == len(set(pairs)), scope,
            "Expected exactly one row for each round/mode; missing, duplicated or unexpected pairs found.", errors)
    return valid_rows


def validate_benchmark(rows, scope, errors):
    modes = ("off", "cold-first", "warm") if scope == "http" else ("off", "cold", "warm")
    expected_counts = {"off": (0, 200), "cold": (400, 200), "cold-first": (2, 1), "warm": (200, 0)}
    for row, label in measured_rows(rows, modes, scope, errors):
        expected = 1 if row["mode"] == "cold-first" else 200
        count(row, "checks", expected, scope, label, errors)
        sample_array(row.get("samples"), expected, scope, label, errors)
        probes, raw = expected_counts[row["mode"]]
        count(row, "probes", probes, scope, label, errors)
        count(row, "rawSnapshots", raw, scope, label, errors)
        if scope == "http":
            count(row, "sessionValidations", expected, scope, label, errors)


def validate_xe(rows, errors):
    expected_counts = {"off": (0, 200), "cold": (400, 200), "warm": (200, 0)}
    for row, label in measured_rows(rows, ("off", "cold", "warm"), "xe", errors):
        count(row, "checks", 200, "xe", label, errors)
        for key, expected in zip(("probes", "raw"), expected_counts[row["mode"]]):
            events = row.get(key)
            if not require(isinstance(events, list), "xe", f"{label}: expected {key} event array.", errors):
                continue
            require(len(events) == expected, "xe", f"{label}: expected {expected} {key} events; found {len(events)}.", errors)
            require(all(isinstance(event, dict) and all(nonnegative(event.get(field))
                        for field in ("cpuUs", "logicalReads", "durationUs")) for event in events),
                    "xe", f"{label}: {key} event CPU, logical reads and duration must be finite nonnegative numbers.", errors)
        tenure = row.get("markerExclusiveLockMs")
        require(isinstance(tenure, list) and bool(tenure) and all(nonnegative(value) for value in tenure),
                "xe", f"{label}: expected nonempty, nonnegative marker exclusive-lock durations.", errors)
        require(nonnegative(row.get("observedWaitMs")), "xe", f"{label}: observedWaitMs must be nonnegative.", errors)


def validate_recovery(records, errors):
    for family, expected in (("lostHttpAck", 1), ("commitFailure", 0)):
        rows = records[family]
        require(len(rows) == 1, "recovery", f"Expected one {family} receipt; found {len(rows)}.", errors)
        for row in rows:
            if not require(isinstance(row, dict), "recovery", f"{family}: expected an object.", errors):
                continue
            require(bool(row.get("correlation")) and bool(row.get("operation")), "recovery",
                    f"{family}: correlation and operation are required.", errors)
            for key in ("journalRows", "securityResultRows", "auditRows"):
                count(row, key, expected, "recovery", family, errors)
            if family == "commitFailure":
                count(row, "failedCommit", 1, "recovery", family, errors)
                require(row.get("resolution") == "Operation.NotObserved", "recovery",
                        "commitFailure: expected Operation.NotObserved resolution.", errors)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--trx", type=Path, required=True)
    parser.add_argument("--output-directory", type=Path, required=True)
    args = parser.parse_args()
    errors = []
    records, counters, tests = extract(args.trx, errors)
    exports = {family: records[family] for family in ("store", "http", "xe")}
    exports["recovery"] = records["lostHttpAck"] + records["commitFailure"]
    args.output_directory.mkdir(parents=True, exist_ok=True)
    # Write every available family first. A failed test, malformed row or missing
    # family must never prevent unrelated observations from reaching the artifact.
    for family, rows in exports.items():
        (args.output_directory / FILES[family]).write_text(json.dumps(rows, indent=2, allow_nan=False) + "\n", encoding="utf-8")

    for key, expected in (("total", "11"), ("executed", "11"), ("passed", "11"), ("failed", "0"), ("notExecuted", "0")):
        require(counters.get(key) == expected, "acceptance",
                f"Expected TRX {key}={expected}; found {counters.get(key)!r}.", errors)
    validate_benchmark(records["store"], "store", errors)
    validate_benchmark(records["http"], "http", errors)
    validate_xe(records["xe"], errors)
    validate_recovery(records, errors)
    summary = {
        "sourceTrx": str(args.trx), "validationPassed": not errors,
        "counters": counters, "tests": tests,
        "records": {family: len(rows) for family, rows in records.items()},
        "exports": {family: {"file": FILES[family], "rows": len(rows)} for family, rows in exports.items()},
        "errors": errors,
    }
    (args.output_directory / "cache01c-evidence-summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    print("CACHE01C_EVIDENCE_EXPORTED: " + "; ".join(f"{family}={len(rows)}" for family, rows in exports.items())
          + f"; validation={'FAIL' if errors else 'PASS'}; errors={len(errors)}")
    for error in errors:
        print(f"ERROR [{error['scope']}]: {error['message']}")
    return 1 if errors else 0


if __name__ == "__main__":
    raise SystemExit(main())
