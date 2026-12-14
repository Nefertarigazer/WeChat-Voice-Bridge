import json
import os
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from uuid import uuid4

WORKER = Path(__file__).resolve().parents[2] / "worker"
sys.path.insert(0, str(WORKER))
from db_adapter import ACCOUNT, CONVERSATION, SHARDS, FixtureStore, IdentityChanged


class StoreTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.store = FixtureStore(Path(self.temp.name))
        self.addCleanup(self.store.close)

    def test_baseline_and_readonly_query_handles(self):
        self.assertEqual([], self.store.query()[0])
        reader = self.store.readers[SHARDS[0]]
        with self.assertRaises(sqlite3.OperationalError):
            reader.execute("DELETE FROM message")

    def test_shard_and_sequence_collision_with_ack(self):
        self.store.append(SHARDS[0], 10, "哈哈哈")
        self.store.append(SHARDS[1], 10, "哈哈哈")
        first, _ = self.store.query()
        keys = [row["key"] for row in first]
        self.assertEqual(["哈哈哈", "哈哈哈"], [row["text"] for row in first])
        self.assertEqual(["message_0.sqlite:2", "message_1.sqlite:2"], keys)
        with self.assertRaises(ValueError):
            self.store.ack(keys[:1])
        with self.assertRaises(ValueError):
            self.store.query()
        self.store.ack(keys)
        self.store.append(SHARDS[0], 10, "同序号后来提交")
        self.assertEqual(["同序号后来提交"], [row["text"] for row in self.store.query()[0]])

    def test_uncommitted_wal_writes_are_invisible_then_recovered(self):
        writer = self.store.writers[SHARDS[0]]
        writer.execute("INSERT INTO message(conversation,direction,kind,sort_seq,body) VALUES(?,?,?,?,?)",
                       (CONVERSATION, "incoming", "text", 1, "未提交"))
        self.assertEqual([], self.store.query()[0])
        writer.commit()
        self.assertEqual(["未提交"], [row["text"] for row in self.store.query()[0]])

    def test_filtering_at_database_boundary(self):
        self.store.append(SHARDS[0], 1, "other", conversation="demo-other")
        self.store.append(SHARDS[0], 2, "self", direction="outgoing")
        self.store.append(SHARDS[0], 3, "system", direction="system")
        self.store.append(SHARDS[0], 4, "image", kind="image")
        self.store.append(SHARDS[0], 5, "voice", kind="voice")
        self.store.append(SHARDS[1], 6, "唯一入站")
        self.assertEqual(["唯一入站"], [row["text"] for row in self.store.query()[0]])

    def test_pages_do_not_skip_shards(self):
        for i in range(80):
            self.store.append(SHARDS[0 if i < 70 else 1], i, str(i))
        actual = []
        while (rows := self.store.query()[0]):
            actual.extend(row["sequence"] for row in rows)
            self.store.ack([row["key"] for row in rows])
        self.assertEqual(list(range(80)), actual)

    def test_database_query_error_is_not_an_empty_batch(self):
        writer = self.store.writers[SHARDS[0]]
        writer.execute("DROP TABLE message")
        writer.commit()
        with self.assertRaises(sqlite3.OperationalError):
            self.store.query()

    def test_binding_change_fails_closed(self):
        writer = self.store.writers[SHARDS[0]]
        writer.execute("UPDATE binding SET conversation = 'unknown'")
        writer.commit()
        with self.assertRaises(IdentityChanged):
            self.store.query()


