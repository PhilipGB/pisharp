import unittest
from _common import run_category


class ConformanceKeybindings(unittest.TestCase):
    def test_keybindings_fixtures(self):
        # Keybinding behavior is exercised by the startup migration fixture category 'sessions'.
        run_category("sessions")


if __name__ == "__main__":
    unittest.main()
