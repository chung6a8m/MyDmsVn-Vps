import contextlib
import importlib.util
import io
import json
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

MODULE = Path(__file__).resolve().parents[1] / "evaluate-cache02a1-focused-perf.py"
spec = importlib.util.spec_from_file_location("cache02perf", MODULE)
perf = importlib.util.module_from_spec(spec)
spec.loader.exec_module(perf)


class FocusedPerfEvidenceTests(unittest.TestCase):
    def test_metrics_keep_outliers_and_nearest_rank(self):
        value = perf.metrics([1.0] * 99 + [100.0], 200, 300, 100)
        self.assertEqual(value["count"], 100)
        self.assertEqual(value["p99Ms"], 1)
        self.assertEqual(value["maxMs"], 100)
        self.assertAlmostEqual(value["meanMs"], 1.99)
        self.assertEqual(value["cpuUsPerOperation"], 2)
        self.assertEqual(value["logicalReadsPerOperation"], 3)

    def test_no_empty_invalid_or_unobserved_metrics(self):
        for values, count in (([], 0), ([0.0], 1), ([float("nan")], 1), ([1.0, 2.0], 1)):
            with self.subTest(values=values), self.assertRaises(ValueError):
                perf.metrics(values, 1, 1, count)

    def test_tolerance_uses_larger_absolute_or_relative_margin(self):
        rule = {"absolute": 1.0, "relative": .2}
        self.assertTrue(perf.compare(1, 2, rule)["withinTolerance"])
        self.assertFalse(perf.compare(1, 2.001, rule)["withinTolerance"])
        self.assertEqual(perf.compare(10, 12, rule)["allowedIncrease"], 2)
        self.assertTrue(perf.compare(10, 12, rule)["withinTolerance"])
        self.assertFalse(perf.compare(10, 12.001, rule)["withinTolerance"])

    def test_xe_rejects_drops_missing_app_and_nested_events(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            health = root / "t-xe-health.json"
            event = root / "t-xe.xml"
            health.write_text(json.dumps({"dropped_event_count": 1, "dropped_buffer_count": 0}))
            with self.assertRaises(ValueError):
                perf.read_xe(root, "t", {"lookup": "app"})
            health.write_text(json.dumps({"dropped_event_count": 0, "dropped_buffer_count": 0}))
            xml = """<xeRecords session="t"><record fileName="f" fileOffset="1">
<event name="rpc_completed" timestamp="2026-01-01T00:00:00Z">
<action name="event_sequence"><value>1</value></action>
<action name="session_id"><value>55</value></action>
<action name="client_app_name"><value>app</value></action>
<data name="cpu_time"><value>12</value></data>
<data name="logical_reads"><value>3</value></data>
</event></record></xeRecords>"""
            event.write_text(xml)
            result, count = perf.read_xe(root, "t", {"lookup": "app"})
            self.assertEqual(count, 1)
            self.assertEqual(result["lookup"]["cpu"], 12)
            self.assertEqual(result["lookup"]["reads"], 3)
            # Multiple events legitimately share a file block offset.
            second = xml[xml.index("<record"):xml.index("</record>") + len("</record>")]
            event.write_text(xml.replace("</xeRecords>", second.replace(
                '<action name="event_sequence"><value>1</value>', '<action name="event_sequence"><value>2</value>') + "</xeRecords>"))
            result, count = perf.read_xe(root, "t", {"lookup": "app"})
            self.assertEqual(count, 2)
            self.assertEqual(result["lookup"]["reads"], 6)
            event.write_text(xml.replace("</xeRecords>", second + "</xeRecords>"))
            with self.assertRaises(ValueError):
                perf.read_xe(root, "t", {"lookup": "app"})
            event.write_text(xml)
            with self.assertRaises(ValueError):
                perf.read_xe(root, "t", {"lookup": "wrong"})
            event.write_text(xml.replace("rpc_completed", "sp_statement_completed"))
            with self.assertRaises(ValueError):
                perf.read_xe(root, "t", {"lookup": "app"})

    def test_mixed_error_capture_requires_zero_drops_and_contiguous_sequence(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            health = root / "m-xe-health.json"
            events = root / "m-xe.xml"
            rpc = """<record fileName="f" fileOffset="0">
<event name="rpc_completed" timestamp="2026-01-01T00:00:00Z">
<action name="event_sequence"><value>1</value></action>
<action name="session_id"><value>55</value></action>
<action name="client_app_name"><value>writer</value></action>
<data name="cpu_time"><value>12</value></data>
<data name="logical_reads"><value>3</value></data>
</event></record>"""
            err = """<record fileName="f" fileOffset="0">
<event name="error_reported" timestamp="2026-01-01T00:00:00Z">
<action name="event_sequence"><value>2</value></action>
<action name="session_id"><value>55</value></action>
<action name="client_app_name"><value>writer</value></action>
<data name="error_number"><value>547</value></data>
<data name="severity"><value>16</value></data>
<data name="message"><value>Constraint CK_Cache02_Fault</value></data>
</event></record>"""
            def write(records, event_drops=0, buffer_drops=0):
                health.write_text(json.dumps({"dropped_event_count": event_drops,
                                               "dropped_buffer_count": buffer_drops}))
                events.write_text('<xeRecords session="mixed">' + records + '</xeRecords>')
            write(rpc + err)
            result, count = perf.read_xe(root, "m", {"journal": "writer"}, allow_errors=True)
            self.assertEqual(count, 2)
            self.assertEqual(result["journal"]["commands"], 1)
            self.assertEqual(result["journal"]["errors"][0]["number"], 547)
            with self.assertRaises(ValueError):
                perf.read_xe(root, "m", {"journal": "writer"})
            for event_drops, buffer_drops in ((1, 0), (0, 1)):
                write(rpc + err, event_drops, buffer_drops)
                with self.assertRaisesRegex(ValueError, "dropped XE"):
                    perf.read_xe(root, "m", {"journal": "writer"}, allow_errors=True)
            write(rpc + err.replace("<value>2</value>", "<value>3</value>"))
            with self.assertRaisesRegex(ValueError, "missing XE event sequence"):
                perf.read_xe(root, "m", {"journal": "writer"}, allow_errors=True)
            write(rpc.replace("<value>1</value>", "<value>2</value>") +
                  err.replace("<value>2</value>", "<value>3</value>"))
            with self.assertRaisesRegex(ValueError, "missing XE event sequence"):
                perf.read_xe(root, "m", {"journal": "writer"}, allow_errors=True)

    def test_resource_identity_requires_database_type_hobt_and_description(self):
        owner = {"databaseId": 5, "resourceType": "KEY", "resourceId": 1234, "description": "(abcd)"}
        self.assertTrue(perf.same_resource(owner, dict(owner)))
        for field, value in (("databaseId", 6), ("resourceType", "PAGE"), ("resourceId", 999), ("description", "(efgh)")):
            waiter = dict(owner)
            waiter[field] = value
            self.assertFalse(perf.same_resource(owner, waiter))


    @staticmethod
    def paired_report(status="WITHIN_PINNED_TOLERANCE"):
        # Stub only the already-qualified paired analysis; exercise real mixed
        # evidence validation and the CLI's combined exit/report boundary.
        return {"status": status, "sampleCount": 24000, "pairedXeEvents": 57600,
                "comparisons": [{"metric": "meanMs", "withinTolerance": status != "REVIEW_REQUIRED"}],
                "findings": [{"metric": "meanMs"}] if status == "REVIEW_REQUIRED" else []}

    @staticmethod
    def mixed_trx(root, passed):
        counters = 'total="1" executed="1" passed="1" failed="0" notExecuted="0"' if passed else \
            'total="1" executed="1" passed="0" failed="1" notExecuted="0"'
        outcome = "Passed" if passed else "Failed"
        (root / "mixed.trx").write_text(
            f'<TestRun><ResultSummary><Counters {counters}/></ResultSummary>'
            f'<Results><UnitTestResult testName="DirectWriterJournalWriterAndCommittedProbeContendOnSameMarker" '
            f'outcome="{outcome}"/></Results></TestRun>', encoding="utf-8")

    @staticmethod
    def run_cli(root, protocol):
        with patch.object(perf.sys, "argv", ["evaluate", "--root", str(root), "--protocol", str(protocol)]), \
                contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            status = perf.main()
        return status, json.loads((root / "qualification.json").read_text(encoding="utf-8")), \
            json.loads((root / "paired-qualification.json").read_text(encoding="utf-8"))

    def test_mixed_failure_preserves_paired_report_and_nonzero_gate(self):
        for failure in ("missing-trx", "failed-trx", "missing-locks"):
            for paired_status in ("WITHIN_PINNED_TOLERANCE", "REVIEW_REQUIRED"):
                with self.subTest(failure=failure, paired_status=paired_status), tempfile.TemporaryDirectory() as td:
                    root = Path(td)
                    protocol = root / "protocol.json"
                    protocol.write_text(json.dumps({"mixedCases": ["commit-commit", "commit-rollback",
                                                                    "rollback-commit", "rollback-rollback"]}))
                    if failure != "missing-trx":
                        self.mixed_trx(root, passed=failure == "missing-locks")
                    paired = self.paired_report(paired_status)
                    with patch.object(perf, "evaluate_paired", return_value=paired):
                        code, combined, standalone = self.run_cli(root, protocol)
                    self.assertEqual(code, 1)
                    self.assertEqual(combined["status"], "EVIDENCE_INVALID")
                    self.assertEqual(combined["pairedStatus"], paired_status)
                    self.assertEqual(combined["mixedStatus"], "EVIDENCE_INVALID")
                    self.assertIn("error", combined)
                    self.assertNotIn("mixed", combined)
                    self.assertEqual(combined["sampleCount"], 24000)
                    self.assertEqual(combined["comparisons"], paired["comparisons"])
                    self.assertEqual(combined["findings"], paired["findings"])
                    self.assertEqual(standalone, paired)

    def test_valid_mixed_does_not_waive_paired_tolerance(self):
        cases = ["commit-commit", "commit-rollback", "rollback-commit", "rollback-rollback"]
        for paired_status, expected_code in (("WITHIN_PINNED_TOLERANCE", 0), ("REVIEW_REQUIRED", 1)):
            with self.subTest(paired_status=paired_status), tempfile.TemporaryDirectory() as td:
                root = Path(td)
                protocol = root / "protocol.json"
                protocol.write_text(json.dumps({"mixedCases": cases}))
                self.mixed_trx(root, passed=True)
                (root / "mixed-complete.json").write_text(json.dumps(
                    {"cases": 4, "databaseId": 5, "fingerprint": perf.FINGERPRINTS["20"]}))
                paired = self.paired_report(paired_status)
                with patch.object(perf, "evaluate_paired", return_value=paired), \
                        patch.object(perf, "check_mixed", side_effect=lambda _, case: {
                            "case": case, "markerOwner": {"databaseId": 5}}) as check:
                    code, combined, standalone = self.run_cli(root, protocol)
                self.assertEqual(check.call_count, 4)
                self.assertEqual(code, expected_code)
                self.assertEqual(combined["status"], paired_status)
                self.assertEqual(combined["pairedStatus"], paired_status)
                self.assertEqual(combined["mixedStatus"], "VERIFIED")
                self.assertEqual([x["case"] for x in combined["mixed"]], cases)
                self.assertEqual(standalone, paired)

    def test_invalid_paired_replaces_stale_report_and_never_passes(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            protocol = root / "protocol.json"
            (root / "paired-qualification.json").write_text(json.dumps(self.paired_report()))
            with patch.object(perf, "evaluate_paired", side_effect=ValueError("missing paired samples")), \
                    patch.object(perf, "evaluate_mixed") as mixed:
                code, combined, standalone = self.run_cli(root, protocol)
            mixed.assert_not_called()
            self.assertEqual(code, 1)
            self.assertEqual(combined["status"], "EVIDENCE_INVALID")
            self.assertEqual(combined["pairedStatus"], "EVIDENCE_INVALID")
            self.assertEqual(combined["mixedStatus"], "NOT_VERIFIED")
            self.assertEqual(standalone["status"], "EVIDENCE_INVALID")
            self.assertNotIn("comparisons", standalone)
            self.assertIn("missing paired samples", standalone["error"])


if __name__ == "__main__":
    unittest.main()
