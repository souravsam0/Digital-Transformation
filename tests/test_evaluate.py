import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / "src"))

from evaluate import POLICIES, run


class PolicyTests(unittest.TestCase):
    def test_paired_shift_and_recovery(self):
        for policy, expected_delay, expected_scrap in zip(POLICIES, (150, 85), (5, 0)):
            with self.subTest(policy=policy):
                result, trace = run(42, 0.2, 30, policy, record=True)
                self.assertEqual(result["delay_s"], expected_delay)
                self.assertEqual(result["scrap"], expected_scrap)
                self.assertEqual(result["filled"] + result["downtime_min"] * 12, 5760)
                index, = [i for i, row in enumerate(trace) if row[2]]
                self.assertEqual(trace[index + 1][0] - trace[index][0], 125)
                _, healthy = run(42, 0, 30, policy, record=True)
                self.assertEqual(healthy[:1440], trace[:1440])
                self.assertEqual(healthy[-1], trace[-1])

    def test_healthy_controls(self):
        for policy in POLICIES:
            result, _ = run(42, 0, 30, policy)
            self.assertEqual(result["acceptable"], 5760)
            self.assertEqual(result["false_pauses"], 0)
            self.assertIsNone(result["delay_s"])
