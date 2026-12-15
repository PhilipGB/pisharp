import unittest
from _common import run_category


class ConformanceEvals(unittest.TestCase):
    def test_category(self):
        run_category("evals")


if __name__ == "__main__":
    unittest.main()
