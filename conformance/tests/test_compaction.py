import unittest
from _common import run_category


class ConformanceCompaction(unittest.TestCase):
    def test_category(self):
        run_category("compaction")


if __name__ == "__main__":
    unittest.main()
