"""Opaque PID epoch fences: real official UDP and compiled direct-host allocation."""
import importlib.util
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("admission_fixture", ROOT / "tests/test_mp_admission.py")
fixture = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fixture)
Lobby = fixture.Lobby


class OfficialPidFence(unittest.TestCase):
    def join(self, lobby):
        endpoint = lobby.client()
        fields = lobby.rpc(endpoint, "4N|JOIN|FENCE||Member", "4N|SHOST|").split("|")
        return endpoint, int(fields[3]), fields[6]

    def leave(self, lobby, member):
        endpoint, _, token = member
        endpoint.sendto(("4N|SLEAVE|" + token).encode(), lobby.address)
        lobby.rpc(endpoint, "4N|PING", "4N|PONG|")

    def state(self, lobby, member, fields, token=None):
        endpoint, pid, real_token = member
        endpoint.sendto((f"4N|SSTATE|{pid}|{token or real_token}\nv=2\nseq=1\n" + fields + "\n").encode(), lobby.address)
        lobby.rpc(endpoint, "4N|PING", "4N|PONG|")

    def test_legacy_reuses_but_active_epoch_is_monotonic(self):
        with Lobby(("--room", "mp", "--room-id", "FENCE", "--room-size", "4")) as lobby:
            host, departed = self.join(lobby), self.join(lobby)
            self.assertEqual((host[1], departed[1]), (2, 3))
            self.leave(lobby, departed)
            reused = self.join(lobby)
            self.assertEqual(reused[1], 3)
            self.state(lobby, host, "pidepoch=first-epoch:v1")
            self.leave(lobby, reused)
            late = self.join(lobby)
            self.assertEqual(late[1], 4)
            self.leave(lobby, late)
            self.state(lobby, host, "pidepoch=second_epoch")
            self.assertEqual(self.join(lobby)[1], 3)

    def test_only_host_explicit_valid_field_controls_fence(self):
        with Lobby(("--room", "mp", "--room-id", "FENCE", "--room-size", "4")) as lobby:
            host, other = self.join(lobby), self.join(lobby)
            self.state(lobby, host, "pidepoch=epoch")
            # Authenticated non-hosts, wrong-token host packets, whitespace and
            # duplicate fields must not downgrade the active fence.
            self.state(lobby, other, "pidepoch=")
            self.state(lobby, other, "pidepoch=unauthorized-new-epoch")
            self.state(lobby, host, "pidepoch=", token="invalid-token")
            invalid = ["", "pidepoch= ", "pidepoch=bad\u007fepoch", "pidepoch=" + "a" * 49,
                       "pidepoch=\t", "pidepoch=\u4e2d", "pidepoch=\npidepoch=epoch"]
            expected = other[1]
            for field in invalid:
                self.state(lobby, host, field)
                self.leave(lobby, other)
                other = self.join(lobby)
                expected += 1
                self.assertEqual(other[1], expected, field)
            self.leave(lobby, other)
            self.state(lobby, host, "pidepoch=")
            self.assertEqual(self.join(lobby)[1], 3)

    def test_exhaustion_does_not_wrap_and_new_epoch_seeds_sparse_ids(self):
        with Lobby(("--room", "mp", "--room-id", "FENCE", "--room-size", "4")) as lobby:
            host = self.join(lobby)
            self.state(lobby, host, "pidepoch=epoch")
            for pid in range(3, 21):
                member = self.join(lobby)
                self.assertEqual(member[1], pid)
                if pid != 20:
                    self.leave(lobby, member)
            self.state(lobby, host, "pidepoch=sparse_epoch")
            late = self.join(lobby)
            self.assertEqual(late[1], 21)  # Never insert a low-ID newcomer before existing 20.
            self.leave(lobby, member)
            self.leave(lobby, late)
            for pid in range(22, 65):
                member = self.join(lobby)
                self.assertEqual(member[1], pid)
                self.leave(lobby, member)
            rejected = lobby.rpc(lobby.client(), "4N|JOIN|FENCE||Overflow", "4N|ERR|")
            self.assertEqual(rejected, "4N|ERR|FENCE|pidexhausted")
            self.state(lobby, host, "pidepoch=fresh_epoch")
            self.assertEqual(self.join(lobby)[1], 3)

    def test_host_change_holds_until_fresh_explicit_policy(self):
        with Lobby(("--room", "mp", "--room-id", "FENCE", "--room-size", "4")) as lobby:
            host, successor = self.join(lobby), self.join(lobby)
            self.state(lobby, host, "pidepoch=epoch")
            self.leave(lobby, host)
            self.state(lobby, host, "pidepoch=")  # Former host lost its authority.
            for policy in ("", "pidepoch=epoch", "pidepoch= "):
                self.state(lobby, successor, policy)
                rejected = lobby.rpc(lobby.client(), "4N|JOIN|FENCE||Pending", "4N|ERR|")
                self.assertEqual(rejected, "4N|ERR|FENCE|pidpolicy", policy)
            self.state(lobby, successor, "pidepoch=successor_epoch")
            replacement = self.join(lobby)
            self.assertEqual(replacement[1], 4)
            self.leave(lobby, successor)
            self.state(lobby, replacement, "pidepoch=")
            self.assertEqual(self.join(lobby)[1], 2)
        # A room that never opted into fencing retains legacy migration behavior.
        with Lobby(("--room", "mp", "--room-id", "FENCE", "--room-size", "4")) as lobby:
            host, successor = self.join(lobby), self.join(lobby)
            self.leave(lobby, host)
            self.assertEqual(self.join(lobby)[1], 2)


