"""The Worker's diagnostics: one line per stage, and a hint of what the copy saw."""
import os
import subprocess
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


def _run_child(code, env_extra=None, timeout=20):
    """Run a watchdog probe in a child interpreter (never arm it in this process)."""
    env = dict(os.environ)
    env.update(env_extra or {})
    return subprocess.run(
        [sys.executable, "-I", "-B", "-c", code, str(WORKER)],
        capture_output=True, text=True, env=env, timeout=timeout)


class WatchdogTests(unittest.TestCase):
    """The watchdog budget is per stage of work, suspended while idle on the host.

    Regression (2026-12-14 19:26): armed once at import, the one-shot timer
    killed a listening Worker 45 s after startup while it sat in `receive()`
    between polls. `phase` must reset the budget and `waiting` must suspend it.
    """

    def test_phase_rearms_and_waiting_suspends(self):
        code = (
            "import sys, time\n"
            "sys.path.insert(0, sys.argv[1])\n"
            "import worker_log\n"
            "worker_log.phase('stage-a')\n"
            "time.sleep(0.5)\n"
            "worker_log.phase('stage-b')\n"
            "time.sleep(0.5)\n"
            "print('ALIVE-AFTER-REARM', flush=True)\n"
            "worker_log.waiting('receive')\n"
            "time.sleep(1.2)\n"
            "print('ALIVE-AFTER-IDLE', flush=True)\n"
            "worker_log.disarm_watchdog()\n")
        result = _run_child(code, {"WVB_WORKER_WATCHDOG": "0.8"})
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("ALIVE-AFTER-REARM", result.stdout)
        self.assertIn("ALIVE-AFTER-IDLE", result.stdout)
        self.assertNotIn("Timeout", result.stderr)

    def test_a_stuck_stage_is_still_dumped_and_ended(self):
        code = (
            "import sys, time\n"
            "sys.path.insert(0, sys.argv[1])\n"
            "import worker_log\n"
            "worker_log.phase('command:query')\n"
            "print('STUCK-START', flush=True)\n"
            "time.sleep(30)\n")
        result = _run_child(code, {"WVB_WORKER_WATCHDOG": "0.8"})
        self.assertNotEqual(0, result.returncode)
        self.assertIn("STUCK-START", result.stdout)
        self.assertIn("Timeout", result.stderr)


class SnapshotRetryTests(unittest.TestCase):
    """with_snapshot_retry must retry SnapshotBusy and never mask other errors.

    Regression (2026-12-14 14:35, worker #B3): the adapter's SnapshotBusy was
    imported as a local inside main(), so the helper's `except SnapshotBusy`
    raised NameError for every failure, hiding the original error.
    """

    def test_unrelated_errors_propagate_and_busy_retries(self):
        code = (
            "import sys\n"
            "sys.path.insert(0, sys.argv[1])\n"
            "import main\n"
            "main.worker_log.suspend_watchdog()\n"
            "main.SNAPSHOT_RETRY_SECONDS = 5\n"
            "print('BOUND=%s' % (getattr(main, 'SnapshotBusy', '<missing>') is not None), flush=True)\n"
            "try:\n"
            "    main.with_snapshot_retry(lambda: (_ for _ in ()).throw(ValueError('boom')), 'probe')\n"
            "except ValueError:\n"
            "    print('A-OK', flush=True)\n"
            "class StubBusy(Exception): pass\n"
            "main.SnapshotBusy = StubBusy\n"
            "calls = {'n': 0}\n"
            "def flaky():\n"
            "    calls['n'] += 1\n"
            "    if calls['n'] < 3:\n"
            "        raise StubBusy('busy')\n"
            "    return 'recovered'\n"
            "print('B=%s attempts=%d' % (main.with_snapshot_retry(flaky, 'probe'), calls['n']), flush=True)\n")
        result = _run_child(code, {"WVB_WORKER_WATCHDOG": "600"})
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("BOUND=True", result.stdout)
        self.assertIn("A-OK", result.stdout)
        self.assertIn("B=recovered attempts=3", result.stdout)
        self.assertNotIn("NameError", result.stderr + result.stdout)


if __name__ == "__main__":
    unittest.main()
