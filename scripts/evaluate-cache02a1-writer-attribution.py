#!/usr/bin/env python3
"""F67-PERF attribution, separate from the unchanged acceptance evaluator."""
import argparse
import collections
import hashlib
import json
import math
import statistics
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

OPS = ("createRollback", "updateRollback", "setActiveRollback")
PHASES = ("OpenBeginMs", "WriteMs", "RollbackMs", "DisposeMs")
TRIGGER_COUNTERS = ("execution_count", "total_worker_time", "total_elapsed_time", "total_logical_reads", "total_logical_writes")
LOG_COUNTERS = ("num_of_writes", "num_of_bytes_written", "io_stall_write_ms")


def require(ok, message):
    if not ok:
        raise ValueError(message)


def load(path):
    return json.loads(path.read_text(encoding="utf-8"))


def num(x, nonnegative=True):
    require(type(x) in (float, int) and math.isfinite(x) and (not nonnegative or x >= 0), f"Invalid number: {x!r}")
    return x


def stats(values):
    a = sorted(num(x, False) for x in values)
    require(a, "No observations")
    return {"n": len(a), "mean": statistics.fmean(a), "p50": a[math.ceil(.5*len(a))-1],
            "p95": a[math.ceil(.95*len(a))-1], "p99": a[math.ceil(.99*len(a))-1], "max": a[-1]}


def field(e, kind, name):
    value = e.findtext(f"{kind}[@name='{name}']/value")
    require(value is not None, f"Missing XE field {kind}.{name}")
    return value


def read_trace(root, stem, apps, waits=False):
    require(load(root / f"{stem}-xe-health.json") == {"dropped_event_count": 0, "dropped_buffer_count": 0}, f"{stem}: XE loss")
    xml = ET.parse(root / f"{stem}-xe.xml").getroot()
    require(xml.tag == "xeRecords" and xml.get("session"), f"{stem}: invalid XE")
    groups = {app: [] for app in apps}
    wait_rows = []
    seqs, files = set(), set()
    for row in xml.findall("record"):
        e = row.find("event")
        require(e is not None and e.get("timestamp") and int(row.attrib["fileOffset"]) >= 0, f"{stem}: malformed XE")
        files.add(row.attrib["fileName"])
        seq = int(field(e, "action", "event_sequence"))
        sid = int(field(e, "action", "session_id"))
        app = field(e, "action", "client_app_name")
        require(seq > 0 and seq not in seqs and sid > 0 and app in groups, f"{stem}: invalid sequence/session/app")
        seqs.add(seq)
        duration = num(int(field(e, "data", "duration")))
        if e.get("name") == "wait_info" and waits:
            require(field(e, "data", "opcode") == "1", f"{stem}: unexpected wait opcode")
            kind = e.findtext("data[@name='wait_type']/text") or field(e, "data", "wait_type")
            wait_rows.append({"seq": seq, "sid": sid, "type": kind, "durationMs": duration,
                              "signalMs": num(int(field(e, "data", "signal_duration")))})
        else:
            require(e.get("name") == "rpc_completed" and field(e, "data", "result") == "0", f"{stem}: unexpected/failed RPC")
            groups[app].append({"seq": seq, "sid": sid, "name": field(e, "data", "object_name"),
                                "durationUs": duration, "cpuUs": num(int(field(e, "data", "cpu_time"))),
                                "reads": num(int(field(e, "data", "logical_reads")))})
    require(seqs == set(range(1, len(seqs)+1)) and seqs and 0 < len(files) < 4, f"{stem}: incomplete XE sequence/rollover")
    all_sids = {r["sid"] for rows in groups.values() for r in rows}
    require(all(w["sid"] in all_sids for w in wait_rows), f"{stem}: unbound wait session")
    return {k: sorted(v, key=lambda x: x["seq"]) for k, v in groups.items()}, wait_rows


def correlate(op, times, rows):
    # Each operation owns a distinct application-tagged pool. Calls are awaited
    # serially. Fail rather than infer a match from a variable command count.
    k = 2 if op == "setActiveRollback" or op.startswith("limit") else 3
    require(len(rows) == k*len(times), f"{op}: wrong RPC count")
    result = []
    for i, elapsed in enumerate(times):
        part = rows[k*i:k*(i+1)]
        require([x["name"] for x in part] == ["sp_reset_connection"]+["sp_executesql"]*(k-1)
                and len({x["sid"] for x in part}) == 1, f"{op}/{i}: ambiguous RPC boundary")
        total = num(elapsed)
        rpc = sum(x["durationUs"] for x in part)/1000
        result.append({"clientMs": total, "rpcMs": rpc, "residualMs": total-rpc,
                       "cpuUs": sum(x["cpuUs"] for x in part), "reads": sum(x["reads"] for x in part)})
    return result


