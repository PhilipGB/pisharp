import unittest
from _common import run_category


class ConformanceExtensions(unittest.TestCase):
    def test_category(self):
        run_category("extensions")


if __name__ == "__main__":
    unittest.main()
