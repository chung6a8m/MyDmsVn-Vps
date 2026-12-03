"""Focused source/receipt tests for the F75 remediation, no SQL or third-party dependency."""
import importlib.util
import itertools
import os
from pathlib import Path
import re
import subprocess
import unittest

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("f75", ROOT / "scripts/verify-cache02b2-writer-diagnostics.py")
f75 = importlib.util.module_from_spec(spec)
spec.loader.exec_module(f75)


class DiagnosticValidationTests(unittest.TestCase):
    def fixture(self):
        return {"tickFrequency": 1000, "samples": [
            {"index": i, "beginTicks": (i+50)*10, "executeTicks": (i+50)*10+1,
             "commitTicks": (i+50)*10+3, "endTicks": (i+50)*10+6}
            for i in range(-50, 100)]}

    def test_phase_stats_exclude_warmups(self):
        d = self.fixture()
        d["samples"][0]["endTicks"] = 9
        phases = f75.phase_stats(d)
        self.assertEqual(phases["total"]["mean"], 6)
        self.assertEqual(phases["execute"]["p95"], 2)
        self.assertEqual(phases["commit"]["p99"], 3)

    def test_incomplete_duplicate_and_out_of_order_samples_fail(self):
        for change in ("missing", "duplicate", "negative", "overlap"):
            d = self.fixture()
            if change == "missing":
                d["samples"].pop()
            elif change == "duplicate":
                d["samples"][51]["index"] = 0
            elif change == "negative":
                d["samples"][51]["commitTicks"] = -1
            else:
                d["samples"][51]["beginTicks"] = 0
            with self.subTest(change=change), self.assertRaises(ValueError):
                f75.phase_stats(d)

    def test_wait_deltas_do_not_confuse_total_and_signal(self):
        before = [{"type": "WRITELOG", "tasks": 2, "waitMs": 10, "signalMs": 1}]
        after = [{"type": "WRITELOG", "tasks": 5, "waitMs": 19, "signalMs": 3}]
        self.assertEqual(f75.wait_deltas(before, after)["WRITELOG"], {"tasks": 3, "waitMs": 9, "signalMs": 2})
        for invalid in ([], before + before, [{"type": "WRITELOG", "tasks": 1, "waitMs": 9, "signalMs": 1}]):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                f75.wait_deltas(before, invalid)