def summarize(rows):
    keys = tuple(rows[0])
    tail = sorted(rows, key=lambda x: x["clientMs"], reverse=True)[:math.ceil(len(rows)*.01)]
    return {"metrics": {k: stats([x[k] for x in rows]) for k in keys},
            "clientTop1PercentMean": {k: statistics.fmean(x[k] for x in tail) for k in keys}}


def deltas(before, after, key, counters):
    a, b = ({x[key]: x for x in side} for side in (before, after))
    require(len(a) == len(before) and len(b) == len(after) and set(a) == set(b), f"{key}: identities changed")
    return {k: sum(num(b[i][k]-a[i][k]) for i in a) for k in counters}


def trigger_delta(before, after, schema, count):
    if schema == 19:
        require(before == after == [], "Unexpected schema19 Product marker trigger")
        return None
    require(before and after, "Missing cached trigger stats")
    a = {x["planHandle"]: x for x in before}
    for x in after:
        require(x["planHandle"] in a and x["cached_time"] == a[x["planHandle"]]["cached_time"]
                and x["object_id"] == a[x["planHandle"]]["object_id"], "Trigger recompiled/evicted; attribution inconclusive")
        require(ET.fromstring(x["planXml"]).tag.endswith("ShowPlanXML"), "Missing cached trigger execution plan")
    d = deltas(before, after, "planHandle", TRIGGER_COUNTERS)
    require(d["execution_count"] == count, "Trigger execution count does not match measured writes")
    return {**d, "perExecution": {k: v/count for k,v in d.items() if k != "execution_count"}}


def runner_delta(before, after):
    def cpu(text):
        return {parts[0]: int(parts[1]) for line in (text or "").splitlines()
                if len(parts := line.split()) == 2 and parts[1].isdigit()}
    a,b = cpu(before["cgroupCpu"]),cpu(after["cgroupCpu"])
    require(before["frequency"] == after["frequency"] and after["timestamp"] >= before["timestamp"], "Runner monotonic clock mismatch")
    return {"wallMs": 1000*(after["timestamp"]-before["timestamp"])/before["frequency"],
            "processCpuMs": num(after["processCpuMs"]-before["processCpuMs"]),
            "gc": [num(y-x) for x,y in zip(before["gc"],after["gc"])],
            "cgroupCpuDelta": {k:b[k]-a[k] for k in a.keys() & b.keys() if b[k]>=a[k]} or None,
            "cpuPressureBefore": before["cpuPressure"], "cpuPressureAfter": after["cpuPressure"]}


def historical(root):
    # Independent RPC-duration decomposition of the original 24,000-sample
    # acceptance evidence. Includes all five operations; never substitutes
    # this decomposition for the original paired/mixed evaluator.
    raw = collections.defaultdict(list)
    for pair in range(1,7):
        for pos,schema in enumerate(([19,20] if pair%2 else [20,19]),1):
            stem = f"pair-{pair}-position-{pos}-schema-{schema}"
            d = load(root / f"{stem}-samples.json")
            require((d["pair"],d["position"],d["schema"],d["count"]) == (pair,pos,schema,400), "Paired block mismatch")
            groups,_ = read_trace(root,stem,list(d["applications"].values()))
            for op,app in d["applications"].items():
                require(len(d["samples"][op])==400,"Paired sample count")
                raw[schema,op].extend(correlate(op,d["samples"][op],groups[app]))
    require(len(raw)==10 and all(len(v)==2400 for v in raw.values()), "Incomplete acceptance decomposition")
    return {f"{s}/{op}":summarize(v) for (s,op),v in raw.items()}


