import unittest
from _common import run_category


class ConformanceProviders(unittest.TestCase):
    def test_category(self):
        run_category("providers")


if __name__ == "__main__":
    unittest.main()
