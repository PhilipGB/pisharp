import unittest
from _common import run_category


class ConformanceApps(unittest.TestCase):
    def test_category(self):
        run_category("apps")


if __name__ == "__main__":
    unittest.main()