HARNESS = r'''
using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Collections.Generic;
namespace ForNet {
    static class PidEpochTest {
        static Session session;
        static Link link;
        static string dir;
        static int sequence;
        static void Check(bool value, string why) { if (!value) throw new Exception(why); }
        static void State(string fields) {
            for (int retry = 0; ; retry++) {
                try { File.WriteAllText(Path.Combine(dir, "state_local.txt"), "v=2\nseq=" + (++sequence) + "\nmap=TestMap\n" + fields + "\n"); break; }
                catch (IOException) { if (retry > 100) throw; Thread.Sleep(5); }
            }
            Thread.Sleep(100);
        }
        static IPEndPoint Endpoint(int number) { return new IPEndPoint(IPAddress.Loopback, 30000 + number); }
        static int Join(int number) {
            typeof(Link).GetMethod("NoteMp", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(link,
                new object[] { Endpoint(number), WireTag.P + "HELLO\nmp=1\npv=2\nav=0.0.0\nnm=Fake\n" });
            foreach (var row in link.Peers.MpSnapshot<IPEndPoint>()) if (row.Key.Equals(Endpoint(number))) return row.Value;
            return 0;
        }
        static void Leave(int number, int pid) { int old; link.Peers.RemoveMp(Endpoint(number), out old); link.Mesh.Remove(pid); }
        static int Main(string[] args) {
            dir = args[0]; Directory.CreateDirectory(dir);
            NetBind.Loopback = true; NetBind.V6 = false;
            MpCfg.Max = 4;
            session = new Session("host", "lan", null, null, 0, "Host", dir, false, null);
            link = (Link)session.T;
            session.Log = delegate {};
            session.Start();
            try {
                Check(link.Mesh != null && link.Mesh.IsHost, "real host mesh missing");
                Check(link.Mesh.LastHostPidEpoch == null, "legacy test must start without any observed policy");
                link.Mesh.OnHostChanged(link.Mesh.MyPid, 0);
                Check(!link.Peers.PidPolicyHeld, "never-opted-in legacy host migration locked the room");
                Check(Join(1) == 2, "legacy first PID after migration"); Leave(1, 2);
                Check(Join(2) == 2, "legacy must reuse PID");
                State("pidepoch=epoch");
                Check(link.Peers.PidEpoch == "epoch", "Session own state did not activate fence");
                Leave(2, 2);
                Check(Join(3) == 3, "same epoch reused departing PID"); Leave(3, 3);
                State("pidepoch= "); Check(Join(4) == 4, "whitespace cleared fence"); Leave(4, 4);
                State(""); Check(Join(5) == 5, "missing field cleared fence"); Leave(5, 5);
                State("pidepoch=\npidepoch=epoch"); Check(Join(6) == 6, "duplicate cleared fence"); Leave(6, 6);
                // Non-host local state cannot downgrade host allocation policy.
                link.Mesh.IsHost = false;
                State("pidepoch=");
                Check(link.Peers.PidEpoch == "epoch", "non-host cleared fence");
                link.Mesh.IsHost = true;
                State("pidepoch=fresh_epoch");
                Check(Join(7) == 2, "new epoch did not release historical IDs");
                // A sparse online high PID must be preserved as the epoch starting point.
                link.Mesh.AddPlayer(20, Endpoint(20), Endpoint(20).ToString(), 0UL, "Sparse", "", false, "");
                State("pidepoch=sparse_epoch");
                Check(Join(8) == 21, "sparse epoch inserted low PID before live 20");
                Leave(7, 2); Leave(8, 21); link.Mesh.Remove(20);
                for (int pid = 22; pid <= 64; pid++) {
                    int number = 100 + pid;
                    Check(Join(number) == pid, "non-monotonic PID " + pid);
                    Leave(number, pid);
                }
                using (var udp = new System.Net.Sockets.UdpClient(Endpoint(500))) {
                    udp.Client.ReceiveTimeout = 1000;
                    Check(Join(500) == 0, "exhausted fence wrapped");
                    IPEndPoint remote = null;
                    string refused = Kv.Utf8.GetString(udp.Receive(ref remote));
                    Check(refused.Contains("pidexhausted"), "PID exhaustion was not explicitly refused");
                }
                State("pidepoch="); Check(Join(9) == 2, "explicit idle did not restore legacy allocation");
                State("pidepoch=again");
                link.Mesh.OnHostChanged(link.Mesh.MyPid, 1);
                Check(link.Peers.PidPolicyHeld && link.Peers.PidEpoch == "again", "migration dropped the fence");
                Check(Join(10) == 0, "migration window admitted a newcomer");
                State(""); Check(Join(11) == 0, "missing policy released migration hold");
                State("pidepoch=again"); Check(Join(12) == 0, "old epoch released migration hold");
                State("pidepoch=successor"); Check(Join(13) == 3, "fresh epoch did not resume above live IDs");
                Leave(9, 2); Leave(13, 3);
                link.Mesh.OnHostChanged(link.Mesh.MyPid, 2);
                Check(Join(14) == 0, "second migration did not hold");
                State("pidepoch="); Check(Join(15) == 2, "explicit idle did not release migration hold");
                // A successor learns the old policy only from the actual host's
                // authenticated state path, never another member's claimed field.
                var follower = new MpMesh { Enabled = true, MyPid = 2, HostPid = 1, IsHost = false };
                follower.AddPlayer(1, Endpoint(600), Endpoint(600).ToString(), 0UL, "OldHost", "", false, "");
                follower.AddPlayer(3, Endpoint(601), Endpoint(601).ToString(), 0UL, "Other", "", false, "");
                int got;
                follower.HandlePacket(Endpoint(601), "v=2\nseq=1\nsrc=3\npidepoch=forged\n", out got);
                Check(follower.LastHostPidEpoch == null, "non-host supplied migration policy");
                follower.HandlePacket(Endpoint(601), "v=2\nseq=2\nsrc=1\npidepoch=forged\n", out got);
                Check(follower.LastHostPidEpoch == null, "spoofed host supplied migration policy");
                follower.HandlePacket(Endpoint(600), "v=2\nseq=3\nsrc=1\npidepoch=old_host_epoch\n", out got);
                Check(follower.LastHostPidEpoch == "old_host_epoch", "authenticated old-host policy was not retained");
                var locallyFenced = new PeerTable();
                locallyFenced.ApplyPidEpochState("pidepoch=local_epoch\n", new List<int> { 1 }, 1);
                locallyFenced.HoldPidEpoch(null);
                Check(locallyFenced.PidPolicyHeld, "unknown previous policy cleared a local active fence");
                var successorTable = new PeerTable();
                successorTable.HoldPidEpoch(follower.LastHostPidEpoch);
                PeerRow pending;
                Check(successorTable.NoteMp(Endpoint(602), true, 4, 4, 30, out pending, new List<int> { 2 }) == -3,
                      "successor with unknown historical highwater admitted newcomer");
                successorTable.ApplyPidEpochState("pidepoch=old_host_epoch\n", new List<int> { 2 }, 2);
                Check(successorTable.PidPolicyHeld, "cached old host state released hold");
                successorTable.ApplyPidEpochState("pidepoch=new_host_epoch\n", new List<int> { 2 }, 2);
                Check(successorTable.NoteMp(Endpoint(602), true, 4, 4, 30, out pending, new List<int> { 2 }) == 2 && pending.Pid == 3,
                      "successor's explicit fresh policy did not resume allocation");
                Console.WriteLine("PASS actual Session state + Link host joins: legacy, fenced, sparse, unauthorized, exhausted, idle, migration hold");
                return 0;
            } catch (Exception error) {
                Console.Error.WriteLine(error.Message);
                return 1;
            } finally { session.Stop(); }
        }
    }
}
'''


