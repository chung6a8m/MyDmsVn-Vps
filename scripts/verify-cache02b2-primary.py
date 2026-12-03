"""F75-01 primary timing attribution; never a replacement for the +20% gate."""
import json
import math
import os
from pathlib import Path
import re
import statistics

WARMUP, COUNT = 50, 400
SETTINGS = ("recoveryModel", "delayedDurability", "compatibilityLevel",
            "readCommittedSnapshot", "snapshotIsolation")
IO = ("reads", "bytesRead", "readStallMs", "writes", "bytesWritten", "writeStallMs")

def require(ok, message):
    if not ok:
        raise ValueError(message)

def integer(v):
    return type(v) is int and v >= 0

def positive(v):
    return type(v) in (int, float) and math.isfinite(v) and v > 0

def stats(values):
    values = sorted(values)
    return {"mean": statistics.mean(values),
            **{key: values[math.ceil(q*len(values))-1] for key, q in
               (("p50", .5), ("p95", .95), ("p99", .99))}}

def indexed(rows, key):
    result = {}
    for row in rows:
        require(row[key] not in result, "duplicate observation identity")
        result[row[key]] = row
    return result

def counters(before, after, keys):
    require(all(integer(before[k]) and integer(after[k]) and after[k] >= before[k]
                for k in keys), "negative or reset observation counters")
    return {k: after[k]-before[k] for k in keys}

def validate(d, round_number, schema, source_sha, checkout_sha, *, expected_database=None):
    require(d["round"] == round_number and d["schema"] == schema and
            d["warmup"] == WARMUP and d["count"] == COUNT and d["complete"] is True,
            "primary block identity/completion")
    require(d["sourceSha"] == source_sha and d["checkoutSha"] == checkout_sha and
            re.fullmatch("[0-9a-f]{40}", source_sha) and re.fullmatch("[0-9a-f]{40}", checkout_sha),
            "source/checkout identity")
    f = d["tickFrequency"]
    require(integer(f) and f > 0 and len(d["samples"]) == COUNT and
            len(d["phases"]) == WARMUP+COUNT, "primary inventory")
    a, b = d["observationBefore"], d["observationAfter"]
    require(isinstance(a, dict) and isinstance(b, dict), "missing primary observations")
    require(integer(a["spid"]) and a["spid"] > 0 and a["spid"] == b["spid"] and
            integer(a["observedTicks"]) and integer(b["observedTicks"]), "writer identity")
    ready = d.get("preflight")
    require(isinstance(ready, dict), "missing writer preflight")
    connection_id = ready.get("connectionId")
    require(isinstance(connection_id, str) and
            re.fullmatch(r"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}", connection_id) and
            connection_id != "00000000-0000-0000-0000-000000000000" and
            a.get("connectionId") == b.get("connectionId") == connection_id and
            ready.get("spid") == a["spid"] and integer(ready.get("readyTicks")) and
            ready["readyTicks"] <= a["observedTicks"], "writer preflight/session identity")
    prev = a["observedTicks"]
    phases = {k: [] for k in ("beginSetup", "execute", "commit", "total")}
    for i, row in enumerate(d["phases"], -WARMUP):
        ts = [row[k] for k in ("beginTicks","executeTicks","commitTicks","endTicks")]
        require(row["index"] == i and all(integer(x) for x in ts) and
                prev <= ts[0] <= ts[1] <= ts[2] < ts[3], "primary phase chronology")
        prev = ts[3]
        if i < 0:
            continue
        durations = [(ts[1]-ts[0])*1000/f, (ts[2]-ts[1])*1000/f,
                     (ts[3]-ts[2])*1000/f, (ts[3]-ts[0])*1000/f]
        actual = d["samples"][i]
        # Stopwatch.GetElapsedTime returns a TimeSpan rounded to 100 ns.
        require(positive(actual) and abs(actual-durations[-1]) <= .000101,
                "phase total differs from original timing sample")
        for key, value in zip(phases, durations):
            phases[key].append(value)
    require(prev <= b["observedTicks"], "end observation precedes timing")
    sa, sb = a["sql"], b["sql"]
    expected_db = expected_database if expected_database is not None else (
        "MyDmsVnVps07bCiCache02B2" + ("Baseline" if schema == 20 else "Perf21"))
    require(sa["databaseName"] == sb["databaseName"] == expected_db and
            integer(sa["databaseId"]) and sa["databaseId"] > 0 and sa["databaseId"] == sb["databaseId"] and
            sa["engine"] == sb["engine"] and sa["engine"].startswith("16."),
            "database/engine identity")
    settings = {k: sa[k] for k in SETTINGS}
    require(settings == {k: sb[k] for k in SETTINGS} and
            settings["delayedDurability"] == "DISABLED", "changed/non-durable database settings")
    # Empty is valid only as an explicit, successfully read array. Missing/null
    # is not zero; the old receipt format cannot qualify after this change.
    require(isinstance(a.get("waits"), list) and isinstance(b.get("waits"), list),
            "missing or invalid typed session wait snapshots")
    aw, bw = indexed(a["waits"], "type"), indexed(b["waits"], "type")
    require(all(isinstance(k, str) and k for k in (*aw, *bw)), "invalid wait type")
    for row in (*aw.values(), *bw.values()):
        require(all(integer(row[k]) for k in ("tasks", "waitMs", "signalMs")) and
                row["signalMs"] <= row["waitMs"], "invalid wait counters")
    require(aw.keys() <= bw.keys(), "wait counters disappeared")
    waitkeys = ("tasks","waitMs","signalMs")
    waits = {}
    for k, v in bw.items():
        old = aw.get(k, dict.fromkeys(waitkeys, 0))
        require(old["signalMs"] <= old["waitMs"] and v["signalMs"] <= v["waitMs"],
                "invalid wait counters")
        waits[k] = counters(old, v, waitkeys)
        require(waits[k]["signalMs"] <= waits[k]["waitMs"], "invalid wait deltas")
    af, bf = indexed(sa["files"], "fileId"), indexed(sb["files"], "fileId")
    require(af and af.keys() == bf.keys() and {x["type"] for x in af.values()} == {"ROWS","LOG"},
            "database file inventory")
    file_deltas = []
    for fid, old in af.items():
        new = bf[fid]
        require(integer(fid) and fid > 0 and old["type"] == new["type"] and
                all(integer(x["sizePages"]) and x["sizePages"] > 0 and integer(x["growth"])
                    and type(x["percentGrowth"]) is bool for x in (old,new)) and
                old["growth"] == new["growth"] and old["percentGrowth"] == new["percentGrowth"],
                "file identity/settings drift")
        file_deltas.append({"fileId": fid, "type": old["type"], "sizeBeforePages": old["sizePages"],
                            "sizeAfterPages": new["sizePages"], **counters(old,new,IO)})
    ag, bg = a["gcCollections"], b["gcCollections"]
    require(len(ag) == len(bg) == 3 and all(integer(x) and integer(y) and y >= x
                                          for x,y in zip(ag,bg)), "GC counters")
    allocated = counters(a,b,("allocatedBytes",))["allocatedBytes"]
    return {"round": round_number, "schema": schema, "engine": sa["engine"], "settings": settings,
            "runnerImage": d.get("runnerImage"), "spid": a["spid"], "connectionId": connection_id,
            "waitRowsBefore": len(aw), "waitRowsAfter": len(bw),
            "measuredPhasesMs": {k: stats(v) for k,v in phases.items()},
            "groupsOf100Ms": [stats(d["samples"][i:i+100]) for i in range(0,COUNT,100)],
            "warmupAndMeasuredWaitDeltas": waits, "warmupAndMeasuredFileDeltas": file_deltas,
            "logReuseWaitBefore": sa["logReuseWait"], "logReuseWaitAfter": sb["logReuseWait"],
            "gcCollectionsDelta": [y-x for x,y in zip(ag,bg)], "allocatedBytesDelta": allocated}

