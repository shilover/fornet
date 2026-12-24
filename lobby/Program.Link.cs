// Program.cs 拆出来的部分（拆分大文件，docs/SPLIT_FILES.md）：代码原样搬过来，没改。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Windows.Forms;   // AOT 版（fornet_lobby.dll）里是 Headless.cs 的无界面替身

namespace ForNet
{

    // 一个 UDP 端点：收包只要比上一个新的序号，排队写进 state_remote.txt（RemoteOut）
    class Link : ITransport, ISpecSink, IQueueHost, IRelayHost, IPeerTableHost, IMpLink
    {
        public readonly UdpClient Udp;
        readonly PeerTable peers = new PeerTable();
        public PeerTable Peers { get { return peers; } }
        public IPEndPoint Peer { get { return peers.GetPeer<IPEndPoint>(); } set { peers.SetPeer(value, PeerRoute.Direct); } }
        bool lockFirst;
        bool v6AliasLogged;     // "主机回包换了同网段 IPv6 地址"只记一次
        readonly RemoteOut outq;
        public long Tx, Rx, Stale, Gap;
        public double DelaySum, DelayMax;
        public long DelayN;
        public Action<string> Log = delegate { };
        public bool Diag;      // 写 net\net_conn.log（局域网 / 输入 IP 直连；AI 对战的回环不写）
        // 观战（第 2 步）。主机：握手带 spec=1 的地址记成观战者（不占对战位、不锁定），Session 把两路状态包转给它们；
        // OnPeerState = 收到对手的一个状态包（Session 加 src=c 转发）。观战者：SpecMode = 收主机转来的两路包（src=h / src=c），
        // 两路各有自己的序号，按来源分别去重
        public const int MaxSpec = 4;
        public const double SpecLost = 6.0;
        public Action<string> OnPeerState { get; set; }
        public Action<string> OnRole { get; set; }   // 观战者 / 对手：主机发来 4NROLE（轮到你上场 / 你下场观战）
        public Action<string, bool> OnRoleEx { get; set; }
        public Action<PeerRow, string> OnDeliverPeerEvent;
        public volatile int QPos, QLen;       // 观战者：主机发来的 4NQ（排第几、一共几个）
        int ISpecSink.QPos { get { return QPos; } }
        int ISpecSink.QLen { get { return QLen; } }
        List<object> IQueueHost.QueueOrder() { return peers.QueueOrderObj(); }
        public bool CanPromote { get { return peers.CanPromote; } }
        bool IQueueHost.CanPromote { get { return CanPromote; } }
        object IQueueHost.PromoteHead() { return PromoteHead(); }
        object IQueueHost.DemotePeer() { return DemotePeer(); }
        void IQueueHost.SendTo(object who, byte[] b) { SendTo(who as IPEndPoint, b); }
        bool IQueueHost.HasPeer { get { return peers.HasPeer; } }
        bool specMode;
        public bool SpecMode { get { return specMode; } set { specMode = value; peers.ClearSrcSeq(); } }
        public long SpecTx, SrcH, SrcC, SpecRefused;

        internal static bool IsSpecHello(string s)
        {
            return s.StartsWith(WireTag.P + "HELLO", StringComparison.Ordinal) && s.Contains("\nspec=1");
        }

        // ---- 多人混战（②a）。主机：握手带 mp=1 的地址记成玩家，编号 2..MpCfg.Max（主机自己是 1），
        // 收到的状态包加 src=<编号> 交给自己的游戏、并经 OnMpState 让 Session 转给其他玩家；每 2 秒给每位玩家发 4NMP（你的编号 / 人数）。
        // 客机：MpMode = 收主机发来的多路包（src=<编号>，按来源分别去重），4NMP 里拿到自己的编号
        public Action<int, string> OnMpState { get; set; }
        public volatile bool MpMode;             // 客机：按多人加入
        public volatile bool InMatch;            // 主机：正在多人对局中（倒计时 / 交手），拒绝新人加入
        public volatile string DeniedMsg;
        internal static string ParseDeniedMsg(string s)
        {
            if (s != null && s.IndexOf("pidpolicy", StringComparison.Ordinal) >= 0) return L.T("等待房主更新编号策略，请稍后重试", "Waiting for the host's new player ID policy; retry shortly");
            if (s != null && s.IndexOf("pidexhausted", StringComparison.Ordinal) >= 0) return L.T("本轮房间编号已耗尽，请重建房间", "Room player IDs exhausted; recreate the room");
            if (s != null && s.IndexOf("inmatch", StringComparison.Ordinal) >= 0) return L.T("对局进行中，请于本局结束后加入", "Match in progress, join after it ends");
            if (s != null && s.IndexOf("|full", StringComparison.Ordinal) >= 0) return L.T("房间已满", "Room is full");
            return L.T("房间暂不可加入", "Room cannot be joined right now");
        }
        public volatile int MyPid;               // 客机：主机给的编号（0 = 还没收到）
        public volatile int MpSeen;              // 客机：主机说房间里现在几个人
        public volatile string MpRoster = "";    // 客机：主机发来的名单（编号:昵称,…，不含主机自己）
        public long MpRx, MpTx, MpRefused;

