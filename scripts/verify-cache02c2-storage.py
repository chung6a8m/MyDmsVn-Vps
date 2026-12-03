"""F75-04 storage attribution and C3 low-rate review. No performance waiver."""
import importlib.util
import json
import math
import os
from pathlib import Path
import re
import statistics
import sys
import xml.etree.ElementTree as ET


def load_module(name, filename):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(filename))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


c2 = load_module("customer_primary", "verify-cache02c2-primary.py")
diagnostic = load_module("customer_diagnostic", "verify-cache02c2-writer-diagnostics.py")
p = c2.primary
require = p.require
SIZES = {"ROWS": 8192, "LOG": 16384}  # 64/128 MiB; fixed before provisioning
GROWTH = 8192  # 64 MiB, still enabled; no growth admitted within measured blocks
WARMUP, COUNT, WINDOW, ROUNDS = 50, 400, 100, 4
FOLDER = "cache02c2-storage-attribution"
COUNTERS = ("Log Flushes/sec", "Log Bytes Flushed/sec", "Log Growths")
FINGERPRINT = diagnostic.FINGERPRINT


def read(path):
    return json.loads(path.read_text(encoding="utf-8"))


def file_config(sql):
    files = p.indexed(sql["files"], "type")
    require(set(files) == set(SIZES), "expected one data and one log file")
    require(len({v["fileId"] for v in files.values()}) == 2, "file identity")
    for kind, pages in SIZES.items():
        row = files[kind]
        require(p.integer(row["fileId"]) and row["fileId"] > 0
                and row["sizePages"] == pages and row["growth"] == GROWTH
                and row["percentGrowth"] is False, "uncontrolled storage or file growth")
        require(all(p.integer(row[k]) for k in p.IO), "invalid file I/O counter")
    require(sql["delayedDurability"] == "DISABLED", "durable commit required")
    return files


def log_counters(log):
    rows = p.indexed(log["counters"], "name")
    require(set(rows) == set(COUNTERS), "missing/extra log counters")
    for name, row in rows.items():
        require(p.integer(row["value"]) and p.integer(row["type"]) and row["type"] > 0,
                "invalid log counter")
        if name != "Log Growths":
            require(row["type"] in (272696320, 272696576), "noncumulative flush counter")
    return rows


def log_deltas(before, after):
    a, b = log_counters(before), log_counters(after)
    result = {}
    for key in COUNTERS:
        require(a[key]["type"] == b[key]["type"] and b[key]["value"] >= a[key]["value"],
                "log counter reset/type drift")
        result[key] = b[key]["value"] - a[key]["value"]
    require(result["Log Growths"] == 0, "log grew during diagnostic window")
    require(result["Log Flushes/sec"] > 0 and result["Log Bytes Flushed/sec"] > 0,
            "no observed durable log flush activity")
    return result


def phases(rows, start, n, frequency, lo, hi):
    require(p.integer(frequency) and frequency > 0 and len(rows) == n, "sample inventory")
    out = {k: [] for k in ("beginSetup", "execute", "commit", "total")}
    for index, row in enumerate(rows, start):
        t = [row[k] for k in ("beginTicks", "executeTicks", "commitTicks", "endTicks")]
        require(row["index"] == index and all(p.integer(v) for v in t)
                and lo <= t[0] <= t[1] <= t[2] < t[3] <= hi, "sample chronology")
        lo = t[3]
        for key, ticks in zip(out, (t[1]-t[0], t[2]-t[1], t[3]-t[2], t[3]-t[0])):
            out[key].append(ticks*1000/frequency)
    return out


