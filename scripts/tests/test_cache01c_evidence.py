"""Run the evidence exporter against controlled TRX receipts, including failures."""
import copy
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from xml.sax.saxutils import escape


SCRIPT = Path(__file__).resolve().parents[1] / "cache01c_evidence.py"
PREFIXES = {
    "store": "CACHE01C_SAMPLE_JSON: ",
    "http": "CACHE01C_HTTP_JSON: ",
    "xe": "CACHE01C_SQL_XE_JSON: ",
    "lostHttpAck": "CACHE01C_LOST_HTTP_ACK_JSON: ",
    "commitFailure": "CACHE01C_COMMIT_FAILURE_JSON: ",
}
FILES = {
    "store": "cache01c-store-benchmark.json",
    "http": "cache01c-http-benchmark.json",
    "xe": "cache01c-sql-xe.json",
    "recovery": "cache01c-recovery.json",
    "summary": "cache01c-evidence-summary.json",
}


def complete_records():
    """Literal sample/counter contracts; no exporter functions build expectations."""
    records = {name: [] for name in PREFIXES}
    event = {"cpuUs": 2, "logicalReads": 3, "durationUs": 4}
    for round_number in (1, 2, 3):
        for mode, probes, raw in (("off", 0, 200), ("cold", 400, 200), ("warm", 200, 0)):
            records["store"].append({
                "round": round_number, "mode": mode, "checks": 200,
                "samples": [1.25] * 200, "probes": probes, "rawSnapshots": raw,
                "engine": "fixture-engine", "extraDiagnostic": "preserved",
            })
            records["xe"].append({
                "round": round_number, "mode": mode, "checks": 200,
                "probes": [dict(event) for _ in range(probes)],
                "raw": [dict(event) for _ in range(raw)],
                "markerExclusiveLockMs": [0.5, 1.25], "observedWaitMs": 2.5,
            })
        for mode, count, probes, raw in (("off", 200, 0, 200), ("cold-first", 1, 2, 1), ("warm", 200, 200, 0)):
            records["http"].append({
                "round": round_number, "mode": mode, "checks": count,
                "samples": [2.5] * count, "probes": probes,
                "rawSnapshots": raw, "sessionValidations": count,
            })
    records["lostHttpAck"] = [{
        "correlation": "lost-http-correlation", "operation": "committed-operation",
        "audit": "committed-audit", "generationBefore": 99, "generationAfter": 111,
        "journalRows": 1, "securityResultRows": 1, "auditRows": 1,
    }]
    records["commitFailure"] = [{
        "correlation": "failed-commit-correlation", "operation": "rolled-back-operation",
        "audit": "rolled-back-audit", "generationBefore": 83, "generationAfter": 83,
        "journalRows": 0, "securityResultRows": 0, "auditRows": 0,
        "uncommittedRows": 1, "killed": 1, "failedCommit": 1,
        "resolution": "Operation.NotObserved",
    }]
    return records


def trx_text(records, counters=None):
    counters = counters or {"total": "11", "executed": "11", "passed": "11", "failed": "0", "notExecuted": "0"}
    lines = []
    for family, rows in records.items():
        for row in rows:
            payload = row if isinstance(row, str) else json.dumps(row)
            lines.append(PREFIXES[family] + payload)
    attributes = " ".join(f'{key}="{value}"' for key, value in counters.items())
    outcome = "Failed" if counters.get("failed") == "1" else "Passed"
    other_results = "".join(
        f'<UnitTestResult testName="ControlledAcceptance{number}" outcome="Passed"/>'
        for number in range(2, 12)
    )
    return f'''<?xml version="1.0" encoding="UTF-8"?>
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results><UnitTestResult testName="ControlledAcceptance" outcome="{outcome}">
    <Output><StdOut>{escape(chr(10).join(lines))}</StdOut></Output>
  </UnitTestResult>{other_results}</Results>
  <ResultSummary outcome="{outcome}"><Counters {attributes}/></ResultSummary>
</TestRun>'''


