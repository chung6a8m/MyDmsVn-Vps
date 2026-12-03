"""Validate Customer C3 raw timing, SQL work and diagnostic inventories.

Thresholds are pinned by C1, not selected after the run. A measured
trade-off is reported for independent review, never auto-approved.
"""
import json
import math
import os
import re
import statistics
import xml.etree.ElementTree as ET
from pathlib import Path

root = Path(os.environ.get("GITHUB_WORKSPACE", "."))
folder = root / "cache02c3" / "benchmark"
families = ("products", "warehouses", "customers")
rates = (0, 1, 10, 50, 100)
focus_modes = ("off25", "cold25", "warm25", "off200", "cold200", "warm200",
               "search-off", "search-on", "off200-xe", "warm200-xe", "oversize-off", "oversize-on")

def require(condition, message):
    if not condition:
        raise AssertionError(message)

def positive(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value) and value > 0

def p(values, q):
    return sorted(values)[math.ceil(len(values) * q) - 1]

def stats(values):
    return dict(mean=statistics.mean(values), p50=p(values, .5), p95=p(values, .95), p99=p(values, .99))

def xe(path, app, probes, raw):
    doc = ET.parse(path).getroot()
    require(doc.get("application") == app and doc.get("droppedEvents") == "0"
            and doc.get("droppedBuffers") == "0", "XE identity or drops: " + path.name)
    events = doc.findall(".//event")
    require(events, "empty XE: " + path.name)
    sequences = [e.findtext("./action[@name='event_sequence']/value") for e in events]
    require(all(s and s.isdigit() for s in sequences) and len(set(sequences)) == len(events), "XE duplicate sequences")
    counts = {x: {"count": 0, "cpuUs": 0, "logicalReads": 0} for x in (*families, "probe", "session", "security", "other")}
    for e in events:
        require(e.findtext("./action[@name='client_app_name']/value") == app, "XE untagged event")
        sql = (e.findtext("./data[@name='statement']/value") or e.findtext("./data[@name='batch_text']/value") or "").replace("[", "").replace("]", "")
        kind = "probe" if "cataloglookupgeneration" in sql.lower() else next(
            (f for f in families if re.search(r"\bFROM\s+(?:dbo\.)?" + f + r"\b", sql, re.I)), None)
        if kind is None:
            kind = "session" if "WebAuthSessions" in sql else "security" if re.search(r"\b(Users|UserPermissions|RolePermissions|UserRoles|Roles|SystemSecuritySettings)\b", sql, re.I) else "other"
        counts[kind]["count"] += 1
        counts[kind]["cpuUs"] += int(e.findtext("./data[@name='cpu_time']/value", "0"))
        counts[kind]["logicalReads"] += int(e.findtext("./data[@name='logical_reads']/value", "0"))
    require(counts["probe"]["count"] == sum(probes), "XE probe count " + path.name)
    require([counts[f]["count"] for f in families] == raw, "XE raw counts " + path.name)
    return counts

doc = ET.parse(root / "cache02c3-benchmark.trx").getroot()
c = doc.find(".//{*}Counters")
require(c is not None and {k: int(c.attrib[k]) for k in ("total","executed","passed","failed","notExecuted")}
        == {"total":2,"executed":2,"passed":2,"failed":0,"notExecuted":0}, "benchmark TRX")
