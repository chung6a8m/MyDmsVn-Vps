"""F75-04: separate committed Customer writer attribution; never waive C2."""
import importlib.util
import json
import os
import re
import uuid
import xml.etree.ElementTree as ET
from pathlib import Path

spec = importlib.util.spec_from_file_location(
    "warehouse_diagnostics", Path(__file__).with_name("verify-cache02b2-writer-diagnostics.py"))
base = importlib.util.module_from_spec(spec)
spec.loader.exec_module(base)
require, integer = base.require, base.integer
WARMUP, COUNT = base.WARMUP, base.COUNT
FOLDER = "cache02c2-writer-diagnostics"
FINGERPRINT = {
    21: "306D35438763717A5DBD66FCC1304E184B736B72CC03505F4BB4D773D12C03A9",
    22: "A77406B75FB049E1FEB0BE51555AF80AB4B7184F4214DD85AA9D741046E5CC53",
}


def validate_preflight(p, r, schema, source, checkout):
    require(schema in FINGERPRINT and p["round"] == r and p["schema"] == schema
            and p["passed"] is True and p["stage"] == "complete" and p["failureType"] is None,
            "failed Customer fixture preflight")
    require(all(re.fullmatch(r"[0-9a-f]{40}", x) for x in (source, checkout))
            and p["sourceSha"] == source and p["checkoutSha"] == checkout, "fixture source/checkout identity")
    database = "MyDmsVnVps07bCiCache02C2" + ("Baseline" if schema == 21 else "Candidate")
    require(p["database"] == p["observedDatabase"] == database
            and p["expectedFingerprint"] == p["fingerprint"] == FINGERPRINT[schema]
            and p["schemaVersions"] == p["fluentVersions"] == schema
            and isinstance(p["engine"], str) and p["engine"].startswith("16."), "fixture schema/database/engine")
    rows = p["rows"]
    require(isinstance(rows, list) and len(rows) == 501, "post-C2 fixture row count")
    # Independent oracle: exactly the 500 original seed rows and the committed
    # inactive C2-NATIVE proof. C2-ROLLBACK and every extra code are forbidden.
    expected = {
        f"C2-{i:03d}": (f"Customer {i}", None, None, None, i % 10 != 0)
        for i in range(1, 501)
    }
    expected["C2-NATIVE"] = ("Updated", "Changed address", "111", "002", False)
    ids = set()
    for row in rows:
        require(isinstance(row, dict) and set(row) == {
            "customerId", "code", "name", "address", "phone", "taxCode", "isActive"
        }, "fixture row shape")
        customer_id, code = row["customerId"], row["code"]
        require(integer(customer_id) and customer_id > 0 and customer_id not in ids,
                "invalid/repeated fixture CustomerId")
        require(isinstance(code, str) and code in expected, "unexpected/repeated fixture code")
        require(type(row["isActive"]) is bool and tuple(row[k] for k in
                ("name", "address", "phone", "taxCode", "isActive")) == expected.pop(code),
                "fixture row differs from post-C2 oracle")
        ids.add(customer_id)
    require(not expected, "missing fixture codes")


def validate_receipt(d, r, schema, source, checkout):
    require(schema in FINGERPRINT and d["round"] == r and d["schema"] == schema
            and d["complete"] is True and d["warmup"] == WARMUP and d["count"] == COUNT,
            "diagnostic block identity")
    require(all(re.fullmatch(r"[0-9a-f]{40}", x) for x in (source, checkout))
            and d["sourceSha"] == source and d["checkoutSha"] == checkout, "source/checkout identity")
    require(d["database"] == "MyDmsVnVps07bCiCache02C2" + ("Baseline" if schema == 21 else "Candidate")
            and d["fingerprint"] == FINGERPRINT[schema] and d["engine"].startswith("16."), "schema/database/engine")
    require(integer(d["spid"]) and d["spid"] > 0
            and re.fullmatch(r"cache02_[0-9a-f]{32}_writer", d["application"])
            and uuid.UUID(d["connectionId"]).int != 0, "writer session identity")
    for family in ("product", "warehouse"):
        require(integer(d[family + "Before"]) and d[family + "Before"] == d[family + "After"],
                "changed unrelated family generation")
    g0, g1 = d["generationBefore"], d["generationAfter"]
    require((integer(g0) and g1 == g0 + WARMUP + COUNT) if schema == 22
            else (type(g0) is int and type(g1) is int and g0 == g1 == -1), "Customer generation")
    phases = base.phase_stats(d)
    a, b, c = (d[k] for k in ("preflightTicks", "waitsBeforeTicks", "waitsAfterTicks"))
    rows = d["samples"]
    require(all(integer(x) and x > 0 for x in (a,b,c))
            and a <= rows[0]["beginTicks"] and rows[WARMUP-1]["endTicks"] <= b <= rows[WARMUP]["beginTicks"]
            and rows[-1]["endTicks"] <= c, "preflight/wait chronology")
    require(isinstance(d["waitsBefore"], list) and isinstance(d["waitsAfter"], list), "explicit wait arrays required")
    waits = base.wait_deltas(d["waitsBefore"], d["waitsAfter"])
    return phases, waits


