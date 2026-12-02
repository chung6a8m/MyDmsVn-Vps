"""B2 source-candidate receipt: measurements are not a production admission."""
import json, math, statistics, pathlib, xml.etree.ElementTree as E
root=pathlib.Path("cache02b2")
trx=E.parse("cache02b2.trx")
c=trx.find(".//{*}Counters").attrib
assert c["total"]==c["executed"]==c["passed"]=="10"
assert c["failed"]==c["notExecuted"]=="0"
f=json.loads((root/"fingerprint.json").read_text())
assert f["schema"]==21 and f["sourceSchema"]==20 and f["exactAdmission"]=="COMPATIBLE" and f["wrongMode"]=="REFUSED"
h=f["fingerprint"]
assert h=="306D35438763717A5DBD66FCC1304E184B736B72CC03505F4BB4D773D12C03A9"
for name in ("fresh","upgrade","reentry","perf21"):
    assert "CACHE02_SCHEMA21_FULL_SHA256: "+h in pathlib.Path("cache02b2-"+name+".txt").read_text()
fixture=json.loads((root/"writer-fixtures.json").read_text())
assert fixture["baseline"]==fixture["candidate"] and len(fixture["baseline"])==40
assert fixture["schema21"]==h and fixture["schema20"]=="C354F865C61A1DD1521AE94CD0DAC94D076BEF405904168ED70178ACB1FA1AC6"
contention=json.loads((root/"warehouse-contention.json").read_text())
assert contention["firstSpid"]!=contention["secondSpid"] and contention["wait"].startswith("LCK_M_")
assert contention["firstRolledBack"] and contention["secondCommitted"]
assert contention["generationAfter"]==contention["generationBefore"]+1
def pct(s,q):
    return sorted(s)[math.ceil(len(s)*q)-1]
comparisons=[]
for r in range(1,4):
    stats={}
    for schema in (20,21):
        d=json.loads((root/f"writer-r{r}-schema{schema}.json").read_text())
        assert d["round"]==r and d["schema"]==schema and d["warmup"]==50 and d["count"]==400
        s=d["samples"]
        assert len(s)==400 and all(math.isfinite(x) and x>0 for x in s)
        assert d["productBefore"]==d["productAfter"]
        assert d["generationAfter"]==(d["generationBefore"]+450 if schema==21 else -1)
        stats[schema]={"mean":statistics.mean(s),"p95":pct(s,.95),"p99":pct(s,.99)}
    comparisons.append({"round":r,"schema20":stats[20],"schema21":stats[21],
        "meanRatio":stats[21]["mean"]/stats[20]["mean"],"p95Ratio":stats[21]["p95"]/stats[20]["p95"]})
events=E.parse(root/"writer-xe"/"writer-events.xml").findall(".//event")
assert events
result={"fingerprint":h,"comparisons":comparisons,"measuredWrites":2400,
        "F70-WRITER-PERF":"WITHIN_PINNED_TOLERANCE" if all(x["meanRatio"]<=1.2 and x["p95Ratio"]<=1.2 for x in comparisons) else "OPEN_REGRESSION"}
(root/"summary.json").write_text(json.dumps(result,indent=2))
print(json.dumps(result))
# A genuine writer regression is not waived. Preserve receipts before failing.
assert result["F70-WRITER-PERF"]=="WITHIN_PINNED_TOLERANCE"
