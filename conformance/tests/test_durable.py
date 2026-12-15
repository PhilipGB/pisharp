import unittest
from _common import run_category


class ConformanceDurable(unittest.TestCase):
    def test_category(self):
        run_category("durable")


if __name__ == "__main__":
    unittest.main()
