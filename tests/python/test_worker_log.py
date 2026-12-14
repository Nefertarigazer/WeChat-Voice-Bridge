"""The Worker's diagnostics: one line per stage, and a hint of what the copy saw."""
import sys
import time
import unittest
from pathlib import Path

WORKER = Path(__file__).resolve().parents[2] / "worker"
sys.path.insert(0, str(WORKER))
import worker_log
from worker_log import describe, once


def _adapter_available():
    try:
        import wechat_adapter  # noqa: F401
    except ImportError:
        return False
    return True


class DescribeTests(unittest.TestCase):
    def test_an_os_error_names_its_code(self):
        text = describe(OSError(13, "denied"))
        self.assertIn("PermissionError", text)
        self.assertIn("errno=13", text)
        self.assertIn("denied", text)

    def test_a_windows_error_names_its_winerror(self):
        error = OSError(13, "denied")
        error.winerror = 32
        self.assertIn("winerror=32", describe(error))

    def test_a_long_message_is_cut_and_flattened(self):
        text = describe(ValueError("x" * 400))
        self.assertLess(len(text), 260)
        self.assertNotIn("\n", describe(ValueError("a\nb")))

    def test_once_answers_only_the_first_time(self):
        # A key of this test alone, so a repeated run is not answered "second".
        key = "test-once"
        worker_log._seen.discard(key)
        self.assertTrue(once(key))
        self.assertFalse(once(key))


class SnapshotBusyTests(unittest.TestCase):
    """The busy error is what main.py retries, so its text is checked here; the
    adapter imports SQLCipher, which only the bundled Python has."""

    @unittest.skipIf(not _adapter_available(), "Use the bundled Python and SQLCipher")
    def test_busy_error_carries_the_copy_statistics(self):
        from wechat_adapter import SnapshotBusy
        busy = SnapshotBusy(attempts=3, shards=1, changed=4)
        text = str(busy)
        self.assertIn("attempts=3", text)
        self.assertIn("changed=4", text)
        # It is still the class main.py catches for a transient condition.
        self.assertIsInstance(busy, Exception)


class LineTests(unittest.TestCase):
    def test_phase_and_elapsed_are_tracked(self):
        worker_log.phase("unit-test")
        self.assertEqual("unit-test", worker_log.current_phase())
        self.assertRegex(worker_log.elapsed(), r"^\d+\.\ds$")

    def test_a_line_names_the_tag(self):
        import io
        import os
        buffer = io.StringIO()
        original, original_tag = sys.stderr, worker_log.TAG
        try:
            worker_log.TAG, sys.stderr = "W-test", buffer
            worker_log.line("hello")
            worker_log.exception("probe", ValueError("bad"))
        finally:
            sys.stderr, worker_log.TAG = original, original_tag
        text = buffer.getvalue()
        self.assertIn("[W-test ", text)
        self.assertIn("hello", text)
        self.assertIn("error probe ValueError bad", text)


if __name__ == "__main__":
    unittest.main()