def verify_trace(path, d):
    root = ET.parse(path).getroot()
    require(root.get("application") == d["application"]
            and root.get("droppedEvents") == root.get("droppedBuffers") == "0", "XE identity/drops")
    events = root.findall(".//event")
    def value(e, kind, name):
        return e.findtext(f"{kind}[@name='{name}']/value") or ""
    seq = [value(e, "action", "event_sequence") for e in events]
    require(events and all(x.isdigit() for x in seq) and len(seq) == len(set(seq)), "XE event identity")
    require(all(value(e,"action","client_app_name") == d["application"]
                and value(e,"action","session_id") == str(d["spid"]) for e in events), "XE attribution")
    def sql(e):
        return value(e,"data","statement").replace("[","").replace("]","")
    rpc = [e for e in events if e.get("name") == "rpc_completed"
           and re.search(r"\bUPDATE\s+dbo\.Customers\s+SET\s+Name\s*=",sql(e),re.I)
           and "C2-500" in sql(e)]
    marker = [e for e in events if e.get("name") == "sp_statement_completed"
              and re.search(r"\bUPDATE\s+dbo\.CatalogLookupGeneration\b[\s\S]*Family\s*=\s*'customers'",sql(e),re.I)]
    require(len(rpc) == WARMUP + COUNT, "missing committed Customer diagnostic RPCs")
    require(len(marker) == (WARMUP + COUNT if d["schema"] == 22 else 0)
            and all(value(e,"data","row_count") == "1" for e in marker), "wrong Customer marker statement work")
    def work(items):
        result = {}
        for k in ("duration","cpu_time","logical_reads","writes"):
            values = [value(e,"data",k) for e in items]
            require(all(v.isdigit() for v in values), f"missing SQL work {k}")
            result[k] = sum(map(int,values))
        return result
    # RPC work includes nested SQL; do not add the two categories together.
    return {"events":len(events),"updateRpc":len(rpc),"nestedMarkerStatements":len(marker),
            "inclusiveRpcWork":work(rpc),"nestedMarkerWork":work(marker)}


def verify(root, source, checkout):
    root = Path(root)
    trx = ET.parse(root / (FOLDER + ".trx")).getroot()
    c = trx.find(".//{*}Counters")
    results = trx.findall(".//{*}UnitTestResult")
    require(c is not None and all(c.get(k) == v for k,v in
            {"total":"1","executed":"1","passed":"1","failed":"0","notExecuted":"0"}.items())
            and len(results) == 1 and results[0].get("outcome") == "Passed"
            and "AttributeCommittedCustomerUpdatesWithoutReplacingPrimaryGate" in results[0].get("testName",""),
            "missing or failing Customer diagnostic TRX")
    folder = root / FOLDER
    names = {f"r{r}-schema{s}" for r in range(1,4) for s in (21,22)}
    require({p.stem for p in folder.glob("r*.json")} == names
            and {p.parent.name for p in folder.glob("*/writer-events.xml")} == names
            and {p.stem for p in folder.glob("preflight-*.json")} == {"preflight-" + n for n in names},
            "incomplete/extra Customer diagnostic inventory")
    blocks = []
    for r in range(1,4):
        for s in (21,22):
            name = f"r{r}-schema{s}"
            p = json.loads((folder / ("preflight-" + name + ".json")).read_text(encoding="utf-8"))
            validate_preflight(p,r,s,source,checkout)
            d = json.loads((folder / (name + ".json")).read_text(encoding="utf-8"))
            phases, waits = validate_receipt(d,r,s,source,checkout)
            require(d["engine"] == p["engine"], "fixture/writer engine mismatch")
            trace = verify_trace(folder / name / "writer-events.xml",d)
            blocks.append({"round":r,"schema":s,"engine":d["engine"],"application":d["application"],
                           "connectionId":d["connectionId"],"measuredPhaseMs":phases,"sessionWaitDeltas":waits,
                           "traceIncludingWarmup":trace})
    require(len({d["application"] for d in blocks}) == len({d["connectionId"] for d in blocks}) == 6
            and len({d["engine"] for d in blocks}) == 1, "mixed trace identity")
    (folder / "summary.json").write_text(json.dumps({
        "sourceSha":source,"checkoutSha":checkout,"blocks":blocks,"warmupWrites":300,"measuredWrites":600,"rawXe":6,
        "fixturePreflightReceipts":6,"fixtureRowsPerBlock":501,
        "disposition":"DIAGNOSTIC_ONLY_NO_C2_WRITER_WAIVER",
        "note":"Separate traced commits; XE includes warmups; session waits cover measured interval only. Inclusive and nested work are not additive."
    },indent=2),encoding="utf-8")
    print("PASS F75-04 Customer committed writer attribution: 6 blocks, 600 measured + 300 warmup commits, 6 XE; C2 gate unchanged")


if __name__ == "__main__":
    verify(Path.cwd(),os.environ["CACHE02_REVIEW_HEAD"],os.environ["GITHUB_SHA"])
