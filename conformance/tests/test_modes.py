import unittest
from _common import run_category


class ConformanceModes(unittest.TestCase):
    def test_category(self):
        run_category("modes")


if __name__ == "__main__":
    unittest.main()
