"""Adapter-injected local storage identity regression, using only synthetic saves.

Usage: python -X utf8 -I tests/test_local_identity.py ADAPTER.cs SAVE_ROOT SAVE_FILE
The test compiles the actual base plus the specified adapter with the system C# 5
compiler. No real save root is searched: all sessions run under temporary trees.
"""
import hashlib
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import threading
import time
import unittest

ROOT = Path(__file__).resolve().parents[1]
ADAPTER, SAVE_ROOT, SAVE_FILE = (sys.argv[1:4] if len(sys.argv) >= 4 else (None, None, None))
if ADAPTER:
    del sys.argv[1:4]

HARNESS = r'''
using System;
using System.IO;
using System.Reflection;
namespace ForNet {
    static class StorageIdentityTest {
        static int Main(string[] args) {
            if (args[0] == "run") {
                string[] cli = new string[args.Length - 1];
                Array.Copy(args, 1, cli, 0, cli.Length);
                return (int)typeof(Program).GetMethod("Main", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { cli });
            }
            GameInfo.Load(AppDomain.CurrentDomain.BaseDirectory);
            if (args[0] == "wanted") { Console.WriteLine(LocalStorageIdentity.Wanted(args[1]) ? "1" : "0"); return 0; }
            ulong account = ulong.Parse(args[1]);
            typeof(Bridge).GetProperty("MyId").GetSetMethod(true).Invoke(null, new object[] { account });
            typeof(Bridge).GetProperty("Ready").GetSetMethod(true).Invoke(null, new object[] { account != 0 });
            Environment.SetEnvironmentVariable(WireTag.EnvPrefix + "SAVE_ACCOUNT_DIR", args[2] == "-" ? null : args[2]);
            if (args.Length > 3) {
                using (var locked = new FileStream(args[3], FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    Console.WriteLine(LocalStorageIdentity.Get(args[0]));
            } else Console.WriteLine(LocalStorageIdentity.Get(args[0]));
            return 0;
        }
    }
}
'''


def read_shared(path):
    try:
        return path.read_text(encoding="utf-8-sig")
    except OSError:
        return ""


