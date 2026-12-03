"""Strict C2 guarded schema22 evidence gate; no deployment or enablement approval."""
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
require(counters is not None and all(counters.get(k) == "9" for k in ("total", "executed", "passed"))
        and counters.get("failed") == "0" and counters.get("notExecuted") == "0", "C2 TRX incomplete")
results = trx.findall(".//{*}UnitTestResult")
require(len(results) == 9 and all(r.get("outcome") == "Passed" for r in results), "wrong C2 results")
names = [r.get("testName", "") for r in results]
for method, count in {
    "CustomerCandidateGenerationAndNativeWriterQualification": 1,
    "ExactSchema22FreshAndUpgradeRefuseDriftAndWrongMode": 1,
    "RestrictedCustomerBootstrapAndGrantDrift": 1,
    "ActualCustomerJournalConflictReplayAndRollbackPreserveOtherMarkers": 1,
    "IndependentCustomerAndOtherFamilyWriters": 2,
    "CustomerMarkerContentionAndRollback": 1,
    "OppositeOrderCustomerAndOtherFamilyDeadlockAndRetry": 2,
}.items():
    require(sum(method in name for name in names) == count, "wrong C2 inventory: " + method)
fp = read("candidate-fingerprint.json")
expected = "A77406B75FB049E1FEB0BE51555AF80AB4B7184F4214DD85AA9D741046E5CC53"
require(fp["baseline"] == "306D35438763717A5DBD66FCC1304E184B736B72CC03505F4BB4D773D12C03A9"
        and fp["candidate"] == expected and fp["candidateOnly"] is False and fp["journals"] == 22
        and len(fp["fixture"]) == 500, "pinned schema22 fingerprint or fixture mismatch")
for i, row in enumerate(fp["fixture"], 1):
    require(row == {"CustomerId": i, "Code": f"C2-{i:03}", "Name": f"Customer {i}",
                    "Address": None, "Phone": None, "TaxCode": None, "IsActive": i % 10 != 0}, "fixture mismatch")
def receipt(name, expected_text):
    require(expected_text in (root / ("cache02c2-" + name + ".txt")).read_text(encoding="utf-8"), "migration receipt: " + name)
for name, source in (("Fresh-migration", 0), ("Candidate-migration", 21), ("Upgrade-migration", 21),
                     ("Candidate-reentry", 22), ("Upgrade-reentry", 22), ("restored", 22)):
    receipt(name, "CACHE02_SCHEMA22_FULL_SHA256: " + expected)
    receipt(name, f"target=schema22; source=schema{source}; 2 journals reconciled.")
receipt("fault", "sql=51750;")
receipt("rollback", "target=schema21; source=schema21; 2 journals reconciled.")
receipt("refusal", "Migration.DedicatedControlPrincipalRequired:")
receipt("drift", "Migration.CatalogLookupCustomerFingerprintRefused:")
receipt("journal-drift", "Migration.UnknownFluentMigratorJournal:")
for mode in ("Candidate", "Upgrade"):
    before = (root / f"cache02c2-{mode}-data-before.txt").read_bytes()
    after = (root / f"cache02c2-{mode}-data-after.txt").read_bytes()
    require(before == after and re.search(rb"\b[A-F0-9]{64}\b", before), "data preservation receipt")
    if mode == "Upgrade":
        require(before == (root / "cache02c2-Upgrade-data-rollback.txt").read_bytes(), "fault rollback data")
admission = read("exact-admission.json")
require(admission == {"schema": 22, "fingerprint": expected, "fresh": True, "upgrade": True,
                      "compositionCases": 12, "driftRefused": True, "employeeMarkerRefused": True}, "admission receipt")
bootstrap = read("bootstrap-grants.json")
require(bootstrap["identityAndResultSetVerified"] is True and bootstrap["markerAfter"] == bootstrap["markerBefore"] + 1
        and bootstrap["grantCases"] == 3, "bootstrap/grants receipt")
for family in ("products", "warehouses"):
    independent = read(f"independence-{family}.json")
    require(independent["family"] == family and independent["customerAfter"] == independent["customerBefore"] + 1
            and independent["otherAfter"] == independent["otherBefore"] + 1
            and independent["thirdBefore"] == independent["thirdAfter"], "cross-family isolation")
    deadlock = read(f"deadlock-{family}.json")
    require(deadlock["family"] == family and deadlock["aSpid"] != deadlock["bSpid"]
            and deadlock["waitType"].startswith("LCK_M_") and deadlock["victimError"] == 1205
            and all(deadlock[f"{name}AfterWinner"] == deadlock[f"{name}Before"] + 1
                    and deadlock[f"{name}AfterRetry"] == deadlock[f"{name}Before"] + 2 for name in ("customer", "other"))
            and deadlock["thirdBefore"] == deadlock["thirdAfter"]
            and deadlock["victimRollbackVerified"] is True and deadlock["retryCommitted"] is True, "cross-family deadlock")
contention = read("customer-contention.json")
require(contention["firstSpid"] != contention["secondSpid"] and contention["wait"].startswith("LCK_M_")
        and contention["after"] == contention["before"] + 1 and contention["firstRolledBack"] is True
        and contention["secondCommitted"] is True, "same-family contention")
