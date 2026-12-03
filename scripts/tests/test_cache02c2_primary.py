"""Customer-specific primary validator tests; reuse the adversarial B2 fixture."""
import copy
import importlib.util
from pathlib import Path
import unittest
import test_cache02b2_primary as base

spec = importlib.util.spec_from_file_location("customer_primary", Path(__file__).resolve().parents[1] / "verify-cache02c2-primary.py")
customer = importlib.util.module_from_spec(spec)
spec.loader.exec_module(customer)


class CustomerPrimaryEvidenceTests(unittest.TestCase):
    def fixture(self, schema):
        d = base.PrimaryEvidenceTests().fixture()
        d["schema"] = schema
        for key in ("observationBefore", "observationAfter"):
            d[key]["sql"]["databaseName"] = "MyDmsVnVps07bCiCache02C2" + ("Baseline" if schema == 21 else "Candidate")
        d.update(productBefore=3, productAfter=3, warehouseBefore=4, warehouseAfter=4,
                 generationBefore=-1 if schema == 21 else 10,
                 generationAfter=-1 if schema == 21 else 460)
        return d

    def validate(self, d, schema):
        return customer.validate(d, 1, schema, base.SHA, base.CHECKOUT)

    def test_both_exact_schemas(self):
        for schema in (21, 22):
            d = self.fixture(schema)
            d["observationBefore"]["waits"] = []
            result = self.validate(d, schema)
            self.assertEqual(result["measuredPhasesMs"]["total"]["mean"], 6)
            self.assertEqual(result["waitRowsBefore"], 0)
            self.assertEqual(len(result["groupsOf100Ms"]), 4)

    def test_wrong_identity_and_family_marker_fail(self):
        for schema in (21, 22):
            for mutate in (lambda d: d.update(productAfter=4),
                           lambda d: d.update(warehouseAfter=5),
                           lambda d: d.update(generationAfter=0),
                           lambda d: d.update(generationBefore=0),
                           lambda d: d.update(checkoutSha="c"*40),
                           lambda d: d["observationBefore"]["sql"].update(databaseName="MyDmsVnVps07bCiCache02B2Perf21"),
                           lambda d: d["observationAfter"]["sql"].update(databaseName="wrong")):
                d = self.fixture(schema)
                mutate(d)
                with self.subTest(schema=schema, mutate=mutate), self.assertRaises(ValueError):
                    self.validate(d, schema)

    def test_shared_invalid_phases_and_waits_still_fail(self):
        for mutate in (lambda d: d["samples"].pop(),
                       lambda d: d["phases"][51].update(index=0),
                       lambda d: d["observationBefore"].pop("waits"),
                       lambda d: d["observationAfter"]["waits"][0].update(tasks=0),
                       lambda d: d["preflight"].update(spid=52),
                       lambda d: d.update(complete=False)):
            d = self.fixture(22)
            mutate(d)
            with self.subTest(mutate=mutate), self.assertRaises(ValueError):
                self.validate(d, 22)


if __name__ == "__main__":
    unittest.main()
