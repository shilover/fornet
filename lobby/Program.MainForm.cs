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

    partial class MainForm : Form
    {
        readonly string dir;
        readonly bool doBackup, bg;
        readonly Cfg cfg;
        Session session;
        Session aiSession;    // 本地 AI：AI 那一头的 Session（net\ai\ ，127.0.0.1 连 session）
        ILocalAi ai;
        // AI 对战时同时开着的真房间（文件在 net\wait\，真人连进来后转正成 session）；waitMode = 它的连接方式
        Session waitSes;
        string waitMode = "";
        // 排位的等人房间：账号还没登记好 / 服务器没开排位时先不开，等就绪了 Tick 里自动再开（见 StartWait / RankWaitReady）
        bool waitRankPending;
        DateTime waitRankAt = DateTime.MinValue;
        readonly CheckBox aiRoomBox = new CheckBox();
        readonly ComboBox aiRoomModeBox = new ComboBox();
        readonly Discovery disc = new Discovery();
        // 自己刚关掉的房：列表是 2–3 秒前问的，里面还有它，"快速开始"会去进一间已经没了的房
        string myOldRoom = ""; DateTime myOldRoomAt = DateTime.MinValue;
        const double OldRoomSec = 30;

        // 端口：房间发现也在听 DiscoveryPort，房间再用它，别人发来的包会被发现那边收走（列表里看得到、连不上）
        void SetPort(int p)
        {
            if (p == Session.DiscoveryPort)
            {
                Warn(L.T("端口 " + p + " 用来发现局域网房间，不能拿来开房，请换一个（比如 " + (p + 1) + "）", "Port " + p + " is used to find LAN rooms and can't host one; pick another (such as " + (p + 1) + ")"));
                return;
            }
            cfg.Port = p; cfg.Save();
        }
        readonly LobbyList lobbyList = new LobbyList();
        readonly CfgFetch cfgFetch = new CfgFetch();     // 数值表从大厅服务器拉（0.34 起只在面板点了"获取"才拉）
        readonly OnlinePresence online = new OnlinePresence();     // 12-21 在线模式（经服务器显示附近也开着的人；自己一个线程）
        IRankedClient rank;     // 排位（排位）：密钥、上报、排行榜（Ranked.cs）；F4c-1 基底只认接口，没编排位时是 NoRanked（RankedApi.cs）
        IRankedClient Rank
        {
            get
            {
                if (rank == null) { rank = RankedSupport.Make(dir); rank.Log = m => { lastLog = DateTime.Now.ToString("HH:mm:ss ") + m; }; }
                return rank;
            }
        }

        // 面板 / 窗口里列出的连接方式：大厅服务器没开排位时不列"排位"；
        // 还在问的时候（-1）只有正选着它才列，免得一开窗口标签闪一下
        string[] ShownModes
        {
            get
            {
                int sup = Rank.Support;
                // 排位列不列只看两件事：玩家装没装这个玩法（Modes.All 里有没有 ranked，没装 / 没启用就不在）
                // 和当前大厅服务器开没开这个玩法（Rank.Support）。桥接扩展包装没装只影响 bridge 方式，跟排位无关。
                // 已经选着 ranked 的照样列（刚开游戏、服务器支持还没问到时别把玩家的选择改掉存盘），建房 / 加入时再提示
                // 安全模式（本地）：只剩局域网 / 本地 AI（下线标志 X3 删了）
                bool ai = LocalAiSupport.Has;     // 11-13 拆干净：本地 AI 由游戏适配编进来；没有就不列这种方式（面板跟着 modes= 藏标签）
                if (cfg.Safe) return Array.FindAll(Modes.All, x => x == "lan" || (x == "ai" && ai));
                var all = Array.FindAll(Modes.All, x => x != "bridge" && (x != "ai" || ai));     // 0.34 评审：面板没有桥接平台标签了（好友在"最近"页），lobby.txt modes= 也不列，免得 End 键切进去
                // 0.34：排位默认直连，不要求桥接平台（没装桥接扩展包也照样能进排位）
                if (sup == 1 || (sup == -1 && Mode == "ranked")) return all;
                return Array.FindAll(all, x => x != "ranked");
            }
        }
        int shownSupport = -2;     // 上次按哪个 Support / 桥接平台有没有填的下拉框（变了重填）
        int ShownKey { get { return Rank.Support * 2 + (cfg.Safe ? 16 : 0); } }
        // "同时开房等真人"能选的方式：联机程序有的（Modes.Rooms，已去掉 ai / 没装的排位）里，只列面板现在列出来的
        // （排位要这台大厅服务器开了 --ranked 才列）。正选着的那个即使现在列不出来也留着（排位还在探测），开房时再提示
        string[] AiRoomModes
        {
            get
            {
                var shown = ShownModes;
                var list = Array.FindAll(Modes.Rooms, m => Array.IndexOf(shown, m) >= 0 || m == cfg.AiRoomMode);
                return list.Length > 0 ? list : Modes.Rooms;
            }
        }
        readonly TextBox nameBox = new TextBox(), ipBox = new TextBox(), portBox = new TextBox(), srvBox = new TextBox(), secretBox = new TextBox();
        readonly ListBox roomList = new ListBox();
        readonly Label status = new Label(), logLabel = new Label(), roleBig = new Label(), roleSub = new Label();
        readonly Label lblName = new Label(), lblIp = new Label(), lblJoin = new Label(), lblRooms = new Label(), lblHelp = new Label();
        readonly Label lblMode = new Label(), lblPort = new Label(), lblSecret = new Label();
        readonly TextBox ipsBox = new TextBox();
        readonly ComboBox langBox = new ComboBox(), modeBox = new ComboBox(), aiBox = new ComboBox();
        readonly CheckBox upnpBox = new CheckBox();
        Button hostBtn, joinBtn, stopBtn;
        readonly HashSet<string> myIps = new HashSet<string>();
        readonly List<string[]> cands = new List<string[]>();
        // 房间列表里没满的房间：target → 主机认不认观战。"只观战"开着时点这些房间 = 观战，不认的不加入
        readonly Dictionary<string, bool> roomWatch = new Dictionary<string, bool>();     // 可加入目标 {类型, 显示名, target}
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer(), cmdTimer = new System.Windows.Forms.Timer();
        string lastLog = "", lastErr = "", lastCmd = null, lastPipeCmd = null, ack = "";
        volatile bool cmdFileDirty = true;     // cmd.txt 被改过（FileSystemWatcher）；没有管道时照旧每次读
        DateTime lastErrAt = DateTime.MinValue, noGameSince = DateTime.MinValue;
        bool loadingMode;

        public MainForm(string dir, bool doBackup, string autoJoin, bool bg)
        {
            this.dir = dir;
            this.doBackup = doBackup;
            this.bg = bg;
            cfg = new Cfg(dir);      // 0.34 富状态 / 好友列表开关在 Cfg 构造里交给桥接 DLL
            L.Save(dir);      // 第一次按系统语言选好后也写下来，游戏端读到的和窗口一致
            Font = new Font("Microsoft YaHei UI", 9f);
            ClientSize = new Size(600, 640);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            int y = 14;
            lblName.SetBounds(14, y + 3, 130, 20); Add(lblName);
            nameBox.SetBounds(150, y, 200, 24); nameBox.Text = cfg.Name; Controls.Add(nameBox);
            nameBox.Leave += delegate { cfg.Name = nameBox.Text.Trim(); cfg.Save(); };
            // v0.22.0 联机密码（可选）：两边填同一个，每个包带 HMAC-SHA256 签名；空 = 不签名（同旧版）
            lblSecret.SetBounds(356, y + 3, 40, 20); Add(lblSecret);
            secretBox.SetBounds(398, y, 82, 24); secretBox.UseSystemPasswordChar = true; secretBox.Text = cfg.Secret; Controls.Add(secretBox);
            secretBox.Leave += delegate { cfg.Secret = secretBox.Text.Trim(); cfg.Save(); };
            // 右上角：语言切换（立即生效并写 net\lang.txt，游戏里的屏幕提示跟着切）
            langBox.DropDownStyle = ComboBoxStyle.DropDownList;
            langBox.Items.AddRange(new object[] { "中文", "English" });
            langBox.SetBounds(486, y, 100, 24);
            langBox.SelectedIndex = L.En ? 1 : 0;
            langBox.SelectedIndexChanged += delegate { L.En = langBox.SelectedIndex == 1; L.Save(dir); ApplyLang(); };
            Add(langBox);
            y += 34;
            // 连接方式（net-ui）：平台好友 / 局域网 / 广域网 / 虚拟局域网；游戏内联机面板改的也是这个
            lblMode.SetBounds(14, y + 3, 130, 20); Add(lblMode);
            modeBox.DropDownStyle = ComboBoxStyle.DropDownList;
            modeBox.SetBounds(150, y, 250, 24);
            modeBox.SelectedIndexChanged += delegate { if (!loadingMode) SetMode(ShownModes[Math.Max(0, modeBox.SelectedIndex)]); };
            Add(modeBox);
            lblPort.SetBounds(410, y + 3, 40, 20); Add(lblPort);
            portBox.SetBounds(450, y, 56, 24); portBox.Text = cfg.Port.ToString(); Controls.Add(portBox);
            portBox.Leave += delegate
            {
                int p;
                if (int.TryParse(portBox.Text.Trim(), out p) && p > 0 && p < 65536) SetPort(p);
                portBox.Text = cfg.Port.ToString();
            };
            upnpBox.SetBounds(514, y + 1, 80, 24); upnpBox.Checked = cfg.Upnp; Add(upnpBox);
            upnpBox.CheckedChanged += delegate { cfg.Upnp = upnpBox.Checked; cfg.Save(); };
            // 服务器大厅：端口 / UPnP 的位置换成大厅服务器地址（Tick 里按方式切换显示）
            srvBox.SetBounds(450, y, 136, 24); srvBox.Text = cfg.Server; srvBox.Visible = false; Controls.Add(srvBox);
            // 本地 AI：端口 / UPnP 的位置换成难度
            aiBox.DropDownStyle = ComboBoxStyle.DropDownList;
            aiBox.SetBounds(450, y, 136, 24); aiBox.Visible = false; Add(aiBox);
            aiBox.SelectedIndexChanged += delegate
            {
                if (loadingMode || aiBox.SelectedIndex < 0) return;
                cfg.AiLevel = aiBox.SelectedIndex; cfg.Save();
                if (ai != null) ai.Level = cfg.AiLevel;
            };
            srvBox.Leave += delegate { cfg.Server = srvBox.Text.Trim(); cfg.Save(); };
            y += 34;
            lblIp.SetBounds(14, y, 130, 20); Add(lblIp);
            ipsBox.SetBounds(150, y, 430, 66);
            ipsBox.ReadOnly = true; ipsBox.Multiline = true; ipsBox.ScrollBars = ScrollBars.Vertical; ipsBox.WordWrap = false;
            ipsBox.BorderStyle = BorderStyle.None; ipsBox.TabStop = false;
            Add(ipsBox);
            y += 74;
            hostBtn = new Button { Left = 14, Top = y, Width = 180, Height = 30 };
            hostBtn.Click += delegate { StartSession("host", null); };
            Add(hostBtn);
            // 本地 AI：同时开房等真人（开关）+ 开房方式；AI 对战中也能开关、换方式
            aiRoomBox.SetBounds(206, y + 4, 150, 24); aiRoomBox.Checked = cfg.AiRoom; Add(aiRoomBox);
            aiRoomBox.CheckedChanged += delegate { if (!loadingMode) SetAiRoom(aiRoomBox.Checked); };
            aiRoomModeBox.DropDownStyle = ComboBoxStyle.DropDownList;
            aiRoomModeBox.SetBounds(360, y + 3, 226, 24); Add(aiRoomModeBox);
            aiRoomModeBox.SelectedIndexChanged += delegate
            {
                var ms = AiRoomModes;
                if (!loadingMode && aiRoomModeBox.SelectedIndex >= 0 && aiRoomModeBox.SelectedIndex < ms.Length)
                    SetAiRoomMode(ms[aiRoomModeBox.SelectedIndex]);
            };
            y += 44;
            lblJoin.SetBounds(14, y + 3, 130, 20); Add(lblJoin);
            ipBox.SetBounds(150, y, 200, 24); Controls.Add(ipBox);
            joinBtn = new Button { Left = 360, Top = y - 2, Width = 90, Height = 28 };
            joinBtn.Click += delegate { Join(ipBox.Text); };
            Add(joinBtn);
            y += 38;
            lblRooms.SetBounds(14, y, 570, 20); Add(lblRooms);
            y += 22;
            roomList.SetBounds(14, y, 570, 110);
            roomList.DoubleClick += delegate
            {
                int i = roomList.SelectedIndex;
                if (i >= 0 && i < cands.Count && cands[i][0] == "nohost") Warn(L.T("对方尚未创建房间", "They are not hosting yet"));
                else if (i >= 0 && i < cands.Count && (cands[i][0] == "watch" || cands[i][0] == "watchf")) Spectate(cands[i][2]);
                else if (i >= 0 && i < cands.Count) { ipBox.Text = cands[i][2]; Join(cands[i][2]); }
            };
            Controls.Add(roomList);
            y += 120;
            status.SetBounds(14, y, 370, 120);
            Add(status);
            // 右侧大字：当前身份
            roleBig.SetBounds(390, y, 196, 54);
            roleBig.Font = new Font("Microsoft YaHei UI", 26f, FontStyle.Bold);
            roleBig.TextAlign = ContentAlignment.MiddleCenter;
            Add(roleBig);
            roleSub.SetBounds(390, y + 56, 196, 44);
            roleSub.Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
            roleSub.TextAlign = ContentAlignment.TopCenter;
            Add(roleSub);
            y += 124;
            stopBtn = new Button { Left = 14, Top = y, Width = 90, Height = 28 };
            stopBtn.Click += delegate { StopSession(); };
            Add(stopBtn);
            logLabel.SetBounds(116, y + 5, 470, 22);
            logLabel.ForeColor = Color.DimGray;
            logLabel.AutoEllipsis = true;
            Add(logLabel);
            y += 38;
            lblHelp.SetBounds(14, y, 570, 54); lblHelp.ForeColor = Color.DimGray; Add(lblHelp);
            ApplyLang();

            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork) myIps.Add(ua.Address.ToString());
            }
            catch (Exception) { }
            WriteNone();
            // 启动时 cmd.txt 里留着的旧命令不执行（上次游戏留下的）
            var old = Kv.Read(CmdPath);
            string oid;
            if (old != null && old.TryGetValue("id", out oid)) lastCmd = oid;
            if (Modes.IsBridge(cfg.Mode) || (cfg.BridgeFriends && !cfg.Hide && !cfg.Safe)) Bridge.Init();     // 0.34 评审：开了"显示 " + Bridge.Svc + " 好友"也要 Init，不然"最近"页没好友
            timer.Interval = 500;
            timer.Tick += delegate { Tick(); };
            timer.Start();
            var gpw = GamePipe.For(dir);
            if (gpw != null) gpw.CmdFileChanged = () => { cmdFileDirty = true; };
            cmdTimer.Interval = 100;
            cmdTimer.Tick += delegate { CheckWait(); CheckBack(); PollCmd(); };
            cmdTimer.Start();
            FormClosing += (s, e) =>
            {
                // 后台模式（游戏带起的）被游戏内面板"打开电脑上的联机窗口"显示出来后，点 × 只藏起窗口。
                // 2026-11-05 19:56 内测：点 × 整个联机程序退出，游戏那边管道断开、4 分多钟没有联机程序，直到手动重启
                if (bg && !quitting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
                quitting = true;          // 关闭过程中 Tick 再进 AutoExit 时不要再 Quit
                timer.Stop(); cmdTimer.Stop(); StopSession(); disc.Close(); lobbyList.Close(); cfgFetch.Close(); online.Close(); Bridge.Shutdown();
                WriteLobby(false);
            };
            Shown += delegate { ActiveControl = hostBtn; };
            if (autoJoin != null) Shown += delegate { ipBox.Text = autoJoin; Join(autoJoin); };   // 测试用：--gui-join IP
            Tick();
        }

        void Add(Control c) { Controls.Add(c); }
        string CmdPath { get { return Path.Combine(dir, "cmd.txt"); } }
        string Mode { get { return cfg.Mode; } }

        // 固定文字按当前语言重设；会变的文字（状态、身份、房间列表）由 Tick 每次按语言生成
        void ApplyLang()
        {
            Text = GameInfo.Title;     // F5：游戏名由适配给
            lblName.Text = L.T("昵称", "Nickname");
            lblSecret.Text = L.T("密码", "Pass");
            lblMode.Text = L.T("连接方式", "Connect via");
            lblPort.Text = L.T("端口", "Port");
            upnpBox.Text = "UPnP";
            loadingMode = true;
            modeBox.Items.Clear();
            var shown = ShownModes;
            shownSupport = ShownKey;
            foreach (var m in shown) modeBox.Items.Add(Modes.Name(m));
            modeBox.SelectedIndex = Array.IndexOf(shown, Mode);
            aiBox.Items.Clear();
            for (int i = 0; i < LocalAiSupport.LevelCount; i++) aiBox.Items.Add(L.T("难度：", "Level: ") + LocalAiSupport.LevelName(i));
            if (cfg.AiLevel < aiBox.Items.Count) aiBox.SelectedIndex = cfg.AiLevel;     // F5：没编进本地 AI 时列表是空的
            aiRoomBox.Text = L.T("同时开房等真人", "Also host a room");
            aiRoomBox.Checked = cfg.AiRoom;
            aiRoomModeBox.Items.Clear();
            var arm = AiRoomModes;
            foreach (var m in arm) aiRoomModeBox.Items.Add(L.T("开房：", "Room: ") + Modes.Name(m));
            aiRoomModeBox.SelectedIndex = Array.IndexOf(arm, cfg.AiRoomMode);
            loadingMode = false;
            lblIp.Text = L.T("你的地址（发给朋友）", "Your address (send it)");
            hostBtn.Text = Mode == "ai" ? L.T("开始 AI 对战", "Start AI battle") : L.T("创建房间（当主机）", "Create room (host)");
            joinBtn.Text = L.T("加入", "Join");
            lblRooms.Text = L.T("可加入（双击加入）", "Joinable (double-click to join)");
            stopBtn.Text = L.T("断开", "Disconnect");
            lblHelp.Text = L.T("游戏里按 Home 打开联机面板（建房 / 加入 / 换连接方式），不用切出来。连上后对手自动出现；两边都按 F1 准备，开始对战。\n主机可以先在场地中心按 F2 存场地。第一次运行 Windows 防火墙会询问，请允许。",
                               "In game, press Home for the online panel (host / join / connection) without leaving the game. The opponent appears once connected; both press F1 to fight.\nHost: press F2 at the arena center to save it. Allow the firewall prompt on first run.");
            if (IsHandleCreated) Tick();
        }

        void WriteNone()
        {
            GamePipe.Out(Path.Combine(dir, "session.txt"), "role=none\nconnected=0\npeer=\nt=" + Kv.F(Link.UnixNow(), "0.0") + "\n");
        }

        // 出错：窗口开着就弹框，同时记下来给游戏内面板显示
        // 问题 A：面板命令通道（cmd.txt）的同意兜底。Lua 的 CONSENT.gate 是第一道，这里是程序层第二道：
        // 没同意过就不开房 / 不加入 / 不观战（测试工具、改过的脚本、旧配置都绕不过）。键和 Lua CONSENT.MODE_KEY 一样；
        // 本地 AI 不发数据不问（AI 等人房间在 StartWait 另有一道）；--consent-all 时全放行。
        bool ConsentGate(string cmd, Dictionary<string, string> d, bool mp = false)     // mp：多人房另要 consent_mp（11-14，房里所有人都能看到你的 IP）
        {
            if (Consent.All) return true;
            string v, m = Mode, mk;
            if (m == "ai") return true;

            Consent.Refresh();     // 面板刚点完同意就发命令：别用最多 2 秒前读的那份
            mk = Modes.IsBridge(m) ? "bridge_match" : m;
            var keys = new List<string> { "play", mk };
            string target = d.TryGetValue("target", out v) ? v : "";
            if ((cmd == "join" || cmd == "spectate") && target.StartsWith("bridge:")) keys[1] = "bridge_match";
            if (cmd == "join" && d.TryGetValue("bridge", out v) && v == "1") keys.Add("bridge_match");
            if (cmd == "host" && d.TryGetValue("bridge", out v) && v == "1") keys[1] = "bridge_match";     // 开房（好友可见）走桥接，不用当前方式那一项
            if (cmd == "host" && cfg.BridgeRoom) keys.Add("bridge_match");
            bool isMp = mp || (cmd == "join" && d.TryGetValue("mp", out v) && v == "1");
            if (isMp) keys.Add("mp");
            else if ((cmd == "host" || cmd == "join" || cmd == "spectate") && Consent.ModOn("spec")) keys.Add("spec");     // 11-14：观战 mod 的项（观众收到对局数据）
            foreach (var k in keys)
                if (!Consent.Has(k))
                {
                    Warn(L.T("此操作需先同意条款：", "This needs your consent first (the panel asks): ") + k);
                    try { NetLog.W("同意兜底：拒绝 " + cmd + "（缺 consent_" + k + "）"); } catch (Exception) { }
                    return false;
                }
            return true;
        }

        // 从房间列表 / 好友页点进多人房走的是 join 命令，ConsentGate 那时还不知道是多人房；认出是多人房后再补查 consent_mp
        bool MpJoinConsent()
        {
            if (Consent.All || Consent.Has("mp")) return true;
            Warn(L.T("此操作需先同意条款：", "This needs your consent first (the panel asks): ") + "mp");
            try { NetLog.W("同意兜底：拒绝 join 多人房（缺 consent_mp）"); } catch (Exception) { }
            return false;
        }

        void DuelCmd(string cmd, Dictionary<string, string> d)
        {
            Session.ApplyDuelCmd(session, cmd, d, m => Warn(m));
        }

        void Warn(string msg)
        {
            lastErr = msg;
            lastErrAt = DateTime.UtcNow;
            lastLog = DateTime.Now.ToString("HH:mm:ss ") + msg;
            if (Visible) MessageBox.Show(this, msg, L.T("联机", "LAN Battle"));
        }

        void SetMode(string m)
        {
            m = Modes.Valid(m);
            if (m == "ranked" && Rank.Support == 0) { Warn(L.T("此大厅服务器未开启" + GameInfo.RankedLongZh, "This lobby server has no ranked mode")); ApplyLang(); return; }
            // 0.34：排位默认直连，不再要求桥接平台（作废；"对局走 " + Bridge.Svc是房间设置）     //
            if (session != null && m != Mode) { Warn(L.T("联机中无法切换连接方式，请先断开", "Disconnect before changing the connection")); ApplyLang(); return; }
            cfg.Mode = m;
            cfg.Save();
            lastErr = "";
            if (Modes.IsBridge(m) && !Bridge.Init()) lastErr = Bridge.Error;
            ApplyLang();
            Tick();
        }

        // remember = false：不记进"最近连接"（testsake_join.py 让游戏连本机假主机时带 remember=0，
        // 不然 127.0.0.1:27115 / 27117 这种测试地址会一直留在用户面板的"加入 最近"里）
        // 0.34 "最近"页里点平台好友（没有平台好友标签页了）：临时切到桥接平台方式，会话结束后 Tick 切回；返回 false = 切不了
        bool AutoBridge(string text)
        {
            if (!text.StartsWith("bridge:") || Mode == "bridge" || Mode == "ai") return true;
            if (session != null) { Warn(L.T("联机中无法切换连接方式，请先断开", "Disconnect before changing the connection")); return false; }
            var from = Mode;
            SetMode("bridge");
            if (Mode != "bridge") return false;
            autoBridgeFrom = from;
            return true;
        }

        void Join(string text, bool remember = true)
        {
            text = (text ?? "").Trim();
            if (Mode == "ai") { StartSession("host", null); return; }     // 本地 AI 没有"加入"，一律当开始
            if (!AutoBridge(text)) return;
            if (!EnsureRoomPolicy(text)) return;
            // "只观战"开着时点房间列表里没满的房间：以观战者身份进去；主机不认观战（或排位）就不加入、提示
            bool canWatch;
            bool play = nextJoinPlay; nextJoinPlay = false;     // 12-21 在线模式邀请：按上场进，不管"只观战"设置
            if (play) { }
            else if (SpecCfg.NoQueue && IsMpTarget(text)) nextMpWatch = true;     // 新版房间：照常加入，进去后当"只看不上场"
            else if (SpecCfg.NoQueue && roomWatch.TryGetValue(text, out canWatch))
            {
                if (canWatch && Mode != "ranked") { Spectate(text); return; }
                Warn(L.T("此房间不支持观战，未能加入（如需参战，请将进入方式改为「参战」）",
                         "Watch-only is on and this room can't be watched, so you didn't join (switch \"When watching\" back to queue to play)"));
                return;
            }
            if (text.Length == 0)
            {
                Warn(Mode == "bridge" ? L.T("请选择已创建房间的好友，或填写房主的桥接 ID", "Pick a friend who is hosting, or enter the host's bridge ID")
                     : Modes.IsServer(Mode) ? L.T("请选择房间，或填写房间号", "Pick a room, or enter the room code")
                     : L.T("请填写房主 IP", "Enter the host IP first"));
                return;
            }
            // 服务器大厅里填的是 IP / 域名（带 . 或 :）= 输入 IP 直连（原来的广域网）
            if (Modes.IsServer(Mode) && (text.IndexOf('.') >= 0 || text.IndexOf(':') >= 0) && !text.StartsWith("room:"))
            {
                // 排位要经服务器（服务器靠会话认两边是谁），不能 IP 直连
                if (Mode == "ranked") { Warn(L.T(GameInfo.RankedZh + "只能从房间列表 / 房间号加入，不能 IP 直连", "Ranked rooms are joined from the list or by room code, not by IP")); return; }
                var dep = Addr.ParseDirect(text, cfg.Port);     // IPv4 / IPv6 都认
                if (dep == null) { Warn(L.T("地址无法识别：", "Can't resolve this address: ") + text); return; }
                if (StartSession("client", dep, 0) && remember) cfg.Remember(Mode, Addr.Fmt(dep));
                return;
            }
            if (Modes.IsServer(Mode))
            {
                // 房间号（6 位）或列表里的 room:<房间号>[@<所在服务器 IP:端口>]（别的服务器互通过来的房间，要去那台加入）；
                // 房间是临时的，不记进最近列表
                var room = text.StartsWith("room:") ? text.Substring(5) : text;
                int at = room.IndexOf('@');
                var code = at >= 0 ? room.Substring(0, at) : room;
                if (code.Length < 4 || code.Length > 16 || code.IndexOfAny(new[] { ' ', '|', ':', '.' }) >= 0
                    || (at >= 0 && LobbyServer.Resolve(room.Substring(at + 1)) == null)) { Warn(L.T("房间号无效：", "Not a room code: ") + text); return; }
                if (roomMp.ContainsKey(text) || roomMp.ContainsKey(code.Trim().ToUpperInvariant()) || roomMp.ContainsKey("room:" + code.Trim().ToUpperInvariant()))
                { if (!MpJoinConsent()) return; nextMpJoin = true; }
                StartSession("client", null, 0, room);
                return;
            }
            if (Mode == "bridge")
            {
                ulong id = Addr.BridgeId(text);
                if (id == 0) { Warn(L.T("桥接 ID 无效：", "Not a valid bridge ID: ") + text); return; }
                if (roomMp.ContainsKey(text) || roomMp.ContainsKey("bridge:" + id) || roomMp.ContainsKey(id.ToString()))
                { if (!MpJoinConsent()) return; nextMpJoin = true; }
                StartSession("client", null, id);     // 0.34 评审：不记 recent_steam=（明文平台账号 ID落盘）
                return;
            }
            if (roomMp.ContainsKey(text)) { if (!MpJoinConsent()) return; nextMpJoin = true; }
            var ep = Addr.ParseDirect(text, Session.GamePort);
            if (ep == null) { Warn(L.T("地址无法识别：", "Can't resolve this address: ") + text); return; }
            if (StartSession("client", ep, 0) && remember) cfg.Remember(Mode, ep.Port == Session.GamePort ? ep.Address.ToString() : ep.ToString());
        }

        // 对手自己下去观战：局域网 / IP / 桥接平台在会话里换角色；服务器大厅的客机要换成观战连接（WatchLink），重开会话
        void ToSpec()
        {
            var s = session;
            if (s == null || s.Role != "client") return;
            if (s.StepDown()) return;
            var sl = s.T as ServerLink;
            if (sl != null && sl.RoomId.Length > 0) { var room = sl.RoomId; nextDown = true; StartSession("spec", null, 0, room); }
        }

        // 观战：局域网 / 服务器大厅里输入 IP，连主机当观战者（主机要是局域网开的房，服务器大厅的主机还不支持）
        void Spectate(string text)
        {
            text = (text ?? "").Trim();
            if (Mode == "ranked" || Mode == "ai") { Warn(L.T("当前连接方式不支持观战", "Spectating is not available in this mode")); return; }
            if (!EnsureRoomPolicy(text)) return;
            // 新版房间（多人 / 对决，全互连）：观战 = 加入房间 + 只看不上场；状态包由选手 / 转发机直接发来，不经大厅服务器转发（旧的 WatchLink 只留给旧版 1v1）
            if (IsMpTarget(text)) { nextMpWatch = true; Join(text.StartsWith("watch:") ? "room:" + text.Substring(6) : text); return; }
            if (!AutoBridge(text)) return;
            if (Modes.IsBridge(Mode))
            {
                // 平台好友（桥接平台:<平台账号 ID>）：连主机当观战者
                ulong owner = Addr.BridgeId(text);
                if (owner == 0) { Warn(L.T("未找到房主：", "Can't find the host: ") + text); return; }
                StartSession("spec", null, owner);
                return;
            }
            // 服务器大厅房间列表里的 watch:<房间号>[@服务器]，或直接填房间号
            if (Modes.IsServer(Mode) && (text.StartsWith("watch:") || text.StartsWith("room:") || (text.IndexOf('.') < 0 && text.IndexOf(':') < 0)))
            {
                var room = text.StartsWith("watch:") ? text.Substring(6) : text.StartsWith("room:") ? text.Substring(5) : text;
                if (room.Length < 4) { Warn(L.T("房间号无效：", "Not a room code: ") + text); return; }
                StartSession("spec", null, 0, room);
                return;
            }
            var ep = Addr.ParseDirect(text, Modes.IsServer(Mode) ? cfg.Port : Session.GamePort);
            if (ep == null) { Warn(L.T("地址无法识别：", "Can't resolve this address: ") + text); return; }
            StartSession("spec", ep, 0);
        }

        bool StartSession(string role, IPEndPoint peer) { return StartSession(role, peer, 0, null); }
        bool StartSession(string role, IPEndPoint peer, ulong bridgeHost) { return StartSession(role, peer, bridgeHost, null); }

        string nextToken;       // 下一次服务器大厅客机会话 JOIN 带的上场口令
        bool nextDown;          // 下一次服务器大厅观战会话是"刚下场的"

        int nextMpMax;          // 多人混战：下一次开的会话是多人房间（人数）/ 按多人加入；开完就清，之后普通开房 / 加入还是 1v1
        bool nextMpJoin;
        bool nextMpRank;      // 下一次开的多人房间是排位房（mphost rk=1）
        bool nextMpWatch;     // 下一次加入是"观战"（Spectate / 只观战点新版房间）
        bool nextJoinPlay;    // 12-21 下一次加入按上场（在线模式的邀请：mpjoin play=1）

        // 房间列表 / 好友页里这一项是新版房间（多人 / 对决）：列表、房间号、watch: / room: 几种写法都认
        bool IsMpTarget(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            if (roomMp.ContainsKey(text)) return true;
            var t = text.StartsWith("watch:") ? text.Substring(6) : text.StartsWith("room:") ? text.Substring(5) : text;
            int at = t.IndexOf('@');
            var code = (at >= 0 ? t.Substring(0, at) : t).Trim().ToUpperInvariant();
            return roomMp.ContainsKey(code) || roomMp.ContainsKey("room:" + code);
        }

        bool EnsureRoomPolicy(string text)
        {
            if (!Modes.IsServer(Mode) || string.IsNullOrEmpty(text)) return true;
            var room = text.StartsWith("watch:") ? text.Substring(6) : text.StartsWith("room:") ? text.Substring(5) : text;
            int at = room.IndexOf('@');
            var code = (at >= 0 ? room.Substring(0, at) : room).Trim().ToUpperInvariant();
            if (code.IndexOfAny(new[] { '.', ':', ' ', '|' }) >= 0 || code.Length < 4 || code.Length > 16) return true;
            var source = at >= 0 ? room.Substring(at + 1).Trim() : cfg.Server.Trim();
            string cachedSource;
            if (roomBridge.ContainsKey(code) && roomPolicySource.TryGetValue(code, out cachedSource)
                && string.Equals(source, cachedSource, StringComparison.OrdinalIgnoreCase)) return true;
            var row = LobbyList.Lookup(source, code);
            if (row == null)
            {
                Warn(L.T("未查到房间连接方式，请刷新房间列表后重试", "Room connection policy unavailable; refresh the room list and retry"));
                return false;
            }
            if (at < 0 && row.Length > 4 && row[4].Trim().Length > 0)
            {
                Warn(L.T("此为互通房间，请使用完整房间号加入：", "Linked room: join using the full room code: ") + code + "@" + row[4].Trim());
                return false;
            }
            if (row.Length > 5 && row[5] == "1" && !cfg.RankClassic)     // 手输房间号：老版本开的两人排位房，协议不同进不去，直说（以前一直重试直连）
            {
                Warn(L.T("房主版本过低，无法加入此排位房", "The host runs an older version; this ranked room can't be joined"));
                return false;
            }
            roomPolicySource[code] = source;
            roomMp.Remove(code);
            roomMp.Remove("room:" + code);
            roomMp.Remove(text);
            roomBridge[code] = row.Length > 10 && row[10].Trim() == "1";
            roomFallback[code] = row.Length > 10 && row[10].Trim() == "2";
            roomFbPid[code] = ParseHostPidTag(row.Length > 11 ? row[11] : "");
            bool mp;
            ParseMpCandTag(row.Length > 11 ? row[11] : "", out mp);
            if (mp) { roomMp[code] = true; roomMp[text] = true; }
            if (row.Length > 5 && row[5] == "2") roomRank[code] = true; else roomRank.Remove(code);
            return true;
        }

        bool StartSession(string role, IPEndPoint peer, ulong bridgeHost, string room)
        {
            // 临时切到桥接方式（AutoBridge：好友页开房 / 加入好友）后马上开会话：StopSession 里的 Tick 看到"没会话 + 临时切过"会立刻切回去，
            // 新会话就按原来的方式开了（以前从"最近"页加入好友也是这样）。这次先收起切回标记，开完再放回
            // StopSession 会 Tick / 重刷当前大厅列表；先保存目标服务器刚查询到的策略。
            bool targetBridge = IsBridgeRoom(room);
            bool targetFallback = IsFallbackRoom(room);
            int targetHostPid = FallbackHostPidOf(room);
            var keepAuto = autoBridgeFrom;
            autoBridgeFrom = null;
            StopSession();
            autoBridgeFrom = keepAuto;
            MpCfg.Max = role == "host" ? nextMpMax : 0;
            MpCfg.Join = role == "client" && nextMpJoin;
            MpCfg.JoinWatch = MpCfg.Join && nextMpWatch;
            MpCfg.Rank = Mode == "server" && (role == "host" ? MpCfg.Max >= 2 && nextMpRank : MpCfg.Join && IsRankRoom(room));
            nextMpRank = false;
            nextMpMax = 0;
            nextMpJoin = false;
            nextMpWatch = false;
            cfg.Name = nameBox.Text.Trim();
            cfg.Secret = secretBox.Text.Trim();
            cfg.Save();
            lastErr = "";
            try
            {
                ITransport t = null;
                ServerLink sl = null;
                IRoomLink rl = null;      // 经大厅服务器开房 / 加入的（服务器大厅 sl，或排位 BridgeRoomLink）
                // 0.34（最终方案 3）：服务器大厅 / 排位的房间默认 UDP 直连（不中转）；房主开了"对局走 " + Bridge.Svc的房经桥接平台连（BridgeRoomLink），
                // 客机按房间列表第 11 列判断对方的房是不是桥接平台房（roomBridge）。观战不走桥接平台房
                // 三档：主机按自己的设置（一直桥接：旧版 BridgeRoomLink / 新版 ServerLink + Mesh；桥接扩展包没装时退回直连）；
                // 客机一律按主机的（房间列表第 11 列：1 = 一直桥接、2 = 直连失败时走桥接），自己的设置不管
                bool bridgeUsable = Modes.ShowBridge && Bridge.Available;
                // 新版房保留 ServerLink / IMpLink，入房由 Mesh 的 JoinBridge 承接；旧版 1v1 / 排位仍用 BridgeRoomLink。
                bool mpAlwaysBridge = Modes.IsServer(Mode) && !Program.RankUdp
                    && (role == "host" ? MpCfg.Max >= 2 && cfg.BridgeRoom : MpCfg.Join && targetBridge);
                bool bridgeRoom = Modes.IsServer(Mode) && role != "spec" && !Program.RankUdp
                              && !mpAlwaysBridge && (role == "host" ? cfg.BridgeRoom && bridgeUsable : targetBridge);
                if (role == "host" && Modes.IsServer(Mode) && cfg.BridgeRoom && !bridgeUsable && !mpAlwaysBridge)
                    NetLog.W("房间设置是\"一直桥接\"，但桥接扩展包没装 / 没启用：这间房只走直连");
                // 安全模式：只许局域网 / 本地 AI
                if (cfg.Safe && Mode != "lan" && Mode != "ai") { Warn(SafeMsg()); return false; }
                // 0.34 评审：从"最近"页 / 手输房间号进桥接平台房时 Lua 不知道它是桥接平台房、没问过 steam_match——这里兜底：自己没开"对局走 " + Bridge.Svc就不进
                if ((bridgeRoom || mpAlwaysBridge) && role == "client" && (!bridgeUsable || !(Consent.All || Consent.Has("bridge_match"))))     // 看能不能、同意没，不看自己的设置
                {
                    Warn(!bridgeUsable ? L.T("此房间仅支持桥接，本机没有可用的桥接，请选择其他房间", "This room is bridge-only and no bridge is available on your side; pick another room")
                                       : L.T("此房间始终经桥接对局，请先同意桥接条款", "The host set this room to always use the bridge: agree to the bridge first (the panel asks)"));
                    return false;
                }
                if (bridgeRoom)
                {
                    // 大厅服务器只管登记 / 介绍 /（排位）记分，不打洞、不中转；对局数据全走 BridgeLink
                    int at = room != null ? room.IndexOf('@') : -1;
                    if (at >= 0) room = room.Substring(0, at);       // 排位房间不推给别的服务器，一般不会有 @
                    var srv = LobbyServer.Resolve(cfg.Server);
                    if (srv == null)
                    {
                        Warn(cfg.Server.Length == 0 ? L.T("请先在设置中填写大厅服务器地址", "Set the lobby server first")
                                                    : L.T("大厅服务器地址无法识别：", "Can't resolve the lobby server: ") + cfg.Server);
                        return false;
                    }
                    if (!Bridge.Init()) { Warn(L.T("对局走桥接：", "Play over bridge: ") + Bridge.Error); return false; }
                    var rk = new BridgeRoomLink(srv, role == "host" ? null : room, cfg.Name, Path.Combine(dir, "state_remote.txt"));
                    rk.ServerName = cfg.Server;
                    rk.Ranked = Mode == "ranked";
                    rk.RankPid = Mode == "ranked" ? Rank.Pid : "";
                    t = rk;
                    rl = rk;
                }
                else if (Modes.IsBridge(Mode))
                {
                    if (!Bridge.Init()) { Warn(Bridge.Error); return false; }
                    t = new BridgeLink(role == "host" ? 0 : bridgeHost, Path.Combine(dir, "state_remote.txt"));
                }
                else if (role == "spec" && room != null && Modes.IsServer(Mode))
                {
                    // 服务器大厅的房间：观战者只和大厅服务器说话，主机的两路包由服务器转来
                    int at = room.IndexOf('@');
                    var srv = LobbyServer.Resolve(at >= 0 ? room.Substring(at + 1) : cfg.Server);
                    if (at >= 0) room = room.Substring(0, at);
                    if (srv == null) { Warn(L.T("大厅服务器地址无法识别：", "Can't resolve the lobby server: ") + cfg.Server); return false; }
                    t = new WatchLink(srv, room, Path.Combine(dir, "state_remote.txt")) { Down = nextDown };
                    nextDown = false;
                }
                else if (Modes.IsServer(Mode) && !((role == "client" || role == "spec") && peer != null))     // 客机输入 IP 直连 = 普通 UDP（下面 t = null）
                {
                    // 客机加入别的服务器的房间（room = 房间号@那台服务器）：去那台 JOIN、打洞、中转
                    int at = room != null ? room.IndexOf('@') : -1;
                    var srv = LobbyServer.Resolve(at >= 0 ? room.Substring(at + 1) : cfg.Server);
                    if (at >= 0) room = room.Substring(0, at);
                    if (srv == null)
                    {
                        Warn(cfg.Server.Length == 0 ? L.T("请先在设置中填写大厅服务器地址（可自行架设）", "Set or host a lobby server first")
                                                    : L.T("大厅服务器地址无法识别：", "Can't resolve the lobby server: ") + cfg.Server);
                        return false;
                    }
                    // 客机端口随机：打洞靠服务器告诉对方地址。主机监听设置里的端口（默认 27015）：朋友可以"输入 IP 直连"，
                    // 开了端口转发 / UPnP 时服务器连不上也能玩（原来的广域网）
                    t = sl = new ServerLink(srv, role == "host" ? null : room, role == "host" ? cfg.Port : 0, cfg.Name,
                                            Path.Combine(dir, "state_remote.txt"), Program.SimNoDirect);
                    sl.AllowRelay = false;      // 0.34 对局不经服务器中转（cfg.Relay 只留着兼容旧配置，不再用）
                    sl.BridgeUpOn = cfg.BridgeUp;
                    sl.BridgeUpMs = cfg.BridgeUpMs;
                    if (MpCfg.Max >= 2) { sl.MpTag = currentMpTag; }
                    sl.ServerName = at >= 0 ? "" : cfg.Server;     // 互通过来的房间去的是别的服务器，只显示 IP
                    if (role == "client") { sl.JoinToken = nextToken; nextToken = null; }
                    if (MpCfg.Rank) sl.RankPid = Rank.Pid;
                    else if (Mode == "server" && MpCfg.Join && RankWhy().Length == 0) sl.RankOffer = Rank.Pid;     // 手输房间号进来、服务器说这是排位房：账号能用就自动带上再进
                    if (Mode == "ranked") sl.RankPid = Rank.Pid;     // 0.34 排位默认直连就走这里（作废）
                    // 直连失败时走桥接：主机按自己的设置（1 档）；客机按房间（列表第 11 列 = 2）。都要桥在、同意过 bridge_match 才把桥接 ID 交给服务器
                    if (Modes.IsServer(Mode) && !(Mode == "ranked" && Program.RankUdp) && role != "spec" && peer == null)     // 服务器大厅和排位都算（同"一直桥接"的判断）
                    {
                        bool agreed = Consent.All || Consent.Has("bridge_match");
                        sl.MpAlwaysBridge = mpAlwaysBridge;
                        if (role == "client") { sl.FallbackRoom = mpAlwaysBridge || targetFallback; sl.FallbackHostPid = targetHostPid; }
                        bool want = mpAlwaysBridge || (role == "host" ? cfg.BridgeMode == 1 : sl.FallbackRoom);
                        if (want && bridgeUsable && agreed && Bridge.Init() && Bridge.MyId != 0) sl.FallbackMyId = Bridge.MyId;
                        if (mpAlwaysBridge && sl.FallbackMyId == 0)
                        {
                            sl.Close();
                            Warn(L.T("此房间始终经桥接对局：桥接未就绪或尚未同意条款，未连接", "Always-bridge room: the bridge is not ready or consent is missing; not connected"));
                            return false;
                        }
                        if (want) NetLog.W("" + (role == "host" ? "主机" : "客机") + (mpAlwaysBridge ? "：新版房一直桥接 " : "：直连失败时走桥接 ") + (sl.FallbackMyId != 0 ? "准备好了" : "用不了（" + (!bridgeUsable ? "没有桥接扩展包" : !agreed ? "没同意桥接" : "桥没就绪") + "），只走直连"));
                    }
                    rl = sl;
                }
                if (Mode == "ai") return StartAi();
                int port = Modes.IsServer(Mode) ? cfg.Port : Program.LanPort;
                var ses = new Session(role, Mode, t, peer, port, cfg.Name, dir, doBackup, cfg.Secret);
                if (role == "host" && MpCfg.Max >= 2)
                {
                    currentMpTag = Session.UpdateTagState(currentMpTag, "idle");
                    ses.SyncMpTag(currentMpTag);
                    if (sl != null) sl.MpTag = currentMpTag;
                }
                else if (MpCfg.Rank && sl != null) sl.MpTag = Session.BuildMpTag("ranked", "0", "idle", null);     // 以后接任房主时挂出去的标签
                if (Mode == "server" && (MpCfg.Max >= 2 || MpCfg.Join)) ses.Stats = Rank.Stats;     // 多人排位房：本机放的招由插件统计（MpCfg.Rank 时才喂）
                if (rl != null && Mode == "ranked")
                {
                    ses.RankPid = Rank.Pid;
                    ses.Stats = Rank.Stats;
                    var rs = Rank.Stats;
                    rl.PeerPacket = d => { string r; if (d.TryGetValue("res", out r)) rs.Peer(r); };     // 对方报我的招打没打中
                }
                if (rl != null) rl.MapOf = () => ses.LocalMap;
                session = ses;
                session.Log = m => { lastLog = DateTime.Now.ToString("HH:mm:ss ") + m; };
                session.Start();
                if (Mode == "server" && role == "host" && cfg.Upnp) Upnp.MapAsync(port);     // 排位走桥接平台，用不着开端口
            }
            catch (SocketException ex)
            {
                session = null;
                WriteNone();
                if (!Modes.IsBridge(Mode) && Mode != "ai") NetLog.W("开会话失败（" + role + "，" + Mode + "）：开不了端口 " + ex.Message);
                Warn(L.T("端口开启失败：", "Can't open the port: ") + ex.Message
                     + L.T("（可能被另一个游戏或联机程序占用）", " (Is another game, online helper or the ghost test still running?)"));
                return false;
            }
            catch (Exception ex)
            {
                session = null;
                WriteNone();
                Warn(ex.Message);
                return false;
            }
            Tick();
            return true;
        }

        // 本地 AI 对战：游戏这边当主机（随机端口，不广播、不签名），AI 当客机从 127.0.0.1 连进来，包走真的 Session / 可靠通道；
        // LocalAi 在 net\ai\ 里读你的包、写它的包。在 StartSession 的 try 里调（开不了端口照常报错）
        // backFrom： 真人离开后重开 AI 时，离开的人的昵称（AI 的包带上，模组提示"XXX 已离开房间，AI 对战已重新开始"）
        bool StartAi(string backFrom = null)
        {
            if (!LocalAiSupport.Has) throw new Exception(L.T("当前版本不含本地 AI", "This build has no local AI (it comes with the game adapter)"));
            var aiDir = Path.Combine(dir, "ai");
            Directory.CreateDirectory(aiDir);
            GamePipe.StartVirtual(aiDir);       // AI 和它的 Session 在同一个进程里：内存交接，不写 net\ai\ 的文件（要在建 Session 之前）
            foreach (var f in new[] { "state_local.txt", "state_remote.txt", "session.txt", "rel_in.txt", "rel_out.txt" })
                try { File.Delete(Path.Combine(aiDir, f)); } catch (Exception) { }
            var host = new Session("host", "ai", null, null, 0, cfg.Name, dir, doBackup, null);
            session = host;
            // "对端锁定为 127.0.0.1:…" 对 AI 没意义，还会盖掉"XXX 已离开房间，AI 对战已重新开始"
            var locked = L.T("对端锁定为 ", "Peer locked: ");
            session.Log = m => { if (!m.StartsWith(locked)) lastLog = DateTime.Now.ToString("HH:mm:ss ") + m; };
            session.Start();
            try
            {
                aiSession = new Session("client", "ai", null, new IPEndPoint(IPAddress.Loopback, host.T.LocalPort), 0,
                                        L.T("AI 对手", "AI opponent"), aiDir, false, null).Start();
            }
            catch (Exception) { StopSession(); throw; }     // 主机那头已经开了，别留着
            ai = LocalAiSupport.Impl.Create(aiDir, cfg.AiLevel, cfg.AiLoad, backFrom);     // F5：AI 本身在游戏适配里
            // 重开时 AI 开局那几行（读招式表、"AI：武器 / 影之武装 …"）同样会盖掉"XXX 已离开房间"：
            // 在 AI 说别的话（喝药、被打倒…）之前，这几种不进 msg
            bool quiet = backFrom != null;
            var setup = LocalAiSupport.SetupLogPrefixes();
            ai.Log = m =>
            {
                if (quiet && Array.Exists(setup, p => m.StartsWith(p))) return;
                quiet = false;
                lastLog = DateTime.Now.ToString("HH:mm:ss ") + m;
            };
            ai.Start();
            lastLog = DateTime.Now.ToString("HH:mm:ss ") + (backFrom != null ? backFrom + L.T(" 已离开房间，AI 对战已重新开始", " left the room; AI battle restarted")
                      : L.T("AI 对手已就位：按 F1 准备后开战", "AI opponent ready: press F1 to fight (the AI is always ready)"));
            if (cfg.AiRoom && waitSes == null) StartWait();     // 真人离开时房间已经退回等人（CheckBack），不重开
            else if (waitSes != null && !waitSes.FromAiWait) session.SpecRelay = waitSes;     // 退回等人的房间：AI 对打的包照样转给那边的观战者（以前只在 StartWait 里接；新版等人房间不转，12-08 放弃观战）
            Tick();
            return true;
        }

        bool AiRunning { get { return session != null && session.Mode == "ai"; } }

        // 主机连接（等人的房间用）：和 StartSession 里当主机的那一支一样，只是文件放在 d。
        // 房间设置"对局走桥接"三档对等人的房间也生效（客机一律按主机的）：
        //   2 = 一直桥接（大厅只登记 / 介绍，对局数据全走桥接；桥接扩展包没装 / 没同意时退回直连）
        //   1 = 直连优先，直连不通再走桥接（默认；没装桥接扩展包就只有直连）
        //   0 = 只直连
        // mode = ranked 时和 StartSession 的排位主机一样：在服务器大厅登记成排位房间（REG 第 9/10 段 = 1 / pid），
        // 等人房间转正后这间房就是排位对局，照常上报计分
        Session NewHost(string mode, string d)
        {
            ITransport t = null;
            ServerLink sl = null;
            IRoomLink rl = null;
            bool bridgeUsable = Modes.ShowBridge && Bridge.Available, bridgeAgreed = Consent.All || Consent.Has("bridge_match");
            if (Modes.IsBridge(mode))
            {
                if (!Bridge.Init()) throw new InvalidOperationException(Bridge.Error);
                t = new BridgeLink(0, Path.Combine(d, "state_remote.txt"));
            }
            else if (Modes.IsServer(mode))
            {
                var srv = LobbyServer.Resolve(cfg.Server);
                if (srv == null)
                    throw new InvalidOperationException(cfg.Server.Length == 0 ? L.T("请先在设置中填写大厅服务器地址（可自行架设）", "Set or host a lobby server first")
                                                                            : L.T("大厅服务器地址无法识别：", "Can't resolve the lobby server: ") + cfg.Server);
                // 一直桥接：和 StartSession 同一套判断；桥接不可用 / 没同意就退回直连，不耽误开房
                bool always = cfg.BridgeRoom && bridgeUsable && bridgeAgreed && !Program.RankUdp;
                if (cfg.BridgeRoom && !always)
                    NetLog.W("等人的房间设置是\"一直桥接\"，但" + (!bridgeUsable ? "桥接扩展包没装 / 没启用" : !bridgeAgreed ? "没同意桥接" : "命令行强制 UDP") + "：这间房只走直连");
                bool mesh = MpCfg.Max >= 2 && mode != "ranked";     // 12-08 新版等人房间：一直桥接也用 ServerLink + Mesh（同 StartSession 的新版房）
                if (always && Bridge.Init() && !mesh)
                {
                    var br = new BridgeRoomLink(srv, null, cfg.Name, Path.Combine(d, "state_remote.txt"));
                    br.ServerName = cfg.Server;
                    br.Ranked = mode == "ranked";
                    br.RankPid = mode == "ranked" ? Rank.Pid : "";
                    t = br;
                    rl = br;
                }
                else
                {
                    if (always && !mesh) NetLog.W("等人的房间：桥接用不了（" + Bridge.Error + "），这间房只走直连");
                    sl = new ServerLink(srv, null, cfg.Port, cfg.Name, Path.Combine(d, "state_remote.txt"), Program.SimNoDirect);
                    sl.AllowRelay = false;     // 0.34 最终方案 3：对局不经服务器中转（以前是 cfg.Relay）
                    sl.ServerName = cfg.Server;
                    if (mesh) sl.MpTag = currentMpTag;     // 登记时就按新版对决房挂出去
                    if (mode == "ranked") sl.RankPid = Rank.Pid;     // REG 第 9 段 = 1：排位房间，等人时也挂在排位房间列表里
                    if (mesh && always)
                    {
                        sl.MpAlwaysBridge = true;
                        if (Bridge.Init() && Bridge.MyId != 0) { sl.FallbackMyId = Bridge.MyId; NetLog.W("等人的房间：新版房一直桥接 准备好了"); }
                        else { sl.MpAlwaysBridge = false; NetLog.W("等人的房间：新版房一直桥接，但桥接没就绪，这间房只走直连"); }
                    }
                    // 默认 1 档：直连优先，直连不通时走桥接（桥在、同意过才把自己的桥接 ID 交给服务器）
                    else if (cfg.BridgeMode == 1 && bridgeUsable && bridgeAgreed && Bridge.Init() && Bridge.MyId != 0)
                    {
                        sl.FallbackMyId = Bridge.MyId;
                        sl.BridgeUpOn = cfg.BridgeUp;
                        sl.BridgeUpMs = cfg.BridgeUpMs;
                        NetLog.W("等人的房间：直连失败时走桥接 准备好了");
                    }
                    t = sl;
                }
            }
            int port = Modes.IsServer(mode) ? cfg.Port : Program.LanPort;
            var ses = new Session("host", mode, t, null, port, cfg.Name, d, doBackup, cfg.Secret);
            if (MpCfg.Max >= 2 && mode != "ranked")
            {
                if (MpCfg.Rank && sl != null) { sl.RankPid = Rank.Pid; ses.Stats = Rank.Stats; }     // 多人排位房（同 StartSession）：带排位账号登记，转正后招式统计交给插件
                ses.FromAiWait = true;
                ses.SyncMpTag(currentMpTag);
            }
            if (rl != null) rl.MapOf = () => ses.LocalMap;
            else if (sl != null) sl.MapOf = () => ses.LocalMap;
            if (mode == "ranked")     // 和 StartSession 的排位那一支一样：状态包带 rk=、本机 / 对方包的统计交给排位插件
            {
                ses.RankPid = Rank.Pid;
                ses.Stats = Rank.Stats;
                var rs = Rank.Stats;
                if (rl != null && rs != null) rl.PeerPacket = pkt => { string r; if (pkt.TryGetValue("res", out r)) rs.Peer(r); };
            }
            return ses;
        }

        // AI 对战时同时开一个真房间（cfg.AiRoomMode）。文件在 net\wait\：游戏照常和 AI 打，
        // 有真人连进来（收到它的状态包）→ CheckWait 停掉 AI、把这个房间转正。开不了只提示，AI 对战照常
        void StartWait()
        {
            StopWait();
            if (!AiRunning) return;
            var m = cfg.AiRoomMode;
            bool rank = m == "ranked", rankMp = rank && !cfg.RankClassic;     // rankMp：排位的等人房间开成服务器大厅里的多人排位房（和 mphost rk=1 同一种）
            if (cfg.Safe) { Warn(SafeMsg()); return; }     // 0.34 评审：等人房间也受安全模式管
            if (!Consent.Has(Modes.IsBridge(m) ? "bridge_match" : m)) { Warn(L.T("同时开放房间需先同意条款", "Hosting a room needs your consent first (the panel asks)")); return; }
            // 排位的等人房间：这个模式要"确实激活"才开——排位扩展包装上并启用、这台大厅服务器开了 --ranked、
            // 本机排位账号已经在服务器登记过。还没就绪时只把开关记下来（waitRankPending），Tick 里每几秒再看一次，就绪了自动开
            waitRankPending = false;
            if (rankMp && !Consent.Has("server")) { Warn(L.T("同时开放房间需先同意条款", "Hosting a room needs your consent first (the panel asks)")); return; }
            if (rank)
            {
                string why = RankWaitWhy();
                if (why.Length > 0)
                {
                    waitRankPending = true;
                    waitRankAt = DateTime.UtcNow.AddSeconds(RankWaitEvery);
                    Warn(L.T("排位房间暂时无法创建（AI 对战不受影响）：", "Can't open the ranked room yet (the AI battle goes on): ") + why);
                    return;
                }
            }
            var wdir = Path.Combine(dir, "wait");
            try
            {
                Directory.CreateDirectory(wdir);
                foreach (var f in new[] { "state_local.txt", "state_remote.txt", "session.txt", "rel_in.txt", "rel_out.txt" })
                    try { File.Delete(Path.Combine(wdir, f)); } catch (Exception) { }
                // 12-08 用户："AI 对战与开新版房间不冲突，有人加进来再正式切换到房间里"：排位以外的等人房间开成新版 1v1 对决房
                // （全互连），游戏照常和 AI 打、不进房间；有真人拿到编号 → CheckWait 停 AI、转正，游戏这间房固定按对决（aiwait=1）。
                // 放弃"进房观战主机和 AI 打"。排位房也是这样开，多带排位标记；只有 rankclassic=1 还开旧版 1v1 等人房间
                if (rankMp) m = "server";
                MpCfg.Rank = rankMp;
                if (m == "ranked") MpCfg.Max = 0;
                else
                {
                    if (MpCfg.Max < 2) MpCfg.Max = WaitMpMax;
                    MpCfg.Join = false;
                    MpCfg.JoinWatch = false;
                    currentMpTag = Session.BuildMpTag(rankMp ? "ranked" : "duel", "0", "idle", null);
                }
                var ses = NewHost(m, wdir);
                ses.Log = x => { lastLog = DateTime.Now.ToString("HH:mm:ss ") + L.T("[等人的房间] ", "[Room] ") + x; };
                ses.LocalMap = session.LocalMap;
                ses.AiWaiting = true;
                var wsl = ses.T as ServerLink;
                if (wsl != null) wsl.AiRoom = true;
                else { var wbr = ses.T as BridgeRoomLink; if (wbr != null) wbr.AiRoom = true; }     // 一直桥接的等人房间也标"和 AI 对打中"
                ses.Start();
                waitSes = ses;
                var ais = session;
                if (ais != null && !ses.FromAiWait) ais.SpecRelay = ses;     // AI 对打的两路包给等人房间的观战者（旧版等人房间才有）
                waitMode = m;
                if (wsl != null && cfg.Upnp) Upnp.MapAsync(cfg.Port);     // 走桥接的房没有 UDP 端口，不用映射
                lastLog = DateTime.Now.ToString("HH:mm:ss ") + L.T("同时开着房间等真人（", "Also hosting a room (") + Modes.Name(cfg.AiRoomMode)
                          + L.T("）：有人进来就结束 AI 对战", "): the AI battle ends when a player joins");
            }
            catch (Exception ex)
            {
                waitSes = null;
                MpCfg.Rank = false;
                Warn(L.T("房间创建失败（AI 对战不受影响）：", "Can't open the room (the AI battle goes on): ") + ex.Message
                     + (ex is SocketException ? L.T("（端口可能被占用）", " (port in use?)") : ""));
            }
        }

        const double RankWaitEvery = 5;     // 秒：排位的等人房间还没就绪时多久再看一次
        // 排位的等人房间开不了的原因（"" = 可以开）。startWait 用；Tick 里按同一个判断决定要不要自动重开
        string RankWaitWhy() { return RankWhy(); }
        // 排位房现在能不能开 / 进（"" = 可以）：插件在、同意过、这台服务器开了排位、账号登记好
        string RankWhy()
        {
            if (!RankedSupport.Available) return L.T("排位扩展包未安装或未启用（启用后重启游戏生效）", "the ranked extension is not installed / enabled (restart the game)");
            if (!Consent.Has("ranked")) return L.T("尚未同意排位条款", "you haven't agreed to ranked yet (the panel asks)");
            int sup = Rank.Support;
            if (sup == 0) return L.T("此大厅服务器未开启" + GameInfo.RankedZh + "（服务器需以 --ranked 启动）", "this lobby server has no ranked mode (start it with --ranked)");
            if (sup != 1) return L.T("正在查询大厅服务器的排位状态，请稍候", "still asking the lobby server whether it has ranked mode");
            if (string.IsNullOrEmpty(Rank.Pid) || Rank.Me.Length == 0) return L.T("排位账号登记中，请稍候", "your ranked account isn't registered with the server yet");
            return "";
        }
        // 现在开着 / 进着的是不是多人排位房
        bool MpRankOn { get { return MpCfg.Rank && session != null && session.Mode != "ai" && (MpCfg.Max >= 2 || MpCfg.Join); } }
        bool rankUse;      // 面板要用排位（cmd=rankuse）
        bool RankView { get { return (rankUse && Mode == "server" || Mode == "ai" && waitSes != null && MpCfg.Rank) && !cfg.Safe && RankedSupport.Available && Consent.Has("ranked"); } }
        // 要加入的这间（房间号，可带 @服务器 / room: 前缀）是不是多人排位房
        bool IsRankRoom(string room)
        {
            if (string.IsNullOrEmpty(room)) return false;
            var t = room.StartsWith("room:") ? room.Substring(5) : room.StartsWith("watch:") ? room.Substring(6) : room;
            int at = t.IndexOf('@');
            return roomRank.ContainsKey((at >= 0 ? t.Substring(0, at) : t).Trim().ToUpperInvariant());
        }
        // 排位的等人房间现在能不能开（Tick 里自动重试用）
        bool RankWaitReady { get { return !cfg.Safe && cfg.AiRoom && cfg.AiRoomMode == "ranked" && AiRunning && waitSes == null && RankWaitWhy().Length == 0; } }

        void StopWait()
        {
            var w = waitSes;
            waitRankPending = false;
            if (w == null) return;
            waitSes = null;
            var ais = session;
            if (ais != null && ais.SpecRelay == w) ais.SpecRelay = null;
            w.Stop();
            if (w.FromAiWait && AiRunning) { MpCfg.Max = 0; MpCfg.Rank = false; }     // 新版等人房间关了：多人房设置还原（AI 对战本身不用它）
            if (Modes.IsServer(waitMode)) Upnp.Unmap();
        }

        const int WaitMpMax = 4;     // 12-08 新版等人房间（对决）的人数：2 位选手 + 观众；转正后房主游戏按自己的房间设置再改
        // 新版等人房间里（除了自己）的真人数 / 第一位真人的昵称
        static int WaitHumans(Session s)
        {
            var ml = s != null ? s.T as IMpLink : null;
            return ml != null && ml.Mesh != null ? ml.Mesh.HumanPeerCount() : 0;
        }
        static string WaitHumanNick(Session s)
        {
            var ml = s != null ? s.T as IMpLink : null;
            if (ml == null || ml.Mesh == null) return null;
            foreach (var p in ml.MpPlayers())     // 没报昵称的显示成"玩家<编号>"：当没有，退回握手里的昵称
                if (!ml.Mesh.IsAiPid(p.Key) && p.Key != ml.Mesh.MyPid && !string.IsNullOrEmpty(p.Value) && p.Value != "玩家" + p.Key) return p.Value;
            return s.Wire.HelloNick;     // 经大厅服务器进来的，成员名单里没有昵称（12-25 双开：提示写成"对方 已离开房间"）
        }

        // 等人的房间有真人来了（起：状态包或握手都算，PeerSeen）：停掉 AI（两头的连接 + LocalAi），房间转正成正式联机，
        // 连接方式换成房间的方式（面板 / 窗口都按真人联机显示）。游戏那边看到对手不再是 AI（ai=1 没了）就结束 AI 那局（main.lua）
        void CheckWait()
        {
            var w = waitSes;
            if (w == null) return;
            // 新版等人房间：有真人拿到编号才算（握手 / 状态包可能是来问路的、拿不到编号的）
            if (w.FromAiWait ? WaitHumans(w) == 0 : !w.PeerSeen) return;
            var nick = w.FromAiWait ? WaitHumanNick(w) : null;
            if (string.IsNullOrEmpty(nick)) nick = !string.IsNullOrEmpty(w.T.PeerNick) ? w.T.PeerNick : w.Wire.HelloNick;
            waitSes = null;
            waitRankPending = false;
            w.AiWaiting = false;     // 转正了，不再是 AI 等人的房间（房间列表也不再标"和 AI 对打中"）
            if (ai != null) { ai.Stop(); ai = null; }
            if (aiSession != null) { aiSession.Stop(); aiSession = null; }
            GamePipe.Remove(Path.Combine(dir, "ai"));     // 同 StopSession：AI 的内存交接不要了
            if (session != null) session.Stop();
            w.Retarget(dir);
            // 转正后 3 秒内房间自己的杂项日志（"联机省流开了"之类）不盖掉"XXX 加入了你的房间"
            var keepJoinMsg = DateTime.UtcNow.AddSeconds(w.FromAiWait ? 3 : 0);
            w.Log = x => { if (DateTime.UtcNow < keepJoinMsg) return; lastLog = DateTime.Now.ToString("HH:mm:ss ") + x; };
            w.T.Log = w.Log;     // 传输 / 网状的日志在 Start 时接的是"[等人的房间]"那个（12-08 双开前离线测出：转正提示被它盖掉）
            w.Rel.Log = w.Log;
            session = w;
            fromAi = true;
            realNick = nick;
            lostSince = DateTime.MinValue;
            cfg.Mode = waitMode;
            cfg.Save();
            var who = string.IsNullOrEmpty(nick) ? L.T("有玩家", "A player") : nick + " ";
            lastLog = DateTime.Now.ToString("HH:mm:ss ") + who + L.T("加入了你的房间，AI 对战已关闭（", "joined your room; AI battle closed (") + Modes.Name(MpCfg.Rank ? "ranked" : waitMode) + L.T("）", ")");
            ApplyLang();
            Tick();
        }

        // 从 AI 对战转来的真人联机：对方断了 BackAfter 秒 →
        // 连接方式换回 ai、重开 AI 对战。开关还开着时这个房间退回等人（文件换回 net\wait\，房间号 / 端口不变，
        // 下一个人进来照样转正）；开关关了就关掉房间。自己点"断开"不算（StopSession 清 fromAi）
        bool fromAi;
        string realNick;
        DateTime lostSince = DateTime.MinValue;
        const double BackAfter = 5.0;     // 同模组判"对方掉线"的 LOST_SEC

        void CheckBack()
        {
            var s = session;
            if (!fromAi || s == null || s.Mode == "ai") return;
            // 新版房间：房主一个人在房里也一直有包（自己的状态）→ 看房里还有没有别的真人
            if (s.FromAiWait ? WaitHumans(s) > 0 : s.Connected)
            {
                lostSince = DateTime.MinValue;
                var nk = s.FromAiWait ? WaitHumanNick(s) : s.T.PeerNick;
                if (!string.IsNullOrEmpty(nk)) realNick = nk;
                return;
            }
            if (lostSince == DateTime.MinValue) { lostSince = DateTime.UtcNow; return; }
            if ((DateTime.UtcNow - lostSince).TotalSeconds < BackAfter) return;
            fromAi = false;
            lostSince = DateTime.MinValue;
            var nick = string.IsNullOrEmpty(realNick) ? L.T("对方", "The player") : realNick;
            var mode = s.Mode;
            session = null;
            bool wantRank = cfg.AiRoomMode == "ranked" && !cfg.RankClassic;     // 打的时候改过开房方式：和这间房不是一种就不留它，StartAi 按新方式重开
            if (cfg.AiRoom && mode == (wantRank ? "server" : cfg.AiRoomMode) && (!s.FromAiWait || MpCfg.Rank == wantRank))
            {
                var wdir = Path.Combine(dir, "wait");
                s.Retarget(wdir);
                s.Log = x => { lastLog = DateTime.Now.ToString("HH:mm:ss ") + L.T("[等人的房间] ", "[Room] ") + x; };
                s.T.Log = s.Log;
                s.Rel.Log = s.Log;
                waitSes = s;
                s.AiWaiting = true;      // 退回等人：排队的人又可以直接叫上场
                waitMode = mode;
                if (s.FromAiWait)     // 新版等人房间：房间标签退回"对决 · 空闲"（刚才可能停在对局中）
                {
                    string wm = MpCfg.Rank ? "ranked" : "duel";
                    currentMpTag = Session.BuildMpTag(wm, "0", "idle", null);
                    s.SyncMpTag(currentMpTag);
                    var wsl = s.T as ServerLink;
                    if (wsl != null) wsl.UpdateMpTag(wm, "0", "idle", null);
                }
            }
            else
            {
                s.Stop();
                if (s.FromAiWait) { MpCfg.Max = 0; MpCfg.Rank = false; }
                if (Modes.IsServer(mode)) Upnp.Unmap();
            }
            cfg.Mode = "ai";
            cfg.Save();
            try { StartAi(nick); }
            catch (Exception ex) { StopSession(); Warn(L.T("重开 AI 对战失败：", "Couldn't restart the AI battle: ") + ex.Message); return; }
            ApplyLang();
            Tick();
        }

        void SetAiRoom(bool on)
        {
            cfg.AiRoom = on;
            cfg.Save();
            if (on && AiRunning && waitSes == null) StartWait();
            else if (!on) StopWait();
            if (aiRoomBox.Checked != on) { loadingMode = true; aiRoomBox.Checked = on; loadingMode = false; }
            Tick();
        }

        void SetAiRoomMode(string m)
        {
            if (Modes.Valid(m) == "ai") { Warn(L.T("房间连接方式不可为本地 AI", "The room can't use Local AI")); return; }
            m = Modes.ValidRoom(m);
            if (Modes.IsBridge(m) && !Bridge.Init()) lastErr = Bridge.Error;
            bool changed = m != cfg.AiRoomMode;
            cfg.AiRoomMode = m;
            cfg.Save();
            // 换方式：开着的房间重开；还没开成（比如排位在等账号登记）也按新方式再试一次
            if (changed && cfg.AiRoom && AiRunning) StartWait();
            var arm = AiRoomModes;
            int i = Array.IndexOf(arm, m);
            if (aiRoomModeBox.SelectedIndex != i) { loadingMode = true; aiRoomModeBox.SelectedIndex = Math.Max(0, i); loadingMode = false; }
            Tick();
        }

        void StopSession()
        {
            fromAi = false;
            StopWait();
            if (ai != null) { ai.Stop(); ai = null; }
            if (aiSession != null) { aiSession.Stop(); aiSession = null; }
            GamePipe.Remove(Path.Combine(dir, "ai"));
            if (session != null) { session.Stop(); session = null; }
            Upnp.Unmap();
            WriteNone();
            if (IsHandleCreated && !IsDisposed) Tick();
        }

        // 游戏内联机面板的命令：id 变了才执行一次。 来源两个，各记各的 id：
        // 游戏经管道发的（内存，每 0.1 秒看一眼不碰硬盘）；cmd.txt（外部工具 / 第二次打开程序写的，FileSystemWatcher 说变了才读；
        // 本程序没开管道时照旧每次读）
        void PollCmd()
        {
            var gp = GamePipe.For(dir);
            if (gp != null && gp.Connected)
            {
                // 按顺序全部执行（以前只看最新一条，同一帧的前一条会丢）。12-02：连点"房间人数"/ 来回切玩法时同一批里有十几条
                // mptag / mpsize / mpai，只执行每种最后一条（CoalesceCmds），整批执行完再 Tick 一次（以前每条后各 Tick 一次）
                var batch = CoalesceCmds(gp.TakeCmds());
                for (int i = 0; i < batch.Count; i++) RunCmd(batch[i], true, i == batch.Count - 1);
            }
            if (gp == null || cmdFileDirty)
            {
                cmdFileDirty = false;
                var d = Kv.Read(CmdPath);
                if (d != null) RunCmd(d, false);
            }
        }

        // 12-02：只表达"现在的设置是多少"的命令，一批里同一种只留最后一条（位置也按最后一条）。会换会话 / 方式的命令（stop、host、join…）
        // 当分界：分界两边各合各的，不跨过去（stop 之前的 mptag 不能挪到 stop 之后的新房间里）
        static readonly HashSet<string> CoalesceKeep = new HashSet<string> { "mptag", "mpsize", "mpai", "mpnohost" };
        internal static List<Dictionary<string, string>> CoalesceCmds(List<string> raw)
        {
            var all = new List<Dictionary<string, string>>();
            foreach (var t in raw) { var d = Kv.Parse(t); if (d != null) all.Add(d); }
            var drop = new bool[all.Count];
            var seen = new HashSet<string>();
            for (int i = all.Count - 1; i >= 0; i--)
            {
                string c;
                if (!all[i].TryGetValue("cmd", out c)) continue;
                if (CoalesceKeep.Contains(c)) { if (!seen.Add(c)) drop[i] = true; }
                else if (c != "duel" && c != "duelset" && c != "aiload") seen.Clear();     // 分界：会话 / 方式变了
            }
            var r = new List<Dictionary<string, string>>();
            int dropped = 0;
            for (int i = 0; i < all.Count; i++) { if (drop[i]) dropped++; else r.Add(all[i]); }
            if (dropped > 0) NetLog.W("面板命令合并：这批 " + all.Count + " 条，重复的房间设置去掉 " + dropped + " 条（每种只执行最后一条）");
            return r;
        }

        // 安全模式（本地一键，只留局域网 / 本地 AI）开关变了就执行：开 = 关等人房间、断开非局域网 / AI 的会话、方式退回 lan；关 = 恢复富状态。
        // 服务器下发的下线标志（L1 / L2）X3 删了
        static string SafeMsg() { return L.T("安全模式：只留局域网 / 本地 AI", "Safe mode: LAN / local AI only"); }
        int enforced = -1;

        // 本机的公网 IPv6（发往公网时的源地址，主机回包也从它出去）。状态每秒写好几次，30 秒问一次路由
        static IPAddress v6Cache;
        static DateTime v6At = DateTime.MinValue;

        // 当前 / 最近的对手（最多 5 个，新的在前），面板拉黑 / 举报用。AI 不算；观战时记的是主机
        readonly Dictionary<string, bool> roomBridge = new Dictionary<string, bool>();   // 0.34 房间号 → 房主开了"对局走 " + Bridge.Svc（房间列表第 11 列）
        readonly Dictionary<string, string> roomPolicySource = new Dictionary<string, string>();
        readonly Dictionary<string, bool> roomMp = new Dictionary<string, bool>();
        readonly Dictionary<string, bool> roomRank = new Dictionary<string, bool>();     // 房间号 → 多人排位房（列表第 6 列 = 2）
        readonly Dictionary<string, string> candTags = new Dictionary<string, string>();
        string currentMpTag = "m=elim;tm=0;st=idle";
        readonly Dictionary<string, bool> roomFallback = new Dictionary<string, bool>();     // 房间号 → 主机设了"直连失败时走桥接"（列表第 11 列 = 2）
        readonly Dictionary<string, int> roomFbPid = new Dictionary<string, int>();     // 房间号 → 房主编号（列表标签 hb=，没有 = 1）
        readonly List<Opp> recentOpp = new List<Opp>();
        string autoBridgeFrom;                 // 0.34 从"最近"页连平台好友时临时切到桥接平台方式，断开后切回这个
        DateTime friendsAt = DateTime.MinValue;
        List<string[]> friendsCache = new List<string[]>();

        // 房间里的每位真人也进"最近对手"（以前只记 1v1 的那一个对手，房里遇到的人没法拉黑 / 举报）。已在列表里只更新时间，不挪顺序
        const int OPP_MAX = 12;
        DateTime membersNotedAt = DateTime.MinValue;

        // 后台模式（--bg，游戏启动的）：游戏进程没了 3 秒 → 自己退出。
        // v0.18.6：30 秒 → 3 秒，窗口打开过也退。它算游戏的子进程，在跑时桥接平台认为游戏还开着、拒绝再启动
        // （18:47 实测：退游戏后马上重开，桥接平台报"游戏已在运行"）；v0.18.5 起每次开游戏都会带起它，所以必须跟着游戏一起走
        public bool NoAutoExit;     // 测试用：给了 --seconds 就到时再退，不看游戏进程

        // 退出。2026-11-04 17:28 实测：从没显示过的窗口调 Close 不触发 FormClosing / FormClosed，后台进程一直不退
        // （游戏关掉后它还挂在游戏的进程树里，桥接平台认为游戏还在运行、拒绝再启动）。显示过的走正常关闭；
        // 没显示过的自己做 FormClosing 里的收尾，再直接结束消息循环
        bool quitting;

        // 只读网卡列表，不做主机名解析（Python 版用 getaddrinfo(主机名)，在有些网络环境下要卡好几秒）。
        // 排序：有默认网关的真实网卡 → Tailscale / ZeroTier → 其他 → VMware / Hyper-V 这类虚拟网卡（发给朋友没用）
        // 12-02：以前每次都现查全部网卡，Tick（每 0.5 秒 + 每条命令后）里 MyAddr / WriteLobby 一共查 4 遍，一遍约 90 ms（有 VMware 网卡的机器），
        // 局域网方式下联机程序线程几乎被占满，面板命令一条要 1.5–3 秒，连点十几下后"断开"排在最后 20 多秒才执行。
        // 改成缓存，系统报"网卡地址变了"（NetworkChange 事件）才重查；挂不上事件就退回 30 秒重查一次
        static List<KeyValuePair<int, string[]>> ipRowsCache;
        static volatile bool ipRowsDirty = true;
        static int ipWatch;     // 0 = 还没挂事件，1 = 挂上了，-1 = 挂不上（退回定时）
        static DateTime ipRowsAt = DateTime.MinValue;
        static readonly object ipRowsLock = new object();
    }
}
