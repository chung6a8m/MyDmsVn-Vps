"""Synthetic strict evidence and CI ordering tests; no SQL or third-party dependency."""
import copy
import importlib.util
import json
from pathlib import Path
import unittest

ROOT=Path(__file__).resolve().parents[2]
spec=importlib.util.spec_from_file_location("storage",ROOT/"scripts/verify-cache02c2-storage.py")
v=importlib.util.module_from_spec(spec)
spec.loader.exec_module(v)
SOURCE="a"*40
CHECKOUT="b"*40


def receipt(schema=22):
    rows=[dict(CustomerId=i,Code=f"C2-{i:03d}",Name=f"Customer {i}",
        Address=None,Phone=None,TaxCode=None,IsActive=i%10!=0) for i in range(1,501)]
    rows.append(dict(CustomerId=999,Code="C2-NATIVE",Name="Updated",Address="Changed address",
        Phone="111",TaxCode="002",IsActive=False))
    db="MyDmsVnVps07bCiCache02C2"+("Candidate" if schema==22 else "Baseline")
    d=dict(round=1,schema=schema,sourceSha=SOURCE,checkoutSha=CHECKOUT,complete=True,
        warmup=50,count=400,window=100,spid=51,
        application="cache02c2_storage_"+"c"*32,connectionId="12345678-1234-1234-1234-123456789abc",
        database=db,fingerprint=v.FINGERPRINT[schema],engine="16.0.4325.4",
        schemaVersions=schema,fluentVersions=schema,fixtureBefore=json.dumps(rows),
        fixtureAfter=json.dumps(rows),readyTicks=1,tickFrequency=1000,runnerImage="synthetic",
        snapshots=[],samples=[],logicalWorkCount=10,
        logicalBefore=dict(generation=1451 if schema==22 else -1,product=3,warehouse=3),
        logicalAfter=dict(generation=1461 if schema==22 else -1,product=3,warehouse=3),
        logicalSamples=[dict(index=i,transactionId=10000+i,logRecordCount=5,logBytesUsed=400,logBytesReserved=800) for i in range(10)])
    for i,n in enumerate((0,50,150,250,350,450)):
        t=100+i*1000
        files=[dict(fileId=k+1,type=kind,sizePages=pages,growth=8192,percentGrowth=False,
            **dict.fromkeys(v.p.IO,n*4)) for k,(kind,pages) in enumerate(v.SIZES.items())]
        sql=dict(databaseName=db,databaseId=5,engine=d["engine"],files=files,
            recoveryModel="FULL",delayedDurability="DISABLED",compatibilityLevel=160,
            readCommittedSnapshot=False,snapshotIsolation="OFF",logReuseWait="NOTHING")
        writer=dict(observedTicks=t+1,spid=d["spid"],connectionId=d["connectionId"],sql=sql,
            waits=[dict(type="WRITELOG",tasks=n,waitMs=n*2,signalMs=n)],
            gcCollections=[0,0,0],allocatedBytes=n*100)
        log=dict(serverStart="2026-12-03T10:00:00",space=dict(totalBytes=128*1024*1024,usedBytes=n*4096),
            vlf=dict(totalVlf=8,activeVlf=1),counters=[
                dict(name="Log Flushes/sec",type=272696576,value=n),
                dict(name="Log Bytes Flushed/sec",type=272696576,value=n*4096),
                dict(name="Log Growths",type=65792,value=1)])
        d["snapshots"].append(dict(startTicks=t,endTicks=t+2,writer=writer,log=log,
            generation=n+1000 if schema==22 else -1,product=3,warehouse=3))
    for window,(start,n) in enumerate(((-50,50),(0,100),(100,100),(200,100),(300,100))):
        for i in range(n):
            t=d["snapshots"][window]["endTicks"]+1+i*6
            d["samples"].append(dict(index=start+i,beginTicks=t,executeTicks=t+1,commitTicks=t+2,endTicks=t+4))
    return d


def lowrate(r,scope,mode):
    selected=("products,warehouses,customers" if mode=="on" else "products,warehouses") if scope=="mixed" else ("customers" if mode=="on" else "")
    return dict(round=r,scope=scope,mode=mode,schema=22,ratePerMille=1,count=2000,
        complete=True,traced=False,pooling=True,selected=selected,gc=[0,0,0],before=[3,3,100],after=[3,3,102],
        fingerprints=["A"*64,"B"*64,"C"*64],
        writers=[dict(index=i*1000,ms=1 if mode=="off" else 200,before=[3,3,100+i],after=[3,3,101+i]) for i in range(2)],
        samples=[dict(index=i,ms=2,family="customers" if scope=="customer" or i%2==0 else "products" if i%4==1 else "warehouses") for i in range(2000)])


