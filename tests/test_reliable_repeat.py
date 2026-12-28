"""Reliable events: a message sent twice on purpose arrives twice; only the second copy that came over another stream is dropped.

    python -X utf8 -I tests/test_reliable_repeat.py
Compiles the lobby sources plus a small harness with the csc.exe that ships with Windows. No network, no game."""
import glob, os, subprocess, sys, tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
LOBBY = os.path.join(os.path.dirname(HERE), "lobby")
CSC = os.path.join(os.environ["WINDIR"], r"Microsoft.NET\Framework64\v4.0.30319\csc.exe")
HARNESS = r'''
using System; using System.Collections.Generic; using System.Text;  using ForNet;
static class RelRepeatTest {
    static int bad;
    class Rx {
        public List<string> got = new List<string>(); public RelChannel ch; Dictionary<string,int> seq = new Dictionary<string,int>();
        public Rx() { ch = new RelChannel(delegate(string b) { }); ch.OnDeliver = delegate(string d) { got.Add(d); }; }
        public int Ev(string sid, string data) { int n; seq.TryGetValue(sid, out n); seq[sid] = ++n; Raw(sid, n, data); return n; }
        public void Raw(string sid, int n, string data) { ch.OnEvents("sid=" + sid + "\nbase=1\ne" + n + "=" + data + "\n"); }
        public string All { get { return string.Join(",", got.ToArray()); } }
    }
    static void Check(string name, string got, string want) {
        bool ok = got == want; if (!ok) bad++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (ok ? "" : "  got " + got + "  want " + want));
    }
    static int Main() {
        var r = new Rx(); r.Ev("s1", "off"); r.Ev("s1", "x"); r.Ev("s1", "off"); r.Ev("s1", "off");
        Check("same text sent again on one stream arrives every time", r.All, "off,x,off,off");
        r = new Rx(); r.Ev("s1", "a"); r.Raw("s1", 1, "a"); r.Raw("s1", 1, "a");
        Check("a retransmitted event arrives once", r.All, "a");
        r = new Rx(); r.Ev("s1", "a"); r.Ev("s2", "a"); r.Ev("s2", "b"); r.Ev("s1", "b");
        Check("the copy over the other stream is dropped, whichever came first", r.All, "a,b");
        r = new Rx(); r.Ev("s1", "a"); r.Ev("s2", "a"); r.Ev("s2", "a"); r.Ev("s1", "a"); r.Ev("s1", "a"); r.Ev("s2", "a");
        Check("three repeats over two streams arrive three times", r.All, "a,a,a");
        r = new Rx(); r.Ev("s1", "a"); r.Ev("s2", "a"); r.Ev("s2", "a");
        Check("one stream dying does not swallow the next repeat", r.All, "a,a");
        r = new Rx(); r.Ev("s1", "a"); for (int i = 0; i < 100; i++) { r.Ev("s1", "n" + i); } r.Ev("s2", "a");
        Check("a copy up to 128 events late is still dropped", r.got.Count.ToString(), "101");
        r = new Rx(); for (int i = 0; i < 1000; i++) { r.Ev("s1", "k"); r.Ev("s1", "m" + i); }
        Check("a long run of repeats loses nothing", r.got.Count.ToString(), "2000");
        return bad == 0 ? 0 : 1;
    }
}
'''
with tempfile.TemporaryDirectory(prefix="fornet_rel_") as d:
    cs, exe = os.path.join(d, "RelRepeatTest.cs"), os.path.join(d, "RelRepeatTest.exe")
    with open(cs, "w", encoding="utf-8") as f:
        f.write(HARNESS)
    r = subprocess.run([CSC, "/nologo", "/target:exe", "/platform:x64", "/codepage:65001", "/main:RelRepeatTest", "/out:" + exe,
                        "/r:System.IO.Compression.dll", "/r:System.Windows.Forms.dll", "/r:System.Drawing.dll", "/r:System.Web.Extensions.dll", cs]
                       + [p for p in sorted(glob.glob(os.path.join(LOBBY, "*.cs"))) if os.path.basename(p) != "Headless.cs"], capture_output=True)
    if r.returncode:
        print(r.stdout.decode("utf-8", "replace")[-1500:])
        sys.exit("harness did not compile")
    r = subprocess.run([exe], capture_output=True, timeout=60)
    print(r.stdout.decode("utf-8", "replace") + r.stderr.decode("utf-8", "replace"), end="")
    code = r.returncode
sys.exit(code)
