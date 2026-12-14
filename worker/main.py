"""Start database access only after the parent opens an authorized session."""
import argparse
import errno
import json
import os
import sqlite3
import sys
import time
import traceback
from pathlib import Path
from uuid import UUID

# -I ignores cwd, user site and PYTHONPATH. Add only the bundled worker directory.
sys.path.insert(0, str(Path(__file__).resolve().parent))
import worker_log
from db_adapter import ACCOUNT, CONVERSATION, SHARDS, TEXT_LIMIT, FixtureStore, IdentityChanged
from audited_wechat_keys import UnsupportedVersionError
from ipc_protocol import receive, send

worker_log.install_hooks()
# The watchdog is NOT armed here: its budget runs per stage of work
# (`phase`) and is suspended while blocked on the host (`waiting`), so an
# idle listening Worker is never dumped. A stage that never returns is a
# deadlock, and the stack is the only way to see it.

# A snapshot copy that keeps changing under the reader is retried for this long
# before the Worker gives up. The copy is a few hundred megabytes at most, so a
# few seconds is enough for WeChat to finish writing. A test shortens the wait
# with WVB_SNAPSHOT_RETRY or WVB_BUSY_RETRY; nothing else reads them.
SNAPSHOT_RETRY_SECONDS = float(os.environ.get("WVB_SNAPSHOT_RETRY", "20"))
SNAPSHOT_RETRY_DELAY = 0.15
# A busy database is retried for this long before the failure is reported.
BUSY_RETRY_SECONDS = float(os.environ.get("WVB_BUSY_RETRY", "20"))

# The adapter's SnapshotBusy, bound as a module global by main() when it is
# lazily imported (the adapter needs the bundled SQLCipher deps, which a
# fixture Worker may not have). `with_snapshot_retry` catches this name, so
# until the binding happens the except clause must still be a real class:
# an unbound name there raises NameError and masks the very failure the
# retry exists for, SnapshotBusy included (2026-12-14 14:35, worker #B3).
class _SnapshotBusyPending(Exception):
    """Stand-in until main() binds the real SnapshotBusy (see above)."""


SnapshotBusy = _SnapshotBusyPending


def with_snapshot_retry(action, what):
    """Run a database action again while the snapshot copy is being rewritten.

    `SnapshotBusy` means the source database changed on every one of three read
    attempts, which happens while WeChat writes heavily (a call, a large sync).
    It is a transient condition, so the start of a session and the preview wait
    for it instead of ending the session. The retry lives here rather than around
    the SQLite connection: a connection that failed to open must not be closed a
    second time by the caller's `closing()`.
    """
    deadline = time.monotonic() + SNAPSHOT_RETRY_SECONDS
    attempt = 0
    while True:
        attempt += 1
        try:
            return action()
        except SnapshotBusy:
            if time.monotonic() >= deadline:
                worker_log.line("snapshot busy %s attempts=%d giving-up" % (what, attempt))
                raise
            if attempt == 1 or attempt % 20 == 0:
                worker_log.line("snapshot busy %s attempts=%d retrying" % (what, attempt))
            time.sleep(SNAPSHOT_RETRY_DELAY)


def with_busy_retry(action, what):
    """Run a database action again while SQLite reports a locked database."""
    deadline = time.monotonic() + BUSY_RETRY_SECONDS
    attempt = 0
    while True:
        attempt += 1
        try:
            return action()
        except sqlite3.OperationalError as error:
            code = getattr(error, "sqlite_errorcode", None)
            if code is not None and code & 255 not in (sqlite3.SQLITE_BUSY, sqlite3.SQLITE_LOCKED):
                raise
            if time.monotonic() >= deadline:
                worker_log.line("database busy %s attempts=%d giving-up" % (what, attempt))
                raise
            if attempt == 1 or attempt % 20 == 0:
                worker_log.line("database busy %s attempts=%d retrying" % (what, attempt))
            time.sleep(SNAPSHOT_RETRY_DELAY)


