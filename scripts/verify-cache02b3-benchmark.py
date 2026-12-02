#!/usr/bin/env python3
"""B3 benchmark evidence gate: no performance waiver or synthetic PASS."""
import json
import math
import pathlib
import re
import statistics
import xml.etree.ElementTree as ET

root = pathlib.Path("cache02b3-benchmark")
modes = ("off", "cold", "warm", "searched", "mixed-off", "mixed-on", "off-xe", "warm-xe")
c = ET.parse("cache02b3-benchmark.trx").find(".//{*}Counters").attrib
assert c["total"] == c["executed"] == c["passed"] == "1" and c["failed"] == c["notExecuted"] == "0", c
n = 200
rows = {}
for round_no in range(1, 4):
    for mode in modes:
        stem = f"round{round_no}-{mode}"
        x = json.loads((root / (stem + ".json")).read_text())
        assert (x["schema"], x["round"], x["mode"], x["count"], x["expectedCount"]) == (21, round_no, mode, n, n)
        assert x["pooling"] is True and x["traceEnabled"] == mode.endswith("-xe")
        samples = x["samples"]
        assert len(samples) == n and all(math.isfinite(s) and s > 0 for s in samples)
        mixed = mode.startswith("mixed-")
        assert len(x["writers"]) == (20 if mixed else 0) and all(math.isfinite(s) and s > 0 for s in x["writers"])
        assert x["w1"] - x["w0"] == x["p1"] - x["p0"] == (10 if mixed else 0)
        assert x["probes"] == {"cold": 400, "warm": 200, "warm-xe": 200, "mixed-on": 220}.get(mode, 0)
        assert x["raw"] == {"warm": 0, "warm-xe": 0, "mixed-on": 20}.get(mode, n)
        assert x["allocations"] >= 0 and len(x["gc"]) == 3 and all(g >= 0 for g in x["gc"])
        if mode.endswith("-xe"):
            capture = ET.parse(root / (stem + ".xml")).getroot()
            assert capture.attrib["application"] == x["app"]
            assert capture.attrib["droppedEvents"] == capture.attrib["droppedBuffers"] == "0"
            seen = set()
            probes = raw = 0
            events = capture.findall(".//event")
            assert events
            def value(e, kind, name):
                field = e.find(f"{kind}[@name='{name}']/value")
                return field.text if field is not None else None
            for event in events:
                assert value(event, "action", "client_app_name") == x["app"]
                seq = value(event, "action", "event_sequence")
                assert seq and seq not in seen
                seen.add(seq)
                sql = (value(event, "data", "statement") or value(event, "data", "batch_text") or "").replace("[", "").replace("]", "")
                if "cataloglookupgeneration" in sql.lower():
                    probes += 1
                elif re.search(r"\bFROM\s+(?:dbo\.)?Warehouses\b", sql, re.I):
                    raw += 1
            assert probes == x["probes"] and raw == x["raw"], (stem, probes, raw)
        sorted_samples = sorted(samples)
        writer_samples = sorted(x["writers"])
        rows[(round_no, mode)] = {"meanMs": statistics.mean(samples), "p95Ms": sorted_samples[math.ceil(n * .95) - 1], "p99Ms": sorted_samples[math.ceil(n * .99) - 1], "allocatedBytes": x["allocations"], "writerMeanMs": statistics.mean(writer_samples) if mixed else None, "writerP95Ms": writer_samples[math.ceil(len(writer_samples) * .95)-1] if mixed else None, "writerP99Ms": writer_samples[-1] if mixed else None}
assert len(list(root.glob("round*-*.xml"))) == 6
assert len([p for p in root.glob("round*-*.json") if not p.name.endswith("-sql.json")]) == 24
pairs = []
for round_no in range(1, 4):
    for off, on in (("off", "warm"), ("mixed-off", "mixed-on")):
        a, b = rows[(round_no, off)], rows[(round_no, on)]
        pairs.append({"round": round_no, "off": off, "on": on, "baseline": a, "candidate": b, "meanChangePct": 100 * (b["meanMs"]/a["meanMs"]-1), "p95ChangePct": 100 * (b["p95Ms"]/a["p95Ms"]-1)})
(root / "review-summary.json").write_text(json.dumps({"blocks": 24, "reads": 4800, "writerSamples": 120, "xeCaptures": 6, "pairs": pairs, "performanceDisposition": "PENDING_INDEPENDENT_REVIEW"}, indent=2) + "\n")
print("CACHE02B3: 24 blocks, 4800 reads, 120 writer samples, 6 XE captures; review required.")