        // ---- M3：多人混战全互连（lobby/MeshMp.cs）。房主介绍每一对玩家；状态包直连 / 经第三人中转，
        // 游戏收到的仍然是带 src=<编号> 的包。旧版联机程序没有这一层，照旧走 MpTx 星形转发。
        MpMesh mesh;
        public MpMesh Mesh { get { return mesh; } }
        public bool MpJoinMode { get { return MpMode; } }
        int IMpLink.MyPid { get { return mesh != null && mesh.MyPid > 0 ? mesh.MyPid : MyPid; } }
        int IMpLink.MpSeen { get { return mesh != null && mesh.MpSeen > 0 ? mesh.MpSeen : MpSeen; } }
        string IMpLink.MpRoster { get { return mesh != null && !string.IsNullOrEmpty(mesh.MpRoster) ? mesh.MpRoster : MpRoster; } }
        public string LocalAddrForHost(int hostPid)
        {
            if (mesh != null && hostPid == mesh.MyPid) return LocalAddrFor(null);
            if (mesh != null)
            {
                var p = mesh.Get(hostPid);
                if (p != null)
                {
                    if (p.Handle != null) return p.Handle.ToString();
                    return !string.IsNullOrEmpty(p.Addr) ? p.Addr : p.LanAddr;
                }
            }
            return PeerStr;
        }
        public string MpStatsLines()
        {
            return mesh != null ? "\nmpmesh=" + mesh.StatsLine() + "\nmptx=" + mesh.MpTx + "\nmprx=" + mesh.MpRx + "\nmpdual=" + mesh.MpDual
                + "\nmpfwd=" + mesh.MpFwd + "\nmpdup=" + mesh.MpDup + "\nmpdz=" + mesh.DzStat + "\nmpprobe=" + mesh.ProbeStats() : "";     // mpdz=<在省流 1/0>:<实发字节>/<原样字节>:<拼回包数>:<拼不回丢掉>

        }
        int meshGot;

        // ---- M4：局域网 / 输入 IP 的 1v1 解说模式直连（M2 的桥接平台那条路的 UDP 版）。
        // 房主给两位选手发 4N 介绍（对方地址 + 一次性口令），两人同时互发 4NHELLO 打洞；
        // 状态包照旧发给房主（观战 / 兜底），同时给对面直连发一份，seq 相同，接收端按 seq 只收一份。
        IPEndPoint specMeshPeer;
        string specMeshToken = "";
        bool specMeshMatchHost;
        volatile bool specMeshUp;
        DateTime specMeshHelloAt = DateTime.MinValue;
        DateTime specMeshRxAt = DateTime.MinValue;
        SpecDelta specMeshDz;
        string specMeshDzKey = "";
        public long SpecMeshRx, SpecMeshTx;
        public bool SpecMeshPresent { get { return specMeshPeer != null && specMeshToken.Length > 0; } }
        public bool SpecMeshUp { get { return specMeshUp; } }
        public void MeshIntro(IPEndPoint ep, string token, bool matchhost)
        {
            if (ep == null) return;
            bool changed = specMeshPeer == null || !specMeshPeer.Equals(ep) || specMeshToken != (token ?? "");
            specMeshPeer = ep;
            specMeshToken = token ?? "";
            specMeshMatchHost = matchhost;
            specMeshDzKey = "m" + (matchhost ? "1" : "2") + "x" + LocalPort;
            if (changed)
            {
                specMeshUp = false;
                specMeshHelloAt = DateTime.MinValue;
                specMeshRxAt = DateTime.MinValue;
                specMeshDz = new SpecDelta();
                Log(L.T("解说直连：介绍对端 ", "Direct: introduced peer ") + ep + (matchhost ? L.T("（我是对局主机）", " (I am the match host)") : ""));
            }
        }
        public void MeshTick(DateTime now)
        {
            if (specMeshPeer == null || specMeshToken.Length == 0) return;
            if ((now - specMeshHelloAt).TotalSeconds >= (specMeshUp ? 1.0 : 0.5))
            {
                bool first = specMeshHelloAt == DateTime.MinValue;
                specMeshHelloAt = now;
                try
                {
                    var b = wire.Seal(WireTag.P + "MESHHELLO\ntoken=" + specMeshToken + "\nmh=" + (specMeshMatchHost ? "1" : "0") + "\n");
                    Udp.Send(b, b.Length, specMeshPeer);
                }
                catch (Exception) { }
                if (first) Log(L.T("解说直连：向 ", "Direct: sending hello to ") + specMeshPeer + L.T(" 发握手", ""));
            }
            if (specMeshUp && (now - specMeshRxAt).TotalSeconds > 2.5)
            {
                specMeshUp = false;
                Log(L.T("解说直连：2.5 秒没收到对端，先走房主中转（后台继续试直连）", "Direct: no packets for 2.5 s, using host relay (still retrying)"));
            }
        }
        // 直连收到的包：握手 / 状态包。状态包和房主中转来的共用 seq 去重，谁先到用谁。
        public bool MeshPacket(IPEndPoint from, string s)
        {
            if (specMeshPeer == null || !from.Equals(specMeshPeer)) return false;
            if (s.StartsWith(WireTag.P + "MESHHELLO", StringComparison.Ordinal))
            {
                string tok = "";
                string v;
                if (Kv.Parse(s).TryGetValue("token", out v)) tok = v;
                if (specMeshToken.Length > 0 && tok == specMeshToken)
                {
                    bool was = specMeshUp;
                    specMeshUp = true;
                    specMeshRxAt = DateTime.UtcNow;
                    if (!was) Log(L.T("解说直连：打通 ", "Direct link up ") + from);
                }
                return true;
            }
            if (s.StartsWith(WireTag.P, StringComparison.Ordinal)) return true;      // 别的控制包不走这条边
            if (s.IndexOf("seq=", StringComparison.Ordinal) < 0) return true;
            string sv;
            int seq, gap;
            var d = Kv.Parse(s);
            if (!d.TryGetValue("seq", out sv) || !int.TryParse(sv, out seq)) return true;
            specMeshUp = true;
            specMeshRxAt = DateTime.UtcNow;
            if (!peers.TakePeerSeq(seq, out gap)) return true;     // 房主中转的那份已经先到了
            Gap += gap;
            SpecMeshRx++;
            wire.DzSeenText(s);
            if (!NoOut) outq.Push(s);
            return true;
        }
        // 给直连对面发一份本机状态（独立省流编码；seq 原样保留，和经房主的那份可以互相去重）
        public void MeshSendState(string body)
        {
            if (!specMeshUp || specMeshPeer == null || specMeshToken.Length == 0 || body == null) return;
            string full = body + "dzv=1\ndzk=" + specMeshDzKey + "\n";
            if (specMeshDz == null) specMeshDz = new SpecDelta();
            var enc = specMeshDz.Encode(full, 1, DateTime.UtcNow);
            if (enc.IndexOf("dz=1\n", StringComparison.Ordinal) >= 0) enc += "dzk=" + specMeshDzKey + "\n";
            try
            {
                var b = wire.Seal(enc);
                Udp.Send(b, b.Length, specMeshPeer);
                SpecMeshTx++;
            }
            catch (Exception) { }
        }
        // 房主：把两位选手互相介绍给对方（addr = 房主看到的对方地址；token = 这一对的一次性口令）
        public void SendMeshIntro(IPEndPoint to, IPEndPoint peer, string token, bool matchhost)
        {
            if (to == null || peer == null) return;
            try
            {
                var b = wire.Seal(WireTag.P + "MESH\npeer=" + peer + "\nmatchhost=" + (matchhost ? "1" : "0") + "\ntoken=" + token + "\n");
                Udp.Send(b, b.Length, to);
            }
            catch (Exception) { }
        }
        public void EnableMpMesh(bool host)
        {
            if (mesh != null) return;
            mesh = new MpMesh();
            mesh.IsHost = host;
            mesh.MyPid = host ? 1 : 0;
            mesh.MpMax = MpCfg.Max;
            mesh.Seal = b => wire.Seal(b);
            mesh.Verify = b => wire.Verify(b, 0, b.Length, null);
            mesh.SendRaw = delegate(object h, byte[] b)
            {
                var ep = h as IPEndPoint;
                if (ep != null) { try { Udp.Send(b, b.Length, ep); } catch (Exception) { } }
            };
            mesh.Deliver = delegate(string tagged) { outq.Push(tagged); };
            mesh.EnsureHandle = delegate(int pid, string addr, ulong sid)
            {
                if (string.IsNullOrEmpty(addr)) return null;
                return Addr.ParseEp(addr);     // "ip:端口" 和 "[v6]:端口" 都认
            };
            mesh.Dedupe = delegate(string src, int seq)
            {
                int g;
                return peers.TakeSrcSeq(src, seq, out g);
            };
            mesh.Log = m => Log(m);
            mesh.Enabled = true;
            mesh.OnRosterUpdated = delegate(int pid, int seen, string roster)
            {
                MyPid = pid;
                MpSeen = seen;
                MpRoster = roster;
            };
            if (!host) { MpMode = true; mesh.AddIntro(1, PeerStr, 0UL, "", Peer); mesh.HostAddr = PeerStr; }
        }

