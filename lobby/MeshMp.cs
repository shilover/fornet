// M3 多人混战全互连（/ M3）：房主发介绍信，玩家两两直连；
// 每对每秒测直连 / 经第三人中转的延迟与丢包，按分数选路；丢包高时直连 + 中转双发，接收端按 src + seq 去重。
// 游戏那边仍然只认带 src=<编号> 的包，game_multi.lua 不变。
//
// 协议（都走原来的签名 Wire，旧版联机程序不认识 4NMP* 会当控制包忽略）：
// 4NMP 房主 → 玩家：peer=<编号> addr=<ip:端口> sid=<平台账号 ID> token=<口令> 介绍一个对端
// 4NMPHELLO 玩家 → 玩家：pid=<我的编号> token=<口令> 直连握手
// 4NMPPING / 4NMPPONG 直连延迟探测
// 4NMPRELAY 经第三人中转：头部 from/to/kind/ttl/relay + "--" + 原包
// kind=state 状态包（按 src+seq 去重）；kind=rel 可靠事件；kind=vp / pr 经中转测延迟。
// 旧版（没有 M3 的联机程序）在多人房里仍然走原来的星形转发；新版房主收到没有 mp=1 的握手照旧走 1v1。
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ForNet
{
    // 一条候选中转路线（经 relayPid）的探测结果
    sealed class MpProbe
    {
        public int RelayPid;
        public double Rtt = -1;          // 往返毫秒（A→C→B→C→A）
        public double Loss;              // 0..1
        public int MaxLoss;              // 最长连续丢包（秒）
        public int Sent, Recv;           // 当前 1 秒窗口
        public DateTime LastPong = DateTime.MinValue;
        public DateTime LastSend = DateTime.MinValue;
        public int Miss;

        public MpProbe() { RelayPid = 0; }
    }

    sealed class MpPeerState
    {
        public int Pid;
        public object Handle;            // 控制连接 / 直连 IP 端点（房主看玩家、玩家看房主）
        public object DirectHandle;      // 桥接平台另开的直连句柄（LAN 为 null，直接用 Handle）
        public object AltHandle;         // 对方从另一个地址族（IPv4 / IPv6）发来的握手地址：也认它的包，但发还是发给 Handle
        // 另一个地址族那条线（多半是 IPv6）：房主介绍时带 v6=（对方自己报的），两边同时测，明显更快 / 当前那条断了就换过去（Handle ↔ AltHandle 对调）
        public string V6Addr = "";       // 对方自己报的公网 IPv6 端点（"[v6]:端口"；房主记着给别人介绍）
        public bool AltVerified;         // 另一族收到过对方带口令的握手 / 回了 PONG
        public double AltRtt = -1;
        public DateTime LastAltRx, LastAltHelloAt, LastAltPingAt, LastAltPickAt;
        public int AltBetterTicks;
        public DateTime BornAt = DateTime.UtcNow;   // 第一次知道这个对端的时间（M4：5 秒内先等直连 / 打洞，不急着经房主中转）
        public ulong BridgeId;
        public string Addr = "";         // LAN：ip:端口（房主看到的公网 / 局域网端点）
        public string LanAddr = "";      // M4：对方自己报的局域网端点（同一局域网里房主给的是公网端点时可以先试这个）
        public bool PreferLan;           // 直连一直不通时 4–12 秒改试局域网端点
        public string Nick = "";
        public string Uid = "";          // 状态包里的 uid=（拉黑 / 举报 / "最近对手"用；对方自报，同 1v1）
        public string Token = "";        // 房主介绍时给这一对的一次性口令
        public bool DirectVerified;      // 收到对方带正确口令的 4NMPHELLO
        public volatile bool MdzOk;      // 对方会拼全互连省流包（它的状态包 / 握手 / 探测里带 mdz=1）
        public volatile bool MdaOk;      // 对方还会拼房主代发的 AI 省流包（带 mda=1；只有 没有 的版本不会）
        public volatile bool FragOk;     // 12-02 对方会拼分片的大包（握手 / 探测里带 mfr=1）：给它的大包切成 1000 字节一片
        public volatile bool HostMdz;    // 房主在名单里担保它会拼（对决观众只经房主、不发状态包时只能靠这个）
        public bool Hidden;              // 对方开了"隐藏我的 IP"：房主不把它的地址介绍给别人，和它之间只经房主转发
        public bool IsAi;                // 本机房主托管的多人 AI（不发握手/ping，不超时）
        public DateTime LastHelloAt, LastDirectRx, LastViaRx, LastStateAt, LastPingAt, LastEnsureAt;
        public DateTime LastAnyRx
        {
            get
            {
                DateTime dt = LastDirectRx > LastViaRx ? LastDirectRx : LastViaRx;
                if (LastBuRx > dt) dt = LastBuRx;
                if (LastStateAt > dt) dt = LastStateAt;
                return dt;
            }
        }
        public double DirectRtt = -1, DirectLoss;
        public int DirectMaxLoss, DirectSentWin, DirectRecvWin, DirectMiss;
        public int DirectSentAll, DirectRecvAll;
        public PeerRoute Route = PeerRoute.Direct;
        public int RelayPid;             // 现在用的中转人（0 = 不用中转）
        public int BetterTicks;          // 连续几秒"另一条明显更好"（切换滞后）
        public bool DualSend;            // 直连丢包高：两条都发
        public RelChannel Rel;
        public readonly Dictionary<int, MpProbe> Probes = new Dictionary<int, MpProbe>();
        public int PingRid;
        public DateTime LastProbeAt = DateTime.MinValue;
        public int DirectRxCount, ViaRxCount;
        public long StateTx, FwdTx;      // 对决统计：我发给它的自己的状态包 / 我（当转发机）转给它的选手包
        public string RouteWhy = "";
        public DateTime ByeAt = DateTime.MinValue;     // 成员正常退出时发来的告别（只有房主记；之后 1 秒以上又有包 = 回来了，作废）
        public double PeerHostAge = -1;                // 成员报给我的它最后收到房主包的间隔（秒）
        public DateTime PeerHostAgeAt = DateTime.MinValue;
        public uint BuHandle;                          // 按需升级的桥接连接句柄（0 = 未建）
        public bool BuConnected;
        public bool BuPeerActive;
        public bool BuAbandoned;
        public int BuPhase;                            // 0=测直连, 1=已询问, 2=建连中, 3=测桥接, 4=桥接中, 5=结束
        public DateTime BuConnSince = DateTime.MinValue;
        public DateTime BuSwitchedAt = DateTime.MinValue;
        public DateTime LastBuDirProbeAt = DateTime.MinValue;
        public DateTime LastBuBrProbeAt = DateTime.MinValue;
        public DateTime LastBuAskAt = DateTime.MinValue;
        public DateTime LastBuRx = DateTime.MinValue;
        public DateTime LastBuDirRx = DateTime.MinValue;
        public DateTime LastBuCheckAt = DateTime.MinValue;
        public DateTime BuGiveUpAt = DateTime.MinValue;
        public readonly List<double> BuDirRtts = new List<double>();
        public readonly List<double> BuBrRtts = new List<double>();
        public double BuBridgeRtt = -1;
        public long BuRxCount;

        public MpPeerState() { DirectHandle = null; }
        public object SendHandle { get { return DirectHandle ?? Handle; } }
        public void ResetWin() { DirectSentWin = DirectRecvWin = 0; }
    }

    // ---- 新版 1v1（对决模式 duel）的测速摘要 / 转发机选择：纯逻辑，不碰网络（见 MpMesh 里对决一节）。

    // 一位成员报给房主的测速摘要（4NMPNET）
    sealed class DuelReport
    {
        public DateTime At;
        public readonly Dictionary<int, double> Rtt = new Dictionary<int, double>();    // 对端编号 → 往返毫秒（<0 = 没测到）
        public readonly Dictionary<int, double> Loss = new Dictionary<int, double>();   // 对端编号 → 丢包率 0..1
        public double RxAgeMs = -1;     // 距离上次收到选手状态包多少毫秒（-1 = 还没收到过）
        public double RxLoss;           // 最近一个窗口里收选手包的丢包率（按 seq 空洞算）
        public double RxGapMs;          // 最近一个窗口里两个选手包之间最长的间隔
    }

    // 按选手编号记收包情况（观众报给房主的"收转发包"质量）
    sealed class DuelRxTrack
    {
        public int LastSeq = -1, WinBase = -1, WinGot;
        public long Total;
        public DateTime LastAt = DateTime.MinValue;
        public double WinMaxGapMs;
    }

    // 转发机候选人的"当选"过程（防抖）。Decide 每次调用给出现任是否要换；不碰网络，方便测试
    sealed class DuelRelayElector
    {
        public int Cur;                         // 现任转发机（0 = 没有）
        public int Cand;                        // 正在计时的挑战者
        public DateTime CandSince = DateTime.MinValue;
        public DateTime LastForce = DateTime.MinValue;
        public DateTime RxBreakSince = DateTime.MinValue;

        // scores：候选人 → 分数（+∞ = 没数据，不能靠分数当选）；order：兜底顺序（房主不上场优先、其次最早进房的观众）
        // curBad：现任不能再当（掉线 / 离房 / 上场了），badWhy 是原因；rxBreak：现任在转发，但观众大面积收不到
        // 返回新的现任；why != null 表示换了人（或初选），里面写原因
        public int Decide(DateTime now, bool live, bool curBad, string badWhy, bool rxBreak,
                          IDictionary<int, double> scores, IList<int> order, out string why)
        {
            why = null;
            if (order.Count == 0)
            {
                Cand = 0; RxBreakSince = DateTime.MinValue;
                if (Cur != 0) { Cur = 0; why = "没有观众，不需要转发机"; }
                return Cur;
            }
            bool inOrder = false;
            for (int i = 0; i < order.Count; i++) if (order[i] == Cur) inOrder = true;
            if (Cur == 0 || curBad || !inOrder)
            {
                string r = Cur == 0 ? "初选" : (curBad && badWhy != null ? badWhy : "现任不在候选里");
                int bad = (curBad || !inOrder) ? Cur : 0;
                int pick = Best(scores, order, bad);
                bool scored = pick != 0;
                if (pick == 0) pick = FirstOther(order, bad);
                if (pick == 0) { Cur = 0; return Cur; }
                Cur = pick; Cand = 0; LastForce = now; RxBreakSince = DateTime.MinValue;
                why = r + (scored ? "（按分数）" : "（没数据，按兜底顺序）");
                return Cur;
            }
            if (rxBreak && (now - LastForce).TotalSeconds >= MpMesh.RelayForceCooldownSec)
            {
                if (RxBreakSince == DateTime.MinValue) RxBreakSince = now;
                if ((now - RxBreakSince).TotalSeconds >= 1.0)
                {
                    int pick = Best(scores, order, Cur);
                    if (pick == 0) pick = FirstOther(order, Cur);
                    if (pick != 0 && pick != Cur)
                    {
                        Cur = pick; Cand = 0; LastForce = now; RxBreakSince = DateTime.MinValue;
                        why = "观众大面积收不到转发包，立刻换（局中也换）";
                        return Cur;
                    }
                }
            }
            else RxBreakSince = DateTime.MinValue;
            if (live) { Cand = 0; return Cur; }      // 局中不按分数换；打完（live=0）后重新开始计 5 秒
            int best = Best(scores, order, 0);
            double curScore = double.PositiveInfinity;
            if (scores.ContainsKey(Cur)) curScore = scores[Cur];
            if (best != 0 && best != Cur && scores[best] + MpMesh.RelaySwitchMarginMs < curScore)
            {
                if (Cand != best) { Cand = best; CandSince = now; }
                else if ((now - CandSince).TotalSeconds >= MpMesh.RelaySwitchHoldSec)
                {
                    why = "新候选分数 " + Fmt(scores[best]) + " 比现任 " + Fmt(curScore) + " 好 " + MpMesh.RelaySwitchMarginMs.ToString("0") + " ms 以上，已持续 "
                        + MpMesh.RelaySwitchHoldSec.ToString("0") + " 秒";
                    Cur = best; Cand = 0;
                }
            }
            else Cand = 0;
            return Cur;
        }

        static string Fmt(double v) { return double.IsInfinity(v) ? "∞" : v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture); }

        static int Best(IDictionary<int, double> scores, IList<int> order, int exclude)
        {
            int best = 0;
            double bestScore = double.PositiveInfinity;
            for (int i = 0; i < order.Count; i++)
            {
                int pid = order[i];
                double sc;
                if (pid == exclude || !scores.TryGetValue(pid, out sc) || double.IsInfinity(sc)) continue;
                if (sc < bestScore) { bestScore = sc; best = pid; }
            }
            return best;
        }

        static int FirstOther(IList<int> order, int exclude)
        {
            for (int i = 0; i < order.Count; i++) if (order[i] != exclude) return order[i];
            return 0;
        }
    }
}
