"""Synthetic tests for the verifier only; never SQL/HTTP qualification evidence."""
import copy
import importlib.util
import json
import pathlib
import tempfile
import unittest
from unittest.mock import patch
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


def recovery_fixture():
    """Synthetic verifier fixture, not evidence of a SQL execution."""
    cases = (
        ("create", 1, 1, 0, "initial", None, 1),
        ("create-resolution", 1, 1, 0, "initial", "COMMITTED", 1),
        ("update-resolution", 4, 1, 0, "left", "COMMITTED", 2),
        ("terminal-Update", 4, 0, 1, "left", "NOT_EXECUTED", 3),
        ("terminal-SetActive", 4, 0, 1, "left", "NOT_EXECUTED", 4),
        ("terminal-certificate-fault", 4, 0, 0, "left", None, 5),
        ("journal-rollback", 4, 0, 0, "left", None, 6),
        ("lost-ack", 5, 1, 0, "committed lost ACK", None, 7),
        ("lost-ack-resolution", 5, 1, 0, "committed lost ACK", "COMMITTED", 7),
        ("post-commit-cleanup", 6, 1, 0, "committed cleanup failure", None, 8),
        ("post-commit-cleanup-resolution", 6, 1, 0, "committed cleanup failure", "COMMITTED", 8),
    )
    identity = dict(actor=7, epoch="synthetic-epoch", code="synthetic-code")
    entries = []
    for scenario, delta, journal, terminal, name, state, number in cases:
        operation = str(number)
        proof = "ab"*32
        row = dict(WarehouseId=9, Code=identity["code"], Name=name, IsActive=True,
                   RowVersion=f"{delta:016x}")
        result = None
        if state:
            result = dict(state=state, operationId=operation)
            if journal:
                result.update(resultId=9, requestFingerprint=proof)
            else:
                result.update(requestTargetId=9, rejectionCode="Catalog.ConcurrencyConflict")
        entries.append(dict(type="operation", scenario=scenario, operation=operation, target=9, **identity,
            expected=dict(delta=delta, journal=journal, terminal=terminal, name=name, state=state),
            observed=dict(markerBefore=10, marker=10+delta, productBefore=3, productMarker=3,
                journal=[dict(OperationId=operation, DeploymentEpoch=identity["epoch"],
                    ActorUserId=identity["actor"], ResultId=9, PublicProof=proof)] if journal else [],
                terminal=[dict(OperationId=operation, ReasonCode="CatalogConcurrencyConflict",
                    OperatorDatabaseUser="cache02b2_runtime")] if terminal else [],
                rows=[row], resolution=result,
                status=500 if scenario in ("terminal-certificate-fault", "journal-rollback",
                                           "post-commit-cleanup") else 200)))
    names = ([None]*2 + ["initial"]*2 + ["left"]*2 + [None]*2 + ["left"]*5
             + ["committed lost ACK"]*3 + ["committed cleanup failure"]*2)
    for name in names:
        for attempt in range(2):
            entries.append(dict(type="lookup", **identity, attempt=attempt, status=200,
                expectedName=name, expectedPresent=name is not None,
                observed=[dict(id=9, code=identity["code"], name=name, isActive=True)] if name else []))
    return entries


