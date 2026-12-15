import unittest
from _common import run_category


class ConformancePlatform(unittest.TestCase):
    def test_category(self):
        run_category("platform")


if __name__ == "__main__":
    unittest.main()
