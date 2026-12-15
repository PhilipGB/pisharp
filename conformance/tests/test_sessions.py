import unittest
from _common import run_category


class ConformanceSessions(unittest.TestCase):
    def test_category(self):
        run_category("sessions")


if __name__ == "__main__":
    unittest.main()