class WorkloadVerifierTests(unittest.TestCase):
    # Mocked CLI calls in synthetic tests must not print SQL qualification
    # messages that could be mistaken for evidence from the real run.
    def setUp(self):
        output = patch("builtins.print")
        output.start()
        self.addCleanup(output.stop)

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

    def test_recovery_empty_and_populated_arrays(self):
        entries = recovery_fixture()
        with tempfile.TemporaryDirectory() as d:
            p = pathlib.Path(d)/"recovery.jsonl"
            def write(rows):
                p.write_text("\n".join(json.dumps(row) for row in rows)+"\n")
            write(entries)
            self.assertEqual(v.validate_recovery(p), {"operations":11, "lookupReceipts":36})
            for index, field in ((0,"terminal"), (3,"journal"), (5,"terminal")):
                bad = copy.deepcopy(entries)
                bad[index]["observed"][field] = {}
                write(bad)
                with self.assertRaises(AssertionError):
                    v.validate_recovery(p)
            write(entries[:-2])
            with self.assertRaises(AssertionError):
                v.validate_recovery(p)

    def test_recovery_rejects_nonhex_or_wrong_length_rowversion(self):
        entries = recovery_fixture()
        with tempfile.TemporaryDirectory() as d:
            p = pathlib.Path(d)/"recovery.jsonl"
            for value in ("\x00\x00\x00\x00\x00\x00\x08\u2019", "AAEIgJGd/wA=", "0x00010880919DFF00",
                          "00010880919DFF", "00010880919DFF0000", "00010880919DFF0Z", None, 123):
                with self.subTest(value=value):
                    bad = copy.deepcopy(entries)
                    bad[0]["observed"]["rows"][0]["RowVersion"] = value
                    p.write_text("\n".join(json.dumps(row) for row in bad)+"\n")
                    with self.assertRaisesRegex(AssertionError, "RowVersion"):
                        v.validate_recovery(p)

    def test_recovery_distinguishes_sql_audit_and_http_rejection(self):
        entries = recovery_fixture()
        with tempfile.TemporaryDirectory() as d:
            p = pathlib.Path(d)/"recovery.jsonl"
            p.write_text("\n".join(json.dumps(row) for row in entries)+"\n")
            self.assertEqual(v.validate_recovery(p), {"operations":11, "lookupReceipts":36})
            for index in (3, 4):
                for field, wrong in (("audit", "Catalog.ConcurrencyConflict"),
                                     ("audit", "CatalogConcurrencyConflict "),
                                     ("http", "CatalogConcurrencyConflict"),
                                     ("http", "Catalog.ConcurrencyConflict "), ("http", None)):
                    with self.subTest(index=index, field=field, wrong=wrong):
                        bad = copy.deepcopy(entries)
                        observed = bad[index]["observed"]
                        if field == "audit":
                            observed["terminal"][0]["ReasonCode"] = wrong
                        else:
                            observed["resolution"]["rejectionCode"] = wrong
                        p.write_text("\n".join(json.dumps(row) for row in bad)+"\n")
                        with self.assertRaisesRegex(AssertionError, "SQL terminal audit" if field == "audit" else "HTTP rejection code"):
                            v.validate_recovery(p)

    def test_workload_summary_survives_failed_recovery_trx(self):
        with tempfile.TemporaryDirectory() as d:
            root = pathlib.Path(d)
            (root/"review-summary.json").write_text("stale")
            with patch.object(v,"ROOT",root), patch.object(v,"validate_workload",return_value={"blocks":80}), \
                    patch.object(v,"trx",side_effect=AssertionError("failed correctness TRX")):
                with self.assertRaises(AssertionError):
                    v.main()
            summary = json.loads((root/"workload-summary.json").read_text())
            self.assertEqual(summary["recoveryDisposition"], "NOT_VERIFIED_BY_THIS_REPORT")
            self.assertFalse((root/"review-summary.json").exists())

    def test_workload_summary_survives_invalid_recovery_receipts(self):
        with tempfile.TemporaryDirectory() as d:
            root = pathlib.Path(d)
            with patch.object(v,"ROOT",root), patch.object(v,"validate_workload",return_value={"blocks":80}), \
                    patch.object(v,"trx"), patch.object(v,"validate_recovery",side_effect=AssertionError("invalid receipts")):
                with self.assertRaises(AssertionError):
                    v.main()
            self.assertTrue((root/"workload-summary.json").exists())
            self.assertFalse((root/"review-summary.json").exists())

    def test_combined_summary_requires_all_gates(self):
        with tempfile.TemporaryDirectory() as d:
            root = pathlib.Path(d)
            with patch.object(v,"ROOT",root), patch.object(v,"validate_workload",return_value={"blocks":80}), \
                    patch.object(v,"trx"), patch.object(v,"validate_recovery",return_value={"operations":11,"lookupReceipts":36}):
                v.main()
            self.assertEqual(json.loads((root/"review-summary.json").read_text())["recoveryDisposition"], "VERIFIED")
            with patch.object(v,"ROOT",root), patch.object(v,"validate_workload",side_effect=AssertionError("invalid workload")):
                with self.assertRaises(AssertionError):
                    v.main()
            self.assertFalse((root/"workload-summary.json").exists())
            self.assertFalse((root/"review-summary.json").exists())

    def test_missing_recovery_rejected(self):
        with tempfile.TemporaryDirectory() as d:
            p = pathlib.Path(d)/"recovery.jsonl"
            p.write_text("")
            with self.assertRaises(AssertionError):
                v.validate_recovery(p)


if __name__ == "__main__":
    unittest.main()
