"""Diagnostics for the Worker: every line goes to stderr, which the host keeps in worker.log.

The host starts the Worker with a tag in WVB_WORKER_TAG (W1, W2… for a listening
Worker, B1, B2… for a browsing one), so its own lines and ours can be joined.

Nothing here may carry a key, a message body, a contact id or a file path: only
counts, sizes, error types, errno values and the stage that failed. Stdout is
reserved for the protocol, so this module never prints there.

A crash that kills the interpreter before Python can report it (a segfault in a
native module, a stack overflow, a deadlock) is covered by faulthandler, which
writes the Python stack of every thread straight to the same stderr.
"""
import os
import sys
import threading
import time

TAG = os.environ.get("WVB_WORKER_TAG", "-")
STARTED = time.monotonic()
_lock = threading.Lock()
_phase = "start"
_seen = set()
# Set once the host has acknowledged the end of the session. A fault after that
# is the host closing the pipe, not a crash worth a whole stack dump.
_ending = False

# Python started with -I (which the host does) ignores PYTHONPATH; as a script,
# it also ignores the working folder. The Worker's own folder therefore names
# itself in the command line, and the probes point PYTHONPATH here:
#     python -I -B -u worker/main.py
try:
    _folder = os.path.dirname(os.path.abspath(__file__))
    if _folder not in sys.path:
        sys.path.insert(0, _folder)
    if len(sys.argv) > 1 and os.path.isdir(sys.argv[1]) and sys.argv[1] not in sys.path:
        sys.path.append(sys.argv[1])
except Exception:
    pass
# A deadlock cannot answer the host's heartbeat; this is when the stack is written.
# The watchdog budget runs from the last `phase` call (entering a stage of
# work), never from import: `dump_traceback_later` is a one-shot timer, so
# arming it once at startup killed every session 45 s after import, including
# a listening Worker sitting idle in `receive()` between host polls (the
# 2026-12-14 19:26 crash). Blocking on the host is not a deadlock, so the
# timer is suspended there (`waiting`) and re-armed by the next `phase`.
WATCHDOG_SECONDS = float(os.environ.get("WVB_WORKER_WATCHDOG", "45"))
_armed = False


def phase(value):
    """Name the stage the Worker is in, so a traceback says what it was doing.

    Entering a stage of work (re)arms the watchdog: the stage has this long
    to return before every thread's stack is written and the process ends.
    """
    global _phase
    _phase = value
    ensure_watchdog()


def waiting(value):
    """Name the stage where the Worker blocks on the host, watchdog suspended.

    A listening Worker spends its life here between polls; that idle wait
    must never be mistaken for a stage that never returns.
    """
    global _phase
    _phase = value
    suspend_watchdog()


def ensure_watchdog(seconds=None):
    """(Re)arm the deadlock watchdog, resetting the budget from now."""
    watchdog(seconds)


def current_phase():
    return _phase


def elapsed():
    return "%.1fs" % (time.monotonic() - STARTED)


def line(text):
    """Write one diagnostic line. A broken stderr must never stop the Worker."""
    try:
        sys.stderr.write("[%s %s] %s\n" % (TAG, elapsed(), text))
        sys.stderr.flush()
    except Exception:
        pass


def describe(error, limit=160):
    """Type, errno and a short message. The message of our own errors is fixed text."""
    parts = [type(error).__name__]
    errno_value = getattr(error, "errno", None)
    if errno_value is not None:
        parts.append("errno=%s" % errno_value)
    winerror = getattr(error, "winerror", None)
    if winerror is not None:
        parts.append("winerror=%s" % winerror)
    code = getattr(error, "sqlite_errorcode", None)
    if code is not None:
        parts.append("sqlite=%s" % code)
    message = str(error)
    if message:
        parts.append(message[:limit].replace("\n", " "))
    return " ".join(parts)


def install_hooks():
    """Keep a traceback in worker.log when a thread dies or the interpreter faults.

    The host reads stderr into worker.log, so printing there reaches the file
    even when nobody is looking at a console. Neither hook may raise: a broken
    hook turns one traceback into two.
    """
    import faulthandler
    import traceback

    def uncaught(kind, error, tb):
        try:
            # The fault this hook was made for (an OSError raised by a ctypes
            # call) is named as one; everything else keeps its own line.
            if isinstance(error, OSError):
                what = "uncaught %s %s at %s" % (kind, describe(error), _where(tb))
            else:
                what = "unhandled %s %s at %s" % (kind, describe(error), _where(tb))
            line(what)
            traceback.print_exception(type(error) if error is not None else None, error, tb,
                                      file=sys.stderr)
        except Exception:
            pass

    # sys.excepthook receives (type, value, traceback); threading.excepthook
    # receives one object carrying the same three.
    sys.excepthook = lambda kind, error, tb: uncaught("main-thread", error, tb)
    threading.excepthook = lambda args: uncaught("thread", args.exc_value, args.exc_traceback)
    try:
        # A fault in native code (SQLCipher, zstandard) or a stack overflow still
        # leaves the Python stack of every thread, and the host keeps it.
        faulthandler.enable(file=sys.stderr, all_threads=True)
    except Exception:
        pass


def watchdog(seconds=None):
    """Write every thread's stack if the current stage stops answering.

    The host waits three seconds for a query and then stops the session, so a
    deadlock used to end with no traceback at all. faulthandler's timer runs on
    its own thread and dumps to stderr even while the interpreter is stuck, then
    ends the process so the host sees an exit code instead of a silent hang.
    A re-arm replaces the pending timer only after an explicit cancel:
    `dump_traceback_later` on its own does not reset a timer already running.
    An import that ends before the first phase never arms the timer at all,
    so it is not turned into a fake crash.
    """
    global _armed
    import faulthandler
    try:
        faulthandler.cancel_dump_traceback_later()
        faulthandler.dump_traceback_later(seconds or WATCHDOG_SECONDS, exit=True, file=sys.stderr)
    except Exception:
        return
    with _lock:
        _armed = True


def suspend_watchdog():
    """Cancel the pending dump without ending the session (idle on the host)."""
    global _armed
    import faulthandler
    try:
        faulthandler.cancel_dump_traceback_later()
    except Exception:
        pass
    with _lock:
        _armed = False


def disarm_watchdog():
    """The host is closing the session: a slow exit is not a deadlock."""
    global _ending
    _ending = True
    suspend_watchdog()


def _where(tb):
    where = ""
    frame = tb
    while frame is not None:
        code = frame.tb_frame.f_code
        where = "%s:%s %s" % (os.path.basename(code.co_filename), frame.tb_lineno, code.co_name)
        frame = frame.tb_next
    return where or "?"


def exception(what, error):
    """Describe an exception with the frame that raised it, without its traceback."""
    try:
        text = "error %s %s at %s" % (what, describe(error), _where(error.__traceback__))
    except Exception:
        text = "error %s %s" % (what, type(error).__name__)
    try:
        if error.__cause__ is not None:
            text += " caused-by=%s" % type(error.__cause__).__name__
    except Exception:
        pass
    line(text)


def once(what):
    """True the first time a given key is seen, so a repeated warning is not repeated."""
    with _lock:
        if what in _seen:
            return False
        _seen.add(what)
        return True


def type_name(value):
    """The type of a value, never its content."""
    return "<%s>" % type(value).__name__
