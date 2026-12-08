// 服务器大厅（mode=server）：自建服务端 server/fornet-lobby-server.mjs 登记 / 列出房间，
// 加入时把双方的公网地址互相告诉对方，两边往对方的地址互发包打洞（UDP hole punching）；
// 直连试 3 次（每次 2.5 秒）都没收到对方的包：0.34 起对局不再改走服务器中转（AllowRelay 一律 false，提示玩家开"对局走 " + Bridge.Svc或转发端口）；中转那套代码留着给自建服务器 / 观战。
// 协议见服务端文件头。REG / JOIN / 中转都从游戏用的那个 UDP 端口发，服务器看到的才是 NAT 给这个端口的公网地址。
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ForNet
{
    static class LobbyServer
    {
        public const int DefaultPort = 27020;

        // 设置里填的 "域名或IP[:端口]" → 端点；没填或认不出返回 null。
        // IPv4 / IPv6 都认（a.b.c.d、[v6]:端口、裸 IPv6、域名的 A 和 AAAA、localhost）。域名两种都有时返回先用的那个，
        // 另一个记在 AltOf 里（ServerPick 没回应时换过去）：本机有 IPv4 出口先 IPv4（和以前一样），没有才先 IPv6；
        // 上次哪一族先回应过（Worked）下次就先用它。IPv6 关了（netcfg ipv6=0）只要 IPv4
        public static IPEndPoint Resolve(string addr)
        {
            var all = ResolveAll(addr);
            return all.Count > 0 ? all[0] : null;
        }

        // 旧规则：只要 IPv4（扩展包 API 2 用：插件那边的地址解析不认 [v6]:端口）
        public static IPEndPoint Resolve4(string addr) { return Addr.Parse(addr, DefaultPort); }

        static readonly object altLock = new object();
        static readonly Dictionary<IPAddress, IPEndPoint> altOf = new Dictionary<IPAddress, IPEndPoint>();
        static readonly HashSet<IPAddress> worked = new HashSet<IPAddress>();

        public static List<IPEndPoint> ResolveAll(string addr)
        {
            var list = Addr.ParseServer(addr, DefaultPort);
            if (list.Count == 2)
            {
                lock (altLock)
                {
                    bool v4First = NetBind.Loopback ? !NetBind.Loopback6 : Addr.PrimaryLocal() != null;
                    if (worked.Contains(list[0].Address) != worked.Contains(list[1].Address)) v4First = worked.Contains(list[0].Address);
                    if (!v4First) list.Reverse();
                    altOf[list[0].Address] = list[1];
                    altOf[list[1].Address] = list[0];
                }
            }
            return list;
        }

        // 同一个服务器的另一族地址（Resolve 时域名两种都有才有）；没有返回 null
        public static IPEndPoint AltOf(IPEndPoint ep)
        {
            if (ep == null) return null;
            lock (altLock) { IPEndPoint a; return altOf.TryGetValue(ep.Address, out a) && a.Port == ep.Port ? a : null; }
        }

        // 这个地址回应过：下次 Resolve 先用这一族
        public static void Worked(IPEndPoint ep)
        {
            if (ep == null) return;
            lock (altLock)
            {
                if (!worked.Add(ep.Address)) return;
                IPEndPoint a;
                if (altOf.TryGetValue(ep.Address, out a)) worked.Remove(a.Address);
            }
        }

        // 告诉服务器自己的局域网地址：两边在同一个路由器后面时，公网地址互发不一定通（路由器不支持回环），局域网地址能通
        public static string LocalAddr(int port)
        {
            var ip = Addr.PrimaryLocal();
            return ip == null ? "" : ip + ":" + port;
        }

        // 服务器转来的地址文本："a.b.c.d:端口" / "[v6]:端口"
        public static IPEndPoint ParseEp(string s) { return Addr.ParseEp(s); }

        // 提示里显示的服务器：设置里填的是域名就显示域名（括号里带解析出的 IP），填的是 IP 就只显示 IP
        public static string Show(string text, IPEndPoint ep)
        {
            text = (text ?? "").Trim();
            if (ep == null) return text;
            int c = text.LastIndexOf(':');
            IPAddress ip;
            if (text.Length == 0 || Addr.ParseEp(text) != null || IPAddress.TryParse(c > 0 ? text.Substring(0, c) : text, out ip) || IPAddress.TryParse(text.Trim('[', ']'), out ip)) return ep.ToString();
            return text + "（" + ep + "）";
        }

        public static string Clean(string s) { return (s ?? "").Replace("|", " ").Replace("\t", " ").Replace("\r", " ").Replace("\n", " "); }
    }

    // 一个大厅服务器的两个地址（域名同时有 A 和 AAAA）：先用 Cur；一直没回应就每 2.5 秒换另一个试；哪个先回应就定下来
    // （LobbyServer.Worked 记住，下次先用这一族）。只有一个地址 / socket 发不了另一族时 Other = null，和以前一样。
    // 收包认服务器：两个地址都认；服务器是 IPv6 时同一网段（前 64 位）同端口的也认（服务器机器有好几个 IPv6 时回包源地址可能换）
    class ServerPick
    {
        public IPEndPoint Cur, Other;
        public bool Answered;
        DateTime nextSwap;
        public int Swaps;

        public ServerPick(IPEndPoint primary, UdpClient sock)
        {
            Cur = primary;
            var alt = LobbyServer.AltOf(primary);
            Other = alt != null && NetBind.CanSend(sock, alt) ? alt : null;
            nextSwap = DateTime.UtcNow.AddSeconds(2.5);
        }

        static bool Match(IPEndPoint from, IPEndPoint s)
        {
            if (from == null || s == null) return false;
            if (from.Equals(s)) return true;
            return from.Port == s.Port && Addr.SameV6Prefix(from.Address, s.Address);
        }

        public bool Is(IPEndPoint from) { return Match(from, Cur) || Match(from, Other); }
        public bool IsCur(IPEndPoint from) { return Match(from, Cur); }

        // 只问一句的请求（房间列表 / 数值表）：还没定时两个地址都发，定了只发 Cur
        public void SendQuery(UdpClient sock, byte[] b)
        {
            try { sock.Send(b, b.Length, Cur); } catch (Exception) { }
            if (!Answered && Other != null) try { sock.Send(b, b.Length, Other); } catch (Exception) { }
        }

        // 收到服务器的包（from 已经 Norm 过）。还没定、回应的是另一个 → 换过来；返回 true = 刚换了
        public bool Got(IPEndPoint from)
        {
            if (Answered) return false;
            Answered = true;
            bool swap = !Match(from, Cur) && Match(from, Other);
            if (swap) { var t = Cur; Cur = Other; Other = t; Swaps++; }
            LobbyServer.Worked(Cur);
            return swap;
        }

        // 还没回应过：到时间换另一个地址；返回 true = 刚换了（调用方马上重发）
        public bool Tick(DateTime now)
        {
            if (Answered || Other == null || now < nextSwap) return false;
            var t = Cur; Cur = Other; Other = t; Swaps++;
            nextSwap = now.AddSeconds(2.5);
            return true;
        }

        public static string Fam(IPEndPoint ep) { return ep != null && ep.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4"; }
    }

    // 收状态包的公共部分（同 Link.Pump）：只要比上一个新的序号、数缺口、按发送时间估延迟、取昵称
    class RxState
    {
        readonly PeerTable peers;
        public long Rx, Gap;
        public double DelaySum;
        public long DelayN;
        public string Newest;
        public string PeerNick { get { return peers.PeerNick; } set { peers.PeerNick = value; } }

        public RxState(PeerTable peers) { this.peers = peers; }

        public void Reset() { peers.ResetPeerSeq(); }

        public bool Take(string s)
        {
            if (s.StartsWith(WireTag.P + "HELLO") || s.StartsWith(WireTag.P + "PUNCH") || s.Contains("hello=1")) return false;
            var d = Kv.Parse(s);
            string v;
            int seq, g;
            if (!d.TryGetValue("seq", out v) || !int.TryParse(v, out seq)) return false;
            if (!peers.TakePeerSeq(seq, out g)) return false;
            Gap += g;
            Rx++;
            double t;
            if (d.TryGetValue("st", out v) && double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out t))
            {
                DelaySum += Link.UnixNow() - t;
                DelayN++;
            }
            Newest = s;
            return true;
        }
    }

    // 服务器大厅的一条连接。host：登记房间、等服务器介绍客机；client：JOIN 房间号 → 打洞 → 不通就中转
    // 经大厅服务器开房 / 加入的连接共有的那一侧：服务器大厅（ServerLink，UDP 打洞 / 中转）和排位（BridgeRoomLink，对局数据走桥接平台）。
    // 主程序（房间号、线路、报错、对方昵称前的称号）和排位上报（RankClient.Track：会话号、对方状态包里的 rk= / mt= / quit=）只认这个
    interface IRoomLink
    {
        string RoomId { get; }
        string Sid { get; }                 // 服务器给的会话号（排位上报用）
        string Route { get; }               // 面板的线路（RouteName 翻成文字）
        string Error { get; }
        string RankPid { get; set; }        // 排位房间：自己的 pid（登记 / 加入带上）；null = 普通服务器大厅
        string PeerRk { get; }              // 对方状态包里的 rk= / mt= / quit=（排位房间才取）
        string PeerMt { get; }
        string PeerQuit { get; }
        Action<Dictionary<string, string>> PeerPacket { get; set; }     // 每个新的对方状态包（排位统计看 res=）
        string ServerName { get; set; }     // 设置里填的服务器地址（提示里显示用，LobbyServer.Show）
        Func<string> MapOf { get; set; }
    }

    // 不在联机时也要列房间：自己一个 UDP 口，每 2 秒问一次服务器（界面线程的 Tick 里调，不阻塞）
    // 服务器大厅观战：观战者只跟大厅服务器说话（4N|WATCH 保活），主机上传的两路包由服务器原样转来（4NW|房间号\n<包>）。
    // 不打洞、不连主机，所以观战者在什么网络都能看；要服务器开了中转。观战者不发状态包（Send 什么都不做）
    class WatchLink : ITransport, ISpecSink
    {
        readonly UdpClient udp;
        IPEndPoint server;                 // = pick.Cur
        ServerPick pick;
        readonly string roomId;
        readonly RemoteOut outq;
        readonly Dictionary<string, int> srcSeq = new Dictionary<string, int>();
        DateTime lastWatch = DateTime.MinValue, lastFromServer = DateTime.MinValue;
        Action<string> log = delegate { };
        Wire wire = new Wire(null);
        long tx, gap;
        public long SrcH, SrcC, Stale;
        public volatile int Watchers;
        public string Error = "";
        string nick;
        public bool Down;                       // 刚下场的：WATCH 带 down，服务器先不叫我上场
        public volatile string TurnToken;       // 服务器叫我上场（YOURTURN）的口令
        public int SpecCount { get { return 0; } }
        public void SendSpecs(byte[] b) { }
        public bool SpecDzAll { get { return false; } }     // 观战者这头不转发
        public Action<string> OnPeerState { get; set; }
        bool specMode = true;
        public bool SpecMode { get { return specMode; } set { specMode = value; } }      // false = 当第二位选手（经服务器和主机互发）
        public Action<string> OnRole { get; set; }
        public int QPos { get; private set; }
        int lastSeqU = -1;
        public int QLen { get { return Watchers; } }

        public IPEndPoint Server { get { return server; } }

        public WatchLink(IPEndPoint server, string room, string fRemote)
        {
            this.server = server;
            roomId = (room ?? "").Trim().ToUpperInvariant();
            outq = new RemoteOut(fRemote);
            udp = NetBind.QueryUdp(server);     // IPv4 / IPv6 都能发
            try { udp.Client.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null); } catch (Exception) { }
            pick = new ServerPick(server, udp);
        }

        public string RoomId { get { return roomId; } }
        public int LocalPort { get { return ((IPEndPoint)udp.Client.LocalEndPoint).Port; } }
        public string PeerStr { get { return L.T("观战房间 ", "watching room ") + roomId; } }
        public string PeerName { get { return ""; } }
        public string PeerNick { get { return nick; } }
        public long Tx { get { return tx; } }
        public long Gap { get { return gap; } }
        public double PingMs { get { return -1; } }
        public Action<string> Log { get { return log; } set { log = value ?? delegate { }; } }
        public Wire Wire { get { return wire; } set { wire = value ?? new Wire(null); } }
        public RemoteOut Out { get { return outq; } }
        // 当第二位选手时：自己的状态包经服务器发给主机（4NV）；观战时什么都不发
        public void Send(byte[] b)
        {
            if (specMode) return;
            var head = Kv.Utf8.GetBytes(WireTag.P + "V|" + roomId + "\n");
            var pkt = new byte[head.Length + b.Length];
            Buffer.BlockCopy(head, 0, pkt, 0, head.Length);
            Buffer.BlockCopy(b, 0, pkt, head.Length, b.Length);
            tx++;
            try { udp.Send(pkt, pkt.Length, server); } catch (Exception) { }
        }
        public void Close()
        {
            try { var b = Kv.Utf8.GetBytes(WireTag.S + "|UNWATCH|" + roomId); udp.Send(b, b.Length, server); } catch (Exception) { }
            try { udp.Close(); } catch (Exception) { }
        }

        public int Pump()
        {
            var now = DateTime.UtcNow;
            if (pick.Tick(now)) { server = pick.Cur; lastWatch = DateTime.MinValue; NetLog.W("观战：大厅服务器没回应，改试 " + ServerPick.Fam(server) + " 地址"); }
            if ((now - lastWatch).TotalSeconds > 2)
            {
                lastWatch = now;
                tx++;
                // 第 4 段 down = 刚下场；第 5 段 noq = 只观战、不排队
                // 第 6 段 dz = 我会拼省流观战包（第 5 段总带上，空 = 排队；旧服务器只看到第 4 / 5 段）
                try { var b = Kv.Utf8.GetBytes(WireTag.S + "|WATCH|" + roomId + "|" + (SpecCfg.Up ? "up" : Down ? "down" : "") + "|" + (SpecCfg.NoQueue ? "noq" : "") + "|dz"); udp.Send(b, b.Length, server); } catch (Exception) { }
                if (lastFromServer != DateTime.MinValue && (now - lastFromServer).TotalSeconds > 6)
                    Error = L.T("大厅服务器没回应", "The lobby server is not answering");
            }
            int got = 0;
            while (true)
            {
                int avail;
                try { avail = udp.Available; } catch (Exception) { break; }
                if (avail <= 0) break;
                IPEndPoint from = null;
                byte[] data;
                try { data = udp.Receive(ref from); } catch (Exception) { break; }
                from = NetBind.Norm(from);
                if (!pick.Is(from)) continue;     // 两个地址都认
                if (pick.Got(from)) server = pick.Cur;
                lastFromServer = now;
                if (data.Length > 5 && data[0] == 'P' && data[1] == 'B' && data[2] == 'Z' && data[3] == 'U' && data[4] == '|')
                {
                    // 主机经服务器转给我（第二位选手）的包：对手的状态包，不带 src
                    if (specMode) continue;
                    int nlu = Array.IndexOf(data, (byte)'\n');
                    if (nlu < 0) continue;
                    var bu = wire.Verify(data, nlu + 1, data.Length - nlu - 1, x => { });
                    if (bu == null || wire.Control(bu)) continue;
                    string qs;
                    int qu;
                    if (!Kv.Parse(bu).TryGetValue("seq", out qs) || !int.TryParse(qs, out qu)) continue;
                    if (qu <= lastSeqU && qu > lastSeqU - 100) continue;
                    lastSeqU = qu;
                    got++;
                    nick = Kv.NickOf(bu) ?? nick;
                    wire.DzSeenText(bu);       // 第二位选手：主机转来的包（带主机的 dzv / dzh）
                    outq.Push(bu);
                    continue;
                }
                if (data.Length > 5 && data[0] == 'P' && data[1] == 'B' && data[2] == 'Z' && data[3] == 'W' && data[4] == '|')
                {
                    if (!specMode) continue;
                    int nl = Array.IndexOf(data, (byte)'\n');
                    if (nl < 0) continue;
                    var body = wire.Verify(data, nl + 1, data.Length - nl - 1, b => { });
                    if (body == null || wire.Control(body)) continue;
                    var d = Kv.Parse(body);
                    string seqS, src;
                    int seq;
                    if (!d.TryGetValue("seq", out seqS) || !int.TryParse(seqS, out seq) || !d.TryGetValue("src", out src)) continue;
                    int ls;
                    if (!srcSeq.TryGetValue(src, out ls)) ls = -1;
                    if (seq <= ls && seq > ls - 100) { Stale++; continue; }
                    if (ls >= 0 && seq > ls + 1) gap += seq - ls - 1;
                    srcSeq[src] = seq;
                    if (src == "h") { SrcH++; nick = Kv.NickOf(body) ?? nick; } else SrcC++;
                    got++;
                    outq.Push(body);
                    continue;
                }
                var f = Kv.Utf8.GetString(data).Split('|');
                if (f.Length < 3 || f[0] != WireTag.S) continue;
                int n;
                if (f[1] == "WATCHOK")
                {
                    Error = "";
                    if (f.Length > 3 && int.TryParse(f[3], out n)) Watchers = n;
                    if (f.Length > 4 && int.TryParse(f[4], out n)) QPos = n;
                }
                else if (f[1] == "SECOND" && f.Length > 3)
                {
                    bool on = f[3] == "1";
                    if (on == specMode) { lastSeqU = -1; var cb = OnRole; if (cb != null) cb(on ? "client" : "spec"); }
                }
                else if (f[1] == "YOURTURN" && f.Length > 3 && TurnToken == null)
                {
                    TurnToken = f[3];
                    log(L.T("轮到你上场了", "Your turn to play"));
                    NetLog.W("排队：服务器叫我上场");
                }
                else if (f[1] == "ERR")
                {
                    var why = f.Length > 3 ? f[3] : "";
                    var e = why == "nofound" ? L.T("大厅里没有这个房间（" + roomId + "）", "No such room (" + roomId + ")")
                          : why == "nowatch" ? L.T("这个房间的主机是旧版，不能观战", "The host's version does not support spectating")
                          : why == "norelay" ? L.T("这台大厅服务器没开中转，不能观战", "This lobby server has no relay, so no spectating")
                          : why == "watchfull" ? L.T("观战人数满了", "Too many spectators")
                          : why == "ranked" ? L.T(GameInfo.RankedLongZh + "房间不能观战", "Ranked rooms can't be watched")
                          : L.T("大厅服务器报错：", "Lobby server error: ") + why;
                    if (e != Error) { Error = e; log(e); NetLog.W("观战：" + e); }
                }
            }
            outq.Flush();
            return got;
        }
    }

    // 数值表（标准数值基准 + 武器平衡）从大厅服务器拉。**0.34（最终方案 4）起不再自动拉**：只有玩家在面板点"获取服务器数值表"
    // （cmd=cfgfetch，Lua 那边先弹二次确认）才问一次 4N|CFGQ|<我有的哈希>，5 秒没回再问，20 秒没回就放弃。
    // 服务器回 4N|CFG|<哈希>|<第几块>|<共几块>|<内容>（内容里本来就有 |，只按前 5 个 | 切）；共 0 块 = 我的已经是最新 / 服务器没有（哈希 -）。
    // 收齐、FNV-1a 哈希对得上才写 net\srvcfg.txt（h= / s=），Lua 启动和每场开局前读它。结果写 lobby.txt cfgst=（面板显示）、cfgh= / cfgat=（现有缓存的哈希 / 时间）。
    class CfgFetch
    {
        UdpClient sock;
        IPEndPoint server;
        ServerPick pick;
        string serverText = null, have = "", partsHash = null;
        string[] parts;
        DateTime askedAt = DateTime.MinValue, startedAt = DateTime.MinValue;
        public const int RetrySec = 5, GiveUpSec = 20;
        public volatile bool Want;              // 面板要求拉一次
        public volatile string Status = "";     // 给面板：空 / 正在获取 / 结果
        public string Have { get { return have; } }
        public long HaveAt;                     // srvcfg.txt 的修改时间（unix 秒），没有 = 0

        public static string Fnv(string s)
        {
            uint h = 0x811c9dc5;
            foreach (var b in Kv.Utf8.GetBytes(s)) { h ^= b; h *= 0x01000193; }
            return h.ToString("x8");
        }

        public void Request()
        {
            Want = true;
            askedAt = DateTime.MinValue;
            startedAt = DateTime.UtcNow;
            Status = L.T("正在向大厅服务器要数值表…", "Asking the lobby server for the table...");
        }

        public void Poll(string addr, string dir)
        {
            var now = DateTime.UtcNow;
            addr = (addr ?? "").Trim();
            if (addr != serverText)
            {
                serverText = addr;
                server = null;
                pick = null;
                Close();
                have = ReadHave(dir);
            }
            if (!Want)
            {
                if (sock != null) Drain(dir, now);     // 迟到的回包：照样收（已经是最新的那种不写盘）
                return;
            }
            if (addr.Length == 0) { Want = false; Status = L.T("没填大厅服务器", "No lobby server set"); return; }
            if (server == null)
            {
                server = LobbyServer.Resolve(addr);
                if (server == null) { Want = false; Status = L.T("大厅服务器地址解析不了", "Cannot resolve the lobby server"); return; }
            }
            if (sock == null)
            {
                try
                {
                    sock = NetBind.QueryUdp(server);     // IPv4 / IPv6 都能发
                    try { sock.Client.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null); } catch (Exception) { }
                    pick = new ServerPick(server, sock);
                }
                catch (Exception ex) { sock = null; Want = false; Status = L.T("开不了端口：", "Cannot open a socket: ") + ex.Message; return; }
            }
            Drain(dir, now);
            if (!Want) return;
            if ((now - startedAt).TotalSeconds > GiveUpSec)
            {
                Want = false;
                Status = L.T("大厅服务器没回应（旧版服务器 / 没开 --cfg）", "The lobby server did not answer (old server / no --cfg)");
                NetLog.W("数值表：" + Status);
                return;
            }
            if ((now - askedAt).TotalSeconds >= RetrySec)
            {
                askedAt = now;
                var b = Kv.Utf8.GetBytes(WireTag.S + "|CFGQ|" + (have == "" ? "-" : have));
                pick.SendQuery(sock, b);     // 还没定哪一族时两个地址都问
            }
        }

        void Drain(string dir, DateTime now)
        {
            while (true)
            {
                int avail;
                try { avail = sock.Available; } catch (Exception) { break; }
                if (avail <= 0) break;
                IPEndPoint from = null;
                byte[] data;
                try { data = sock.Receive(ref from); } catch (Exception) { break; }
                from = NetBind.Norm(from);
                if (server == null || pick == null || !pick.Is(from)) continue;
                if (pick.Got(from)) server = pick.Cur;
                if (!pick.IsCur(from)) continue;     // 另一族迟到的回包不要（两边都回了一整份）
                var f = Kv.Utf8.GetString(data).Split(new[] { '|' }, 6);
                if (f.Length < 6 || f[0] != WireTag.S || f[1] != "CFG") continue;
                int i, n;
                if (!int.TryParse(f[3], out i) || !int.TryParse(f[4], out n)) continue;
                if (n == 0)
                {
                    if (!Want) continue;
                    Want = false;
                    Status = f[2] == "-" ? L.T("大厅服务器上没有数值表", "The lobby server has no table")
                           : L.T("已经是最新（", "Already up to date (") + f[2] + L.T("）", ")");
                    if (f[2] != have && f[2] != "-") NetLog.W("数值表：服务器说是 " + f[2] + "，本地缓存 " + (have == "" ? "（没有）" : have));
                    continue;
                }
                if (n > 200 || i < 1 || i > n) continue;
                if (partsHash != f[2] || parts == null || parts.Length != n) { partsHash = f[2]; parts = new string[n]; }
                parts[i - 1] = f[5];
                bool all = true;
                foreach (var x in parts) if (x == null) { all = false; break; }
                if (!all) continue;
                var text = string.Concat(parts);
                parts = null;
                if (Fnv(text) != partsHash) { NetLog.W("数值表：服务器发来的收齐了但哈希对不上（" + Fnv(text) + " ≠ " + partsHash + "），不用"); Status = L.T("收到的表坏了，没用", "Received table is corrupt; ignored"); Want = false; continue; }
                try
                {
                    var tmp = Path.Combine(dir, "srvcfg.txt.tmp");
                    File.WriteAllText(tmp, "h=" + partsHash + "\ns=" + text + "\nend=1\n", Kv.Utf8);
                    var dst = Path.Combine(dir, "srvcfg.txt");
                    if (File.Exists(dst)) File.Delete(dst);
                    File.Move(tmp, dst);
                    have = partsHash;
                    HaveAt = (long)Link.UnixNow();
                    Status = L.T("已更新：", "Updated: ") + have + L.T("（", " (") + text.Length + L.T(" 字节）", " bytes)");
                    NetLog.W("数值表：从服务器拿到 " + have + "（" + text.Length + " 字节），写进 srvcfg.txt");
                }
                catch (Exception ex) { NetLog.W("数值表：写 srvcfg.txt 失败：" + ex.Message); Status = L.T("写不进 srvcfg.txt：", "Cannot write srvcfg.txt: ") + ex.Message; }
                Want = false;
            }
        }

        string ReadHave(string dir)
        {
            try
            {
                var f = Path.Combine(dir, "srvcfg.txt");
                HaveAt = File.Exists(f) ? (long)(File.GetLastWriteTimeUtc(f) - new DateTime(1970, 1, 1)).TotalSeconds : 0;
                foreach (var line in File.ReadAllLines(f, Kv.Utf8))
                    if (line.StartsWith("h=")) return line.Substring(2).Trim();
            }
            catch (Exception) { }
            return "";
        }

        public void Close() { if (sock != null) { try { sock.Close(); } catch (Exception) { } sock = null; } }
    }

    class LobbyList
    {
        UdpClient sock;
        IPEndPoint server;
        ServerPick pick;
        string serverText = "";
        DateTime lastAsk = DateTime.MinValue, lastAnswer = DateTime.MinValue;
        List<string[]> rooms = new List<string[]>();   // {房间号, 名字, 地图, 已满[, 所在服务器（空 = 这台）]}
        public string Error = "";

        // 手输房间号没有列表缓存时，先确定协议 / 桥接策略，不能猜成旧版 UDP 房。
        public static string[] Lookup(string addr, string code)
        {
            var ep = LobbyServer.Resolve(addr);
            if (ep == null) return null;
            try
            {
                using (var query = NetBind.QueryUdp(ep))
                {
                    query.Client.ReceiveTimeout = 500;
                    var route = new ServerPick(ep, query);
                    var request = Kv.Utf8.GetBytes(WireTag.S + "|LIST|" + code.Trim().ToUpperInvariant());
                    for (int attempt = 0; attempt < 4; attempt++)
                    {
                        route.SendQuery(query, request);
                        try
                        {
                            IPEndPoint from = null;
                            var data = query.Receive(ref from);
                            if (!route.Is(NetBind.Norm(from))) continue;
                            var lines = Kv.Utf8.GetString(data).Split('\n');
                            if (lines[0] != WireTag.S + "|ROOMS") continue;
                            for (int i = 1; i < lines.Length; i++)
                            {
                                var row = lines[i].Split('\t');
                                if (row.Length >= 4 && string.Equals(row[0].Trim(), code.Trim(), StringComparison.OrdinalIgnoreCase)) return row;
                            }
                            return null;
                        }
                        catch (SocketException) { }
                    }
                }
            }
            catch (Exception ex) { NetLog.W("查询入房策略失败：" + ex.Message); }
            return null;
        }

        public List<string[]> Poll(string addr)
        {
            var now = DateTime.UtcNow;
            if (addr != serverText)
            {
                serverText = addr;
                server = null;
                pick = null;
                Close();     // 换服务器换 socket（可能换地址族）
                rooms = new List<string[]>();
                lastAnswer = DateTime.MinValue;
                lastAsk = DateTime.MinValue;
                startedAt = DateTime.MinValue;
                listOk = listQuietLogged = false;
                Error = "";
            }
            if (server == null && (now - lastAsk).TotalSeconds > 5)
            {
                lastAsk = now;
                server = LobbyServer.Resolve(addr);
                if (server == null)
                {
                    Error = addr.Trim().Length == 0 ? L.T("先在设置里填大厅服务器地址（可自己架设）", "Set or host a lobby server first")
                                                     : L.T("认不出大厅服务器地址：", "Can't resolve the lobby server: ") + addr;
                    return rooms;
                }
                lastAsk = DateTime.MinValue;
            }
            if (server == null) return rooms;
            if (sock == null)
            {
                try
                {
                    sock = NetBind.QueryUdp(server);     // IPv4 / IPv6 都能发
                    try { sock.Client.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null); } catch (Exception) { }
                }
                catch (Exception ex) { Error = ex.Message; return rooms; }
            }
            if (pick == null) pick = new ServerPick(server, sock);
            while (true)
            {
                int avail;
                try { avail = sock.Available; } catch (Exception) { break; }
                if (avail <= 0) break;
                IPEndPoint from = null;
                byte[] data;
                try { data = sock.Receive(ref from); } catch (Exception) { break; }
                from = NetBind.Norm(from);
                if (!pick.Is(from)) continue;     // 两个地址都认，先回的定下来
                if (pick.Got(from)) { server = pick.Cur; NetLog.W("房间列表：大厅服务器的 " + ServerPick.Fam(server) + " 地址先回应，改用它"); }
                if (!pick.IsCur(from)) continue;
                var lines = Kv.Utf8.GetString(data).Split('\n');
                if (lines[0] != WireTag.S + "|ROOMS") continue;
                var list = new List<string[]>();
                for (int i = 1; i < lines.Length; i++)
                {
                    var p = lines[i].Split('\t');
                    if (p.Length >= 4) list.Add(p);
                }
                rooms = list;
                if (!listOk) { listOk = true; NetLog.W("房间列表：大厅服务器有回应（" + list.Count + " 个房间）"); }
                lastAnswer = now;
                Error = "";
            }
            if ((now - lastAsk).TotalSeconds > 2)
            {
                lastAsk = now;
                var b = Kv.Utf8.GetBytes(WireTag.S + "|LIST");
                pick.SendQuery(sock, b);     // 还没定哪一族时两个地址都问
            }
            if (startedAt == DateTime.MinValue) startedAt = now;
            // 刚开始问的 4 秒内不报；之后 6 秒没回答 = 服务器没开 / 地址填错 / 被防火墙挡
            if ((now - startedAt).TotalSeconds > 4 && (now - lastAnswer).TotalSeconds > 6)
            {
                Error = L.T("大厅服务器没回应：", "The lobby server is not answering: ") + LobbyServer.Show(serverText, server);
                rooms = new List<string[]>();
                if (listOk || !listQuietLogged)
                {
                    listOk = false; listQuietLogged = true;
                    NetLog.W("房间列表：大厅服务器没回应（" + (lastAnswer == DateTime.MinValue ? "一直" : "6 秒") + "没回答列表请求；服务器 "
                             + NetLog.Ip(server) + "）");
                }
            }
            return rooms;
        }

        DateTime startedAt = DateTime.MinValue;
        bool listOk, listQuietLogged;     // net_conn.log 只记有回应 / 没回应的变化

        // 第一份房间列表还没回来（也没报错）：面板显示"正在获取房间…"而不是"没有房间"
        public bool Listing { get { return serverText.Trim().Length > 0 && lastAnswer == DateTime.MinValue && Error.Length == 0; } }
        // 面板打开房间列表页时：下次 Poll 马上问，不等 2 秒
        public void Refresh() { lastAsk = DateTime.MinValue; }

        public void Close() { if (sock != null) { try { sock.Close(); } catch (Exception) { } sock = null; } }
    }
}
