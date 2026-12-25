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

        void OnMpInfo(object from, string s, int viaPid)
        {
            var q = Kv.Parse(s);
            string pv, nv, mv, lv, ev, ov, hhv, imv;
            int pid, n, max, epoch = 0, owner = 1;
            q.TryGetValue("pid", out pv); int.TryParse(pv, out pid);
            q.TryGetValue("n", out nv); int.TryParse(nv, out n);
            q.TryGetValue("max", out mv); int.TryParse(mv, out max);
            q.TryGetValue("l", out lv);
            if (q.TryGetValue("epoch", out ev)) int.TryParse(ev, out epoch);
            if (q.TryGetValue("owner", out ov)) int.TryParse(ov, out owner);
            bool hh = q.TryGetValue("hidehost", out hhv) && hhv == "1";
            bool im = q.TryGetValue("inmatch", out imv) && imv == "1";
            if (owner <= 0 || (owner == MyPid && MyPid > 0)) return;

            // 只认房主本人发的：直连按地址认出的编号 / 中转头里的发送人必须就是 owner。
            // 例外：刚入房时把"连上的那个地址"占位记成了 1 号；换过房主的房间里那台其实是别的编号，第一次收到它的 4NMP 时改过来。
            int sender = viaPid > 0 ? viaPid : SenderPid(from);
            if (sender == 0) { LogBadClaim("unknown sender owner=" + owner); return; }
            int oldHost;
            bool changed = false, demoted = false;
            lock (sync)
            {
                if (sender != owner)
                {
                    MpPeerState ph;
                    if (viaPid == 0 && !hostConfirmed && !IsHost && sender == HostPid && peers.TryGetValue(sender, out ph))
                    {
                        MpPeerState intro;
                        peers.Remove(sender);
                        if (peers.TryGetValue(owner, out intro))
                        {
                            // 介绍信先到、已经有 owner 那条：把占位那条的连接、可靠通道并过去
                            if (intro.Handle == null) intro.Handle = ph.Handle;
                            if (intro.DirectHandle == null) intro.DirectHandle = ph.DirectHandle;
                            if (intro.AltHandle == null) intro.AltHandle = ph.AltHandle;
                            if (ph.Rel != null) intro.Rel = ph.Rel;
                            if (intro.LastDirectRx < ph.LastDirectRx) intro.LastDirectRx = ph.LastDirectRx;
                        }
                        else
                        {
                            ph.Pid = owner;
                            peers[owner] = ph;
                        }
                        Log(L.T("多人网状：入房时占位的 ", "Mesh: join placeholder ") + sender + L.T(" 号其实是 ", " is actually ") + owner);
                        HostPid = owner;
                        sender = owner;
                    }
                    else
                    {
                        LogBadClaim("owner=" + owner + " sender=" + sender);
                        return;
                    }
                }
                MpPeerState fromP;
                if (peers.TryGetValue(owner, out fromP))
                {
                    if (viaPid > 0) fromP.LastViaRx = DateTime.UtcNow; else fromP.LastDirectRx = DateTime.UtcNow;
                }

                oldHost = HostPid;
                // 房主仲裁：代数大的认；代数相同、编号不比现在的大的认；还没认过房主时第一条照收
                if (epoch > Epoch || (epoch == Epoch && (IsHost ? owner < MyPid : owner <= HostPid)) || (!hostConfirmed && !IsHost && owner == HostPid))
                {
                    if (owner != oldHost || epoch != Epoch)
                    {
                        Log(L.T("多人网状：认房主 owner=", "Mesh: accepted host owner=") + owner + " epoch=" + epoch + " (was " + oldHost + " ep=" + Epoch + ")");
                        changed = true;
                    }
                    HostPid = owner;
                    Epoch = epoch;
                    hostConfirmed = true;
                    waitNewHost = 0;
                    skipCands.Clear();
                    if (IsHost)
                    {
                        IsHost = false;
                        demoted = true;
                        Log(L.T("多人网状：降为普通玩家", "Mesh: demoted to normal player"));
                    }
                    if (oldHost != owner && oldHost != MyPid && peers.ContainsKey(oldHost))
                    {
                        peers.Remove(oldHost);
                        Log(L.T("多人网状：旧房主从路线表删除 ", "Mesh: old host removed ") + oldHost);
                    }
                }
                else
                {
                    Log(L.T("多人网状：忽略旧 / 劣势房主宣称 owner=", "Mesh: ignored stale/inferior host claim owner=") + owner + " ep=" + epoch);
                    if (!IsHost) return;
                }
            }
            if (!changed && !demoted && IsHost)
            {
                // 我是房主、对方的宣称更旧 / 编号更大：再广播一次让它降下来
                BroadcastMpInfo();
                return;
            }
            string nhv;
            q.TryGetValue("nohost", out nhv);
            TakeNoHost(nhv);
            string bmv;
            int bm;
            if (q.TryGetValue("bm", out bmv) && int.TryParse(bmv, out bm) && bm >= 0 && bm <= 2) HostBridgeMode = bm;
            if ((changed || demoted) && OnHostChanged != null)
            {
                try { OnHostChanged(HostPid, Epoch); } catch (Exception) { }
            }

            if (pid > 0 && MyPid != pid) MyPid = pid;
            HostHidden = hh;
            MpInMatch = im;
            if (n > 0) MpSeen = n;
            string aiCsv;
            q.TryGetValue("ai", out aiCsv);
            SetAiPidsFromHost(aiCsv);
            if (lv != null)
            {
                MpRoster = lv;
                PruneRoster(MpRoster);
            }
            if (max > 0) MpMax = max;
            string mdzl;
            if (q.TryGetValue("mdzl", out mdzl)) ApplyHostMdz(mdzl);     // 旧版房主不带 → 不动，只靠自己听到的

            if (OnRosterUpdated != null)
            {
                try { OnRosterUpdated(MyPid, MpSeen, MpRoster); } catch (Exception) { }
            }
        }

        // 收到一个包：是 M3 的协议 / 已知对端的状态包 → true（不再走原来的 1v1 逻辑）
        public bool HandlePacket(object from, string s, out int got)
        {
            got = 0;
            if (!Enabled || s == null) return false;
            if (TestDropV4 && DropV4(from, s)) return true;     // 测试：成员之间的 IPv4 包全丢
            if (s.StartsWith(WireTag.P + "MPMESH\n", StringComparison.Ordinal)) { OnIntro(from, s); return true; }
            if (s.StartsWith(WireTag.P + "MPHELLO\n", StringComparison.Ordinal)) { OnMeshHello(from, s); return true; }
            if (s.StartsWith(WireTag.P + "MPRELAY\n", StringComparison.Ordinal)) { OnRelay(from, s); return true; }
            if (s.StartsWith(WireTag.P + "MPPING\n", StringComparison.Ordinal)) { OnPing(from, s); return true; }
            if (s.StartsWith(WireTag.P + "MPPONG\n", StringComparison.Ordinal)) { OnPong(from, s); return true; }
            if (s.StartsWith(WireTag.P + "BUPING\n", StringComparison.Ordinal)) { OnBuPing(from, s); return true; }
            if (s.StartsWith(WireTag.P + "BUPONG\n", StringComparison.Ordinal)) { OnBuPong(from, s); return true; }
            if (s.StartsWith(WireTag.P + "BUASK\n", StringComparison.Ordinal)) { OnBuAsk(from, s); return true; }
            if (s.StartsWith(WireTag.P + "BUANS\n", StringComparison.Ordinal)) { OnBuAns(from, s); return true; }
            if (s.StartsWith(WireTag.P + "BUREADY\n", StringComparison.Ordinal)) { OnBuReady(from, s); return true; }
            if (s.StartsWith(WireTag.P + "BUGO\n", StringComparison.Ordinal)) { OnBuGo(from, s); return true; }
            if (s.StartsWith(WireTag.P + "MPDUEL\n", StringComparison.Ordinal)) { OnDuel(from, s, 0); return true; }
            if (s.StartsWith(WireTag.P + "MPNET\n", StringComparison.Ordinal)) { OnNet(from, s, 0); return true; }
            if (s.StartsWith(WireTag.P + "MPREFUSE\n", StringComparison.Ordinal)) { OnRefuse(from, s); return true; }
            if (s.StartsWith(WireTag.P + "MPBYE\n", StringComparison.Ordinal) || s.StartsWith(WireTag.P + "MPBYE\r\n", StringComparison.Ordinal)) { OnBye(from, s, 0); return true; }
            if (s.StartsWith(WireTag.P + "MP\n", StringComparison.Ordinal) || s.StartsWith(WireTag.P + "MP\r\n", StringComparison.Ordinal)) { OnMpInfo(from, s, 0); return true; }
            if (s.StartsWith(WireTag.P + "EV\n", StringComparison.Ordinal) || s.StartsWith(WireTag.P + "ACK\n", StringComparison.Ordinal))
            {
                MpPeerState p = ByHandle(from);
                if (p == null || p.Rel == null) return false;
                if (IsBuHandle(p, from)) p.LastBuRx = DateTime.UtcNow; else p.LastDirectRx = DateTime.UtcNow;
                if (s.StartsWith(WireTag.P + "EV\n", StringComparison.Ordinal)) p.Rel.OnEvents(s); else p.Rel.OnAck(s);
                return true;
            }
            if (s.IndexOf("seq=", StringComparison.Ordinal) < 0) return false;
            var d = Kv.Parse(s);
            string src;
            int pid, seq;
            if (!d.TryGetValue("src", out src) || !int.TryParse(src, out pid) || pid == MyPid) return false;
            int senderPid = SenderPid(from);
            bool hasAi = IsAiPid(pid);
            bool fromHostForAi = hasAi && senderPid > 0 && senderPid == HostPid;
            if (hasAi && !fromHostForAi) return true;     // 非房主伪造 AI 状态包：直接丢弃，不落入旧逻辑
            MpPeerState peer = fromHostForAi ? Get(HostPid) : Get(pid);
            if (peer == null || (!fromHostForAi && peer.IsAi)) return false;
            bool fromBridge = IsBuHandle(peer, from);
            bool fromPeer = fromBridge || (from != null && (from.Equals(peer.SendHandle) || from.Equals(peer.Handle) || from.Equals(peer.AltHandle)));
            if (!fromPeer) return false;       // 只认这个对端的直连地址或已升级的桥接句柄；经中转的包走 4NMPRELAY
            if (!fromBridge && Blocked(pid, MyPid)) return true;
            if (fromBridge) { peer.LastBuRx = DateTime.UtcNow; }
            else { peer.LastDirectRx = DateTime.UtcNow; peer.DirectVerified = true; }      // 能收到它带正确签名的状态包 = 直连是通的（握手可能丢了一个）
            if (d.TryGetValue("seq", out src) && int.TryParse(src, out seq) && Dedupe != null && !Dedupe(pid.ToString(), seq)) { MpDup++; return true; }
            peer.LastStateAt = DateTime.UtcNow;
            if (!hasAi) LearnNick(peer, d);
            if (fromBridge) peer.BuRxCount++; else peer.DirectRxCount++;
            MpRx++;
            string taggedRx = StripSrc(s) + "src=" + pid + "\n";
            EmitDelivered(pid, taggedRx, hasAi);
            if (DuelOn) { int sq2; string sv2; DuelAfterRx(pid, d.TryGetValue("seq", out sv2) && int.TryParse(sv2, out sq2) ? sq2 : -1, taggedRx); }
            got = 1;
            return true;
        }

        // 经大厅服务器介绍进来的成员没带昵称：名单里写成"玩家2"，AI 等人的房间提示"对方 已离开房间"。从状态包 nm= 补上
        static void LearnNick(MpPeerState p, Dictionary<string, string> d)
        {
            string v;
            if (string.IsNullOrEmpty(p.Nick) && d.TryGetValue("nm", out v) && v.Length > 0) p.Nick = v.Replace(",", " ").Replace("|", " ");
        }

        // 房主 / 客户端：已经登记过的玩家状态包（直连收到，调用方已确认来源）
        public bool DeliverState(int pid, string body)
        {
            MpPeerState p = Get(pid);
            if (p == null) return false;
            var d = Kv.Parse(body);
            string v;
            int seq;
            if (!d.TryGetValue("seq", out v) || !int.TryParse(v, out seq)) return false;
            if (Dedupe != null && !Dedupe(pid.ToString(), seq)) { MpDup++; return true; }
            p.LastStateAt = DateTime.UtcNow;
            if (!p.IsAi) LearnNick(p, d);
            p.DirectRxCount++;
            MpRx++;
            string taggedDs = StripSrc(body) + "src=" + pid + "\n";
            EmitDelivered(pid, taggedDs, p.IsAi || IsAiPid(pid));
            if (DuelOn) DuelAfterRx(pid, seq, taggedDs);
            return true;
        }

        // 房主 4NMP 里的名单变了：客户端把已经离开的玩家从路线表里删掉
        public void PruneRoster(string roster)
        {
            var keep = new HashSet<int>();
            keep.Add(HostPid);
            if (!string.IsNullOrEmpty(roster))
                foreach (var part in roster.Split(','))
                {
                    int c = part.IndexOf(':');
                    int pid;
                    string pnick = c > 0 ? part.Substring(c + 1) : "";
                    if (int.TryParse(c > 0 ? part.Substring(0, c) : part, out pid))
                    {
                        keep.Add(pid);
                        if (!string.IsNullOrEmpty(pnick))
                        {
                            MpPeerState np;
                            lock (sync) { if (peers.TryGetValue(pid, out np) && string.IsNullOrEmpty(np.Nick)) np.Nick = pnick; }
                        }
                    }
                }
            List<int> drop = new List<int>();
            lock (sync)
            {
                foreach (var kv in peers) if (kv.Key != HostPid && !keep.Contains(kv.Key)) drop.Add(kv.Key);
                for (int i = 0; i < drop.Count; i++)
                {
                    ClosePeerBridge(peers[drop[i]]);
                    peers.Remove(drop[i]);
                }
            }
            for (int i = 0; i < drop.Count; i++) Log(L.T("多人网状：玩家走了，路线删掉 ", "Mesh: peer gone, route removed ") + drop[i]);
        }

        MpPeerState ByHandle(object h)
        {
            if (h == null) return null;
            lock (sync)
            {
                foreach (var p in peers.Values)
                    if (h.Equals(p.SendHandle) || h.Equals(p.Handle) || h.Equals(p.AltHandle) || IsBuHandle(p, h)) return p;
            }
            return null;
        }

        void OnIntro(object from, string s)
        {
            var d = Kv.Parse(s);
            string v;
            int pid;
            if (!d.TryGetValue("peer", out v) || !int.TryParse(v, out pid) || pid <= 0 || pid == MyPid) return;
            if (from != null)
            {
                int sender = SenderPid(from);
                if (sender == 0 || sender != HostPid) { LogBadClaim("intro sender=" + sender); return; }
            }
            string addr, token, lan, v6;
            d.TryGetValue("addr", out addr);
            d.TryGetValue("lan", out lan);
            d.TryGetValue("token", out token);
            d.TryGetValue("v6", out v6);
            ulong sid = 0UL;
            if (d.TryGetValue("sid", out v)) ulong.TryParse(v, out sid);
            int r = AddIntro(pid, addr, sid, token, null, lan, d.TryGetValue("hid", out v) && v == "1", v6 ?? "");
            if (r > 0) Log(L.T("多人网状：介绍对端 ", "Mesh: introduced peer ") + pid + " " + (addr ?? "") + (sid != 0 ? " sid=" + sid : "") + (string.IsNullOrEmpty(lan) ? "" : " lan=" + lan)
                           + (string.IsNullOrEmpty(v6) ? "" : " v6=" + v6));
        }

        void OnMeshHello(object from, string s)
        {
            var d = Kv.Parse(s);
            string v, token;
            int pid;
            if (!d.TryGetValue("pid", out v) || !int.TryParse(v, out pid) || pid == MyPid) return;
            d.TryGetValue("token", out token);
            MpPeerState p = Get(pid);
            if (p == null) { Log(L.T("多人网状：握手来自没介绍的编号 ", "Mesh: hello from unintroduced id ") + pid); return; }
            if (string.IsNullOrEmpty(p.Token) || p.Token != token)
            {
                Log(L.T("多人网状：握手口令不对，忽略 ", "Mesh: hello token mismatch, ignored ") + pid);
                return;
            }
            if (d.ContainsKey("mdz")) p.MdzOk = true; if (d.ContainsKey("mda")) p.MdaOk = true; if (d.ContainsKey("mfr")) p.FragOk = true;
            // 双栈：房主可能把 A 按 IPv4 介绍给 B、把 B 按 IPv6 介绍给 A。握手来源和记着的地址不是同一族时不换
            // （换了两边会对调，最后都往对方不认的地址发，状态包全被丢），只记成"也认这个地址"。同一族照旧换（NAT 换了端口靠这个）
            var fe = from as IPEndPoint;
            var he = p.Handle as IPEndPoint;
            if (fe != null && he != null && fe.AddressFamily != he.AddressFamily)
            {
                // 另一族的握手只说明那条线通，不算当前这条（以前也把 DirectVerified 设上，当前那族不通时要等 2.5 秒才发现）
                p.AltHandle = from;
                bool firstAlt = !p.AltVerified;
                p.AltVerified = true;
                p.LastAltRx = DateTime.UtcNow;
                if (firstAlt) Log(L.T("多人网状：", "Mesh: ") + pid + L.T(" 的另一条线（", " alternate path (") + FamName(fe) + L.T("）也通了", ") is up"));
                return;
            }
            p.Handle = from;
            bool first = !p.DirectVerified;
            p.DirectVerified = true;
            p.LastDirectRx = DateTime.UtcNow;
            p.DirectMiss = 0;
            if (first) Log(L.T("多人网状：直连打通 ", "Mesh: direct link up ") + pid + (fe != null ? "（" + FamName(fe) + "）" : ""));
        }

        void SendHello(MpPeerState p, DateTime now)
        {
            if (p.Handle == null || string.IsNullOrEmpty(p.Token) || MyPid <= 0) return;
            if (Blocked(MyPid, p.Pid)) return;
            p.LastHelloAt = now;
            TrySend(p.Handle, WireTag.P + "MPHELLO\npid=" + MyPid + "\ntoken=" + p.Token + "\nmdz=1\nmda=1\nmfr=1\n");     // 我会拼省流包
        }

        static bool UsableV6(string a)
        {
            if (string.IsNullOrEmpty(a)) return false;
            var ep = Addr.ParseEp(a);
            return ep != null && ep.AddressFamily == AddressFamily.InterNetworkV6 && ep.Port > 0 && !ep.Address.IsIPv6LinkLocal;
        }
        bool DropV4(object from, string s)
        {
            if (IsHost) return false;
            var fe = from as IPEndPoint;
            if (fe == null || fe.AddressFamily != AddressFamily.InterNetwork) return false;
            var sp = ByHandle(from);
            int spid = sp != null ? sp.Pid : 0;
            if (spid == 0 && s.StartsWith(WireTag.P + "MPHELLO", StringComparison.Ordinal))
            {
                string pv;
                int pp;
                if (Kv.Parse(s).TryGetValue("pid", out pv) && int.TryParse(pv, out pp)) spid = pp;
            }
            return spid != 0 && spid != HostPid;
        }

        static string FamName(IPEndPoint e) { return e != null && e.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4"; }

        // 这个来源是"另一条线"，而不是当前这条
        static bool IsAltOnly(MpPeerState p, object from)
        {
            return from != null && p.AltHandle != null && from.Equals(p.AltHandle) && !from.Equals(p.Handle) && !from.Equals(p.SendHandle);
        }

        // 纯逻辑（测试用）：另一条线这一秒算不算"明显更好"
        public static bool AltBetter(double altRtt, double curRtt, bool curDead)
        {
            if (altRtt < 0) return false;
            if (curDead) return true;
            return curRtt >= 0 && altRtt + AltSwitchMs < curRtt;
        }

        void AltStep(MpPeerState p, DateTime now)
        {
            if (MyPid <= 0 || p.DirectHandle != null || p.Hidden || HideMe || p.Token.Length == 0) return;
            // 只在玩家和玩家之间换：和房主那条是联机程序的控制连接（房主按 IPv4 端点认人），不动
            if (IsHost || p.Pid == HostPid) return;
            var he = p.Handle as IPEndPoint;
            if (he == null) return;
            if (p.AltHandle == null && he.AddressFamily == AddressFamily.InterNetwork && UsableV6(p.V6Addr))
                p.AltHandle = Addr.ParseEp(p.V6Addr);
            var ae = p.AltHandle as IPEndPoint;
            if (ae == null || ae.AddressFamily == he.AddressFamily) return;
            if (ae.AddressFamily == AddressFamily.InterNetworkV6 && !NetBind.V6) return;      // 本机关了 IPv6
            if (Blocked(MyPid, p.Pid)) return;
            if (!p.AltVerified && (now - p.LastAltHelloAt).TotalSeconds >= 2.0)
            {
                p.LastAltHelloAt = now;
                TrySend(ae, WireTag.P + "MPHELLO\npid=" + MyPid + "\ntoken=" + p.Token + "\nmdz=1\nmda=1\nmfr=1\n");     // 我会拼省流包
            }
            if ((now - p.LastAltPingAt).TotalSeconds >= PingEvery)
            {
                p.LastAltPingAt = now;
                TrySend(ae, WireTag.P + "MPPING\nt=" + (long)(Link.UnixNow() * 1000) + "\nalt=1\nmdz=1\nmda=1\nmfr=1\n");
            }
            if (p.AltRtt >= 0 && (now - p.LastAltRx).TotalSeconds > 2.5) p.AltRtt = -1;
            if ((now - p.LastAltPickAt).TotalSeconds < 1.0) return;
            p.LastAltPickAt = now;
            if ((now - p.BornAt).TotalSeconds < 5.0) { p.AltBetterTicks = 0; return; }     // 刚认识 5 秒内先测，不换（头几个往返偏高，和 M4 的 5 秒规则一致）
            bool curDead = !p.DirectVerified || p.DirectRtt < 0 || (now - p.LastDirectRx).TotalSeconds > 3.0;
            if (AltBetter(p.AltRtt, p.DirectRtt, curDead)) p.AltBetterTicks++; else p.AltBetterTicks = 0;
            if (p.AltBetterTicks < AltPickTicks) return;
            // 对调：另一族成了当前这条；原来那条留着当候选，接着测，变好了还能换回来
            object oldH = p.Handle;
            double oldRtt = p.DirectRtt;
            DateTime oldRx = p.LastDirectRx;
            bool oldOk = p.DirectVerified && !curDead;
            p.Handle = p.AltHandle;
            p.AltHandle = oldH;
            p.DirectRtt = p.AltRtt;
            p.DirectVerified = true;
            p.LastDirectRx = now;
            p.DirectMiss = 0;
            p.DirectLoss = 0.1;
            p.ResetWin();
            p.AltRtt = oldOk ? oldRtt : -1;
            p.AltVerified = oldOk;
            p.LastAltRx = oldRx;
            p.AltBetterTicks = 0;
            Log(L.T("多人网状：和 ", "Mesh: to ") + p.Pid + L.T(" 改走 ", " now via ") + FamName(p.Handle as IPEndPoint)
                + L.T("（", " (") + Kv.F(p.DirectRtt, "0") + " ms" + (oldOk ? L.T("，原来 ", ", was ") + Kv.F(oldRtt, "0") + " ms" : L.T("，原来那条不通", ", previous path down")) + L.T("）", ")"));
        }

        double HostRxAge(DateTime now)
        {
            if (HostPid <= 0) return 0.0;
            MpPeerState hostP = Get(HostPid);
            if (hostP == null) return (now - bornAt).TotalSeconds;
            if (hostP.LastAnyRx == DateTime.MinValue) return (now - hostP.BornAt).TotalSeconds;
            return (now - hostP.LastAnyRx).TotalSeconds;
        }

        void OnPing(object from, string s)
        {
            var d = Kv.Parse(s);
            string t;
            if (!d.TryGetValue("t", out t)) return;
            MpPeerState p = ByHandle(from);
            DateTime now = DateTime.UtcNow;
            if (p != null)
            {
                if (d.ContainsKey("mdz")) p.MdzOk = true; if (d.ContainsKey("mda")) p.MdaOk = true; if (d.ContainsKey("mfr")) p.FragOk = true;
                if (IsBuHandle(p, from)) p.LastBuRx = now;
                else if (IsAltOnly(p, from)) p.LastAltRx = now;     // 另一条线的探测不算当前这条
                else p.LastDirectRx = now;
                string hageStr;
                if (d.TryGetValue("hage", out hageStr))
                {
                    double hageVal;
                    if (double.TryParse(hageStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out hageVal))
                    {
                        p.PeerHostAge = hageVal;
                        p.PeerHostAgeAt = now;
                    }
                }
            }
            if (p != null && !IsBuHandle(p, from) && Blocked(p.Pid, MyPid)) return;
            double myHage = HostRxAge(now);
            // 不认识的地址也回（介绍信还没到时对方可能先探测），但标 nk=1：对方别拿它当"我还在这间房里"
            // （12-11：客机接任开了新房、删掉旧房主后照样回旧房主的探测，旧房主一直以为人还在）
            TrySend(from, WireTag.P + "MPPONG\nt=" + t + "\nhage=" + Kv.F(myHage, "0.0") + "\nmdz=1\nmda=1\nmfr=1\n" + (p == null ? "nk=1\n" : ""));
        }

        void OnPong(object from, string s)
        {
            MpPeerState p = ByHandle(from);
            if (p == null || IsBuHandle(p, from)) return;
            if (Blocked(p.Pid, MyPid)) return;
            var d = Kv.Parse(s);
            if (d.ContainsKey("nk")) return;     // 对方已经不认我（不在它的房里了）：不算收到，按超时清
            DateTime now = DateTime.UtcNow;
            if (d.ContainsKey("mdz")) p.MdzOk = true; if (d.ContainsKey("mda")) p.MdaOk = true; if (d.ContainsKey("mfr")) p.FragOk = true;
            if (IsAltOnly(p, from))      // 另一条线的往返
            {
                string ta;
                long ta0;
                if (!d.TryGetValue("t", out ta) || !long.TryParse(ta, out ta0)) return;
                long artt = (long)(Link.UnixNow() * 1000) - ta0;
                if (artt < 0 || artt > 10000) return;
                bool firstAlt = !p.AltVerified;
                p.AltVerified = true;
                p.AltRtt = p.AltRtt < 0 ? artt : p.AltRtt * 0.8 + artt * 0.2;
                p.LastAltRx = now;
                if (firstAlt) Log(L.T("多人网状：", "Mesh: ") + p.Pid + L.T(" 的另一条线（", " alternate path (") + FamName(from as IPEndPoint) + L.T("）也通了", ") is up"));
                return;
            }
            string hageStr;
            if (d.TryGetValue("hage", out hageStr))
            {
                double hageVal;
                if (double.TryParse(hageStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out hageVal))
                {
                    p.PeerHostAge = hageVal;
                    p.PeerHostAgeAt = now;
                }
            }
            string t;
            long t0;
            if (!d.TryGetValue("t", out t) || !long.TryParse(t, out t0)) return;
            long rtt = (long)(Link.UnixNow() * 1000) - t0;
            if (rtt < 0 || rtt > 10000) return;
            if (p.DirectRtt < 0)
            {
                // 第一次测到直连 RTT：连接建立前发出去的 ping 不能算丢包（否则刚连上就判成 50% 丢包、
                // 白白双发一两秒；桥接平台第一次 ping 常常排在"正在连接"的句柄里）
                p.DirectLoss = 0.1;
                p.DirectMaxLoss = 0;
                p.DirectMiss = 0;
                p.ResetWin();
            }
            p.DirectVerified = true;
            p.DirectRtt = p.DirectRtt < 0 ? rtt : p.DirectRtt * 0.8 + rtt * 0.2;
            p.DirectRecvWin++;
            p.DirectRecvAll++;
            p.LastDirectRx = now;
            p.DirectMiss = 0;
        }

        void OnRelay(object from, string s)
        {
            int cut = s.IndexOf("\n--\n", StringComparison.Ordinal);
            if (cut < 0) return;
            string head = s.Substring(0, cut);
            string payload = s.Substring(cut + 4);
            var d = Kv.Parse(head);
            string v;
            int fromPid, toPid, relayPid, ttl;
            string kind;
            if (!d.TryGetValue("from", out v) || !int.TryParse(v, out fromPid)) return;
            if (!d.TryGetValue("to", out v) || !int.TryParse(v, out toPid)) return;
            if (!d.TryGetValue("kind", out kind)) return;
            d.TryGetValue("relay", out v); if (!int.TryParse(v, out relayPid)) relayPid = 0;
            d.TryGetValue("ttl", out v); if (!int.TryParse(v, out ttl)) ttl = 1;
            if (toPid == MyPid)
            {
                MpPeerState src = Get(fromPid);
                if (src == null) return;
                if (kind == "state" || kind == "dstate")
                {
                    src.LastViaRx = DateTime.UtcNow;
                    var sd = Kv.Parse(payload);
                    string sv, sq;
                    int spid, seq;
                    int outPid = fromPid;
                    bool outIsAi = IsAiPid(fromPid);
                    if (sd.TryGetValue("src", out sv) && int.TryParse(sv, out spid) && spid > 0 && spid != fromPid)
                    {
                        if (fromPid == HostPid && IsAiPid(spid)) { outPid = spid; outIsAi = true; }
                        else return;     // 非房主不得经中转伪造他人的 src=
                    }
                    if (outIsAi && fromPid != HostPid) return;
                    // 去重键是 outPid + 原包的 seq；以前这里误把 src=（编号，恒定）当成 seq，导致经中转的包
                    // 只收第一份、后面全被当重复丢掉（M4 的 NAT 测试抓到的：rxv=1、mpdup 一直涨）
                    if (sd.TryGetValue("seq", out sq) && int.TryParse(sq, out seq) && Dedupe != null
                        && !Dedupe(outPid.ToString(), seq)) { MpDup++; return; }
                    src.LastStateAt = DateTime.UtcNow;
                    if (!outIsAi) LearnNick(src, sd);
                    src.ViaRxCount++;
                    MpRx++;
                    string taggedV = StripSrc(payload) + "src=" + outPid + "\n";
                    EmitDelivered(outPid, taggedV, outIsAi);
                    // 新版 1v1：转发机收到选手的包（直连 / 经第三人都算；dstate = 已经是转发机转过来的，不再转）
                    if (DuelOn) { int sq3; string sv3; DuelAfterRx(outPid, sd.TryGetValue("seq", out sv3) && int.TryParse(sv3, out sq3) ? sq3 : -1, taggedV, kind == "state"); }
                }
                else if (kind == "rel")
                {
                    src.LastViaRx = DateTime.UtcNow;
                    if (src.Rel != null) src.Rel.OnEvents(payload);
                }
                else if (kind == "ctrl")
                {
                    // 经中转的控制包只收房主名单 / 告别两种；发送人按中转头里的 from 认
                    src.LastViaRx = DateTime.UtcNow;
                    if (payload.StartsWith(WireTag.P + "MPBYE\n", StringComparison.Ordinal)) OnBye(null, payload, fromPid);
                    else if (payload.StartsWith(WireTag.P + "MP\n", StringComparison.Ordinal)) OnMpInfo(null, payload, fromPid);
                    else if (payload.StartsWith(WireTag.P + "MPDUEL\n", StringComparison.Ordinal)) OnDuel(null, payload, fromPid);
                    else if (payload.StartsWith(WireTag.P + "MPNET\n", StringComparison.Ordinal)) OnNet(null, payload, fromPid);
                }
                else if (kind == "vp")
                {
                    src.LastViaRx = DateTime.UtcNow;
                    // 对方经中转测延迟：原样回，回程还走同一个中转
                    int back = relayPid != 0 ? relayPid : fromPid;
                    MpPeerState via = Get(back);
                    if (via != null && via.SendHandle != null)
                        TrySend(via.SendHandle, Envelope(MyPid, fromPid, "pr", back, 1, payload));
                }
                else if (kind == "pr")
                {
                    src.LastViaRx = DateTime.UtcNow;
                    var pd = Kv.Parse(payload);
                    string t;
                    long t0;
                    if (!pd.TryGetValue("t", out t) || !long.TryParse(t, out t0)) return;
                    long rtt = (long)(Link.UnixNow() * 1000) - t0;
                    if (rtt < 0 || rtt > 20000) return;
                    int cand = relayPid;
                    if (cand == 0) return;
                    MpProbe pr;
                    lock (sync)
                    {
                        if (!src.Probes.TryGetValue(cand, out pr)) { pr = new MpProbe(); pr.RelayPid = cand; src.Probes[cand] = pr; }
                    }
                    pr.Rtt = pr.Rtt < 0 ? rtt : pr.Rtt * 0.8 + rtt * 0.2;
                    pr.Recv++;
                    pr.LastPong = DateTime.UtcNow;
                    pr.Miss = 0;
                }
                return;
            }
            // 我是中转：ttl 用完就不转（只转一跳），每人最多帮 MaxRelayPairs 对
            if (ttl <= 0) return;
            if (kind == "state" || kind == "dstate")
            {
                if (IsAiPid(fromPid) && fromPid != HostPid) return;
                if (fromPid != HostPid)
                {
                    var sd2 = Kv.Parse(payload);
                    string sv2; int sp2;
                    if (sd2.TryGetValue("src", out sv2) && int.TryParse(sv2, out sp2) && sp2 != fromPid && IsAiPid(sp2)) return;
                }
            }
            MpPeerState to = Get(toPid);
            if (to == null || to.IsAi || to.SendHandle == null) return;
            if (Blocked(MyPid, toPid)) return;
            if (kind == "state") MpFwd++;
            // 中转上限只算真正转发的状态 / 可靠事件；ping 探测不占名额，否则几对探测就把名额占满
            if (kind == "state" || kind == "rel" || kind == "ctrl")
            {
                // 名额按"一对人"算，不按方向算。以前 key 是 from>to：B→C 和 C→B 各占一个名额，
                // 4 人房里再帮一对（比如 host→B）就满 3 个，C→B 会被 max 限制静默丢掉，表现成
                // "B 一直收不到经中转的 C"（test_mp_mesh_steam 的 rxv=0 偶发就是这么来的）。
                int lo = Math.Min(fromPid, toPid), hi = Math.Max(fromPid, toPid);
                string key = lo + "-" + hi;
                lock (sync)
                {
                    var dead = new List<string>();
                    foreach (var kv in relayUse) if ((DateTime.UtcNow - kv.Value).TotalSeconds > 5.0) dead.Add(kv.Key);
                    for (int i = 0; i < dead.Count; i++) relayUse.Remove(dead[i]);
                    MpPeerState fp = Get(fromPid);
                    bool hidPair = IsHost && ((fp != null && fp.Hidden) || to.Hidden);     // 隐藏 IP 的人只能经房主，房主不限名额
                    if (!hidPair && !relayUse.ContainsKey(key) && relayUse.Count >= MaxRelayPairs) return;
                    relayUse[key] = DateTime.UtcNow;
                }
            }
            string fwd = Envelope(fromPid, toPid, kind, MyPid, ttl - 1, payload);
            TrySend(to.SendHandle, fwd);
        }

        // 每秒：握手重发、直连 / 候选中转测延迟、选路、更新丢包
        public void Tick(DateTime now)
        {
            if (!Enabled) return;
            if (CanAutoBridgeCfg && !Bridge.Ready && (now - lastBuInitAt).TotalSeconds >= 2.0)
            {
                lastBuInitAt = now;
                Bridge.Init();
            }
            List<MpPeerState> list;
            lock (sync) list = new List<MpPeerState>(peers.Values);
            bool newWin = (now - lastWin).TotalSeconds >= 1.0;

            // 房主掉线超时检测：
            // 快速判定：我 2.5 秒没收到房主的包，而且至少一位别的成员也报告收不到（>= 2.5 秒）就当房主离开；
            // 只有自己一个人收不到按 HostLostSoloAfter（15 秒）。
            if (!IsHost && HostPid > 0 && MyPid > 0)
            {
                MpPeerState hostP = Get(HostPid);
                if (hostP != null)
                {
                    double age = (hostP.LastAnyRx != DateTime.MinValue) ? (now - hostP.LastAnyRx).TotalSeconds : (now - hostP.BornAt).TotalSeconds;
                    bool timedOut = false;
                    if (hostP.LastAnyRx != DateTime.MinValue)
                    {
                        if (age >= HostLostSoloAfter)
                        {
                            timedOut = true;
                        }
                        else if (age >= HostLostFastAfter)
                        {
                            bool otherReports = false;
                            foreach (var kv in peers)
                            {
                                if (kv.Key == HostPid || kv.Key <= 0 || kv.Value.IsAi) continue;
                                MpPeerState other = kv.Value;
                                if (other.PeerHostAgeAt != DateTime.MinValue && (now - other.PeerHostAgeAt).TotalSeconds <= 3.0)
                                {
                                    double otherAge = other.PeerHostAge + (now - other.PeerHostAgeAt).TotalSeconds;
                                    if (otherAge >= HostLostFastAfter)
                                    {
                                        otherReports = true;
                                        break;
                                    }
                                }
                            }
                            if (otherReports)
                            {
                                timedOut = true;
                            }
                        }
                    }
                    else if ((now - hostP.BornAt).TotalSeconds >= HostLostAfter)
                    {
                        timedOut = true;
                    }

                    if (timedOut)
                    {
                        MigrateHost("timeout " + Kv.F(age, "0.0") + "s");
                    }
                }
                else if ((now - bornAt).TotalSeconds >= HostLostAfter)
                {
                    MigrateHost("missing");
                }
            }

            for (int i = 0; i < list.Count; i++)
            {
                MpPeerState p = list[i];
                if (p.IsAi) continue;
                if (RelayOnly(p))     // 只经房主：不解析地址、不握手、不直连测延迟（这些都会把我的地址给对方）
                {
                    if (p.Route != PeerRoute.Via || p.RelayPid != HostPid) { p.Route = PeerRoute.Via; p.RelayPid = HostPid; p.RouteWhy = "hideip"; }
                    if (p.Rel != null) p.Rel.Tick(now);
                    continue;
                }
                // M4：房主看到的对方端点一直打不通（常见于两边在同一个局域网、房主在外网：房主看到的是公网端点），
                // 4 秒后改试对方自己报的局域网端点；12 秒还没通再换回公网端点，后台一直试。
                if (!p.DirectVerified && !string.IsNullOrEmpty(p.LanAddr) && p.LanAddr != p.Addr)
                {
                    double age = (now - p.BornAt).TotalSeconds;
                    bool want = age >= 4.0 && age < 12.0;
                    if (want != p.PreferLan)
                    {
                        p.PreferLan = want;
                        p.Handle = null;
                        p.LastEnsureAt = DateTime.MinValue;
                        p.LastHelloAt = DateTime.MinValue;
                        p.DirectRtt = -1;
                        p.ResetWin();
                    }
                }
                if (p.Handle == null && EnsureHandle != null)
                {
                    if ((now - p.LastEnsureAt).TotalSeconds >= 1.0)
                    {
                        p.LastEnsureAt = now;
                        string use = p.PreferLan && !string.IsNullOrEmpty(p.LanAddr) ? p.LanAddr : p.Addr;
                        try { object h = EnsureHandle(p.Pid, use, p.BridgeId); if (h != null) p.Handle = h; } catch (Exception) { }
                    }
                }
                if (MyPid > 0 && !p.DirectVerified && (now - p.LastHelloAt).TotalSeconds >= HelloEvery)
                    SendHello(p, now);
                AltStep(p, now);
                if (p.SendHandle == null) continue;
                double curHostAge = HostRxAge(now);
                double pingInterval = (!IsHost && HostPid > 0 && curHostAge >= 2.0) ? 0.5 : PingEvery;
                if ((now - p.LastPingAt).TotalSeconds >= pingInterval)
                {
                    p.LastPingAt = now;
                    if (!Blocked(MyPid, p.Pid))
                    {
                        p.PingRid++;
                        long t = (long)(Link.UnixNow() * 1000);
                        TrySend(p.SendHandle, WireTag.P + "MPPING\nt=" + t + "\nrid=" + p.PingRid + "\nhage=" + Kv.F(curHostAge, "0.0") + "\nmdz=1\nmda=1\nmfr=1\n");
                        p.DirectSentWin++; p.DirectSentAll++;
                    }
                    else
                    {
                        p.DirectRtt = -1; p.DirectLoss = 1.0;
                        p.DirectMiss++;
                        if (p.DirectMiss > p.DirectMaxLoss) p.DirectMaxLoss = p.DirectMiss;
                    }
                }
                if (p.DirectVerified && (now - p.LastDirectRx).TotalSeconds > 2.5 && p.DirectRtt >= 0)
                {
                    p.DirectRtt = -1; p.DirectLoss = 1.0;
                }
                if (newWin && p.DirectVerified)
                {
                    double loss = p.DirectSentWin > 0 ? 1.0 - (double)p.DirectRecvWin / p.DirectSentWin : (p.DirectRtt < 0 ? 1.0 : 0.0);
                    if (loss < 0) loss = 0;
                    p.DirectLoss = p.DirectLoss * 0.5 + loss * 0.5;
                    if (loss >= 0.5) { p.DirectMiss++; if (p.DirectMiss > p.DirectMaxLoss) p.DirectMaxLoss = p.DirectMiss; } else p.DirectMiss = 0;
                    p.ResetWin();
                }
                if ((now - p.LastProbeAt).TotalSeconds >= ProbeEvery)
                {
                    p.LastProbeAt = now;
                    Probe(now, p, list);
                }
                BuTick(p, now);
                if (newWin) SelectRoute(p, now, list);
                if (p.Rel != null) p.Rel.Tick(now);
            }
            if (newWin) lastWin = now;
            if (IsHost)
            {
                SendIntros(now, false);
                if (hostInMatchDirty || (now - lastMpBroadcast).TotalSeconds >= 2.0)
                {
                    hostInMatchDirty = false;
                    lastMpBroadcast = now;
                    BroadcastMpInfo();
                }
            }
            if (DuelOn || (IsHost && duelOffLeft > 0)) DuelTick(now);
        }

        void Probe(DateTime now, MpPeerState p, List<MpPeerState> list)
        {
            long t = (long)(Link.UnixNow() * 1000);
            for (int i = 0; i < list.Count; i++)
            {
                MpPeerState c = list[i];
                if (c.Pid == p.Pid || c.Pid == MyPid) continue;
                if (c.SendHandle == null || (!c.DirectVerified && c.Pid != HostPid && !IsHost)) continue;
                if (RelayOnly(c)) continue;
                if (Blocked(MyPid, c.Pid)) continue;
                MpProbe pr;
                lock (sync)
                {
                    if (!p.Probes.TryGetValue(c.Pid, out pr)) { pr = new MpProbe(); pr.RelayPid = c.Pid; p.Probes[c.Pid] = pr; }
                }
                if ((now - pr.LastSend).TotalSeconds < ProbeEvery) continue;
                pr.LastSend = now;
                pr.Sent++;
                string body = Envelope(MyPid, p.Pid, "vp", c.Pid, 1, "t=" + t + "\n");
                TrySend(c.SendHandle, body);
            }
            List<MpProbe> ps;
            lock (sync) ps = new List<MpProbe>(p.Probes.Values);
            for (int i = 0; i < ps.Count; i++)
            {
                MpProbe pr = ps[i];
                if ((now - pr.LastPong).TotalSeconds > 2.5)
                {
                    pr.Miss++;
                    if (pr.Miss > pr.MaxLoss) pr.MaxLoss = pr.Miss;
                }
                if (pr.Sent > 0)
                {
                    double loss = 1.0 - (double)pr.Recv / pr.Sent;
                    if (loss < 0) loss = 0;
                    pr.Loss = pr.Loss * 0.5 + loss * 0.5;
                    pr.Sent = 0; pr.Recv = 0;
                }
                else if ((now - pr.LastPong).TotalSeconds > 3.0) pr.Loss = 1.0;
            }
        }

        void SelectRoute(MpPeerState p, DateTime now, List<MpPeerState> list)
        {
            int best = 0;
            double bestScore = double.MaxValue;
            List<MpProbe> probes;
            lock (sync) probes = new List<MpProbe>(p.Probes.Values);
            for (int i = 0; i < probes.Count; i++)
            {
                MpProbe pr = probes[i];
                if (pr.Rtt < 0 || pr.Miss >= 2) continue;
                double score = pr.Rtt + pr.Loss * 120.0;
                if (pr.RelayPid != HostPid) score -= 10.0;
                if (score < bestScore) { bestScore = score; best = pr.RelayPid; }
            }
            bool directUsable = p.DirectVerified && p.DirectRtt >= 0 && p.DirectLoss < 0.5;
            double directScore = p.DirectRtt + p.DirectLoss * 120.0;
            if (!BridgePrimary && p.Route == PeerRoute.Bridge)
            {
                p.DualSend = false;
                p.BetterTicks = 0;
                p.RouteWhy = "B:" + Sc(p.BuBridgeRtt) + ":" + Sc(directScore) + ":0:" + p.BuRxCount;
                return;
            }
            p.RouteWhy = (directUsable ? "D" : "x") + ":" + Sc(directScore) + ":" + Sc(bestScore) + ":" + best + ":" + p.BetterTicks;
            if (!directUsable && best != 0)
            {
                // 刚连上时先等直连 ping 回来（连续 3 秒没回才算丢了），别一上来就绕中转。
                // M4：跨 NAT 的一对可能从来没通过（对称 NAT），握手 / ping 都没回：5 秒后按约定走经第三人 / 房主中转。
                bool neverUp = !p.DirectVerified && (now - p.BornAt).TotalSeconds >= 5.0;
                if (neverUp || p.DirectMiss >= 3 || (p.DirectRtt >= 0 && p.DirectLoss >= 0.5))
                {
                    if (p.Route != PeerRoute.Via || p.RelayPid != best)
                    {
                        p.Route = PeerRoute.Via; p.RelayPid = best; p.BetterTicks = 0;
                        Log(L.T("多人选路：改经 ", "Mesh route: via ") + best + L.T(" 中转（直连丢了，对端 ", " (direct lost, peer ") + p.Pid + "）");
                    }
                }
            }
            else if (directUsable)
            {
                if (p.Route == PeerRoute.Direct)
                {
                    if (best != 0 && bestScore + SwitchMargin < directScore)
                    {
                        p.BetterTicks++;
                        if (p.BetterTicks >= SwitchTicks)
                        {
                            p.Route = PeerRoute.Via; p.RelayPid = best; p.BetterTicks = 0;
                            Log(L.T("多人选路：改经 ", "Mesh route: via ") + best + L.T(" 中转（更快）", " (faster)"));
                        }
                    }
                    else p.BetterTicks = 0;
                }
                else
                {
                    bool relayDead = p.RelayPid == 0 || !p.Probes.ContainsKey(p.RelayPid) || p.Probes[p.RelayPid].Miss >= 2;
                    bool viaBetter = best != 0 && bestScore + SwitchMargin < directScore;
                    // 直连能用时默认回直连：只有中转明显更好（快 40ms 往返 = 单程 20ms 以上）才留在中转
                    if (relayDead || !viaBetter)
                    {
                        p.BetterTicks++;
                        if (p.BetterTicks >= SwitchTicks || relayDead)
                        {
                            p.Route = PeerRoute.Direct; p.RelayPid = 0; p.BetterTicks = 0;
                            Log(L.T("多人选路：切回直连 ", "Mesh route: back to direct ") + p.Pid);
                        }
                    }
                    else p.BetterTicks = 0;
                }
            }
            // 还没测到 RTT（刚连上 / 正在连接）时不双发：这时候的"丢包"是建连延迟，不是真丢
            p.DualSend = p.DirectRtt >= 0 && (p.DirectLoss >= 0.25 || p.DirectMaxLoss >= 2);
        }

        public string DuelRole
        {
            get
            {
                int me = MyPid;
                if (me > 0 && (me == DuelFa || me == DuelFb)) return "fighter";
                if (me > 0 && me == DuelRelay) return "relay";
                return "spec";
            }
        }
    }
}
