import unittest
from _common import run_category


class ConformanceKeybindings(unittest.TestCase):
    def test_category(self):
        run_category("keybindings")


if __name__ == "__main__":
    unittest.main()
