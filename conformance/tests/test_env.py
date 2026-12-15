import unittest
from _common import run_category


class ConformanceEnv(unittest.TestCase):
    def test_category(self):
        run_category("env")


if __name__ == "__main__":
    unittest.main()
