// 在线模式（12-21）：没在房间里时开着"在线模式"，同一张图、离得近、也开着的玩家互相看得到（只显示，不打）。
// 大厅服务器只当介绍人（协议见 fornet/server/fornet-lobby-server.mjs 的"在线模式"段）：每秒报一次"在哪张图、大概在哪"，
// 服务器回附近的人的地址和"这一对的口令"；状态、邀请、快捷短语都由玩家之间直接收发（同一个小端口打洞），服务器不转发。
// 打洞不通 = 互相看不到；开了"隐藏我的 IP"= 服务器不介绍我的地址、我也不去连别人（桥接兜底另做）。
// 不碰房间那套连接 —— 自己一个线程、自己一个小端口，开房 / 进房时游戏那边发 on=0 就停。
//
// 游戏 → 本程序：管道 "U ol_out.txt"，内容 on=<0/1>\narea=<地图>\nx=<米>\ny=<米>\nb=<一行状态>\n（游戏约 5 次 / 秒更新，最新覆盖）
// 本程序 → 游戏：管道的 ol_in.txt，st=<状态>\nme=<我的编号>\nn=<人数>\np<序号>=<编号>\t<状态>\n…（只列直连通了、3 秒内收到过状态的人）
//   + 收到的邀请 i<序号>=<邀请人编号>\t<房间号>\t<昵称>\t<收到时刻（本程序启动后的秒）>（留 600 秒）、inv=<上次邀请发出几个>@<序号>
//   + 收到的快捷短语 s<序号>=<说话人编号>\t<短语编号>\t<昵称>\t<流水号>（留最近 8 条）
// 游戏 → 本程序：命令 olinv（room= / name= / ids=编号,编号,…）= 邀请附近的人进 room 这个房间（只发给直连通了的）
//                命令 olsay（ph=短语编号 / name=）= 大厅快捷短语（只传编号）
// 玩家之间（都带服务器给这一对的口令，口令不对 / 不认识的编号一律丢）：
//   <P>OH|<我的编号>|<口令>              打洞握手（没通时每 0.5 秒往对方公网 / 局域网端点各发一次；通了以后靠状态包保活）
//   <P>OD|<我的编号>|<口令>\n<一行状态>   状态，约 5 次 / 秒
//   <P>OI|<我的编号>|<口令>|<房间号>|<昵称>   邀请
//   <P>OS|<我的编号>|<口令>|<短语编号>|<昵称>  快捷短语
// 只走管道：没连管道不写盘（不往硬盘高频写小文件），游戏那边没连管道也不会开在线模式。
// 同意：要 consent_online（Lua 的确认页问）；安全模式（只本地）一律不发。
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace ForNet
{
    class OnlinePresence
    {
        public const int SendMs = 200;          // 给附近的人发状态的间隔
        public const int BeatMs = 1000;         // 给服务器报位置的间隔
        public const int HelloMs = 500;         // 没通时打洞握手的间隔
        public const int StaleSec = 3;          // 这么久没收到对方状态就不列
        public const int ForgetSec = 6;         // 服务器不再介绍、也这么久没收到对方的包就忘掉
        public const int MaxPeers = 8;
        public volatile string Server = "", Dir = "";
        public volatile bool Allowed;          // 主程序每轮写：同意过 online、不是安全模式
        public volatile string Status = "";    // 给面板（lobby.txt olst=）
        public volatile int Near;              // 附近直连通了的人数（lobby.txt oln=）

        Thread th;
        volatile bool stop;
        UdpClient sock;
        ServerPick pick;
        string sockFor, lanEp = "";
        string tok = "", lastIn = "";
        int myId;
        DateTime lastAns = DateTime.MinValue, beatAt = DateTime.MinValue, sendAt = DateTime.MinValue, pushAt = DateTime.MinValue;
        bool active, hideNow;
        string nearSt = "off", blob = "";

        class Peer
        {
            public int Id;
            public string Tok = "";
            public IPEndPoint Pub, Lan, Ep;    // 服务器介绍的公网 / 局域网端点；Ep = 真正通了的那个
            public bool Hidden, Ok;
            public DateTime IntroAt, RxAt = DateTime.MinValue, HelloAt = DateTime.MinValue, BlobAt = DateTime.MinValue;
            public string Blob = "";
        }
        readonly Dictionary<int, Peer> peers = new Dictionary<int, Peer>();

        // 邀请 / 短语：命令线程放、本线程发；收到的留着给游戏
        readonly object qLock = new object();
        string invOut;                 // 房间号|昵称|编号,编号,…（只留最新一条）
        int invSeq, invSent = -1;
        class Inv { public int From; public string Room, Name; public DateTime At; }
        readonly List<Inv> invIn = new List<Inv>();
        string sayOut;                 // 短语编号|昵称（只留最新一条）
        class Say { public int From, Id, Seq; public string Name; }
        readonly List<Say> sayIn = new List<Say>();
        int saySeq;
        static readonly DateTime T0 = DateTime.UtcNow;
        public const int InviteKeepSec = 600;     // 用户 12-21 定：同意的倒计时 600 秒

        // 命令线程调：邀请 ids 进 room（游戏那边已确认自己在这个房间里）
        public void Invite(string room, string name, string ids)
        {
            room = Esc(room).Trim(); name = Esc(name).Trim(); ids = Esc(ids).Trim();
            if (room.Length == 0 || ids.Length == 0) return;
            if (name.Length > 32) name = name.Substring(0, 32);
            lock (qLock) { invOut = room + "|" + name + "|" + ids; invSeq++; }
        }

        // 命令线程调：大厅快捷短语（只传编号）
        public void SayPhrase(string id, string name)
        {
            int n;
            if (!int.TryParse((id ?? "").Trim(), out n) || n < 1 || n > 64) return;
            name = Esc(name).Trim();
            if (name.Length > 32) name = name.Substring(0, 32);
            lock (qLock) sayOut = n + "|" + name;
        }

        public void Start()
        {
            if (th != null) return;
            th = new Thread(() => Safe.Run("online", Loop)) { IsBackground = true, Name = "online" };
            th.Start();
        }

        public void Close() { stop = true; }     // 线程自己收尾（发 OLBYE、关端口），不在别的线程碰端口

        static string Esc(string s) { return (s ?? "").Replace("\r", " ").Replace("\n", " ").Replace("|", " ").Replace("\t", " "); }

        void Loop()
        {
            while (!stop)
            {
                try { Step(); } catch (Exception ex) { Status = "err " + ex.Message; }
                Thread.Sleep(SendMs / 4);
            }
            try { Leave("关闭"); } catch (Exception) { }
        }

        void Step()
        {
            var dir = Dir;
            var gp = string.IsNullOrEmpty(dir) ? null : GamePipe.For(dir);
            Dictionary<string, string> want = null;
            if (gp != null && gp.Connected)
            {
                var t = gp.UpText("ol_out.txt");
                if (t != null) want = Kv.Parse(t);
            }
            string v;
            bool on = Allowed && want != null && want.TryGetValue("on", out v) && v == "1" && !string.IsNullOrWhiteSpace(Server);
            if (!on) { if (active) Leave("游戏那边关了 / 暂停"); return; }
            if (!Open()) return;
            active = true;
            hideNow = MpMesh.HideIpPref;
            Drain(gp);
            var now = DateTime.UtcNow;
            string area, x, y, b;
            want.TryGetValue("area", out area); want.TryGetValue("x", out x); want.TryGetValue("y", out y); want.TryGetValue("b", out b);
            blob = Esc(b ?? "");
            if (Kv.Utf8.GetByteCount(blob) > 1100) blob = "";
            int ix, iy;
            if (!string.IsNullOrEmpty(area) && int.TryParse(x, out ix) && int.TryParse(y, out iy) && (now - beatAt).TotalMilliseconds >= BeatMs)
            {
                beatAt = now;
                var text = WireTag.S + "|OL|" + (tok.Length > 0 ? tok : "-") + "|" + Esc(area) + "|" + ix + "|" + iy + "|"
                         + (hideNow || lanEp.Length == 0 ? "-" : lanEp) + "|" + (hideNow ? "1" : "0") + "\npad=0123456789abcdef0123456789abcdef";
                pick.SendQuery(sock, Kv.Utf8.GetBytes(text));
                if (lastAns != DateTime.MinValue && (now - lastAns).TotalSeconds > 5) { Status = L.T("大厅服务器没回应", "No answer from the lobby server"); nearSt = "noanswer"; lastAns = DateTime.MinValue; }
                else if (lastAns == DateTime.MinValue && Status == "") Status = L.T("正在连接", "Connecting");
            }
            Punch(now);
            if ((now - sendAt).TotalMilliseconds >= SendMs && tok.Length > 0)
            {
                sendAt = now;
                if (blob.Length > 0)
                    foreach (var p in peers.Values) if (p.Ok) PeerSend(p, WireTag.P + "OD|" + myId + "|" + p.Tok + "\n" + blob);
                SendQueued();
            }
            Forget(now);
            if ((now - pushAt).TotalMilliseconds >= 100) { pushAt = now; Push(gp, nearSt); }
        }

        bool Open()
        {
            var srv = (Server ?? "").Trim();
            if (sock != null && srv == sockFor) return true;
            CloseSock();
            var ep = LobbyServer.Resolve(srv);
            if (ep == null) { Status = L.T("大厅服务器地址解析不了", "Cannot resolve the lobby server"); return false; }
            try
            {
                sock = NetBind.QueryUdp(ep);
                try { sock.Client.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null); } catch (Exception) { }     // 收到 ICMP 不可达别抛
                pick = new ServerPick(ep, sock);
                sockFor = srv;
                tok = ""; myId = 0; lastAns = DateTime.MinValue; Status = ""; beatAt = DateTime.MinValue;
                lanEp = "";
                if (!NetBind.Loopback)
                {
                    var ip = Addr.PrimaryLocal();
                    if (ip != null) lanEp = new IPEndPoint(ip, ((IPEndPoint)sock.Client.LocalEndPoint).Port).ToString();
                }
                return true;
            }
            catch (Exception ex) { sock = null; Status = L.T("开不了端口：", "Cannot open a socket: ") + ex.Message; return false; }
        }

        void PeerSend(Peer p, string text)
        {
            if (p.Ep == null) return;
            var bytes = Kv.Utf8.GetBytes(text);
            if (bytes.Length > 1300) return;
            try { sock.Send(bytes, bytes.Length, p.Ep); } catch (Exception) { }
        }

        static bool SameEp(IPEndPoint a, IPEndPoint b) { return a != null && b != null && a.Port == b.Port && a.Address.Equals(b.Address); }

        // 没通的人：往服务器介绍的公网 / 局域网端点各发一次握手（两边同时发 = 打洞）
        void Punch(DateTime now)
        {
            if (hideNow || tok.Length == 0) return;
            foreach (var p in peers.Values)
            {
                if (p.Ok || p.Hidden || (now - p.HelloAt).TotalMilliseconds < HelloMs) continue;
                if ((now - p.IntroAt).TotalSeconds > ForgetSec) continue;
                p.HelloAt = now;
                var hb = Kv.Utf8.GetBytes(WireTag.P + "OH|" + myId + "|" + p.Tok);
                try { if (p.Pub != null) sock.Send(hb, hb.Length, p.Pub); } catch (Exception) { }
                try { if (p.Lan != null) sock.Send(hb, hb.Length, p.Lan); } catch (Exception) { }
            }
        }

        void SendQueued()
        {
            string io, so;
            lock (qLock) { io = invOut; invOut = null; so = sayOut; sayOut = null; }
            if (io != null)
            {
                var f = io.Split('|');      // 房间号|昵称|编号,…
                int sent = 0;
                if (f.Length >= 3)
                    foreach (var s in f[2].Split(','))
                    {
                        int id; Peer p;
                        if (!int.TryParse(s.Trim(), out id) || !peers.TryGetValue(id, out p) || !p.Ok) continue;
                        PeerSend(p, WireTag.P + "OI|" + myId + "|" + p.Tok + "|" + f[0] + "|" + f[1]);
                        sent++;
                        if (sent >= MaxPeers) break;
                    }
                lock (qLock) invSent = sent;
                NetLog.W("在线模式：发邀请（房间 " + f[0] + "）给 " + sent + " 人");
            }
            if (so != null)
                foreach (var p in peers.Values) if (p.Ok) PeerSend(p, WireTag.P + "OS|" + myId + "|" + p.Tok + "|" + so);
        }

        void Forget(DateTime now)
        {
            List<int> gone = null;
            foreach (var p in peers.Values)
                if ((now - p.IntroAt).TotalSeconds > ForgetSec && (now - p.RxAt).TotalSeconds > ForgetSec)
                    (gone ?? (gone = new List<int>())).Add(p.Id);
            if (gone != null) foreach (var id in gone) peers.Remove(id);
        }

        void Drain(GamePipe gp)
        {
            var oHead = WireTag.P + "O|";
            while (true)
            {
                int avail;
                try { avail = sock.Available; } catch (Exception) { return; }
                if (avail <= 0) return;
                IPEndPoint from = null;
                byte[] buf;
                try { buf = sock.Receive(ref from); } catch (Exception) { return; }
                from = NetBind.Norm(from);
                var text = Kv.Utf8.GetString(buf);
                if (pick.Is(from))
                {
                    pick.Got(from);
                    ServerPacket(text);
                    continue;
                }
                if (text.StartsWith(oHead, StringComparison.Ordinal)) continue;     // 服务器的话只认服务器发的
                PeerPacket(text, from);
            }
        }

        void ServerPacket(string text)
        {
            if (text.StartsWith(WireTag.S + "|OLTOK|"))
            {
                var f = text.Split('|');
                if (f.Length >= 4) { tok = f[2]; int.TryParse(f[3], out myId); }
                lastAns = DateTime.UtcNow;
                beatAt = DateTime.MinValue;     // 拿到口令马上带着报一次
            }
            else if (text.StartsWith(WireTag.P + "O|"))
            {
                var now = DateTime.UtcNow;
                lastAns = now;
                var lines = text.Split('\n');
                for (int i = 1; i < lines.Length && i <= MaxPeers; i++)
                {
                    var f = lines[i].Split('\t');
                    int id;
                    if (f.Length < 5 || !int.TryParse(f[0], out id) || id == myId || f[3].Length < 8) continue;
                    Peer p;
                    if (!peers.TryGetValue(id, out p) || p.Tok != f[3])
                    {
                        p = new Peer { Id = id, Tok = f[3] };     // 新的 / 服务器重启换了口令：从头打洞
                        peers[id] = p;
                    }
                    p.IntroAt = now;
                    p.Hidden = f[4] == "1";
                    var pub = f[1] == "-" ? null : Addr.ParseEp(f[1]);
                    var lan = f[2] == "-" ? null : Addr.ParseEp(f[2]);
                    if (pub != null) p.Pub = NetBind.Norm(pub);
                    if (lan != null) p.Lan = NetBind.Norm(lan);
                }
                nearSt = "ok";
            }
            else if (text.StartsWith(WireTag.S + "|ERR|-|noonline"))
            {
                lastAns = DateTime.UtcNow;
                Status = L.T("这台大厅服务器没开在线模式", "This lobby server has no online mode");
                nearSt = "noonline";
            }
        }

        void PeerPacket(string text, IPEndPoint from)
        {
            if (hideNow || myId == 0) return;
            int nl = text.IndexOf('\n');
            var head = (nl < 0 ? text : text.Substring(0, nl)).Split('|');
            if (head.Length < 3) return;
            var kind = head[0];
            int id;
            Peer p;
            if (!int.TryParse(head[1], out id) || !peers.TryGetValue(id, out p) || p.Tok.Length == 0 || head[2] != p.Tok) return;
            var now = DateTime.UtcNow;
            if (kind == WireTag.P + "OH")
            {
                // 握手：对方从哪个端点来就认哪个（NAT 后的真实端点），回一个，让对方也认我
                bool fresh = !p.Ok || !SameEp(p.Ep, from);
                p.Ep = from; p.Ok = true; p.RxAt = now;
                if (fresh)
                {
                    var hb = Kv.Utf8.GetBytes(WireTag.P + "OH|" + myId + "|" + p.Tok);
                    try { sock.Send(hb, hb.Length, from); } catch (Exception) { }
                    NetLog.W("在线模式：和 #" + id + " 直连通了");
                }
                return;
            }
            if (!p.Ok || !SameEp(p.Ep, from)) return;     // 还没握手 / 换了端点：先握手
            p.RxAt = now;
            if (kind == WireTag.P + "OD")
            {
                if (nl < 0) return;
                p.Blob = Esc(text.Substring(nl + 1));
                p.BlobAt = now;
            }
            else if (kind == WireTag.P + "OI" && head.Length >= 5)
            {
                var room = Esc(head[3]).Trim();
                if (room.Length == 0 || room.Length > 24) return;
                lock (qLock)
                {
                    invIn.RemoveAll(x => x.From == id || (now - x.At).TotalSeconds > InviteKeepSec);
                    invIn.Add(new Inv { From = id, Room = room, Name = Esc(head[4]), At = now });
                    if (invIn.Count > 8) invIn.RemoveAt(0);
                }
                NetLog.W("在线模式：收到邀请（房间 " + room + "）");
            }
            else if (kind == WireTag.P + "OS" && head.Length >= 5)
            {
                int ph;
                if (!int.TryParse(head[3], out ph) || ph < 1 || ph > 64) return;
                lock (qLock)
                {
                    sayIn.Add(new Say { From = id, Id = ph, Name = Esc(head[4]), Seq = ++saySeq });
                    if (sayIn.Count > 8) sayIn.RemoveAt(0);
                }
            }
        }

        // 写给游戏的 ol_in.txt（只在内容变了时换）
        void Push(GamePipe gp, string st)
        {
            if (gp == null) return;
            var now = DateTime.UtcNow;
            var sb = new StringBuilder();
            int i = 0, wait = 0;
            var ids = new List<int>(peers.Keys);
            ids.Sort();
            foreach (var id in ids)
            {
                var p = peers[id];
                if (p.Ok && p.Blob.Length > 0 && (now - p.BlobAt).TotalSeconds <= StaleSec)
                {
                    i++;
                    sb.Append('p').Append(i).Append('=').Append(p.Id).Append('\t').Append(p.Blob).Append('\n');
                }
                else if ((now - p.IntroAt).TotalSeconds <= ForgetSec) wait++;
            }
            Near = i;
            if (st == "ok")
                Status = hideNow ? L.T("隐藏 IP：只能看到桥接好友（还没做）", "Hidden IP: bridge friends only (not yet)")
                       : i > 0 ? string.Format(L.T("附近 {0} 人", "{0} nearby"), i) + (wait > 0 ? string.Format(L.T("，{0} 人连不上", ", {0} unreachable"), wait) : "")
                       : wait > 0 ? string.Format(L.T("附近 {0} 人连不上", "{0} nearby unreachable"), wait) : L.T("在线（附近没人）", "Online (nobody nearby)");
            var head = new StringBuilder();
            head.Append("st=").Append(st).Append('\n').Append("me=").Append(myId).Append('\n').Append("n=").Append(i).Append('\n');
            sb.Insert(0, head.ToString());
            lock (qLock)
            {
                invIn.RemoveAll(x => (now - x.At).TotalSeconds > InviteKeepSec);
                int k = 0;
                foreach (var x in invIn)
                    sb.Append('i').Append(++k).Append('=').Append(x.From).Append('\t').Append(x.Room).Append('\t').Append(x.Name).Append('\t')
                      .Append(((int)(x.At - T0).TotalSeconds).ToString()).Append('\n');
                if (invSent >= 0) sb.Append("inv=").Append(invSent).Append('@').Append(invSeq).Append('\n');
                int j = 0;
                foreach (var x in sayIn)
                    sb.Append('s').Append(++j).Append('=').Append(x.From).Append('\t').Append(x.Id).Append('\t').Append(x.Name).Append('\t').Append(x.Seq).Append('\n');
            }
            var s = sb.ToString();
            if (s == lastIn) return;
            lastIn = s;
            gp.SetDown("ol_in.txt", s);
        }

        void Leave(string why)
        {
            if (!active && sock == null) return;
            active = false;
            if (sock != null && tok.Length > 0) try { pick.SendQuery(sock, Kv.Utf8.GetBytes(WireTag.S + "|OLBYE|" + tok)); } catch (Exception) { }
            CloseSock();
            Near = 0;
            Status = "";
            lock (qLock) { invIn.Clear(); invOut = null; invSent = -1; sayIn.Clear(); sayOut = null; }
            var gp = string.IsNullOrEmpty(Dir) ? null : GamePipe.For(Dir);
            nearSt = "off";
            Push(gp, "off");
            NetLog.W("在线模式：停（" + why + "）");
        }

        void CloseSock()
        {
            if (sock != null) try { sock.Close(); } catch (Exception) { }
            sock = null; pick = null; sockFor = null; tok = ""; myId = 0;
            peers.Clear();
        }
    }
}
