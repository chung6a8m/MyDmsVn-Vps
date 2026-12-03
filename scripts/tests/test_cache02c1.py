import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location("c1", Path(__file__).resolve().parents[1]/"verify-cache02c1.py")
c1 = importlib.util.module_from_spec(spec)
spec.loader.exec_module(c1)

FIXTURE = [dict(id=i,code=f"C2-{i:03}",name="literal%_[" if i==1 else f"Customer {i}",
                isActive=i%10!=0) for i in range(1,501)]

def row(mode="candidate-on"):
    samples=[]
    seen=set()
    for i in range(c1.N):
        term=c1.search("mixed",i)
        first=term not in seen
        seen.add(term)
        results=c1.expected_rows(FIXTURE,term)
        samples.append(dict(index=i,search=term,start=i*10+1,end=i*10+9,rows=len(results),
                            responseSha256=c1.fingerprint(results),accountedBytes=c1.accounted(results,term) if first else 0,
                            probe=2 if first else 1,raw=int(first),published=int(first)))
    return dict(family="customers",pattern="mixed",mode=mode,round=1,count=c1.N,expectedCount=c1.N,
                limit=25,pooling=True,traceEnabled=False,tickFrequency=1000,start=0,end=2000,allocations=100,
                heapDelta=0,gc=[0,0,0],samples=samples,probes=sum(s["probe"] for s in samples),
                generationBefore=dict(products=1,warehouses=2,customers=0,employees=0),generationAfter=dict(products=1,warehouses=2,customers=0,employees=0),
                warmupAccountedBytes=sum(c1.accounted([],f"c1-unmeasured-warmup-{i}") for i in range(5)),
                accountedBytes=sum(s["accountedBytes"] for s in samples),
                raw=sum(s["raw"] for s in samples),published=sum(s["published"] for s in samples))

class Verify(unittest.TestCase):
    def test_valid(self):
        self.assertEqual(c1.validate_block(row(),"customers","mixed","candidate-on",1,FIXTURE)["raw"],54)
    def test_wrong_query(self):
        data=row()
        data["samples"][10]["search"]="wrong"
        with self.assertRaises(AssertionError):
            c1.validate_block(data,"customers","mixed","candidate-on",1,FIXTURE)
    def test_wrong_probe(self):
        data=row()
        data["samples"][10]["probe"]=0
        with self.assertRaises(AssertionError):
            c1.validate_block(data,"customers","mixed","candidate-on",1,FIXTURE)
    def test_missing_read(self):
        data=row()
        data["samples"].pop()
        with self.assertRaises(AssertionError):
            c1.validate_block(data,"customers","mixed","candidate-on",1,FIXTURE)
    def test_bad_time(self):
        data=row()
        data["samples"][3]["end"]=0
        with self.assertRaises(AssertionError):
            c1.validate_block(data,"customers","mixed","candidate-on",1,FIXTURE)
    def test_wrong_response(self):
        data=row()
        data["samples"][10]["responseSha256"]="0"*64
        with self.assertRaises(AssertionError):
            c1.validate_block(data,"customers","mixed","candidate-on",1,FIXTURE)
    def test_wrong_rows(self):
        data=row()
        data["samples"][10]["rows"]+=1
        with self.assertRaises(AssertionError):
            c1.validate_block(data,"customers","mixed","candidate-on",1,FIXTURE)
    def test_generation_change(self):
        data=row()
        data["generationAfter"]["customers"]+=1
        with self.assertRaises(AssertionError):
            c1.validate_block(data,"customers","mixed","candidate-on",1,FIXTURE)
    def test_wrong_accounting(self):
        data=row()
        data["samples"][0]["accountedBytes"]+=1
        with self.assertRaises(AssertionError):
            c1.validate_block(data,"customers","mixed","candidate-on",1,FIXTURE)
    def test_fixture(self):
        c1.validate_fixture(FIXTURE,"customers")
        data=[dict(r) for r in FIXTURE]
        data[0]["name"]="wrong"
        with self.assertRaises(AssertionError):
            c1.validate_fixture(data,"customers")

    def test_cross_family_marker_change(self):
        data = row()
        data["generationAfter"]["warehouses"] += 1
        with self.assertRaises(AssertionError):
            c1.validate_block(data,"customers","mixed","candidate-on",1,FIXTURE)

    def test_separate_dispositions(self):
        comparisons = [dict(family=family, pattern=pattern, round=i, meanRatio=.85,
                            p95Ratio=1.0,p99Ratio=1.0,allocationRatio=1.0)
                       for family in c1.FAMILIES for pattern in c1.PATTERNS for i in range(1,4)]
        writers = [dict(family=family, round=i, meanRatio=1.0,p95Ratio=1.0)
                   for family in c1.FAMILIES for i in range(1,4)]
        self.assertTrue(all(m["disposition"] == "PROVISIONAL_GO" for modes in
                            c1.disposition(comparisons,writers).values() for m in modes.values()))
        next(x for x in comparisons if x["family"] == "customers" and x["pattern"] == "mixed")["meanRatio"] = .95
        next(x for x in writers if x["family"] == "employees")["p95Ratio"] = 1.21
        result = c1.disposition(comparisons,writers)
        self.assertEqual(result["customers"]["empty"]["disposition"],"PROVISIONAL_GO")
        self.assertEqual(result["customers"]["searched"]["disposition"],"PROVISIONAL_NO_GO")
        self.assertEqual(result["employees"]["empty"]["disposition"],"PROVISIONAL_NO_GO")
        self.assertEqual(result["employees"]["searched"]["disposition"],"PROVISIONAL_NO_GO")