@unittest.skipUnless(ADAPTER, "Pass an adapter and its synthetic save layout")
class IdentityTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.work = tempfile.TemporaryDirectory(prefix="fornet_identity_")
        cls.root = Path(cls.work.name)
        cls.exe = cls.root / "identity.exe"
        harness = cls.root / "StorageIdentityTest.cs"
        harness.write_text(HARNESS, encoding="ascii")
        sources = ("Program Transport Mesh MeshMp BridgeUp Ext NetExtras ServerLobby RankedApi "
                   "Reliable LocalAiApi GameInfo GamePipe WireTag Bridge BridgeRoomLink").split()
        compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        command = [str(compiler), "/nologo", "/target:exe", "/platform:x64", "/codepage:65001",
                   "/main:ForNet.StorageIdentityTest", "/out:" + str(cls.exe)]
        command += ["/r:" + name for name in ("System.IO.Compression.dll", "System.Windows.Forms.dll",
                                               "System.Drawing.dll", "System.Web.Extensions.dll")]
        command += [str(ROOT / "lobby" / (name + ".cs")) for name in sources]
        command += [str(Path(ADAPTER).resolve()), str(harness)]
        result = subprocess.run(command, capture_output=True, text=True, encoding="utf-8", errors="replace")
        if result.returncode:
            cls.work.cleanup()
            raise RuntimeError(result.stdout + result.stderr)

    @classmethod
    def tearDownClass(cls):
        cls.work.cleanup()

    def setUp(self):
        self.tree = tempfile.TemporaryDirectory(prefix="fornet_identity_case_")
        self.game = Path(self.tree.name)
        self.net = self.game / "platform/runtime/mods/test/net"
        self.net.mkdir(parents=True)
        self.saves = self.game / SAVE_ROOT
        self.saves.mkdir(parents=True)

    def tearDown(self):
        self.tree.cleanup()

    def account(self, name):
        directory = self.saves / name
        directory.mkdir(parents=True, exist_ok=True)
        (directory / SAVE_FILE).write_bytes(b"synthetic save; resolver must not read these bytes")
        return directory

    def resolve(self, bridge=0, configured=None, net=None, locked=None):
        args = [str(self.exe), str(net or self.net), str(bridge), str(configured) if configured else "-"]
        if locked:
            args.append(str(locked))
        result = subprocess.run(args, capture_output=True, text=True, encoding="utf-8", timeout=10)
        self.assertEqual(result.returncode, 0, result.stderr)
        return result.stdout.strip()

    def expected(self, account):
        canonical = str(account.resolve()).rstrip("/\\").upper()
        return hashlib.sha256((canonical + "|" + SAVE_FILE).encode()).hexdigest()[:32]

    def test_single_account_stable_across_session_directories(self):
        account = self.account("12345678901234567")
        key = self.resolve()
        self.assertEqual(key, self.expected(account))
        alternate = self.net.parent / "net2"
        alternate.mkdir()
        self.assertEqual(self.resolve(net=alternate), key)
        self.assertEqual(self.resolve(net=self.net / ".." / "net"), key)
        self.assertEqual(self.resolve(), key)

    def test_multiple_accounts_require_verified_selection(self):
        first = self.account("12345678901234567")
        second = self.account("22345678901234567")
        self.assertEqual(self.resolve(), "")
        self.assertEqual(self.resolve(bridge=int(first.name)), self.expected(first))
        self.assertEqual(self.resolve(bridge=int(second.name)), self.expected(second))
        self.assertNotEqual(self.resolve(bridge=int(first.name)), self.resolve(bridge=int(second.name)))
        self.assertEqual(self.resolve(bridge=99999999999999999), "")
        self.assertEqual(self.resolve(configured=second), self.expected(second))
        self.assertEqual(self.resolve(configured=self.game / "not-an-account"), "")

    def test_invalid_or_missing_slot_is_not_an_identity(self):
        self.account("not_digits")
        (self.saves / "12345").mkdir()
        self.assertEqual(self.resolve(), "")
        (self.saves / "12345" / SAVE_FILE).mkdir()
        self.assertEqual(self.resolve(), "")

    def wanted(self):
        result = subprocess.run([str(self.exe), "wanted", str(self.net)], capture_output=True, text=True, encoding="utf-8", timeout=10)
        self.assertEqual(result.returncode, 0, result.stderr)
        return result.stdout.strip() == "1"

    def need_identity(self, name="needs_identity", on=True, flag="1"):
        mod = self.net.parent / "mods" / name
        mod.mkdir(parents=True, exist_ok=True)
        (mod / "manifest.txt").write_text("name=%s\nlocalstore=%s\n" % (name, flag), encoding="ascii")
        if on:
            (mod / "on.txt").write_text("", encoding="ascii")
        return mod

    def test_identity_is_only_wanted_by_an_enabled_mod_that_declares_it(self):
        self.account("12345678901234567")
        self.assertFalse(self.wanted(), "no mods: the lobby must not resolve a save identity")
        self.need_identity("disabled_mod", on=False)
        self.need_identity("other_mod", flag="0")
        self.assertFalse(self.wanted(), "a disabled mod or one without localstore=1 does not ask for it")
        self.need_identity()
        self.assertTrue(self.wanted())

    def test_save_is_not_opened_even_when_exclusively_locked(self):
        account = self.account("12345678901234567")
        self.assertEqual(self.resolve(locked=account / SAVE_FILE), self.expected(account))

    def test_local_session_identity_is_absent_from_all_wire_messages(self):
        account = self.account("12345678901234567")
        key = self.expected(account)
        self.need_identity()     # the session line only exists while an enabled mod declares localstore=1
        packets = []
        stop = threading.Event()
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as server:
            server.bind(("127.0.0.1", 0))
            server.settimeout(0.1)

            def receive():
                while not stop.is_set():
                    try:
                        data, endpoint = server.recvfrom(65535)
                    except socket.timeout:
                        continue
                    packets.append(data)
                    prefix = data.decode("utf-8", "replace").split("|", 1)[0]
                    if b"|JOIN|" in data:
                        server.sendto((prefix + "|SHOST|STORE|2|1|mp|identity-test-token").encode(), endpoint)
                        server.sendto((prefix + "|SMHOST|2").encode(), endpoint)
                        server.sendto((prefix + "|SROLE|client|1").encode(), endpoint)
            worker = threading.Thread(target=receive, daemon=True)
            worker.start()
            (self.net / "state_local.txt").write_text("v=2\nseq=1\nmap=TestMap\nx=0\ny=0\nz=0\n", encoding="ascii")
            env = dict(os.environ)
            for name in list(env):
                if name.endswith("_SAVE_ACCOUNT_DIR"):
                    env.pop(name)  # Never allow a machine override to escape the synthetic tree.
            proc = subprocess.Popen([str(self.exe), "run", "--no-backup", "--loopback", "--no-ipv6",
                                     "--dir", str(self.net), "--seconds", "4", "--join-room",
                                     "STORE@127.0.0.1:" + str(server.getsockname()[1])],
                                    env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            try:
                deadline = time.monotonic() + 3
                session = ""
                sequence = 0
                chat_sent = False
                while time.monotonic() < deadline:
                    session = read_shared(self.net / "session.txt")
                    if "mpid=2" in session:
                        sequence += 1
                        try:
                            (self.net / "state_local.txt").write_text("v=2\nseq=%d\nmap=TestMap\nx=0\ny=0\nz=0\n" % sequence, encoding="ascii")
                            if not chat_sent:
                                (self.net / "rel_out.txt").write_text("b=identity-test\ne1=chat @duel:ry|3|testepoch|1|o|2|time\nend=1\n", encoding="ascii")
                                chat_sent = True
                        except OSError:
                            pass
                    if "localstore=" + key in session and any(b"|SCHAT|" in p for p in packets) and any(b"|SSTATE|" in p for p in packets):
                        break
                    time.sleep(0.05)
                self.assertIn("localstore=" + key, session)
                self.assertTrue(any(b"|JOIN|" in p for p in packets), packets)
                self.assertTrue(any(b"|SCHAT|" in p for p in packets), packets)
                self.assertTrue(any(b"|SSTATE|" in p for p in packets), packets)
                for packet in packets:
                    self.assertNotIn(key.encode(), packet)
                    self.assertNotIn(b"localstore", packet)
                    self.assertNotIn(str(account).encode(), packet)
            finally:
                if proc.poll() is None:
                    proc.terminate()
                proc.wait(timeout=5)
                stop.set()
                worker.join(timeout=2)


if __name__ == "__main__":
    unittest.main()