class IndependentJobTests(unittest.TestCase):
    def setUp(self):
        workflow = (ROOT / ".github/workflows/vps-07b-real-sql.yml").read_text(encoding="utf-8")
        jobs = re.split(r"(?m)^  ([a-z][a-z0-9-]*):\s*\n", workflow)
        self.jobs = dict(zip(jobs[1::2], jobs[2::2]))

    def test_customer_has_own_bootstrap_and_no_warehouse_dependency(self):
        retained, warehouse, screening, customer = (self.jobs[name] for name in
            ("retained-sql", "warehouse-sql", "customer-screening-sql", "customer-sql"))
        for job in (retained, warehouse, screening, customer):
            self.assertNotRegex(job, r"(?m)^    needs:")
            self.assertIn("Start private throwaway SQL2022 with no persistent volume", job)
            self.assertIn("Prepare isolated ephemeral SQL2022 TLS with verified localhost cert", job)
            self.assertIn("Remove disposable SQL container, no persisted data", job)
            self.assertNotIn("continue-on-error:", job)
        for gate in ("CatalogLookupCacheB2SqlTests", "CatalogLookupCacheB3SqlTests",
                     "CatalogLookupCacheB3BenchmarkSqlTests", "CatalogLookupCacheB2WriterDiagnosticsSqlTests",
                     "scripts/verify-cache02b2.py", "scripts/verify-cache02b2-primary.py",
                     "scripts/verify-cache02b2-writer-diagnostics.py", "scripts/verify-cache02b3-workload.py"):
            self.assertIn(gate, warehouse)
            self.assertNotIn(gate, retained)
            self.assertNotIn(gate, customer)
            self.assertNotIn(gate, screening)
        self.assertIn("Locked restore and compile Warehouse SQL test graph", warehouse)
        self.assertIn("CACHE02B.1 disposable Warehouse and searched lookup screening", retained)
        for gate in ("CatalogLookupCacheC1SqlTests", "scripts/verify-cache02c1.py"):
            self.assertIn(gate, screening)
            for job in (retained, warehouse, customer):
                self.assertNotIn(gate, job)
        for gate in ("CatalogLookupCacheC2SqlTests", "CatalogLookupCacheC3SqlTests",
                     "CatalogLookupCacheC3BenchmarkSqlTests", "CatalogLookupCacheC2WriterDiagnosticsSqlTests",
                     "scripts/verify-cache02c2-candidate.py", "scripts/verify-cache02c2-primary.py",
                     "scripts/verify-cache02c2-writer-diagnostics.py", "scripts/verify-cache02c3-candidate.py",
                     "scripts/verify-cache02c3-benchmark.py"):
            self.assertIn(gate, customer)
            for job in (retained, warehouse, screening):
                self.assertNotIn(gate, job)
        self.assertLess(customer.index("CatalogLookupCacheC2SqlTests"), customer.index("CatalogLookupCacheC3BenchmarkSqlTests"))
        self.assertLess(customer.index("CatalogLookupCacheC3BenchmarkSqlTests"), customer.index("CatalogLookupCacheC2WriterDiagnosticsSqlTests"))
        self.assertIn('test "$c2diagnostics" = 0', customer)
        self.assertIn("cache02c2-committed-writer-diagnostics", customer)

    def test_warehouse_storage_is_presized_before_migration_and_gate_is_mandatory(self):
        warehouse = self.jobs["warehouse-sql"]
        self.assertIn('if test "$db" = "$baseline" || test "$db" = "$perf21"; then', warehouse)
        self.assertIn("MyDmsVnVps07bCiCache02B2Baseline',N'MyDmsVnVps07bCiCache02B2Perf21'", warehouse)
        self.assertLess(warehouse.index("SIZE=64MB"), warehouse.index("migrate schema21 | tee"))
        self.assertLess(warehouse.index("SIZE=128MB"), warehouse.index("migrate schema21 | tee"))
        self.assertEqual(warehouse.count("FILEGROWTH=64MB"), 2)
        self.assertIn("delayed_durability_desc<>N'DISABLED'", warehouse)
        for step in ("Validate F75-01 primary untraced timing attribution",
                     "Validate CACHE02B.2 raw writer qualification",
                     "Preserve CACHE02B.2 raw receipts"):
            self.assertIn("- name: " + step + "\n        if: always()", warehouse)
        self.assertNotIn("continue-on-error:", warehouse)

    def test_aggregate_keeps_original_check_name_and_rejects_non_success(self):
        aggregate = self.jobs["ephemeral-sql"]
        self.assertIn("name: Real SQL2022 TLS / independent fresh and DbUp9-13 source oracle", aggregate)
        self.assertIn("needs: [runner-compile, retained-sql, warehouse-sql, customer-screening-sql, customer-sql]", aggregate)
        self.assertIn("always()", aggregate)
        self.assertNotIn("continue-on-error:", aggregate)
        shell = aggregate.split("        run: |\n", 1)[1]
        shell = "\n".join(line[10:] for line in shell.splitlines() if line.strip())
        keys = ("RUNNER_COMPILE_RESULT", "RETAINED_SQL_RESULT", "WAREHOUSE_SQL_RESULT", "CUSTOMER_SCREENING_SQL_RESULT", "CUSTOMER_SQL_RESULT")
        for statuses in itertools.product(("success", "failure", "skipped", "cancelled", ""), repeat=5):
            env = dict(os.environ, **dict(zip(keys, statuses)))
            run = subprocess.run(["bash", "-c", shell], env=env, capture_output=True)
            self.assertEqual(run.returncode == 0, statuses == ("success",)*5, statuses)


if __name__ == "__main__":
    unittest.main()