require(len(doc.findall(".//{*}UnitTestResult")) == 2 and all(x.get("outcome") == "Passed" for x in doc.findall(".//{*}UnitTestResult")), "benchmark results")
expected = {f"r{r}-focused-0-{m}" for r in range(1,4) for m in focus_modes}
expected |= {f"r{r}-{scope}-{rate}-{m}" for r in range(1,5) for scope in ("customer","mixed") for rate in rates for m in ("on","off")}
require({p.stem for p in folder.glob("r*.json")} == expected, "missing/extra benchmark blocks")
blocks, traces = {}, {}
for name in sorted(expected):
    d = json.loads((folder / (name + ".json")).read_text(encoding="utf-8"))
    r, scope, mode, rate = d["round"], d["scope"], d["mode"], d["ratePerMille"]
    require(name == f"r{r}-{scope}-{rate}-{mode}" and d["schema"] == 22 and d["complete"] is True and d["pooling"] is True, "block identity")
    mixed, focused = scope == "mixed", scope == "focused"
    n = 200 if focused else 2000
    traced = mode.endswith("-xe") if focused else r == 4
    require(d["count"] == n and d["traced"] is traced and len(d["samples"]) == n and positive(d["elapsedMs"])
            and positive(d["allocations"]) and len(d["gc"]) == 3, "block inventory")
    selected = ("" if mode.startswith("off") or mode.endswith("-off") else "customers") if focused else (
        ("products,warehouses,customers" if mode == "on" else "products,warehouses") if mixed else ("customers" if mode == "on" else ""))
    require(d["selected"] == selected, "family selection")
    cold = focused and mode.startswith("cold")
    oversize = focused and mode.startswith("oversize-")
    searched = focused and mode.startswith("search-")
    limit = 200 if focused and ("200" in mode or oversize) else 25
    require(d["cold"] is cold and d["oversize"] is oversize and d["limit"] == limit and d["search"] == ("C2-00" if searched else None), "query mode")
    require((d["accounted"] > 65536) if oversize else (0 < d["accounted"] <= 65536), "entry size")
    hashes = d["fingerprints"]
    require(len(hashes) == 3 and all(re.fullmatch("[0-9A-F]{64}", h) for h in hashes), "fingerprints")
    samples = d["samples"]
    by_family = {f: [] for f in families}
    for i, sample in enumerate(samples):
        f = 2 if not mixed or i % 2 == 0 else 0 if i % 4 == 1 else 1
        require(sample["index"] == i and sample["family"] == families[f] and sample["fingerprint"] == hashes[f]
                and positive(sample["ms"]), "sample oracle/schedule")
        by_family[families[f]].append(sample["ms"])
    writes = n * rate // 1000
    require(len(d["writers"]) == writes, "writer count")
    g = d["before"]
    require(len(g) == 3 and all(isinstance(x, int) and x >= 0 for x in g), "initial markers")
    for i, writer in enumerate(d["writers"]):
        next_g = [g[0],g[1],g[2]+1]
        require(writer["index"] == i * (n//writes) and writer["before"] == g and writer["after"] == next_g and positive(writer["ms"]), "writer marker/schedule")
        g = next_g
    require(d["after"] == g, "final markers")
    cr, other = (n//2,n//4) if mixed else (n,0)
    enabled = "customers" in selected and not searched
    raw_c = cr if not enabled or cold or oversize else writes
    probe_c = cr + raw_c if enabled else 0
    require(d["raw"] == [0,0,raw_c] and d["probes"] == [other,other,probe_c], "raw/probe protocol")
    if traced:
        traces[name] = xe(folder / (name + ".xml"), d["app"], d["probes"], d["raw"])
    blocks[name] = d
require({p.stem for p in folder.glob("*.xml")} == set(traces) and len(traces) == 26, "raw XE inventory")

def compare(off, on):
    a, b = blocks[off], blocks[on]
    require(a["fingerprints"] == b["fingerprints"], "paired payload mismatch")
    x = stats([s["ms"] for s in a["samples"] if s["family"] == "customers"])
    y = stats([s["ms"] for s in b["samples"] if s["family"] == "customers"])
    ratios = {k: y[k]/x[k] for k in x}
    alloc = b["allocations"]/a["allocations"]
    writer = None
    if a["writers"]:
        wa, wb = (stats([s["ms"] for s in z["writers"]]) for z in (a,b))
        writer = {k: wb[k]/wa[k] for k in wa}
    qualified = ratios["mean"] <= .9 and ratios["p95"] <= 1.2 and ratios["p99"] <= 1.5 and alloc <= 1.25
    qualified = qualified and (writer is None or (writer["mean"] <= 1.2 and writer["p95"] <= 1.2))
    return {"off": off, "on": on, "customerOff": x, "customerOn": y, "ratios": ratios,
            "blockThroughputRatio": a["elapsedMs"]/b["elapsedMs"], "allocationRatio": alloc, "writerRatios": writer,
            "withinC1ReferenceTolerance": qualified}

pairs = [compare(f"r{r}-{scope}-{rate}-off", f"r{r}-{scope}-{rate}-on")
         for r in range(1,4) for scope in ("customer","mixed") for rate in rates]
focused = [compare(f"r{r}-focused-0-{off}", f"r{r}-focused-0-{on}") for r in range(1,4)
           for off,on in (("off25","warm25"),("off25","cold25"),("off200","warm200"),("off200","cold200"),
                          ("search-off","search-on"),("oversize-off","oversize-on"))]
summary = {"sourceSha": os.environ.get("CACHE02_REVIEW_HEAD"), "checkoutSha": os.environ.get("GITHUB_SHA"),
           "workloadBlocks": 80, "focusedBlocks": 36, "timingPairs": pairs, "focusedPairs": focused,
           "xe": traces, "disposition": "PENDING_INDEPENDENT_PERFORMANCE_REVIEW",
           "note": "C1 technical reference tolerances only; no inherited waiver or automatic qualification."}
(folder / "summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
print("PASS raw C3 benchmark inventory: 80 workload + 36 focused blocks; 30 workload + 18 focused pairs; 26 XE. Performance disposition pending independent review.")
