import unittest
from _common import run_category


class ConformanceCodemode(unittest.TestCase):
    def test_category(self):
        run_category("codemode")


if __name__ == "__main__":
    unittest.main()
