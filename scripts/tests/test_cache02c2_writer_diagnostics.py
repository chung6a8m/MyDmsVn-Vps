"""Synthetic fail-closed checks for separate F75-04 Customer writer diagnostics."""
import copy
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
import xml.etree.ElementTree as ET

spec = importlib.util.spec_from_file_location(
    "customer_diag", Path(__file__).resolve().parents[1] / "verify-cache02c2-writer-diagnostics.py")
diag = importlib.util.module_from_spec(spec)
spec.loader.exec_module(diag)
SOURCE, CHECKOUT = "a"*40, "b"*40


class CustomerWriterDiagnosticsTests(unittest.TestCase):
    def fixture(self, schema):
        rows = [{"index":i,"beginTicks":(i+50)*10+10,"executeTicks":(i+50)*10+11,
                 "commitTicks":(i+50)*10+13,"endTicks":(i+50)*10+16} for i in range(-50,100)]
        return dict(round=1,schema=schema,complete=True,warmup=50,count=100,tickFrequency=1000,
                    sourceSha=SOURCE,checkoutSha=CHECKOUT,fingerprint=diag.FINGERPRINT[schema],
                    database="MyDmsVnVps07bCiCache02C2"+("Baseline" if schema==21 else "Candidate"),
                    engine="16.0.1",application="cache02_"+"1"*32+"_writer",spid=65,
                    connectionId="11111111-1111-1111-1111-111111111111",
                    productBefore=3,productAfter=3,warehouseBefore=4,warehouseAfter=4,
                    generationBefore=-1 if schema==21 else 12,generationAfter=-1 if schema==21 else 162,
                    samples=rows,preflightTicks=5,waitsBeforeTicks=508,waitsAfterTicks=1508,
                    waitsBefore=[],waitsAfter=[dict(type="WRITELOG",tasks=2,waitMs=4,signalMs=1)])

    def preflight(self, r, schema):
        database = "MyDmsVnVps07bCiCache02C2" + ("Baseline" if schema == 21 else "Candidate")
        # Deliberately different identity values across schemas; business
        # values, not identity allocation, define cross-schema parity.
        offset = 1000 if schema == 22 else 0
        rows = [dict(customerId=i+offset, code=f"C2-{i:03d}", name=f"Customer {i}",
                     address=None, phone=None, taxCode=None, isActive=i % 10 != 0)
                for i in range(1,501)]
        rows.append(dict(customerId=501+offset, code="C2-NATIVE", name="Updated",
                         address="Changed address", phone="111", taxCode="002", isActive=False))
        return dict(round=r, schema=schema, database=database, observedDatabase=database,
                    expectedFingerprint=diag.FINGERPRINT[schema], fingerprint=diag.FINGERPRINT[schema],
                    schemaVersions=schema, fluentVersions=schema, engine="16.0.1",
                    stage="complete", passed=True, failureType=None, rows=rows,
                    sourceSha=SOURCE, checkoutSha=CHECKOUT)

    def test_exact_post_c2_fixture_and_invalid_preflights(self):
        for schema in (21,22):
            diag.validate_preflight(self.preflight(1,schema),1,schema,SOURCE,CHECKOUT)
        for mutate in (
            lambda p:p["rows"].pop(),
            lambda p:p["rows"][-1].update(code="C2-ROLLBACK"),
            lambda p:p["rows"][-1].update(code="C2-001"),
            lambda p:p["rows"][-1].update(isActive=True),
            lambda p:p["rows"][-1].update(phone="000"),
            lambda p:p["rows"][499].update(name="not restored"),
            lambda p:p["rows"][499].update(isActive=True),
            lambda p:p["rows"][0].update(address="unexpected"),
            lambda p:p["rows"][0].update(isActive=1),
            lambda p:p["rows"][1].update(customerId=p["rows"][0]["customerId"]),
            lambda p:p.update(passed=False,stage="validate-fixture",failureType="Xunit.Sdk.EqualException"),
            lambda p:p.update(stage="read-fixture"),
            lambda p:p.update(observedDatabase="wrong"),
            lambda p:p.update(fluentVersions=21),
            lambda p:p.update(fingerprint="wrong"),
            lambda p:p.update(checkoutSha="c"*40),
        ):
            p = self.preflight(1,22)
            mutate(p)
            with self.subTest(mutate=mutate),self.assertRaises(ValueError):
                diag.validate_preflight(p,1,22,SOURCE,CHECKOUT)

    def test_full_inventory_requires_six_successful_preflights(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            folder = root / diag.FOLDER
            folder.mkdir()
            trx = ET.Element("TestRun")
            ET.SubElement(trx,"Counters",total="1",executed="1",passed="1",failed="0",notExecuted="0")
            ET.SubElement(trx,"UnitTestResult",outcome="Passed",
                          testName="AttributeCommittedCustomerUpdatesWithoutReplacingPrimaryGate")
            ET.ElementTree(trx).write(root / (diag.FOLDER + ".trx"))
            for r in range(1,4):
                for schema in (21,22):
                    name = f"r{r}-schema{schema}"
                    n = 2*(r-1)+schema-20
                    d = self.fixture(schema)
                    d.update(round=r,application=f"cache02_{n:032x}_writer",
                             connectionId=f"00000000-0000-0000-0000-{n:012x}")
                    (folder / (name+".json")).write_text(json.dumps(d),encoding="utf-8")
                    (folder / ("preflight-"+name+".json")).write_text(
                        json.dumps(self.preflight(r,schema)),encoding="utf-8")
                    (folder / name).mkdir()
                    ET.ElementTree(self.trace(d)).write(folder / name / "writer-events.xml")
            diag.verify(root,SOURCE,CHECKOUT)
            summary=json.loads((folder / "summary.json").read_text(encoding="utf-8"))
            self.assertEqual(summary["fixturePreflightReceipts"],6)
            path = folder / "preflight-r1-schema21.json"
            path.unlink()
            with self.assertRaisesRegex(ValueError,"inventory"):
                diag.verify(root,SOURCE,CHECKOUT)
            p=self.preflight(1,21)
            p.update(passed=False,stage="validate-fixture",failureType="Xunit.Sdk.EqualException")
            path.write_text(json.dumps(p),encoding="utf-8")
            with self.assertRaisesRegex(ValueError,"failed Customer fixture preflight"):
                diag.verify(root,SOURCE,CHECKOUT)

    def test_valid_both_schemas(self):
        for schema in (21,22):
            phases, waits = diag.validate_receipt(self.fixture(schema),1,schema,SOURCE,CHECKOUT)
            self.assertEqual(phases["total"]["mean"],6)
            self.assertEqual(waits["WRITELOG"]["waitMs"],4)

    def test_wrong_receipts_fail(self):
        for mutate in (
            lambda d:d.update(complete=False),lambda d:d.update(sourceSha="c"*40),
            lambda d:d.update(database="wrong"),lambda d:d.update(fingerprint="bad"),
            lambda d:d.update(connectionId="00000000-0000-0000-0000-000000000000"),
            lambda d:d.update(warehouseAfter=5),lambda d:d.update(generationAfter=161),
            lambda d:d.update(preflightTicks=11),lambda d:d.update(waitsBeforeTicks=1),
            lambda d:d.update(waitsAfterTicks=100),lambda d:d["samples"].pop(),
            lambda d:d.update(waitsBefore=None),
            lambda d:d.update(waitsBefore=[dict(type="WRITELOG",tasks=3,waitMs=5,signalMs=1)]),
        ):
            d = self.fixture(22)
            mutate(d)
            with self.subTest(mutate=mutate),self.assertRaises(ValueError):
                diag.validate_receipt(d,1,22,SOURCE,CHECKOUT)

    def trace(self, d):
        root = ET.Element("xeRecords",application=d["application"],droppedEvents="0",droppedBuffers="0")
        def event(kind, sql, seq):
            e = ET.SubElement(root,"event",name=kind)
            for tag, fields in (("action",dict(event_sequence=seq,client_app_name=d["application"],session_id=d["spid"])),
                                ("data",dict(statement=sql,duration=7,cpu_time=3,logical_reads=2,writes=0,row_count=1))):
                for k,v in fields.items():
                    ET.SubElement(ET.SubElement(e,tag,name=k),"value").text=str(v)
            return e
        for i in range(150):
            if d["schema"]==22:
                event("sp_statement_completed","UPDATE dbo.CatalogLookupGeneration SET Generation=Generation+1 WHERE Family='customers'",2*i+1)
            event("rpc_completed","UPDATE dbo.Customers SET Name=@name WHERE Code=N'C2-500'",2*i+2)
        return root

    def test_trace_work_and_invalid_captures(self):
        for schema in (21,22):
            d = self.fixture(schema)
            with tempfile.TemporaryDirectory() as folder:
                path=Path(folder)/"trace.xml"
                root=self.trace(d)
                ET.ElementTree(root).write(path)
                result=diag.verify_trace(path,d)
                self.assertEqual(result["updateRpc"],150)
                self.assertEqual(result["nestedMarkerStatements"],150 if schema==22 else 0)
                self.assertEqual(result["inclusiveRpcWork"]["logical_reads"],300)
                for mutate in (lambda x:x.set("droppedEvents","1"),lambda x:x.remove(x[-1]),
                               lambda x:x[-1].find("action[@name='session_id']/value").__setattr__("text","66"),
                               lambda x:x[-1].find("action[@name='event_sequence']/value").__setattr__("text",
                                   x[-2].findtext("action[@name='event_sequence']/value")),
                               lambda x:x[-1].find("data[@name='statement']/value").__setattr__("text","UPDATE dbo.Customers SET Name=@name WHERE Code=N'wrong'")):
                    bad=copy.deepcopy(root)
                    mutate(bad)
                    ET.ElementTree(bad).write(path)
                    with self.subTest(schema=schema,mutate=mutate),self.assertRaises(ValueError):
                        diag.verify_trace(path,d)


if __name__ == "__main__":
    unittest.main()