def main():
    sys.stdout.reconfigure(encoding="utf-8", newline="\n")
    # stderr is the diagnostics file. Left to the console's code page, every
    # Chinese character in a path becomes "?" and the traceback stops naming the
    # file it came from; with the environment unset, the host's setting decides.
    if not os.environ.get("PYTHONIOENCODING"):
        try:
            sys.stderr.reconfigure(encoding="utf-8", errors="backslashreplace")
        except (AttributeError, ValueError):
            pass
    args = argparse.ArgumentParser()
    args.add_argument("--fixture", type=Path, required=True)
    options = args.parse_args()
    store = None
    retryable = (sqlite3.OperationalError,)
    session = ""
    generation = 0
    worker_log.line("worker start pid=%d python=%s tag=%s" % (
        os.getpid(), sys.version.split()[0], worker_log.TAG))
    try:
        worker_log.waiting("start-packet")
        packet = receive()
        if packet is None:
            worker_log.line("stdin closed before start")
            return 0
        session = str(UUID(packet["session"]))
        generation = packet["generation"]
        if packet["type"] != "start" or type(generation) is not int or generation <= 0:
            raise ValueError("invalid startup")
        if sys.version_info[:2] != (3, 12) or sys.maxsize <= 2**32:
            send("error", session, generation, code="runtime")
            return 2
        account, conversation = packet["account"], packet["conversation"]
        directory = options.fixture.resolve(strict=True)
        mode = packet.get("mode", "fixture")
        conversations = packet.get("conversations", [conversation])
        if mode != "browse" and (
                not isinstance(conversations, list) or not 1 <= len(conversations) <= 16
                or any(not isinstance(peer, str) or not peer or len(peer) > 256
                       or peer.endswith("@chatroom") or peer == "filehelper" for peer in conversations)
                or len(set(conversations)) != len(conversations) or conversations[0] != conversation):
            raise IdentityChanged()
        worker_log.line("start mode=%s conversations=%d" % (mode, len(conversations)))
        if mode in ("wechat", "browse"):
            worker_log.phase("import")
            sys.path.insert(0, str(Path(__file__).resolve().parent / "deps"))
            from wechat_adapter import SnapshotBusy, WeChatStore, configure, render_speech, sql
            # `from` binds a local here; with_snapshot_retry reads the module
            # global, so bind the same class there or its except NameErrors.
            globals()["SnapshotBusy"] = SnapshotBusy
            retryable += (SnapshotBusy, sql.OperationalError)
            configure(packet.get("rules"), packet.get("lexicon"))
            worker_log.phase("open-store")
            store = WeChatStore(directory, packet["root"], account, packet["pids"], None,
                                include_speech=packet.get("includeSpeech") is True,
                                version=packet.get("version"))
            if mode == "wechat":
                worker_log.phase("baseline")
                with_snapshot_retry(lambda: store.open_conversations(conversations), "baseline")
            shards = store.shards
        elif mode == "fixture" and account == ACCOUNT:
            worker_log.phase("open-store")
            if conversations == [CONVERSATION]:
                store = FixtureStore(directory)
            else:
                from multi_fixture_adapter import MultiFixtureStore
                store = MultiFixtureStore(directory, conversations)
            shards = SHARDS
        else:
            raise IdentityChanged()
        portraits = []
        if mode == "wechat":
            worker_log.phase("portraits")
            try:
                portraits = with_snapshot_retry(lambda: store.selected_contact_info(conversations), "portraits")
            except retryable as error:
                # Optional display metadata cannot block an otherwise ready message reader.
                worker_log.line("portraits skipped %s" % worker_log.describe(error))
        send("capabilities", session, generation, mode=mode, shards=shards)
        send("ready", session, generation, account=account, conversation=conversation,
             conversations=conversations if mode != "browse" else [], contacts=portraits)
        while True:
            # Blocked on the host: idle between polls, not a missed deadline.
            worker_log.waiting("receive")
            packet = receive()
            if packet is None:
                break
            if packet.get("session") != session or packet.get("generation") != generation:
                continue
            kind = packet.get("type")
            worker_log.phase("command:" + str(kind))
            if kind == "stop":
                worker_log.disarm_watchdog()
                store.close()
                send("stopped", session, generation)
                worker_log.line("stopped after %s" % worker_log.elapsed())
                return 0
            if kind == "demo" and mode == "fixture":
                store.demo()
                send("injected", session, generation)
            elif kind == "query" and mode in ("fixture", "wechat"):
                try:
                    messages, elapsed = store.query()
                except retryable as error:
                    code = getattr(error, "sqlite_errorcode", None)
                    if code is not None and code & 255 not in (sqlite3.SQLITE_BUSY, sqlite3.SQLITE_LOCKED):
                        raise
                    send("warning", session, generation, code="busy")
                    continue
                # The user's own replies need no acknowledgment: each is the newest per chat.
                take_replies = getattr(store, "take_replies", None)
                replies = take_replies() if take_replies else []
                extra = {"replies": replies} if replies else {}
                if messages:
                    send("message", session, generation, messages=messages, queryMs=elapsed, **extra)
                else:
                    send("heartbeat", session, generation, **extra)
            elif kind == "ack":
                store.ack(packet["keys"])
                send("ack", session, generation)
            elif kind == "readings" and mode == "wechat":
                configure(packet["rules"])
                send("readings", session, generation)
            elif kind == "speak" and mode == "wechat":
                parts = packet["parts"]
                if not isinstance(parts, list) or not 1 <= len(parts) <= 2 or not all(
                        isinstance(part, str) for part in parts):
                    raise ValueError("invalid speech parts")
                text = render_speech(parts, packet.get("announcement") is True)
                send("spoken", session, generation, text=text[:TEXT_LIMIT])
            elif kind == "contacts":
                contacts = with_snapshot_retry(
                    lambda: store.search_contacts(packet.get("query", "")), "contacts")
                send("contacts", session, generation, contacts=contacts)
            elif kind == "contactindex" and mode == "browse":
                index = getattr(store, '_contact_index', None)
                offset = packet.get("offset", 0)
                if index is None or type(offset) is not int or offset < 0:
                    raise ValueError("invalid contact index request")
                # Metadata only, scoped to the account already verified by this browse Worker.
                rows = index.entries[offset:offset + 50]
                while len(json.dumps(rows, ensure_ascii=False)) > 200_000 and len(rows) > 1:
                    rows = rows[:len(rows) // 2]
                send("contactindex", session, generation, rows=rows,
                     nextOffset=offset + len(rows), total=len(index.entries))
            elif kind == "lastmessage":
                text = with_snapshot_retry(
                    lambda: store.last_incoming_text(packet["conversation"]), "lastmessage")
                send("lastmessage", session, generation, text=text)
            elif kind == "switch" and mode == "browse":
                with_snapshot_retry(lambda: store.open_conversation(packet["conversation"]), "switch")
                send("switched", session, generation, conversation=packet["conversation"])
            else:
                raise ValueError("invalid command")
        worker_log.line("stdin closed")
        return 0  # The parent pipe closed.
    except IdentityChanged:
        worker_log.disarm_watchdog()
        worker_log.line("identity changed phase=%s" % worker_log.current_phase())
        send("error", session, generation, code="identity")
        return 2
    except ModuleNotFoundError as error:
        worker_log.exception("dependency", error)
        send("error", session, generation, code="dependency")
        return 2
    except OSError as error:
        # The database copies need room on the cache volume.
        if error.errno in (errno.ENOSPC, errno.EDQUOT):
            worker_log.exception("disk", error)
            send("error", session, generation, code="disk")
            return 3
        worker_log.exception("worker", error)
        traceback.print_exc(file=sys.stderr)
        send("error", session, generation, code="worker")
        return 2
    except UnsupportedVersionError as error:
        # Distinguish "outside the supported range / unparsable" from a generic
        # worker failure, and keep the Chinese "不支持此版本" reason on the wire.
        worker_log.exception("unsupported-version", error)
        send("error", session, generation, code="unsupported_version", message=str(error))
        return 2
    except Exception as error:
        # Every failure leaves one structured line and the traceback in worker.log.
        worker_log.exception("worker", error)
        worker_log.line("worker failed phase=%s" % worker_log.current_phase())
        traceback.print_exc(file=sys.stderr)
        send("error", session, generation, code="worker")
        return 2
    finally:
        if store is not None:
            try:
                store.close()
            except Exception as error:
                worker_log.exception("close", error)


if __name__ == "__main__":
    raise SystemExit(main())
