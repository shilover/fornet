"""Real UDP regression: opaque mode tags, mid-match admission, and capacity.

Run after edits: python -X utf8 -I tests/test_mp_admission.py
Requires Node.js, but no compiled lobby executable or game process.
"""
import os
from pathlib import Path
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import unittest

ROOT = Path(__file__).resolve().parents[1]
if len(sys.argv) > 1 and sys.argv[1].lower().endswith(".exe"):
    os.environ["FORNET_TEST_LOBBY"] = str(Path(sys.argv.pop(1)).resolve())


def read_shared(path):
    try:
        return path.read_text(encoding="utf-8-sig")
    except OSError:
        # The C# file transport briefly holds an exclusive handle while replacing it.
        return ""


class Lobby:
    def __init__(self, extra=()):
        self.extra = extra
        self.sockets = []

    def __enter__(self):
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as probe:
            probe.bind(("127.0.0.1", 0))
            self.address = probe.getsockname()
        env = {k: v for k, v in os.environ.items() if not k.startswith("FORNET_")}
        # CLI options take precedence over generic server environment defaults.
        self.process = subprocess.Popen(
            [shutil.which("node"), str(ROOT / "server/fornet-lobby-server.mjs"),
             "--host", "127.0.0.1", "--port", str(self.address[1]),
             "--quiet",
             # The neutral server grants no control budget by default; tests use a sample envelope (PBZ's generated server ships the royale mod's).
             "--control-head", "ry|3", "--control-ops", "cfg,o,c,B_REQ,B_META,B_STATE,B_HIT,B_DEAD,B_GRANT,B_ACK,B_SYNC,B_ABIL,X_PART",
             *self.extra],
            env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        )
        try:
            ping = self.client()
            deadline = time.monotonic() + 5
            while time.monotonic() < deadline:
                if self.process.poll() is not None:
                    raise RuntimeError("Lobby server exited during startup")
                try:
                    self.rpc(ping, "4N|PING", "4N|PONG|", timeout=0.1)
                    return self
                except (TimeoutError, ConnectionResetError):
                    # Windows reports ICMP port-unreachable while Node is still binding.
                    continue
            raise TimeoutError("Lobby server did not start")
        except BaseException:
            self.__exit__(None, None, None)
            raise

    def __exit__(self, *_):
        for client in self.sockets:
            client.close()
        if self.process.poll() is None:
            self.process.terminate()
        try:
            self.process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait(timeout=5)

    def client(self):
        client = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        client.bind(("127.0.0.1", 0))
        self.sockets.append(client)
        return client

    def rpc(self, client, text, prefix, timeout=2):
        client.sendto(text.encode("utf-8"), self.address)
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            client.settimeout(max(0.001, deadline - time.monotonic()))
            try:
                data, _ = client.recvfrom(65535)
            except socket.timeout:
                break
            response = data.decode("utf-8")
            if response.startswith(prefix):
                return response
        raise TimeoutError(f"No {prefix!r} response to {text!r}")

    def collect(self, client, prefix="4N|SCHAT|", timeout=0.1):
        result = []
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            client.settimeout(max(0.001, deadline - time.monotonic()))
            try:
                data, _ = client.recvfrom(65535)
            except socket.timeout:
                break
            text = data.decode("utf-8")
            if text.startswith(prefix):
                result.append(text)
        return result

    def register(self, host, mode, state, full=False):
        fields = ["4N", "REG", "admission-test-host", "Host", "TestMap",
                  "1" if full else "0", "", "0"]
        fields.extend([""] * (19 - len(fields)))
        fields[16:19] = ["8", "1", f"m={mode};tm=0;st={state}"]
        response = self.rpc(host, "|".join(fields), "4N|REGOK|")
        return response.split("|")[2]


