import unittest
from _common import run_category


class ConformanceErrors(unittest.TestCase):
    def test_category(self):
        run_category("errors")


if __name__ == "__main__":
    unittest.main()
