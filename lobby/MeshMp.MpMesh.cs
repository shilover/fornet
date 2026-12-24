// MeshMp.cs 拆出来的部分（拆分大文件，docs/SPLIT_FILES.md）：代码原样搬过来，没改。
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ForNet
{

    // 每个联机会话一个；Link / BridgeLink 把"发到句柄"和"交给游戏"两个动作接进来
    sealed partial class MpMesh
    {
        public const double HelloEvery = 0.5, PingEvery = 1.0, ProbeEvery = 1.0, IntroEvery = 3.0;
        public const int MaxRelayPairs = 6;       // 每人最多帮几对中转（11-15 房间放到 12 人、对数从 15 到 66，3 → 6）
        public const double SwitchMargin = 40.0;  // 经中转的往返比直连好 40ms（单程 20ms）才考虑切
        public const int SwitchTicks = 2;         // 连续 2 秒都更好才切，别来回跳
        public const double HostLostAfter = 6.0;  // 6 秒没收到房主任何包（直连或中转都算）就当房主离开
        public const double HostLostFastAfter = 2.5; // 2.5 秒没收到房主包且有其他成员也证实收不到时快速换房主
        // 只有我一个人收不到房主（没别人能证实）时等这么久才接任：房主那台卡一下（读档 / 游戏初始化平台接口，12-11 实测 7.7 秒，
        // 连联机程序的收包线程也卡住）时原来 6 秒就换，客机自己开了新房、房主还以为人在。房主正常退出会发告别，不用等这个
        public const double HostLostSoloAfter = 15.0;
        public const double FormerHostGrace = 6.0;   // 我接任后旧房主在名单里再留这么久：它卡完回来能收到新房主宣称、自己降为普通玩家

        public int MyPid;
        public bool IsHost;
        public int HostPid = 1;
        public int Epoch = 0;
        public int MpMax = 4;
        public int MpSeen = 1;
        public string MpRoster = "";
        // Last explicit policy observed from the authenticated authoritative host.
        public string LastHostPidEpoch;
        public Action<int, int> OnHostChanged;
        public Action<int, int, string> OnRosterUpdated;
        DateTime lastMpBroadcast = DateTime.MinValue;
        readonly DateTime bornAt = DateTime.UtcNow;
        public ulong SelfSid = 0UL;
        // 隐藏我的 IP：netcfg hideip=1。开了以后房主介绍我时不带地址（addr / lan / sid），我也不主动直连房主以外的人；
        // 我和别人之间的包都经房主转发。只有房主（和换房主后的新房主）知道我的 IP。我当房主时不起作用（大家本来就要连房主）。
        public static volatile bool HideIpPref;
        // 本机公网 IPv6 端点（握手里报 v6=，房主介绍自己时带上）；没有公网 IPv6 / 关了 IPv6 / 开了隐藏 IP = ""。只问路由不发包，缓存 30 秒
        static IPAddress v6Cache;
        static DateTime v6CacheAt = DateTime.MinValue;
        public static string V6Ep(int port)
        {
            if (!NetBind.V6 || NetBind.Loopback || HideIpPref || port <= 0) return "";
            string force = WireTag.Env("TEST_V6SELF");     // 测试用
            if (!string.IsNullOrEmpty(force)) return Addr.Fmt(new IPEndPoint(IPAddress.Parse(force), port));
            if ((DateTime.UtcNow - v6CacheAt).TotalSeconds > 30) { v6Cache = Addr.OutboundV6(); v6CacheAt = DateTime.UtcNow; }
            return v6Cache == null ? "" : Addr.Fmt(new IPEndPoint(v6Cache, port));
        }
        public static string V6HelloLine(int port)
        {
            string a = V6Ep(port);
            return a.Length > 0 ? "v6=" + a + "\n" : "";
        }
        public bool HideMe = HideIpPref;
        public volatile bool HostHidden;     // 客户端：当前房主是否开了"隐藏我的 IP"
        public volatile bool MpInMatch;      // 客户端：房主通知房间当前是否在进行多人混战对局
        volatile bool hostInMatch, hostInMatchDirty;
        public void SetHostInMatch(bool inMatch)
        {
            bool v = inMatch && !DuelOn;
            if (hostInMatch == v) return;
            hostInMatch = v;
            hostInMatchDirty = true;
        }
        public bool IsHostHidden()
        {
            if (HostHidden) return true;
            lock (sync)
            {
                MpPeerState hp;
                if (peers.TryGetValue(HostPid, out hp) && hp.Hidden) return true;
            }
            return false;
        }
        public void RetargetJoinHost(object newEp)
        {
            if (IsHost || hostConfirmed || newEp == null) return;
            lock (sync)
            {
                MpPeerState ph;
                if (peers.TryGetValue(HostPid, out ph))
                {
                    ph.Handle = newEp;
                    ph.DirectHandle = newEp;
                    ph.AltHandle = null;
                    ph.Addr = newEp.ToString();
                }
                HostAddr = newEp.ToString();
            }
        }
        // 和 p 之间只能经房主转发：我不是房主、p 不是房主，且我或 p 开了隐藏
        bool RelayOnly(MpPeerState p) { return !IsHost && p.Pid != HostPid && p.Pid != waitNewHost && HostPid > 0 && (HideMe || p.Hidden); }     // 等候选房主宣布时先直连它（它接任后要连得上我）
        int RelayOf(MpPeerState p) { return RelayOnly(p) ? HostPid : (p.Route == PeerRoute.Via ? p.RelayPid : BestRelay(p)); }
        public string SelfName = "";
        public Func<string, byte[]> Seal;
        public Action<object, byte[]> SendRaw;
        public Func<int, string, ulong, object> EnsureHandle;   // 桥接平台：按 sid 连/等；LAN：解析 addr
        public Action<string> Deliver;           // 状态包交给本机游戏（已带 src）
        public Action<string> DeliverRel;        // 可靠事件交给本机游戏
        public Func<int, string, bool> ServerRelay;   // 服务器房：直连不通时经服务器中转（返回是否已发）
        public Action<int, string> OnHumanStateForAi; // 房主：收到人类玩家状态包，转喂本机 AI
        public Action<int> OnPeerLeftForAi;           // 房主：玩家离开/超时，清理 AI 里的旧玩家状态
        public Action<int> OnYieldAiForHuman;         // 房主：满员新人加入时让出最高编号 AI（参数 = 被踢的 AI 编号）

        readonly HashSet<int> aiPids = new HashSet<int>();
        public bool IsAiPid(int pid) { lock (sync) return aiPids.Contains(pid); }
        public int AiCount() { lock (sync) return aiPids.Count; }
        public List<int> AiPids()
        {
            lock (sync)
            {
                var l = new List<int>(aiPids);
                l.Sort();
                return l;
            }
        }
        string AiPidsCsvLocked()
        {
            if (aiPids.Count == 0) return "";
            var l = new List<int>(aiPids);
            l.Sort();
            var sb = new StringBuilder();
            for (int i = 0; i < l.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(l[i]);
            }
            return sb.ToString();
        }
        public string AiPidsCsv() { lock (sync) return AiPidsCsvLocked(); }
        public int HumanPeerCount()
        {
            lock (sync)
            {
                int c = 0;
                foreach (var p in peers.Values) if (!p.IsAi && p.Pid != MyPid) c++;
                return c;
            }
        }
        public void AddAiPlayer(int pid, string nick)
        {
            if (!IsHost || pid <= 0 || pid == MyPid) return;
            lock (sync)
            {
                MpPeerState p;
                if (!peers.TryGetValue(pid, out p)) { p = new MpPeerState { Pid = pid }; peers[pid] = p; }
                p.IsAi = true;
                p.Nick = nick ?? ("[AI] " + pid);
                p.LastStateAt = DateTime.UtcNow;
                aiPids.Add(pid);
            }
        }
        public void RemoveAiPlayer(int pid)
        {
            lock (sync)
            {
                aiPids.Remove(pid);
                MpPeerState p;
                if (peers.TryGetValue(pid, out p) && p.IsAi) peers.Remove(pid);
            }
        }
        // 房间列表 / 好友页报的人数：对局外 AI 会被真人挤掉，不算人数（另带 ;ai=<个数> 给面板显示）；
        // 对局中不挤 AI，照旧算进去。不是房主 / 没有 AI = 原样。以前 房主 + 3 AI 报 4/4，列表标 [已满]、真人点不进
        public static int Listed(MpMesh m, int total)
        {
            if (m == null || !m.IsHost) return total;
            int ai = m.AiCount();
            if (ai <= 0 || m.hostInMatch) return total;
            return Math.Max(1, total - ai);
        }
        public static string ListedTag(MpMesh m)
        {
            if (m == null || !m.IsHost) return "";
            int ai = m.AiCount();
            return ai > 0 && !m.hostInMatch ? ";ai=" + ai : "";     // 对局中人数已含 AI，不另带
        }
        public static string Hosting(MpMesh m, int total, int max, string tag)
        {
            return Listed(m, total) + "/" + max + ";" + tag + ListedTag(m);
        }
        public bool TryYieldAiForHuman(int max)
        {
            int evicted = 0;
            lock (sync)
            {
                if (!IsHost || aiPids.Count == 0) return false;
                // 复测 2：对局进行中不挤 AI。挤了以后新人拿到 AI 的编号，房主那局的参加名单 / 击杀统计都按编号记，
                // 新人会直接顶着 AI 的参赛位和战绩上场（没按 先观战）；满员就和普通满员房一样进不来，这局打完再进
                if (hostInMatch) return false;
                int humanTotal = 1;
                foreach (var p in peers.Values) if (!p.IsAi && p.Pid != MyPid) humanTotal++;
                if (humanTotal >= max || humanTotal + aiPids.Count < max) return false;
                foreach (var id in aiPids) if (id > evicted) evicted = id;
                if (evicted <= 0) return false;
                aiPids.Remove(evicted);
                peers.Remove(evicted);
            }
            Log(L.T("多人：真人加入，让出 AI 位置 #", "Multi: human joined, yielding AI slot #") + evicted);
            if (OnYieldAiForHuman != null)
            {
                try { OnYieldAiForHuman(evicted); } catch (Exception) { }
            }
            return true;
        }
        void SetAiPidsFromHost(string csv)
        {
            var next = new HashSet<int>();
            if (!string.IsNullOrEmpty(csv))
            {
                foreach (var part in csv.Split(','))
                {
                    int id;
                    if (int.TryParse(part.Trim(), out id) && id > 0) next.Add(id);
                }
            }
            lock (sync)
            {
                aiPids.Clear();
                foreach (var id in next) aiPids.Add(id);
            }
        }
        public bool NeedVerifiedDirect;  // 服务器房：Handle 只是"介绍的地址"，收到对方包才算直连通
        public Action<int, string, string> ChatIn; // 房主：收到某位玩家的聊天
        public Func<string, int, bool> Dedupe;   // src + seq 去重（PeerTable.TakeSrcSeq）
        public Action<string> Log = delegate { };
        public bool Enabled;
        public long MpTx, MpRx, MpDual, MpFwd, MpDup;
        long mpDecoded, mpDecodeWait;
        public long MpDecoded { get { return System.Threading.Interlocked.Read(ref mpDecoded); } }
        public long MpDecodeWait { get { return System.Threading.Interlocked.Read(ref mpDecodeWait); } }
        readonly object receiveDiagSync = new object();
        readonly HashSet<int> decodedSeen = new HashSet<int>();
        readonly Dictionary<int, DateTime> decodeWaitLog = new Dictionary<int, DateTime>();
        public static volatile int BridgeModePref = 1;
        public bool BridgePrimary;
        public int HostBridgeMode = -1;
        public Func<byte[], string> Verify;
        int EffectiveBridgeMode { get { return IsHost ? BridgeModePref : HostBridgeMode; } }
        bool CanAutoBridgeCfg
        {
            get
            {
                return Enabled && !BridgePrimary && EffectiveBridgeMode == 1 && BridgeUp.On
                    && !HideMe && (Consent.All || Consent.Has("bridge_match")) && Modes.ShowBridge;
            }
        }
        bool CanAutoBridge { get { return CanAutoBridgeCfg && Bridge.Ready && Bridge.MyId != 0; } }
        bool buSub, buListening;
        DateTime lastBuInitAt = DateTime.MinValue;
        const int BuPortBase = 27200;
        const int BuNone = 0, BuAsked = 1, BuConnecting = 2, BuMeasuring = 3, BuActive = 4, BuDone = 5;
        static int BuPort(int pid) { return BuPortBase + pid; }
        static long MonoMs() { return (long)(System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency); }

        // ---- 离线测试用的"坏网络"：--mp-block a-b:开始秒:结束秒[:丢包率]
        // 只作用于 a、b 两人的直连（握手 / ping / 状态），经第三人的中转不受影响。
        static int blkA, blkB;
        static double blkStart, blkEnd, blkLoss;
        static DateTime blkAt = DateTime.UtcNow;
        static readonly Random blkRnd = new Random(12345);
        public static void SetBlock(string spec)
        {
            blkA = blkB = 0; blkStart = blkEnd = 0; blkLoss = 1.0;
            if (string.IsNullOrEmpty(spec)) return;
            try
            {
                var parts = spec.Split(':', ';');
                var pair = parts[0].Split('-');
                blkA = int.Parse(pair[0]); blkB = int.Parse(pair[1]);
                if (parts.Length > 1) blkStart = double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
                if (parts.Length > 2) blkEnd = double.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture);
                if (parts.Length > 3) blkLoss = double.Parse(parts[3], System.Globalization.CultureInfo.InvariantCulture);
                blkAt = DateTime.UtcNow;
            }
            catch (Exception) { blkA = blkB = 0; }
        }
        public static bool Blocked(int a, int b)
        {
            if (blkA == 0) return false;
            if (!((a == blkA && b == blkB) || (a == blkB && b == blkA))) return false;
            double t = (DateTime.UtcNow - blkAt).TotalSeconds;
            if (t < blkStart || t > blkEnd) return false;
            if (blkLoss >= 1.0) return true;
            lock (blkRnd) return blkRnd.NextDouble() < blkLoss;
        }

        readonly Dictionary<int, MpPeerState> peers = new Dictionary<int, MpPeerState>();
        readonly object sync = new object();
        readonly Dictionary<string, DateTime> relayUse = new Dictionary<string, DateTime>();
        DateTime lastIntro = DateTime.MinValue;
        DateTime lastWin = DateTime.MinValue;

        public MpPeerState Get(int pid)
        {
            lock (sync)
            {
                MpPeerState p;
                return peers.TryGetValue(pid, out p) ? p : null;
            }
        }

        public List<int> Pids() { lock (sync) return new List<int>(peers.Keys); }
        // 房里真人的 [编号, uid, 昵称]（有 uid 的才给）
        public List<string[]> MemberIds()
        {
            var r = new List<string[]>();
            lock (sync)
                foreach (var p in peers.Values)
                    if (!p.IsAi && !string.IsNullOrEmpty(p.Uid)) r.Add(new[] { p.Pid.ToString(), p.Uid, p.Nick ?? "" });
            return r;
        }
        public int Count { get { lock (sync) return peers.Count; } }
        public void Remove(int pid)
        {
            bool fire = false;
            lock (sync)
            {
                MpPeerState p;
                if (peers.TryGetValue(pid, out p))
                {
                    fire = !p.IsAi && pid != MyPid;
                    peers.Remove(pid);
                }
            }
            if (fire && IsHost && OnPeerLeftForAi != null)
            {
                try { OnPeerLeftForAi(pid); } catch (Exception) { }
            }
        }
        public void Clear() { lock (sync) peers.Clear(); }

        // 局域网端点只对真的局域网地址有用；127.0.0.1 是测试回环，跨机时连不过去，别拿它绕
        static bool UsableLan(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            var ep = Addr.ParseEp(s);     // "[v6]:端口" 也认；链路本地 IPv6 要带网卡号，跨机用不上
            if (ep == null) return false;
            var ip = ep.Address;
            return !IPAddress.IsLoopback(ip) && !ip.IsIPv6LinkLocal && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any);
        }

        // 房主：玩家加入 / 玩家地址变了。addr = LAN 的 ip:端口；BridgeId 只在桥接平台用
        public void AddPlayer(int pid, object handle, string addr, ulong sid, string nick, string lan = "", bool hidden = false, string v6 = "")
        {
            if (pid <= 0 || pid == MyPid) return;
            lock (sync)
            {
                MpPeerState p;
                if (!peers.TryGetValue(pid, out p)) { p = new MpPeerState(); p.Pid = pid; peers[pid] = p; }
                // 同一个人从另一族地址（已记成 AltHandle）又发来加入握手：不拿它顶掉当前那条。以前会把 Handle 换成另一族、
                // 原来那条（对方实际发状态包用的）就谁也不认了：它的状态包全被当成陌生地址丢掉，房主看不到这个人的替身（1122 日志 RXPR8J）
                if (handle != null && p.Handle != null && IsAltOnly(p, handle)) { p.LastAltRx = DateTime.UtcNow; handle = null; }
                if (handle != null) { p.Handle = handle; p.DirectVerified = true; p.LastDirectRx = DateTime.UtcNow; }     // 房主接住的控制连接本身就是可用的直连边
                if (!string.IsNullOrEmpty(addr)) p.Addr = addr;
                if (UsableLan(lan)) p.LanAddr = lan;
                if (UsableV6(v6)) p.V6Addr = v6;
                if (sid != 0UL) p.BridgeId = sid;
                if (!string.IsNullOrEmpty(nick)) p.Nick = nick;
                if (hidden && !p.Hidden) { p.Hidden = true; Log(L.T("多人网状：", "Mesh: ") + pid + L.T(" 开了隐藏 IP，不介绍它的地址", " hides its IP; its address is not introduced")); }
                if (string.IsNullOrEmpty(p.Token)) p.Token = PairToken(MyPid, pid);
                if (p.Rel == null) MakeRel(p);
            }
        }

        // 客户端：收到房主介绍（或自己先知道房主端点）
        public int AddIntro(int pid, string addr, ulong sid, string token, object handle, string lan = "", bool hidden = false, string v6 = "")
        {
            if (pid <= 0 || pid == MyPid) return 0;
            lock (sync)
            {
                MpPeerState p;
                if (!peers.TryGetValue(pid, out p)) { p = new MpPeerState(); p.Pid = pid; peers[pid] = p; }
                if (!string.IsNullOrEmpty(addr)) p.Addr = addr;
                if (UsableLan(lan)) p.LanAddr = lan;
                if (UsableV6(v6)) p.V6Addr = v6;
                if (sid != 0UL) p.BridgeId = sid;
                if (!string.IsNullOrEmpty(token)) p.Token = token;
                if (handle != null) p.Handle = handle;
                if (hidden) p.Hidden = true;
                if (p.Rel == null) MakeRel(p);
                return 1;
            }
        }

        // 桥接平台：连接回调里认出了对端，把直连句柄补上（控制连接走 Handle，另开的直连走 DirectHandle）
        public void SetDirectHandle(int pid, object handle)
        {
            lock (sync)
            {
                MpPeerState p;
                if (peers.TryGetValue(pid, out p) && handle != null) p.DirectHandle = handle;
            }
        }

        public bool HasHandle(object h)
        {
            return ByHandle(h) != null;
        }

        public int PidByHandle(object h)
        {
            MpPeerState p = ByHandle(h);
            return p == null ? 0 : p.Pid;
        }

        // 桥接平台：两个玩家之间的直连句柄断了。清掉这一对的两个句柄，下一次 Tick 让 EnsureHandle 重连
        // （编号小的一侧负责重连；另一侧等它连过来）。控制连接（房主那条）不走这里。
        public void DropDirectHandle(object h)
        {
            if (h == null) return;
            lock (sync)
            {
                foreach (var p in peers.Values)
                {
                    bool hit = false;
                    if (h.Equals(p.DirectHandle)) { p.DirectHandle = null; hit = true; }
                    if (h.Equals(p.Handle)) { p.Handle = null; hit = true; }
                    if (h.Equals(p.AltHandle)) { p.AltHandle = null; hit = true; }
                    if (!hit) continue;
                    p.DirectVerified = false;
                    p.DirectRtt = -1;
                    p.DirectLoss = 0;
                    p.DirectMaxLoss = 0;
                    p.DirectMiss = 0;
                    p.ResetWin();
                    p.LastHelloAt = DateTime.MinValue;
                    p.LastEnsureAt = DateTime.MinValue;
                }
            }
        }

        public int PidByBridge(ulong sid)
        {
            if (sid == 0UL) return 0;
            lock (sync)
            {
                foreach (var kv in peers) if (kv.Value.BridgeId == sid) return kv.Key;
            }
            return 0;
        }

        void MakeRel(MpPeerState p)
        {
            p.Rel = new RelChannel(b => SendRel(p, b));
            p.Rel.OnDeliver = ev =>
            {
                if (IsHost)
                {
                    if (ev.StartsWith("chat ", StringComparison.Ordinal) && ChatIn != null)
                        ChatIn(p.Pid, p.Nick, ev.Substring(5));
                    // 玩家要房主的数值表（cfgreq <哈希>）：交给房主自己的游戏，它发回的 cfg 块由 Program 广播给全房
                    else if (ev.StartsWith("cfgreq", StringComparison.Ordinal) && DeliverRel != null)
                        DeliverRel(ev);
                    // 选手这一场的规则整串（rfpx）：交给房主自己的游戏（房主当选手时对手是它）；对决模式再转给其他人
                    // （多人模式只比房主的，不转：不然别人的整串会盖掉房主的）
                    else if (ev.StartsWith("rfpx ", StringComparison.Ordinal))
                    {
                        if (DeliverRel != null) DeliverRel(ev);
                        if (DuelOn) HostRelAll(ev, p.Pid);
                    }
                }
                else if (DeliverRel != null) DeliverRel(ev);
            };
            p.Rel.Log = delegate { };
        }

        static string PairToken(int a, int b, int salt)
        {
            int lo = Math.Min(a, b), hi = Math.Max(a, b);
            uint h = 2166136261u;
            string s = "mpmesh/" + salt + "/" + lo + "/" + hi;
            for (int i = 0; i < s.Length; i++) { h ^= s[i]; h *= 16777619u; }
            return h.ToString("x8");
        }

        readonly int tokenSalt = 0;
        string PairToken(int a, int b) { return PairToken(a, b, tokenSalt); }

        // 房主：把每一对玩家的介绍信重发一遍（新玩家进来 / 3 秒一次兜底）
        public void SendIntros(DateTime now, bool force)
        {
            if (!IsHost || MyPid <= 0) return;
            lock (sync)
            {
                if (!force && (now - lastIntro).TotalSeconds < IntroEvery) return;
                lastIntro = now;
                int[] ids = new int[peers.Count];
                int n = 0;
                foreach (var k in peers.Keys) ids[n++] = k;
                Array.Sort(ids);
                for (int i = 0; i < n; i++)
                {
                    MpPeerState p = peers[ids[i]];
                    if (p.IsAi || p.Handle == null) continue;
                    if (formerHostPid != 0 && p.Pid == formerHostPid) continue;
                    SendIntroTo(p, HostPid, HostAddrFor(p), SelfSid, PairToken(HostPid, p.Pid), HostAddrFor(p), false, HideMe ? "" : MyV6Addr);
                    for (int j = 0; j < n; j++)
                    {
                        if (i == j) continue;
                        MpPeerState q = peers[ids[j]];
                        if (q.IsAi) continue;
                        if (formerHostPid != 0 && q.Pid == formerHostPid) continue;
                        if (q.Hidden) SendIntroTo(p, q.Pid, "", 0UL, PairToken(p.Pid, q.Pid), "", true);     // 不给地址，只给口令（换房主后新房主要认它的握手）
                        else SendIntroTo(p, q.Pid, q.Addr, q.BridgeId, PairToken(p.Pid, q.Pid), q.LanAddr, false, q.V6Addr);
                    }
                }
            }
        }

        public string HostAddr = "";      // LAN：房主的 ip:端口；桥接平台空
        // 按玩家算房主地址（IPv6 玩家要拿到房主的 IPv6 地址，IPv4 玩家拿 IPv4 的）；没设 / 算不出退回 HostAddr
        public Func<object, string> HostAddrOf;
        string HostAddrFor(MpPeerState p)
        {
            string a = null;
            if (HostAddrOf != null && p.Handle != null) { try { a = HostAddrOf(p.Handle); } catch (Exception) { a = null; } }
            if (string.IsNullOrEmpty(a)) a = HostAddr;
            return string.IsNullOrEmpty(a) ? "127.0.0.1:0" : a;
        }

        void SendIntroTo(MpPeerState to, int peerPid, string addr, ulong sid, string token, string lan, bool hidden = false, string v6 = "")
        {
            if (to.Handle == null) return;
            var sb = new StringBuilder();
            sb.Append(WireTag.P + "MPMESH\npeer=").Append(peerPid).Append('\n');
            if (!string.IsNullOrEmpty(addr) && addr != "127.0.0.1:0") sb.Append("addr=").Append(addr).Append('\n');
            if (!string.IsNullOrEmpty(lan) && lan != "127.0.0.1:0" && lan != addr) sb.Append("lan=").Append(lan).Append('\n');
            if (!hidden && UsableV6(v6) && v6 != addr) sb.Append("v6=").Append(v6).Append('\n');     // 另一条候选线（旧版不认这个键，忽略）
            if (sid != 0UL) sb.Append("sid=").Append(sid).Append('\n');
            sb.Append("token=").Append(token).Append('\n');
            if (hidden) sb.Append("hid=1\n");
            TrySend(to.Handle, sb.ToString());
        }

        void TrySend(object handle, string body)
        {
            if (handle == null || Seal == null) return;
            if (!BridgePrimary && handle is uint)
            {
                uint bh = (uint)handle;
                if (bh != 0) { try { Bridge.SendTo(bh, Seal(body), 1); } catch (Exception) { } }
                return;
            }
            if (SendRaw == null) return;
            try
            {
                // 12-02 大包分片：只对说过 mfr=1 的对端切（旧版不会拼，照旧整包发）
                if (!TestNoFrag && body.Length > 600 && Kv.Utf8.GetByteCount(body) > FragOut.Bytes)
                {
                    MpPeerState fp = ByHandle(handle);
                    if (fp != null && fp.FragOk)
                    {
                        var parts = FragOut.Split(body, FragOut.Bytes);
                        if (parts != null)
                        {
                            if (!fragLogged) { fragLogged = true; NetLog.W("多人：状态包超过 " + FragOut.Bytes + " 字节，对 " + fp.Pid + " 号等会拼的对端分片发送（" + parts.Count + " 片）"); }
                            FragTx++;
                            foreach (var x in parts) SendRawT(handle, Seal(x));
                            return;
                        }
                    }
                }
                SendRawT(handle, Seal(body));
            }
            catch (Exception) { }
        }
        // 测试：<前缀>TEST_MAXUDP=N 模拟丢分片的线路（超过 N 字节的 UDP 包直接丢）；<前缀>TEST_NOFRAG=1 = 不分片（旧行为）
        public static readonly int TestMaxUdp = ParseInt(WireTag.Env("TEST_MAXUDP"));
        public static readonly bool TestNoFrag = WireTag.Env("TEST_NOFRAG") == "1";
        static int ParseInt(string v) { int n; return int.TryParse(v, out n) ? n : 0; }
        void SendRawT(object handle, byte[] b)
        {
            if (TestMaxUdp > 0 && b.Length > TestMaxUdp && !(handle is uint)) return;
            SendRaw(handle, b);
        }
        bool fragLogged;
        public long FragTx;

        string StripSrc(string body)
        {
            var sb = new StringBuilder(body.Length + 16);
            foreach (var raw in body.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length == 0 || line.StartsWith("src=", StringComparison.Ordinal)) continue;
                sb.Append(line).Append('\n');
            }
            return sb.ToString();
        }

        static bool Critical(string body)
        {
            return body.IndexOf("\nmpd=", StringComparison.Ordinal) >= 0 || body.StartsWith("mpd=", StringComparison.Ordinal)
                || body.IndexOf("\nmpm=", StringComparison.Ordinal) >= 0 || body.StartsWith("mpm=", StringComparison.Ordinal);
        }

        // 每个玩家的状态包：发给每个对端（直连或经第三人）。mpd= / mpm= 关键字段、或直连丢包高时两条都发
        public void BroadcastState(string body)
        {
            if (!Enabled || MyPid <= 0 || string.IsNullOrEmpty(body)) return;
            // 对决观众不发状态包（DuelBroadcastState 里也挡着）：别先编码，不然 mpdz= 把没发出去的包算成"实发完整包"
            //（多人会话 11-15 复测：观众 mpdz=0:3680874/3680874，看着像观众一直在发完整包）
            // 只在一场开打后（live：倒计时 / 交手 / 回合之间）这样挡。待机、叫好选手等两人准备、一场结束时照常发给每个人，
            // 进房的人互相看得见（以前空闲时谁都不是选手、谁都不发，房里的人一个都看不到）
            bool duelPair = DuelOn && DuelLive && (DuelFa > 0 || DuelFb > 0);
            if (duelPair && MyPid != DuelFa && MyPid != DuelFb) return;
            string tagged = StripSrc(DzEncode(StripSrc(body))) + "src=" + MyPid + "\n";
            bool crit = Critical(body);
            if (duelPair) { DuelBroadcastState(tagged, crit); return; }       // 新版 1v1：只发对手 + 转发机；观众不发
            List<MpPeerState> list;
            lock (sync) list = new List<MpPeerState>(peers.Values);
            for (int i = 0; i < list.Count; i++) { if (list[i].IsAi) continue; list[i].StateTx++; SendState(list[i], tagged, crit); }
        }

        // 房主代发本机托管的 AI 状态包：先交给自己的游戏，再发给其他真人成员
        public void BroadcastAiState(int aiPid, string body)
        {
            if (!Enabled || !IsHost || aiPid <= 0 || aiPid == MyPid || string.IsNullOrEmpty(body)) return;
            if (!IsAiPid(aiPid)) return;
            DeliverState(aiPid, body);
            if (DuelOn) return;
            string tagged = StripSrc(AiDzEncode(aiPid, StripSrc(body))) + "src=" + aiPid + "\n";
            bool crit = Critical(body);
            List<MpPeerState> list;
            lock (sync) list = new List<MpPeerState>(peers.Values);
            for (int i = 0; i < list.Count; i++) { if (list[i].IsAi || list[i].Pid == MyPid) continue; list[i].StateTx++; SendState(list[i], tagged, crit); }
        }

        // ---- 全互连状态包省流。
        // 沿用 的 SpecDelta / DzIn：我的状态流统一编一次码（发给每个人的是同一串包，转发机 / 经第三人转出去的也是），
        // 平时只发变了的字段（变了连发 5 包），每 2 秒或房里的人变了发一次完整包；收的那头在交给游戏之前按发送方编号拼回完整包，游戏脚本一点不改。
        // 协商：我的每个状态包、直连握手、延迟探测都带 mdz=1（我会拼）；房主的状态包另带 mdh=<0|1>（房间设置"联机省流"，netcfg dz=）。
        // 只在 房里每个真人都说过 mdz=1、而且房主开着 时才编码；有一个旧版 / 还没说过的（刚进来）就全发完整包。经房主中转、从不直连探测的人
        // 只能靠它自己的状态包报 mdz=1；对决观众不发状态包，又只经房主（隐藏 IP）的话以前这一房一直发完整包—— 改由房主在名单里担保（mdzl=）
        public volatile int HostMdh = -1;              // 房主最近一包里的 mdh=（-1 = 没说 / 旧版房主）
        public volatile bool DzActive;                 // 这一包是不是在省流（面板 / 日志）
        readonly DzIn meshDzIn = new DzIn();
        SpecDelta meshDzOut;
        long dzFullBytes, dzSentBytes;
        public string DzStat
        {
            get
            {
                var e = meshDzOut;
                long full = dzFullBytes + (e != null ? e.FullBytes : 0), sent = dzSentBytes + (e != null ? e.SentBytes : 0);
                long aFull, aSent;
                lock (aiDzOut)
                {
                    aFull = aiDzFullBytes; aSent = aiDzSentBytes;
                    foreach (var ae in aiDzOut.Values) { aFull += ae.FullBytes; aSent += ae.SentBytes; }
                }
                // 第 5 段 = 房主代发 AI 的 实发 / 原样 字节（不是房主 = 0/0）；前 4 段照旧（测试 / 面板按位置读）
                return (DzActive ? "1" : "0") + ":" + sent + "/" + full + ":" + meshDzIn.Merged + ":" + meshDzIn.Dropped + ":" + aSent + "/" + aFull;
            }
        }

        // ---- 房主代发的 AI 状态包也省流。
        // 每个 AI 一个 SpecDelta（AI 的流互相独立）；收的那头按 "a<编号>" 拼（和真人的 "m<编号>" 分开，编号以后换给真人也不串）。
        // 只有房主编码，房主和每个成员都直连 / 控制连接，自己听得到对方说没说 mda=1（会拼 AI 包），不用 的担保。
        // 条件：房主开着"联机省流"而且其他每个真人都说过 mda=1；只有 的成员（会拼真人包、不会拼 AI 包）在就发完整 AI 包，真人包照样省。
        readonly Dictionary<int, SpecDelta> aiDzOut = new Dictionary<int, SpecDelta>();
        long aiDzFullBytes, aiDzSentBytes;
        bool aiDzActive;

        static bool HasLine(string s, string line)
        {
            return s != null && (s.StartsWith(line + "\n", StringComparison.Ordinal) || s.IndexOf("\n" + line + "\n", StringComparison.Ordinal) >= 0);
        }

        bool AllPeersMda(out int sig, out int humans)
        {
            sig = 17;
            humans = 0;
            bool all = true;
            lock (sync)
            {
                foreach (var kv in peers)
                {
                    var p = kv.Value;
                    if (p.IsAi || p.Pid == MyPid) continue;
                    humans++;
                    if (!p.MdaOk) all = false;
                    sig = unchecked(sig * 31 + p.Pid);
                }
            }
            return all && humans > 0;
        }

        string AiDzEncode(int aiPid, string body)
        {
            int sig, humans;
            bool all = AllPeersMda(out sig, out humans);
            bool on = DzCfg.On && all;
            lock (aiDzOut)
            {
                if (!on)
                {
                    if (aiDzActive) DzLog("多人网状：AI 状态省流停了（有人还不会拼 AI 包 / 房主关了 / 房里没别的真人），AI 发完整包",
                                          "Mesh: AI compact state off (someone can't decode AI packets / host turned it off / no other humans), sending full AI packets");
                    aiDzActive = false;
                    foreach (var ae in aiDzOut.Values) { aiDzFullBytes += ae.FullBytes; aiDzSentBytes += ae.SentBytes; }
                    aiDzOut.Clear();
                    if (humans > 0) { aiDzFullBytes += body.Length; aiDzSentBytes += body.Length; }
                    return body;
                }
                if (!aiDzActive) DzLog("多人网状：AI 状态省流开了（房里每个真人都会拼 AI 包）", "Mesh: AI compact state on (every human can decode AI packets)");
                aiDzActive = true;
                SpecDelta e;
                if (!aiDzOut.TryGetValue(aiPid, out e)) { e = new SpecDelta(); aiDzOut[aiPid] = e; }
                return e.Encode(body, sig, DzCfg.Now());
            }
        }

        // 选路说明里的分数：没有候选 = double.MaxValue / 无穷，以前被整串打印成三百多位数字（多人会话 11-15 实测看到）
        static string Sc(double v)
        {
            return double.IsNaN(v) ? "nan" : double.IsInfinity(v) || Math.Abs(v) >= 1e12 ? "inf" : Kv.F(v, "0");
        }

        static bool HasMdz(string s)
        {
            return s != null && (s.StartsWith("mdz=1\n", StringComparison.Ordinal) || s.IndexOf("\nmdz=1\n", StringComparison.Ordinal) >= 0);
        }

        // 房里每个真人都会拼？humans = 真人数（不算 AI 和我）；sig = 这些人的编号算出来的数（人变了 → 下一包发完整包）
        bool AllPeersDz(out int sig, out int humans)
        {
            sig = 17;
            humans = 0;
            bool all = true;
            lock (sync)
            {
                foreach (var kv in peers)
                {
                    var p = kv.Value;
                    if (p.IsAi || p.Pid == MyPid) continue;
                    humans++;
                    if (!p.MdzOk && !p.HostMdz) all = false;
                    sig = unchecked(sig * 31 + p.Pid);
                }
            }
            return all && humans > 0;
        }

        // 房主担保：房主在名单 4NMP 里带 mdzl=<房主亲耳听到说过 mdz=1 的真人编号>（含房主自己）。
        // 对决观众不发状态包、开了隐藏 IP 又只经房主，别人永远听不到它说 mdz=1；以前这时整房发完整包（进房时一包状态都没发出去才会这样，
        // 比如正在读图）。只用房主自己听到的（MdzOk），不转述别人担保的；每 2 秒随名单整份替换，人走了 / 换了就跟着变。
        string HostMdzCsvLocked()
        {
            var sb = new StringBuilder();
            sb.Append(MyPid);
            foreach (var p in peers.Values)
                if (!p.IsAi && p.Pid != MyPid && p.MdzOk) sb.Append(',').Append(p.Pid);
            return sb.ToString();
        }

        void ApplyHostMdz(string csv)
        {
            var ok = new HashSet<int>();
            foreach (var part in (csv ?? "").Split(','))
            {
                int v;
                if (int.TryParse(part.Trim(), out v) && v > 0) ok.Add(v);
            }
            lock (sync)
                foreach (var p in peers.Values) p.HostMdz = ok.Contains(p.Pid);
        }

        void DzLog(string zh, string en)
        {
            Log(L.T(zh, en));
            NetLog.W(zh);      // 也进 net_conn.log（多人会话 11-15：DLL 模式下只在窗口日志里，搜不到）
        }

        string DzEncode(string body)
        {
            // 状态包里写 mdai=1，不写 mda=1：对决房主的状态包里 mda= 是场地（game_duel DUEL.wire），撞名后游戏可能读到 "1"
            //（握手 / 探测包 4NMPHELLO / PING / PONG 是另一种消息，照旧 mda=1）
            string full = body + "mdz=1\nmdai=1\n" + (IsHost ? "mdh=" + (DzCfg.On ? "1" : "0") + "\n" : "");
            int sig, humans;
            bool all = AllPeersDz(out sig, out humans);
            bool on = (IsHost ? DzCfg.On : HostMdh == 1) && all;
            if (!on)
            {
                if (DzActive) DzLog("多人网状：联机省流停了（有人还不会拼 / 房主关了 / 房里没别的真人），发完整包",
                                    "Mesh: compact state off (someone can't decode / host turned it off / no other humans), sending full packets");
                DzActive = false;
                var e = meshDzOut;
                if (e != null) { dzFullBytes += e.FullBytes; dzSentBytes += e.SentBytes; meshDzOut = null; }
                // 房里没别的真人（只有我 + AI）时这包根本没发出去，不算进统计（多人会话 11-15：房主先和 AI 待了一阵，统计里实发占到 44%）
                if (humans > 0) { dzFullBytes += full.Length; dzSentBytes += full.Length; }
                return full;
            }
            if (!DzActive) DzLog("多人网状：联机省流开了（房里每个真人都会拼）", "Mesh: compact state on (every human in the room can decode)");
            DzActive = true;
            if (meshDzOut == null) meshDzOut = new SpecDelta();
            return meshDzOut.Encode(full, sig, DzCfg.Now());
        }

        // 收到的状态包（已去重）拼回完整包；还没收到过这个人的完整包 → null（丢掉，最多等 2 秒）
        string DzDecode(int pid, string tagged)
        {
            string dec = meshDzIn.Take(StripSrc(tagged), null, "m" + pid);
            if (dec == null) return null;
            MpPeerState p = Get(pid);
            // 状态包里的"会拼 AI 包"标记改叫 mdai=1（mda= 是对决场地字段 D1，同一个包里撞名）；11-15 的开发版发 mda=1，也认
            if (p != null) { p.MdzOk = HasMdz(dec); p.MdaOk = HasLine(dec, "mdai=1") || HasLine(dec, "mda=1"); }
            if (pid == HostPid)
            {
                int i = dec.StartsWith("mdh=", StringComparison.Ordinal) ? 0 : dec.IndexOf("\nmdh=", StringComparison.Ordinal);
                if (i > 0) i++;
                HostMdh = i < 0 ? -1 : (i + 4 < dec.Length && dec[i + 4] == '1' ? 1 : 0);
            }
            return dec + "src=" + pid + "\n";
        }

        void NoteDecodeWait(int pid)
        {
            long count = System.Threading.Interlocked.Increment(ref mpDecodeWait);
            var now = DateTime.UtcNow;
            lock (receiveDiagSync)
            {
                DateTime last;
                if (decodeWaitLog.TryGetValue(pid, out last) && (now - last).TotalSeconds < 10) return;
                decodeWaitLog[pid] = now;
            }
            NetLog.W("多人状态解码：来源 " + pid + " 尚未拼成完整包，等待全量状态（累计 " + count + "）");
        }

        void EmitDelivered(int pid, string tagged, bool isAi)
        {
            if (!isAi)
            {
                tagged = DzDecode(pid, tagged);
                if (tagged == null) { NoteDecodeWait(pid); return; }
                // 房里每位玩家的标识（同 1v1 的 PeerUid）：Program 据此把房里的人列进"最近对手"，能拉黑 / 举报
                var uid = Ident.Field("\n" + tagged, "uid");
                if (!string.IsNullOrEmpty(uid)) lock (sync) { MpPeerState pu; if (peers.TryGetValue(pid, out pu) && pu.Uid != uid) pu.Uid = uid; }
            }
            else
            {
                // 房主代发的 AI 包：省流包按 "a<编号>" 拼回；完整包原样（记下当底）
                string dec = meshDzIn.Take(StripSrc(tagged), null, "a" + pid);
                if (dec == null) { NoteDecodeWait(pid); return; }
                tagged = dec + "src=" + pid + "\n";
            }
            System.Threading.Interlocked.Increment(ref mpDecoded);
            bool firstDecoded;
            lock (receiveDiagSync) firstDecoded = decodedSeen.Add(pid);
            if (firstDecoded)
            {
                var fields = Kv.Parse(tagged);
                NetLog.W("多人状态解码：来源 " + pid + " 首个完整包，坐标字段 " + (fields.ContainsKey("x") && fields.ContainsKey("y") ? "齐" : "缺")
                    + "，交付回调 " + (Deliver != null ? "有" : "无"));
            }
            if (!IsHost && !isAi && pid == HostPid)
            {
                string policy;
                if (PeerTable.TryPidEpochState(tagged, out policy)) LastHostPidEpoch = policy;
            }
            if (Deliver != null) Deliver(tagged);
            if (IsHost && !isAi && OnHumanStateForAi != null)
            {
                try { OnHumanStateForAi(pid, tagged); } catch (Exception) { }
            }
        }

        void SendState(MpPeerState p, string tagged, bool crit)
        {
            // 有一条能用的直连路径（已确认 / 另开的桥接平台直连 / 控制连接 / LAN 地址）就不要绕中转；
            // 桥接平台的"正在连"句柄也算：包先排着，连上就发。
            bool ro = RelayOnly(p);     // 只能经房主：不直连、不等打洞
            bool directOk = !ro && (p.DirectVerified || p.DirectHandle != null || (p.Handle != null && !NeedVerifiedDirect));
            // M4：刚介绍完的这 5 秒先让双方互发握手打洞，别一上来就把状态包丢给房主中转。
            // 关键包（mpd= / mpm=）例外：M3 约定这类字段一直双发，不能等。
            if (!ro && !directOk && !crit && (DateTime.UtcNow - p.BornAt).TotalSeconds < 5.0) return;
            bool dual = crit || p.DualSend;
            int relay = RelayOf(p);
            // 服务器房：没有直连（或直连丢了）时另发一份给服务器，由服务器转给对方
            bool viaServer = false;
            if (!directOk && ServerRelay != null)
            {
                viaServer = ServerRelay(p.Pid, tagged);
                if (viaServer) MpTx++;
            }
            if (!BridgePrimary && p.Route == PeerRoute.Bridge && p.BuHandle != 0 && p.BuConnected && !ro)
            {
                MpTx++;
                TrySend((object)p.BuHandle, tagged);
                if (crit)
                {
                    if (directOk) SendDirect(p, tagged, false);
                    else if (relay != 0 && relay != p.Pid) SendVia(p, relay, "state", tagged);
                }
                return;
            }
            if (p.Route == PeerRoute.Direct || !directOk)
            {
                if (directOk) SendDirect(p, tagged, true);
                // 只有直连不可用、或者丢包高 / 关键字段时才另发一份中转；正常直连不要双发
                if ((!directOk || dual) && relay != 0 && relay != p.Pid)
                {
                    SendVia(p, relay, "state", tagged);
                    if (dual) MpDual++;
                }
            }
            else
            {
                if (relay != 0 && relay != p.Pid) SendVia(p, relay, "state", tagged);
                else SendDirect(p, tagged, true);
                if (dual && directOk) { SendDirect(p, tagged, false); MpDual++; }
            }
        }

        void SendDirect(MpPeerState p, string body, bool count)
        {
            object h = p.SendHandle;
            if (h == null) return;
            if (Blocked(MyPid, p.Pid)) return;
            if (RelayOnly(p)) return;     // 兜底：只经房主的对端绝不直发（直发会把我的地址给它）
            if (count) MpTx++;
            TrySend(h, body);
        }

        void SendVia(MpPeerState p, int relayPid, string kind, string payload)
        {
            MpPeerState r = Get(relayPid);
            if (r == null || r.SendHandle == null) return;
            string body = Envelope(MyPid, p.Pid, kind, relayPid, 1, payload);
            MpTx++;
            TrySend(r.SendHandle, body);
        }

        static string Envelope(int from, int to, string kind, int relay, int ttl, string payload)
        {
            var sb = new StringBuilder(payload.Length + 96);
            sb.Append(WireTag.P + "MPRELAY\nfrom=").Append(from).Append("\nto=").Append(to)
              .Append("\nkind=").Append(kind).Append("\nrelay=").Append(relay).Append("\nttl=").Append(ttl)
              .Append("\n--\n").Append(payload);
            return sb.ToString();
        }

        int BestRelay(MpPeerState p)
        {
            int best = 0;
            double bestScore = double.MaxValue;
            lock (sync)
            {
                foreach (var kv in p.Probes)
                {
                    var pr = kv.Value;
                    if (pr.Rtt < 0 || pr.Miss >= 2) continue;
                    double score = pr.Rtt + pr.Loss * 120.0;
                    if (kv.Key != HostPid) score -= 10.0;      // 能不烦房主就不烦房主
                    if (score < bestScore) { bestScore = score; best = kv.Key; }
                }
            }
            return best;
        }

        void SendRel(MpPeerState p, string body)
        {
            // 可靠事件（聊天 / 回合结果）一直双发：直连 + 桥接（如已升级）+ 当前最好的中转
            if (!BridgePrimary && p.Route == PeerRoute.Bridge && p.BuHandle != 0 && p.BuConnected && !RelayOnly(p))
                TrySend((object)p.BuHandle, body);
            if (p.SendHandle != null && !RelayOnly(p)) TrySend(p.SendHandle, body);
            int relay = RelayOf(p);
            if (relay != 0 && relay != p.Pid && relay != MyPid) SendVia(p, relay, "rel", body);
        }

        // 房主：给某个玩家发一条聊天 / 可靠事件（聊天走这条）
        public void HostRelTo(int pid, string body)
        {
            MpPeerState p = Get(pid);
            if (p != null && p.Rel != null) p.Rel.Send(body);
        }

        public void HostRelAll(string body) { HostRelAll(body, 0); }

        public void HostRelAll(string body, int exceptPid)
        {
            List<MpPeerState> list;
            lock (sync) list = new List<MpPeerState>(peers.Values);
            for (int i = 0; i < list.Count; i++)
                if (list[i].Rel != null && (exceptPid == 0 || list[i].Pid != exceptPid)) list[i].Rel.Send(body);
        }

        // 客户端（含换房主后的存活成员与后进来的成员）：经 mesh 里当前房主的可靠通道发给房主
        public bool SendToHostRel(string body)
        {
            if (!Enabled || IsHost || HostPid <= 0) return false;
            MpPeerState hp = Get(HostPid);
            if (hp == null || hp.Rel == null) return false;
            hp.Rel.Send(body);
            return true;
        }

        // 发送控制包（直连 + 经第三人中转兜底）
        public void SendControl(int toPid, string body)
        {
            if (toPid <= 0 || toPid == MyPid) return;
            MpPeerState p = Get(toPid);
            if (p == null) return;
            bool directOk = !RelayOnly(p) && (p.DirectVerified || (p.Handle != null && !NeedVerifiedDirect));
            bool bridgeOk = !BridgePrimary && p.Route == PeerRoute.Bridge && p.BuHandle != 0 && p.BuConnected && !RelayOnly(p);
            int relay = RelayOf(p);
            if (bridgeOk) TrySend((object)p.BuHandle, body);
            if (directOk && !bridgeOk) SendDirect(p, body, false);
            if ((!directOk && !bridgeOk || p.DualSend || p.Route == PeerRoute.Via) && relay != 0 && relay != p.Pid && relay != MyPid)
            {
                SendVia(p, relay, "ctrl", body);
            }
        }

        public void BroadcastControl(string body, int exceptPid = 0)
        {
            List<MpPeerState> list;
            lock (sync) list = new List<MpPeerState>(peers.Values);
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Pid != exceptPid && list[i].Pid != MyPid)
                    SendControl(list[i].Pid, body);
            }
        }

        // 正常退出时告诉房里每个人：房主走 = 大家换房主；成员走 = 房主立刻换对决转发机，别的成员换房主时不再等一个已经走了的人
        public void BroadcastBye()
        {
            if (!Enabled || MyPid <= 0) return;
            string bye = WireTag.P + "MPBYE\npid=" + MyPid + "\nepoch=" + Epoch + "\n";
            if (!IsHost && HostPid > 0 && HostPid != MyPid) SendControl(HostPid, bye);
            List<MpPeerState> list;
            lock (sync) list = new List<MpPeerState>(peers.Values);
            for (int i = 0; i < list.Count; i++)
            {
                MpPeerState p = list[i];
                if (p.Pid == MyPid || p.IsAi || (!IsHost && p.Pid == HostPid)) continue;
                if (p.SendHandle != null && !RelayOnly(p)) SendDirect(p, bye, false);      // 隐藏 IP 的只经房主转，不直接发
                int relay = RelayOf(p);
                if (relay != 0 && relay != p.Pid && relay != MyPid)
                {
                    SendVia(p, relay, "ctrl", bye);
                }
            }
        }

        // 房主广播名单 4NMP
        public void BroadcastMpInfo()
        {
            if (!IsHost || MyPid <= 0) return;
            PruneAndGetPlayers(MpCfg.Lost);
            lock (sync)
            {
                var players = PruneAndGetPlayers(0);
                var sb = new StringBuilder();
                foreach (var p in players)
                    sb.Append(p.Key).Append(':').Append(p.Value.Replace(",", " ").Replace(":", " ")).Append(',');
                string roster = sb.ToString().TrimEnd(',');
                string aiCsv = AiPidsCsvLocked();
                string mdzCsv = HostMdzCsvLocked();
                int n = players.Count + 1; // 含房主自己
                MpSeen = n;
                MpRoster = roster;

                foreach (var p in peers.Values)
                {
                    if (p.Pid == MyPid || p.IsAi) continue;
                    string msg = WireTag.P + "MP\npid=" + p.Pid + "\nn=" + n + "\nmax=" + MpMax + "\nl=" + roster + "\nepoch=" + Epoch + "\nowner=" + HostPid
                        + (HideMe ? "\nhidehost=1" : "") + (hostInMatch && !DuelOn ? "\ninmatch=1" : "") + "\nbm=" + BridgeModePref
                        + (noHost.Count > 0 ? "\nnohost=" + PidsCsv(noHost) : "")
                        + (aiCsv.Length > 0 ? "\nai=" + aiCsv : "") + "\nmdzl=" + mdzCsv + "\n";
                    SendControl(p.Pid, msg);
                }
            }
        }

        public List<KeyValuePair<int, string>> PruneAndGetPlayers(double timeout)
        {
            DateTime now = DateTime.UtcNow;
            var list = new List<KeyValuePair<int, string>>();
            var dead = new List<int>();
            lock (sync)
            {
                var ids = new List<int>(peers.Keys);
                ids.Sort();
                for (int i = 0; i < ids.Count; i++)
                {
                    int id = ids[i];
                    if (id == MyPid || id == HostPid) continue;
                    MpPeerState p = peers[id];
                    if (!p.IsAi && timeout > 0 && p.LastAnyRx != DateTime.MinValue && (now - p.LastAnyRx).TotalSeconds > timeout)
                    {
                        dead.Add(id);
                        if (id == formerHostPid) formerHostPid = 0;
                        continue;
                    }
                    if (IsFormerHostLocked(id, now)) continue;     // 超时接任后留着的旧房主：还不算房里的人
                    list.Add(new KeyValuePair<int, string>(id, string.IsNullOrEmpty(p.Nick) ? "玩家" + id : p.Nick));
                }
                for (int i = 0; i < dead.Count; i++)
                {
                    peers.Remove(dead[i]);
                    Log(L.T("多人网状：玩家超时离开 ", "Mesh: player timed out ") + dead[i]);
                }
            }
            if (dead.Count > 0 && IsHost && OnPeerLeftForAi != null)
            {
                for (int i = 0; i < dead.Count; i++)
                {
                    try { OnPeerLeftForAi(dead[i]); } catch (Exception) { }
                }
            }
            return list;
        }

        // 换房主状态（客户端）：在等哪个候选人宣布、从什么时候开始等；等太久没宣布就跳过它重选
        int waitNewHost;
        DateTime waitNewHostSince = DateTime.MinValue;
        // 我超时接任后留着的旧房主（12-11）：它只是卡住时回来能收到我的房间信息、自己降级并回到这间房。
        // 留着期间不算房里的人（名单 / 人数 / 介绍都不带它）；它回来 3 秒后（已经收到过房间信息）才当普通成员，没回来就按超时清
        int formerHostPid;
        DateTime formerHostSince = DateTime.MinValue, formerHostBackAt = DateTime.MinValue;
        bool IsFormerHostLocked(int pid, DateTime now)
        {
            if (formerHostPid == 0 || pid != formerHostPid) return false;
            MpPeerState fp;
            if (!IsHost || !peers.TryGetValue(pid, out fp)) { formerHostPid = 0; return false; }
            if (fp.LastAnyRx > formerHostSince.AddSeconds(FormerHostGrace - MpCfg.Lost + 0.01))
            {
                if (formerHostBackAt == DateTime.MinValue)
                {
                    formerHostBackAt = now;
                    Log(L.T("多人网状：旧房主 ", "Mesh: old host ") + pid + L.T(" 回来了，等它降级", " is back, waiting for it to step down"));
                }
                else if ((now - formerHostBackAt).TotalSeconds >= 3.0)
                {
                    formerHostPid = 0;
                    Log(L.T("多人网状：旧房主 ", "Mesh: old host ") + pid + L.T(" 回到房里，当普通成员", " rejoined as a member"));
                    return false;
                }
            }
            return true;
        }
        readonly HashSet<int> skipCands = new HashSet<int>();
        bool hostConfirmed;              // 客户端：已经从房主本人收到过一条认可的 4NMP（入房时那条"1 号"只是占位）
        DateTime lastBadClaimLog = DateTime.MinValue;

        public bool HostConfirmed { get { return hostConfirmed; } }

        // 服务器大厅入房：房主的地址是打洞打出来的，入房前没登记。第一次收到（已验签的）房主名单时先占位记到 HostPid，
        // 之后 OnMpInfo 按占位规则改成真编号。已经认过房主 / 这个地址认识就不动
        public void NoteJoinHost(object from)
        {
            if (from == null || hostConfirmed || IsHost) return;
            if (ByHandle(from) != null) return;
            AddIntro(HostPid, from is IPEndPoint ? from.ToString() : "", 0UL, "", from);     // 经桥接入房：句柄是桥接连接号，没有地址
        }

        // 发这条包的是谁（直连按地址认；不认识 = 0）
        int SenderPid(object from)
        {
            MpPeerState p = ByHandle(from);
            return p == null ? 0 : p.Pid;
        }

        void LogBadClaim(string what)
        {
            DateTime now = DateTime.UtcNow;
            if ((now - lastBadClaimLog).TotalSeconds < 5.0) return;
            lastBadClaimLog = now;
            Log(L.T("多人网状：忽略来路不对的房主包 ", "Mesh: ignored host packet from wrong sender ") + what);
        }

        // 房主走了（告别 / 超时）。所有人按同一规则算候选人 = 自己看得见的在线玩家里编号最小的；
        // 只有选中自己的那台升代数、宣布；别人不动 HostPid，等它宣布（OnMpInfo 收到更大代数才换）。
        // 这样某一台只是自己和房主断了时不会单方面认一个别人不认的房主；等 6 秒还没人宣布就跳过那个候选人重选。
        public bool AllowHostMigration = true;     // 仅经房主桥接的房没有成员间迁移路径
        // 不接任房主的人（只观战的）：由房主的模组告诉联机程序（命令 mpnohost l=2,4），随房间信息发给所有人，大家按同一份名单选。
        // 房主走后没有一个能接的 = 房间关掉，留下的人断开并看到原因
        readonly HashSet<int> noHost = new HashSet<int>();
        static HashSet<int> ParsePids(string csv)
        {
            var set = new HashSet<int>();
            foreach (var x in (csv ?? "").Split(','))
            {
                int pid;
                if (int.TryParse(x, out pid) && pid > 0) set.Add(pid);
            }
            return set;
        }
        static string PidsCsv(HashSet<int> set)
        {
            var l = new List<int>(set);
            l.Sort();
            return string.Join(",", l.ConvertAll(x => x.ToString()).ToArray());
        }
        void TakeNoHost(string csv) { lock (sync) { noHost.Clear(); noHost.UnionWith(ParsePids(csv)); } }
        public bool SetNoHost(string csv)      // 房主：名单变了马上广播一次
        {
            if (!IsHost) return false;
            lock (sync)
            {
                if (noHost.SetEquals(ParsePids(csv))) return true;
                TakeNoHost(csv);
                Log(L.T("多人网状：不接任房主的人 → ", "Mesh: not eligible as host -> ") + (noHost.Count > 0 ? PidsCsv(noHost) : L.T("无", "none")));
            }
            BroadcastMpInfo();
            return true;
        }
        public void MigrateHost(string why)
        {
            if (!AllowHostMigration || RefusedWhy != null) return;
            DateTime now = DateTime.UtcNow;
            int oldHost, nextHost, nextEpoch = 0;
            bool self;
            lock (sync)
            {
                if (IsHost) return;
                oldHost = HostPid;
                if (waitNewHost != 0)
                {
                    if ((now - waitNewHostSince).TotalSeconds < HostLostAfter) return;
                    skipCands.Add(waitNewHost);
                    Log(L.T("多人网状：候选房主没宣布，跳过 ", "Mesh: candidate host never announced, skipping ") + waitNewHost);
                }
                bool meOk = !noHost.Contains(MyPid);
                int minPid = MyPid > 0 && !skipCands.Contains(MyPid) && !HideMe && meOk ? MyPid : int.MaxValue;     // 开了隐藏 IP 的人不当新房主
                int hiddenPid = int.MaxValue;
                foreach (var kv in peers)
                {
                    int pid = kv.Key;
                    if (pid == oldHost || pid <= 0 || skipCands.Contains(pid) || aiPids.Contains(pid) || noHost.Contains(pid)) continue;
                    MpPeerState p = kv.Value;
                    if (p.IsAi) continue;     // 不把 AI 选成新房主
                    if (p.ByeAt != DateTime.MinValue && (p.LastAnyRx - p.ByeAt).TotalSeconds <= 1.0) continue;     // 刚告别走了：不等他
                    double age = (now - p.LastAnyRx).TotalSeconds;
                    bool active = (p.LastAnyRx != DateTime.MinValue && age < HostLostAfter)
                               || (p.LastAnyRx == DateTime.MinValue && (now - p.BornAt).TotalSeconds < HostLostAfter);
                    if (HideMe && RelayOnly(p)) active = true;     // 我和它之间只经旧房主：房主一走就看不到它的动静，不能当它走了
                    if (!active) continue;
                    if (p.Hidden) { if (pid < hiddenPid) hiddenPid = pid; }
                    else if (pid < minPid) minPid = pid;
                }
                if (minPid == int.MaxValue)
                {
                    if (MyPid <= 0) return;
                    if (meOk) minPid = MyPid;
                    else if (hiddenPid != int.MaxValue) minPid = hiddenPid;     // 只剩开了隐藏 IP 的能接：等他自己接
                    else
                    {
                        Log(L.T("多人网状：房主离开（", "Mesh: host left (") + why + L.T("），剩下的都是观战的，房间关了", "), only spectators remain, room closed"));
                        RefusedMsg = L.T("房主离开了，房里只剩观战的人，房间关了", "The host left and only spectators remained, so the room was closed");
                        RefusedWhy = "hostgone";
                        return;
                    }
                }
                nextHost = minPid;
                self = nextHost == MyPid;
                Log(L.T("多人网状：房主离开（", "Mesh: host left (") + why + ") old=" + oldHost + L.T(" 候选=", " candidate=") + nextHost + (self ? L.T("（自己）", " (me)") : ""));
                // 换房主时原房主托管的 AI 直接随原房主消失
                if (aiPids.Count > 0)
                {
                    foreach (var aid in aiPids) peers.Remove(aid);
                    aiPids.Clear();
                }
                if (self)
                {
                    // 旧房主先不删：多半只是卡住了。留着它，BroadcastMpInfo / 每 2 秒的房间信息会发给它，它回来按代数大的认我、自己降为普通玩家，
                    // 两边并回一间房。从现在起算 FormerHostGrace 秒还没动静就按普通成员超时清掉（PruneAndGetPlayers）
                    // 只在超时接任时留（收到告别 = 房主真走了，照旧删）；留着期间不进名单、不介绍给别人（不然别人会把它当换房主候选）
                    MpPeerState oldP;
                    formerHostPid = 0;
                    if (peers.TryGetValue(oldHost, out oldP))
                    {
                        if (why != null && why.StartsWith("timeout", StringComparison.Ordinal))
                        {
                            oldP.LastDirectRx = now.AddSeconds(FormerHostGrace - MpCfg.Lost);
                            oldP.LastViaRx = DateTime.MinValue;
                            formerHostPid = oldHost;
                            formerHostSince = now;
                            formerHostBackAt = DateTime.MinValue;
                            Log(L.T("多人网状：旧房主 ", "Mesh: old host ") + oldHost + L.T(" 先不删，它回来就通知它降为普通玩家", " kept briefly; it will be told to step down if it comes back"));
                        }
                        else peers.Remove(oldHost);
                    }
                    nextEpoch = Epoch + 1;
                    HostPid = nextHost;
                    Epoch = nextEpoch;
                    IsHost = true;
                    hostConfirmed = true;
                    waitNewHost = 0;
                    skipCands.Clear();
                    if (DuelOn) duelDirty = true;
                    Log(L.T("多人网状：我当新房主 epoch=", "Mesh: I am the new host epoch=") + nextEpoch);
                }
                else
                {
                    waitNewHost = nextHost;
                    waitNewHostSince = now;
                }
            }
            if (!self) return;
            if (OnHostChanged != null)
            {
                try { OnHostChanged(nextHost, nextEpoch); } catch (Exception) { }
            }
            BroadcastMpInfo();
            SendIntros(now, true);
        }

        // viaPid > 0 = 经第三人中转来的控制包，发送人是 viaPid（中转头里的 from）
        void OnBye(object from, string s, int viaPid)
        {
            var d = Kv.Parse(s);
            string pv;
            int pid;
            if (!d.TryGetValue("pid", out pv) || !int.TryParse(pv, out pid)) return;
            int sender = viaPid > 0 ? viaPid : SenderPid(from);
            if (sender == 0 || sender != pid) { LogBadClaim("bye pid=" + pid + " sender=" + sender); return; }
            if (IsHost || pid != HostPid) { OnMemberBye(pid); return; }
            Log(L.T("多人网状：收到房主告别 ", "Mesh: received host bye ") + pid);
            MigrateHost("bye");
        }

        // 收到成员告别：记下来（换房主时不选他）；房主在对决开着时马上重算转发机（现任走了立刻换）。名单照旧按超时清，不在这里删人
        void OnMemberBye(int pid)
        {
            if (pid <= 0 || pid == MyPid) return;
            bool wasRelay;
            lock (sync)
            {
                MpPeerState p;
                if (!peers.TryGetValue(pid, out p)) return;
                p.ByeAt = DateTime.UtcNow;
                wasRelay = DuelOn && pid == DuelRelay;
                if (DuelOn) lastDuelEval = DateTime.MinValue;
            }
            Log(L.T("多人网状：成员 ", "Mesh: member ") + pid + L.T(" 告别离开", " said bye") + (wasRelay ? L.T("（是现任对决转发机）", " (current duel relay)") : ""));
        }

        // 对决转发机掉线 / 离开的判定（房主用）：告别过、或超过 RelayLostAfterSec 没收到任何包
        bool PeerGone(MpPeerState p, DateTime now)
        {
            if (p.ByeAt != DateTime.MinValue)
            {
                if ((p.LastAnyRx - p.ByeAt).TotalSeconds > 1.0) p.ByeAt = DateTime.MinValue;     // 告别之后 1 秒以上又有包：回来了
                else return true;
            }
            if (p.LastAnyRx != DateTime.MinValue) return (now - p.LastAnyRx).TotalSeconds >= RelayLostAfterSec;
            return (now - p.BornAt).TotalSeconds >= RelayLostAfterSec * 2;
        }

        // ---- 另一个地址族（IPv4 ↔ IPv6）的候选线：。
        // 房主介绍时带 v6=（对方握手里自己报的公网 IPv6 端点），两边同时往当前这条（Handle）和另一族（AltHandle）发握手 / 探测；
        // 连续 AltPickTicks 秒另一族明显更快（快 AltSwitchMs 以上）或当前这条断了，就对调 Handle / AltHandle。两边各自判，
        // 收包两条都认（ByHandle 认 AltHandle）。经第三人中转 / 桥接照旧接在后面（看的是对调后的 DirectRtt / LastDirectRx）。
        public const double AltSwitchMs = 20.0;
        public const int AltPickTicks = 2;
        public string MyV6Addr = "";     // 我自己的公网 IPv6 端点（房主介绍自己时带上；没有 = ""）

        // 测试钩子（FORNET_=1，只在客机上用）：成员之间（不含房主）从 IPv4 来的网状包全丢 = 模拟"IPv4 这条线不通"
        public static readonly bool TestDropV4 = WireTag.Env("TEST_DROPV4") == "1";

        // =====================================================================
        // 新版 1v1（对决模式 duel）网络层（「对决模式的发包路线」、 对决一节）
        // 两位选手之间直连（沿用每对选路）；每位选手另外只发 1 份给"转发机"，转发机把选手的包转给其他所有观众；
        // 观众不发状态包。转发机 = 没上场的人里网络最好的那台，由房主统一算、统一宣布。
        // 协议（都走原来的签名 Wire / 中转头里的 ctrl）：
        // 4NMPDUEL 房主 → 所有人：on= fa= fb= relay= live= cap= epoch= owner= seq= 每 2 秒一次，变化时立刻发
        // 4NMPNET 成员 → 房主：pid= epoch= p=<对端:RTT毫秒:丢包率,…> rxage= rxloss= rxgap= 每 2 秒一次
        // 4NMPREFUSE 房主 → 想加入的人：why=specfull cap=<观众上限> 观众满了，加入被拒
        // 经转发机转出去的选手包 = 4NMPRELAY kind=dstate from=<选手> to=<观众> relay=<转发机>，payload 原样（src=<选手>、seq 不动）
        // =====================================================================
        public const int DuelCapDefault = MpCfg.Limit - 2, DuelCapMax = MpCfg.Limit - 2;     // 11-15 观众 = 房间人数 − 2，房间人数和其他玩法同一个上限（以前 8 / 16）
        public const double DuelAnnounceEvery = 2.0, DuelReportEvery = 2.0, DuelEvalEvery = 0.5;
        // 转发机打分（越小越好，单位 ms）：
        // score = 2 × max(到各位上场选手的 RTT) + mean(到各位其他观众的 RTT)
        // + 300 × (到选手的最大丢包率 + 到观众的平均丢包率) + 现任才有的收包扣分
        // 收包扣分（观众报上来的"收选手包"质量，近似转发机上行不够）= 平均收包丢包率 × 600 + min(300, max(0, 平均最大间隔 - 150) × 0.5)
        public const double RelayFighterWeight = 2.0;
        public const double RelayLossMs = 300.0;
        public const double RelayMissingSpecRttMs = 400.0;     // 候选人没测到某位观众：按 400 ms 算（没测到选手 = 不能靠分数当选）
        public const double RelayRxLossMs = 600.0;
        public const double RelayRxGapFreeMs = 150.0, RelayRxGapWeight = 0.5, RelayRxGapCapMs = 300.0;
        // 防抖：只在两局之间换；新候选好 30 ms 以上、连续 5 秒；现任掉线 / 离房 / 上场 / 观众收包大面积断立刻换
        public const double RelaySwitchMarginMs = 30.0;
        public const double RelaySwitchHoldSec = 5.0;
        public const double RelayLostAfterSec = 2.0;           // 现任 2 秒没动静（直连 / 中转的任何包）= 掉线
        public const double RelayReportFreshSec = 6.0;         // 测速摘要 6 秒没更新 = 过期
        public const double RelayRxReportFreshSec = 3.0;       // rxBreak 要求转发机与观众的收包摘要均在 3 秒内
        public const double RelayRxDeadMs = 2500.0;            // 观众 2.5 秒没收到任何选手的包 = 断
        public const double RelayRxFreshMs = 1000.0;           // 转发机自己直接收选手的包 1 秒内有 = 选手在发
        public const double RelayForceCooldownSec = 4.0;       // 强制换人之后 / 开打之后这么久内不因为"收包断"再换

        public volatile bool DuelOn;
        public volatile int DuelFa, DuelFb, DuelRelay;
        public volatile bool DuelLive;
        public volatile int DuelCap = DuelCapDefault;
        public long DuelFwd, DuelRefused;
        public volatile string RefusedWhy;                      // 客机：房主回的拒绝原因（specfull…）；Session 看到就断开并提示
        public string RefusedMsg = "";
        int duelOutSeq, duelOutEpoch = -1, duelInSeq = -1, duelInEpoch = -1, duelOffLeft;
        bool duelDirty;
        DateTime lastDuelAnnounce = DateTime.MinValue, lastDuelEval = DateTime.MinValue, lastNetReport = DateTime.MinValue, lastDuelRep = DateTime.MinValue;
        readonly DuelRelayElector elector = new DuelRelayElector();
        readonly Dictionary<int, DuelReport> duelReports = new Dictionary<int, DuelReport>();
        readonly Dictionary<int, DuelRxTrack> rxTracks = new Dictionary<int, DuelRxTrack>();
        readonly Dictionary<string, DateTime> refuseLogAt = new Dictionary<string, DateTime>();
        string duelScoreStr = "";

        static double Clamp01(double v) { return v < 0 ? 0 : (v > 1 ? 1 : v); }

        // ---- 测试用的"按对给固定延迟 / 丢包"注入（只在 --duel-test / FORNET_DUEL_TEST=1 时生效）。
        // 只改测速摘要里报的数，不动真实的路线选择和收发：spec = "a-b:RTT毫秒[:丢包率],…"，a / b 可以写 * 通配，越具体越优先；空 = 清掉
        sealed class InjEnt { public int A, B; public double Rtt, Loss; }
        static readonly List<InjEnt> injList = new List<InjEnt>();
        static readonly object injSync = new object();
        public static bool TestInject;

        // 旧版（不认多人房）发普通 1v1 握手想进多人房 / 对决房：以前什么都不回，对方一直"未连接"。
        // 旧版只认得几条固定提示，最贴切的是"版本不一致：你 vX / 对方 vY，建议两边更新到同一版本"——收到带 av= 的握手就会显示。
        // 所以回一个只带版本号的握手（不带 seq=，对方不会当成连上）；每个地址 1 秒最多一次，日志 5 秒一条
        readonly Dictionary<string, DateTime> oldHelloAt = new Dictionary<string, DateTime>();
        public int OldRefused;

        // ---- 服务器大厅多人房：直连打不通房主时经桥接入房（房间设置"对局走桥接" = 直连失败时走桥接）。
        // 房主：大厅服务器介绍过的加入者桥接 ID（60 秒内有效）连进来就接住；客机：直连 Tries 次不通后连房主的监听口 BuPort(房主编号)。
        // 这条连接上的包不走升级测速那套，原样交给 ServerLink（JoinBridgeRx：房主按入房 / 成员包处理，客机按房主包处理）。
        // 经桥接入房的人按"隐藏 IP"成员算：房主不介绍它的地址，它和别的成员之间都经房主转发。
        public Func<object, byte[], bool> JoinBridgeRx;
        readonly Dictionary<ulong, DateTime> joinAllow = new Dictionary<ulong, DateTime>();
        readonly HashSet<uint> joinHandles = new HashSet<uint>();
        public volatile bool JoinBridgeUp;       // 客机：连房主的那条桥接已连上
        public volatile bool JoinBridgeLost;     // 客机：连房主的那条桥接断了 / 没连上
    }
}
