"""Adversarial checks of the workload raw receipt validator, no SQL required."""
import copy
import importlib.util
import pathlib
import unittest

spec = importlib.util.spec_from_file_location("workload", pathlib.Path(__file__).resolve().parents[1] / "verify-cache02a3-workload.py")
workload = importlib.util.module_from_spec(spec)
spec.loader.exec_module(workload)


def receipt(rate=1, mode="on"):
    writes, reads, warmed = [], [], set(workload.LIMITS)
    tick = 100
    count = workload.N * rate // 1000
    stride = workload.N // count if count else 0
    for i in range(workload.N):
        limit = workload.LIMITS[i % 4]
        if stride and i % stride == stride // 2:
            writes.append(dict(readIndex=i, began=tick, updateStarted=tick+1, updateEnded=tick+2,
                               lookupEntered=tick+4, commitStarted=tick+5, commitEnded=tick+6, affected=1))
            tick += 3
            warmed.clear()
        hit = mode == "on" and limit in warmed
        reads.append(dict(index=i, limit=limit, started=tick, ended=tick+10, httpMs=5,
                          probes=(1 if hit else 2) if mode == "on" else 0, raw=0 if hit else 1))
        warmed.add(limit)
        tick += 10
    return dict(schema=20, round=1, rate=rate, mode=mode, phase="timing", order=1,
                traceEnabled=False, pooling=True, count=workload.N, expectedCount=workload.N,
                expectedWrites=count, writes=writes, writerSpid=17 if count else 0,
                generationBefore=13, generationAfter=13+count, tickFrequency=1000,
                blockStarted=100, blockEnded=tick, reads=reads,
                probes=sum(r["probes"] for r in reads), raw=sum(r["raw"] for r in reads),
                allocations=12345, heapDelta=-5, gc=[1, 0, 0])


class WorkloadTests(unittest.TestCase):
    def test_matrix(self):
        cases = workload.matrix()
        self.assertEqual(len(cases), 40)
        self.assertEqual(len(set(cases)), 40)
        self.assertEqual(sum(workload.N*c[1]//1000 for c in cases), 2576)

    def test_valid_receipts(self):
        for rate in workload.RATES:
            for mode in ("off", "on"):
                result = workload.validate_block(receipt(rate, mode), (1, rate, mode, "timing"), 1)
                self.assertEqual(result["raw"], workload.N*rate//1000*4 if mode == "on" else workload.N)

    def test_reject_corrupt_receipts(self):
        good = receipt()
        corruptions = [
            lambda r: r["reads"].pop(),
            lambda r: r["reads"][0].update(index=2),
            lambda r: r["reads"][0].update(httpMs=float("nan")),
            lambda r: r["reads"][0].update(probes=0),
            lambda r: r["writes"][0].update(readIndex=1),
            lambda r: r["writes"][0].update(lookupEntered=-1),
            lambda r: r.update(generationAfter=99),
            lambda r: r.update(traceEnabled=True),
            lambda r: r.update(raw=0),
            lambda r: r.update(order=9),
        ]
        for mutate in corruptions:
            r = copy.deepcopy(good)
            mutate(r)
            with self.assertRaises(AssertionError):
                workload.validate_block(r, (1, 1, "on", "timing"), 1)

    def test_latency_pair_excludes_xe(self):
        off = workload.validate_block(receipt(1, "off"), (1, 1, "off", "timing"), 1)
        on = workload.validate_block(receipt(1, "on"), (1, 1, "on", "timing"), 1)
        pair = workload.comparison(off, on)
        self.assertEqual(pair["latencyChangePct"]["p95"], 0)
        self.assertEqual(pair["writerChangePct"]["updateMs"]["mean"], 0)


if __name__ == "__main__":
    unittest.main()
