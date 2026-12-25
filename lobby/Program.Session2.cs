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
    partial class Session
    {

        void QueueTick(DateTime now)
        {
            var lk = T as IQueueHost;
            var ss = T as ISpecSink;
            if (Role == "host")
            {
                if (lk == null) return;
                var rw = rotateWhy;
                if (rw != null) { rotateWhy = null; DoRotate(lk, rw); }
                RelayTick(now);
                // M4：解说房直连的握手重发 / 掉线判定（房主侧不会收到介绍，no-op）
                var lkMeshTick = T as Link;
                if (lkMeshTick != null) lkMeshTick.MeshTick(now);
                // 对手走了（连接断了，或 FillAfter 秒没包）→ 队首上场。从来没有过对手（RxSeen = 0）不补：空房间先来的观战者只是来看
                // 例外：AI 开房等真人（AiWaiting）时主机在和 AI 打，排队的人就是来打的 → 马上叫队首上场，连进来 CheckWait 停 AI 转正
                //（以前 AI 房间里排队永远轮不到：打完换人的命令发给 AI 那条连接，那边没人排队）
                if ((RxSeen > 0 || AiWaiting) && roleTo == null && (!lk.HasPeer || lk.SinceFromPeer > FillAfter) && lk.CanPromote)
                {
                    var head = lk.PromoteHead();
                    if (head != null)
                    {
                        roleTo = head; roleTo2 = null;
                        roleAt = now; roleSentAt = DateTime.MinValue; rxAtPromote = RxSeen;
                        QueueMsg = L.T("对手走了，队首上场", "Opponent left, next in queue plays");
                    }
                }
                if (roleTo != null || roleTo2 != null)
                {
                    bool upDone = roleTo == null || RxSeen + secondRx > rxAtPromote;   // 新对手开始发状态包了
                    bool downDone = roleTo2 == null || (now - roleAt).TotalSeconds > 3.0;   // 下场通知连发 3 秒（对方收到后不再变）
                    if ((upDone && downDone) || (now - roleAt).TotalSeconds > RoleRetry) { roleTo = null; roleTo2 = null; }
                    else if ((now - roleSentAt).TotalSeconds > 0.5)
                    {
                        roleSentAt = now;
                        lock (sendLock)
                        {
                            if (roleTo != null && !upDone) lk.SendTo(roleTo, Wire.Seal(WireTag.P + "ROLE\nrole=client\n"));
                            if (roleTo2 != null) lk.SendTo(roleTo2, Wire.Seal(WireTag.P + "ROLE\nrole=spec\n"));
                        }
                    }
                }
                // 每 2 秒告诉每个观战者排第几
                if ((now - lastQ).TotalSeconds > 2.0)
                {
                    lastQ = now;
                    var q = lk.QueueOrder();
                    lock (sendLock)
                        for (int i = 0; i < q.Count; i++) lk.SendTo(q[i], Wire.Seal(WireTag.P + "Q\npos=" + (i + 1) + "\nn=" + q.Count + "\n"));
                }
                return;
            }
            var w = wantRole;
            if (w != null)
            {
                wantRole = null;
                // 只观战（不排队）的人：主机 / 服务器叫上场一律不理（刚切成只观战、上场通知已经在路上的情况），主机过几秒会换下一个
                if (w == "client" && Role == "spec" && SpecCfg.NoQueue)
                {
                    Log(L.T("只观战：不上场", "Watch only: not going up"));
                    if (diag) NetLog.W("排队：只观战，主机叫上场不理");
                    w = null;
                }
                if (w != null && (w != Role || wantMatchHost != MatchHost) && (w == "client" || w == "spec"))
                {
                    Log(L.T("主机让你换成：", "Host switched you to: ") + w + (wantMatchHost ? " (对局主机)" : ""));
                    if (diag) NetLog.W("排队：主机让本机换成 " + w + (wantMatchHost ? " (对局主机)" : ""));
                    role = w;
                    MatchHost = wantMatchHost;
                    if (ss != null) ss.SpecMode = w == "spec";
                    QueueMsg = w == "client" ? L.T("轮到你出场了", "Your turn to play") : L.T("你已退场观战", "You are spectating now");
                }
            }
            var lkMesh = T as Link;
            if (lkMesh != null) lkMesh.MeshTick(now);
        }

        public bool Connected { get { return (DateTime.UtcNow - lastRx).TotalSeconds < 2.0; } }
        // 对方在：收到状态包，或 2 秒内握过手。等人的房间读不到游戏的包、一个状态包都不发，
        // 要先收到主机的包才发自己状态的客户端（tests\fake_remote.py）只会一直握手——只认状态包就两边干等
        public bool PeerSeen { get { return Connected || Wire.SinceHello < 2.0; } }

        // AI 对战时等人的房间（文件在 net\wait\）有真人连进来 → 换到 net\ 当正式联机。连接本身不断：
        // 房间号 / 端口 / 桥接连接都不变，对方不用重连。Run 线程下一轮（≤4ms）生效
        public void Retarget(string dir) { retargetTo = dir; }
        public string PeerStr { get { return T.PeerStr; } }

        public Session Start()
        {
            T.Log = Log;
            Rel.Log = Log;
            dzOutHook = (key, enable) => Peers.EnsureFighterDzOut(key.EndsWith("a", StringComparison.Ordinal), enable);
            dzResetHook = () => Peers.ResetRelayDz();
            startedAt = DateTime.UtcNow;
            if (diag)
            {
                var sl = T as ServerLink;
                var lk = T as Link;
                NetLog.W("会话开始：角色 " + Role + "，方式 " + Mode + "，联机程序 " + NetLog.Build + " v" + Proto.App + "，本地端口 " + T.LocalPort
                         + "，本机 " + NetLog.Ip(Addr.PrimaryLocal()) + "，联机密码 " + (Wire.Signed ? "有" : "无")
                         + (sl != null ? "，大厅服务器 " + sl.ServerDiag + "，允许中转 " + (sl.AllowRelay ? "是" : "否")
                                         + (Role == "client" ? "，加入房间 " + sl.RoomId : "") + (sl.RankPid != null ? "，排位" : "") : "")
                         + (lk != null && Role == "client" ? "，目标 " + NetLog.Ip(lk.Peer) : "")
                         + (NetBind.Loopback ? "，只绑回环（测试）" : ""));
            }
            thread = Safe.Thread("session-recv", Run);
            thread.Start();
            sendThread = Safe.Thread("session-send", SendLoop);     // 观战者也开（轮到上场就要发），观战时不发
            sendThread.Start();
            return this;
        }

        public void Stop()
        {
            StopAllMpAi();
            var mh = T as IMpLink;
            if (mh != null && mh.Mesh != null && mh.Mesh.MyPid > 0)     // 成员也告别（只告诉房主）
            {
                mh.Mesh.BroadcastBye();
                try { Thread.Sleep(30); } catch (Exception) { }
            }
            stop = true;
            if (thread != null) thread.Join(2000);
            if (sendThread != null) sendThread.Join(2000);
            if (mh != null && mh.Mesh != null) mh.Mesh.CloseBridge();
            try { T.Close(); } catch (Exception) { }
            if (diag) NetLog.W("会话结束（" + Role + "，" + Mode + "）：共收状态包 " + RxSeen + "，发包 " + T.Tx + "，"
                               + (lastRx == DateTime.MinValue ? "一个状态包都没收到" : "最后收包在 " + Kv.F((DateTime.UtcNow - lastRx).TotalSeconds, "0.0") + " 秒前")
                               + "，被拒 " + Wire.Rejected);
        }

        void Run()
        {
            DateTime lastBcast = DateTime.MinValue, lastHello = DateTime.MinValue;
            UdpClient bsock = null;
            while (!stop)
            {
                var now = DateTime.UtcNow;
                var rt = retargetTo;
                if (rt != null)
                {
                    retargetTo = null;
                    fLocal = Path.Combine(rt, "state_local.txt");
                    fSession = Path.Combine(rt, "session.txt");
                    T.Out.Retarget(Path.Combine(rt, "state_remote.txt"));     // 管道也跟着换：net\ 有、net\wait\ 没有
                    Rel.Retarget(rt);
                    lastSess = DateTime.MinValue;     // session.txt 马上写一份（role / peer / mode 都换了）
                }
                Rel.PollLua();
                // 观战者一直每秒发一次握手（带 spec=1）当保活：主机 6 秒没收到就当它走了
                if (Role == "spec" && (now - lastHello).TotalSeconds > 1.0)
                {
                    lastHello = now;
                    SendText(WireTag.P + "HELLO\npv=" + Proto.Version + "\nav=" + Proto.App + "\nnm=" + Name.Replace("\r", " ").Replace("\n", " ") + "\nspec=1\n"
                             + (SpecCfg.NoQueue ? "noq=1\n" : "") + (SpecCfg.Up ? "up=1\n" : "") + "dzv=1\n" + Ident.Lines());     // 我会拼省流观战包
                }
                // 客机没连上之前每 0.5 秒发一次握手：主机就算游戏还没读档，也能先知道往哪回
                // 多人混战的客机：一直每秒握手一次（带 mp=1）当保活——游戏还没读完档、不发状态包时主机也不会把编号收回去
                bool mpJoin = MpJoin;
                var lkRe = T as Link;
                if (lkRe != null && lkRe.RehelloNow) { lkRe.RehelloNow = false; lastHello = DateTime.MinValue; }
                if (Role == "client" && (!Connected || mpJoin) && (now - lastHello).TotalSeconds > (Connected ? 1.0 : 0.5))
                {
                    lastHello = now;
                    // 带上昵称：AI 对战时等人的房间可能只靠握手就转正（还没收到状态包里的 nm=）
                    var lkHello = T as Link;
                    SendText(WireTag.P + "HELLO\npv=" + Proto.Version + "\nav=" + Proto.App + "\nnm=" + Name.Replace("\r", " ").Replace("\n", " ") + "\n"
                             + (mpJoin ? "mp=1\n" + (lkHello != null && lkHello.LocalLanEndpoint.Length > 0 ? "lan=" + lkHello.LocalLanEndpoint + "\n" : "") + (MpMesh.HideIpPref ? "hideip=1\n" : "") + (MpCfg.JoinWatch ? "watch=1\n" : "") + MpMesh.V6HelloLine(T.LocalPort) : "")     // v6=
                             + Ident.Lines());     // uid= / sh=
                }
                int got = T.Pump();
                if (got > 0)
                {
                    lastRx = now;
                    RxSeen += got;
                }
                var kl = T as ServerLink;          // 刚按拉黑放掉了对手：马上算断开（收包线程里做，不和上面抢 lastRx）
                if (kl != null && kl.Kicked) { kl.Kicked = false; lastRx = DateTime.MinValue; }
                if (kl != null && kl.ServerRoomMp) MpJoin = true;      // 服务器自己开的多人房：知道是多人就按多人会话写 session.txt
                QueueTick(now);
                MpTick(now);
                Rel.Tick(now);
                var mlk = T as IMpLink;
                if (mlk != null && mlk.Mesh != null)
                {
                    if (mlk.Mesh.Verify == null) mlk.Mesh.Verify = b => Wire.Verify(b, 0, b.Length, null);
                    int bgot = mlk.Mesh.PumpBridge();
                    if (bgot > 0)
                    {
                        lastRx = now;
                        RxSeen += bgot;
                        if (T.Out != null) T.Out.Flush();
                    }
                    mlk.Mesh.Tick(now);
                }
                if (Peers.SecondRow != null && Peers.SecondRow.Rel != null)
                    Peers.SecondRow.Rel.Tick(now);
                var specTickList = Peers.SpecRows;
                if (specTickList != null)
                {
                    for (int i = 0; i < specTickList.Count; i++)
                    {
                        var sp = specTickList[i];
                        if (sp != null && sp.Rel != null) sp.Rel.Tick(now);
                    }
                }
                lock (sendLock) sim.Flush(T.Send);
                if (broadcast && bsock == null)
                {
                    try { bsock = new UdpClient(new IPEndPoint(NetBind.Addr, 0)); bsock.EnableBroadcast = true; } catch (Exception) { bsock = null; }
                    if (bsock != null) { lastBcast = DateTime.MinValue; bcastReset = false; }
                }
                else if (!broadcast && bsock != null)
                {
                    try { bsock.Close(); } catch (Exception) { }
                    bsock = null;
                }
                if (bcastReset) { lastBcast = DateTime.MinValue; bcastReset = false; }
                if (bsock != null && (now - lastBcast).TotalSeconds > 1.0)
                {
                    lastBcast = now;
                    bool isMp = MpCfg.Max >= 2;
                    var lkB = T as Link;
                    int mpCur = isMp ? MpMesh.Listed(lkB != null ? lkB.Mesh : null, (lkB != null ? lkB.MpPlayers().Count : 0) + 1) : 0;     // 对局外不算 AI
                    bool full = isMp ? (mpCur >= MpCfg.Max) : Connected;
                    bool watchOk = !isMp && SpecCfg.Max > 0;
                    string mpSeg = isMp ? ("|" + mpCur + "/" + MpCfg.Max + ";" + ((MpTag ?? "m=elim;tm=0;st=idle") + MpMesh.ListedTag(lkB != null ? lkB.Mesh : null)).Replace("|", " ").Replace("\r", "").Replace("\n", "")) : "";
                    var msg = WireTag.P + "ROOM|" + Name.Replace("|", " ") + "|" + T.LocalPort + "|" + LocalMap + "|" + (full ? "1" : "0") + (watchOk ? "|1" : "|0") + (AiWaiting ? "|1" : "|0") + "|" + Ident.MyRoomHash + mpSeg;
                    var b = Kv.Utf8.GetBytes(msg);
                    // Windows 发 255.255.255.255 只走一张网卡（实测走了 VMware 虚拟网卡，WLAN 上的朋友收不到），
                    // 所以再往每张网卡自己的子网广播地址各发一份
                    foreach (var dst in BroadcastTargets())
                        try { bsock.Send(b, b.Length, new IPEndPoint(dst, BroadcastPort)); } catch (Exception) { }
                    // Tailscale 不转发广播（ZeroTier 转发，上面的子网广播就够了）：单播给每个在线节点。没装 Tailscale = 空表
                    if (Mode == "lan" && !NetBind.Loopback)
                        foreach (var pr in Tailscale.Peers())
                        {
                            IPAddress ip;
                            if (IPAddress.TryParse(pr[0], out ip))
                                try { bsock.Send(b, b.Length, new IPEndPoint(ip, BroadcastPort)); } catch (Exception) { }
                        }
                }
                if ((now - lastSess).TotalSeconds > 0.5)
                {
                    lastSess = now;
                    if ((Mode == "bridge" || T is BridgeLink) && Role == "host" && MpCfg.Max >= 2)
                    {
                        var blk = T as BridgeLink;
                        int curH = blk != null ? blk.MpCount + 1 : 1;
                        Bridge.SetHosting(true, MpMesh.Hosting(blk != null ? blk.Mesh : null, curH, MpCfg.Max, MpTag));
                    }
                    if (diag) DiagTick(now);
                    // v0.22.0：签名 / 拒收 / 可靠事件的统计（窗口状态、测试读这里；Lua 只用前几个键）
                    GamePipe.Out(fSession, "role=" + Role + "\nconnected=" + (Connected ? 1 : 0) + "\npeer=" + PeerStr + "\nspecs=" + Spectators + "\nrelay=" + (RelayOn ? 1 : 0) + "\nqpos=" + QPos + "\nqlen=" + QLen + "\nqmsg=" + QueueMsg
                                             + "\nmode=" + Mode + "\nt=" + Kv.F(Link.UnixNow(), "0.0")
                                             + (LocalStorageIdentity.Wanted(Path.GetDirectoryName(fSession)) ? "\nlocalstore=" + LocalStorageIdentity.Get(Path.GetDirectoryName(fSession)) : "")     // 按需：有启用的 mod 声明 localstore=1 才写
                                             + "\nsig=" + (Wire.Signed ? 1 : 0) + "\nrej=" + Wire.Rejected + "\nrejbad=" + Wire.RejBad
                                             + "\nrejtime=" + Wire.RejTime + "\nrejunsigned=" + Wire.RejUnsigned + "\nrejsigned=" + Wire.RejSigned
                                             + "\nhint=" + Wire.Hint() + "\npeerapp=" + (Wire.PeerApp ?? "") + "\npeerproto=" + Wire.PeerProto
                                             + "\nrelq=" + Rel.Pending + "\nreltaken=" + Rel.Taken + "\nrelsent=" + Rel.Sent + "\nrelretx=" + Rel.Retx
                                             + "\nrelacked=" + Rel.Acked + "\nrelexpired=" + Rel.Expired + "\nreldelivered=" + Rel.Delivered
                                             + "\nreldup=" + Rel.Dup + "\nrelooo=" + Rel.OutOfOrder + "\nrelskipped=" + Rel.Skipped
                                             + "\nsimdrop=" + sim.Dropped + "\nsimdelay=" + sim.Delayed
                                             + "\nhostspec=" + (HostSpecCfg.On ? 1 : 0)
                                             + "\nmatchhost=" + (MatchHost ? 1 : 0)
                                             + (!string.IsNullOrEmpty(RoomRulesStr) ? "\nroomrules=" + RoomRulesStr : (Role == "host" ? "\nroomrules=" + FormatRoomRules() : ""))
                                             + MeshSessionLines()
                                             + MpSessionLines() + "\n");
                }
                // 15ms → 4ms（配合 WinTimer 的 1ms 精度），一起到的包靠这个间隔各写一次 state_remote.txt
                Thread.Sleep(PollMs);
                Loops++;
            }
            if (bsock != null) bsock.Close();
        }

        string MeshSessionLines()
        {
            var p = Peers.PeerRow;
            if (p == null) return "";
            var sb = new StringBuilder();
            if (p.DirectPing >= 0) sb.Append("\ndirect_ping=").Append(Kv.F(p.DirectPing, "0.0"));
            if (p.DirectLoss > 0) sb.Append("\ndirect_loss=").Append(Kv.F(p.DirectLoss, "0.00"));
            if (p.DirectMaxLoss > 0) sb.Append("\ndirect_maxloss=").Append(p.DirectMaxLoss);
            if (p.ViaPing >= 0) sb.Append("\nvia_ping=").Append(Kv.F(p.ViaPing, "0.0"));
            if (p.ViaLoss > 0) sb.Append("\nvia_loss=").Append(Kv.F(p.ViaLoss, "0.00"));
            if (p.ViaMaxLoss > 0) sb.Append("\nvia_maxloss=").Append(p.ViaMaxLoss);
            var lk = T as Link;      // M4：解说房两位选手直连的状态（smup=1 直连在用；smrx=直连收到的状态包数）
            if (lk != null && lk.SpecMeshPresent)
            {
                sb.Append("\nsmup=").Append(lk.SpecMeshUp ? 1 : 0);
                sb.Append("\nsmrx=").Append(lk.SpecMeshRx);
                sb.Append("\nsmtx=").Append(lk.SpecMeshTx);
            }
            return sb.ToString();
        }

        // 每 0.5 秒看一次连接状态，有变化才写一行
        void DiagTick(DateTime now)
        {
            if (Wire.SinceHello < 1.0 && !helloLogged)
            {
                helloLogged = true;
                var pa = Wire.PeerApp;
                NetLog.W("收到对方握手（HELLO）：协议 " + Wire.PeerProto + "，对方 v" + (pa ?? "?") + (pa != null && pa != Proto.App ? "（本机 v" + Proto.App + "，不一样）" : "")
                         + "，来自 " + PeerDiag);
            }
            var app = Wire.PeerApp;
            if (app != null && app != lastPeerApp)
            {
                if (lastPeerApp != null) NetLog.W("对方版本变成 v" + app);
                lastPeerApp = app;
            }
            bool c = Connected;
            if (c && !wasConn)
            {
                NetLog.W("连上：收到对方状态包，对方 " + PeerDiag + "，对方 v" + (app ?? "?") + " 协议 " + Wire.PeerProto
                         + (lostAt == DateTime.MinValue ? "（会话开始后 " + Kv.F((now - startedAt).TotalSeconds, "0.0") + " 秒）"
                                                        : "（中断 " + Kv.F((now - lostAt).TotalSeconds, "0.0") + " 秒后恢复）"));
                connAt = now;
            }
            else if (!c && wasConn)
            {
                lostAt = now;
                helloLogged = false;
                NetLog.W("断开：2 秒没收到对方状态包（连着 " + Kv.F((now - connAt).TotalSeconds, "0.0") + " 秒，共收 " + RxSeen + " 个）");
            }
            wasConn = c;
            var h = Wire.Hint();
            if (h != lastHint)
            {
                if (h.Length > 0) NetLog.W("提示：" + h + "（被拒 " + Wire.Rejected + "）");
                lastHint = h;
            }
        }

        // 读 state_local.txt 发出去单独一个线程，每 4ms 一次。模组两次写有时只隔 ~17ms，
        // 原来 Sleep(15)（实际 15.6 / 31ms）会漏读；刚被替换的文件第一次打开要等杀毒扫描（实测常见 ~20ms），
        // 和收包、写 state_remote.txt 放在同一个循环里会互相拖慢
        void SendLoop()
        {
            string lastSeq = null, lastText = null, lastMpmSt = null;
            var pipeFor = fLocal;
            var pipe = GamePipe.For(Path.GetDirectoryName(fLocal));
            while (!stop)
            {
                // 等人的房间转正 / 退回等人换了目录：管道跟着换（只有 net\ 有）
                var fl = fLocal;
                if (!ReferenceEquals(fl, pipeFor)) { pipeFor = fl; pipe = GamePipe.For(Path.GetDirectoryName(fl)); }
                bool viaPipe = pipe != null && pipe.Connected;
                if (Role == "spec") { Thread.Sleep(PollMs * 5); SendLoops++; continue; }     // 观战者不发自己的状态包
                var text = viaPipe ? pipe.LatestLocal : Kv.ReadText(fl);
                if (text != null && text != lastText)   // 每 4ms 读一次，没变就不解析
                {
                    lastText = text;
                    var loc = Kv.Parse(text);
                    string v, seq;
                    if (loc.TryGetValue("v", out v) && v == "2" && loc.TryGetValue("seq", out seq) && seq != lastSeq)
                    {
                        lastSeq = seq;
                        var pidLink = T as IMpLink;
                        if (Role == "host" && pidLink != null && pidLink.Mesh != null && pidLink.Mesh.IsHost)
                        {
                            Peers.ApplyPidEpochState(text, pidLink.Mesh.Pids(), pidLink.Mesh.MyPid);
                            if (!Peers.PidPolicyHeld) pidLink.Mesh.LastHostPidEpoch = Peers.PidEpoch;
                        }
                        string m;
                        if (loc.TryGetValue("map", out m)) LocalMap = m;
                        if (loc.TryGetValue("mt", out m)) LocalMt = m;
                        if (loc.TryGetValue("quit", out m)) LocalQuit = m;
                        if (loc.TryGetValue("rkd", out m)) LocalRkd = m;
                        if (loc.TryGetValue("rfp", out m)) LocalRfp = m;
                        if (Role == "host" && MpCfg.Max >= 2 && loc.TryGetValue("mpm", out m))
                        {
                            int colon = m.IndexOf(':');
                            string mpmSt = (colon >= 0 ? m.Substring(0, colon) : m).Trim();
                            if (mpmSt.Length > 0 && mpmSt != lastMpmSt)
                            {
                                lastMpmSt = mpmSt;
                                SyncMpTag(UpdateTagState(MpTag, mpmSt));
                                var slMp = T as ServerLink;
                                if (slMp != null) slMp.SetMpState(mpmSt);
                            }
                        }
                        var st = Role == "client" || Role == "host" ? (RankPid != null || MpCfg.Rank && Mode != "ai" ? Stats : null) : null;
                        if (st != null)
                        {
                            string wc, wcs, ev;
                            loc.TryGetValue("wc", out wc); loc.TryGetValue("wcs", out wcs); loc.TryGetValue("ev", out ev);
                            st.Local(wc, wcs, ev);
                        }
                        MaybeBackup(loc);
                        var sb = new StringBuilder();
                        foreach (var raw in text.Split('\n'))
                        {
                            var line = raw.TrimEnd('\r');
                            if (raw.StartsWith("pidepoch=", StringComparison.Ordinal))
                                line = raw.EndsWith("\r", StringComparison.Ordinal) ? raw.Substring(0, raw.Length - 1) : raw;
                            if (line.Length == 0 || line.StartsWith("st=") || line.StartsWith("nm=")
                                || line.StartsWith("pv=") || line.StartsWith("av=") || line.StartsWith("rk=")
                                || line.StartsWith("uid=") || line.StartsWith("sh=")) continue;
                            sb.Append(line).Append('\n');
                        }
                        // v0.22.0：协议版本 / 程序版本，对方据此提示"版本不一致"（旧版没有 pv=）
                        sb.Append("pv=").Append(Proto.Version).Append("\nav=").Append(Proto.App).Append('\n');
                        sb.Append("st=").Append(Kv.F(Link.UnixNow(), "0.0000")).Append('\n');
                        // v0.18.7：带上自己的昵称
                        sb.Append("nm=").Append(Name.Replace("\r", " ").Replace("\n", " ")).Append('\n');
                        var rk = RankPid;
                        if (rk != null) sb.Append("rk=").Append(rk).Append('\n');
                        sb.Append(Ident.Lines());     // 拉黑用的标识
                        var body = sb.ToString();
                        var slTap = T as ServerLink;
                        if (slTap != null) slTap.StateTap(body);      // 服务器房：低频上报（观战 / 校验 / 计分 / 捡道具）
                        lock (hostRules)
                            foreach (var k in RuleKeys) { string rv; if (loc.TryGetValue(k, out rv)) hostRules[k] = rv; }
                        if (!RelayOn && (!HostSpecCfg.On || Role != "host"))
                        {
                            var mh0 = T as IMpLink;
                            if (mh0 != null && mh0.Mesh != null)
                            {
                                // M3：多人全互连。每个对端一条边（直连 / 经第三人），游戏收到的仍是 src=<我的编号>
                                mh0.Mesh.BroadcastState(body);
                                if (Role == "host" && MpAiActiveCount > 0) FeedMpAi(mh0.Mesh.MyPid > 0 ? mh0.Mesh.MyPid : 1, body);
                            }
                            else
                            {
                                SendText(body);
                                // 多人混战：主机自己的包加 src=1 发给每位玩家（旧版星形，M3 之前的保底）
                                var mlk0 = T as Link;
                                if (mlk0 != null && Role == "host" && MpCfg.Max >= 2)
                                    lock (sendLock) mlk0.SendMp(Wire.Seal(body + "src=1\n"), 1);
                            }
                            // M4：解说房两位选手之间直连（没打通时这里 no-op，照旧走房主中转）
                            var lkMeshState = T as Link;
                            if (lkMeshState != null) lkMeshState.MeshSendState(body);
                            ForwardSpec(body, "h");     // 也给观战者一份
                        }
                    }
                }
                // 管道：游戏一发来就醒（不用等 4ms 轮询）
                if (viaPipe) pipe.LocalSignal.WaitOne(PollMs); else Thread.Sleep(PollMs);
                SendLoops++;
            }
        }
        List<IPAddress> BroadcastTargets()
        {
            if (bcastCache != null && (DateTime.UtcNow - bcastAt).TotalSeconds < 10) return bcastCache;
            if (NetBind.Loopback) return bcastCache = NetBind.DiscoveryAddrs();   // 回环下收不到广播，单播给本机每个发现地址
            var list = new List<IPAddress> { IPAddress.Broadcast };
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                        var a = ua.Address.GetAddressBytes();
                        var m = ua.IPv4Mask.GetAddressBytes();
                        if (m.Length != 4 || (m[0] == 0 && m[1] == 0 && m[2] == 0 && m[3] == 0)) continue;
                        var bc = new byte[4];
                        for (int k = 0; k < 4; k++) bc[k] = (byte)(a[k] | ~m[k]);
                        var ip = new IPAddress(bc);
                        if (!list.Contains(ip)) list.Add(ip);
                    }
                }
            }
            catch (Exception) { }
            bcastCache = list;
            bcastAt = DateTime.UtcNow;
            return list;
        }

        // 每局开始备份一次存档（对局期间游戏可能自动存档）。mt=<状态>:<回合>:<主机分>:<客机分>:<赢家>:<局号>
        void MaybeBackup(Dictionary<string, string> loc)
        {
            string mt;
            if (!doBackup || GameInfo.BackupSave == null || !loc.TryGetValue("mt", out mt)) return;
            var p = mt.Split(':');
            if (p.Length != 6 || p[0] != "cd" || backedUp.Contains(p[5])) return;
            backedUp.Add(p[5]);
            var id = p[5];
            Safe.Pool("backup", delegate { Log(L.T("第 " + id + " 局开始：", "Match " + id + " started: ") + GameInfo.BackupSave()); });
        }
    }
}