@unittest.skipUnless(os.name == "nt", "Requires system C#5 compiler")
class DirectHostPidFence(unittest.TestCase):
    def test_actual_session_local_state_and_host_join_allocator(self):
        with tempfile.TemporaryDirectory(prefix="fornet_pid_epoch_") as temporary:
            work = Path(temporary)
            harness = work / "PidEpochTest.cs"
            harness.write_text(HARNESS, encoding="ascii")
            exe = work / "PidEpochTest.exe"
            compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
            names = ("Program Transport Mesh MeshMp BridgeUp Ext NetExtras ServerLobby RankedApi "
                     "Reliable LocalAiApi GameInfo GamePipe WireTag Bridge BridgeRoomLink").split()
            command = [str(compiler), "/nologo", "/target:exe", "/platform:x64", "/codepage:65001",
                       "/main:ForNet.PidEpochTest", "/out:" + str(exe)]
            command += ["/r:" + name for name in ("System.IO.Compression.dll", "System.Windows.Forms.dll",
                                                 "System.Drawing.dll", "System.Web.Extensions.dll")]
            command += [str(ROOT / "lobby" / (name + ".cs")) for name in names] + [str(harness)]
            compiled = subprocess.run(command, capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=60)
            self.assertEqual(compiled.returncode, 0, compiled.stdout + compiled.stderr)
            result = subprocess.run([str(exe), str(work / "net")], capture_output=True, text=True,
                                    encoding="utf-8", errors="replace", timeout=30)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertIn("PASS actual Session", result.stdout)


if __name__ == "__main__":
    unittest.main()