def fixed_storage(d):
    """B2 disposable writer fixtures only: exact pre-size and no growth in a block."""
    sizes = {"ROWS": 8192, "LOG": 16384}
    for key in ("observationBefore", "observationAfter"):
        sql = d[key]["sql"]
        files = indexed(sql["files"], "type")
        require(set(files) == set(sizes) and len({v["fileId"] for v in files.values()}) == 2,
                "B2 fixed storage inventory")
        for kind, pages in sizes.items():
            row = files[kind]
            require(integer(row["fileId"]) and row["fileId"] > 0 and
                    row["sizePages"] == pages and row["growth"] == 8192 and
                    row["percentGrowth"] is False, "B2 uncontrolled storage or file growth")
        require(sql["delayedDurability"] == "DISABLED", "B2 durable commit required")


def worst_sample(d):
    """Retain the actual maximum and its same-sample phases; no exclusion."""
    i = max(range(COUNT), key=lambda n: d["samples"][n])
    row, f = d["phases"][WARMUP+i], d["tickFrequency"]
    return {"index": i, "totalMs": d["samples"][i],
            "beginSetupMs": (row["executeTicks"]-row["beginTicks"])*1000/f,
            "executeMs": (row["commitTicks"]-row["executeTicks"])*1000/f,
            "commitMs": (row["endTicks"]-row["commitTicks"])*1000/f}


def main():
    folder = Path("cache02b2")
    expected = {f"writer-r{r}-schema{s}.json" for r in range(1,4) for s in (20,21)}
    require({p.name for p in folder.glob("writer-r*-schema*.json")} == expected, "primary block inventory")
    blocks = []
    for r in range(1,4):
        for s in (20,21):
            d = json.loads((folder/f"writer-r{r}-schema{s}.json").read_text(encoding="utf-8"))
            block = validate(d,r,s,os.environ["CACHE02_REVIEW_HEAD"],os.environ["GITHUB_SHA"])
            fixed_storage(d)
            block["worstMeasuredSample"] = worst_sample(d)
            blocks.append(block)
    require(len({json.dumps(b["settings"],sort_keys=True) for b in blocks}) == 1 and
            len({b["engine"] for b in blocks}) == 1, "mismatched paired database settings/engine")
    (folder/"primary-summary.json").write_text(json.dumps({
        "sourceSha": os.environ["CACHE02_REVIEW_HEAD"], "checkoutSha": os.environ["GITHUB_SHA"],
        "blocks": blocks, "measuredWrites": 2400, "warmupWrites": 300,
        "storageProtocol": "64MiB data/128MiB log; fixed 64MiB growth enabled; no growth observed",
        "disposition": "DIAGNOSTIC_ONLY_NO_F70_WAIVER",
        "note": "Phase ticks are same-sample; wait/file/GC deltas cover entire block, not individual sample causality."
    },indent=2), encoding="utf-8")
    print("PASS F75 primary attribution: 6 blocks; 2400 measured +300 warmup; original B2 +20% gate remains mandatory.")

if __name__ == "__main__":
    main()