class StorageEvidenceTests(unittest.TestCase):
    def test_valid_both_schemas_and_exact_windows(self):
        for schema in (21,22):
            b=v.validate(receipt(schema),1,schema,SOURCE,CHECKOUT)
            self.assertEqual([w["count"] for w in b["windows"]],[50,100,100,100,100])
            self.assertEqual(b["phaseMs"]["commit"]["mean"],2)
            self.assertEqual(b["logicalLogWork"]["logBytesUsed"]["mean"],400)
            self.assertEqual(b["windows"][1]["logCounterDeltas"]["Log Flushes/sec"],100)

    def test_reject_storage_and_identity_mutations(self):
        for name,mutate in (
            ("growth",lambda d:d["snapshots"][2]["writer"]["sql"]["files"][1].update(sizePages=24576)),
            ("wrong durability",lambda d:d["snapshots"][1]["writer"]["sql"].update(delayedDurability="FORCED")),
            ("growth settings",lambda d:d["snapshots"][3]["writer"]["sql"]["files"][1].update(growth=1)),
            ("growth counter",lambda d:d["snapshots"][2]["log"]["counters"][2].update(value=2)),
            ("missing flush",lambda d:d["snapshots"][2]["log"]["counters"].pop(0)),
            ("counter reset",lambda d:d["snapshots"][2]["log"]["counters"][0].update(value=0)),
            ("counter type",lambda d:d["snapshots"][2]["log"]["counters"][0].update(type=65792)),
            ("headroom",lambda d:d["snapshots"][2]["log"]["space"].update(usedBytes=127*1024*1024)),
            ("VLF drift",lambda d:d["snapshots"][2]["log"]["vlf"].update(totalVlf=9)),
            ("server restart",lambda d:d["snapshots"][2]["log"].update(serverStart="2026-12-03T11:00:00")),
            ("writer drift",lambda d:d["snapshots"][2]["writer"].update(spid=52)),
            ("wait reset",lambda d:d["snapshots"][2]["writer"]["waits"][0].update(waitMs=0)),
            ("marker drift",lambda d:d["snapshots"][2].update(generation=1000)),
            ("other marker",lambda d:d["snapshots"][2].update(warehouse=4)),
            ("missing window",lambda d:d["snapshots"].pop()),
            ("missing sample",lambda d:d["samples"].pop()),
            ("duplicate sample",lambda d:d["samples"][51].update(index=0)),
            ("overlap",lambda d:d["samples"][51].update(beginTicks=0)),
            ("wrong source",lambda d:d.update(sourceSha="d"*40)),
            ("fixture drift",lambda d:d.update(fixtureAfter="[]")),
            ("partial",lambda d:d.update(complete=False)),
            ("missing log work",lambda d:d["logicalSamples"].pop()),
            ("invalid log bytes",lambda d:d["logicalSamples"][1].update(logBytesUsed=0)),
            ("duplicate transaction",lambda d:d["logicalSamples"][1].update(transactionId=10000)),
            ("log work marker",lambda d:d["logicalAfter"].update(generation=1451)),
        ):
            with self.subTest(name=name),self.assertRaises(ValueError):
                d=receipt()
                mutate(d)
                v.validate(d,1,22,SOURCE,CHECKOUT)

    def test_primary_file_precondition(self):
        sql=receipt()["snapshots"][0]["writer"]["sql"]
        self.assertEqual(v.file_config(sql)["LOG"]["sizePages"],16384)
        bad=copy.deepcopy(sql)
        bad["files"][1]["sizePages"]=1024
        with self.assertRaises(ValueError):
            v.file_config(bad)

    def test_lowrate_keeps_extreme_samples_and_no_automatic_waiver(self):
        a,b=(lowrate(3,"mixed",mode) for mode in ("off","on"))
        r=v.c3_pair(a,b,3,"mixed")
        self.assertEqual(len(r["onWriterSamples"]),2)
        self.assertEqual(r["writerRatios"]["p95"],200)
        self.assertFalse(r["writerWithinC1Reference"])
        b["writers"].pop()
        with self.assertRaises(ValueError):
            v.c3_pair(a,b,3,"mixed")

    def test_new_gate_is_mandatory_and_ordered(self):
        wf=(ROOT/".github/workflows/vps-07b-real-sql.yml").read_text(encoding="utf-8")
        customer=wf.split("\n  customer-sql:",1)[1].split("\n  ephemeral-sql:",1)[0]
        self.assertLess(customer.index("SIZE=128MB"),customer.index('migrate schema21 | tee'))
        self.assertLess(customer.index("CatalogLookupCacheC2SqlTests'"),customer.index("CatalogLookupCacheC3BenchmarkSqlTests'"))
        self.assertLess(customer.index("AttributeCommittedCustomerUpdatesWithoutReplacingPrimaryGate"),customer.index("AttributeCustomerCommitStorageWindows"))
        self.assertIn('test "$c2storage" = 0',customer)
        self.assertIn("run: python3 scripts/verify-cache02c2-candidate.py",customer)
        self.assertIn("run: python3 scripts/verify-cache02c2-storage.py storage",customer)
        self.assertIn("run: python3 scripts/verify-cache02c2-storage.py c3",customer)
        for name in ("Validate F75-04 fixed primary storage and separate COMMIT windows","Preserve F75-04 raw storage attribution","Export F75 Customer low-rate writer review without expanding Owner scope"):
            self.assertIn(f"- name: {name}\n        if: always()",customer)
        self.assertNotIn("continue-on-error:",customer)
        self.assertIn("cache02c2-storage-attribution.trx",customer)


if __name__=="__main__":
    unittest.main()
