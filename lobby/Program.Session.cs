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

    // 一次联机：host 监听固定端口、等第一个对端；client 用随机端口连主机。后台线程里跑
    partial class Session
    {
        public const int GamePort = 27015, DiscoveryPort = 27016, PollMs = 4;
        public static int BroadcastPort = DiscoveryPort;
        public static int ClientBindPort;     // 测试用（--client-port）：客机固定本地端口；平时 0 = 系统随便给
        public readonly string Name, Mode;
        volatile string role;
        public string Role { get { return role; } }     // 观战者 ↔ 客机会在会话里换（轮到上场 / 下场观战）
        public readonly ITransport T;
        volatile string fLocal, fSession;
        volatile string retargetTo;     // 等人的房间转正：Run 线程里换目录
        readonly IPEndPoint enteredPeer;
        readonly bool allowBroadcast, doBackup;
        volatile bool broadcast, bcastReset;
        volatile bool stop;
        Thread thread, sendThread;
        readonly object sendLock = new object();   // 发包线程和主循环都会发（SimNet / 传输不保证线程安全）
        DateTime lastRx = DateTime.MinValue;
        DateTime lastSess = DateTime.MinValue;
        public long RxSeen, Loops, SendLoops;   // Run / SendLoop 各转了几轮（命令行日志里算"轮询 X 次/秒"）
        public volatile string LocalMap = "?";
        public volatile string RemoteMap = "?";
        // 排位：自己的排位 pid（发包时加 rk=，对方据此上报"和谁打的"）；null = 不是排位房间。
        // LocalMt / LocalQuit = 本机游戏状态包里的 mt= / quit=（主机看自己的 mt= 判开局 / 打完，客机看自己的 quit= 判弃权）
        public volatile string RankPid, LocalMt, LocalQuit;
        public volatile string MpTag = "m=elim;tm=0;st=idle";
        public string MpDeniedMsg
        {
            get
            {
                var lk = T as Link;
                if (lk != null && !string.IsNullOrEmpty(lk.DeniedMsg)) return lk.DeniedMsg;
                var sl = T as ServerLink;
                if (sl != null && !string.IsNullOrEmpty(sl.DeniedMsg)) return sl.DeniedMsg;
                var bl = T as BridgeLink;
                if (bl != null && !string.IsNullOrEmpty(bl.DeniedMsg)) return bl.DeniedMsg;
                var ml = T as IMpLink;
                if (ml != null && ml.Mesh != null && !string.IsNullOrEmpty(ml.Mesh.RefusedMsg)) return ml.Mesh.RefusedMsg;
                return null;
            }
        }
        internal static bool IsInMatchTag(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return false;
            foreach (var part in tag.Split(';'))
            {
                var p = part.Trim();
                if (p == "st=cd" || p == "st=fight") return true;
            }
            return false;
        }
        // 房间标签（m / tm / st + 可选 x = 玩法自己的附加说明，如里武林 合作 / 无限时 / 难度；12-06 快捷入口按它认房间）。
        // x 只留字母数字和 ._-，最多 24 个字：标签走 ; = | 分隔，服务器 / 旧客户端不认识的键照旧原样转发、忽略
        internal static string BuildMpTag(string m, string tm, string st, string x)
        {
            string tag = "m=" + (m ?? "elim") + ";tm=" + (tm ?? "0") + ";st=" + (st ?? "idle");
            if (!string.IsNullOrEmpty(x))
            {
                var sb = new StringBuilder();
                foreach (char ch in x)
                {
                    if (sb.Length >= 24) break;
                    if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '.' || ch == '_' || ch == '-') sb.Append(ch);
                }
                if (sb.Length > 0) tag += ";x=" + sb;
            }
            return tag;
        }
        internal static string UpdateTagState(string tag, string st)
        {
            var sb = new StringBuilder();
            bool hasSt = false;
            if (!string.IsNullOrEmpty(tag))
            {
                foreach (var raw in tag.Split(';'))
                {
                    var p = raw.Trim();
                    if (p.Length == 0) continue;
                    if (sb.Length > 0) sb.Append(';');
                    if (p.StartsWith("st=", StringComparison.Ordinal)) { sb.Append("st=").Append(st); hasSt = true; }
                    else sb.Append(p);
                }
            }
            if (!hasSt) { if (sb.Length > 0) sb.Append(';'); sb.Append("st=").Append(st); }
            return sb.ToString();
        }
        internal void SyncMpTag(string tag)
        {
            MpTag = tag;
            var lk = T as Link;
            if (lk != null) lk.InMatch = IsInMatchTag(tag);
            var bl = T as BridgeLink;
            if (bl != null) bl.InMatch = IsInMatchTag(tag);
            var ml = T as IMpLink;
            if (Role == "host" && ml != null && ml.Mesh != null) ml.Mesh.SetHostInMatch(IsInMatchTag(tag));
            if ((Mode == "bridge" || bl != null) && Role == "host" && MpCfg.Max >= 2)
            {
                int cur = (bl != null ? bl.MpCount + 1 : 1);
                Bridge.SetHosting(true, MpMesh.Hosting(bl != null ? bl.Mesh : null, cur, MpCfg.Max, tag));
            }
        }
        static int serialSeq;
        public readonly int Serial = System.Threading.Interlocked.Increment(ref serialSeq);     // F4c-3：会话序号，排位插件据此认"同一个联机"（以前是 ReferenceEquals）
        public volatile string LocalRfp;       // 规则指纹：本机状态包的 rfp=<局号>:<指纹>（"-" = 没有），排位时报给服务器
        public volatile string LocalRkd;       // 排位客机复核：本机状态包的 rkd=<局号>:<对不上的次数>（"-" = 没有）
        public IMatchStats Stats;     // 排位房间：本机每个状态包的武器 / 影之武装 / 放招记进去（F4c-1：接口）
        public Action<string> Log = delegate { };
        readonly HashSet<string> backedUp = new HashSet<string>();
        public readonly Wire Wire;            // v0.22.0 包签名（Reliable.cs）
        public readonly RelChannel Rel;       // v0.22.0 可靠事件通道
        readonly SimNet sim = new SimNet();
        // 连接诊断（net\net_conn.log）：服务器大厅 / 输入 IP 直连 / 局域网写；桥接平台有自己的 steam_conn.log，AI 对战不写
        readonly bool diag;
        DateTime startedAt, connAt = DateTime.MinValue, lostAt = DateTime.MinValue;
        bool wasConn, helloLogged;
        string lastHint = "", lastPeerApp;

        // UDP：peer = null 当主机（监听 port），否则连 peer；t 不为空时用它（桥接平台）。mode = 桥接平台 | lan | server（server 只在"输入 IP 直连"的客机走这里）
        public Session(string role, IPEndPoint peer, string name, string dir, bool doBackup)
            : this(role, "lan", null, peer, GamePort, name, dir, doBackup, null) { }

        // secret：联机密码，空 = 不签名
        public Session(string role, string mode, ITransport t, IPEndPoint peer, int port, string name, string dir, bool doBackup, string secret)
        {
            this.role = role;
            Mode = mode;
            Name = string.IsNullOrEmpty(name) ? Environment.MachineName : name;
            enteredPeer = peer;
            fLocal = Path.Combine(dir, "state_local.txt");
            fSession = Path.Combine(dir, "session.txt");
            T = t ?? new Link(role == "host" ? port : ClientBindPort, peer, Path.Combine(dir, "state_remote.txt"));
            var lk0 = T as Link;
            if (lk0 != null && mode == "ai") lk0.NoMp = true;     // 12-08 AI 对战不吃多人房设置（等人的房间可能是新版房，MpCfg.Max ≥ 2）
            if (lk0 != null)
            {
                lk0.OnDeliverPeerEvent = HandlePeerEvent;
                lk0.OnRoleEx = (r, mh) => { wantRole = r; wantMatchHost = mh; };
            }
            var st0 = T as BridgeLink;
            if (st0 != null)
            {
                st0.OnDeliverPeerEvent = HandlePeerEvent;
                st0.OnRoleEx = (r, mh) => { wantRole = r; wantMatchHost = mh; };
            }
            // 观战：主机把对手的包加 src=c 转给观战者；观战者（role = spec）只收不发状态包
            var ss0 = T as ISpecSink;
            if (ss0 != null && role == "host") ss0.OnPeerState = body => { if (RelayOn) RelayForward(body, true); else ForwardSpec(body, "c"); };
            var rh0 = T as IRelayHost;
            if (rh0 != null && role == "host") rh0.OnSecondState = body => { secondRx++; if (RelayOn) RelayForward(body, false); };
            if (ss0 != null && role == "spec") ss0.SpecMode = true;
            if (ss0 != null && role != "host") ss0.OnRole = r => wantRole = r;
            // 局域网 / 虚拟局域网才广播房间（广域网的朋友收不到广播；桥接平台用富状态）
            // 测试给了 --lan-port（不是 27015）时默认不广播，免得开着的游戏的房间列表里冒出测试房间；若同时改了 --disc-port 则照常广播到该端口
            allowBroadcast = mode == "lan" && T is Link && (port == GamePort || BroadcastPort != DiscoveryPort);
            broadcast = role == "host" && allowBroadcast;
            this.doBackup = doBackup;
            Wire = new Wire(secret) { SimSkewSec = Program.SimSkew };
            Rel = new RelChannel(dir, SendText);
            var slw0 = T as ServerLink;
            if (slw0 != null)
            {
                // 服务器自己开的房：服务器发角色（含 matchhost）、聊天和捡道具结果
                slw0.OnRoleEx = (r, mh) => { wantRole = r; wantMatchHost = mh; };
                slw0.OnServerEvent = ev => Rel.DeliverLocal(ev);
            }
            Wire.Rel = Rel;
            Wire.OnRules = r =>
            {
                string s = r ?? "";
                if (s.StartsWith(WireTag.P + "RULES\n", StringComparison.Ordinal)) s = s.Substring((WireTag.P + "RULES\n").Length);
                RoomRulesStr = s.Replace("\r", "").Replace("\n", "").Trim();
            };
            Rel.OnDeliver = data => HandlePeerEvent(Peers.PeerRow, data);
            Rel.InterceptEnqueue = data =>
            {
                var sl = T as ServerLink;
                if (sl != null && sl.ServerRoom && data.StartsWith("chat ", StringComparison.Ordinal))
                {
                    // SCHAT has no reliable-channel ACK. Do not queue it behind an
                    // unacknowledged event; adapter controls implement their own retries.
                    sl.Send(Kv.Utf8.GetBytes(data));
                    return true;
                }
                var mlk = T as IMpLink;
                if (mlk == null || mlk.Mesh == null || !mlk.Mesh.Enabled) return false;
                if (sl != null && sl.ServerRoom) return false;
                if (Role == "host" && mlk.Mesh.IsHost)
                {
                    if (data.StartsWith("chat "))
                    {
                        int selfPid = mlk.Mesh.MyPid > 0 ? mlk.Mesh.MyPid : 1;
                        BroadcastChat(HostSpecCfg.On ? "[解说] " + Name : Name, data.Substring(5), 0, selfPid);
                        return true;
                    }
                    if (data.StartsWith("cfg ") || data.StartsWith("rfpx "))
                    {
                        mlk.Mesh.HostRelAll(data);
                        return true;
                    }
                    return false;
                }
                if (Role == "client" && !mlk.Mesh.IsHost)
                {
                    return mlk.Mesh.SendToHostRel(data);
                }
                return false;
            };
            Rel.OnLocalEnqueue = data =>
            {
                if (Role == "host")
                {
                    if (data.StartsWith("chat "))
                    {
                        var mlkSelf = T as IMpLink;
                        int selfPid = (mlkSelf != null && mlkSelf.Mesh != null && mlkSelf.Mesh.MyPid > 0) ? mlkSelf.Mesh.MyPid : 1;
                        BroadcastChat(HostSpecCfg.On ? "[解说] " + Name : Name, data.Substring(5), 0, selfPid);
                    }
                    else if (data.StartsWith("cfg "))
                    {
                        if (Peers.SecondRow != null)
                        {
                            if (Peers.SecondRow.Rel == null) EnsurePeerRel(Peers.SecondRow);
                            if (Peers.SecondRow.Rel != null) Peers.SecondRow.Rel.Send(data);
                        }
                    }
                    // 全互连多人房：房主的数值表块（cfg）和这一场的规则整串（rfpx）发给全房（以前只到 1v1 的第二位，多人里谁都收不到）
                    if (data.StartsWith("cfg ") || data.StartsWith("rfpx "))
                    {
                        var mlkAll = T as IMpLink;
                        if (mlkAll != null && mlkAll.Mesh != null && mlkAll.Mesh.IsHost) mlkAll.Mesh.HostRelAll(data);
                    }
                }
            };
            T.Wire = Wire;
            if (role == "host") Wire.Gate = Blacklist.DeniesBody;
            diag = mode != "ai" && !Modes.IsBridge(mode);
            var lk = T as Link;
            if (lk != null) lk.Diag = diag;
            // 多人混战（②a）：主机把每位玩家的包转给其他玩家；客机按多人加入（局域网 / 输入 IP / 桥接平台）
            if (lk != null && role == "host") lk.OnMpState = (pid, tagged) => { lock (sendLock) lk.SendMp(Wire.Seal(tagged), pid); };
            var mlink = T as IMpLink;
            MpJoin = mlink != null && role == "client" && MpCfg.Join;
            if (mlink != null && role == "host" && MpCfg.Max >= 2 && mode != "ai") mlink.EnableMpMesh(true);      // M3：房主发介绍信、玩家两两直连
            if (MpJoin) mlink.EnableMpMesh(false);
            if ((mode == "bridge" || T is BridgeLink) && role == "host" && MpCfg.Max >= 2)
            {
                Bridge.SetHosting(true, "1/" + MpCfg.Max + ";" + MpTag);
            }
            if (mlink != null && mlink.Mesh != null)
            {
                HookMpAi(mlink.Mesh);
                mlink.Mesh.ChatIn = (pid, nick, text) => BroadcastChat(string.IsNullOrEmpty(nick) ? "玩家" + pid : nick, text, pid);
                mlink.Mesh.DeliverRel = ev => Rel.DeliverLocal(ev);
                mlink.Mesh.OnHostChanged += delegate(int newHost, int newEpoch)
                {
                    Peers.HoldPidEpoch(mlink.Mesh.LastHostPidEpoch);
                    if (mlink.Mesh.MyPid == newHost)
                    {
                        PromoteToHost();
                    }
                    else
                    {
                        DemoteToClient(newHost);
                    }
                };
            }
        }

        void HookMpAi(MpMesh mesh)
        {
            mesh.OnHumanStateForAi = (pid, body) => FeedMpAi(pid, body);
            mesh.OnPeerLeftForAi = pid => OnMpPeerLeft(pid);
            mesh.OnYieldAiForHuman = pid => OnMpAiYielded(pid);
        }

        void PromoteToHost()
        {
            StopAllMpAi();
            role = "host";
            wantRole = "host";
            MpJoin = false;
            Wire.Gate = Blacklist.DeniesBody;
            var lk = T as Link;
            if (lk != null)
            {
                if (MpCfg.Max < 2) MpCfg.Max = (lk.Mesh != null && lk.Mesh.MpMax >= 2) ? lk.Mesh.MpMax : 4;
                lk.PromoteToHost();
                lk.OnMpState = (pid, tagged) => { lock (sendLock) lk.SendMp(Wire.Seal(tagged), pid); };
            }
            var sl = T as ServerLink;
            if (sl != null)
            {
                if (MpCfg.Max < 2) MpCfg.Max = (sl.Mesh != null && sl.Mesh.MpMax >= 2) ? sl.Mesh.MpMax : 4;
                sl.PromoteToMpHost();
                sl.OnMpState = (pid, tagged) => { lock (sendLock) sl.SendMp(Wire.Seal(tagged), pid); };
            }
            var bl = T as BridgeLink;
            if (bl != null)
            {
                if (MpCfg.Max < 2) MpCfg.Max = (bl.Mesh != null && bl.Mesh.MpMax >= 2) ? bl.Mesh.MpMax : 4;
                bl.PromoteToMpHost();
            }
            if (allowBroadcast && MpCfg.Max >= 2) { bcastReset = true; broadcast = true; }
            SyncMpTag(UpdateTagState(MpTag, "idle"));
            lastSess = DateTime.MinValue;
        }

        void DemoteToClient(int newHost)
        {
            StopAllMpAi();
            role = "client";
            wantRole = "client";
            MpCfg.Join = true;
            var dmh = T as IMpLink;
            if (dmh != null && dmh.Mesh != null) MpJoin = true;     // 多人房里降级 = 多人房客机（12-11：局域网房主卡住、被接任后回来降级，以前 session 里不写房间字段）
            Wire.Gate = null;
            broadcast = false;
            var lk = T as Link;
            if (lk != null)
            {
                var mh = T as IMpLink;
                IPEndPoint newEp = null;
                if (mh != null && mh.Mesh != null)
                {
                    var p = mh.Mesh.Get(newHost);
                    if (p != null && p.Handle is IPEndPoint) newEp = (IPEndPoint)p.Handle;
                }
                lk.DemoteToClient(newEp);
                lk.OnMpState = null;
            }
            var sl = T as ServerLink;
            if (sl != null)
            {
                sl.DemoteToMpClient(newHost);
                sl.OnMpState = null;
            }
            var bl = T as BridgeLink;
            if (bl != null)
            {
                bl.DemoteToMpClient(newHost);
            }
            lastSess = DateTime.MinValue;
        }

        // ---- 多人混战
        public bool MpJoin;        // 多人混战客机（--mp-join / 服务器自己开的多人房）
        DateTime lastMpInfo = DateTime.MinValue;
        public void TouchSess() { lastSess = DateTime.MinValue; }

        // ---- 多人本地 AI（在主机进程内跑多个 AI 玩家；不走网络 socket，由宿主直接喂包、代发）
        readonly object mpAiLock = new object();
        readonly Dictionary<int, IMpAiBot> mpBots = new Dictionary<int, IMpAiBot>();
        int mpAiLevel = 1;
        int wantMpAiCount;
        IAiLoad mpAiLoad;
        public int MpAiActiveCount { get { lock (mpAiLock) return mpBots.Count; } }

        void SyncMpAiMetaLocked(MpMesh mesh)
        {
            if (mesh == null) return;
            var aiIds = new List<int>(mpBots.Keys);
            aiIds.Sort();
            int hp = mesh.MyPid > 0 ? mesh.MyPid : 1;
            foreach (var bot in mpBots.Values)
            {
                try { bot.SetMeta(hp, aiIds); } catch (Exception) { }
            }
        }

        public void FeedMpAi(int pid, string body)
        {
            if (pid <= 0 || string.IsNullOrEmpty(body)) return;
            IMpAiBot[] bots;
            lock (mpAiLock)
            {
                if (mpBots.Count == 0) return;
                bots = new IMpAiBot[mpBots.Count];
                mpBots.Values.CopyTo(bots, 0);
            }
            for (int i = 0; i < bots.Length; i++)
            {
                if (bots[i].Pid == pid) continue;
                try { bots[i].FeedPacket(pid, body); } catch (Exception) { }
            }
        }

        public void RemoveMpAiPeer(int pid)
        {
            IMpAiBot[] bots;
            lock (mpAiLock)
            {
                if (mpBots.Count == 0) return;
                bots = new IMpAiBot[mpBots.Count];
                mpBots.Values.CopyTo(bots, 0);
            }
            for (int i = 0; i < bots.Length; i++)
            {
                try { bots[i].RemovePlayer(pid); } catch (Exception) { }
            }
        }

        void OnMpAiYielded(int pid)
        {
            IMpAiBot removed = null;
            var mh = T as IMpLink;
            lock (mpAiLock)
            {
                if (mpBots.TryGetValue(pid, out removed)) mpBots.Remove(pid);
                if (mh != null) SyncMpAiMetaLocked(mh.Mesh);
            }
            if (removed != null)
            {
                try { removed.Stop(); } catch (Exception) { }
                RemoveMpAiPeer(pid);
            }
            TouchSess();
        }

        public void UpdateMpAiConfig(int level, IAiLoad load)
        {
            IMpAiBot[] bots;
            lock (mpAiLock)
            {
                mpAiLevel = level;
                mpAiLoad = load != null ? load.Clone() : null;
                if (mpBots.Count == 0) return;
                bots = new IMpAiBot[mpBots.Count];
                mpBots.Values.CopyTo(bots, 0);
            }
            for (int i = 0; i < bots.Length; i++)
            {
                try
                {
                    bots[i].Level = level;
                    if (load != null) bots[i].Load = load.Clone();
                }
                catch (Exception) { }
            }
        }

        public void TrimMpAiTo(int keepCount, Action<string> log)
        {
            var mh = T as IMpLink;
            MpMesh mesh = mh != null ? mh.Mesh : null;
            var stopped = new List<IMpAiBot>();
            lock (mpAiLock)
            {
                int target = Math.Max(0, keepCount);
                while (mpBots.Count > target)
                {
                    int maxPid = 0;
                    foreach (var k in mpBots.Keys) if (k > maxPid) maxPid = k;
                    if (maxPid <= 0) break;
                    IMpAiBot b = mpBots[maxPid];
                    mpBots.Remove(maxPid);
                    if (mesh != null) mesh.RemoveAiPlayer(maxPid);
                    stopped.Add(b);
                }
                if (stopped.Count > 0 && mesh != null) SyncMpAiMetaLocked(mesh);
            }
            for (int i = 0; i < stopped.Count; i++)
            {
                try { stopped[i].Stop(); } catch (Exception) { }
                RemoveMpAiPeer(stopped[i].Pid);
                if (log != null) log(L.T("多人：移除 AI #", "Multi: removed AI #") + stopped[i].Pid);
            }
            if (stopped.Count > 0 && mh != null)
            {
                try { mh.SendMpInfo(); } catch (Exception) { }
                TouchSess();
            }
        }

        public void StopAllMpAi()
        {
            lock (mpAiLock) wantMpAiCount = 0;
            TrimMpAiTo(0, null);
        }

        public void OnMpPeerLeft(int pid)
        {
            RemoveMpAiPeer(pid);
            RefillMpAi();
        }

        public void RefillMpAi()
        {
            int target;
            int level;
            IAiLoad load;
            lock (mpAiLock)
            {
                target = wantMpAiCount;
                level = mpAiLevel;
                load = mpAiLoad != null ? mpAiLoad.Clone() : null;
            }
            if (target <= 0 || Role != "host" || MpCfg.Max < 2 || !LocalAiSupport.Has) return;
            var mh = T as IMpLink;
            if (mh == null || mh.Mesh == null || !mh.Mesh.IsHost || mh.Mesh.DuelOn) return;
            if (MpAiActiveCount >= target) return;
            ReconcileMpAi(this, target, level, load, Log, true);
        }

        public static bool ApplyMpAi(Session s, int wantCount, int level, IAiLoad load, Action<string> log)
        {
            var mh = s != null ? s.T as IMpLink : null;
            if (s == null || s.Role != "host" || mh == null || mh.Mesh == null || !mh.Mesh.IsHost || MpCfg.Max < 2)
            {
                if (log != null) log(L.T("只有多人房的房主能增减 AI", "Only the multiplayer room host can change AI count"));
                return false;
            }
            if (wantCount > 0 && !LocalAiSupport.Has)
            {
                if (log != null) log(L.T("这个版本没有本地 AI（由游戏适配提供）", "This build has no local AI (provided by the game adapter)"));
                return false;
            }
            if (wantCount > 0 && mh.Mesh.DuelOn)
            {
                if (log != null) log(L.T("对决模式不支持本地 AI", "Duel mode does not support local AI"));
                return false;
            }
            int clampedTarget = Math.Max(0, Math.Min(wantCount, MpCfg.Limit - 1));
            lock (s.mpAiLock) s.wantMpAiCount = clampedTarget;
            return ReconcileMpAi(s, wantCount, level, load, log, false);
        }

        static bool ReconcileMpAi(Session s, int wantCount, int level, IAiLoad load, Action<string> log, bool refillOnly)
        {
            var mh = s != null ? s.T as IMpLink : null;
            if (s == null || s.Role != "host" || mh == null || mh.Mesh == null || !mh.Mesh.IsHost || MpCfg.Max < 2) return false;
            MpMesh mesh = mh.Mesh;
            int humanPeers = mesh.HumanPeerCount();
            int maxAi = Math.Max(0, Math.Min(MpCfg.Max - 1 - humanPeers, MpCfg.Max - 1));
            int want = Math.Max(0, Math.Min(wantCount, maxAi));
            if (!refillOnly) s.UpdateMpAiConfig(level, load);
            var added = new List<IMpAiBot>();
            var removed = new List<IMpAiBot>();
            lock (s.mpAiLock)
            {
                if (refillOnly && s.mpBots.Count >= want) return false;
                while (!refillOnly && s.mpBots.Count > want)
                {
                    int maxPid = 0;
                    foreach (var k in s.mpBots.Keys) if (k > maxPid) maxPid = k;
                    if (maxPid <= 0) break;
                    removed.Add(s.mpBots[maxPid]);
                    s.mpBots.Remove(maxPid);
                    mesh.RemoveAiPlayer(maxPid);
                }
                while (s.mpBots.Count < want)
                {
                    var used = mesh.Pids();
                    if (mesh.MyPid > 0) used.Add(mesh.MyPid);
                    int nextPid = 0;
                    for (int cand = 2; cand <= MpCfg.Max; cand++)
                    {
                        if (!used.Contains(cand)) { nextPid = cand; break; }
                    }
                    if (nextPid <= 0)
                    {
                        for (int cand = 2; cand <= MpCfg.Limit; cand++)
                        {
                            if (!used.Contains(cand)) { nextPid = cand; break; }
                        }
                    }
                    if (nextPid <= 0) break;
                    string nick = "[AI] AI" + nextPid;
                    var botLoad = load != null ? load.Clone() : (s.mpAiLoad != null ? s.mpAiLoad.Clone() : LocalAiSupport.NewLoad());
                    var bot = LocalAiSupport.CreateMp(nextPid, nick, level, botLoad);
                    if (bot == null) break;
                    // 也喂给别的 AI（以前 AI 只看得见真人，找不到别队的 AI 当目标）；OnState 在 AI 线程锁外调，不会互锁
                    bot.OnState = delegate(int aiPid, string body) { mesh.BroadcastAiState(aiPid, body); s.FeedMpAi(aiPid, body); };
                    bot.Log = delegate(string msg) { if (s.Log != null) s.Log(msg); };
                    s.mpBots[nextPid] = bot;
                    mesh.AddAiPlayer(nextPid, nick);
                    added.Add(bot);
                }
                if (added.Count > 0 || removed.Count > 0) s.SyncMpAiMetaLocked(mesh);
            }
            for (int i = 0; i < removed.Count; i++)
            {
                try { removed[i].Stop(); } catch (Exception) { }
                s.RemoveMpAiPeer(removed[i].Pid);
            }
            for (int i = 0; i < added.Count; i++)
            {
                try { added[i].Start(); } catch (Exception) { }
            }
            if (refillOnly && added.Count == 0 && removed.Count == 0) return false;
            try { mh.SendMpInfo(); } catch (Exception) { }
            s.TouchSess();
            if (refillOnly)
            {
                NetLog.W("多人房间真人离开，自动补回 AI → " + s.MpAiActiveCount + "（原设 " + wantCount + "，人类=" + (1 + humanPeers) + "，上限=" + MpCfg.Max + "）");
                if (log != null) log(string.Format(L.T("人数空出，已补回 AI：{0}", "Slot opened, refilled AIs: {0}"), s.MpAiActiveCount));
            }
            else
            {
                NetLog.W("多人房间 AI 数量 → " + s.MpAiActiveCount + "（要 " + wantCount + "，人类=" + (1 + humanPeers) + "，上限=" + MpCfg.Max + "）");
                if (want != wantCount && log != null)
                    log(string.Format(L.T("房间 AI 已调整为 {0}（空位限制）", "Room AIs set to {0} (slot limit)"), want));
                else if (log != null)
                    log(string.Format(L.T("房间 AI：{0}", "Room AIs: {0}"), s.MpAiActiveCount));
            }
            return true;
        }
        // 房主在房间里改人数上限（Lua 面板"房间人数"，命令 mpsize n=）。 可以低于现在的人数：已经进来的人不赶，
        // 但走了的人要等人数降到上限以下才能再进（Mesh.NoteMp 按人头数挡）；
        // 不高于 MpCfg.Limit。11-15 用户（"新版 1v1 和其他模式的人数上限要同步，不然 1v1 这边 18 人、切换模式不就炸了"）：对决模式也走这里，
        // 和其他玩法同一个上限、观众上限 = 人数 − 2（DuelCmdOn）；Lua 切玩法后把同一个"房间人数"再发一遍。改完：编号分配（MpCfg.Max / 网状 MpMax）、
        // 服务器大厅登记（ServerLink.MpMax，心跳带出去）、桥接富状态（"人数/上限;标签"）一起换，下一次名单广播（2 秒内）带给成员
        public static bool ApplyMpSize(Session s, int n, Action<string> log)
        {
            var mh = s != null ? s.T as IMpLink : null;
            if (mh == null || mh.Mesh == null || !mh.Mesh.IsHost)
            {
                if (log != null) log(L.T("只有多人房的房主能改房间人数", "Only the multiplayer room host can change the room size"));
                return false;
            }
            bool duel = mh.Mesh.DuelOn;
            int want = Math.Max(2, Math.Min(n, MpCfg.Limit));     // 不再抬到现在的人数；11-15 对决同一个上限
            if (duel) mh.Mesh.DuelCmdOn(true, want - 2);     // 11-15 对决：2 位选手 + 观众
            // 调小上限时按真人优先先裁掉最高编号 AI（仍不足再由 按人头数拦新人）
            int humanTotal = 1 + mh.Mesh.HumanPeerCount();
            int maxAiKeep = Math.Max(0, want - humanTotal);
            lock (s.mpAiLock) { if (s.wantMpAiCount > want - 1) s.wantMpAiCount = Math.Max(0, want - 1); }
            if (s.MpAiActiveCount > maxAiKeep) s.TrimMpAiTo(maxAiKeep, log);
            int cur = mh.MpPlayers().Count + 1;
            MpCfg.Max = want;
            mh.Mesh.MpMax = want;
            var sl = s.T as ServerLink;
            if (sl != null) sl.MpMax = want;
            var blk = s.T as BridgeLink;
            if (blk != null) { s.lastBridgeHosting = MpMesh.Hosting(blk.Mesh, blk.MpCount + 1, want, s.MpTag); Bridge.SetHosting(true, s.lastBridgeHosting); }
            s.TouchSess();
            NetLog.W("多人房间人数上限 → " + want + "（要 " + n + "，现在 " + cur + " 人）");
            if (want < cur && log != null) log(string.Format(L.T("房间里现在 {0} 人、上限 {1}：在的人不受影响，走了的人要等人数降到 {1} 以下才能再进",
                                                                  "{0} players in the room, cap {1}: nobody is removed, but anyone who leaves can only rejoin once the room drops below {1}"), cur, want));
            else if (want != n && log != null) log(string.Format(L.T("上限改成 {0}", "Cap set to {0}"), want));
            return true;
        }
        string lastBridgeHosting;
        public static bool ApplyDuelCmd(Session s, string cmd, Dictionary<string, string> d, Action<string> log)
        {
            if (cmd == "duellat")
            {
                if (!MpMesh.TestInject)
                {
                    if (log != null) log("duellat ignored (enable --duel-test or " + WireTag.EnvPrefix + "DUEL_TEST=1)");
                    return false;
                }
                string spec;
                d.TryGetValue("spec", out spec);
                MpMesh.SetInject(spec ?? "");
                if (log != null) log("[duel] test latency inject: " + (string.IsNullOrEmpty(spec) ? "cleared" : spec));
                return true;
            }
            var mh = s != null ? s.T as IMpLink : null;
            if (mh == null || mh.Mesh == null)
            {
                if (log != null) log(L.T("对决命令只在多人房间里有效", "Duel commands only work in a multiplayer room"));
                return false;
            }
            string v;
            if (cmd == "duel")
            {
                bool on = d.TryGetValue("on", out v) ? v != "0" : true;
                int cap = -1;
                if (d.TryGetValue("cap", out v)) int.TryParse(v, out cap);
                bool ok = mh.Mesh.DuelCmdOn(on, cap);
                if (ok && on)
                {
                    bool hadAi = s.MpAiActiveCount > 0;
                    s.StopAllMpAi();
                    if (hadAi && log != null) log(L.T("对决模式不支持本地 AI，已移除房间内 AI", "Duel mode does not support local AI; removed room AIs"));
                }
                var sl = s.T as ServerLink;
                if (ok && sl != null && sl.MpMax < mh.Mesh.MpMax) sl.MpMax = mh.Mesh.MpMax;
                if (ok && s.T is BridgeLink && MpCfg.Max < mh.Mesh.MpMax)
                {
                    MpCfg.Max = mh.Mesh.MpMax;
                    var blk = s.T as BridgeLink;
                    int cur = blk != null ? blk.MpCount + 1 : 1;
                    Bridge.SetHosting(true, MpMesh.Hosting(blk != null ? blk.Mesh : null, cur, MpCfg.Max, s.MpTag));
                }
                s.TouchSess();
                return ok;
            }
            if (cmd == "duelset")
            {
                int fa = 0, fb = 0;
                if (d.TryGetValue("fa", out v)) int.TryParse(v, out fa);
                if (d.TryGetValue("fb", out v)) int.TryParse(v, out fb);
                bool ok = mh.Mesh.DuelCmdSet(fa, fb);
                s.TouchSess();
                return ok;
            }
            if (cmd == "duelphase")
            {
                bool live = d.TryGetValue("live", out v) && v == "1";
                bool ok = mh.Mesh.DuelCmdPhase(live);
                s.TouchSess();
                return ok;
            }
            return false;
        }
        void MpTick(DateTime now)
        {
            var mh = T as IMpLink;
            if (mh == null || Role != "host" || MpCfg.Max < 2 || (now - lastMpInfo).TotalSeconds < 2.0) return;
            lastMpInfo = now;
            lock (sendLock) mh.SendMpInfo();
            // 桥接好友页的"人数/上限"以前只在对局状态（mptag）变时才更新，有人进出不变 → 好友看到的人数一直是开房时的 1。
            // 名单广播（2 秒一次）时顺带核对，变了才重发富状态
            var blk = T as BridgeLink;
            if (blk != null)
            {
                string h = MpMesh.Hosting(blk.Mesh, blk.MpCount + 1, MpCfg.Max, MpTag);
                if (h != lastBridgeHosting) { lastBridgeHosting = h; Bridge.SetHosting(true, h); }
            }
        }
        // session.txt 里给游戏的：mp=1 是多人会话，mpid= 我的编号（主机 1，客机等主机给，0 = 还没给），
        // mpn= 房间人数（连主机），mpmax= 上限，mpl= 名单（编号:昵称,…，不含主机）
        internal static bool IsLanOrLoopback(IPAddress a)
        {
            if (a == null) return false;
            if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            if (IPAddress.IsLoopback(a)) return true;
            if (a.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = a.GetAddressBytes();
                if (b[0] == 10) return true;
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
                if (b[0] == 192 && b[1] == 168) return true;
                if (b[0] == 100 && b[1] >= 64 && b[1] < 128) return true;
                if (b[0] == 169 && b[1] == 254) return true;
                return false;
            }
            if (a.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (a.IsIPv6LinkLocal) return true;
                var b = a.GetAddressBytes();
                return (b[0] & 0xfe) == 0xfc;
            }
            return false;
        }
        public string VisibleMpHostAddr()
        {
            if (!(T is Link)) return "";
            var mh = T as IMpLink;
            if (mh == null || mh.Mesh == null) return "";
            if (!(MpJoin || (Role == "host" && MpCfg.Max >= 2))) return "";
            string raw = mh.LocalAddrForHost(mh.Mesh.HostPid);
            if (string.IsNullOrEmpty(raw)) return "";
            var ep = Addr.ParseEp(raw);
            if (ep == null) return "";
            bool typed = enteredPeer != null && ep.Equals(enteredPeer);
            if (Role != "host" && mh.Mesh.IsHostHidden() && !typed) return "";
            if (IsLanOrLoopback(ep.Address) || typed) return raw;
            return "";
        }
        string MpSessionLines()
        {
            var mh = T as IMpLink;
            if (mh == null || mh.Mesh == null) return "";
            var mesh = mh.MpStatsLines();
            int hostPid = mh.Mesh.HostPid;
            string hostAddr = VisibleMpHostAddr();
            string hostExtra = "\nmphost=" + hostPid + (!string.IsNullOrEmpty(hostAddr) ? "\nmphostaddr=" + hostAddr : "");
            string refExtra = mh.Mesh.RefusedWhy != null ? ("\nrefused=" + mh.Mesh.RefusedWhy + "\nrefusedmsg=" + mh.Mesh.RefusedMsg) : "";
            string aiCsv = mh.Mesh.AiPidsCsv();
            string aiExtra = "\nmpai=" + aiCsv;
            if (Role == "host" && MpCfg.Max >= 2)
            {
                var sb = new StringBuilder();
                var players = mh.MpPlayers();
                foreach (var p in players) sb.Append(p.Key).Append(':').Append(p.Value.Replace(",", " ").Replace(":", " ")).Append(',');
                return (MpCfg.Rank ? "\nmprank=1" : "") + "\nmp=1\nmpid=" + mh.Mesh.MyPid + "\nmpn=" + (players.Count + 1) + "\nmpmax=" + MpCfg.Max + "\nmpl=" + sb.ToString().TrimEnd(',') + aiExtra + hostExtra + mesh + mh.Mesh.DuelLines() + refExtra
                       + (FromAiWait ? "\naiwait=1" : "");     // 12-08 AI 对战时开的等人房间转正来的：游戏这间房固定按对决
            }
            if (MpJoin) return (MpCfg.Rank ? "\nmprank=1" : "") + "\nmp=1\nmpid=" + mh.MyPid + "\nmpn=" + mh.MpSeen + "\nmpmax=0\nmpl=" + mh.MpRoster + aiExtra + hostExtra + mesh + mh.Mesh.DuelLines() + refExtra + (MpCfg.JoinWatch ? "\nmpwatch=1" : "");
            return "";
        }

        string PeerDiag
        {
            get
            {
                var sl = T as ServerLink;
                if (sl != null) return sl.PeerDiag;
                var lk = T as Link;
                return lk != null ? NetLog.Ip(lk.Peer) : "";
            }
        }

        // Session 发出的包都走这里：签名 → （测试时的坏网络）→ 传输
        void SendText(string body) { lock (sendLock) sim.Send(Wire.Seal(DzOut(body)), T.Send); }

        // 对战状态包省流（Transport.cs DzCfg / DzIn 的说明）：带上 dzv / dzk（主机再带 dzh），对方会拼、主机开着才编码
        SpecDelta dzOut;
        Func<string, bool, SpecDelta> dzOutHook;
        Action dzResetHook;
        public volatile bool DzActive;      // 给面板：这次连接实际在省流
        public volatile string DzWhy = "";  // lobby.txt dzwhy=：on / peer-old / host-off / host-old（游戏脚本变了就记日志）
        string dzWhy, dzPeer;
        string DzOut(string body)
        {
            if (body == null || body.StartsWith(WireTag.P, StringComparison.Ordinal) || body.IndexOf("seq=", StringComparison.Ordinal) < 0) return body;
            bool host = Role == "host";
            var ps = T.PeerStr ?? "";
            if (ps != dzPeer) { if (dzPeer != null) Wire.DzForget(); dzPeer = ps; }      // 换了对手：等它的完整包再说
            var full = body + "dzv=1\ndzk=" + Wire.DzKey + "\n" + (host ? "dzh=" + (DzCfg.On ? "1" : "0") + "\n" : "");
            bool on = Wire.PeerDz && (host ? DzCfg.On : Wire.PeerDzHost == 1);
            // 日志：开 / 关变了记一行（为什么没开：对方旧版 / 主机关了 / 主机旧版）
            var why = on ? "on" : !Wire.PeerDz ? (host ? "peer-old" : "host-old") : host ? "host-off" : Wire.PeerDzHost == 0 ? "host-off" : "host-old";
            // 不进面板状态行（会挤掉"XXX 加入了你的房间"这类提示，test_ai_room_lan 抓到的）：报给 lobby.txt dzwhy=，游戏脚本记进 mp_probe.log；
            // 局域网 / 输入 IP 另记 net_conn.log
            if (why != dzWhy)
            {
                dzWhy = why;
                DzWhy = why;
                NetLog.W("联机省流：" + why);
            }
            DzActive = on;
            if (Wire.DzReset) { Wire.DzReset = false; dzOut = null; if (dzOutHook != null) dzOutHook("", false); }      // 对方联机程序重启：从全量重来
            if (!on) { dzOut = null; if (dzOutHook != null) dzOutHook("", false); return full; }
            if (dzOutHook != null) dzOut = dzOutHook("", true);
            if (dzOut == null) dzOut = new SpecDelta();
            var enc = dzOut.Encode(full, 1, DzCfg.Now());
            return enc.IndexOf("dz=1\n", StringComparison.Ordinal) >= 0 ? enc + "dzk=" + Wire.DzKey + "\n" : enc;
        }

        // 主机下场时转给选手的包：收的那位会拼（它自己的包带 dzv=1）、主机开着才省流。key = 这一路的发送方编号
        readonly Dictionary<string, SpecDelta> relayDz = new Dictionary<string, SpecDelta>();
        volatile bool relayDzFirst, relayDzSecond;
        // 换人（主机下场 / 回来、补第二位、第二位顶上、打完换人）：新来的那位可能是旧版、也没有拼包的底 → 先发完整包，等他的包到了再算
        void RelayDzReset() { lock (sendLock) { relayDz.Clear(); relayDzFirst = relayDzSecond = false; if (dzResetHook != null) dzResetHook(); } }
        string RelayDz(string full, string key, bool peerDz)
        {
            var body = full + "dzv=1\ndzk=" + key + "\ndzh=" + (DzCfg.On ? "1" : "0") + "\n";     // 主机会拼（dzv）、主机的设置（dzh）：选手给主机发的包照样省流
            SpecDelta e;
            bool ok = DzCfg.On && peerDz;
            if (dzOutHook != null) e = dzOutHook(key, ok);
            else if (!ok) { relayDz.Remove(key); return body; }
            else if (!relayDz.TryGetValue(key, out e)) relayDz[key] = e = new SpecDelta();
            if (e == null) return body;
            var enc = e.Encode(body, 1, DzCfg.Now());
            return enc.IndexOf("dz=1\n", StringComparison.Ordinal) >= 0 ? enc + "dzk=" + key + "\n" : enc;
        }

        // 主机：一个状态包加上来源（h = 主机自己，c = 对手）签名后发给每个观战者；没有观战者不做
        // 主机和本地 AI 对打、同时开着等人的房间：AI 会话的两路包（主机 = h、AI = c）交给等人房间的观战者
        public volatile Session SpecRelay;
        // 这个会话是"AI 对战时等人的房间"：房间列表里多一行"观战 AI 对战"（局域网广播第 7 段 / 服务器 REG 第 14 段）
        public volatile bool AiWaiting;
        public volatile bool FromAiWait;      // 12-08 AI 对战时开的新版等人房间（全互连、对决）：转正后 session.txt 带 aiwait=1
        public void ForwardSpecFrom(string body, string src) { ForwardSpec(body, src); }

        readonly PeerTable fallbackPeers = new PeerTable();
        PeerTable Peers { get { var h = T as IPeerTableHost; return h != null ? h.Peers : fallbackPeers; } }

        // 每一路（h = 主机 / c = 对手）一个省流编码器（SpecDelta，存进 PeerTable）
        void ForwardSpec(string body, string src)
        {
            var relay = SpecRelay;
            if (relay != null && relay != this) { relay.ForwardSpecFrom(body, src); return; }
            var ss = T as ISpecSink;
            if (ss == null || ss.SpecCount == 0) return;
            lock (sendLock)
            {
                // 主机关了联机省流，或者有观战者是旧版（握手 / WATCH 没带 dz）：都发完整包（去掉旧的 src= 再加）；切回来时编码器从全量重来
                if (!DzCfg.On || !ss.SpecDzAll)
                {
                    Peers.ResetSpecStreamDz(src);
                    var sb = new StringBuilder();
                    foreach (var raw in body.Split('\n'))
                    {
                        var line = raw.TrimEnd('\r');
                        if (line.Length == 0 || line.StartsWith("src=")) continue;
                        sb.Append(line).Append('\n');
                    }
                    ss.SendSpecs(Wire.Seal(sb.Append("src=").Append(src).Append('\n').ToString()));
                    return;
                }
                ss.SendSpecs(Wire.Seal(Peers.EncodeSpecStreamDz(src, body, ss.SpecCount, DzCfg.Now()) + "src=" + src + "\n"));
            }
        }
        int QPos { get { var ss = T as ISpecSink; return ss != null && Role == "spec" && !SpecCfg.NoQueue ? ss.QPos : 0; } }
        int QLen
        {
            get
            {
                var q = T as IQueueHost;
                if (Role == "host") return q != null ? q.QueueOrder().Count : 0;
                var ss = T as ISpecSink;
                return ss != null ? ss.QLen : 0;
            }
        }
        public int Spectators
        {
            get
            {
                var ss = T as ISpecSink;
                return ss != null ? ss.SpecCount : 0;
            }
        }

        // 排队。主机：对手掉线 FillAfter 秒、有人排队 → 队首上场；游戏打完一场按房间规矩发 rotate → 对手下场排队尾、队首上场。
        // 换角色的 4NROLE 每 0.5 秒重发，直到对方照新角色发包（上场的发状态包 / 下场的发 spec=1 握手），最多 RoleRetry 秒
        public const double FillAfter = 4.0, RoleRetry = 6.0;
        volatile string wantRole;                   // 观战者 / 客机：主机让换成的角色（Run 线程里换）
        volatile bool wantMatchHost;
        public volatile bool MatchHost;
        public volatile string RoomRulesStr;
        DateTime lastHostSpecKeepalive;
        object roleTo, roleTo2;                     // 主机：正在通知上场的 / 下场的（IP 端点或 桥接连接句柄）
        DateTime roleAt, roleSentAt, lastQ;
        public volatile string QueueMsg = "";       // 给面板：最近一次换人
        long rxAtPromote;

        // ---- 主机下场：两位选手经主机互相转发，主机自己观战（游戏收到 src=h 第一位 / src=c 第二位）。
        // 转发给对面选手时序号改成主机自己的（两边看到的序号一直往上走），房间规矩字段换成主机的（两位都是客机，按"主机"的规矩打）。
        // 可靠事件（聊天 / 回合结果）不转：对局流程靠状态包里的 mt= / dead= / quit= 就能走
        public volatile bool RelayOn;
        volatile string relayReq;           // "down" / "up"：面板的"我也下场" / "我回来打"，Run 线程里做
        long secondRx, relaySeq = 100000;
        // ---- M4：解说房两位选手互相直连（局域网 / 输入 IP）。房主每 2 秒发一次介绍，丢包也能补上。
        string specIntroToken = "";
        DateTime specIntroAt = DateTime.MinValue;
        IPEndPoint specIntroP1, specIntroP2;
        void MeshIntroTick(DateTime now)
        {
            var lk = T as Link;
            if (lk == null || !HostSpecCfg.On || Role != "host" || !RelayOn) return;
            var p1 = lk.Peer;
            var p2 = lk.Peer2;
            if (p1 == null || p2 == null) return;
            if (specIntroP1 == null || specIntroP2 == null || !specIntroP1.Equals(p1) || !specIntroP2.Equals(p2) || specIntroToken.Length == 0)
            {
                specIntroP1 = p1;
                specIntroP2 = p2;
                specIntroToken = Guid.NewGuid().ToString("N").Substring(0, 10);
                specIntroAt = DateTime.MinValue;
            }
            if ((now - specIntroAt).TotalSeconds < 2.0) return;
            specIntroAt = now;
            lk.SendMeshIntro(p1, p2, specIntroToken, true);      // 第一位选手是对局主机
            lk.SendMeshIntro(p2, p1, specIntroToken, false);
        }
        readonly Dictionary<string, string> hostRules = new Dictionary<string, string>();
        static readonly string[] RuleKeys = { "bar", "bo", "dm", "ab", "ctr", "bal", "medok", "npos", "std", "cs", "gcd", "dgc", "sycd", "stg", "swk", "cfgh", "ult0", "sp0", "resm", "ultx", "acc", "accn", "accban", "wpnban", "edgeban", "tl", "dif", "rdyto" };

        public string FormatRoomRules()
        {
            var sb = new StringBuilder();
            lock (hostRules)
            {
                for (int i = 0; i < RuleKeys.Length; i++)
                {
                    var k = RuleKeys[i];
                    string v;
                    if (!hostRules.TryGetValue(k, out v))
                    {
                        // 主机没发过 / 旧版主机缺的键：按排位默认（和客户端 NET.RK_RULES、服务器 RULES / ROOM_RULES 同一份，改一起改）
                        switch (k)
                        {
                            case "bar": v = "2"; break;
                            case "bo": v = "3"; break;
                            case "dm": v = "20"; break;
                            case "ctr": case "npos": case "gcd": case "sycd": case "stg": v = "1"; break;
                            case "bal": case "std": v = "1"; break;
                            case "medok": case "dgc": case "cs": case "cfgh": case "ab": v = "0"; break;
                            case "ult0": case "resm": v = "0"; break;
                            case "sp0": case "accn": v = "3"; break;
                            case "ultx": v = "200"; break;
                            case "acc": v = "2"; break;
                            case "tl": v = "180"; break;
                            case "dif": v = "3"; break;
                            case "rdyto": v = "10"; break;
                            case "accban": v = "BreakRegen,HealthResistance,MagicWeapon,SwitchEndure"; break;
                            case "wpnban": v = "-"; break;
                            case "edgeban": v = "KuYeSiZhuChuan,CuiXinPiPa,CaoOuSiXian,JianKeZhaoJiLing"; break;
                            case "swk": if (!hostRules.TryGetValue("bal", out v)) v = "0"; break;     // 11-16 主机旧版没发 swk=：按它的武器平衡（旧版跟着 bal 走）
                            default: v = "0"; break;
                        }
                    }
                    if (i > 0) sb.Append(';');
                    sb.Append(k).Append('=').Append(v);
                }
            }
            return sb.ToString();
        }

        void SendRoomRulesAndRoles(object p2)
        {
            var rh = T as IRelayHost;
            var rulesPkt = Wire.Seal(WireTag.P + "RULES\n" + FormatRoomRules() + "\n");
            lock (sendLock)
            {
                T.Send(Wire.Seal(WireTag.P + "ROLE\nrole=client\nmatchhost=1\n"));
                T.Send(rulesPkt);
                if (rh != null && p2 != null)
                {
                    rh.SendSecond(Wire.Seal(WireTag.P + "ROLE\nrole=client\nmatchhost=0\n"));
                    rh.SendSecond(rulesPkt);
                }
            }
        }

        void HandlePeerEvent(PeerRow sender, string data)
        {
            if (string.IsNullOrEmpty(data) || Role != "host") return;
            if (data.StartsWith("chat "))
            {
                string senderNick = (sender != null && !string.IsNullOrEmpty(sender.Nick)) ? sender.Nick : "选手";
                string text = data.Substring(5);
                BroadcastChat(senderNick, text);
                return;
            }
            if (data.StartsWith("cfgreq"))
            {
                if (Rel != null && Rel.HasLocalIn) Rel.DeliverLocal(data);
                return;
            }
            if (RelayOn && sender != null)
            {
                if (sender == Peers.PeerRow && Peers.SecondRow != null && Peers.SecondRow.Rel != null)
                {
                    Peers.SecondRow.Rel.Send(data);
                }
                else if (sender == Peers.SecondRow && Peers.PeerRow != null && Peers.PeerRow.Rel != null)
                {
                    Peers.PeerRow.Rel.Send(data);
                }
            }
        }

        void EnsurePeerRel(PeerRow row)
        {
            if (row == null || row.Handle == null || row.Rel != null) return;
            var lk = T as Link;
            if (lk != null && row.Handle is IPEndPoint)
            {
                var ep = (IPEndPoint)row.Handle;
                row.Rel = new RelChannel(b => { try { var bytes = Wire.Seal(b); lk.Udp.Send(bytes, bytes.Length, ep); } catch (Exception) { } });
                row.Rel.OnDeliver = ev => HandlePeerEvent(row, ev);
                return;
            }
            var sb = T as BridgeLink;
            if (sb != null && row.Handle is uint)
            {
                var h = (uint)row.Handle;
                row.Rel = new RelChannel(b => Bridge.SendTo(h, Wire.Seal(b), 1));
                row.Rel.OnDeliver = ev => HandlePeerEvent(row, ev);
                return;
            }
        }

        public void BroadcastChat(string nick, string text, int exceptPid = 0, int fromPid = 0)
        {
            // 对决控制消息（新版 1v1 借房内聊天的可靠通道）：房主在这里盖上发送人的真编号（@duel@<编号>:），
            // 游戏按编号认房主 / 本人；别人自己写的 @duel@ 一律丢（冒充）
            if (text != null && text.StartsWith("@duel@", StringComparison.Ordinal)) return;
            if (text != null && text.StartsWith("@duel:", StringComparison.Ordinal))
            {
                int who = fromPid > 0 ? fromPid : exceptPid;
                if (who <= 0) return;
                text = "@duel@" + who + ":" + text.Substring(6);
            }
            string msg = "chatn " + nick + "|" + text;
            if (Peers.PeerRow != null && Peers.PeerRow.Rel != null)
                Peers.PeerRow.Rel.Send(msg);
            else if (Rel != null)
                Rel.Send(msg);
            if (Peers.SecondRow != null)
            {
                if (Peers.SecondRow.Rel == null) EnsurePeerRel(Peers.SecondRow);
                if (Peers.SecondRow.Rel != null) Peers.SecondRow.Rel.Send(msg);
            }
            var specs = Peers.SpecRows;
            if (specs != null)
            {
                for (int i = 0; i < specs.Count; i++)
                {
                    var sp = specs[i];
                    if (sp != null)
                    {
                        if (sp.Rel == null) EnsurePeerRel(sp);
                        if (sp.Rel != null) sp.Rel.Send(msg);
                    }
                }
            }
            if (Rel != null && Rel.HasLocalIn)
                Rel.DeliverLocal(msg);
            // M3 多人房间：房主把聊天转给每位玩家（每对一条可靠通道，直连 + 中转双发，接收端按事件去重）
            var mlk = T as IMpLink;
            if (mlk != null && mlk.Mesh != null && Role == "host")
                mlk.Mesh.HostRelAll(msg, exceptPid);
        }

        public bool HostDown() { if (Role != "host" || !(T is IRelayHost)) return false; relayReq = "down"; return true; }
        public bool HostUp() { if (Role != "host" || !RelayOn) return false; relayReq = "up"; return true; }

        void RelayForward(string body, bool fromFirst)
        {
            var rh = T as IRelayHost;
            if (rh == null) return;
            var side = fromFirst ? "h" : "c";
            ForwardSpec(body, side);
            // 普通"主机下场"：转发给对面时序号换成主机自己的（relaySeq 从 100000 往上）。
            // 换人后新选手的 seq 从头数，照原样转过去对面会看到序号倒退（联机程序把 100 以内倒退当旧包丢掉，
            // 游戏脚本把大幅倒退当对方重启）。只有解说模式（两位选手之间还有一条直连，两份包同一个 seq 要去重）
            // 和全互连（M3）才保留原 seq；M4 之前无条件保留是个回归， 修。
            var lkSeq = T as Link;
            bool keepSeq = HostSpecCfg.On || (lkSeq != null && lkSeq.SpecMeshUp);
            var strip = new StringBuilder();
            foreach (var raw in body.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length == 0 || line.StartsWith("src=")) continue;
                if (!keepSeq && line.StartsWith("seq=")) continue;      // 下面统一追加主机自己的序号
                strip.Append(line).Append('\n');
            }
            var plain = strip.ToString();
            T.Out.Push(plain + "src=" + side + "\n");        // 主机自己的游戏：观战
            var sb = new StringBuilder();
            foreach (var raw in plain.Split('\n'))
            {
                if (raw.Length == 0) continue;
                int eq = raw.IndexOf('=');
                var k = eq > 0 ? raw.Substring(0, eq) : raw;
                if (k == "dzv" || k == "dzk" || k == "dzh") continue;     // 转发的不带原发送方的省流标记（转出去的是完整包）
                string hv;
                lock (hostRules) if (hostRules.TryGetValue(k, out hv)) { sb.Append(k).Append('=').Append(hv).Append('\n'); continue; }
                sb.Append(raw).Append('\n');
            }
            // 解说模式 / 直连在用时保留原 seq（见上）；普通主机下场换成主机自己的序号流
            if (!keepSeq) sb.Append("seq=").Append(System.Threading.Interlocked.Increment(ref relaySeq)).Append('\n');
            // （移植 0.33 分支）普通"主机下场"两位都是客机，以前谁都不开局：给第一位带 rly=h，它代主机开局 / 判回合；第二位 rly=c。
            // 解说模式不带：那边 4NROLE matchhost=1 已经让第一位当对局主机，且两位之间有直连、直连的包没有 rly
            if (!HostSpecCfg.On) sb.Append("rly=").Append(fromFirst ? "c" : "h").Append('\n');
            // 这位选手会不会拼省流包（看他自己发来的包），转给对面那位时按对面那位的
            bool dzv = body.IndexOf("\ndzv=1", StringComparison.Ordinal) >= 0 || body.StartsWith("dzv=1", StringComparison.Ordinal);
            Peers.SetFighterDz(fromFirst, dzv);
            if (fromFirst) relayDzFirst = dzv; else relayDzSecond = dzv;
            lock (sendLock)
            {
                var b = Wire.Seal(RelayDz(sb.ToString(), Wire.DzKey + (fromFirst ? "a" : "b"), Peers.GetFighterDz(!fromFirst)));
                if (fromFirst) rh.SendSecond(b); else T.Send(b);
            }
        }

        void RelayTick(DateTime now)
        {
            var rh = T as IRelayHost;
            var q = T as IQueueHost;
            if (rh == null || q == null) return;
            if (HostSpecCfg.On && Role == "host")
            {
                MeshIntroTick(now);
                rh.NoOut = true;
                if (!RelayOn)
                {
                    if (!q.HasPeer)
                    {
                        QueueMsg = L.T("等待选手加入", "Waiting for players to join");
                    }
                    else if (q.CanPromote)
                    {
                        var p2 = rh.PromoteSecond();
                        if (p2 != null)
                        {
                            RelayOn = true;
                            RelayDzReset();
                            roleTo = p2; roleTo2 = null; roleAt = now; roleSentAt = DateTime.MinValue; rxAtPromote = RxSeen + secondRx;
                            QueueMsg = L.T("两位选手就位，比赛开始", "Two players ready, match starts");
                            SendRoomRulesAndRoles(p2);
                        }
                    }
                    else
                    {
                        QueueMsg = L.T("等待第二位选手", "Waiting for second player");
                        if ((now - lastHostSpecKeepalive).TotalSeconds >= 0.5)
                        {
                            lastHostSpecKeepalive = now;
                            lock (sendLock)
                            {
                                T.Send(Wire.Seal("v=2\nseq=" + System.Threading.Interlocked.Increment(ref relaySeq) + "\nwait=1\n"));
                            }
                        }
                    }
                    return;
                }
                if (roleTo == null && (!rh.HasSecond || rh.SinceFromSecond > FillAfter))
                {
                    var p2 = q.CanPromote ? rh.PromoteSecond() : null;
                    RelayDzReset();
                    if (p2 != null)
                    {
                        roleTo = p2; roleAt = now; roleSentAt = DateTime.MinValue; rxAtPromote = RxSeen + secondRx;
                        QueueMsg = L.T("第二位走了，队首补上", "Second player left; next in queue");
                        SendRoomRulesAndRoles(p2);
                    }
                    else
                    {
                        RelayOn = false;
                        QueueMsg = L.T("第二位走了，等第二位选手", "Second player left; waiting for second player");
                    }
                    return;
                }
                if (roleTo == null && (!q.HasPeer || q.SinceFromPeer > FillAfter))
                {
                    if (rh.HasSecond)
                    {
                        rh.SecondToPeer();
                        RelayDzReset();
                        var p2 = q.CanPromote ? rh.PromoteSecond() : null;
                        if (p2 != null)
                        {
                            roleTo = p2; roleAt = now; roleSentAt = DateTime.MinValue; rxAtPromote = RxSeen + secondRx;
                            QueueMsg = L.T("第一位走了，第二位接任，队首补上", "First player left; second takes over, next in queue");
                            SendRoomRulesAndRoles(p2);
                        }
                        else
                        {
                            RelayOn = false;
                            QueueMsg = L.T("第一位走了，等第二位选手", "First player left; waiting for second player");
                        }
                    }
                    return;
                }
                return;
            }
            var req = relayReq;
            relayReq = null;
            if (req == "down" && !RelayOn)
            {
                if (!q.HasPeer || !q.CanPromote) { QueueMsg = L.T("需有对手与候场者方可退场", "Need an opponent and someone waiting"); return; }
                var p2 = rh.PromoteSecond();
                if (p2 == null) return;
                rh.NoOut = true;
                RelayOn = true;
                RelayDzReset();
                roleTo = p2; roleTo2 = null; roleAt = now; roleSentAt = DateTime.MinValue; rxAtPromote = RxSeen + secondRx;
                QueueMsg = L.T("主机下场，两位对打", "Host stepped down; two players fight");
                if (diag) NetLog.W("主机下场：两位选手经主机转发");
                return;
            }
            if (req == "up" && RelayOn)
            {
                var old = rh.DemoteSecond();
                rh.NoOut = false;
                RelayOn = false;
                RelayDzReset();
                roleTo = null; roleTo2 = old; roleAt = now; roleSentAt = DateTime.MinValue;
                QueueMsg = L.T("主机回来打", "Host is back");
                if (diag) NetLog.W("主机回来打：第二位选手下场");
                return;
            }
            if (!RelayOn) return;
            // 第二位走了：有人排队就补，没人就结束转发（主机回来跟第一位打）
            if (roleTo == null && (!rh.HasSecond || rh.SinceFromSecond > FillAfter))
            {
                var p2 = q.CanPromote ? rh.PromoteSecond() : null;
                RelayDzReset();
                if (p2 != null) { roleTo = p2; roleAt = now; roleSentAt = DateTime.MinValue; rxAtPromote = RxSeen + secondRx; QueueMsg = L.T("第二位走了，队首补上", "Second player left; next in queue"); }
                else { rh.NoOut = false; RelayOn = false; QueueMsg = L.T("第二位走了，主机回来打", "Second player left; host is back"); }
                return;
            }
            // 第一位走了、没人补：第二位改当第一位，主机回来跟他打
            if (roleTo == null && (!q.HasPeer || q.SinceFromPeer > FillAfter) && !q.CanPromote && rh.HasSecond)
            {
                rh.SecondToPeer();
                RelayDzReset();
                rh.NoOut = false;
                RelayOn = false;
                QueueMsg = L.T("第一位走了，主机回来跟第二位打", "First player left; host plays the second");
            }
        }

        // 打完换人：只记下请求，由 Run 线程的 QueueTick 做（和"对手走了补位"在同一个线程，不会两边同时换）
        volatile string rotateWhy, rotateWho;
        public bool Rotate(string why, string who)
        {
            rotateWho = who;
            return Rotate(why);
        }
        public bool Rotate(string why)
        {
            var lk = T as IQueueHost;
            if (lk == null || Role != "host") return false;
            if (!lk.CanPromote) { QueueMsg = L.T("无人候场，不轮换", "Nobody is waiting"); return false; }
            rotateWhy = why ?? "";
            return true;
        }

        void DoRotate(IQueueHost lk, string why)
        {
            if (!lk.CanPromote) { QueueMsg = L.T("无人候场，不轮换", "Nobody is waiting"); return; }
            var who = rotateWho;
            rotateWho = null;
            var rh = T as IRelayHost;
            object old, head;
            if (HostSpecCfg.On && Role == "host" && RelayOn && rh != null)
            {
                if (who == "c")
                {
                    old = rh.DemoteSecond();
                    head = rh.PromoteSecond();
                }
                else
                {
                    old = lk.DemotePeer();
                    rh.SecondToPeer();
                    head = rh.PromoteSecond();
                }
                RelayDzReset();
                roleTo2 = old;
                roleTo = head;
                roleAt = DateTime.UtcNow;
                roleSentAt = DateTime.MinValue;
                rxAtPromote = RxSeen + secondRx;
                QueueMsg = L.T("打完换人（", "Rotated (") + why + "）";
                if (diag) NetLog.W("排队：打完换人（" + why + "）");
                SendRoomRulesAndRoles(head);
                return;
            }
            if (RelayOn && rh != null && who == "c") { old = rh.DemoteSecond(); head = rh.PromoteSecond(); }     // 第二位输了
            else { old = lk.DemotePeer(); head = lk.PromoteHead(); }
            RelayDzReset();
            roleTo2 = old;
            roleTo = head;
            roleAt = DateTime.UtcNow;
            roleSentAt = DateTime.MinValue;
            rxAtPromote = RxSeen + secondRx;
            QueueMsg = L.T("打完换人（", "Rotated (") + why + "）";
            if (diag) NetLog.W("排队：打完换人（" + why + "）");
        }

        // 对手自己下去观战（面板"我下去观战"）：本机换成观战者、发观战握手，主机见到就让下一位上场
        public bool StepDown()
        {
            if (Role != "client" || !(T is ISpecSink)) return false;
            SpecCfg.NoQueue = true;     // 自己下去 = 观战开关切成"只观战"，想再打自己切回"排队"（房主换人 / 补位不碰这个开关）
            wantRole = "spec";
            return true;
        }

        List<IPAddress> bcastCache;
        DateTime bcastAt = DateTime.MinValue;
    }
}
