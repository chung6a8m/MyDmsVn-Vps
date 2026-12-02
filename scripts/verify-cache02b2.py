"""B2 source-candidate receipt: measurements are not a production admission."""
import json, math, statistics, pathlib, re, xml.etree.ElementTree as E
root=pathlib.Path("cache02b2")
trx=E.parse("cache02b2.trx")
c=trx.find(".//{*}Counters").attrib
assert c["total"]==c["executed"]==c["passed"]=="12"
assert c["failed"]==c["notExecuted"]=="0"
results=trx.findall(".//{*}UnitTestResult")
definitions=trx.findall(".//{*}UnitTest")
entries=trx.findall(".//{*}TestEntry")
assert len(results)==len(definitions)==len(entries)==12
assert all(x.get("outcome")=="Passed" for x in results)
assert len({x.get("executionId") for x in results})==12
assert {x.get("testId") for x in results}=={x.get("id") for x in definitions}=={x.get("testId") for x in entries}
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
deadlock=json.loads((root/"cross-family-deadlock.json").read_text())
assert deadlock["aSpid"]!=deadlock["bSpid"] and deadlock["waitType"].startswith("LCK_M_") and deadlock["victimError"]==1205
assert deadlock["victimRollbackVerified"] and deadlock["retryCommitted"]
for family in ("product","warehouse"):
    assert deadlock[family+"AfterWinner"]==deadlock[family+"Before"]+1
    assert deadlock[family+"AfterRetry"]==deadlock[family+"Before"]+2
def trace(directory,n,schema):
    x=E.parse(directory/"writer-events.xml").getroot()
    assert x.get("droppedEvents")==x.get("droppedBuffers")=="0"
    events=x.findall(".//event")
    def value(e,kind,name):
        return e.findtext(f'{kind}[@name="{name}"]/value') or ""
    assert events and all(value(e,"action","client_app_name")==x.get("application") for e in events)
    seq=[value(e,"action","event_sequence") for e in events]
    assert all(seq) and len(set(seq))==len(events)
    stmt=lambda e: value(e,"data","statement").replace("[","").replace("]","")
    rpc=[e for e in events if e.get("name")=="rpc_completed"]
    writes=[e for e in rpc if re.search(r"\b(?:INSERT\s+INTO\s+dbo\.Warehouses|UPDATE\b[\s\S]*\bdbo\.Warehouses)\b",stmt(e),re.I)]
    inserts=[e for e in writes if re.search(r"\bINSERT\s+INTO\s+dbo\.Warehouses\b",stmt(e),re.I)]
    updates=[e for e in writes if e not in inserts]
    marker=[e for e in events if e.get("name")=="sp_statement_completed" and re.search(r"\bUPDATE\s+dbo\.CatalogLookupGeneration\b[\s\S]*Family\s*=\s*'warehouses'",stmt(e),re.I)]
    assert len(inserts)==n and len(updates)==2*n
    assert len(marker)==(3*n if schema==21 else 0)
    assert all("SCOPE_IDENTITY" in stmt(e).upper() or ("OUTPUT" in stmt(e).upper() and "INTO" in stmt(e).upper()) for e in inserts)
    assert all("ROWVERSION" in stmt(e).upper() for e in updates)
    assert all(int(value(e,"data","row_count"))==1 for e in marker)
    # RPC totals are inclusive; trigger statements are a nested subset and
    # must not be added to RPC totals. Keep cost scopes distinct.
    def work(items):
        return {k:sum(int(value(e,"data",k)) for e in items) for k in ("duration","cpu_time","logical_reads","writes")}
    return {"events":len(events),"application":x.get("application"),"insertRpc":len(inserts),"updateRpc":len(updates),
            "warehouseMarkerStatements":len(marker),"writerRpcWork":work(writes),"nestedMarkerWork":work(marker)}
native=[]
for schema in (20,21):
    d=json.loads((root/f"native-schema{schema}.json").read_text())
    assert d["schema"]==schema and d["transactions"]==12 and len(d["samples"])==12
    assert all(math.isfinite(x) and x>0 for x in d["samples"])
    assert d["productBefore"]==d["productAfter"] and d["warehouseBefore"]==d["warehouseAfter"]
    tr=trace(root/f"native-xe-schema{schema}",12,schema)
    assert tr["application"]==d["application"]
    native.append({"schema":schema,"transactions":12,"elapsedMean":statistics.mean(d["samples"]),"trace":tr})
correctness_trace=trace(root/"writer-xe",1,21)
result={"fingerprint":h,"comparisons":comparisons,"measuredWrites":2400,"nativeWriterDiagnostics":native,"correctnessTrace":correctness_trace,
        "crossFamilyDeadlock":deadlock,"F70-WRITER-PERF":"WITHIN_PINNED_TOLERANCE" if all(x["meanRatio"]<=1.2 and x["p95Ratio"]<=1.2 for x in comparisons) else "OPEN_REGRESSION"}
(root/"summary.json").write_text(json.dumps(result,indent=2))
print(json.dumps(result))
# A genuine writer regression is not waived. Preserve receipts before failing.
assert result["F70-WRITER-PERF"]=="WITHIN_PINNED_TOLERANCE"
