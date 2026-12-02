"""Controlled raw inputs for the read-dominant workload gate."""
import copy
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from cache01c_workload import CHECKS, KEY_COUNT, ACTORS, WARMUP, classify, expected_cases, validate_case


def trace(outcomes, generations, raw):
    return dict(outcomes=outcomes.split(), generations=generations, rawCalls=raw)


def synthetic(rate=0, diagnostic=False):
    spec = next(s for s in expected_cases() if s["readers"] == 1 and s["writePermille"] == rate and
                s["repetition"] == (3 if diagnostic else 1) and s["cacheEnabled"] is diagnostic)
    count = CHECKS * rate // 1000
    windows = max(count, 1)
    size = CHECKS // windows
    meta = {"sourceSha": "a" * 40, "tickFrequency": 1000}
    start_gen = 42
    rows, writes = [], []
    for w in range(windows):
        before = count == 0 or w % 2 == 0
        after = count == 0 or not before
        start = w * size
        end = start + size
        if count:
            writes.append(dict(window=w, before=before, after=after, startTick=start * 10 + 1,
                               endTick=start * 10 + 3, affectedRows=1))
        for i in range(start, end):
            sentinel = i == end - 1
            key = (w % ACTORS) * 2 if sentinel else i % KEY_COUNT
            row = dict(index=i, window=w, reader=-1 if sentinel else 0, keyIndex=key,
                       startTick=i * 10, endTick=i * 10 + 5, hasRoleGrant=key % 2 == 0 and after,
                       isAccountActive=True, directDecision=None, actorMatches=True, trace=None)
            if diagnostic:
                row["trace"] = trace("probe hit", [start_gen + (w + 1 if count else 0)], 0)
            rows.append(row)
    case = dict(spec, sourceSha=meta["sourceSha"], completed=True, pooling=True, retries=0,
                checksRequested=CHECKS, warmupCompleted=WARMUP, startGeneration=start_gen,
                endGeneration=start_gen + count, wallTicks=CHECKS * 10, samples=rows, writes=writes)
    return case, spec, meta


class WorkloadEvidenceTests(unittest.TestCase):
    def test_exact_counterbalanced_matrix(self):
        specs = expected_cases()
        self.assertEqual(40, len(specs))
        self.assertEqual(40, len({s["caseId"] for s in specs}))
        self.assertEqual(32, sum(not s["instrumented"] for s in specs))
        first, second = specs[:16], specs[16:32]
        self.assertEqual([(s["readers"], s["writePermille"], s["cacheEnabled"]) for s in first],
                         [(s["readers"], s["writePermille"], s["cacheEnabled"]) for s in reversed(second)])
        self.assertEqual(1220, sum(CHECKS * s["writePermille"] // 1000 for s in specs))

    def test_outcome_paths_and_waiter_mismatches(self):
        examples = [
            ("warm-hit", trace("probe hit", [1], 0)),
            ("cold-refill", trace("probe miss raw_snapshot probe published", [1, 1], 1)),
            ("coalesced-hit", trace("probe miss gate_waited probe hit_after_miss", [1, 1], 0)),
            ("generation-mismatch", trace("probe miss raw_snapshot probe generation_changed raw_snapshot", [1, 2], 2)),
            ("generation-mismatch", trace("probe miss gate_waited probe generation_changed raw_snapshot", [1, 2], 1)),
            ("generation-mismatch", trace("probe miss gate_waited probe raw_snapshot probe generation_changed raw_snapshot", [1, 1, 2], 2)),
        ]
        for expected, value in examples:
            with self.subTest(expected=expected):
                self.assertEqual(expected, classify(value))

    def test_missing_freshness_or_raw_call_rejected(self):
        bad = [
            trace("hit", [], 0),
            trace("probe miss raw_snapshot published", [1], 1),
            trace("probe miss raw_snapshot probe generation_changed", [1, 2], 1),
            trace("probe miss raw_snapshot probe generation_changed raw_snapshot", [1, 1], 2),
            trace("probe miss raw_snapshot probe published", [1, 2], 1),
            trace("probe hit error", [1], 0),
        ]
        for value in bad:
            with self.subTest(value=value), self.assertRaises(ValueError):
                classify(value)

    def test_zero_write_warm_case(self):
        case, spec, meta = synthetic(diagnostic=True)
        actual = validate_case(case, spec, meta)
        self.assertEqual(CHECKS, actual["paths"]["warm-hit"]["count"])
        self.assertEqual(0, actual["paths"]["generation-mismatch"]["count"])
        self.assertIsNone(actual["paths"]["generation-mismatch"]["latency"])
        self.assertEqual(5., actual["reader"]["p95Ms"])
        self.assertEqual(100., actual["readsPerSecond"])

    def test_mixed_case_exact_writer_and_postcommit_oracle(self):
        case, spec, meta = synthetic(rate=1)
        actual = validate_case(case, spec, meta)
        self.assertEqual(2, actual["committedWrites"])
        self.assertEqual(2, actual["overlappingReads"])
        self.assertEqual(2, actual["writesWithObservedOverlap"])
        self.assertGreaterEqual(actual["affectedPostcommitReads"], 2)
        for mutate in (
            lambda c: c["samples"][2].update(hasRoleGrant=True),
            lambda c: c["samples"][999].update(startTick=0),
            lambda c: c["writes"][0].update(affectedRows=0),
            lambda c: c.update(endGeneration=45),
            lambda c: c["samples"].pop(),
            lambda c: c["samples"][2].update(trace=trace("probe hit", [43], 0)),
            lambda c: c.update(sourceSha="b" * 40),
        ):
            bad = copy.deepcopy(case)
            mutate(bad)
            with self.assertRaises(ValueError):
                validate_case(bad, spec, meta)

    def test_diagnostic_trace_cannot_hide_stale_overlap(self):
        case, spec, meta = synthetic(rate=1, diagnostic=True)
        validate_case(case, spec, meta)
        case["samples"][0]["hasRoleGrant"] = True  # after-generation hit claims old allow
        with self.assertRaises(ValueError):
            validate_case(case, spec, meta)


if __name__ == "__main__":
    unittest.main()