        // 房主告诉玩家"到我这台机器走哪个地址"：用临时 socket 问路由，不真发包。回环测试固定 127.0.0.1
        string LocalAddrFor(IPEndPoint peer)
        {
            int port = LocalPort;
            bool v6 = peer != null && peer.AddressFamily == AddressFamily.InterNetworkV6;     // 按对方的地址族问路由
            if (NetBind.Loopback) return new IPEndPoint(v6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, port).ToString();
            if (peer == null)
            {
                var a = NetBind.Addr;
                if (a.Equals(IPAddress.Any)) a = Addr.PrimaryLocal() ?? IPAddress.Loopback;
                else if (a.Equals(IPAddress.IPv6Any)) a = IPAddress.IPv6Loopback;
                return new IPEndPoint(a, port).ToString();
            }
            try
            {
                using (var s = new Socket(peer.AddressFamily, SocketType.Dgram, ProtocolType.Udp))
                {
                    s.Connect(peer);
                    var ep = (IPEndPoint)s.LocalEndPoint;
                    return new IPEndPoint(ep.Address, port).ToString();
                }
            }
            catch (Exception) { return new IPEndPoint(IPAddress.Loopback, port).ToString(); }
        }

        internal static bool IsMpHello(string s)
        {
            return s.StartsWith(WireTag.P + "HELLO", StringComparison.Ordinal) && s.Contains("\nmp=1");
        }

        // 多人玩家握手里的 watch=1（观战加入）：房间满了也不为它挤掉 AI（AI 是它要看的对局的一部分）
        internal static bool HelloWatch(string s)
        {
            if (s == null || !s.StartsWith(WireTag.P + "HELLO", StringComparison.Ordinal)) return false;
            string v;
            return Kv.Parse(s).TryGetValue("watch", out v) && v == "1";
        }

        // 多人玩家握手里的 hideip=1（开了"隐藏我的 IP"）
        internal static bool HelloHide(string s)
        {
            if (s == null || !s.StartsWith(WireTag.P + "HELLO", StringComparison.Ordinal)) return false;
            string v;
            return Kv.Parse(s).TryGetValue("hideip", out v) && v == "1";
        }

        // M4：多人玩家握手里的局域网端点（lan=ip:端口）。没带 / 不是握手 = 空
        internal static string HelloNick(string s)
        {
            if (s == null || !s.StartsWith(WireTag.P + "HELLO", StringComparison.Ordinal)) return "";
            string v;
            return Kv.Parse(s).TryGetValue("nm", out v) ? v : "";
        }
        // 多人玩家握手里自己报的公网 IPv6 端点
        internal static string HelloV6(string s)
        {
            if (s == null || !s.StartsWith(WireTag.P + "HELLO", StringComparison.Ordinal)) return "";
            string v;
            return Kv.Parse(s).TryGetValue("v6", out v) ? v : "";
        }
        internal static string HelloLan(string s)
        {
            if (s == null || !s.StartsWith(WireTag.P + "HELLO", StringComparison.Ordinal)) return "";
            string v;
            return Kv.Parse(s).TryGetValue("lan", out v) ? v : "";
        }

        // 主机：现在的玩家（编号, 昵称），顺手清掉 MpCfg.Lost 秒没动静的
        public List<KeyValuePair<int, string>> MpPlayers()
        {
            if (mesh != null)
            {
                return mesh.PruneAndGetPlayers(MpCfg.Lost);
            }
            var gone = new List<PeerRow>();
            var list = peers.MpPlayers(MpCfg.Lost, gone);
            for (int i = 0; i < gone.Count; i++)
            {
                Log(L.T("多人：玩家离开 ", "Multi: player left ") + gone[i].Pid + " " + gone[i].Handle);
                if (mesh != null) mesh.Remove(gone[i].Pid);
            }
            return list;
        }
        public int MpCount { get { return MpPlayers().Count; } }

