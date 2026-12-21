// MeshMp.cs 拆出来的部分（拆分大文件，docs/SPLIT_FILES.md）：代码原样搬过来，没改。
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ForNet
{
    sealed partial class MpMesh
    {

        // ---- 纯函数：转发机候选人的分数（越小越好）。
        // fRtt / fLoss = 候选人到每位上场选手的 RTT(ms) / 丢包率（有几位上场就几项；RTT<0 = 没测到 → 返回 +∞，不能靠分数当选）；
        // sRtt / sLoss = 到每位其他观众的（RTT<0 按 RelayMissingSpecRttMs 算）；
        // rxLoss / rxGapMs = 只有现任才有：观众报上来的收转发包丢包率 / 最大间隔（rxLoss<0 = 没有）
        public static double RelayScore(IList<double> fRtt, IList<double> fLoss, IList<double> sRtt, IList<double> sLoss, double rxLoss, double rxGapMs)
        {
            double worst = 0, worstLoss = 0;
            if (fRtt != null)
                for (int i = 0; i < fRtt.Count; i++)
                {
                    if (fRtt[i] < 0) return double.PositiveInfinity;
                    if (fRtt[i] > worst) worst = fRtt[i];
                    if (fLoss != null && i < fLoss.Count) worstLoss = Math.Max(worstLoss, Clamp01(fLoss[i]));
                }
            double sumR = 0, sumL = 0;
            int n = sRtt == null ? 0 : sRtt.Count;
            for (int j = 0; j < n; j++)
            {
                sumR += sRtt[j] < 0 ? RelayMissingSpecRttMs : sRtt[j];
                if (sLoss != null && j < sLoss.Count && sLoss[j] > 0) sumL += Clamp01(sLoss[j]);
            }
            double score = RelayFighterWeight * worst + (n > 0 ? sumR / n : 0) + RelayLossMs * (worstLoss + (n > 0 ? sumL / n : 0));
            if (rxLoss > 0) score += RelayRxLossMs * Clamp01(rxLoss);
            if (rxGapMs > RelayRxGapFreeMs) score += Math.Min(RelayRxGapCapMs, (rxGapMs - RelayRxGapFreeMs) * RelayRxGapWeight);
            return score;
        }

        public static void SetInject(string spec)
        {
            var list = new List<InjEnt>();
            if (!string.IsNullOrEmpty(spec))
            {
                foreach (var tok in spec.Split(',', ';'))
                {
                    var t = tok.Trim();
                    if (t.Length == 0) continue;
                    try
                    {
                        var f = t.Split(':');
                        var pr = f[0].Split('-');
                        var e = new InjEnt();
                        e.A = pr[0].Trim() == "*" ? 0 : int.Parse(pr[0]);
                        e.B = pr[1].Trim() == "*" ? 0 : int.Parse(pr[1]);
                        e.Rtt = double.Parse(f[1], System.Globalization.CultureInfo.InvariantCulture);
                        e.Loss = f.Length > 2 ? double.Parse(f[2], System.Globalization.CultureInfo.InvariantCulture) : 0.0;
                        list.Add(e);
                    }
                    catch (Exception) { }
                }
            }
            lock (injSync) { injList.Clear(); injList.AddRange(list); }
        }

        static bool InjectGet(int x, int y, out double rtt, out double loss)
        {
            rtt = -1; loss = 0;
            if (!TestInject) return false;
            int bestSpec = -1;
            lock (injSync)
            {
                for (int i = 0; i < injList.Count; i++)
                {
                    var e = injList[i];
                    bool m1 = (e.A == 0 || e.A == x) && (e.B == 0 || e.B == y);
                    bool m2 = (e.A == 0 || e.A == y) && (e.B == 0 || e.B == x);
                    if (!m1 && !m2) continue;
                    int spec = (e.A != 0 ? 1 : 0) + (e.B != 0 ? 1 : 0);
                    if (spec >= bestSpec) { bestSpec = spec; rtt = e.Rtt; loss = e.Loss; }
                }
            }
            return bestSpec >= 0;
        }

        // ---- 房主：Lua 通过命令设对决状态
        public bool DuelCmdOn(bool on, int cap)
        {
            if (!IsHost) { Log(L.T("对决：不是房主，忽略 duel 命令", "Duel: not the host, ignoring the duel command")); return false; }
            lock (sync)
            {
                if (cap < 0) cap = DuelCap;
                cap = Math.Max(0, Math.Min(DuelCapMax, cap));
                DuelCap = cap;
                if (on != DuelOn)
                {
                    DuelOn = on;
                    if (!on) { DuelFa = DuelFb = DuelRelay = 0; DuelLive = false; duelReports.Clear(); rxTracks.Clear(); duelScoreStr = ""; elector.Cur = 0; elector.Cand = 0; duelOffLeft = 3; lastDuelAnnounce = DateTime.MinValue; }
                    else { duelOffLeft = 0; lastDuelRep = DateTime.MinValue; }
                }
                MpCfg.DuelOn = on;
                if (on)
                {
                    // 房间 = 2 位选手 + 观众，人数上限跟着放宽（MpCfg.Cap；MpCfg.Max 只增不减，已经进来的人不赶）
                    int want = Math.Min(MpCfg.DuelLimit, 2 + cap);
                    if (MpCfg.Max < want) MpCfg.Max = want;
                    if (MpMax < want) MpMax = want;
                }
                duelDirty = true;
                lastDuelEval = DateTime.MinValue;
            }
            Log(L.T("对决：模式 ", "Duel: mode ") + (on ? "on" : "off") + L.T("，观众上限 ", ", spectator cap ") + cap);
            return true;
        }

        public bool DuelCmdSet(int fa, int fb)
        {
            if (!IsHost) return false;
            if (fa < 0) fa = 0;
            if (fb < 0) fb = 0;
            if (fa == fb) fb = 0;
            lock (sync)
            {
                if (fa != DuelFa || fb != DuelFb) elector.LastForce = DateTime.UtcNow;
                DuelFa = fa; DuelFb = fb;
                duelDirty = true;
                lastDuelEval = DateTime.MinValue;
            }
            Log(L.T("对决：这一局选手 ", "Duel: fighters ") + fa + " vs " + fb);
            return true;
        }

        public bool DuelCmdPhase(bool live)
        {
            if (!IsHost) return false;
            lock (sync)
            {
                if (live && !DuelLive) elector.LastForce = DateTime.UtcNow;     // 刚开打：几秒内不因为"收包断"强制换
                if (live != DuelLive) elector.Cand = 0;
                DuelLive = live;
                duelDirty = true;
            }
            Log(L.T("对决：", "Duel: ") + (live ? L.T("开打（转发机局中不按分数换）", "match live (relay is not re-picked by score during a match)") : L.T("打完（转发机可以按分数换）", "match over (relay may be re-picked by score)")));
            return true;
        }

        // ---- 发包路线
        // 对决模式开着：我是选手 → 只发给对手 + 转发机（转发机就是对手时只发一份，没有转发机只发对手）；观众不发状态包
        void DuelBroadcastState(string tagged, bool crit)
        {
            int me = MyPid, fa = DuelFa, fb = DuelFb, relay = DuelRelay;
            if (me != fa && me != fb) return;
            int other = me == fa ? fb : fa;
            if (other > 0 && other != me)
            {
                MpPeerState p = Get(other);
                if (p != null) { p.StateTx++; SendState(p, tagged, crit); }
            }
            if (relay > 0 && relay != other && relay != me)
            {
                MpPeerState p = Get(relay);
                if (p != null) { p.StateTx++; SendState(p, tagged, crit); }
            }
            // 没有转发机、我是房主（在上场）：观众都隐藏 IP（一直桥接房里人人都是）就选不出转发机，以前两位选手只互发，
            // 观众从开打起一包都收不到（11-25 22:31 观众 3 号"还没有别人的包"，替身 15 秒后收起、观战镜头没人可跟 → 一片白）。
            // 隐藏 IP 的观众本来就只经房主转发，所以这时房主自己把包发给每位观众
            if (relay == 0 && IsHost) DuelHostFeedSpecs(-1, tagged, crit);
        }

        // 房主选手兼转发：src = -1 是我自己的状态包（直接发），否则是对手的包（按转发信封发）
        void DuelHostFeedSpecs(int src, string tagged, bool crit)
        {
            List<MpPeerState> list;
            lock (sync) list = new List<MpPeerState>(peers.Values);
            int fa = DuelFa, fb = DuelFb, me = MyPid;
            for (int i = 0; i < list.Count; i++)
            {
                MpPeerState p = list[i];
                if (p.IsAi || p.Pid <= 0 || p.Pid == me || p.Pid == fa || p.Pid == fb || p.Pid == src) continue;
                if (src < 0) { p.StateTx++; SendState(p, tagged, crit); }
                else SendFwd(p, src, tagged, crit);
            }
        }

        // 收到并交给游戏的选手包（已去重）：记收包质量；我是转发机就转给每位观众（原样，保留 src / seq）
        void DuelAfterRx(int src, int seq, string tagged, bool allowForward = true)
        {
            int fa = DuelFa, fb = DuelFb;
            if (src != fa && src != fb) return;
            NoteRx(src, seq);
            int me = MyPid;
            if (allowForward && me > 0 && me == DuelRelay && me != fa && me != fb) DuelForward(src, tagged);
            // 没有转发机时房主选手把对手的包也转给观众（见 DuelBroadcastState）
            else if (allowForward && me > 0 && DuelRelay == 0 && IsHost && (me == fa || me == fb) && src != me) DuelHostFeedSpecs(src, tagged, Critical(tagged));
        }

        void DuelForward(int src, string tagged)
        {
            List<MpPeerState> list;
            lock (sync) list = new List<MpPeerState>(peers.Values);
            int fa = DuelFa, fb = DuelFb;
            bool crit = Critical(tagged);
            for (int i = 0; i < list.Count; i++)
            {
                MpPeerState p = list[i];
                if (p.Pid == src || p.Pid == fa || p.Pid == fb || p.Pid == MyPid) continue;
                SendFwd(p, src, tagged, crit);
            }
        }

        void SendFwd(MpPeerState p, int src, string tagged, bool crit)
        {
            bool directOk = !RelayOnly(p) && p.DirectVerified || p.DirectHandle != null || (p.Handle != null && !NeedVerifiedDirect);
            bool bridgeOk = !BridgePrimary && p.Route == PeerRoute.Bridge && p.BuHandle != 0 && p.BuConnected && !RelayOnly(p);
            bool sent = false;
            if (bridgeOk)
            {
                TrySend((object)p.BuHandle, Envelope(src, p.Pid, "dstate", MyPid, 0, tagged));
                sent = true;
            }
            else if (directOk && p.SendHandle != null && !Blocked(MyPid, p.Pid))
            {
                TrySend(p.SendHandle, Envelope(src, p.Pid, "dstate", MyPid, 0, tagged));
                sent = true;
            }
            if (!sent || p.Route == PeerRoute.Via || crit || p.DualSend || RelayOnly(p))
            {
                int relay = RelayOf(p);
                if (relay != 0 && relay != p.Pid && relay != MyPid)
                {
                    MpPeerState r = Get(relay);
                    if (r != null && r.SendHandle != null)
                    {
                        TrySend(r.SendHandle, Envelope(src, p.Pid, "dstate", relay, 1, tagged));
                        sent = true;
                    }
                }
            }
            if (sent) { p.FwdTx++; DuelFwd++; }
        }

        // ---- 收包质量（每位成员都记；观众报给房主，现任转发机据此扣分）
        void NoteRx(int src, int seq)
        {
            DateTime now = DateTime.UtcNow;
            lock (sync)
            {
                DuelRxTrack t;
                if (!rxTracks.TryGetValue(src, out t)) { t = new DuelRxTrack(); rxTracks[src] = t; }
                if (seq >= 0)
                {
                    if (t.LastSeq >= 0 && seq < t.LastSeq - 100) { t.WinBase = seq - 1; t.WinGot = 0; t.LastSeq = seq; }     // 选手重开了，seq 从头来
                    if (t.WinBase < 0) t.WinBase = seq - 1;
                    if (seq > t.LastSeq) t.LastSeq = seq;
                }
                t.WinGot++; t.Total++;
                if (t.LastAt != DateTime.MinValue)
                {
                    double g = (now - t.LastAt).TotalMilliseconds;
                    if (g > t.WinMaxGapMs) t.WinMaxGapMs = g;
                }
                t.LastAt = now;
            }
        }

        void FillRx(DuelReport r, DateTime now)
        {
            double minAge = -1, lossSum = 0, gap = 0;
            int n = 0;
            lock (sync)
            {
                DateTime snap = DateTime.UtcNow;     // 在锁内取快照，避免收包线程晚几毫秒把 LastAt 推到 now 后面、算出负数再被四舍五入成 rxage=-1
                int fa = DuelFa, fb = DuelFb;
                foreach (var kv in rxTracks)
                {
                    if (kv.Key != fa && kv.Key != fb) continue;
                    DuelRxTrack t = kv.Value;
                    if (t.LastAt == DateTime.MinValue) continue;
                    double age = (snap - t.LastAt).TotalMilliseconds;
                    if (age < 0) age = 0;
                    if (minAge < 0 || age < minAge) minAge = age;
                    int expected = t.LastSeq - t.WinBase;
                    if (expected > 0)
                    {
                        double l = 1.0 - (double)t.WinGot / expected;
                        lossSum += l < 0 ? 0 : l;
                        n++;
                    }
                    if (t.WinMaxGapMs > gap) gap = t.WinMaxGapMs;
                    t.WinBase = t.LastSeq; t.WinGot = 0; t.WinMaxGapMs = 0;
                }
            }
            r.RxAgeMs = minAge;
            r.RxLoss = n > 0 ? lossSum / n : 0;
            r.RxGapMs = gap;
        }

        // 本机测到的每对 RTT / 丢包摘要：直连能用就报直连的，不能用就报最好的一条经第三人的
        DuelReport MakeReport(DateTime now)
        {
            var r = new DuelReport();
            r.At = now;
            List<MpPeerState> list;
            lock (sync) list = new List<MpPeerState>(peers.Values);
            for (int i = 0; i < list.Count; i++)
            {
                MpPeerState p = list[i];
                if (p.Pid == MyPid || p.Pid <= 0) continue;
                double rtt = -1, loss = 0;
                bool du = p.DirectVerified && p.DirectRtt >= 0 && p.DirectLoss < 0.5;
                if (!BridgePrimary && p.Route == PeerRoute.Bridge && p.BuHandle != 0 && p.BuConnected && p.BuBridgeRtt >= 0) { rtt = p.BuBridgeRtt; loss = 0; }
                else if (du) { rtt = p.DirectRtt; loss = p.DirectLoss; }
                else
                {
                    List<MpProbe> ps;
                    lock (sync) ps = new List<MpProbe>(p.Probes.Values);
                    double bestSc = double.MaxValue;
                    for (int j = 0; j < ps.Count; j++)
                    {
                        MpProbe pr = ps[j];
                        if (pr.Rtt < 0 || pr.Miss >= 2) continue;
                        double sc = pr.Rtt + pr.Loss * 120.0;
                        if (sc < bestSc) { bestSc = sc; rtt = pr.Rtt; loss = pr.Loss; }
                    }
                }
                double ir, il;
                if (InjectGet(MyPid, p.Pid, out ir, out il)) { rtt = ir; loss = il; }
                r.Rtt[p.Pid] = rtt;
                r.Loss[p.Pid] = loss;
            }
            FillRx(r, now);
            return r;
        }

        string NetBody(DuelReport r)
        {
            var sb = new StringBuilder();
            sb.Append(WireTag.P + "MPNET\npid=").Append(MyPid).Append("\nepoch=").Append(Epoch).Append("\np=");
            bool first = true;
            var ids = new List<int>(r.Rtt.Keys);
            ids.Sort();
            for (int i = 0; i < ids.Count; i++)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(ids[i]).Append(':').Append(Kv.F(r.Rtt[ids[i]], "0")).Append(':').Append(Kv.F(r.Loss[ids[i]], "0.000"));
            }
            sb.Append("\nrxage=").Append(Kv.F(r.RxAgeMs, "0")).Append("\nrxloss=").Append(Kv.F(r.RxLoss, "0.000")).Append("\nrxgap=").Append(Kv.F(r.RxGapMs, "0")).Append('\n');
            return sb.ToString();
        }

        static double ParseD(string s, double dflt)
        {
            double v;
            return double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) ? v : dflt;
        }

        // 房主收一位成员的测速摘要（直连按地址认发送人 / 中转按中转头里的 from 认）
        void OnNet(object from, string s, int viaPid)
        {
            if (!IsHost || !DuelOn) return;
            var d = Kv.Parse(s);
            string v;
            int pid;
            if (!d.TryGetValue("pid", out v) || !int.TryParse(v, out pid)) return;
            int sender = viaPid > 0 ? viaPid : SenderPid(from);
            if (sender == 0 || sender != pid) { LogBadClaim("net pid=" + pid + " sender=" + sender); return; }
            var r = new DuelReport();
            r.At = DateTime.UtcNow;
            if (d.TryGetValue("p", out v) && v.Length > 0)
            {
                foreach (var part in v.Split(','))
                {
                    var f = part.Split(':');
                    int q;
                    if (f.Length < 3 || !int.TryParse(f[0], out q)) continue;
                    r.Rtt[q] = ParseD(f[1], -1);
                    r.Loss[q] = ParseD(f[2], 0);
                }
            }
            if (d.TryGetValue("rxage", out v)) r.RxAgeMs = ParseD(v, -1);
            if (d.TryGetValue("rxloss", out v)) r.RxLoss = ParseD(v, 0);
            if (d.TryGetValue("rxgap", out v)) r.RxGapMs = ParseD(v, 0);
            lock (sync)
            {
                duelReports[pid] = r;
                MpPeerState fp;
                if (viaPid == 0 && peers.TryGetValue(pid, out fp)) fp.LastDirectRx = DateTime.UtcNow;
            }
        }

        // 成员收房主宣布的对决状态：只认当前房主本人发的（同 ：直连按地址、中转按中转头里的发送人）；
        // 旧的（代数小 / 同代数 seq 不新）不认
        void OnDuel(object from, string s, int viaPid)
        {
            var d = Kv.Parse(s);
            string v;
            int owner = 0, epoch = 0, seq = 0;
            if (!d.TryGetValue("owner", out v) || !int.TryParse(v, out owner) || owner <= 0) return;
            if (d.TryGetValue("epoch", out v)) int.TryParse(v, out epoch);
            if (d.TryGetValue("seq", out v)) int.TryParse(v, out seq);
            int sender = viaPid > 0 ? viaPid : SenderPid(from);
            if (sender == 0 || sender != owner) { LogBadClaim("duel owner=" + owner + " sender=" + sender); return; }
            if (IsHost || owner != HostPid || epoch < Epoch) return;
            bool changed = false;
            string logLine = null;
            lock (sync)
            {
                MpPeerState fp;
                if (peers.TryGetValue(owner, out fp))
                {
                    if (viaPid > 0) fp.LastViaRx = DateTime.UtcNow; else fp.LastDirectRx = DateTime.UtcNow;
                }
                if (epoch < duelInEpoch || (epoch == duelInEpoch && seq <= duelInSeq)) return;
                duelInEpoch = epoch; duelInSeq = seq;
                int fa = 0, fb = 0, relay = 0, cap = DuelCap;
                bool on = d.TryGetValue("on", out v) && v == "1";
                bool live = d.TryGetValue("live", out v) && v == "1";
                if (d.TryGetValue("fa", out v)) int.TryParse(v, out fa);
                if (d.TryGetValue("fb", out v)) int.TryParse(v, out fb);
                if (d.TryGetValue("relay", out v)) int.TryParse(v, out relay);
                if (d.TryGetValue("cap", out v)) int.TryParse(v, out cap);
                changed = on != DuelOn || fa != DuelFa || fb != DuelFb || relay != DuelRelay || live != DuelLive || cap != DuelCap;
                if (changed)
                    logLine = L.T("对决：房主宣布 ", "Duel: host announced ") + (on ? "on" : "off") + " fa=" + fa + " fb=" + fb + " relay=" + relay + " live=" + (live ? 1 : 0) + " cap=" + cap + " epoch=" + epoch;
                DuelFa = fa; DuelFb = fb; DuelRelay = relay; DuelLive = live; DuelCap = cap;
                if (on != DuelOn)
                {
                    DuelOn = on;
                    if (!on) { rxTracks.Clear(); duelReports.Clear(); }
                }
                MpCfg.DuelOn = on;
                elector.Cur = relay;
            }
            if (logLine != null) Log(logLine);
        }

        // ---- 房主：算转发机、宣布
        void DuelTick(DateTime now)
        {
            if (MyPid <= 0) return;
            if (!DuelOn)
            {
                if (IsHost && duelOffLeft > 0 && (now - lastDuelAnnounce).TotalSeconds >= 0.7) { duelOffLeft--; DuelAnnounce(now); }
                return;
            }
            if (IsHost)
            {
                if ((now - lastDuelRep).TotalSeconds >= DuelReportEvery)
                {
                    lastDuelRep = now;
                    var rep = MakeReport(now);
                    lock (sync) duelReports[MyPid] = rep;
                }
                // 现任转发机一到掉线门槛（2 秒没包 / 告别）就马上重算，不等下一个 0.5 秒评估点（最多省 0.5 秒）
                bool relayGone = false;
                int curRelay = DuelRelay;
                if (curRelay > 0 && curRelay != MyPid && (now - lastDuelEval).TotalSeconds >= 0.05)
                {
                    lock (sync)
                    {
                        MpPeerState rp;
                        relayGone = !peers.TryGetValue(curRelay, out rp) || PeerGone(rp, now);
                    }
                }
                if (relayGone || (now - lastDuelEval).TotalSeconds >= DuelEvalEvery) { lastDuelEval = now; DuelEvaluate(now); }
                if (duelDirty || (now - lastDuelAnnounce).TotalSeconds >= DuelAnnounceEvery) DuelAnnounce(now);
            }
            else if ((now - lastNetReport).TotalSeconds >= DuelReportEvery && HostPid > 0 && HostPid != MyPid)
            {
                lastNetReport = now;
                SendControl(HostPid, NetBody(MakeReport(now)));
            }
        }

        void DuelAnnounce(DateTime now)
        {
            string body;
            lock (sync)
            {
                if (duelOutEpoch != Epoch) { duelOutEpoch = Epoch; duelOutSeq = 0; }     // 换了房主（代数变了）：seq 从头
                duelOutSeq++;
                duelDirty = false;
                lastDuelAnnounce = now;
                body = WireTag.P + "MPDUEL\non=" + (DuelOn ? 1 : 0) + "\nfa=" + DuelFa + "\nfb=" + DuelFb + "\nrelay=" + DuelRelay + "\nlive=" + (DuelLive ? 1 : 0)
                     + "\ncap=" + DuelCap + "\nepoch=" + Epoch + "\nowner=" + HostPid + "\nseq=" + duelOutSeq + "\n";
            }
            BroadcastControl(body);
        }

        void DuelEvaluate(DateTime now)
        {
            if (!IsHost || !DuelOn) return;
            int cur;
            string whyE = null, scoreStr, rxLog = "";
            int newRelay;
            lock (sync)
            {
                int me = MyPid;
                var alive = new Dictionary<int, bool>();
                var born = new Dictionary<int, DateTime>();
                alive[me] = true; born[me] = DateTime.MinValue;
                foreach (var kv in peers)
                {
                    int pid = kv.Key;
                    if (pid <= 0 || pid == me) continue;
                    MpPeerState p = kv.Value;
                    bool ok = !PeerGone(p, now);
                    alive[pid] = ok;
                    born[pid] = p.BornAt;
                }
                var staleIds = new List<int>();
                foreach (var k in duelReports.Keys) if (!alive.ContainsKey(k)) staleIds.Add(k);
                for (int i = 0; i < staleIds.Count; i++) duelReports.Remove(staleIds[i]);

                var fighters = new List<int>();
                bool aOk, bOk;
                if (DuelFa > 0 && alive.TryGetValue(DuelFa, out aOk) && aOk) fighters.Add(DuelFa);
                if (DuelFb > 0 && DuelFb != DuelFa && alive.TryGetValue(DuelFb, out bOk) && bOk) fighters.Add(DuelFb);
                // 候选 = 活着的、没上场的；兜底顺序：房主（不上场时）优先，其余按进房先后
                var cands = new List<int>();
                foreach (var kv in alive) if (kv.Value && !fighters.Contains(kv.Key) && !(peers.ContainsKey(kv.Key) && peers[kv.Key].Hidden)) cands.Add(kv.Key);     // 隐藏 IP 的人不当转发机
                cands.Sort(delegate(int a, int b)
                {
                    if (a == me) return b == me ? 0 : -1;
                    if (b == me) return 1;
                    int c = born[a].CompareTo(born[b]);
                    return c != 0 ? c : a.CompareTo(b);
                });

                cur = DuelRelay;
                // 现任的收包情况：其他观众报上来的丢包 / 间隔平均
                double rxLoss = -1, rxGap = 0;
                {
                    double sl = 0, sg = 0; int n = 0;
                    for (int i = 0; i < cands.Count; i++)
                    {
                        int sId = cands[i];
                        DuelReport rs;
                        if (sId == cur || !duelReports.TryGetValue(sId, out rs) || (now - rs.At).TotalSeconds > RelayReportFreshSec || rs.RxAgeMs < 0) continue;
                        sl += rs.RxLoss; sg += rs.RxGapMs; n++;
                    }
                    if (n > 0) { rxLoss = sl / n; rxGap = sg / n; }
                }
                var scores = new Dictionary<int, double>();
                for (int i = 0; i < cands.Count; i++)
                {
                    int c = cands[i];
                    DuelReport rc;
                    if (!duelReports.TryGetValue(c, out rc) || (now - rc.At).TotalSeconds > RelayReportFreshSec) { scores[c] = double.PositiveInfinity; continue; }
                    var fR = new List<double>(); var fL = new List<double>();
                    for (int j = 0; j < fighters.Count; j++)
                    {
                        double v1, v2;
                        if (!rc.Rtt.TryGetValue(fighters[j], out v1)) v1 = -1;
                        if (!rc.Loss.TryGetValue(fighters[j], out v2)) v2 = 0;
                        fR.Add(v1); fL.Add(v2);
                    }
                    var sR = new List<double>(); var sL = new List<double>();
                    for (int j = 0; j < cands.Count; j++)
                    {
                        if (cands[j] == c) continue;
                        double v1, v2;
                        if (!rc.Rtt.TryGetValue(cands[j], out v1)) v1 = -1;
                        if (!rc.Loss.TryGetValue(cands[j], out v2)) v2 = 0;
                        sR.Add(v1); sL.Add(v2);
                    }
                    scores[c] = RelayScore(fR, fL, sR, sL, c == cur ? rxLoss : -1, c == cur ? rxGap : 0);
                }
                var ssb = new StringBuilder();
                for (int i = 0; i < cands.Count; i++)
                {
                    if (i > 0) ssb.Append(',');
                    double sc = scores[cands[i]];
                    ssb.Append(cands[i]).Append(':').Append(double.IsInfinity(sc) ? "-" : Kv.F(sc, "0.0"));
                }
                scoreStr = ssb.ToString();
                duelScoreStr = scoreStr;

                bool curBad = false;
                string badWhy = null;
                if (cur != 0)
                {
                    bool isMember = alive.ContainsKey(cur);
                    if (!isMember) { curBad = true; badWhy = "现任转发机离房了"; }
                    else if (!alive[cur]) { curBad = true; badWhy = "现任转发机掉线（超过 " + RelayLostAfterSec.ToString("0") + " 秒没动静）"; }
                    else if (fighters.Contains(cur)) { curBad = true; badWhy = "现任转发机上场当选手了"; }
                }
                // 观众大面积收不到转发包：现任自己直接收选手的包是新鲜的（选手在发），但至少一半观众 2.5 秒没收到任何选手的包
                bool rxBreak = false;
                string rxDetail = "";
                if (DuelLive && cur != 0 && !curBad && fighters.Count > 0)
                {
                    DuelReport rr;
                    bool relayFresh = duelReports.TryGetValue(cur, out rr)
                                      && (now - rr.At).TotalSeconds <= RelayRxReportFreshSec
                                      && rr.At >= elector.LastForce
                                      && rr.RxAgeMs >= 0 && rr.RxAgeMs <= RelayRxFreshMs;
                    if (relayFresh)
                    {
                        rxDetail = " rx[relay " + cur + " age=" + Kv.F(rr.RxAgeMs, "0") + " rep=" + Kv.F((now - rr.At).TotalMilliseconds, "0") + "ms";
                        int total = 0, dead = 0;
                        for (int i = 0; i < cands.Count; i++)
                        {
                            DuelReport rs;
                            if (cands[i] == cur || !duelReports.TryGetValue(cands[i], out rs)
                                || (now - rs.At).TotalSeconds > RelayRxReportFreshSec
                                || rs.At < elector.LastForce) continue;
                            total++;
                            if (rs.RxAgeMs < 0 || rs.RxAgeMs > RelayRxDeadMs) dead++;
                            rxDetail += "; " + cands[i] + " age=" + Kv.F(rs.RxAgeMs, "0") + " rep=" + Kv.F((now - rs.At).TotalMilliseconds, "0") + "ms";
                        }
                        rxBreak = total > 0 && dead * 2 >= total;
                        rxDetail += "]";
                    }
                }
                elector.Cur = cur;
                newRelay = elector.Decide(now, DuelLive, curBad, badWhy, rxBreak, scores, cands, out whyE);
                if (newRelay != cur) { DuelRelay = newRelay; duelDirty = true; }
                if (rxBreak) rxLog = rxDetail;
            }
            if (newRelay != cur || whyE != null)
                Log(L.T("对决转发机：", "Duel relay: ") + (cur == 0 ? "-" : cur.ToString()) + " → " + (newRelay == 0 ? "-" : newRelay.ToString())
                    + L.T("，原因：", ", why: ") + (whyE ?? "") + L.T("；候选分数 ", "; candidate scores ") + scoreStr + " live=" + (DuelLive ? 1 : 0) + rxLog);
        }

        // ---- 观众已满：加入被拒（房主在 NoteMp 里、给新来的地址回 4NMPREFUSE 带原因）。返回 true = 拒了，调用方别再收这个人
        public bool DuelRefuse(object from)
        {
            if (!IsHost || !DuelOn || from == null) return false;
            if (ByHandle(from) != null) return false;      // 已经在房间里的（重连 / 保活握手）不算新人
            int members;
            lock (sync) members = peers.Count + 1;
            if (members < 2 + DuelCap) return false;
            DuelRefused++;
            TrySend(from, WireTag.P + "MPREFUSE\nwhy=specfull\ncap=" + DuelCap + "\n");
            string key = from.ToString();
            DateTime t;
            if (!refuseLogAt.TryGetValue(key, out t) || (DateTime.UtcNow - t).TotalSeconds > 5.0)
            {
                refuseLogAt[key] = DateTime.UtcNow;
                Log(L.T("对决：观众已满（上限 ", "Duel: spectators full (cap ") + DuelCap + L.T("），拒绝 ", "), refused ") + key);
            }
            return true;
        }

        // 对决模式下房间人数到顶（编号分配满了，没走到"观众已满"那条）：也明说"房间已满"，不让人默默排队。
        // 普通多人房满了照旧排队等空位
        public bool DuelRefuseFull(object from)
        {
            if (!IsHost || !DuelOn || from == null) return false;
            if (ByHandle(from) != null) return false;
            DuelRefused++;
            TrySend(from, WireTag.P + "MPREFUSE\nwhy=full\ncap=" + MpCfg.Max + "\n");
            string key = from.ToString();
            DateTime t;
            if (!refuseLogAt.TryGetValue(key, out t) || (DateTime.UtcNow - t).TotalSeconds > 5.0)
            {
                refuseLogAt[key] = DateTime.UtcNow;
                Log(L.T("对决：房间已满（上限 ", "Duel: room full (cap ") + MpCfg.Max + L.T(" 人），拒绝 ", "), refused ") + key);
            }
            return true;
        }
        public bool TellOldClient(object from, string hello)
        {
            if (!IsHost || from == null || hello == null) return false;
            if (!hello.StartsWith(WireTag.P + "HELLO", StringComparison.Ordinal) || hello.Contains("\nmp=1") || !hello.Contains("\npv=")) return false;
            if (ByHandle(from) != null) return false;
            string key = from.ToString();
            DateTime now = DateTime.UtcNow, t;
            if (oldHelloAt.TryGetValue(key, out t) && (now - t).TotalSeconds < 1.0) return true;
            oldHelloAt[key] = now;
            OldRefused++;
            TrySend(from, WireTag.P + "HELLO\npv=" + Proto.Version + "\nav=" + Proto.App + "\nmproom=1\n");
            if (!refuseLogAt.TryGetValue("old:" + key, out t) || (now - t).TotalSeconds > 5.0)
            {
                refuseLogAt["old:" + key] = now;
                string av = null;
                foreach (var ln in hello.Split('\n')) if (ln.StartsWith("av=", StringComparison.Ordinal)) av = ln.Substring(3);
                Log(L.T("多人房：", "Multiplayer room: ") + key + L.T(" 用 1v1 方式来连（对方 v", " tried to join as 1v1 (their v") + (av ?? "?")
                    + L.T("，多半是旧版），回了版本号让它提示更新", ", probably an old version); replied with our version so it shows an update hint"));
            }
            return true;
        }

        // 想加入的人收到房主的拒绝：记下原因，Session 看到后断开并提示
        void OnRefuse(object from, string s)
        {
            if (IsHost || hostConfirmed) return;
            if (from != null && SenderPid(from) == 0) { LogBadClaim("refuse from unknown sender"); return; }
            var d = Kv.Parse(s);
            string why, cap;
            d.TryGetValue("why", out why);
            d.TryGetValue("cap", out cap);
            if (why == "specfull") RefusedMsg = L.T("观众已满（上限 ", "Spectators are full (cap ") + (cap ?? "?") + L.T("）", ")");
            else if (why == "full") RefusedMsg = L.T("房间已满（上限 ", "The room is full (cap ") + (cap ?? "?") + L.T(" 人）", ")");
            else RefusedMsg = L.T("被房主拒绝：", "Refused by the host: ") + (why ?? "");
            if (RefusedWhy == null) Log(L.T("对决：被房主拒绝，原因 ", "Duel: refused by the host, reason ") + (why ?? "?"));
            RefusedWhy = why ?? "refused";
        }

        // session.txt 给游戏的对决字段（对决模式关着 = 什么都不写）
        public string DuelLines()
        {
            if (!DuelOn) return "";
            var sb = new StringBuilder();
            sb.Append("\nduel=1\nduelfa=").Append(DuelFa).Append("\nduelfb=").Append(DuelFb).Append("\nduelrelay=").Append(DuelRelay)
              .Append("\nduelrole=").Append(DuelRole).Append("\nduellive=").Append(DuelLive ? 1 : 0).Append("\nduelcap=").Append(DuelCap)
              .Append("\nduelepoch=").Append(Epoch).Append("\nduelfwd=").Append(DuelFwd).Append("\nduelrefused=").Append(DuelRefused);
            var stx = new StringBuilder();
            var rx = new StringBuilder();
            lock (sync)
            {
                var ids = new List<int>(peers.Keys);
                ids.Sort();
                for (int i = 0; i < ids.Count; i++)
                {
                    MpPeerState p = peers[ids[i]];
                    if (stx.Length > 0) stx.Append(',');
                    stx.Append(p.Pid).Append(':').Append(p.StateTx).Append(':').Append(p.FwdTx);
                }
                var rids = new List<int>(rxTracks.Keys);
                rids.Sort();
                for (int i = 0; i < rids.Count; i++)
                {
                    if (rx.Length > 0) rx.Append(',');
                    rx.Append(rids[i]).Append(':').Append(rxTracks[rids[i]].Total);
                }
                sb.Append("\nduelstx=").Append(stx).Append("\nduelrx=").Append(rx).Append("\nduelsc=").Append(duelScoreStr);
            }
            return sb.ToString();
        }

        public string ProbeStats()
        {
            var sb = new StringBuilder();
            lock (sync)
            {
                var ids = new List<int>(peers.Keys);
                ids.Sort();
                for (int i = 0; i < ids.Count; i++)
                {
                    MpPeerState p = peers[ids[i]];
                    foreach (var kv in p.Probes)
                    {
                        if (sb.Length > 0) sb.Append(';');
                        sb.Append(p.Pid).Append('>').Append(kv.Key).Append(':')
                          .Append(Kv.F(kv.Value.Rtt, "0")).Append(':').Append(Kv.F(kv.Value.Loss, "0.00")).Append(':').Append(kv.Value.Miss);
                    }
                }
            }
            return sb.ToString();
        }

        public string StatsLine()
        {
            var sb = new StringBuilder();
            lock (sync)
            {
                var ids = new List<int>(peers.Keys);
                ids.Sort();
                for (int i = 0; i < ids.Count; i++)
                {
                    MpPeerState p = peers[ids[i]];
                    if (i > 0) sb.Append(';');
                    string rt = p.Route == PeerRoute.Bridge ? "b" : (p.Route == PeerRoute.Direct ? "d" : "v");
                    sb.Append(p.Pid).Append(':').Append(rt).Append(':')
                      .Append(Kv.F(p.DirectRtt, "0")).Append(':').Append(Kv.F(p.DirectLoss, "0.00")).Append(':')
                      .Append(p.Route == PeerRoute.Via ? p.RelayPid : 0).Append(':').Append(p.DualSend ? 1 : 0)
                      .Append(':').Append(p.DirectRxCount).Append(':').Append(p.ViaRxCount).Append(':').Append(p.DirectMaxLoss).Append(':').Append((p.RouteWhy ?? "").Replace(':', '/'));
                }
            }
            return sb.ToString();
        }

        bool IsBuHandle(MpPeerState p, object h)
        {
            return !BridgePrimary && p != null && p.BuHandle != 0 && h != null && h.Equals((object)p.BuHandle);
        }

        MpPeerState PeerByBuHandle(uint h)
        {
            if (h == 0) return null;
            lock (sync)
            {
                foreach (var p in peers.Values)
                    if (p.BuHandle == h) return p;
            }
            return null;
        }

        void EnsureBuConnHandler()
        {
            if (buSub) return;
            Bridge.RoomTake("多人房按需升级桥接");     // 12-21 附近模式先让出桥接
            Bridge.OnConnStatus += OnBuConnStatus;
            buSub = true;
        }

        public bool IsJoinHandle(object h)
        {
            if (!(h is uint)) return false;
            lock (sync) return joinHandles.Contains((uint)h);
        }

        // 房主：大厅服务器在 PEER 里带了加入者的桥接 ID
        public void AllowJoinBridge(ulong sid)
        {
            if (sid == 0UL || !IsHost || BridgePrimary) return;
            bool fresh;
            lock (sync)
            {
                fresh = !joinAllow.ContainsKey(sid);
                joinAllow[sid] = DateTime.UtcNow.AddSeconds(60);
            }
            EnsureBuConnHandler();
            EnsureBuListen();
            if (fresh) Log(L.T("多人桥接入房：大厅服务器介绍了一位可经桥接加入的玩家，监听虚拟端口 ", "Mesh bridge join: the lobby introduced a player who may join over the bridge, listening vport ") + BuPort(MyPid));
        }

        // 客机：连房主（hostPid = 房主编号，决定虚拟端口）。返回连接号，0 = 没连成
        public uint ConnectJoinBridge(ulong hostSid, int hostPid)
        {
            if (hostSid == 0UL || IsHost || BridgePrimary) return 0;
            EnsureBuConnHandler();
            JoinBridgeUp = false;
            JoinBridgeLost = false;
            uint h = Bridge.ConnectP2P(hostSid, BuPort(hostPid > 0 ? hostPid : 1));
            if (h != 0) lock (sync) joinHandles.Add(h);
            Log(L.T("多人桥接入房：连房主虚拟端口 ", "Mesh bridge join: connecting to host vport ") + BuPort(hostPid > 0 ? hostPid : 1) + (h != 0 ? "" : L.T("（没连成）", " (failed)")));
            return h;
        }

        // 房主：这位玩家先经 UDP 进了房（房主收得到它、它收不到房主），后来改经桥接又来握手 → 原编号改挂到桥接连接上，地址全清（按隐藏 IP）
        public bool RebindToBridge(int pid, object h)
        {
            if (!IsHost || pid <= 0 || !(h is uint)) return false;
            lock (sync)
            {
                MpPeerState p;
                if (!peers.TryGetValue(pid, out p) || p.IsAi) return false;
                p.Handle = h;
                p.DirectHandle = null;
                p.AltHandle = null;
                p.AltVerified = false;
                p.Addr = "";
                p.LanAddr = "";
                p.V6Addr = "";
                p.Hidden = true;
                p.DirectVerified = true;
                p.LastDirectRx = DateTime.UtcNow;
            }
            Log(L.T("多人桥接入房：", "Mesh bridge join: ") + pid + L.T(" 号改经桥接连着（之前的直连只通一边）", " now connected over the bridge (its direct link was one-way)"));
            return true;
        }

        public void CloseJoinBridge()
        {
            List<uint> hs;
            lock (sync) { hs = new List<uint>(joinHandles); joinHandles.Clear(); joinAllow.Clear(); }
            JoinBridgeUp = false;
            for (int i = 0; i < hs.Count; i++) { try { Bridge.Close(hs[i], false); } catch (Exception) { } }
        }

        // 桥接连接状态：是入房那条就在这里处理完，返回 true
        bool OnJoinConnStatus(uint h, int st, ulong remoteSid)
        {
            bool mine;
            lock (sync) mine = joinHandles.Contains(h);
            if (st == Bridge.StConnecting && !mine && IsHost && remoteSid != 0UL)
            {
                // 自动换线（BridgeUp 测速）和"经桥接入房"共用这一个虚拟端口 / 这一个回调。
                // 这位对端刚发过 BUASK，正在等它的测速连接：这条就是测速那条，必须先让给桥接测速，
                // 否则会被下面当成"经桥接入房"吃掉（测速包全进 JoinBridgeRx），15 秒测不到就放弃、整局不再换线。
                bool buWants = false;
                lock (sync)
                {
                    foreach (var bp in peers.Values)
                        if (bp.Pid > MyPid && bp.BridgeId == remoteSid && bp.BuHandle == 0 && !bp.BuAbandoned
                            && bp.BuPhase >= BuAsked && bp.BuPhase <= BuMeasuring) { buWants = true; break; }
                }
                if (buWants)
                {
                    Log(L.T("多人桥接：", "Mesh bridge: ") + remoteSid + L.T(" 的测速连接（刚发过 BUASK），不按入房处理", " speed-test connection (BUASK just came in), not a bridge join"));
                    return false;
                }
                bool ok;
                lock (sync)
                {
                    DateTime until;
                    ok = joinAllow.TryGetValue(remoteSid, out until) && DateTime.UtcNow < until;
                    if (ok) joinHandles.Add(h);
                }
                if (!ok) return false;
                bool acc = Bridge.Accept(h);
                Log(L.T("多人桥接入房：接住加入者的桥接连接 ", "Mesh bridge join: accepted a joiner's bridge connection ") + h + (acc ? "" : L.T("（接受失败）", " (accept failed)")));
                if (!acc) { lock (sync) joinHandles.Remove(h); try { Bridge.Close(h, false); } catch (Exception) { } }
                return true;
            }
            if (!mine) return false;
            if (st == Bridge.StConnected)
            {
                if (!IsHost) JoinBridgeUp = true;
                Log(L.T("多人桥接入房：桥接已连上（连接 ", "Mesh bridge join: bridge connected (conn ") + h + "）");
            }
            else if (st == Bridge.StClosedByPeer || st == Bridge.StProblem)
            {
                lock (sync) joinHandles.Remove(h);
                try { Bridge.Close(h, false); } catch (Exception) { }
                if (!IsHost) { JoinBridgeUp = false; JoinBridgeLost = true; }
                Log(L.T("多人桥接入房：桥接连接 ", "Mesh bridge join: bridge connection ") + h + (st == Bridge.StClosedByPeer ? L.T(" 被对方关了", " closed by peer") : L.T(" 出错断开", " dropped")));
            }
            return true;
        }

        void EnsureBuListen()
        {
            if (buListening || MyPid <= 0) return;
            Bridge.Listen(BuPort(MyPid));
            Bridge.SetHosting(false);
            buListening = true;
            Log(L.T("多人桥接：开始监听虚拟端口 ", "Mesh bridge: listening vport ") + BuPort(MyPid));
        }

        void ClosePeerBridge(MpPeerState p)
        {
            if (p == null) return;
            uint h = p.BuHandle;
            p.BuHandle = 0;
            p.BuConnected = false;
            if (h != 0) { try { Bridge.Close(h, false); } catch (Exception) { } }
        }

        public void CloseBridge()
        {
            if (BridgePrimary) return;
            List<MpPeerState> list;
            lock (sync)
            {
                list = new List<MpPeerState>(peers.Values);
                for (int i = 0; i < list.Count; i++)
                {
                    var p = list[i];
                    if (p.Route == PeerRoute.Bridge) { p.Route = PeerRoute.Direct; p.RelayPid = 0; p.DualSend = false; }
                    p.BuPhase = BuDone;
                    p.BuAbandoned = true;
                    ClosePeerBridge(p);
                }
            }
            if (buSub) { Bridge.OnConnStatus -= OnBuConnStatus; buSub = false; Bridge.RoomDrop(); }
            if (buListening) { try { Bridge.Unlisten(); } catch (Exception) { } buListening = false; }
        }

        public int PumpBridge()
        {
            if (!Enabled || BridgePrimary) return 0;
            bool need = buSub || buListening;
            if (!need) lock (sync) need = joinHandles.Count > 0;
            if (!need)
            {
                lock (sync)
                {
                    foreach (var p in peers.Values)
                        if (p.BuHandle != 0 || (p.BuPhase >= BuConnecting && p.BuPhase <= BuActive)) { need = true; break; }
                }
            }
            if (!need) return 0;
            Bridge.Pump();
            int got = 0;
            while (true)
            {
                KeyValuePair<uint, byte[]> m;
                lock (Bridge.Data) { if (Bridge.Data.Count == 0) break; m = Bridge.Data.Dequeue(); }
                MpPeerState fp = PeerByBuHandle(m.Key);
                if (fp == null)
                {
                    // 入房那条桥接：原样交给 ServerLink（它按直连收包那套验签 / 收人 / 认房主）
                    if (JoinBridgeRx != null && IsJoinHandle((object)m.Key))
                    {
                        bool took = false;
                        try { took = JoinBridgeRx((object)m.Key, m.Value); } catch (Exception ex) { Log("JoinBridgeRx: " + ex.Message); }
                        if (took) got++;
                    }
                    continue;
                }
                string s = Verify != null ? Verify(m.Value) : null;
                if (s == null) continue;
                fp.LastBuRx = DateTime.UtcNow;
                int g;
                long rxBefore = MpRx;
                if (HandlePacket((object)m.Key, s, out g))
                {
                    if (MpRx > rxBefore) got += (int)(MpRx - rxBefore);
                    else got += g;
                }
            }
            return got;
        }

        void OnBuConnStatus(uint h, int st, ulong remoteSid)
        {
            if (BridgePrimary || h == 0) return;
            if (OnJoinConnStatus(h, st, remoteSid)) return;     // 入房那条桥接
            if (st == Bridge.StConnecting)
            {
                MpPeerState existing = PeerByBuHandle(h);
                if (existing != null) return;
                MpPeerState match = null;
                if (CanAutoBridge && remoteSid != 0UL)
                {
                    lock (sync)
                    {
                        foreach (var p in peers.Values)
                        {
                            if (p.Pid > MyPid && p.BridgeId == remoteSid && !p.Hidden && !p.BuAbandoned
                                && p.BuHandle == 0 && (p.BuPhase >= BuAsked && p.BuPhase <= BuActive))
                            {
                                match = p;
                                p.BuHandle = h;
                                p.BuConnected = false;
                                if (p.BuPhase < BuConnecting) { p.BuPhase = BuConnecting; p.BuConnSince = DateTime.UtcNow; }
                                break;
                            }
                        }
                    }
                }
                if (match != null) Bridge.Accept(h);
                else
                {
                    Log(L.T("多人桥接：收到一条桥接连接（对端 ", "Mesh bridge: incoming connection (peer ") + remoteSid
                            + L.T("）但没有对应 / 正在测速的对端 → 关掉", ") with no matching speed-test peer -> closed"));
                    try { Bridge.Close(h, false); } catch (Exception) { }
                }
                return;
            }
            if (st == Bridge.StConnected)
            {
                MpPeerState p = PeerByBuHandle(h);
                if (p == null && remoteSid != 0UL)
                {
                    lock (sync)
                    {
                        foreach (var q in peers.Values)
                        {
                            if (q.Pid > MyPid && q.BridgeId == remoteSid && !q.Hidden && !q.BuAbandoned
                                && q.BuHandle == 0 && q.BuPhase >= BuAsked && q.BuPhase <= BuMeasuring)
                            {
                                q.BuHandle = h;
                                p = q;
                                break;
                            }
                        }
                    }
                }
                if (p != null)
                {
                    p.BuConnected = true;
                    p.LastBuRx = DateTime.UtcNow;
                    if (p.BuPhase < BuMeasuring)
                    {
                        p.BuPhase = BuMeasuring;
                        p.BuConnSince = DateTime.UtcNow;
                        p.BuBrRtts.Clear();
                        p.LastBuBrProbeAt = DateTime.MinValue;
                    }
                    Log(L.T("多人桥接：已连上对端 ", "Mesh bridge: connected peer ") + p.Pid + L.T("，开始测 6 次桥接延迟", ", measuring 6 RTT samples"));
                }
                return;
            }
            if (st == Bridge.StClosedByPeer || st == Bridge.StProblem)
            {
                MpPeerState p = PeerByBuHandle(h);
                if (p != null)
                {
                    if (p.Route == PeerRoute.Bridge)
                        SwitchBackDirect(p, st == Bridge.StClosedByPeer ? "对端关闭桥接" : "桥接连接出错");
                    else if (!p.BuAbandoned)
                        AbandonPeerBridge(p, st == Bridge.StClosedByPeer ? "对端关闭桥接" : "桥接连接失败");
                }
            }
        }

        void SwitchBackDirect(MpPeerState p, string why)
        {
            if (p == null) return;
            if (p.Route == PeerRoute.Bridge)
            {
                p.Route = PeerRoute.Direct;
                p.RelayPid = 0;
                p.BetterTicks = 0;
                p.DualSend = false;
            }
            Log(L.T("多人桥接：对端 ", "Mesh bridge: peer ") + p.Pid + L.T(" 切回直连（", " switched back to direct (") + why + "）");
            AbandonPeerBridge(p, null);
        }

        void AbandonPeerBridge(MpPeerState p, string why)
        {
            if (p == null) return;
            p.BuAbandoned = true;
            p.BuPhase = BuDone;
            p.BuPeerActive = false;
            p.BuGiveUpAt = DateTime.MinValue;
            if (!string.IsNullOrEmpty(why))
                Log(L.T("多人桥接：放弃对端 ", "Mesh bridge: gave up peer ") + p.Pid + "（" + why + "）");
            ClosePeerBridge(p);
        }

        void BuTick(MpPeerState p, DateTime now)
        {
            if (p == null || BridgePrimary) return;
            if (!CanAutoBridgeCfg || RelayOnly(p) || p.Hidden)
            {
                if (p.Route == PeerRoute.Bridge) SwitchBackDirect(p, "当前配置关闭桥接");
                return;
            }
            if (p.BuGiveUpAt != DateTime.MinValue)
            {
                if (p.BuPeerActive) p.BuGiveUpAt = DateTime.MinValue;
                else if ((now - p.BuGiveUpAt).TotalSeconds >= 2.0) { p.BuGiveUpAt = DateTime.MinValue; ClosePeerBridge(p); }
            }
            if (p.DirectVerified && p.SendHandle != null && !Blocked(MyPid, p.Pid) && !p.BuAbandoned && p.BuPhase != BuDone)
            {
                if ((now - p.LastBuDirProbeAt).TotalSeconds >= BridgeUp.ProbeIntervalSec)
                {
                    p.LastBuDirProbeAt = now;
                    TrySend(p.SendHandle, WireTag.P + "BUPING\nk=d\nt=" + MonoMs() + "\n");
                }
            }
            if (!CanAutoBridge || p.BuAbandoned) return;

            if (p.BuPhase == BuNone)
            {
                if (p.DirectVerified && p.BuDirRtts.Count >= BridgeUp.DirectSamples)
                {
                    var rec = BridgeUp.Recent(p.BuDirRtts, BridgeUp.DirectSamples);
                    if (BridgeUp.ShouldStayDirect(rec, BridgeUp.ThresholdMs))
                    {
                        p.BuPhase = BuDone;
                        Log(L.T("多人桥接：直连延迟合适（", "Mesh bridge: direct fast enough (") + Kv.F(BridgeUp.Median(rec), "0") + " <= " + BridgeUp.ThresholdMs + L.T(" ms），对端 ", " ms), peer ") + p.Pid + L.T(" 保持直连", " stays direct"));
                    }
                    else if (BridgeUp.ShouldTry(rec, BridgeUp.ThresholdMs))
                    {
                        EnsureBuConnHandler();
                        if (MyPid < p.Pid) EnsureBuListen();
                        p.BuPhase = BuAsked;
                        p.BuConnSince = now;
                        p.LastBuAskAt = DateTime.MinValue;
                        Log(L.T("多人桥接：直连较慢（", "Mesh bridge: direct slow (") + Kv.F(BridgeUp.Median(rec), "0") + " > " + BridgeUp.ThresholdMs + L.T(" ms），向对端 ", " ms), asking peer ") + p.Pid + L.T(" 询问桥接", " for bridge ID"));
                    }
                }
            }
            else if (p.BuPhase == BuAsked)
            {
                if ((now - p.BuConnSince).TotalSeconds >= BridgeUp.ConnectTimeoutSec)
                {
                    AbandonPeerBridge(p, "询问桥接 15 秒无应答");
                }
                else if ((now - p.LastBuAskAt).TotalSeconds >= BridgeUp.ProbeIntervalSec && p.SendHandle != null && p.DirectVerified && !Blocked(MyPid, p.Pid))
                {
                    p.LastBuAskAt = now;
                    TrySend(p.SendHandle, WireTag.P + "BUASK\nsid=" + Bridge.MyId + "\n");
                }
            }
            else if (p.BuPhase == BuConnecting)
            {
                if ((now - p.BuConnSince).TotalSeconds >= BridgeUp.ConnectTimeoutSec)
                    AbandonPeerBridge(p, "桥接 15 秒未连上");
            }
            else if (p.BuPhase == BuMeasuring)
            {
                if (!p.BuConnected || p.BuHandle == 0) { AbandonPeerBridge(p, "测速期间桥接断开"); return; }
                if ((now - p.BuConnSince).TotalSeconds >= BridgeUp.ConnectTimeoutSec) { AbandonPeerBridge(p, "桥接测速 15 秒超时"); return; }
                if ((now - p.LastBuBrProbeAt).TotalSeconds >= BridgeUp.ProbeIntervalSec)
                {
                    p.LastBuBrProbeAt = now;
                    TrySend((object)p.BuHandle, WireTag.P + "BUPING\nk=b\nt=" + MonoMs() + "\n");
                }
                if (p.BuBrRtts.Count >= BridgeUp.BridgeSamples)
                {
                    double brMed = BridgeUp.Median(BridgeUp.Recent(p.BuBrRtts, BridgeUp.BridgeSamples));
                    double curMed = -1;
                    if (p.Route == PeerRoute.Via && p.RelayPid != 0 && p.Probes.ContainsKey(p.RelayPid) && p.Probes[p.RelayPid].Rtt >= 0)
                        curMed = p.Probes[p.RelayPid].Rtt;
                    else if (p.BuDirRtts.Count > 0)
                        curMed = BridgeUp.Median(BridgeUp.Recent(p.BuDirRtts, BridgeUp.DirectSamples));
                    else
                        curMed = p.DirectRtt;

                    if (BridgeUp.ShouldSwitch(brMed, curMed))
                    {
                        p.Route = PeerRoute.Bridge;
                        p.RelayPid = 0;
                        p.DualSend = false;
                        p.BetterTicks = 0;
                        p.BuBridgeRtt = brMed;
                        p.BuPhase = BuActive;
                        p.BuSwitchedAt = now;
                        p.LastBuRx = now;
                        p.LastBuCheckAt = now;
                        TrySend((object)p.BuHandle, WireTag.P + "BUGO\non=1\n");
                        Log(L.T("多人桥接：对端 ", "Mesh bridge: peer ") + p.Pid + L.T(" 切换到桥接（桥接 ", " switched to bridge (bridge ") + Kv.F(brMed, "0") + " ms + 20 < " + Kv.F(curMed, "0") + " ms）");
                    }
                    else
                    {
                        p.BuAbandoned = true;
                        p.BuPhase = BuDone;
                        p.BuGiveUpAt = p.BuPeerActive ? DateTime.MinValue : now;
                        Log(L.T("多人桥接：桥接不够快（桥接 ", "Mesh bridge: bridge not faster (bridge ") + Kv.F(brMed, "0") + " ms, current " + Kv.F(curMed, "0") + L.T(" ms），对端 ", " ms), peer ") + p.Pid + L.T(" 保持原路线", " stays on current route"));
                    }
                }
            }
            else if (p.BuPhase == BuActive)
            {
                if (p.BuHandle == 0 || !p.BuConnected) { SwitchBackDirect(p, "桥接连接断开"); return; }
                if ((now - p.LastBuRx).TotalSeconds >= BridgeUp.SilentTimeoutSec) { SwitchBackDirect(p, "桥接静默超过 1 秒"); return; }
                if ((now - p.LastBuBrProbeAt).TotalSeconds >= BridgeUp.ProbeIntervalSec)
                {
                    p.LastBuBrProbeAt = now;
                    TrySend((object)p.BuHandle, WireTag.P + "BUPING\nk=b\nt=" + MonoMs() + "\n");
                }
                if ((now - p.BuSwitchedAt).TotalSeconds >= BridgeUp.CheckDelaySec && (now - p.LastBuCheckAt).TotalSeconds >= BridgeUp.ProbeIntervalSec)
                {
                    p.LastBuCheckAt = now;
                    if ((now - p.LastBuDirRx).TotalSeconds <= 3.0 && p.BuDirRtts.Count >= 4 && p.BuBrRtts.Count >= 4)
                    {
                        string why;
                        if (BridgeUp.ShouldSwitchBack(BridgeUp.Recent(p.BuDirRtts, BridgeUp.CheckSamples), BridgeUp.Recent(p.BuBrRtts, BridgeUp.CheckSamples), out why))
                        {
                            TrySend((object)p.BuHandle, WireTag.P + "BUGO\non=0\n");
                            SwitchBackDirect(p, why);
                        }
                    }
                }
            }
        }

        void OnBuAsk(object from, string s)
        {
            if (BridgePrimary || from == null) return;
            MpPeerState p = ByHandle(from);
            if (p == null || IsBuHandle(p, from)) return;     // 只认直连链路上的询问
            if (CanAutoBridgeCfg && !Bridge.Ready && (DateTime.UtcNow - lastBuInitAt).TotalSeconds >= 1.0)
            {
                lastBuInitAt = DateTime.UtcNow;
                Bridge.Init();
            }
            var d = Kv.Parse(s);
            string sidS;
            ulong peerSid = 0;
            if (!d.TryGetValue("sid", out sidS) || !ulong.TryParse(sidS, out peerSid) || peerSid == 0) return;
            if (!CanAutoBridge || RelayOnly(p) || p.Hidden || p.BuAbandoned || !p.DirectVerified)
            {
                TrySend(from, WireTag.P + "BUANS\nok=0\n");
                return;
            }
            p.BridgeId = peerSid;
            EnsureBuConnHandler();
            if (MyPid < p.Pid) EnsureBuListen();
            if (p.BuPhase < BuConnecting || p.BuPhase == BuDone)
            {
                p.BuPhase = BuConnecting;
                p.BuConnSince = DateTime.UtcNow;
            }
            TrySend(from, WireTag.P + "BUANS\nok=1\nsid=" + Bridge.MyId + "\n");
        }

        void OnBuAns(object from, string s)
        {
            if (BridgePrimary || from == null) return;
            MpPeerState p = ByHandle(from);
            if (p == null || IsBuHandle(p, from)) return;
            if (p.BuAbandoned || (p.BuPhase != BuAsked && p.BuPhase != BuConnecting)) return;
            var d = Kv.Parse(s);
            string ok, sidS;
            d.TryGetValue("ok", out ok);
            ulong peerSid = 0;
            if (ok != "1" || !d.TryGetValue("sid", out sidS) || !ulong.TryParse(sidS, out peerSid) || peerSid == 0)
            {
                AbandonPeerBridge(p, "对端关闭或不允许桥接");
                return;
            }
            p.BridgeId = peerSid;
            if (p.BuPhase == BuAsked)
            {
                p.BuPhase = BuConnecting;
                p.BuConnSince = DateTime.UtcNow;
            }
            EnsureBuConnHandler();
            if (MyPid < p.Pid)
            {
                EnsureBuListen();
                TrySend(from, WireTag.P + "BUREADY\nsid=" + Bridge.MyId + "\n");
            }
            else if (p.BuHandle == 0 && p.BuPhase == BuConnecting)
            {
                p.BuHandle = Bridge.ConnectP2P(p.BridgeId, BuPort(p.Pid));
                Log(L.T("多人桥接：拿到对端 ", "Mesh bridge: got peer ") + p.Pid + L.T(" 桥接号，发起连接", " bridge ID, connecting"));
            }
        }

        void OnBuReady(object from, string s)
        {
            if (BridgePrimary || from == null) return;
            MpPeerState p = ByHandle(from);
            if (p == null || IsBuHandle(p, from)) return;
            if (p.BuAbandoned || !CanAutoBridge || p.BridgeId == 0 || MyPid <= p.Pid) return;
            EnsureBuConnHandler();
            if (p.BuPhase < BuConnecting) { p.BuPhase = BuConnecting; p.BuConnSince = DateTime.UtcNow; }
            if (p.BuHandle == 0)
            {
                p.BuHandle = Bridge.ConnectP2P(p.BridgeId, BuPort(p.Pid));
                Log(L.T("多人桥接：收到对端 ", "Mesh bridge: peer ") + p.Pid + L.T(" 就绪，发起桥接连接", " ready, connecting bridge"));
            }
        }

        void OnBuGo(object from, string s)
        {
            if (BridgePrimary || from == null) return;
            MpPeerState p = ByHandle(from);
            if (p == null) return;
            var d = Kv.Parse(s);
            string on;
            if (!d.TryGetValue("on", out on)) return;
            p.BuPeerActive = on == "1";
            if (!p.BuPeerActive && p.BuPhase == BuDone && p.BuAbandoned)
                p.BuGiveUpAt = DateTime.UtcNow;
        }

        void OnBuPing(object from, string s)
        {
            if (BridgePrimary || from == null) return;
            MpPeerState p = ByHandle(from);
            if (p == null) return;
            bool br = IsBuHandle(p, from);
            if (!br && Blocked(p.Pid, MyPid)) return;
            if (br) p.LastBuRx = DateTime.UtcNow; else p.LastDirectRx = DateTime.UtcNow;
            var d = Kv.Parse(s);
            string k, t;
            if (!d.TryGetValue("t", out t)) return;
            d.TryGetValue("k", out k);
            TrySend(from, WireTag.P + "BUPONG\nk=" + (k ?? "d") + "\nt=" + t + "\n");
        }

        void OnBuPong(object from, string s)
        {
            if (BridgePrimary || from == null) return;
            MpPeerState p = ByHandle(from);
            if (p == null) return;
            bool br = IsBuHandle(p, from);
            var d = Kv.Parse(s);
            string k, t;
            long t0;
            if (!d.TryGetValue("t", out t) || !long.TryParse(t, out t0)) return;
            d.TryGetValue("k", out k);
            double rawRtt = Math.Max(0, MonoMs() - t0);
            if (rawRtt > 10000) return;
            if (k == "b" && br)
            {
                double rtt = rawRtt + BridgeUp.BridgeAddMsFor(MyPid, p.Pid);
                BridgeUp.AddRtt(p.BuBrRtts, rtt, BridgeUp.CheckSamples);
                p.BuBridgeRtt = BridgeUp.Median(p.BuBrRtts);
                p.LastBuRx = DateTime.UtcNow;
            }
            else if (k == "d" && !br)
            {
                if (Blocked(p.Pid, MyPid) || Blocked(MyPid, p.Pid)) return;
                double rtt = rawRtt + BridgeUp.DirectAddMsFor(MyPid, p.Pid);
                BridgeUp.AddRtt(p.BuDirRtts, rtt, BridgeUp.CheckSamples);
                p.LastBuDirRx = DateTime.UtcNow;
                p.LastDirectRx = DateTime.UtcNow;
                p.DirectVerified = true;
            }
        }
    }
}
