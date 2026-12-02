import importlib.util
import unittest
from pathlib import Path

spec = importlib.util.spec_from_file_location("writer", Path(__file__).resolve().parents[1] / "evaluate-cache02a1-writer-attribution.py")
w = importlib.util.module_from_spec(spec)
spec.loader.exec_module(w)


class WriterAttributionTests(unittest.TestCase):
    def rpc(self, name, seq, sid=7, duration=100):
        return {"name":name,"seq":seq,"sid":sid,"durationUs":duration,"cpuUs":10,"reads":2}

    def test_correlate_and_signed_residual(self):
        rows = [self.rpc("sp_reset_connection",1),self.rpc("sp_executesql",2),self.rpc("sp_executesql",3)]
        result = w.correlate("createRollback",[.2],rows)[0]
        self.assertAlmostEqual(result["rpcMs"],.3)
        self.assertAlmostEqual(result["residualMs"],-.1)
        self.assertEqual(result["reads"],6)

    def test_wrong_rpc_count_or_boundary_rejected(self):
        rows = [self.rpc("sp_executesql",1),self.rpc("sp_reset_connection",2)]
        with self.assertRaises(ValueError):
            w.correlate("setActiveRollback",[1],rows)
        with self.assertRaises(ValueError):
            w.correlate("createRollback",[1],rows)
        with self.assertRaises(ValueError):
            w.correlate("setActiveRollback",[1],[self.rpc("sp_reset_connection",1),self.rpc("sp_executesql",2,sid=8)])

    def test_trigger_count_and_recompile(self):
        a = dict(planHandle="0x01",cached_time="a",object_id=1,planXml="<ShowPlanXML/>",
                 execution_count=10,total_worker_time=100,total_elapsed_time=120,total_logical_reads=20,total_logical_writes=10)
        b = dict(a,execution_count=12,total_worker_time=140,total_elapsed_time=180,total_logical_reads=24,total_logical_writes=12)
        self.assertEqual(w.trigger_delta([a],[b],20,2)["perExecution"]["total_worker_time"],20)
        with self.assertRaises(ValueError):
            w.trigger_delta([a],[dict(b,cached_time="b")],20,2)
        with self.assertRaises(ValueError):
            w.trigger_delta([a],[b],20,3)
        self.assertIsNone(w.trigger_delta([],[],19,2))

    def test_log_counter_reset_rejected(self):
        with self.assertRaises(ValueError):
            w.deltas([{"file_id":2,"num_of_writes":5}],[{"file_id":2,"num_of_writes":4}],"file_id",("num_of_writes",))


if __name__ == "__main__":
    unittest.main()
