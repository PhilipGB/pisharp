import unittest
from _common import run_category


class ConformanceRpc(unittest.TestCase):
    def test_category(self):
        run_category("rpc")


if __name__ == "__main__":
    unittest.main()
