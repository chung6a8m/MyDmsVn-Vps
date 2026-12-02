import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location("b1", Path(__file__).resolve().parents[1]/"verify-cache02b1.py")
b1 = importlib.util.module_from_spec(spec)
spec.loader.exec_module(b1)

FIXTURE = [dict(id=i,code=f"B2-{i:03}",name="literal%_[" if i==1 else f"Product {i}",
                isActive=i%10!=0) for i in range(1,251)]

def row(mode="candidate-on"):
    samples=[]
    seen=set()
    for i in range(b1.N):
        term=b1.search("mixed",i)
        first=term not in seen
        seen.add(term)
        results=b1.expected_rows(FIXTURE,term)
        samples.append(dict(index=i,search=term,start=i*10+1,end=i*10+9,rows=len(results),
                            responseSha256=b1.fingerprint(results),accountedBytes=b1.accounted(results,term) if first else 0,
                            probe=2 if first else 1,raw=int(first),published=int(first)))
    return dict(family="products",pattern="mixed",mode=mode,round=1,count=b1.N,expectedCount=b1.N,
                limit=25,pooling=True,traceEnabled=False,tickFrequency=1000,start=0,end=2000,allocations=100,
                heapDelta=0,gc=[0,0,0],samples=samples,probes=sum(s["probe"] for s in samples),
                generationBefore=dict(products=1,warehouses=0),generationAfter=dict(products=1,warehouses=0),
                warmupAccountedBytes=sum(b1.accounted([],f"b1-unmeasured-warmup-{i}") for i in range(5)),
                accountedBytes=sum(s["accountedBytes"] for s in samples),
                raw=sum(s["raw"] for s in samples),published=sum(s["published"] for s in samples))

class Verify(unittest.TestCase):
    def test_valid(self):
        self.assertEqual(b1.validate_block(row(),"products","mixed","candidate-on",1,FIXTURE)["raw"],54)
    def test_wrong_query(self):
        data=row()
        data["samples"][10]["search"]="wrong"
        with self.assertRaises(AssertionError):
            b1.validate_block(data,"products","mixed","candidate-on",1,FIXTURE)
    def test_wrong_probe(self):
        data=row()
        data["samples"][10]["probe"]=0
        with self.assertRaises(AssertionError):
            b1.validate_block(data,"products","mixed","candidate-on",1,FIXTURE)
    def test_missing_read(self):
        data=row()
        data["samples"].pop()
        with self.assertRaises(AssertionError):
            b1.validate_block(data,"products","mixed","candidate-on",1,FIXTURE)
    def test_bad_time(self):
        data=row()
        data["samples"][3]["end"]=0
        with self.assertRaises(AssertionError):
            b1.validate_block(data,"products","mixed","candidate-on",1,FIXTURE)
    def test_wrong_response(self):
        data=row()
        data["samples"][10]["responseSha256"]="0"*64
        with self.assertRaises(AssertionError):
            b1.validate_block(data,"products","mixed","candidate-on",1,FIXTURE)
    def test_wrong_rows(self):
        data=row()
        data["samples"][10]["rows"]+=1
        with self.assertRaises(AssertionError):
            b1.validate_block(data,"products","mixed","candidate-on",1,FIXTURE)
    def test_generation_change(self):
        data=row()
        data["generationAfter"]["products"]+=1
        with self.assertRaises(AssertionError):
            b1.validate_block(data,"products","mixed","candidate-on",1,FIXTURE)
    def test_wrong_accounting(self):
        data=row()
        data["samples"][0]["accountedBytes"]+=1
        with self.assertRaises(AssertionError):
            b1.validate_block(data,"products","mixed","candidate-on",1,FIXTURE)
    def test_fixture(self):
        b1.validate_fixture(FIXTURE,"products")
        data=[dict(r) for r in FIXTURE]
        data[0]["name"]="wrong"
        with self.assertRaises(AssertionError):
            b1.validate_fixture(data,"products")
