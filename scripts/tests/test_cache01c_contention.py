"""Controlled inputs for mixed-reader evidence validation."""
import xml.etree.ElementTree as ET
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from cache01c_contention import validate_sample, distribution, reconcile_calls


def row(mode):
    sample = dict(round=0, index=0, cacheEnabled=mode != "off", completed=True,
                  elapsedMs=20., startedUtc="2026-12-02T00:00:00+00:00",
                  endedUtc="2026-12-02T00:00:01+00:00", stages=[], outcomes=[],
                  generations=[], rawSessionIds=[])
    def stage(name, value):
        sample["stages"].append(dict(name=name, ms=value))
    if mode != "off":
        count = 1 if mode == "hit" else 2
        for i in range(count):
            sample["generations"].append(1 + (i if mode == "generation-changed" else 0))
            sample["outcomes"].append("probe")
            for name, value in (("probe", 2.), ("probe_call", 2.), ("probe_open", .8), ("probe_sql", 1.)):
                stage(name, value)
        stage("check", 19.)
        if mode == "hit":
            sample["outcomes"].append("hit")
            return sample
        stage("gate_wait", .1)
        sample["outcomes"].extend(["miss", "generation_changed" if mode == "generation-changed" else "published"])
    for _ in range(2 if mode == "generation-changed" else 1):
        stage("raw_call", 4.)
        stage("raw_open", 1.)
        sample["rawSessionIds"].append(58)
        if mode != "off":
            sample["outcomes"].append("raw_snapshot")
            stage("raw_snapshot", 4.)
    return sample


class ContentionTraceTests(unittest.TestCase):
    def test_paths_and_no_double_counting(self):
        for mode in ("off", "hit", "fill", "generation-changed"):
            with self.subTest(mode=mode):
                actual = validate_sample(row(mode))
                self.assertEqual(mode, actual["path"])
                self.assertAlmostEqual(20., sum(actual[k] for k in ("probeMs", "rawMs", "gateMs", "otherMs")))

    def test_reused_paths_require_one_open(self):
        for mode in ("hit", "fill", "generation-changed"):
            sample = row(mode)
            sample["stages"] = [s for s in sample["stages"] if s["name"] not in ("probe_open", "raw_open")]
            sample["stages"].append(dict(name="probe_open", ms=.8))
            self.assertEqual(1, validate_sample(sample, reuse=True)["connectionOpens"])
            sample["stages"].append(dict(name="probe_open", ms=.8))
            with self.assertRaises(ValueError):
                validate_sample(sample, reuse=True)

    def test_missing_probe_phase_rejected(self):
        sample = row("hit")
        sample["stages"] = [s for s in sample["stages"] if s["name"] != "probe_open"]
        with self.assertRaises(ValueError):
            validate_sample(sample)

    def test_wrong_generation_or_missing_raw_rejected(self):
        sample = row("generation-changed")
        sample["generations"][1] = 1
        with self.assertRaises(ValueError):
            validate_sample(sample)
        sample = row("fill")
        sample["rawSessionIds"] = []
        with self.assertRaises(ValueError):
            validate_sample(sample)

    def test_incomplete_nonfinite_overlap_rejected(self):
        for field, value in (("completed", False), ("elapsedMs", float("nan")), ("elapsedMs", 1.)):
            sample = row("fill")
            sample[field] = value
            with self.assertRaises(ValueError):
                validate_sample(sample)

    def test_call_ledger_uses_exact_sequence_not_rounded_timestamps(self):
        calls = [dict(ordinal=i, kind=kind, round=0, readIndex=0, completed=True,
                      sessionId=58 if kind == "raw" else None,
                      startedUtc=f"2026-12-02T00:00:00.00{i}100+00:00",
                      endedUtc=f"2026-12-02T00:00:00.00{i}900+00:00")
                 for i, kind in enumerate(("probe", "raw", "probe"))]
        def event(i, app, statement, spid):
            e = ET.Element("event", name="sql_statement_completed", timestamp="2026-12-02T00:00:00.000Z")
            for name, value in (("statement", statement), ("duration", "200"), ("cpu_time", "100"), ("logical_reads", "3")):
                ET.SubElement(ET.SubElement(e, "data", name=name), "value").text = value
            for name, value in (("client_app_name", app), ("session_id", str(spid)), ("event_sequence", str(i))):
                ET.SubElement(ET.SubElement(e, "action", name=name), "value").text = value
            return e
        probe = "SELECT Generation FROM dbo.SecurityAuthorizationGeneration WITH (READCOMMITTEDLOCK)"
        events = [event(5, "probe", probe, 59), event(6, "raw", "SELECT * FROM dbo.Users AS u", 58),
                  event(7, "probe", probe, 59)]
        result, _ = reconcile_calls(calls, list(reversed(events)), ("raw", "probe"))
        self.assertEqual([5, 6, 7], [c["statementSequence"] for c in result])
        with self.assertRaises(ValueError):
            reconcile_calls(calls, events[:-1], ("raw", "probe"))
        with self.assertRaises(ValueError):
            reconcile_calls(calls, events + [events[0]], ("raw", "probe"))
        with self.assertRaises(ValueError):
            reconcile_calls(calls, events + [event(8, "probe", "SELECT * FROM dbo.Users AS u", 59)], ("raw", "probe"))
        for call in calls:
            call["application"] = "probe"
            call["sessionId"] = 59
        reused = [event(5, "probe", probe, 59), event(6, "probe", "SELECT * FROM dbo.Users AS u", 59),
                  event(7, "probe", probe, 59)]
        result, _ = reconcile_calls(calls, reused, ("raw", "probe"))
        self.assertEqual([59, 59, 59], [c["statementSessionId"] for c in result])
        calls[1]["sessionId"] = 60
        with self.assertRaises(ValueError):
            reconcile_calls(calls, reused, ("raw", "probe"))

    def test_nearest_rank_is_explicit(self):
        self.assertEqual(19, distribution(list(range(1, 21)))["p95Ms"])


if __name__ == "__main__":
    unittest.main()
