import unittest
from _common import run_category


class ConformanceTerminal(unittest.TestCase):
    def test_category(self):
        run_category("terminal")


if __name__ == "__main__":
    unittest.main()
