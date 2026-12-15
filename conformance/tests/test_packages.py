import unittest
from _common import run_category


class ConformancePackages(unittest.TestCase):
    def test_category(self):
        run_category("packages")


if __name__ == "__main__":
    unittest.main()
