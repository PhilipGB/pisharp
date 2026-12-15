import unittest
from _common import run_category


class ConformanceTelemetry(unittest.TestCase):
    def test_category(self):
        run_category("telemetry")


if __name__ == "__main__":
    unittest.main()