def storage_state(s, d):
    w, log = s["writer"], s["log"]
    sql = w["sql"]
    require(all(p.integer(s[k]) for k in ("startTicks", "endTicks"))
            and s["startTicks"] <= w["observedTicks"] <= s["endTicks"]
            and w["spid"] == d["spid"] and w["connectionId"] == d["connectionId"],
            "snapshot chronology/session")
    require(sql["databaseName"] == d["database"] and sql["engine"] == d["engine"]
            and p.integer(sql["databaseId"]) and sql["databaseId"] > 0, "snapshot database/engine")
    file_config(sql)
    log_counters(log)
    require(isinstance(log["serverStart"], str) and len(log["serverStart"]) >= 19,
            "missing SQL start identity")
    space, vlf = log["space"], log["vlf"]
    require(all(p.integer(space[k]) for k in ("totalBytes", "usedBytes"))
            and 0 < space["totalBytes"] <= SIZES["LOG"]*8192
            and space["totalBytes"]-space["usedBytes"] >= 32*1024*1024, "insufficient log headroom")
    require(p.integer(vlf["totalVlf"]) and p.integer(vlf["activeVlf"])
            and 0 < vlf["activeVlf"] <= vlf["totalVlf"], "invalid VLF observation")
    require(type(s["generation"]) is int and (s["generation"] == -1 if d["schema"] == 21
            else s["generation"] >= 0) and p.integer(s["product"]) and p.integer(s["warehouse"]),
            "invalid generation")
    require(isinstance(w["waits"], list) and len(w["gcCollections"]) == 3
            and all(p.integer(v) for v in w["gcCollections"]) and p.integer(w["allocatedBytes"]),
            "missing session or process counters")


def window(a, b, d, start, n, rows):
    storage_state(a, d)
    storage_state(b, d)
    require(a["endTicks"] <= b["startTicks"], "overlapping snapshots")
    x, y = a["writer"], b["writer"]
    sa, sb = x["sql"], y["sql"]
    require(sa["databaseId"] == sb["databaseId"]
            and all(sa[k] == sb[k] for k in p.SETTINGS), "database settings drift")
    require(a["log"]["serverStart"] == b["log"]["serverStart"]
            and a["log"]["vlf"]["totalVlf"] == b["log"]["vlf"]["totalVlf"],
            "SQL restart or VLF layout drift")
    require(a["product"] == b["product"] and a["warehouse"] == b["warehouse"]
            and b["generation"] == (a["generation"] + n if d["schema"] == 22 else -1),
            "window generation mismatch")
    aa, bb = file_config(sa), file_config(sb)
    require(all(aa[k]["fileId"] == bb[k]["fileId"] for k in SIZES), "file identity drift")
    io = {k: p.counters(aa[k], bb[k], p.IO) for k in SIZES}
    waits = diagnostic.base.wait_deltas(x["waits"], y["waits"])
    require(all(v >= u for u,v in zip(x["gcCollections"],y["gcCollections"])), "GC reset")
    allocated = p.counters(x,y,("allocatedBytes",))["allocatedBytes"]
    flush = log_deltas(a["log"], b["log"])
    ph = phases(rows, start, n, d["tickFrequency"], a["endTicks"], b["startTicks"])
    return {"startIndex":start,"count":n,"phaseMs":{k:p.stats(v) for k,v in ph.items()},
            "commitSumMs":sum(ph["commit"]), "commitAtLeast10Ms":sum(v>=10 for v in ph["commit"]),
            "logCounterDeltas":flush, "fileIoDeltas":io, "waitDeltas":waits,
            "logSpaceBefore":a["log"]["space"],"logSpaceAfter":b["log"]["space"],
            "vlfBefore":a["log"]["vlf"],"vlfAfter":b["log"]["vlf"],
            "gcDelta":[v-u for u,v in zip(x["gcCollections"],y["gcCollections"])],
            "allocatedBytes":allocated}


def fixture(d, r, s, source, checkout):
    rows = json.loads(d["fixtureBefore"])
    require(rows == json.loads(d["fixtureAfter"]), "fixture not restored")
    # Reuse the exact 501-row post-C2 business oracle with actual receipt fields.
    rows = [{k[0].lower()+k[1:]:v for k,v in row.items()} for row in rows]
    diagnostic.validate_preflight(dict(round=r,schema=s,passed=True,stage="complete",failureType=None,
        sourceSha=source,checkoutSha=checkout,database=d["database"],observedDatabase=d["database"],
        expectedFingerprint=FINGERPRINT[s],fingerprint=d["fingerprint"],engine=d["engine"],
        schemaVersions=d["schemaVersions"],fluentVersions=d["fluentVersions"],rows=rows),
        r,s,source,checkout)


