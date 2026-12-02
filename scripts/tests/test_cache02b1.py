import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location("b1", Path(__file__).resolve().parents[1]/"verify-cache02b1.py")
b1 = importlib.util.module_from_spec(spec)
spec.loader.exec_module(b1)

def row(mode="candidate-on"):
    samples=[]
    seen=set()
    for i in range(b1.N):
        term=b1.search("mixed",i)
        first=term not in seen
        seen.add(term)
        samples.append(dict(index=i,search=term,start=i*10+1,end=i*10+9,rows=1,
                            probe=2 if first else 1,raw=int(first),published=int(first)))
    return dict(family="products",pattern="mixed",mode=mode,round=1,count=b1.N,expectedCount=b1.N,
                limit=25,pooling=True,traceEnabled=False,tickFrequency=1000,start=0,end=2000,allocations=100,
                heapDelta=0,gc=[0,0,0],samples=samples,probes=sum(s["probe"] for s in samples),
                raw=sum(s["raw"] for s in samples),published=sum(s["published"] for s in samples))

class Verify(unittest.TestCase):
    def test_valid(self):
        self.assertEqual(b1.validate_block(row(),"products","mixed","candidate-on",1)["raw"],54)
    def test_wrong_query(self):
        data=row()
        data["samples"][10]["search"]="wrong"
        with self.assertRaises(AssertionError):
            b1.validate_block(data,"products","mixed","candidate-on",1)
    def test_wrong_probe(self):
        data=row()
        data["samples"][10]["probe"]=0
        with self.assertRaises(AssertionError):
            b1.validate_block(data,"products","mixed","candidate-on",1)
    def test_missing_read(self):
        data=row()
        data["samples"].pop()
        with self.assertRaises(AssertionError):
            b1.validate_block(data,"products","mixed","candidate-on",1)
    def test_bad_time(self):
        data=row()
        data["samples"][3]["end"]=0
        with self.assertRaises(AssertionError):
            b1.validate_block(data,"products","mixed","candidate-on",1)
