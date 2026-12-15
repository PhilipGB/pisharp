import unittest
from _common import run_category


class ConformanceMcp(unittest.TestCase):
    def test_category(self):
        run_category("mcp")


if __name__ == "__main__":
    unittest.main()