@unittest.skipUnless(shutil.which("node"), "Node.js is required")
class AdmissionTests(unittest.TestCase):
    def test_player_hosted_tags_midjoin_and_full(self):
        with Lobby() as lobby:
            host = lobby.client()
            # Existing modes and an adapter-defined mode use the same admission path.
            for mode in ("elim", "score", "duel", "royale", "custommode"):
                for state in ("idle", "cd", "fight"):
                    with self.subTest(mode=mode, state=state):
                        room = lobby.register(host, mode, state)
                        query = lobby.client()
                        listing = lobby.rpc(query, "4N|LIST", "4N|ROOMS\n")
                        row = next(line.split("\t") for line in listing.splitlines()[1:]
                                   if line.split("\t")[0] == room)
                        self.assertEqual(row[11], f"1/8;m={mode};tm=0;st={state}")
                        newcomer = lobby.client()
                        result = lobby.rpc(newcomer, f"4N|JOIN|{room}|", "4N|")
                        self.assertTrue(result.startswith(f"4N|PEER|{room}|"), result)
            lobby.register(host, "royale", "fight", full=True)
            result = lobby.rpc(lobby.client(), f"4N|JOIN|{room}|", "4N|")
            self.assertEqual(result, f"4N|ERR|{room}|full")

    def test_server_hosted_mp_midjoin_and_full(self):
        with Lobby(("--room", "mp", "--room-id", "MIDJOIN", "--room-size", "4")) as lobby:
            leader = lobby.client()
            result = lobby.rpc(leader, "4N|JOIN|MIDJOIN||Leader", "4N|SHOST|")
            fields = result.split("|")
            pid, token = fields[3], fields[6].strip()
            observer = lobby.client()
            for seq, state in enumerate(("cd", "fight"), 1):
                # SSTATE and LIST originate on the same socket; seeing the tag proves
                # the authenticated state was applied before the next player joins.
                leader.sendto((f"4N|SSTATE|{pid}|{token}\nv=2\nseq={seq}\n"
                               f"mpm={state}:1:1:1200:1000:{pid}:\n"
                               "mpx=royale:0:0:0\n").encode(), lobby.address)
                listing = lobby.rpc(leader, "4N|LIST", "4N|ROOMS\n")
                self.assertIn(f"m=royale;tm=0;st={state}", listing)
                newcomer = lobby.client()
                result = lobby.rpc(newcomer, "4N|JOIN|MIDJOIN||Newcomer", "4N|SHOST|")
                self.assertTrue(result.startswith("4N|SHOST|MIDJOIN|"), result)
            lobby.rpc(observer, "4N|JOIN|MIDJOIN||Fourth", "4N|SHOST|")
            result = lobby.rpc(lobby.client(), "4N|JOIN|MIDJOIN||Fifth", "4N|ERR|")
            self.assertEqual(result, "4N|ERR|MIDJOIN|full")

    def test_server_controls_are_stamped_and_authenticated(self):
        with Lobby(("--room", "mp", "--room-id", "CONTROL", "--room-size", "4",
                    "--srate-chat", "100")) as lobby:
            sender, receiver, outsider = (lobby.client() for _ in range(3))
            first = lobby.rpc(sender, "4N|JOIN|CONTROL||Sender", "4N|SHOST|").split("|")
            second = lobby.rpc(receiver, "4N|JOIN|CONTROL||Receiver", "4N|SHOST|").split("|")
            pid, token = first[3], first[6].strip()
            other_token = second[6].strip()
            # Preserve all payload separators and use the authenticated PID, not payload claims.
            payload = "ry|o|999|time"
            sender.sendto(f"4N|SCHAT|{token}|@duel:{payload}".encode(), lobby.address)
            message = lobby.rpc(receiver, "4N|PING", "4N|SCHAT|")
            self.assertEqual(message, f"4N|SCHAT|{pid}|Sender|@duel@{pid}:{payload}")
            # A member cannot submit a pre-stamped message, use another member's token,
            # or broadcast without a valid session. PING is a processing barrier.
            for client, auth, text in (
                (sender, token, "@duel@999:ry|o|999|time"),
                (sender, other_token, "@duel:ry|o|999|time"),
                (outsider, "invalid-token", "@duel:ry|o|999|time"),
            ):
                with self.subTest(auth=auth, text=text):
                    client.sendto(f"4N|SCHAT|{auth}|{text}".encode(), lobby.address)
                    lobby.rpc(client, "4N|PING", "4N|PONG|")
                    with self.assertRaises(TimeoutError):
                        lobby.rpc(receiver, "4N|PING", "4N|SCHAT|", timeout=0.1)
            maximum = "@duel:" + "x" * (1024 - len("@duel:"))
            sender.sendto(f"4N|SCHAT|{token}|{maximum}".encode(), lobby.address)
            message = lobby.rpc(receiver, "4N|PING", "4N|SCHAT|")
            self.assertEqual(message, f"4N|SCHAT|{pid}|Sender|@duel@{pid}:" + maximum[6:])
            # Both ASCII and multibyte inputs are measured as UTF-8 bytes, not characters.
            for oversized in (maximum + "x", "@duel:" + "\u4e2d" * 340):
                sender.sendto(f"4N|SCHAT|{token}|{oversized}".encode(), lobby.address)
                lobby.rpc(sender, "4N|PING", "4N|PONG|")
                with self.assertRaises(TimeoutError):
                    lobby.rpc(receiver, "4N|PING", "4N|SCHAT|", timeout=0.1)
            for text, expected in (("hello|world", "hello world"), ("a" * 201, "a" * 200)):
                sender.sendto(f"4N|SCHAT|{token}|{text}".encode(), lobby.address)
                ordinary = lobby.rpc(receiver, "4N|PING", "4N|SCHAT|")
                self.assertEqual(ordinary, f"4N|SCHAT|{pid}|Sender|{expected}")

    def test_control_bucket_is_independent_and_bounded(self):
        with Lobby(("--room", "mp", "--room-id", "RATE", "--room-size", "4",
                    "--sban-drops", "100000")) as lobby:
            sender, receiver, outsider = (lobby.client() for _ in range(3))
            token = lobby.rpc(sender, "4N|JOIN|RATE||Sender", "4N|SHOST|").split("|")[6]
            lobby.rpc(receiver, "4N|JOIN|RATE||Receiver", "4N|SHOST|")
            # Consume the ordinary chat bucket first, then send a full gameplay frame burst.
            for index in range(8):
                sender.sendto(f"4N|SCHAT|{token}|normal{index}".encode(), lobby.address)
            for index in range(64):
                op = "B_STATE" if index < 40 else "B_ABIL" if index < 52 else "X_PART"
                sender.sendto(f"4N|SCHAT|{token}|@duel:ry|3|epoch_1|7|{op}|{index}".encode(), lobby.address)
            lobby.rpc(sender, "4N|PING", "4N|PONG|")
            messages = lobby.collect(receiver)
            self.assertEqual(sum("|normal" in msg for msg in messages), 3, messages)
            self.assertEqual(sum("@duel@" in msg for msg in messages), 64, len(messages))
            self.assertEqual(sum("|B_ABIL|" in msg for msg in messages), 12, messages)
            # A valid-looking envelope still cannot bypass endpoint/token authentication.
            for auth, client in (("fake-token", sender), (token, outsider)):
                for index in range(8):
                    client.sendto(f"4N|SCHAT|{auth}|@duel:ry|3|epoch_1|7|B_STATE|bad{index}".encode(), lobby.address)
                lobby.rpc(client, "4N|PING", "4N|PONG|")
            self.assertEqual(lobby.collect(receiver), [])
            # Fresh authenticated endpoint: prove the separate bucket also has a ceiling.
            other = lobby.client()
            other_token = lobby.rpc(other, "4N|JOIN|RATE||Other", "4N|SHOST|").split("|")[6]
            began = time.monotonic()
            for index in range(200):
                other.sendto(f"4N|SCHAT|{other_token}|@duel:ry|3|epoch_2|8|B_STATE|{index}".encode(), lobby.address)
            lobby.rpc(other, "4N|PING", "4N|PONG|")
            elapsed = time.monotonic() - began
            bounded = lobby.collect(receiver)
            self.assertGreaterEqual(len(bounded), 90)
            self.assertLessEqual(len(bounded), 97 + int(elapsed * 64))
            self.assertLess(len(bounded), 200)

    def test_only_strict_v3_envelopes_get_control_budget(self):
        malformed = (
            "@duel:ry|3|bad-nonce|1|B_STATE|x",
            "@duel:ry|3||1|B_STATE|x",
            "@duel:ry|3|" + "n" * 49 + "|1|B_STATE|x",
            "@duel:ry|3|nonce|0|B_STATE|x",
            "@duel:ry|3|nonce|-1|B_STATE|x",
            "@duel:ry|3|nonce|1|X_OFFER|x",
            "@duel:ry|3|nonce|1|B_EXEC|x",
            "@duel:ry|3|nonce|1|X_UNKNOWN|x",
            "@duel:ry|3|nonce|1|B_STATE",
            "@duel:ry|2|1|o|x",
        )
        with Lobby(("--room", "mp", "--room-id", "STRICT", "--room-size", "12")) as lobby:
            receiver = lobby.client()
            lobby.rpc(receiver, "4N|JOIN|STRICT||Receiver", "4N|SHOST|")
            for payload in malformed:
                with self.subTest(payload=payload):
                    sender = lobby.client()
                    token = lobby.rpc(sender, "4N|JOIN|STRICT||Sender", "4N|SHOST|").split("|")[6]
                    for index in range(8):
                        sender.sendto(f"4N|SCHAT|{token}|{payload}".encode(), lobby.address)
                    lobby.rpc(sender, "4N|PING", "4N|PONG|")
                    self.assertEqual(len(lobby.collect(receiver)), 3)

    def test_control_refill_does_not_refill_chat(self):
        with Lobby(("--room", "mp", "--room-id", "REFILL", "--room-size", "4",
                    "--srate-control", "1", "--sburst-control", "2")) as lobby:
            sender, receiver = lobby.client(), lobby.client()
            token = lobby.rpc(sender, "4N|JOIN|REFILL||Sender", "4N|SHOST|").split("|")[6]
            lobby.rpc(receiver, "4N|JOIN|REFILL||Receiver", "4N|SHOST|")
            for _ in range(4):
                sender.sendto(f"4N|SCHAT|{token}|@duel:ry|3|nonce|1|B_ACK|x".encode(), lobby.address)
            lobby.rpc(sender, "4N|PING", "4N|PONG|")
            self.assertEqual(len(lobby.collect(receiver)), 2)
            time.sleep(1.05)
            for _ in range(4):
                sender.sendto(f"4N|SCHAT|{token}|@duel:ry|3|nonce|1|B_ACK|x".encode(), lobby.address)
            for _ in range(5):
                sender.sendto(f"4N|SCHAT|{token}|normal".encode(), lobby.address)
            lobby.rpc(sender, "4N|PING", "4N|PONG|")
            messages = lobby.collect(receiver)
            self.assertEqual(sum("@duel@" in msg for msg in messages), 1)
            self.assertEqual(sum("|normal" in msg for msg in messages), 3)

    @unittest.skipUnless(os.environ.get("FORNET_TEST_LOBBY"), "Set FORNET_TEST_LOBBY for compiled-client integration")
    def test_compiled_client_multiple_controls_and_stamped_receive(self):
        exe = Path(os.environ["FORNET_TEST_LOBBY"]).resolve()
        with Lobby(("--room", "mp", "--room-id", "COMPILED", "--room-size", "4",
                    "--srate-chat", "100")) as lobby, tempfile.TemporaryDirectory(prefix="fornet_control_") as directory:
            receiver = lobby.client()
            fields = lobby.rpc(receiver, "4N|JOIN|COMPILED||Observer", "4N|SHOST|").split("|")
            observer_pid, observer_token = fields[3], fields[6].strip()
            env = dict(os.environ, FORNET_LOOPBACK="1", FORNET_BRIDGE_PIPE="fornet_test_no_bridge")
            client = subprocess.Popen([str(exe), "--no-backup", "--dir", directory,
                                       "--seconds", "20", "--join-room",
                                       f"COMPILED@127.0.0.1:{lobby.address[1]}"],
                                      env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            try:
                session = Path(directory) / "session.txt"
                deadline = time.monotonic() + 10
                pid = ""
                while time.monotonic() < deadline:
                    if session.exists():
                        values = dict(line.split("=", 1) for line in read_shared(session).splitlines() if "=" in line)
                        pid = values.get("mpid", "")
                        if pid and int(pid) > 0:
                            break
                    time.sleep(0.05)
                self.assertTrue(pid and int(pid) > 0, "Compiled client did not join")
                # Two events in one Lua batch must both get sent; neither may be
                # trapped behind an unacknowledged reliable-channel first event.
                (Path(directory) / "rel_out.txt").write_text(
                    "b=control-test\ne1=chat @duel:ry|o|first|time\n"
                    "e2=chat @duel:ry|o|second|time\nend=2\n", encoding="utf-8")
                received = []
                for _ in range(2):
                    received.append(lobby.rpc(receiver, "4N|PING", "4N|SCHAT|"))
                for marker in ("first", "second"):
                    self.assertTrue(any(f"|@duel@{pid}:ry|o|{marker}|time" in message for message in received), received)
                receiver.sendto(f"4N|SCHAT|{observer_token}|@duel:ry|o|return|time".encode(), lobby.address)
                inbound = Path(directory) / "rel_in.txt"
                deadline = time.monotonic() + 5
                expected = f"chatn Observer|@duel@{observer_pid}:ry|o|return|time"
                received_text = ""
                while time.monotonic() < deadline:
                    received_text = read_shared(inbound)
                    if expected in received_text:
                        break
                    time.sleep(0.05)
                self.assertIn(expected, received_text, "Stamped control was not delivered to Lua")
            finally:
                if client.poll() is None:
                    client.terminate()
                try:
                    client.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    client.kill()
                    client.wait(timeout=5)

    def test_existing_client_admission_switch_is_enabled(self):
        transport = (ROOT / "lobby/Transport.cs").read_text(encoding="utf-8-sig")
        self.assertIn("public const bool MidJoin = true;", transport)
        # Network admission does not imply adding the newcomer to a game's match.
        def read_split(name):     # 大文件按 partial 拆成 <名>.<部分>.cs 时一起读
            stem = name[:-3]
            files = [ROOT / "lobby" / name] + sorted((ROOT / "lobby").glob(stem + ".*.cs"))
            return "\n".join(p.read_text(encoding="utf-8-sig") for p in files)
        for name in ("Program.cs", "ServerLobby.cs", "Bridge.cs"):
            source = read_split(name)
            self.assertIn("!MpCfg.MidJoin", source, name)
        source = read_split("ServerLobby.cs")
        self.assertIn('chat.StartsWith("@duel:", StringComparison.Ordinal)', source)
        self.assertIn('srvEvent("chatn " + f[3] + "|" + string.Join("|", f, 4, f.Length - 4))', source)


if __name__ == "__main__":
    unittest.main()
