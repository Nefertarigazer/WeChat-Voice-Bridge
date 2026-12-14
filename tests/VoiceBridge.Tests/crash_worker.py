"""Dies the way a Worker must never die silently, so the host can be checked.

usage: crash_worker.py <fixture> [mode]

The mode comes from the argument or from WVB_CRASH_MODE (segv by default). The
probe reads one request and dies while it is "thinking", before it answers:
  segv        a native access violation, what SQLCipher, zstandard or an audio
              driver produce;
  abort       SIGABRT through faulthandler;
  overflow    an endless recursion;
  thread-exception  a Python exception on a helper thread. The process stays
              alive and the main thread waits for the helper: that is how a
              stuck Worker looks, and the host has to name it as a hang;
  crash       a native fault with no Python exception around it: faulthandler
              writes the stack and the process ends with the fault code;
  thread      the same fault out of the main thread: no stack, no line;
  http        an exception the hook does not special-case;
  exit        a deliberate exit code.
Each mode first writes the phase it is in, and faulthandler writes the stack of
the faulted thread, so a crash in the field can be told apart from a hang and
from a clean exit. segv raises the OSError a native fault becomes when Python can
catch it, and ends with code 1; crash faults below Python, the way a broken
native module does, and leaves the fault code for the host to report.
"""
import ctypes
import http.client
import os
import sys
import threading

# Python is started with -I (the host's flags), which ignores PYTHONPATH, and
# as a script it ignores the working folder too: the Worker folder that this
# probe imports from is named by the probe or comes from the environment.
_here = os.path.dirname(os.path.abspath(__file__))
for _candidate in (os.environ.get("PYTHONPATH"), os.path.join(_here, "worker"), _here):
    if _candidate and _candidate not in sys.path:
        sys.path.append(_candidate)
import worker_log

worker_log.install_hooks()


def segv():
    # A native fault that Python itself raises, so the hook can name it: the way
    # Excel will explain a broken date - through an OSError, not by raising.
    raise OSError("exception: access violation reading 0x0000000000000000 (crash probe)")


def abort():
    import faulthandler

    faulthandler._sigabrt()


def overflow():
    def recurse(depth):
        return recurse(depth + 1) + len([0] * 8)

    recurse(0)


def faulthandler_segv():
    """A fault in native code, with no Python exception around it.

    On the main thread faulthandler writes the stack of every thread and ends
    the process with the fault code, which is what a crash in SQLCipher or
    zstandard looks like. Out of the main thread faulthandler cannot run, so
    the process ends with the code and nothing else: that is the silent death
    the host has to catch on its own.
    """
    import faulthandler

    faulthandler._sigsegv()


def thread():
    threading.Thread(target=faulthandler_segv).start()
    # Stuck for good: only the watchdog can end this, as with a deadlocked Worker.
    threading.Event().wait()


def thread_exception():
    def fail():
        raise ZeroDivisionError("crash probe")

    threading.Thread(target=fail, name="crash-helper").start()
    # The helper died and the main thread waits for it: the Worker is stuck, and
    # only the watchdog ends it.
    threading.Event().wait()


def http_error():
    # An exception the hook does not special-case and that is not an OSError:
    # it has to reach the host as its type, not as "uncaught ... exception".
    raise http.client.HTTPException("crash probe")


MODES = {"segv": segv, "abort": abort, "overflow": overflow, "thread": thread,
         "thread-exception": thread_exception, "http": http_error,
         "crash": faulthandler_segv, "exit": lambda: sys.exit(7)}

if __name__ == "__main__":
    # The shipped watchdog (45 s) is armed by the first phase below.
    arguments = [item for item in sys.argv[1:] if not item.startswith("-")]
    mode = arguments[1] if len(arguments) > 1 else os.environ.get("WVB_CRASH_MODE", "segv")
    worker_log.phase("start")
    worker_log.line("phase=start mode=%s" % mode)
    line = sys.stdin.readline()
    # Whatever the host asks, the probe dies while it is "thinking".
    worker_log.phase("query")
    worker_log.line("phase=query mode=%s request=%d" % (mode, len(line)))
    MODES[mode]()
    worker_log.line("phase=end")
