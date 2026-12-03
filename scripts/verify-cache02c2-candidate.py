"""Strict disposable C2 evidence gate; never grants production schema admission."""
import json
import math
import os
from pathlib import Path
import re
import statistics
import xml.etree.ElementTree as ET

root = Path(os.environ["GITHUB_WORKSPACE"])
evidence = root / "cache02c2"

def require(condition, message):
    if not condition:
        raise ValueError(message)

def read(name):
    return json.loads((evidence / name).read_text(encoding="utf-8"))

trx = ET.parse(root / "cache02c2.trx").getroot()
counters = trx.find(".//{*}Counters")
require(counters is not None and all(counters.get(k) == "1" for k in ("total", "executed", "passed"))
        and counters.get("failed") == "0" and counters.get("notExecuted") == "0", "C2 TRX incomplete")
results = trx.findall(".//{*}UnitTestResult")
require(len(results) == 1 and results[0].get("outcome") == "Passed"
        and "CustomerCandidateGenerationAndNativeWriterQualification" in results[0].get("testName", ""), "wrong C2 test")
fp = read("candidate-fingerprint.json")
require(fp["baseline"] == "306D35438763717A5DBD66FCC1304E184B736B72CC03505F4BB4D773D12C03A9"
        and re.fullmatch(r"[A-F0-9]{64}", fp["candidate"]) and fp["candidate"] != fp["baseline"]
        and fp["candidateOnly"] is True and fp["journals"] == 21 and fp["rollbackBeforeTriggerVerified"] is True
        and len(fp["fixture"]) == 500, "candidate fingerprint or fixture mismatch")
g = read("generation.json")
require(g["after"] == g["before"] + 3 and g["productsBefore"] == g["productsAfter"]
        and g["warehousesBefore"] == g["warehousesAfter"]
        and g["affectedRows"] == [2, 2, 0, 2, 2, 0] and g["missingAndExhaustedRefused"] is True,
        "generation/affected-row mismatch")
for schema in (21, 22):
    native = read(f"native-schema{schema}.json")
    require(native["schema"] == schema and [r["commit"] for r in native["receipts"]] == [True, False]
            and all(r["id"] > 0 and re.fullmatch("[A-F0-9]{16}", r["initialVersion"])
                    and re.fullmatch("[A-F0-9]{16}", r["updatedVersion"]) and r["initialVersion"] != r["updatedVersion"]
                    for r in native["receipts"])
            and native["productBefore"] == native["productAfter"]
            and native["warehouseBefore"] == native["warehouseAfter"]
            and native["customerAfter"] == (native["customerBefore"] + 3 if schema == 22 else -1),
            "native writer receipts invalid")
    xe = ET.parse(evidence / f"native-xe-schema{schema}" / "writer-events.xml").getroot()
    require(xe.get("application") == native["application"] and xe.get("droppedEvents") == "0"
            and xe.get("droppedBuffers") == "0" and len(xe.findall(".//event")) > 0, "native XE incomplete")
    require(all(e.find("./action[@name='client_app_name']/value").text == native["application"]
                for e in xe.findall(".//event")), "unattributed XE event")
pairs = []
for round_no in range(1, 4):
    stats = {}
    for schema in (21, 22):
        row = read(f"writer-r{round_no}-schema{schema}.json")
        samples = row["samples"]
        require(row["round"] == round_no and row["schema"] == schema and row["warmup"] == 50 and row["count"] == 400
                and len(samples) == 400 and all(isinstance(x, (int, float)) and not isinstance(x, bool)
                                               and math.isfinite(x) and x > 0 for x in samples)
                and row["productBefore"] == row["productAfter"] and row["warehouseBefore"] == row["warehouseAfter"]
                and row["generationAfter"] == (row["generationBefore"] + 450 if schema == 22 else -1),
                "writer receipt incomplete")
        stats[schema] = {"mean": statistics.mean(samples), "p95": sorted(samples)[math.ceil(.95 * len(samples)) - 1]}
    pairs.append({"round": round_no, "baseline": stats[21], "candidate": stats[22],
                  "meanRatio": stats[22]["mean"] / stats[21]["mean"], "p95Ratio": stats[22]["p95"] / stats[21]["p95"]})
passed = all(x["meanRatio"] <= 1.2 and x["p95Ratio"] <= 1.2 for x in pairs)
summary = {"sourceSha": os.environ.get("GITHUB_SHA"), "fingerprint": fp["candidate"],
           "candidateOnly": True, "writerSamples": 2400, "pairs": pairs,
           "writerDisposition": "WITHIN_PINNED_TOLERANCE" if passed else "HOLD"}
(evidence / "candidate-summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
print(json.dumps(summary, indent=2))
require(passed, "Customer writer +20% mean/p95 tolerance breached; no waiver")