        // 主机：发给每位玩家（except = 不发给这个编号，转发时不发回给本人）
        public void SendMp(byte[] b, int except)
        {
            var to = peers.MpHandlesExcept<IPEndPoint>(except);
            foreach (var ep in to) { MpTx++; try { Udp.Send(b, b.Length, ep); } catch (Exception) { } }
        }

        // 主机：每位玩家一条 4NMP（编号 / 人数 / 名单），Session 每 2 秒调
        public void SendMpInfo()
        {
            if (mesh != null)
            {
                mesh.BroadcastMpInfo();
                return;
            }
            var players = MpPlayers();
            var sb = new StringBuilder();
            foreach (var p in players) sb.Append(p.Key).Append(':').Append(p.Value.Replace(",", " ").Replace(":", " ")).Append(',');
            var roster = sb.ToString().TrimEnd(',');
            var to = peers.MpSnapshot<IPEndPoint>();
            foreach (var kv in to)
            {
                var b = wire.Seal(WireTag.P + "MP\npid=" + kv.Value + "\nn=" + (players.Count + 1) + "\nmax=" + MpCfg.Max + "\nl=" + roster + "\n");
                try { Udp.Send(b, b.Length, kv.Key); } catch (Exception) { }
            }
        }

        // 主机：这个包是多人玩家的（握手 / 状态包 / 别的控制包）就处理掉，返回 true
        // 12-08 本地 AI 那条连接（127.0.0.1）：AI 对战时同时开着新版等人的房间，MpCfg.Max 是全局的 ≥ 2，
        // 不能让 AI 发来的包被当成多人房玩家收走
        public volatile bool NoMp;
        bool NoteMp(IPEndPoint from, string s)
        {
            if (NoMp || MpCfg.Max < 2) return false;
            bool hello = IsMpHello(s);
            PeerRow p;
            if (hello && mesh != null && mesh.DuelRefuse(from)) { MpRefused++; return true; }     // 对决模式观众已满：回 4NMPREFUSE 带原因
            // 对局中拒收新人：只在对局中、而且是加入握手时才查"是不是已经在房里"（每个包都查一遍是白干活）。
            // 对决模式（新版 1v1）不拦：观众打着也能进
            if (!MpCfg.MidJoin && InMatch && !MpCfg.DuelOn && (hello || (s.StartsWith(WireTag.P + "HELLO", StringComparison.Ordinal) && !IsSpecHello(s)))
                && !((mesh != null && mesh.HasHandle(from)) || peers.NoteMp(from, false, MpCfg.Max, MpCfg.Limit, MpCfg.Lost, out p) == 1))
            {
                MpRefused++;
                var rej = wire.Seal(WireTag.P + "BUSY|inmatch\n");
                try { Udp.Send(rej, rej.Length, from); } catch (Exception) { }
                return true;
            }
            int existingPid = mesh != null ? mesh.PidByHandle(from) : 0;
            if (existingPid > 0)
            {
                if (hello) mesh.AddPlayer(existingPid, from, from.ToString(), 0UL, HelloNick(s), HelloLan(s), HelloHide(s), HelloV6(s));
                int g;
                if (mesh.HandlePacket(from, s, out g))
                {
                    if (g > 0) { Rx++; meshGot += g; MpRx++; }
                    return true;
                }
                return true;
            }
            if (hello && mesh != null && mesh.IsHost && !HelloWatch(s)) mesh.TryYieldAiForHuman(MpCfg.Max);     // 观战加入不挤 AI
            var extraUsed = mesh != null ? mesh.Pids() : null;
            if (extraUsed != null && mesh.MyPid > 0) extraUsed.Add(mesh.MyPid);     // 不再写死占住 1 号：换房主后走掉的 1 号可以补给新人（mesh.Pids 里还在的成员照样占着）
            int r = peers.NoteMp(from, hello, MpCfg.Max, MpCfg.Cap, MpCfg.Lost, out p, extraUsed, existingPid);
            if (r == 0)
            {
                // 多人房间不收 1v1 对手：没编号的人（满员时来的）发来的状态包 / 普通握手吞掉，别被锁成对手；观战握手照旧交给观战
                if (mesh != null && !IsSpecHello(s)) mesh.TellOldClient(from, s);     // 旧版 1v1 握手：回版本号，让它显示"版本不一致，建议更新"
                return !IsSpecHello(s) && (s.Contains("seq=") || s.StartsWith(WireTag.P + "HELLO", StringComparison.Ordinal));
            }
            if (r == -2 || r == -3)
            {
                MpRefused++;
                var exhausted = wire.Seal(WireTag.P + "BUSY|" + (r == -2 ? "pidexhausted" : "pidpolicy") + "\n");
                try { Udp.Send(exhausted, exhausted.Length, from); } catch (Exception) { }
                return true;
            }
            if (r < 0) { MpRefused++; if (hello && mesh != null) mesh.DuelRefuseFull(from); return true; }     // 对决模式满了明说；普通多人房满了不回绝：握手留着，有人走了就补上（M3，test_mp_lobby）
            if (r == 2)
            {
                Log(L.T("多人：玩家加入，编号 ", "Multi: player joined, id ") + p.Pid + " " + from);
                if (Diag) NetLog.W("多人：玩家加入 编号 " + p.Pid + " " + NetLog.Ip(from));
                if (mesh != null)
                {
                    mesh.HostAddr = LocalAddrFor(from);
                    mesh.HostAddrOf = h => { var hep = h as IPEndPoint; return hep != null ? LocalAddrFor(hep) : null; };     // 按玩家的地址族
                    mesh.AddPlayer(p.Pid, from, from.ToString(), p.BridgeId, p.Nick, HelloLan(s), HelloHide(s), HelloV6(s));
                    mesh.MyV6Addr = MpMesh.V6Ep(LocalPort);     // 房主介绍自己时带上
                    mesh.SendIntros(DateTime.UtcNow, true);
                }
                SendMpInfo();
            }
            else if (mesh != null) mesh.AddPlayer(p.Pid, from, from.ToString(), p.BridgeId, p.Nick, HelloLan(s), HelloHide(s), HelloV6(s));
            if (mesh != null)
            {
                int g;
                if (mesh.HandlePacket(from, s, out g))
                {
                    if (g > 0) { Rx++; meshGot += g; MpRx++; }
                    return true;
                }
            }
            if (s.StartsWith(WireTag.P, StringComparison.Ordinal) || s.Contains("hello=1")) return true;    // 握手 / 可靠事件（多人先不走可靠通道）
            if (mesh != null) return true;
            var d = Kv.Parse(s);
            string q;
            int seq;
            if (!d.TryGetValue("seq", out q) || !int.TryParse(q, out seq)) return true;
            string nm;
            d.TryGetValue("nm", out nm);
            if (!peers.TakeMpState(p, seq, nm)) { Stale++; return true; }
            MpRx++;
            var sb = new StringBuilder(s.Length + 8);
            foreach (var raw in s.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length == 0 || line.StartsWith("src=")) continue;
                sb.Append(line).Append('\n');
            }
            sb.Append("src=").Append(p.Pid).Append('\n');
            var tagged = sb.ToString();
            outq.Push(tagged);                 // 主机自己的游戏
            var cb = OnMpState;
            if (cb != null) cb(p.Pid, tagged);   // 转给其他玩家
            return true;
        }

