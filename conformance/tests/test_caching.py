import unittest
from _common import run_category


class ConformanceCaching(unittest.TestCase):
    def test_category(self):
        run_category("caching")


if __name__ == "__main__":
    unittest.main()