class Cache01cEvidenceTests(unittest.TestCase):
    def run_export(self, records=None, counters=None, text=None, missing=False):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        root = Path(directory.name)
        trx = root / "acceptance.trx"
        output = root / "exports"
        if not missing:
            trx.write_text(text if text is not None else trx_text(records or complete_records(), counters), encoding="utf-8")
        result = subprocess.run(
            [sys.executable, str(SCRIPT), "--trx", str(trx), "--output-directory", str(output)],
            capture_output=True, text=True, check=False,
        )
        return result, output

    def exports(self, output):
        values = {}
        for family, filename in FILES.items():
            path = output / filename
            self.assertTrue(path.is_file(), f"Missing {filename}; available evidence must survive validation failure")
            values[family] = json.loads(path.read_text(encoding="utf-8"))
        return values

    def assert_rejected(self, result, data, scope):
        self.assertEqual(1, result.returncode, result.stdout + result.stderr)
        self.assertFalse(data["summary"]["validationPassed"])
        self.assertTrue(any(error["scope"] == scope for error in data["summary"]["errors"]))

    def test_complete_acceptance_exports_all_families_and_succeeds(self):
        result, output = self.run_export()
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        data = self.exports(output)
        self.assertEqual((9, 9, 9, 2), tuple(len(data[key]) for key in ("store", "http", "xe", "recovery")))
        self.assertEqual("preserved", data["store"][0]["extraDiagnostic"])
        self.assertEqual("committed-operation", data["recovery"][0]["operation"])
        self.assertEqual("rolled-back-operation", data["recovery"][1]["operation"])
        self.assertTrue(data["summary"]["validationPassed"])
        self.assertEqual([], data["summary"]["errors"])

    def test_failed_suite_preserves_all_available_records(self):
        counters = {"total": "11", "executed": "11", "passed": "10", "failed": "1", "notExecuted": "0"}
        result, output = self.run_export(counters=counters)
        data = self.exports(output)
        self.assert_rejected(result, data, "acceptance")
        self.assertEqual(counters, data["summary"]["counters"])
        self.assertEqual((9, 9, 9, 2), tuple(len(data[key]) for key in ("store", "http", "xe", "recovery")))

    def test_missing_xe_keeps_benchmarks_and_recovery_but_fails(self):
        records = complete_records()
        records["xe"] = []
        result, output = self.run_export(records)
        data = self.exports(output)
        self.assert_rejected(result, data, "xe")
        self.assertEqual([], data["xe"])
        self.assertEqual((9, 9, 2), tuple(len(data[key]) for key in ("store", "http", "recovery")))

    def test_malformed_json_does_not_hide_other_rows_or_families(self):
        records = complete_records()
        records["store"][4] = '{"round": 2, "mode": "cold", BROKEN'
        result, output = self.run_export(records)
        data = self.exports(output)
        self.assert_rejected(result, data, "store")
        self.assertEqual((8, 9, 9, 2), tuple(len(data[key]) for key in ("store", "http", "xe", "recovery")))
        self.assertEqual("warm", data["store"][-1]["mode"])

    def test_malformed_row_shape_is_exported_without_stopping_other_families(self):
        for bad_row in ({"round": 1, "mode": "off"}, None, [1, 2]):
            with self.subTest(row=bad_row):
                records = complete_records()
                records["store"][0] = bad_row
                result, output = self.run_export(records)
                data = self.exports(output)
                self.assert_rejected(result, data, "store")
                self.assertEqual(bad_row, data["store"][0])
                self.assertEqual((9, 9, 9, 2), tuple(len(data[key]) for key in ("store", "http", "xe", "recovery")))

    def test_duplicate_or_missing_expected_round_mode_cannot_pass(self):
        for family in ("store", "http", "xe"):
            for duplicate in (False, True):
                with self.subTest(family=family, duplicate=duplicate):
                    records = complete_records()
                    if duplicate:
                        records[family][-1] = copy.deepcopy(records[family][0])
                    else:
                        records[family].pop()
                    result, output = self.run_export(records)
                    data = self.exports(output)
                    self.assert_rejected(result, data, family)
                    self.assertEqual(9 if duplicate else 8, len(data[family]))

    def test_acceptance_counts_and_skips_remain_strict(self):
        for field, value in (("total", "10"), ("executed", "10"), ("passed", "10"), ("failed", "1"), ("notExecuted", "1")):
            with self.subTest(field=field):
                counters = {"total": "11", "executed": "11", "passed": "11", "failed": "0", "notExecuted": "0"}
                counters[field] = value
                result, output = self.run_export(counters=counters)
                self.assert_rejected(result, self.exports(output), "acceptance")

    def test_benchmark_counts_and_nonnegative_samples_remain_strict(self):
        mutations = (
            ("store", 0, "checks", 199), ("store", 0, "samples", [1.0] * 199),
            ("store", 0, "samples", [-1.0] + [1.0] * 199),
            ("store", 0, "probes", 1), ("store", 0, "rawSnapshots", 199),
            ("http", 0, "checks", 199), ("http", 0, "samples", [1.0] * 199),
            ("http", 0, "samples", [-1.0] + [1.0] * 199),
            ("http", 0, "sessionValidations", 199), ("http", 0, "probes", 1),
            ("http", 0, "rawSnapshots", 199), ("http", 1, "samples", [2.5, 2.5]),
        )
        for family, index, field, value in mutations:
            with self.subTest(family=family, field=field, index=index):
                records = complete_records()
                records[family][index][field] = value
                result, output = self.run_export(records)
                self.assert_rejected(result, self.exports(output), family)

    def test_xe_cost_counts_lock_tenure_and_wait_remain_strict(self):
        for field, value in (("checks", 199), ("raw", []), ("probes", [{"cpuUs": 1, "logicalReads": 1, "durationUs": 1}]),
                             ("markerExclusiveLockMs", []), ("markerExclusiveLockMs", [-1]), ("observedWaitMs", -1)):
            with self.subTest(field=field, value=value):
                records = complete_records()
                records["xe"][0][field] = value
                result, output = self.run_export(records)
                self.assert_rejected(result, self.exports(output), "xe")
        for event_kind, field in (("raw", "cpuUs"), ("raw", "logicalReads"), ("raw", "durationUs"), ("probes", "cpuUs")):
            with self.subTest(event_kind=event_kind, field=field):
                records = complete_records()
                records["xe"][1][event_kind][0][field] = -1
                result, output = self.run_export(records)
                self.assert_rejected(result, self.exports(output), "xe")

    def test_recovery_receipts_and_outcomes_remain_strict(self):
        for family in ("lostHttpAck", "commitFailure"):
            for field, value in (("correlation", ""), ("operation", ""), ("journalRows", 2), ("securityResultRows", 2), ("auditRows", 2)):
                with self.subTest(family=family, field=field):
                    records = complete_records()
                    records[family][0][field] = value
                    result, output = self.run_export(records)
                    self.assert_rejected(result, self.exports(output), "recovery")
        for field, value in (("failedCommit", 0), ("resolution", "Committed")):
            with self.subTest(field=field):
                records = complete_records()
                records["commitFailure"][0][field] = value
                result, output = self.run_export(records)
                self.assert_rejected(result, self.exports(output), "recovery")
        records = complete_records()
        records["commitFailure"] = []
        result, output = self.run_export(records)
        data = self.exports(output)
        self.assert_rejected(result, data, "recovery")
        self.assertEqual(1, len(data["recovery"]))

    def test_missing_or_unreadable_trx_still_writes_empty_exports_and_summary(self):
        for text in (None, "<TestRun><broken>"):
            with self.subTest(text=text):
                result, output = self.run_export(text=text, missing=text is None)
                data = self.exports(output)
                self.assert_rejected(result, data, "trx")
                self.assertEqual((0, 0, 0, 0), tuple(len(data[key]) for key in ("store", "http", "xe", "recovery")))


if __name__ == "__main__":
    unittest.main()
