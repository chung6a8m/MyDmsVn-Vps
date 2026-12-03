"""Adversarial checks for the same-sample F75 evidence validator."""
import copy
import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location("primary", Path(__file__).resolve().parents[1]/"verify-cache02b2-primary.py")
primary = importlib.util.module_from_spec(spec)
spec.loader.exec_module(primary)
SHA = "a"*40
CHECKOUT = "b"*40

class PrimaryEvidenceTests(unittest.TestCase):
    def fixture(self):
        sql = dict(engine="16.0.1", databaseId=8, databaseName="MyDmsVnVps07bCiCache02B2Perf21",
                   recoveryModel="FULL", delayedDurability="DISABLED", compatibilityLevel=160,
                   readCommittedSnapshot=False, snapshotIsolation="OFF", logReuseWait="NOTHING",
                   waits=[dict(type="WRITELOG",tasks=1,waitMs=2,signalMs=0)],
                   files=[dict(fileId=i,type=k,sizePages=1024,growth=1024,percentGrowth=False,
                               reads=0,bytesRead=0,readStallMs=0,writes=1,bytesWritten=512,writeStallMs=1)
                          for i,k in ((1,"ROWS"),(2,"LOG"))])
        before=dict(observedTicks=0,spid=51,sql=sql,gcCollections=[0,0,0],allocatedBytes=100)
        after=copy.deepcopy(before)
        after["observedTicks"]=5000
        after["sql"]["waits"][0].update(tasks=451,waitMs=20)
        after["sql"]["files"][1].update(sizePages=2048,writes=451,bytesWritten=230912)
        after["allocatedBytes"]=500
        phases=[dict(index=i,beginTicks=(i+50)*10,executeTicks=(i+50)*10+1,
                     commitTicks=(i+50)*10+3,endTicks=(i+50)*10+6) for i in range(-50,400)]
        return dict(round=1,schema=21,warmup=50,count=400,complete=True,tickFrequency=1000,
                    sourceSha=SHA,checkoutSha=CHECKOUT,samples=[6.0]*400,phases=phases,
                    observationBefore=before,observationAfter=after)

    def validate(self,d):
        return primary.validate(d,1,21,SHA,CHECKOUT)

    def test_all_phases_and_groups_are_reconciled(self):
        d=self.fixture()
        result=self.validate(d)
        self.assertEqual(result["measuredPhasesMs"]["total"]["mean"],6)
        self.assertEqual(result["measuredPhasesMs"]["execute"]["p95"],2)
        self.assertEqual(len(result["groupsOf100Ms"]),4)
        self.assertEqual(result["warmupAndMeasuredFileDeltas"][1]["sizeAfterPages"],2048)
        self.assertEqual(result["warmupAndMeasuredWaitDeltas"]["WRITELOG"]["tasks"],450)

    def test_missing_duplicate_and_mismatched_timing_fail(self):
        for mutate in (lambda d:d["phases"].pop(),
                       lambda d:d["samples"].pop(),
                       lambda d:d["phases"][51].update(index=0),
                       lambda d:d["phases"][51].update(beginTicks=0),
                       lambda d:d["samples"].__setitem__(2,7),
                       lambda d:d.update(complete=False),
                       lambda d:d.update(sourceSha="c"*40),
                       lambda d:d.update(observationAfter=None)):
            d=self.fixture()
            mutate(d)
            with self.subTest(mutate=mutate), self.assertRaises((ValueError,TypeError)):
                self.validate(d)

    def test_invalid_environment_and_counter_deltas_fail(self):
        for mutate in (lambda d:d["observationAfter"].update(spid=52),
                       lambda d:d["observationAfter"].update(observedTicks=1),
                       lambda d:d["observationAfter"]["sql"].update(delayedDurability="FORCED"),
                       lambda d:d["observationAfter"]["sql"]["files"][1].update(writes=0),
                       lambda d:d["observationAfter"]["sql"]["files"].pop(),
                       lambda d:d["observationAfter"]["sql"]["waits"].clear(),
                       lambda d:d["observationAfter"].update(allocatedBytes=99)):
            d=self.fixture()
            mutate(d)
            with self.subTest(mutate=mutate), self.assertRaises(ValueError):
                self.validate(d)

if __name__ == "__main__":
    unittest.main()
