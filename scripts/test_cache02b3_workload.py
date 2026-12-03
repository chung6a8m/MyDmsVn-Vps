"""Synthetic tests for the verifier only; never SQL/HTTP qualification evidence."""
import copy
import importlib.util
import pathlib
import tempfile
import unittest
import xml.etree.ElementTree as ET

spec = importlib.util.spec_from_file_location("b3workload", pathlib.Path(__file__).with_name("verify-cache02b3-workload.py"))
v = importlib.util.module_from_spec(spec)
spec.loader.exec_module(v)


def block(case):
    rnd, scope, rate, mode = case
    mixed, on = scope == "mixed", mode == "on"
    n = v.N
    writes = n*rate//1000
    wr, pr = (n//2, n//2) if mixed else (n, 0)
    ww, pw = (writes//2, writes//2) if mixed else (writes, 0)
    w, p = 5, 12
    receipts = []
    for i in range(writes):
        family = "products" if mixed and i%2 else "warehouses"
        wb, pb = w, p
        w += family == "warehouses"
        p += family == "products"
        receipts.append(dict(index=i*(n//writes), family=family, ms=0.1,
                             wBefore=wb, wAfter=w, pBefore=pb, pAfter=p))
    return dict(schema=21, round=rnd, scope=scope, ratePerMille=rate, mode=mode,
                sequence=list(v.matrix()).index(case),
                families=("products,warehouses" if on else "products") if mixed else ("warehouses" if on else ""),
                traceEnabled=rnd==4, pooling=True, complete=True, app="cache02b3w_"+"a"*32,
                expectedCount=n, samples=[dict(index=i, family="products" if mixed and i%2 else "warehouses", ms=0.5) for i in range(n)],
                writers=receipts, w0=5, p0=12, w1=w, p1=p,
                warehouseProbes=wr+ww if on else 0, productProbes=pr+pw if mixed else 0,
                warehouseRaw=ww if on else wr, productRaw=pw if mixed else 0,
                allocations=123456, heapDelta=-50, gc=[1,0,0], elapsedMs=n+writes)


class WorkloadVerifierTests(unittest.TestCase):
    def test_matrix_and_pair_order(self):
        cases = list(v.matrix())
        self.assertEqual(len(cases), 80)
        self.assertEqual(len(set(cases)), 80)
        self.assertEqual(sum(v.N*c[2]//1000 for c in cases), 5152)
        for scope in ("warehouse", "mixed"):
            for rate in v.RATES:
                orders = [[c[3] for c in cases if c[:3] == (rnd,scope,rate)] for rnd in (1,2,3)]
                self.assertEqual(orders[0], orders[2])
                self.assertEqual(orders[0], orders[1][::-1])

    def test_all_valid_block_modes(self):
        for order, case in enumerate(v.matrix()):
            result = v.validate_block(block(case), case, order)
            self.assertEqual(result["reader"]["n"], v.N)
            self.assertEqual(result["reader"]["p95"], 0.5)

    def test_wrong_configuration_is_rejected(self):
        case = (1,"mixed",1,"off")
        row = block(case)
        row["families"] = "products,warehouses"
        with self.assertRaises(AssertionError):
            v.validate_block(row, case, row["sequence"])

    def test_wrong_generation_and_schedule_rejected(self):
        case = (1,"mixed",1,"on")
        valid = block(case)
        for key in ("pAfter","index","family"):
            row = copy.deepcopy(valid)
            row["writers"][0][key] = None
            with self.assertRaises(AssertionError):
                v.validate_block(row, case, row["sequence"])

    def test_partial_or_duplicate_reads_rejected(self):
        case = (1,"warehouse",0,"on")
        valid = block(case)
        for field,value in (("complete",False), ("warehouseProbes",0)):
            row = copy.deepcopy(valid)
            row[field] = value
            with self.assertRaises(AssertionError):
                v.validate_block(row, case, row["sequence"])
        row = copy.deepcopy(valid)
        row["samples"][1] = row["samples"][0]
        with self.assertRaises(AssertionError):
            v.validate_block(row, case, row["sequence"])

    def test_xe_counts_identity_and_drop_gate(self):
        row = dict(app="app", warehouseProbes=1, productProbes=1, warehouseRaw=1, productRaw=0)
        root = ET.Element("xeRecords", application="app", droppedEvents="0", droppedBuffers="0")
        for i, sql in enumerate(("SELECT Generation FROM dbo.CatalogLookupGeneration",
                                 "SELECT Generation FROM dbo.CatalogLookupGeneration",
                                 "SELECT Name FROM dbo.Warehouses")):
            event = ET.SubElement(root,"event")
            for typ,name,val in (("action","client_app_name","app"),("action","event_sequence",str(i)),
                                 ("data","statement",sql),("data","cpu_time","1"),("data","logical_reads","2")):
                ET.SubElement(ET.SubElement(event,typ,name=name),"value").text = val
        with tempfile.TemporaryDirectory() as d:
            p = pathlib.Path(d)/"xe.xml"
            ET.ElementTree(root).write(p)
            self.assertEqual(v.validate_xe(p,row)["probe"]["logicalReads"],4)
            row["productRaw"] = 1
            with self.assertRaises(AssertionError):
                v.validate_xe(p,row)
            row["productRaw"] = 0
            root.set("droppedEvents","1")
            ET.ElementTree(root).write(p)
            with self.assertRaises(AssertionError):
                v.validate_xe(p,row)

    def test_missing_recovery_rejected(self):
        with tempfile.TemporaryDirectory() as d:
            p = pathlib.Path(d)/"recovery.jsonl"
            p.write_text("")
            with self.assertRaises(AssertionError):
                v.validate_recovery(p)


if __name__ == "__main__":
    unittest.main()