def logical_work(d):
    require(d["logicalWorkCount"]==10 and len(d["logicalSamples"])==10,"logical work inventory")
    a,b=d["logicalBefore"],d["logicalAfter"]
    require(a["product"]==b["product"] and a["warehouse"]==b["warehouse"]
            and all(p.integer(a[k]) for k in ("product","warehouse"))
            and (p.integer(a["generation"]) and b["generation"]==a["generation"]+10 if d["schema"]==22
                 else a["generation"]==b["generation"]==-1),"logical work committed marker proof")
    ids=set()
    rows=d["logicalSamples"]
    for i,row in enumerate(rows):
        require(row["index"]==i and p.integer(row["transactionId"]) and row["transactionId"]>0
                and row["transactionId"] not in ids and p.integer(row["logRecordCount"]) and row["logRecordCount"]>0
                and p.integer(row["logBytesUsed"]) and row["logBytesUsed"]>0
                and p.integer(row["logBytesReserved"]),"invalid active transaction log work")
        ids.add(row["transactionId"])
    return {k:p.stats([x[k] for x in rows]) for k in ("logRecordCount","logBytesUsed","logBytesReserved")}


def validate(d, r, s, source, checkout):
    require(d["round"] == r and d["schema"] == s and d["complete"] is True
            and d["warmup"] == WARMUP and d["count"] == COUNT and d["window"] == WINDOW
            and d["sourceSha"] == source and d["checkoutSha"] == checkout
            and all(re.fullmatch("[0-9a-f]{40}", v) for v in (source,checkout)), "block identity")
    require(p.integer(d["spid"]) and d["spid"] > 0 and
            re.fullmatch(r"cache02c2_storage_[0-9a-f]{32}",d["application"]) and
            re.fullmatch(r"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}",d["connectionId"])
            and d["connectionId"] != "00000000-0000-0000-0000-000000000000", "writer identity")
    fixture(d,r,s,source,checkout)
    ss, rows = d["snapshots"], d["samples"]
    require(len(ss) == 6 and len(rows) == WARMUP+COUNT and p.integer(d["readyTicks"])
            and d["readyTicks"] <= ss[0]["startTicks"], "window inventory/preflight")
    windows = [window(ss[0],ss[1],d,-WARMUP,WARMUP,rows[:WARMUP])]
    for i in range(COUNT//WINDOW):
        offset = WARMUP+i*WINDOW
        windows.append(window(ss[i+1],ss[i+2],d,i*WINDOW,WINDOW,rows[offset:offset+WINDOW]))
    whole = phases(rows[WARMUP:],0,COUNT,d["tickFrequency"],ss[1]["endTicks"],ss[-1]["startTicks"])
    return dict(round=r,schema=s,windows=windows,phaseMs={k:p.stats(v) for k,v in whole.items()},
        logicalLogWork=logical_work(d),
        startTicks=ss[0]["startTicks"],endTicks=ss[-1]["endTicks"],application=d["application"],
        connectionId=d["connectionId"],engine=d["engine"],runnerImage=d["runnerImage"],
        settings={k:ss[0]["writer"]["sql"][k] for k in p.SETTINGS},
        serverStart=ss[0]["log"]["serverStart"],totalVlf=ss[0]["log"]["vlf"]["totalVlf"])


def correlation(rows):
    # Window-level association only; no per-write causal allocation of wait/I/O.
    y = [r["commitSumMs"] for r in rows]
    metrics = {
        "writeLogMs":[r["waitDeltas"].get("WRITELOG",{}).get("waitMs",0) for r in rows],
        "osFlushWaitMs":[r["waitDeltas"].get("PREEMPTIVE_OS_FLUSHFILEBUFFERS",{}).get("waitMs",0) for r in rows],
        "logWriteStallMs":[r["fileIoDeltas"]["LOG"]["writeStallMs"] for r in rows],
        "logFlushes":[r["logCounterDeltas"]["Log Flushes/sec"] for r in rows],
        "logBytesFlushed":[r["logCounterDeltas"]["Log Bytes Flushed/sec"] for r in rows],
    }
    return {key:statistics.correlation(y,x) if len(set(y))>1 and len(set(x))>1 else None
            for key,x in metrics.items()}


def storage(root, source, checkout):
    # Primary gate remains independent. Even red performance must preserve all
    # six receipts; only validate the new fixed storage precondition here.
    primary = []
    for r in range(1,4):
        for s in (21,22):
            d = read(root/"cache02c2"/f"writer-r{r}-schema{s}.json")
            result = c2.validate(d,r,s,source,checkout)
            for key in ("observationBefore","observationAfter"):
                file_config(d[key]["sql"])
            primary.append(result)
    folder = root/FOLDER
    trx = ET.parse(root/(FOLDER+".trx")).getroot()
    counters, results = trx.find(".//{*}Counters"), trx.findall(".//{*}UnitTestResult")
    require(counters is not None and all(counters.get(k)==v for k,v in
        {"total":"1","executed":"1","passed":"1","failed":"0","notExecuted":"0"}.items())
        and len(results)==1 and results[0].get("outcome")=="Passed"
        and "AttributeCustomerCommitStorageWindows" in results[0].get("testName",""), "storage TRX")
    expected = [(r,s) for r in range(1,ROUNDS+1) for s in ((21,22) if r%2 else (22,21))]
    require({x.stem for x in folder.glob("r*.json")}=={f"r{r}-schema{s}" for r,s in expected},
            "storage block inventory")
    blocks = [validate(read(folder/f"r{r}-schema{s}.json"),r,s,source,checkout) for r,s in expected]
    require(all(a["endTicks"]<=b["startTicks"] for a,b in zip(blocks,blocks[1:])), "wrong AB/BA order")
    for key in ("application","connectionId"):
        require(len({b[key] for b in blocks})==8, "reused diagnostic connection/application")
    for key in ("engine","runnerImage","settings","serverStart","totalVlf"):
        require(len({json.dumps(b[key],sort_keys=True) for b in blocks})==1, "unmatched storage protocol: "+key)
    require(all(b["engine"]==blocks[0]["engine"] and b["settings"]==blocks[0]["settings"]
                and b["runnerImage"]==blocks[0]["runnerImage"] for b in primary), "primary/storage mismatch")
    pairs = []
    for r in range(1,ROUNDS+1):
        a,b = (next(v for v in blocks if v["round"]==r and v["schema"]==s) for s in (21,22))
        pairs.append({"round":r,"phaseRatios":{phase:{k:b["phaseMs"][phase][k]/v
            for k,v in values.items() if v>0} for phase,values in a["phaseMs"].items()},
            "logicalWorkMeanRatios":{k:b["logicalLogWork"][k]["mean"]/v["mean"]
                for k,v in a["logicalLogWork"].items() if v["mean"]>0}})
    windows = {s:[w for b in blocks if b["schema"]==s for w in b["windows"][1:]] for s in (21,22)}
    summary = dict(sourceSha=source,checkoutSha=checkout,protocol="F75-04-presized-v1",primary=primary,
        blocks=blocks,pairs=pairs,measuredWrites=3200,warmupWrites=400,measuredWindows=32,untimedLogicalWorkCommits=80,
        correlations={"schema21":correlation(windows[21]),"schema22":correlation(windows[22]),
            "combined":correlation(windows[21]+windows[22])},
        disposition="DIAGNOSTIC_ONLY_NO_C2_WRITER_WAIVER",
        note="Raw DB counters include observer/background activity. Window correlations are not causal; no retries or sample exclusions.")
    (folder/"storage-summary.json").write_text(json.dumps(summary,indent=2),encoding="utf-8")
    print("PASS storage attribution inventory: six primary storage checks, eight blocks, 32 measured windows, 80 untimed logical-work commits; C2 gate unchanged.")


def c3_pair(a,b,r,scope):
    for d,mode in ((a,"off"),(b,"on")):
        require(d["round"]==r and d["scope"]==scope and d["mode"]==mode
                and d["schema"]==22 and d["ratePerMille"]==1 and d["count"]==2000
                and d["complete"] is True and d["traced"] is False and d["pooling"] is True
                and len(d["samples"])==2000 and len(d["writers"])==2, "low-rate block inventory")
        selected = ("products,warehouses,customers" if mode=="on" else "products,warehouses") if scope=="mixed" else ("customers" if mode=="on" else "")
        require(d["selected"]==selected,"low-rate family selection")
        g=d["before"]
        for i,w in enumerate(d["writers"]):
            next_g=[g[0],g[1],g[2]+1]
            require(w["index"]==1000*i and p.positive(w["ms"]) and w["before"]==g and w["after"]==next_g,"low-rate writer schedule/marker")
            g=next_g
        require(d["after"]==g,"low-rate final marker")
        require(len(d["gc"])==3 and all(p.integer(v) for v in d["gc"]),"GC inventory")
        for i,x in enumerate(d["samples"]):
            f="customers" if scope=="customer" or i%2==0 else "products" if i%4==1 else "warehouses"
            require(x["index"]==i and x["family"]==f and p.positive(x["ms"]),"low-rate read inventory")
    require(a["fingerprints"]==b["fingerprints"],"low-rate payload mismatch")
    x,y=([w["ms"] for w in d["writers"]] for d in (a,b))
    wa,wb=p.stats(x),p.stats(y)
    ratios={k:wb[k]/wa[k] for k in wa}
    return dict(round=r,scope=scope,offWriterSamples=a["writers"],onWriterSamples=b["writers"],
        offWriterStats=wa,onWriterStats=wb,writerRatios=ratios,
        writerWithinC1Reference=ratios["mean"]<=1.2 and ratios["p95"]<=1.2,
        offCustomerReads=p.stats([z["ms"] for z in a["samples"] if z["family"]=="customers"]),
        onCustomerReads=p.stats([z["ms"] for z in b["samples"] if z["family"]=="customers"]),
        offGc=a["gc"],onGc=b["gc"])


def c3(root,source,checkout):
    folder=root/"cache02c3"/"benchmark"
    summary=read(folder/"summary.json")
    require(summary["sourceSha"]==source and summary["checkoutSha"]==checkout
            and summary["workloadBlocks"]==80 and summary["focusedBlocks"]==36
            and len(summary["timingPairs"])==30 and len(summary["focusedPairs"])==18
            and len(summary["xe"])==26,"C3 verified summary identity")
    pairs=[c3_pair(read(folder/f"r{r}-{scope}-1-off.json"),read(folder/f"r{r}-{scope}-1-on.json"),r,scope)
           for r in range(1,4) for scope in ("customer","mixed")]
    (folder/"writer-low-rate-review.json").write_text(json.dumps(dict(sourceSha=source,checkoutSha=checkout,
        pairs=pairs,writerSamples=24,disposition="REVIEW_REQUIRED_NO_EXPANDED_OWNER_WAIVER",
        note="Two committed writes per block on schema22; no per-write wait/commit telemetry or stable tail estimate. Preserve all samples and require separate disposition of new adverse observations."),indent=2),encoding="utf-8")
    print("PASS low-rate writer evidence inventory: six pairs/24 writes; no automatic performance qualification.")


if __name__=="__main__":
    require(len(sys.argv)==2 and sys.argv[1] in ("storage","c3"),"expected storage or c3 mode")
    (storage if sys.argv[1]=="storage" else c3)(Path.cwd(),os.environ["CACHE02_REVIEW_HEAD"],os.environ["GITHUB_SHA"])