recovery = [json.loads(line) for line in (evidence / "customer-recovery.jsonl").read_text(encoding="utf-8").splitlines()]
operations = [row for row in recovery if row["type"] == "operation"]
lookups = [row for row in recovery if row["type"] == "lookup"]
require(len(recovery) == 47 and len(operations) == 11 and len(lookups) == 36, "Customer HTTP recovery inventory")
expected_ops = [
    ("create", 1, 1, 0, None), ("create-resolution", 1, 1, 0, "COMMITTED"),
    ("update-resolution", 4, 1, 0, "COMMITTED"), ("terminal-Update", 4, 0, 1, "NOT_EXECUTED"),
    ("terminal-SetActive", 4, 0, 1, "NOT_EXECUTED"), ("terminal-certificate-fault", 4, 0, 0, None),
    ("journal-rollback", 4, 0, 0, None), ("lost-ack", 5, 1, 0, None),
    ("lost-ack-resolution", 5, 1, 0, "COMMITTED"), ("post-commit-cleanup", 6, 1, 0, None),
    ("post-commit-cleanup-resolution", 6, 1, 0, "COMMITTED"),
]
versions = {}
for row, (scenario, delta, journals, terminals, state) in zip(operations, expected_ops):
    ex, ob = row["expected"], row["observed"]
    require(row["scenario"] == scenario and (ex["delta"], ex["journal"], ex["terminal"], ex["state"]) == (delta, journals, terminals, state)
            and ob["marker"] - ob["markerBefore"] == delta and ob["productBefore"] == ob["productMarker"]
            and ob["warehouseBefore"] == ob["warehouseMarker"] and len(ob["journal"]) == journals
            and len(ob["terminal"]) == terminals and len(ob["rows"]) == 1, "Customer recovery receipt: " + scenario)
    actual = ob["rows"][0]
    require(actual["CustomerId"] == row["target"] and actual["Code"] == row["code"] and actual["Name"] == ex["name"]
            and actual["IsActive"] is True and re.fullmatch("[A-F0-9]{16}", actual["RowVersion"]), "Customer SQL row")
    if delta in versions:
        require(versions[delta] == actual["RowVersion"], "rowversion drift")
    versions[delta] = actual["RowVersion"]
    if journals:
        entry = ob["journal"][0]
        require(entry["OperationId"].lower() == row["operation"].lower() and entry["ActorUserId"] == row["actor"]
                and entry["DeploymentEpoch"].lower() == row["epoch"].lower() and entry["ResultId"] == row["target"]
                and entry["OperationKind"] == ("Catalog.customers.Create" if delta == 1 else "Catalog.customers.Update")
                and re.fullmatch("[A-F0-9]{64}", entry["PublicProof"]), "wrong journal identity")
    if terminals:
        entry = ob["terminal"][0]
        require(entry["OperationId"].lower() == row["operation"].lower() and entry["ReasonCode"] == "CatalogConcurrencyConflict"
                and entry["OperatorDatabaseUser"] == "cache02c2_runtime", "wrong terminal identity")
    if state is not None:
        resolution = ob["resolution"]
        require(ob["status"] == 200 and resolution["state"] == state
                and resolution["operationId"].lower() == row["operation"].lower(), "wrong recovered outcome")
        if journals:
            require(resolution["resultId"] == row["target"] and resolution["requestFingerprint"].upper() == ob["journal"][0]["PublicProof"], "wrong recovered journal")
        else:
            require(resolution["requestTargetId"] == row["target"] and "resultId" not in resolution, "wrong negative outcome")
    if scenario == "create":
        require(ob["status"] == 200, "create status")
    if scenario in ("terminal-certificate-fault", "journal-rollback", "post-commit-cleanup"):
        require(ob["status"] != 200, "fault response not demonstrated")
require(len(set(versions.values())) == 4, "missing committed rowversion changes")
require(len({(r["actor"], r["epoch"], r["code"]) for r in recovery}) == 1, "mixed recovery identity")
for i in range(0, 36, 2):
    left, right = lookups[i:i+2]
    require(left["attempt"] == 0 and right["attempt"] == 1, "lookup attempt order")
    for row in (left, right):
        require(row["status"] == 200 and len(row["observed"]) == int(row["expectedPresent"]), "Customer raw lookup")
        if row["expectedPresent"]:
            actual = row["observed"][0]
            require(actual["code"] == row["code"] and actual["name"] == row["expectedName"] and actual["isActive"] is True, "Customer lookup payload")
    require(left["expectedPresent"] == right["expectedPresent"] and left["expectedName"] == right["expectedName"]
            and left["observed"] == right["observed"], "lookup pair disagreement")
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
    events = xe.findall(".//event")
    sequences = [e.findtext("./action[@name='event_sequence']/value") for e in events]
    require(all(s is not None and s.isdigit() for s in sequences) and len(set(sequences)) == len(events), "XE sequence identity")
    statements = [d.findtext("value", "").replace("[", "").replace("]", "") for e in events
                  for d in e.findall("data") if d.get("name") in ("statement", "batch_text")]
    marker = [q for q in statements if re.search(r"\bUPDATE\s+dbo\.CatalogLookupGeneration\b", q, re.I)]
    require(len(marker) == (6 if schema == 22 else 0) and all("Family = 'customers'" in q for q in marker), "wrong marker SQL work")
    require(any("SCOPE_IDENTITY" in q.upper() for q in statements) and not any("@@IDENTITY" in q.upper() for q in statements)
            and any(re.search(r"\bINSERT\s+INTO\s+dbo\.Customers\b", q, re.I) for q in statements)
            and sum(bool(re.search(r"\bUPDATE\b[\s\S]*\bCustomers\b[\s\S]*\bRowVersion\s*=\s*@expected", q, re.I)) for q in statements) >= 4,
            "actual native writer SQL not proven")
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
           "reviewHead": os.environ.get("CACHE02_REVIEW_HEAD"), "candidateOnly": False, "sqlCases": 9, "operationReceipts": 11, "lookupReceipts": 36, "writerSamples": 2400, "pairs": pairs,
           "writerDisposition": "WITHIN_PINNED_TOLERANCE" if passed else "HOLD"}
(evidence / "candidate-summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
print(json.dumps(summary, indent=2))
require(passed, "Customer writer +20% mean/p95 tolerance breached; no waiver")
