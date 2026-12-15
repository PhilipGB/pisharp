import unittest
from _common import run_category


class ConformanceCli_config(unittest.TestCase):
    def test_category(self):
        run_category("cli_config")


if __name__ == "__main__":
    unittest.main()
