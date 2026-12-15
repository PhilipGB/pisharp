import unittest
from _common import run_category


class ConformanceTools(unittest.TestCase):
    def test_category(self):
        run_category("tools")


if __name__ == "__main__":
    unittest.main()