def diagnostic(root, protocol_path):
    droot = root/"writer-attribution"
    p = load(protocol_path)
    require(p["version"]==1 and p["order"]==[[19,20],[20,19]]*2 and tuple(p["operations"])==OPS
            and p["warmupPerBlock"]==20 and p["samplesPerBlock"]==200, "Diagnostic protocol mismatch")
    require((droot/"protocol.json").read_bytes()==protocol_path.read_bytes(), "Diagnostic protocol bytes differ")
    digest=hashlib.sha256(protocol_path.read_bytes()).hexdigest()
    require((droot/"protocol.sha256").read_text().split()[0]==digest,"Diagnostic protocol digest differs")
    trx=ET.parse(root/"writer-attribution.trx")
    c=trx.find(".//{*}Counters")
    require(c is not None and all(c.get(k)==v for k,v in {"total":"1","executed":"1","passed":"1","failed":"0","notExecuted":"0"}.items()), "Attribution TRX did not pass")
    results=trx.findall(".//{*}UnitTestResult")
    require(len(results)==1 and "AttributeWriterPhasesAndServerWork" in results[0].get("testName","") and results[0].get("outcome")=="Passed","Wrong attribution test identity")
    require(load(droot/"complete.json")=={"pairs":4,"blocks":24,"samples":4800,"fixtureUnchanged":True,"generationUnchanged":True},"Missing complete diagnostic receipt")
    metadata=load(droot/"wait-metadata.json")
    require({"duration","opcode","wait_type","signal_duration"} <= {x["name"] for x in metadata},"Missing wait event metadata")
    blocks,raw,apps=[],collections.defaultdict(list),set()
    for pair,schemas in enumerate(p["order"],1):
        for pos,schema in enumerate(schemas,1):
            for op in OPS:
                stem=f"block-{pair}-{pos}-{schema}-{op}"
                b=load(droot/f"{stem}-samples.json")
                require((b["pair"],b["position"],b["schema"],b["op"],b["warmup"],b["count"])==(pair,pos,schema,op,20,200),f"{stem}: wrong identity")
                app=b["app"]
                require(app not in apps and len(b["samples"])==200,f"{stem}: duplicate app/missing samples")
                apps.add(app)
                groups,waits=read_trace(droot,stem,[app],waits=True)
                correlated=correlate(op,[x["TotalMs"] for x in b["samples"]],groups[app])
                for sample,row in zip(b["samples"],correlated):
                    phases={k:num(sample[k]) for k in PHASES}
                    require(math.isclose(sum(phases.values()),sample["TotalMs"],abs_tol=.001),f"{stem}: phase clock mismatch")
                    row.update(phases)
                raw[schema,op].extend(correlated)
                before,after=b["before"],b["after"]
                require(before["log"] and after["log"] and before["schedulers"] and after["schedulers"],f"{stem}: missing SQL snapshot")
                by_type={}
                for w in waits:
                    item=by_type.setdefault(w["type"],{"count":0,"durationMs":0,"signalMs":0})
                    item["count"]+=1
                    item["durationMs"]+=w["durationMs"]
                    item["signalMs"]+=w["signalMs"]
                blocks.append({"pair":pair,"schema":schema,"op":op,"summary":summarize(correlated),
                               "trigger":trigger_delta(before["trigger"],after["trigger"],schema,200),
                               "log":deltas(before["log"],after["log"],"file_id",LOG_COUNTERS),
                               "waits":by_type,"runner":runner_delta(before["runner"],after["runner"]),
                               "schedulerBefore":before["schedulers"],"schedulerAfter":after["schedulers"]})
    require(len(raw)==6 and all(len(v)==800 for v in raw.values()),"Incomplete phase evidence")
    return {"status":"DIAGNOSTIC_COMPLETE","protocolSha256":digest,"samples":4800,"blocks":blocks,
            "pooled":{f"{s}/{op}":summarize(v) for (s,op),v in raw.items()}}


def main():
    parser=argparse.ArgumentParser()
    parser.add_argument("--root",type=Path,required=True)
    parser.add_argument("--protocol",type=Path,required=True)
    a=parser.parse_args()
    report={"status":"EVIDENCE_INVALID","scope":"Diagnostic only; not a tolerance waiver or causal proof"}
    try:
        report["originalRpcDecomposition"]=historical(a.root)
        report.update(diagnostic(a.root,a.protocol))
    except Exception as e:
        report["error"]=f"{type(e).__name__}: {e}"
    (a.root/"writer-attribution-report.json").write_text(json.dumps(report,indent=2,allow_nan=False)+"\n",encoding="utf-8")
    print("CACHE02_WRITER_ATTRIBUTION:",report["status"],report.get("error",""))
    return 0 if report["status"]=="DIAGNOSTIC_COMPLETE" else 1


if __name__=="__main__":
    sys.exit(main())
