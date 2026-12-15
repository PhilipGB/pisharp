import unittest
from _common import run_category


class ConformanceTui(unittest.TestCase):
    def test_category(self):
        run_category("tui")


if __name__ == "__main__":
    unittest.main()