        public int SpecCount
        {
            get
            {
                var gone = new List<PeerRow>();
                int n = peers.PruneSpecs(SpecLost, gone);
                for (int i = 0; i < gone.Count; i++) Log(L.T("观战者离开：", "Spectator left: ") + gone[i].Handle);
                return n;
            }
        }

        // 观战者的握手 / 保活：记下（满了不收）。返回 true = 这个包是观战者的，不再往下处理
        // 观战者会不会拼省流包（握手带 dzv=1）
        public bool SpecDzAll { get { return peers.SpecDzAll; } }

        bool NoteSpec(IPEndPoint from, string s)
        {
            int r = peers.NoteSpec(from, s, SpecCfg.Max, 0UL);
            if (r == 0) return false;
            if (r < 0) { SpecRefused++; return true; }
            if (r == 2)
            {
                Log(L.T("观战者加入：", "Spectator joined: ") + from);
                if (Diag) NetLog.W("观战者加入：" + NetLog.Ip(from));
            }
            return true;
        }

        // 对手位让给队首：返回顶上来的地址（没人排队 = null）。刚下场的那个跳过（自己下去观战的不会马上又被叫上来）
        DateTime promotedAt = DateTime.MinValue;

        // ---- 主机下场：第二位选手
        public IPEndPoint Peer2 { get { return peers.GetSecond<IPEndPoint>(); } set { peers.SetSecond(value, PeerRoute.Direct, 0UL); } }
        public Action<string> OnSecondState { get; set; }
        public bool NoOut { get; set; }
        public bool HasSecond { get { return peers.HasSecond; } }
        public double SinceFromSecond { get { return peers.SinceFromSecond; } }
        public void SendSecond(byte[] b) { var p = Peer2; if (p != null) { Tx++; try { Udp.Send(b, b.Length, p); } catch (Exception) { } } }
        public object PromoteSecond()
        {
            var r = peers.PromoteSecond(SpecLost);
            if (r == null) return null;
            var head = (IPEndPoint)r.Handle;
            Log(L.T("第二位选手上场：", "Second player: ") + head);
            if (Diag) NetLog.W("主机下场：第二位选手 " + NetLog.Ip(head));
            return head;
        }
        public object DemoteSecond()
        {
            var r = peers.DemoteSecond();
            if (r == null) return null;
            var old = (IPEndPoint)r.Handle;
            Log(L.T("第二位选手下场：", "Second player steps down: ") + old);
            return old;
        }
        public void SecondToPeer()
        {
            PeerRow prev;
            var r = peers.SecondToPeer(out prev);
            if (r == null) return;
            Log(L.T("第二位选手改当对手：", "Second player is now the opponent: ") + r.Handle);
        }
        public const double PromoteGrace = 6.0;
        public IPEndPoint PromoteHead()
        {
            PeerRow prev;
            var r = peers.PromoteHead(SpecLost, out prev);
            if (r == null) return null;
            var head = (IPEndPoint)r.Handle;
            promotedAt = DateTime.UtcNow;
            Log(L.T("队首上场：", "Next in queue plays: ") + head);
            if (Diag) NetLog.W("排队：队首上场 " + NetLog.Ip(head));
            return head;
        }

        // 打完换人：现在的对手下场，排到队尾当观战者。返回下场的地址
        public IPEndPoint DemotePeer()
        {
            var r = peers.DemotePeer();
            if (r == null) return null;
            var old = (IPEndPoint)r.Handle;
            Log(L.T("对手下场观战：", "Opponent moves to spectators: ") + old);
            if (Diag) NetLog.W("排队：对手下场观战 " + NetLog.Ip(old));
            return old;
        }

        public double SinceFromPeer { get { return peers.SinceFromPeer; } }
        public bool SpecAlive(IPEndPoint ep) { return peers.SpecAlive(ep); }

        // 观战者在队里的位置（1 起），给每个人发 4NQ 用
        public List<IPEndPoint> QueueOrder()
        {
            return peers.QueueOrder<IPEndPoint>();
        }

        public void SendTo(IPEndPoint ep, byte[] b)
        {
            if (ep == null) return;
            try { Udp.Send(b, b.Length, ep); } catch (Exception) { }
        }

        public void SendSpecs(byte[] b)
        {
            var to = peers.SpecHandles<IPEndPoint>();
            foreach (var ep in to)
            {
                SpecTx++;
                try { Udp.Send(b, b.Length, ep); } catch (Exception) { }
            }
        }

