import unittest
from _common import run_category


class ConformanceChord(unittest.TestCase):
    def test_category(self):
        run_category("chord")


if __name__ == "__main__":
    unittest.main()