class ProtocolTests(unittest.TestCase):
    def test_no_access_before_start_and_eof_stops(self):
        with tempfile.TemporaryDirectory() as path:
            with self.spawn(path) as process:
                output, error = process.communicate(timeout=5)
                self.assertEqual(0, process.returncode)
                self.assertEqual(b"", output)
                self.assertEqual(0, error.count(b"Traceback"))
                # The Worker says what it was doing, under the host's tag.
                self.assertIn(b"[- ", error)
                self.assertIn(b"worker start", error)
                self.assertIn(b"stdin closed before start", error)
                self.assertEqual([], os.listdir(path))

    def test_protocol_is_scoped_and_stop_is_acknowledged(self):
        with tempfile.TemporaryDirectory() as path:
            session = str(uuid4())
            packets = [
                dict(type="start", session=session, generation=4, account=ACCOUNT, conversation=CONVERSATION),
                dict(type="demo", session=str(uuid4()), generation=4),
                dict(type="query", session=session, generation=4),
                dict(type="stop", session=session, generation=4),
            ]
            with self.spawn(path, tag="W9") as process:
                data = b"".join(json.dumps(packet).encode() + b"\n" for packet in packets)
                output, error = process.communicate(data, timeout=5)
                self.assertEqual(0, process.returncode)
                frames = [json.loads(line) for line in output.splitlines()]
                self.assertEqual(["capabilities", "ready", "heartbeat", "stopped"], [frame["type"] for frame in frames])
                self.assertTrue(all(frame["session"] == session for frame in frames))
                # stdout carries the protocol only; the tag joins stderr to this process.
                self.assertNotIn(b"W9", output)
                self.assertIn(b"[W9 ", error)
                self.assertIn(b"stopped after", error)

    def test_an_unknown_command_leaves_one_structured_line(self):
        with tempfile.TemporaryDirectory() as path:
            session = str(uuid4())
            packets = [
                dict(type="start", session=session, generation=1, account=ACCOUNT, conversation=CONVERSATION),
                # A command this mode does not know: reported as the generic Worker failure.
                dict(type="vanish", session=session, generation=1),
            ]
            with self.spawn(path, tag="W8") as process:
                data = b"".join(json.dumps(packet).encode() + b"\n" for packet in packets)
                output, error = process.communicate(data, timeout=5)
                frames = [json.loads(line) for line in output.splitlines()]
                self.assertEqual(2, process.returncode, (frames, error.decode('utf-8', 'replace')))
                self.assertEqual("error", frames[-1]["type"])
                self.assertEqual("worker", frames[-1]["code"])
                # Type, the raising frame, the phase and the frame itself, without chat text.
                self.assertIn(b"error worker ValueError invalid command", error)
                self.assertIn(b"at main.py:", error)
                self.assertIn(b"phase=command:vanish", error)
                self.assertIn(b"Traceback (most recent call last)", error)
                self.assertEqual(1, error.count(b"error worker "))
                self.assertEqual(2, process.returncode)

    def test_missing_dependency_names_itself(self):
        with tempfile.TemporaryDirectory() as path:
            # A reachable, but not a readable, interpreter: the Worker reports which
            # import failed instead of exiting without a line.
            with tempfile.TemporaryDirectory() as root:
                Path(root, "account", "db_storage", "message").mkdir(parents=True)
                Path(root, "account", "db_storage", "contact").mkdir(parents=True)
                Path(root, "account", "db_storage", "contact", "contact.db").write_bytes(b"")
                session = str(uuid4())
                packet = dict(type="start", session=session, generation=1, account="account",
                              conversation=CONVERSATION, mode="wechat", root=root, pids=[0], version="4.2.1.53")
                with self.spawn(path, tag="W7") as process:
                    output, error = process.communicate(json.dumps(packet).encode() + b"\n", timeout=30)
                    frames = [json.loads(line) for line in output.splitlines()]
                    self.assertEqual("error", frames[-1]["type"])
                    # Named module, the frame that imported it, no chat data.
                    self.assertIn(b"error dependency ModuleNotFoundError", error)
                    self.assertIn(b"at wechat_adapter.py:17", error)
                    self.assertEqual(2, process.returncode)

    @staticmethod
    def spawn(path, tag=None, script="main.py"):
        environment = dict(os.environ)
        if tag:
            environment["WVB_WORKER_TAG"] = tag
        if script == "main.py":
            target = WORKER / script
        else:
            # The protocol doubles that the C# tests also use.
            target = Path(__file__).resolve().parents[2] / "tests" / "VoiceBridge.Tests" / script
        return subprocess.Popen([sys.executable, "-I", "-B", "-u", str(target), "--fixture", path],
                                stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                env=environment)
