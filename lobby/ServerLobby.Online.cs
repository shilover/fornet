// 在线模式（12-21）：没在房间里时开着"在线模式"，同一张图、离得近、也开着的玩家互相看得到（只显示，不打）。
// 大厅服务器只当介绍人（协议见 fornet/server/fornet-lobby-server.mjs 的"在线模式"段）：每秒报一次"在哪张图、大概在哪"，
// 服务器回附近的人的地址和"这一对的口令"；状态、邀请、快捷短语都由玩家之间直接收发（同一个小端口打洞），服务器不转发。
// 打洞不通 = 互相看不到；开了"隐藏我的 IP"= 服务器不介绍我的地址、我也不去连别人（桥接兜底另做）。
// 不碰房间那套连接 —— 自己一个线程、自己一个小端口，开房 / 进房时游戏那边发 on=0 就停。
//
// 游戏 → 本程序：管道 "U ol_out.txt"，内容 on=<0/1>\narea=<地图>\nx=<米>\ny=<米>\nb=<一行状态>\n（游戏约 5 次 / 秒更新，最新覆盖）
// 本程序 → 游戏：管道的 ol_in.txt，st=<状态>\nme=<我的编号>\nn=<人数>\np<序号>=<编号>\t<状态>\n…（只列直连通了、3 秒内收到过状态的人）
//   + 收到的邀请 i<序号>=<邀请人编号>\t<房间号>\t<昵称>\t<收到时刻（本程序启动后的秒）>（留 600 秒）、inv=<上次邀请发出几个>@<序号>
//   + max=<最多列几个>（服务器定的，游戏照着用）
//   + 收到的快捷短语 s<序号>=<说话人编号>\t<短语编号>\t<昵称>\t<流水号>（留最近 8 条）
// 游戏 → 本程序：命令 olinv（room= / name= / ids=编号,编号,…）= 邀请附近的人进 room 这个房间（只发给直连通了的）
//                命令 olsay（ph=短语编号 / name=）= 大厅快捷短语（只传编号）
// 玩家之间（都带服务器给这一对的口令，口令不对 / 不认识的编号一律丢）：
//   <P>OH|<我的编号>|<口令>              打洞握手（没通时每 0.5 秒往对方公网 / 局域网端点各发一次；通了以后靠状态包保活）
//   <P>OD|<我的编号>|<口令>\n<一行状态>   状态，约 5 次 / 秒
//   <P>OI|<我的编号>|<口令>|<房间号>|<昵称>   邀请
//   <P>OS|<我的编号>|<口令>|<短语编号>|<昵称>  快捷短语
// 桥接兜底（打洞不通先走桥接，桥接也不通就互相看不到；开了隐藏 IP 不碰服务器、只经桥接连好友）：
//   附近模式不在房间里时独占桥接（Bridge.RoomTake / SideRelease：房间要用就当场让出），监听虚拟端口 OnlineVPort（不是房间的 27015）。
//   好友：正在玩同一个游戏的好友，桥接平台账号大的一方去连，小的一方只收；对方没开附近 / 在房间里就连不上，过一会再试。
//   陌生人（不隐藏、打洞 6 秒还没通）：经服务器 OLBR 把自己的桥接平台账号交给对方一次（服务器只转、不记），双方都交过、账号大的去连。
//   桥接上的包：<P>BH|<我的服务器编号或 0>  <P>BD|<地图>|<x 米>|<y 米>\n<一行状态>  <P>BI|<房间号>|<昵称>  <P>BS|<短语编号>|<昵称>
//   桥接来的人只在同一张图、radius 米内（服务器定的，没说过按 150）才列给游戏；和直连通了的同一个人（服务器编号一样）只列直连那份。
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
        public const int ForgetSec = 6;         // 服务器还在回话、名单里却这么久没有他（走远 / 换图 / 关了）就忘掉；服务器没回话时改看多久没收到他的包
        public const int HardPeers = 32;        // 本机最多认几个（报给服务器；实际几个由服务器定）
        public const int OnlineVPort = 27090;   // 附近模式的桥接虚拟端口（房间用 27015 起；自检用 27099）
        public const int PunchGiveUpSec = 6;    // 打洞这么久还没通就试桥接
        public const int BridgeIdBase = 1500000000;     // 桥接来的人给游戏的编号从这里起（服务器编号不会到这么大）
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
        int nearMax = 8, radius = 150;          // 最多列几个、多远以内：服务器回话里带；旧服务器不带 / 隐藏 IP 不问服务器时用这两个默认
        DateTime listAt = DateTime.MinValue;     // 服务器最近一次回附近名单
        string nearSt = "off", blob = "";

        class Peer
        {
            public int Id;
            public string Tok = "";
            public IPEndPoint Pub, Lan, Ep;    // 服务器介绍的公网 / 局域网端点；Ep = 真正通了的那个
            public bool Hidden, Ok;
            public DateTime IntroAt, FirstAt = DateTime.UtcNow, RxAt = DateTime.MinValue, HelloAt = DateTime.MinValue, BlobAt = DateTime.MinValue;
            public string Blob = "";
        }
        readonly Dictionary<int, Peer> peers = new Dictionary<int, Peer>();

        // ---- 桥接
        class BPeer
        {
            public ulong Sid;
            public uint H;
            public bool Conn, Out;
            public int Show, Oid;                 // 给游戏的编号；对方的服务器编号（BH 报的）
            public string Area = "", Blob = "";
            public int X, Y;
            public DateTime At = DateTime.UtcNow, BlobAt = DateTime.MinValue;
        }
        readonly object bLock = new object();
        bool bOwned;
        uint bListen;
        readonly Dictionary<uint, BPeer> bByH = new Dictionary<uint, BPeer>();
        readonly Dictionary<ulong, int> bShow = new Dictionary<ulong, int>();      // 平台账号 → 给游戏的编号（这次启动内固定）
        readonly Dictionary<ulong, DateTime> bTried = new Dictionary<ulong, DateTime>();
        readonly Dictionary<ulong, int> bExpect = new Dictionary<ulong, int>();    // 经服务器交换过账号的陌生人 → 他的服务器编号
        readonly Dictionary<int, DateTime> brAsked = new Dictionary<int, DateTime>();
        HashSet<ulong> friendSet = new HashSet<ulong>();
        List<ulong> friendList = new List<ulong>();
        DateTime friendsAt = DateTime.MinValue;
        string myArea = "";
        int myX, myY;
        bool inRoomNow;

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
        public const int InviteKeepSec = 600;     // 收到的邀请留 600 秒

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
            active = true;
            hideNow = MpMesh.HideIpPref;
            var now = DateTime.UtcNow;
            string area, x, y, b;
            want.TryGetValue("area", out area); want.TryGetValue("x", out x); want.TryGetValue("y", out y); want.TryGetValue("b", out b);
            blob = Esc(b ?? "");
            if (Kv.Utf8.GetByteCount(blob) > 1100) blob = "";
            inRoomNow = blob.Contains(";r=1");
            int ix, iy;
            bool okX = int.TryParse(x, out ix), okY = int.TryParse(y, out iy);
            bool posOk = !string.IsNullOrEmpty(area) && okX && okY;
            myArea = Esc(area ?? ""); myX = ix; myY = iy;
            BridgeStep(now);
            if (hideNow)
            {
                // 隐藏 IP：不和服务器说话、不直连任何人，只经桥接连好友
                if (sock != null) { try { if (tok.Length > 0) pick.SendQuery(sock, Kv.Utf8.GetBytes(WireTag.S + "|OLBYE|" + tok)); } catch (Exception) { } CloseSock(); }
                nearSt = "ok";
                if ((now - sendAt).TotalMilliseconds >= SendMs) { sendAt = now; BridgeSend(); SendQueued(); }
                if ((now - pushAt).TotalMilliseconds >= 100) { pushAt = now; Push(gp, nearSt); }
                return;
            }
            if (!Open()) { if ((now - pushAt).TotalMilliseconds >= 100) { pushAt = now; Push(gp, nearSt); } return; }
            Drain(gp);
            if (posOk && (now - beatAt).TotalMilliseconds >= BeatMs)
            {
                beatAt = now;
                var text = WireTag.S + "|OL|" + (tok.Length > 0 ? tok : "-") + "|" + Esc(area) + "|" + ix + "|" + iy + "|"
                         + (hideNow || lanEp.Length == 0 ? "-" : lanEp) + "|" + (hideNow ? "1" : "0") + "|" + HardPeers + "\npad=0123456789abcdef0123456789abcdef";
                pick.SendQuery(sock, Kv.Utf8.GetBytes(text));
                if (lastAns != DateTime.MinValue && (now - lastAns).TotalSeconds > 5) { Status = L.T("大厅服务器无响应", "No answer from the lobby server"); nearSt = "noanswer"; lastAns = DateTime.MinValue; }
                else if (lastAns == DateTime.MinValue && Status == "") Status = L.T("正在连接", "Connecting");
            }
            Punch(now);
            AskBridge(now);
            if ((now - sendAt).TotalMilliseconds >= SendMs)
            {
                sendAt = now;
                if (blob.Length > 0 && tok.Length > 0)
                    foreach (var p in peers.Values) if (p.Ok) PeerSend(p, WireTag.P + "OD|" + myId + "|" + p.Tok + "\n" + blob);
                BridgeSend();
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
            if (ep == null) { Status = L.T("大厅服务器地址解析失败", "Cannot resolve the lobby server"); return false; }
            try
            {
                sock = NetBind.QueryUdp(ep);
                try { sock.Client.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null); } catch (Exception) { }     // 收到 ICMP 不可达别抛
                pick = new ServerPick(ep, sock);
                sockFor = srv;
                tok = ""; myId = 0; lastAns = DateTime.MinValue; Status = ""; beatAt = DateTime.MinValue;
                nearMax = 8; radius = 150;
                lanEp = "";
                if (!NetBind.Loopback)
                {
                    var ip = Addr.PrimaryLocal();
                    if (ip != null) lanEp = new IPEndPoint(ip, ((IPEndPoint)sock.Client.LocalEndPoint).Port).ToString();
                }
                return true;
            }
            catch (Exception ex) { sock = null; Status = L.T("端口开启失败：", "Cannot open a socket: ") + ex.Message; return false; }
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
                        if (!int.TryParse(s.Trim(), out id)) continue;
                        if (peers.TryGetValue(id, out p) && p.Ok) PeerSend(p, WireTag.P + "OI|" + myId + "|" + p.Tok + "|" + f[0] + "|" + f[1]);
                        else if (!BridgeSendTo(id, WireTag.P + "BI|" + f[0] + "|" + f[1])) continue;
                        sent++;
                        if (sent >= HardPeers) break;
                    }
                lock (qLock) invSent = sent;
                NetLog.W("在线模式：发邀请（房间 " + f[0] + "）给 " + sent + " 人");
            }
            if (so != null)
            {
                foreach (var p in peers.Values) if (p.Ok) PeerSend(p, WireTag.P + "OS|" + myId + "|" + p.Tok + "|" + so);
                BridgeSendAll(WireTag.P + "BS|" + so);
            }
        }

        void Forget(DateTime now)
        {
            List<int> gone = null;
            foreach (var p in peers.Values)
                // 不能只看"收不到他的包"：直连后两边一直互发，走开了也收得到
                if ((listAt - p.IntroAt).TotalSeconds > ForgetSec
                    || ((now - p.IntroAt).TotalSeconds > ForgetSec && (now - p.RxAt).TotalSeconds > ForgetSec))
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
                var h = lines[0].Split('|');     // 人数上限 / 半径由服务器定；人多时分几包来，逐包合并
                int hv;
                if (h.Length >= 5)
                {
                    if (int.TryParse(h[3], out hv)) nearMax = Math.Max(1, Math.Min(HardPeers, hv));
                    if (int.TryParse(h[4], out hv)) radius = Math.Max(10, Math.Min(100000, hv));
                }
                for (int i = 1; i < lines.Length && i <= HardPeers; i++)
                {
                    var f = lines[i].Split('\t');
                    int id;
                    if (f.Length < 5 || !int.TryParse(f[0], out id) || id == myId || f[3].Length < 8) continue;
                    Peer p;
                    if (!peers.TryGetValue(id, out p) || p.Tok != f[3])
                    {
                        if (p == null && peers.Count >= HardPeers * 2) continue;     // 走开的人还要留几秒，所以放宽一倍；再多就是服务器乱发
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
                listAt = now;
                nearSt = "ok";
            }
            else if (text.StartsWith(WireTag.P + "OB|"))
            {
                // 打洞不通的陌生人经服务器交来的桥接平台账号：记下（只这次启动内），账号大的一方去连
                var f = text.Split('|');
                int fromId; ulong sid;
                if (f.Length >= 3 && int.TryParse(f[1], out fromId) && ulong.TryParse(f[2], out sid) && sid != 0 && peers.ContainsKey(fromId))
                    lock (bLock) { bExpect[sid] = fromId; }
            }
            else if (text.StartsWith(WireTag.S + "|ERR|-|noonline"))
            {
                lastAns = DateTime.UtcNow;
                Status = L.T("此大厅服务器未开启「附近」", "This lobby server has no online mode");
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
            if (!p.Ok && kind == WireTag.P + "OD")
            {
                // 我这边忘过他（走开又回来）、他那边还留着我：他不会再回握手，口令对得上的状态包就算通了
                p.Ep = from; p.Ok = true;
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
            var viaBridge = new HashSet<int>();
            var bl = new List<BPeer>();
            lock (bLock)
                foreach (var bp in bByH.Values)
                {
                    if (!bp.Conn || bp.Blob.Length == 0 || (now - bp.BlobAt).TotalSeconds > StaleSec) continue;
                    if (bp.Area != myArea || (long)(bp.X - myX) * (bp.X - myX) + (long)(bp.Y - myY) * (bp.Y - myY) > (long)radius * radius) continue;
                    bl.Add(bp);
                }
            foreach (var id in ids)
            {
                var p = peers[id];
                if (p.Ok && p.Blob.Length > 0 && (now - p.BlobAt).TotalSeconds <= StaleSec)
                {
                    i++;
                    sb.Append('p').Append(i).Append('=').Append(p.Id).Append('\t').Append(p.Blob).Append('\n');
                }
                else if ((now - p.IntroAt).TotalSeconds <= ForgetSec)
                {
                    bool covered = false;
                    foreach (var bp in bl) if (bp.Oid == p.Id) covered = true;
                    if (!covered) wait++;
                }
            }
            foreach (var bp in bl)
            {
                if (bp.Oid != 0) { Peer dp; if (peers.TryGetValue(bp.Oid, out dp) && dp.Ok && (now - dp.BlobAt).TotalSeconds <= StaleSec) continue; }     // 直连也通了：只列直连那份
                i++;
                sb.Append('p').Append(i).Append('=').Append(bp.Show).Append('\t').Append(bp.Blob).Append('\n');
            }
            Near = i;
            if (st == "ok")
                Status = hideNow ? (bOwned ? string.Format(L.T("隐藏 IP：只连桥接好友，附近 {0} 人", "Hidden IP: bridge friends only, {0} nearby"), i)
                                           : L.T("隐藏 IP：只连桥接好友（桥接现在用不了）", "Hidden IP: bridge friends only (bridge unavailable now)"))
                       : i > 0 ? string.Format(L.T("附近 {0} 人", "{0} nearby"), i) + (wait > 0 ? string.Format(L.T("，{0} 人连不上", ", {0} unreachable"), wait) : "")
                       : wait > 0 ? string.Format(L.T("附近 {0} 人连不上", "{0} nearby unreachable"), wait) : L.T("在线（附近没人）", "Online (nobody nearby)");
            var head = new StringBuilder();
            head.Append("st=").Append(st).Append('\n').Append("me=").Append(myId).Append('\n').Append("n=").Append(i).Append('\n')
                .Append("max=").Append(nearMax).Append('\n');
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
            ReleaseBridge("附近模式停了");
            Near = 0;
            Status = "";
            lock (qLock) { invIn.Clear(); invOut = null; invSent = -1; sayIn.Clear(); sayOut = null; }
            var gp = string.IsNullOrEmpty(Dir) ? null : GamePipe.For(Dir);
            nearSt = "off";
            Push(gp, "off");
            NetLog.W("在线模式：停（" + why + "）");
        }

        // ---------------------------------------------------------------- 桥接
        DateTime bInitAt = DateTime.MinValue;
        bool BridgeWanted()
        {
            if (inRoomNow || Bridge.RoomHold != 0 || !(Consent.All || Consent.Has("bridge_match")) || !Bridge.Available) return false;
            if (!Bridge.Ready && (DateTime.UtcNow - bInitAt).TotalSeconds >= 10) { bInitAt = DateTime.UtcNow; Bridge.Init(); }     // 桥是用到才连（同房间）
            return Bridge.Ready && Bridge.MyId != 0;
        }

        void BridgeStep(DateTime now)
        {
            if (!BridgeWanted()) { if (bOwned) ReleaseBridge(inRoomNow ? "进了房间" : "桥接现在用不了 / 房间要用"); return; }
            lock (bLock)
            {
                if (!bOwned)
                {
                    if (Bridge.RoomHold != 0) return;
                    Bridge.SideRelease = ReleaseBridge;
                    Bridge.OnConnStatus = OnBStatus;
                    lock (Bridge.Data) Bridge.Data.Clear();
                    bListen = Bridge.Listen(OnlineVPort);
                    Bridge.SetHosting(false);      // 桥开监听时会把富状态写成"在开房"，附近模式不算开房
                    bOwned = true;
                    NetLog.W("在线模式：拿到桥接（监听虚拟端口 " + OnlineVPort + (bListen != 0 ? "）" : "，监听失败，只能去连别人）"));
                }
            }
            // 连接状态 → OnBStatus、收包：都在 bLock 里做，房间这时 RoomTake 会等这一轮做完再拿走（不会抢到房间的包）
            lock (bLock)
            {
                if (!bOwned) return;
                Bridge.Pump();
                BridgeDrain(now);
            }
            // 好友：5 秒刷一次正在玩同一个游戏的好友；账号大的一方去连，没连上 10 秒后再试
            if ((now - friendsAt).TotalSeconds >= 5)
            {
                friendsAt = now;
                var fl = Bridge.FriendsInGame();
                var set = new HashSet<ulong>(); var list = new List<ulong>();
                foreach (var f in fl) { ulong id; if (ulong.TryParse(f[0], out id) && id != 0 && f[2] != "1") { set.Add(id); list.Add(id); } }     // 在开房的好友不连（他的桥接给房间用）
                lock (bLock) { friendSet = set; friendList = list; }
            }
            var want = new List<ulong>();
            lock (bLock)
            {
                foreach (var id in friendList) want.Add(id);
                if (!hideNow) foreach (var id in bExpect.Keys) if (!want.Contains(id)) want.Add(id);
            }
            foreach (var sid in want)
            {
                if (sid == Bridge.MyId || Bridge.MyId < sid) continue;      // 账号小的一方只收
                bool have = false;
                lock (bLock) foreach (var bp in bByH.Values) if (bp.Sid == sid) have = true;
                DateTime t;
                if (have || (bTried.TryGetValue(sid, out t) && (now - t).TotalSeconds < 10)) continue;
                bTried[sid] = now;
                uint h = Bridge.ConnectP2P(sid, OnlineVPort);
                if (h == 0) continue;
                lock (bLock) bByH[h] = new BPeer { Sid = sid, H = h, Out = true, Show = ShowId(sid) };
            }
        }

        int ShowId(ulong sid)
        {
            int v;
            lock (bLock) { if (!bShow.TryGetValue(sid, out v)) { v = BridgeIdBase + bShow.Count + 1; bShow[sid] = v; } }
            return v;
        }

        void OnBStatus(uint h, int st, ulong who)
        {
            BPeer bp;
            lock (bLock) bByH.TryGetValue(h, out bp);
            if (bp == null)
            {
                if (st != Bridge.StConnecting) return;
                bool ok;
                lock (bLock) ok = bOwned && (friendSet.Contains(who) || (!hideNow && bExpect.ContainsKey(who)));
                if (!ok) { Bridge.Close(h, false); return; }      // 只收好友 / 经服务器交换过账号的人
                if (!Bridge.Accept(h)) { Bridge.Close(h, false); return; }
                lock (bLock) bByH[h] = new BPeer { Sid = who, H = h, Show = ShowId(who) };
                return;
            }
            if (st == Bridge.StConnected && !bp.Conn)
            {
                bp.Conn = true;
                Bridge.SendTo(h, Kv.Utf8.GetBytes(WireTag.P + "BH|" + myId), 1);
                NetLog.W("在线模式：和桥接对方 " + bp.Show + " 连通了");
            }
            else if (st == Bridge.StClosedByPeer || st == Bridge.StProblem || st < 0)
            {
                lock (bLock) bByH.Remove(h);
                Bridge.Close(h, false);
            }
        }

        void BridgeDrain(DateTime now)
        {
            while (true)
            {
                KeyValuePair<uint, byte[]> m;
                lock (Bridge.Data) { if (Bridge.Data.Count == 0) break; m = Bridge.Data.Dequeue(); }
                BPeer bp;
                lock (bLock) bByH.TryGetValue(m.Key, out bp);
                if (bp == null) continue;
                if (!bp.Conn) bp.Conn = true;
                var text = Kv.Utf8.GetString(m.Value);
                int nl = text.IndexOf('\n');
                var head = (nl < 0 ? text : text.Substring(0, nl)).Split('|');
                var kind = head[0];
                if (kind == WireTag.P + "BH" && head.Length >= 2) { int o; if (int.TryParse(head[1], out o)) bp.Oid = o; }
                else if (kind == WireTag.P + "BD" && head.Length >= 4 && nl > 0)
                {
                    int bx, by;
                    if (!int.TryParse(head[2], out bx) || !int.TryParse(head[3], out by)) continue;
                    bp.Area = Esc(head[1]); bp.X = bx; bp.Y = by;
                    bp.Blob = Esc(text.Substring(nl + 1)); bp.BlobAt = now;
                }
                else if (kind == WireTag.P + "BI" && head.Length >= 3)
                {
                    var room = Esc(head[1]).Trim();
                    if (room.Length == 0 || room.Length > 24) continue;
                    lock (qLock)
                    {
                        invIn.RemoveAll(x => x.From == bp.Show || (now - x.At).TotalSeconds > InviteKeepSec);
                        invIn.Add(new Inv { From = bp.Show, Room = room, Name = Esc(head[2]), At = now });
                        if (invIn.Count > 8) invIn.RemoveAt(0);
                    }
                    NetLog.W("在线模式：经桥接收到邀请（房间 " + room + "）");
                }
                else if (kind == WireTag.P + "BS" && head.Length >= 3)
                {
                    int ph;
                    if (!int.TryParse(head[1], out ph) || ph < 1 || ph > 64) continue;
                    lock (qLock)
                    {
                        sayIn.Add(new Say { From = bp.Show, Id = ph, Name = Esc(head[2]), Seq = ++saySeq });
                        if (sayIn.Count > 8) sayIn.RemoveAt(0);
                    }
                }
            }
        }

        void BridgeSend()
        {
            if (!bOwned || blob.Length == 0 || myArea.Length == 0) return;
            BridgeSendAll(WireTag.P + "BD|" + myArea + "|" + myX + "|" + myY + "\n" + blob);
        }

        void BridgeSendAll(string text)
        {
            if (!bOwned) return;
            var bytes = Kv.Utf8.GetBytes(text);
            if (bytes.Length > 1200) return;
            List<uint> hs = new List<uint>();
            lock (bLock) foreach (var bp in bByH.Values) if (bp.Conn) hs.Add(bp.H);
            foreach (var h in hs) Bridge.SendTo(h, bytes, 1);
        }

        bool BridgeSendTo(int show, string text)
        {
            if (!bOwned) return false;
            uint h = 0;
            lock (bLock) foreach (var bp in bByH.Values) if (bp.Conn && bp.Show == show) h = bp.H;
            if (h == 0) return false;
            Bridge.SendTo(h, Kv.Utf8.GetBytes(text), 1);
            return true;
        }

        // 打洞 PunchGiveUpSec 秒还没通的陌生人（不隐藏、对方也不隐藏）：经服务器把自己的桥接平台账号交给他一次（20 秒内不重复）
        void AskBridge(DateTime now)
        {
            if (!bOwned || hideNow || tok.Length == 0 || Bridge.MyId == 0) return;
            foreach (var p in peers.Values)
            {
                if (p.Ok || p.Hidden || (now - p.IntroAt).TotalSeconds > 2 || (now - p.FirstAt).TotalSeconds < PunchGiveUpSec) continue;
                DateTime t;
                if (brAsked.TryGetValue(p.Id, out t) && (now - t).TotalSeconds < 20) continue;
                brAsked[p.Id] = now;
                pick.SendQuery(sock, Kv.Utf8.GetBytes(WireTag.S + "|OLBR|" + tok + "|" + p.Id + "|" + Bridge.MyId));
                NetLog.W("在线模式：和 #" + p.Id + " 打洞没通，经服务器交换桥接账号");
            }
        }

        // 让出桥接：关连接、关监听、清收包队列（房间要用 / 附近模式停了 / 进了房间）。Bridge.RoomTake 会在别的线程同步调这里
        void ReleaseBridge(string why)
        {
            lock (bLock)
            {
                if (!bOwned) return;
                bOwned = false;
                if (Bridge.SideRelease == (Action<string>)ReleaseBridge) Bridge.SideRelease = null;
                Bridge.OnConnStatus = delegate { };
                foreach (var h in bByH.Keys) try { Bridge.Close(h, false); } catch (Exception) { }
                bByH.Clear();
                bTried.Clear();
                if (bListen != 0) { try { Bridge.Unlisten(); } catch (Exception) { } bListen = 0; }
                lock (Bridge.Data) Bridge.Data.Clear();
            }
            NetLog.W("在线模式：让出桥接（" + why + "）");
        }

        void CloseSock()
        {
            if (sock != null) try { sock.Close(); } catch (Exception) { }
            sock = null; pick = null; sockFor = null; tok = ""; myId = 0;
            peers.Clear();
        }
    }
}