        public Link(int port, IPEndPoint peer, string fRemote)
        {
            outq = new RemoteOut(fRemote);
            Peer = peer;
            lockFirst = peer == null;
            Udp = NetBind.SessionUdp(port, peer);     // 双栈：同一个端口收 IPv4 + IPv6
            // 对方端口还没开时 Windows 会把 ICMP 端口不可达报成下一次 Receive 的异常，关掉这个行为
            try { Udp.Client.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null); } catch (Exception) { }
        }

        public int LocalPort { get { return ((IPEndPoint)Udp.Client.LocalEndPoint).Port; } }
        public string LocalEndpoint { get { var p = Peer; return p == null ? "" : LocalAddrFor(p); } }
        // M4：多人握手报的局域网端点。回环（测试）不报：跨机连不过去，还会把 NAT 测试里的对称 NAT 绕过去
        public string LocalLanEndpoint
        {
            get
            {
                var s = LocalEndpoint;
                var ep = Addr.ParseEp(s);     // IPv6 是 "[v6]:端口"
                if (ep == null || IPAddress.IsLoopback(ep.Address) || ep.Address.IsIPv6LinkLocal
                    || ep.Address.Equals(IPAddress.Any) || ep.Address.Equals(IPAddress.IPv6Any)) return "";
                return s;
            }
        }
        public string PeerStr { get { var p = Peer; return p == null ? "" : p.ToString(); } }
        public string PeerName { get { return ""; } }
        public string PeerNick { get { return peers.PeerNick; } private set { peers.PeerNick = value; } }
        long ITransport.Tx { get { return Tx; } }
        long ITransport.Gap { get { return Gap; } }
        public double PingMs { get { return DelayN > 0 ? DelaySum / DelayN * 2000 : -1; } }   // 单程估计 ×2（两边时钟不同步时不准）
        Action<string> ITransport.Log { get { return Log; } set { Log = value ?? delegate { }; } }
        Wire wire = new Wire(null);
        public Wire Wire { get { return wire; } set { wire = value ?? new Wire(null); } }
        public RemoteOut Out { get { return outq; } }
        public volatile bool RehelloNow;
        bool movedOnce;
        DateTime lastReferLog = DateTime.MinValue;
        bool TryMemberRefer(IPEndPoint from, string s)
        {
            if (lockFirst || !MpMode || mesh == null || mesh.IsHost || !mesh.Enabled) return false;
            if (!IsMpHello(s)) return false;
            if (mesh.HasHandle(from)) return false;
            if (Blacklist.DeniesBody(s))
            {
                wire.Deny(b => { try { Udp.Send(b, b.Length, from); } catch (Exception) { } });
                return true;
            }
            if (!mesh.HostConfirmed) return true;
            if (!MpCfg.MidJoin && mesh.MpInMatch && !mesh.DuelOn)     // 对局中也收
            {
                MpRefused++;
                var rej = wire.Seal(WireTag.P + "BUSY|inmatch\n");
                try { Udp.Send(rej, rej.Length, from); } catch (Exception) { }
                return true;
            }
            if (mesh.DuelOn && mesh.MpSeen >= 2 + mesh.DuelCap)
            {
                MpRefused++;
                var rej = wire.Seal(WireTag.P + "MPREFUSE\nwhy=specfull\ncap=" + mesh.DuelCap + "\n");
                try { Udp.Send(rej, rej.Length, from); } catch (Exception) { }
                return true;
            }
            // 满了也转给房主：房主那边握手留着、有人走了就补上（不在成员这里回绝）
            if (mesh.IsHostHidden()) return true;
            string hostEp = LocalAddrForHost(mesh.HostPid);
            if (string.IsNullOrEmpty(hostEp) || Addr.ParseEp(hostEp) == null) return true;
            var mv = wire.Seal(WireTag.P + "MOVED|" + hostEp + "\n");
            try { Udp.Send(mv, mv.Length, from); } catch (Exception) { }
            var now = DateTime.UtcNow;
            if ((now - lastReferLog).TotalSeconds > 5.0)
            {
                lastReferLog = now;
                Log(L.T("多人：转告陌生人到房主 ", "Multi: referred stranger to host ") + hostEp);
            }
            return true;
        }
        public void PromoteToHost()
        {
            lockFirst = true;
            Peer = null;
            if (mesh != null)
            {
                mesh.HostAddr = LocalAddrFor(null);
                mesh.HostAddrOf = h => { var hep = h as IPEndPoint; return hep != null ? LocalAddrFor(hep) : null; };
            }
        }
        public void DemoteToClient(IPEndPoint newHost)
        {
            lockFirst = false;
            Peer = newHost;
        }
        public void Close()
        {
            if (mesh != null && mesh.MyPid > 0)     // 成员也告别（只告诉房主）
            {
                mesh.BroadcastBye();
                try { Thread.Sleep(30); } catch (Exception) { }
            }
            if (mesh != null) mesh.CloseBridge();
            try { Udp.Close(); } catch (Exception) { }
        }

        public void Send(byte[] b)
        {
            var p = Peer;
            if (p == null) return;
            Tx++;
            try { Udp.Send(b, b.Length, p); } catch (Exception) { }
        }

        // 诊断里只记包的种类，不记内容
        internal static string Head(string s)
        {
            if (s.StartsWith(WireTag.P + "HELLO", StringComparison.Ordinal)) return "握手";
            if (s.StartsWith(WireTag.P + "EV", StringComparison.Ordinal) || s.StartsWith(WireTag.P + "ACK", StringComparison.Ordinal)) return "可靠事件";
            return s.Contains("seq=") ? "状态包" : "其他";
        }

        public static double UnixNow()
        {
            return (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }

        // 返回这次收到的有效状态包数
        public int Pump()
        {
            string newest = null;
            int got = 0;
            // 一批里的每个包都排队，Session.Run 每轮写一个（RemoteOut）
            while (true)
            {
                int avail;
                try { avail = Udp.Available; } catch (Exception) { break; }
                if (avail <= 0) break;
                IPEndPoint from = null;
                byte[] data;
                try { data = Udp.Receive(ref from); } catch (Exception) { break; }
                from = NetBind.Norm(from);     // 双栈 socket 收到的 IPv4 包是 ::ffff:a.b.c.d，还原成 IPv4 再比较
                // v0.22.0：先验签再锁定对端，设了密码时伪造的包抢不走主机
                var to = from;
                var s = wire.Verify(data, 0, data.Length, b => { try { Udp.Send(b, b.Length, to); } catch (Exception) { } });
                if (s == null) continue;
                // 客机连的是主机的 IPv6 地址：主机回包时系统可能挑同一网段的另一个地址当源地址（Windows 的临时地址），
                // 同网段（前 64 位）+ 同端口的包当成主机发的（发还是发给填的那个地址，主机哪个地址都收）
                if (!lockFirst)
                {
                    var pp = Peer;
                    if (pp != null && from.Port == pp.Port && !from.Address.Equals(pp.Address) && Addr.SameV6Prefix(from.Address, pp.Address))
                    {
                        if (!v6AliasLogged) { v6AliasLogged = true; if (Diag) NetLog.W("主机的回包从同网段另一个 IPv6 地址来（" + NetLog.Ip(from) + "），当成主机"); }
                        from = pp;
                    }
                }
                // M4：解说房两位选手之间的直连（只在客机侧；状态包和房主中转的那份按 seq 去重）
                if (!lockFirst && specMeshPeer != null && MeshPacket(from, s)) continue;
                if (!lockFirst && s.StartsWith(WireTag.P + "BUSY|", StringComparison.Ordinal))
                {
                    if (DeniedMsg == null)
                    {
                        DeniedMsg = ParseDeniedMsg(s);
                        Log(DeniedMsg);
                        if (Diag) NetLog.W("被房主拒绝：" + DeniedMsg);
                    }
                    continue;
                }
                if (!lockFirst && s.StartsWith(WireTag.P + "MOVED|", StringComparison.Ordinal))
                {
                    if (MpMode && mesh != null && !mesh.HostConfirmed && !movedOnce && from.Equals(Peer))
                    {
                        var target = s.Substring((WireTag.P + "MOVED|").Length).Trim();
                        int nl = target.IndexOfAny(new[] { '\r', '\n', '|' });
                        if (nl >= 0) target = target.Substring(0, nl).Trim();
                        var newEp = Addr.ParseEp(target);
                        if (newEp != null && !newEp.Equals(Peer))
                        {
                            movedOnce = true;
                            Peer = newEp;
                            mesh.RetargetJoinHost(newEp);
                            RehelloNow = true;
                            Log(L.T("多人：已转向房主 ", "Multi: redirected to host ") + newEp);
                            if (Diag) NetLog.W("多人：被成员指路到房主 " + NetLog.Ip(newEp));
                        }
                    }
                    continue;
                }
                // M3 多人网状：介绍信 / 握手 / 直连状态 / 经第三人中转 / 延迟探测。认识的玩家在这里就处理掉，
                // 不进入下面的 1v1 锁定、观战、星形转发。
                if (mesh != null)
                {
                    int mg;
                    if (mesh.HandlePacket(from, s, out mg))
                    {
                        if (mg > 0) { Rx++; got += mg; }
                        continue;
                    }
                }
                if (!lockFirst && TryMemberRefer(from, s)) continue;
                // 多人混战：玩家的握手 / 状态包（不锁定、不占 1v1 的对手位）
                if (lockFirst && NoteMp(from, s)) continue;
                // 第二位选手的包：状态包交给 Session 转发；握手 / 可靠事件不进主机的可靠通道（它只认第一位）
                var p2 = Peer2;
                if (lockFirst && p2 != null && from.Equals(p2))
                {
                    peers.LastFromSecond = DateTime.UtcNow;
                    var s2Row = peers.SecondRow;
                    if (s2Row != null && (s.StartsWith(WireTag.P + "EV\n", StringComparison.Ordinal) || s.StartsWith(WireTag.P + "ACK\n", StringComparison.Ordinal)))
                    {
                        if (s2Row.Rel == null)
                        {
                            var to2 = from;
                            s2Row.Rel = new RelChannel(b => { try { var bytes = Wire.Seal(b); Udp.Send(bytes, bytes.Length, to2); } catch (Exception) { } });
                            if (OnDeliverPeerEvent != null) s2Row.Rel.OnDeliver = ev => OnDeliverPeerEvent(s2Row, ev);
                        }
                        if (s.StartsWith(WireTag.P + "EV\n", StringComparison.Ordinal)) { s2Row.Rel.OnEvents(s); continue; }
                        if (s.StartsWith(WireTag.P + "ACK\n", StringComparison.Ordinal)) { s2Row.Rel.OnAck(s); continue; }
                    }
                    if (s.StartsWith(WireTag.P, StringComparison.Ordinal) || s.Contains("hello=1")) continue;
                    var d2 = Kv.Parse(s);
                    string q2;
                    int sq2, gap2;
                    if (!d2.TryGetValue("seq", out q2) || !int.TryParse(q2, out sq2)) continue;
                    if (!peers.TakeSecondSeq(sq2, out gap2)) continue;
                    var cb2 = OnSecondState;
                    if (cb2 != null) cb2(s);
                    continue;
                }
                // 主机：观战者的握手 / 保活不锁定、不占对战位（对手本人发来的不算）
                var curPeer = Peer;
                if (lockFirst && !from.Equals(curPeer))
                {
                    var spRow = peers.FindByHandle(from);
                    if (spRow != null && (s.StartsWith(WireTag.P + "EV\n", StringComparison.Ordinal) || s.StartsWith(WireTag.P + "ACK\n", StringComparison.Ordinal)))
                    {
                        if (spRow.Rel == null)
                        {
                            var toSp = from;
                            spRow.Rel = new RelChannel(b => { try { var bytes = Wire.Seal(b); Udp.Send(bytes, bytes.Length, toSp); } catch (Exception) { } });
                            if (OnDeliverPeerEvent != null) spRow.Rel.OnDeliver = ev => OnDeliverPeerEvent(spRow, ev);
                        }
                        if (s.StartsWith(WireTag.P + "EV\n", StringComparison.Ordinal)) { spRow.Rel.OnEvents(s); continue; }
                        if (s.StartsWith(WireTag.P + "ACK\n", StringComparison.Ordinal)) { spRow.Rel.OnAck(s); continue; }
                    }
                }
                if (lockFirst && !from.Equals(curPeer) && NoteSpec(from, s)) continue;
                if (lockFirst && curPeer != null && !from.Equals(curPeer) && HostSpecCfg.On && !peers.SpecAlive(from))
                {
                    peers.NoteSpec(from, WireTag.P + "HELLO\nspec=1\n", SpecCfg.Max, 0UL);
                    continue;
                }
                // 对手自己说要下去观战（发来观战握手）：下场排到队尾
                // 刚叫上场的人在收到 4NROLE 之前还会发几个观战握手：上场后 PromoteGrace 秒内的不算
                if (lockFirst && curPeer != null && from.Equals(curPeer) && IsSpecHello(s))
                {
                    if ((DateTime.UtcNow - promotedAt).TotalSeconds > PromoteGrace) { DemotePeer(); NoteSpec(from, s); }
                    continue;
                }
                // 主机：锁定第一个来的对端；对端 3 秒没动静（比如对方重开了联机窗口，端口变了）就允许换人
                if (lockFirst && (curPeer == null || (!from.Equals(curPeer) && peers.SinceFromPeer > 3)))
                {
                    if (curPeer == null || !from.Equals(curPeer))
                    {
                        Log(L.T("对端锁定为 ", "Peer locked: ") + from);
                        if (Diag) NetLog.W((curPeer == null ? "对端锁定为 " : "原对端 3 秒没动静，换成 ") + NetLog.Ip(from) + "（第一个包 " + Head(s) + "）");
                    }
                    peers.SetPeer(from, PeerRoute.Direct);
                    peers.ResetPeerSeq();
                    curPeer = from;
                }
                if (curPeer != null && !from.Equals(curPeer)) continue;
                // M4：房主介绍另一位选手（局域网 / 输入 IP 的解说房直连）。双方互发 4NHELLO 打洞。
                if (!lockFirst && s.StartsWith(WireTag.P + "MESH\n", StringComparison.Ordinal))
                {
                    var qm = Kv.Parse(s);
                    string pv, tv, mhv;
                    if (qm.TryGetValue("peer", out pv))
                    {
                        var ep = Addr.ParseDirect(pv, Session.GamePort);     // IPv6 房间里介绍来的是 "[v6]:端口"
                        if (ep != null)
                            MeshIntro(ep, qm.TryGetValue("token", out tv) ? tv : "",
                                      qm.TryGetValue("matchhost", out mhv) && mhv == "1");
                    }
                    continue;
                }
                // 主机发来的换角色 / 排队位置（只认主机：观战者 / 客机的 Peer 就是主机）
                if (!lockFirst && s.StartsWith(WireTag.P + "ROLE", StringComparison.Ordinal))
                {
                    var q = Kv.Parse(s);
                    string rv, mh;
                    bool isMh = q.TryGetValue("matchhost", out mh) && mh == "1";
                    if (q.TryGetValue("role", out rv))
                    {
                        var cbx = OnRoleEx; if (cbx != null) cbx(rv, isMh);
                        var cb = OnRole; if (cb != null) cb(rv);
                    }
                    continue;
                }
                // 多人混战：主机给的编号 / 人数
                if (!lockFirst && s.StartsWith(WireTag.P + "MP", StringComparison.Ordinal))
                {
                    var q = Kv.Parse(s);
                    string a, b2;
                    int pid, n;
                    if (q.TryGetValue("pid", out a) && int.TryParse(a, out pid) && pid != MyPid)
                    {
                        MyPid = pid;
                        if (mesh != null) mesh.MyPid = pid;
                        Log(L.T("多人：主机给的编号 ", "Multi: my id ") + pid);
                    }
                    if (q.TryGetValue("n", out b2) && int.TryParse(b2, out n)) MpSeen = n;
                    string l;
                    MpRoster = q.TryGetValue("l", out l) ? l : "";
                    if (mesh != null) mesh.PruneRoster(MpRoster);
                    continue;
                }
                if (!lockFirst && s.StartsWith(WireTag.P + "Q", StringComparison.Ordinal))
                {
                    var q = Kv.Parse(s);
                    string a, b2;
                    int pos, len;
                    if (q.TryGetValue("pos", out a) && int.TryParse(a, out pos)) QPos = pos;
                    if (q.TryGetValue("n", out b2) && int.TryParse(b2, out len)) QLen = len;
                    continue;
                }
                peers.LastFromPeer = DateTime.UtcNow;
                if (wire.Control(s)) continue;     // 可靠事件 / 确认 / 握手（握手包只用来让主机知道往哪回）
                if (s.Contains("hello=1")) continue;
                var d = Kv.Parse(s);
                string seqS;
                int seq;
                if (!d.TryGetValue("seq", out seqS) || !int.TryParse(seqS, out seq)) continue;
                string src;
                int gap;
                if ((SpecMode || MpMode) && d.TryGetValue("src", out src))
                {
                    // 观战者：主机 / 对手两路包各自的序号；多人混战的客机：每个编号一路
                    if (!peers.TakeSrcSeq(src, seq, out gap)) { Stale++; continue; }
                    Gap += gap;
                    if (src == "h") SrcH++; else SrcC++;
                }
                else
                {
                    if (!peers.TakePeerSeq(seq, out gap)) { Stale++; continue; }   // 乱序到达的旧包；回退很多 = 对方重启了游戏
                    Gap += gap;
                }
                Rx++;
                got++;
                string st;
                double t;
                if (d.TryGetValue("st", out st) && double.TryParse(st, NumberStyles.Float, CultureInfo.InvariantCulture, out t))
                {
                    double delay = UnixNow() - t;
                    DelaySum += delay; DelayN++;
                    if (delay > DelayMax) DelayMax = delay;
                }
                newest = s;
                if (!SpecMode) wire.DzSeenText(s);      // 认定是对手的状态包了：算对方会不会拼省流包
                if (!NoOut) outq.Push(s);
                var fw = OnPeerState;
                if (fw != null && !SpecMode) fw(s);
            }
            outq.Flush();
            if (newest != null && !SpecMode) PeerNick = Kv.NickOf(newest) ?? PeerNick;
            return got;
        }
    }
}
