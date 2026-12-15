import unittest
from _common import run_category


class ConformanceAuth(unittest.TestCase):
    def test_category(self):
        run_category("auth")


if __name__ == "__main__":
    unittest.main()
