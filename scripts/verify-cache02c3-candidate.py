"""Validate independent C3 correctness receipts; no synthetic or missing evidence is PASS."""
import json
import os
import re
import xml.etree.ElementTree as ET
from pathlib import Path

root = Path(os.environ.get("GITHUB_WORKSPACE", "."))
evidence = root / "cache02c3"

def require(condition, message):
    if not condition:
        raise AssertionError(message)

def trx(name, total):
    doc = ET.parse(root / name).getroot()
    counters = doc.find(".//{*}Counters")
    require(counters is not None, name + ": missing counters")
    require({k: int(counters.attrib[k]) for k in ("total", "executed", "passed", "failed", "notExecuted")}
            == {"total": total, "executed": total, "passed": total, "failed": 0, "notExecuted": 0}, name + ": wrong counters")
    results = doc.findall(".//{*}UnitTestResult")
    require(len(results) == total and all(x.get("outcome") == "Passed" for x in results), name + ": wrong raw results")

trx("cache02c3.trx", 11)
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

for row in lookups:
    require(row["probeDelta"] in (1, 2) and row["rawDelta"] in (0, 1), "cache-on lookup probe/raw")
    require(row["probeDelta"] == 1 + row["rawDelta"], "cache-on hit/refill accounting")
    if row["attempt"] == 1:
        require(row["probeDelta"] == 1 and row["rawDelta"] == 0, "warm hit must probe and skip raw read")
print("PASS 02C.3 cache-on SQL correctness 11/11; 11 operation + 36 lookup raw receipts")
