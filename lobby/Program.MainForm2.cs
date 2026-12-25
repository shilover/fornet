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
    partial class MainForm
    {

        void RunCmd(Dictionary<string, string> d, bool fromPipe, bool tick = true)
        {
            string id, cmd, v;
            if (!d.TryGetValue("id", out id) || id == (fromPipe ? lastPipeCmd : lastCmd)) return;
            if (fromPipe) lastPipeCmd = id; else lastCmd = id;
            ack = id;
            if (!d.TryGetValue("cmd", out cmd)) return;
            lastLog = DateTime.Now.ToString("HH:mm:ss ") + L.T("游戏内面板：", "In-game panel: ") + cmd;
            switch (cmd)
            {
                case "mode": if (d.TryGetValue("mode", out v)) SetMode(v); break;
                case "host":
                    if (!ConsentGate(cmd, d)) break;
                    if (d.TryGetValue("bridge", out v) && v == "1" && !AutoBridge("bridge:host")) break;     // 桥接好友页"开房（好友可见）"
                    if (session == null || session.Role != "host") StartSession("host", null);
                    break;     // A
                case "join":
                    if (!ConsentGate(cmd, d)) break;     // A
                    if (d.TryGetValue("mp", out v) && v == "1") nextMpJoin = true;
                    Join(d.TryGetValue("target", out v) ? v : "", !(d.TryGetValue("remember", out v) && v == "0")); break;   // remember=0 不记最近
                case "spectate": if (!ConsentGate(cmd, d)) break; Spectate(d.TryGetValue("target", out v) ? v : ""); break;     // A     // 观战（先只有局域网 / 输入 IP）
                case "olinv":      // 12-21 在线模式：邀请附近的人进我现在的房间（room= / name= / ids=）
                    online.Invite(d.TryGetValue("room", out v) ? v : "", d.TryGetValue("name", out v) ? v : "", d.TryGetValue("ids", out v) ? v : "");
                    break;
                case "olsay":      // 12-21 在线模式：大厅快捷短语（ph= 短语编号 / name=；不用 id=，那是命令自己的编号），只传编号
                    online.SayPhrase(d.TryGetValue("ph", out v) ? v : "", d.TryGetValue("name", out v) ? v : "");
                    break;
                case "mphost":     // 多人混战 ②a：开多人房间（n = 连自己几个人，面板给 3–12）；局域网或服务器大厅
                    {
                        if (!ConsentGate("host", d, true)) break;     // A
                        int n;
                        if (!d.TryGetValue("n", out v) || !int.TryParse(v, out n)) n = MpCfg.Limit;
                        if (d.TryGetValue("bridge", out v) && v == "1" && !AutoBridge("bridge:host")) break;
                        if (Mode != "lan" && Mode != "server" && Mode != "bridge") { Warn(L.T("多人房间仅支持局域网、服务器大厅或桥接", "Multiplayer rooms only support LAN, Server Lobby or Bridge")); break; }
                        if (d.TryGetValue("rk", out v) && v == "1")     // 多人排位房：要大厅服务器记分，账号得先登记好
                        {
                            string rw = Mode != "server" ? L.T("排位房要经大厅服务器开", "Ranked rooms need the lobby server") : RankWhy();
                            if (rw.Length > 0) { Warn(rw); break; }
                            nextMpRank = true;
                            currentMpTag = Session.BuildMpTag("ranked", "0", "idle", null);
                        }
                        nextMpMax = Math.Max(2, Math.Min(n, MpCfg.Limit));
                        StartSession("host", null);
                    }
                    break;
                case "mpjoin":     // 多人混战 ②a：按多人加入（target = 主机 IP[:端口] 或 房间号）
                    {
                        if (!ConsentGate("join", d, true)) break;     // A
                        string target = d.TryGetValue("target", out v) ? v : "";
                        if (!AutoBridge(target)) break;
                        if (Mode != "lan" && Mode != "server" && Mode != "bridge") { Warn(L.T("多人房间仅支持局域网、服务器大厅或桥接", "Multiplayer rooms only support LAN, Server Lobby or Bridge")); break; }
                        nextMpJoin = true;
                        nextJoinPlay = d.TryGetValue("play", out v) && v == "1";     // 12-21 在线模式邀请：按上场进
                        if (Mode == "server")
                        {
                            Join(target, !(d.TryGetValue("remember", out v) && v == "0"));
                        }
                        else if (Mode == "bridge")
                        {
                            ulong bid = Addr.BridgeId(target);
                            if (bid == 0) { Warn(L.T("桥接 ID 无效：", "Not a valid bridge ID: ") + target); break; }
                            StartSession("client", null, bid);
                        }
                        else
                        {
                            var mep = Addr.ParseDirect(target, Session.GamePort);
                            if (mep == null) { Warn(L.T("地址无法识别：", "Can't resolve this address: ") + target); break; }
                            StartSession("client", mep);
                        }
                    }
                    break;
                case "duel":       // 新版 1v1（对决）：房主开 / 关对决模式（on=0/1）； 没带 cap 时观众上限 = 房间设置"观战 / 排队人数上限"（maxspec）
                case "duelset":    // 房主：这一局谁上场（fa= fb=，0 = 没人上场）
                case "duelphase":  // 房主：开打 / 打完（live=0/1；转发机只在 live=0 时按分数换）
                case "duellat":    // 只在 --duel-test 时生效：按对注入固定延迟（spec=a-b:ms[:丢包率],…；空 = 清掉）
                    if (cmd == "duel" && !d.ContainsKey("cap")) d["cap"] = Math.Max(0, MpCfg.Max - 2).ToString();     // 11-15 没带 cap：观众 = 房间人数 − 2（时跟"观战 / 排队人数上限"，现在那项只管旧版 1v1）
                    DuelCmd(cmd, d);
                    break;
                case "mptag":
                    {
                        string m, tm, st, x;
                        d.TryGetValue("m", out m);
                        d.TryGetValue("tm", out tm);
                        d.TryGetValue("st", out st);
                        d.TryGetValue("x", out x);
                        if (MpRankOn) { m = "ranked"; tm = "0"; }     // 排位房的标签不跟着别的玩法变
                        currentMpTag = Session.BuildMpTag(m, tm, st, x);
                        if (session != null)
                        {
                            session.SyncMpTag(currentMpTag);
                            if (session.T is ServerLink) ((ServerLink)session.T).UpdateMpTag(m, tm, st, x);
                        }
                    }
                    break;
                case "rotate":     // 游戏打完一场按规矩换人； 主机下场时 who = h（第一位）/ c（第二位）谁输了
                    if (session != null) { string who; d.TryGetValue("who", out who); session.Rotate(d.TryGetValue("why", out v) ? v : "", who); }
                    break;
                case "hostdown": if (session != null) session.HostDown(); break;     // 主机也下场
                case "hostspec":
                    if (d.TryGetValue("on", out v))
                    {
                        HostSpecCfg.On = v != "0";
                        cfg.HostSpec = HostSpecCfg.On;
                        cfg.Save();
                        lastLog = DateTime.Now.ToString("HH:mm:ss ") + (HostSpecCfg.On ? L.T("解说模式（主机只观战）已开启", "Host spectate-only enabled") : L.T("解说模式已关闭", "Host spectate-only disabled"));
                    }
                    break;
                case "specq":      // 观战者自己：排队上场（on=1）/ 只观战（on=0）。马上生效（下一个观战握手就带上）
                    if (d.TryGetValue("on", out v)) { SpecCfg.NoQueue = v == "0"; if (v != "0") SpecCfg.WantUp(); cfg.Save(); }     // 切回排队：顺带让主机 / 服务器清掉"刚下场、先别叫"
                    break;
                case "maxspec":    // 房间设置：观战 / 排队人数上限（马上生效：已经在看的超了也不赶，新来的按新上限）
                    int mx;
                    // 新版 1v1（对决）也用这一项当观众上限，所以放到 16；旧 1v1 是主机一个人转给所有观众，仍按最多 8 个收（SpecCfg.Max）
                    if (d.TryGetValue("n", out v) && int.TryParse(v, out mx) && mx >= 0 && mx <= 16)
                    {
                        cfg.MaxSpec = mx; SpecCfg.Max = Math.Min(mx, SpecCfg.OldMax); cfg.Save();
                        // 11-15 只管旧版 1v1 的观战 / 排队；新版 1v1 的观众 = 房间人数 − 2（mpsize），不再跟这一项
                    }
                    break;
                case "dz":         // 房间设置：联机省流（主机的；马上生效，下一个包起）
                    if (d.TryGetValue("on", out v)) { DzCfg.On = v != "0"; cfg.Save(); }
                    break;
                case "hostup": if (session != null) session.HostUp(); break;
                case "tospec": ToSpec(); SpecCfg.NoQueue = true; cfg.Save(); break;     // 自己下去 → 只观战（服务器大厅那条路也一样）     // 对手自己下去观战
                case "stop": StopSession(); break;
                // v0.18.6：窗口里能改的设置，游戏内面板也都能改
                case "name":
                    if (d.TryGetValue("name", out v) && v.Trim().Length > 0)
                    {
                        v = v.Trim();
                        if (v.Length > 24) v = v.Substring(0, 24);
                        cfg.Name = v; nameBox.Text = v; cfg.Save();
                    }
                    break;
                case "port":
                    int p;
                    if (d.TryGetValue("port", out v) && int.TryParse(v.Trim(), out p) && p > 0 && p < 65536) { SetPort(p); portBox.Text = cfg.Port.ToString(); }
                    else Warn(L.T("端口须为 1–65535 的数字", "The port must be a number from 1 to 65535"));
                    break;
                case "secret":   // v0.22.0 联机密码；空 = 清掉（不签名）。联机中不能改：签名是每次联机开始时定的
                    if (d.TryGetValue("secret", out v))
                    {
                        if (session != null) { Warn(L.T("联机中无法更改联机密码，请先断开", "Disconnect before changing the connection password")); break; }
                        cfg.Secret = v.Trim(); secretBox.Text = cfg.Secret; cfg.Save();
                        lastLog = DateTime.Now.ToString("HH:mm:ss ") + (cfg.Secret.Length > 0 ? L.T("联机密码已设置", "Connection password set") : L.T("联机密码已清除", "Connection password cleared"));
                    }
                    break;
                case "ailevel":   // 本地 AI 难度 0–2；对战中也能换
                    {
                        int lv;
                        if (d.TryGetValue("level", out v) && int.TryParse(v.Trim(), out lv) && lv >= 0 && lv < LocalAiSupport.LevelCount)
                        {
                            cfg.AiLevel = lv; cfg.Save();
                            aiBox.SelectedIndex = lv;
                            if (ai != null) ai.Level = lv;
                            if (session != null) session.UpdateMpAiConfig(cfg.AiLevel, cfg.AiLoad);
                            lastLog = DateTime.Now.ToString("HH:mm:ss ") + L.T("AI 难度：", "AI difficulty: ") + LocalAiSupport.LevelName(lv);
                        }
                    }
                    break;
                case "aicfg":    // Adapter-owned local AI settings; same atomic validation as loadouts.
                case "aiload":   // AI 装备：w=<族>|<路径> e=<影之武装路径或空> o=<皮肤行名或空> med=<0–10> acc=<- 或 GA,GA>；给了哪个改哪个，对战中也能换
                    {
                        var nl = cfg.AiLoad.Clone();
                        bool ok = true;
                        foreach (var k in nl.CmdKeys) if (d.TryGetValue(k, out v)) ok &= nl.Set(k, v);     // F5：键名归游戏适配
                        if (!ok) { Warn(L.T("AI 装备数值无效，未更改", "Invalid AI loadout value; nothing changed")); break; }
                        cfg.AiLoad = nl; cfg.Save();
                        if (ai != null) ai.Load = nl.Clone();
                        if (session != null) session.UpdateMpAiConfig(cfg.AiLevel, cfg.AiLoad);
                        lastLog = DateTime.Now.ToString("HH:mm:ss ") + L.T("AI 装备已更新", "AI loadout updated");
                    }
                    break;
                case "airoom":       // AI 对战时同时开房等真人：on=0|1
                    if (d.TryGetValue("on", out v)) SetAiRoom(v == "1");
                    break;
                case "airoommode":   // 等人的房间的连接方式（不能是 ai）
                    if (d.TryGetValue("mode", out v)) SetAiRoomMode(v);
                    break;
                case "rankudp":   // 测试用：排位照旧走 UDP（假对手 fake_join --ranked 开 / 关）
                    if (d.TryGetValue("on", out v)) { Program.RankUdp = v == "1"; lastLog = DateTime.Now.ToString("HH:mm:ss ") + "rankudp=" + v; }
                    break;
                case "relay":   // 的"允许中转"0.34 起没有了（最终方案 3）：命令留着不报错，但只会关
                    cfg.Relay = false; cfg.Save();
                    break;
                case "upnp":
                    if (d.TryGetValue("on", out v)) { cfg.Upnp = v == "1"; upnpBox.Checked = cfg.Upnp; cfg.Save(); }
                    break;
                case "server":   // 大厅服务器地址（服务器大厅方式用）；空 = 清掉
                    if (d.TryGetValue("server", out v))
                    {
                        v = v.Trim();
                        if (v.Length > 0 && LobbyServer.Resolve(v) == null) { Warn(L.T("服务器地址无法识别：", "Can't resolve this server address: ") + v); break; }
                        cfg.Server = v; srvBox.Text = v; cfg.Save();
                    }
                    break;
                case "lang":
                    if (d.TryGetValue("lang", out v)) { L.En = v == "en"; L.Save(dir); langBox.SelectedIndex = L.En ? 1 : 0; ApplyLang(); }
                    break;
                case "copy":
                    {
                        // AI 对战时开着等人的房间：复制那个房间的地址 / 房间号
                        var a = waitSes != null ? CopyOf(waitMode, waitSes) : CopyAddr();
                        if (d.TryGetValue("v6", out v) && v == "1") a = MyV6(session);     // 面板"复制我的 IPv6 地址"
                        if (d.TryGetValue("v4", out v) && v == "1") { string np; a = MyV4(session, out np); }     // 11-15 面板"复制我的 IPv4 地址"
                        if (a.Length == 0 || a.StartsWith(":")) { Warn(L.T("暂无可复制的地址（", "No address to copy yet (") + MyAddr() + L.T("）", ")")); break; }
                        try { Clipboard.SetText(a); lastLog = DateTime.Now.ToString("HH:mm:ss ") + L.T("已复制：", "Copied: ") + a; }
                        catch (Exception ex) { Warn(L.T("复制失败：", "Copy failed: ") + ex.Message); }
                    }
                    break;
                case "rankuse":    // 服务器大厅方式下要用排位（点了排位玩法 / 看积分）：开始登记账号，积分这些写进 lobby.txt（rkv=1）
                    rankUse = Mode == "server" && !(d.TryGetValue("on", out v) && v == "0");
                    break;
                case "ranktop":   // 排行榜第几页
                    {
                        int pg;
                        Rank.RequestTop(d.TryGetValue("page", out v) && int.TryParse(v.Trim(), out pg) ? pg : 1);
                    }
                    break;
                case "rankstat":   // 统计页：kind=w 武器 / e 影之武装 / m 招式，page=N
                    {
                        int pg;
                        string kind;
                        d.TryGetValue("kind", out kind);
                        Rank.RequestStats(kind ?? "w", d.TryGetValue("page", out v) && int.TryParse(v.Trim(), out pg) ? pg : 1);
                    }
                    break;
                case "rankexport":   // 把排位密钥复制到剪贴板（换电脑用）
                    try { Clipboard.SetText(Rank.ExportKey()); lastLog = DateTime.Now.ToString("HH:mm:ss ") + L.T("排位密钥已复制到剪贴板，切勿外泄", "Ranked key copied; keep it private"); }
                    catch (Exception ex) { Warn(L.T("复制失败：", "Copy failed: ") + ex.Message); }
                    break;
                case "rankimport":   // 从剪贴板导入排位密钥
                    {
                        string clip = "", why;
                        try { if (Clipboard.ContainsText()) clip = Clipboard.GetText(); } catch (Exception) { }
                        if (Rank.ImportKey(clip, out why)) lastLog = DateTime.Now.ToString("HH:mm:ss ") + L.T("排位密钥已导入", "Ranked key imported");
                        else Warn(why);
                    }
                    break;
                case "bridgetest":   // 桥接连接自检（单机），结果在 net\steam_conn.log
                    if (session != null || waitSes != null) Warn(L.T("请先断开联机，再进行桥接自检", "Disconnect before the bridge self-test"));
                    else
                    {
                        string tv;
                        ulong target = 0;
                        if (d.TryGetValue("target", out tv)) target = Addr.BridgeId(tv);
                        if (Bridge.SelfTest(target)) lastLog = DateTime.Now.ToString("HH:mm:ss ") + L.T("桥接自检已开始，约 12 秒，结果写入 net\\steam_conn.log", "Bridge self-test started (~12 s), see net\\steam_conn.log");
                        else Warn(Bridge.Error);
                    }
                    break;
                case "block":      // 拉黑最近第 who 个对手（1 = 当前 / 最近）
                    {
                        var o = OppAt(d);
                        if (o == null) { lastLog = L.T("暂无可拉黑的对手（尚未收到对方数据）", "No opponent to block yet"); break; }
                        if (!Blacklist.Add(o)) { lastLog = L.T("对方缺少标识，无法拉黑", "Nothing identifies this opponent; cannot block"); break; }
                        lastLog = DateTime.Now.ToString("HH:mm:ss ") + L.T("已拉黑：", "Blocked: ") + (o.Nick.Length > 0 ? o.Nick : o.Uid);
                        NetLog.W("拉黑：" + (o.Uid.Length > 0 ? "uid " : "") + (o.Sh.Length > 0 ? "sh " : ""));
                        // 拉黑的是自己正连着的主机：断开（自己是主机时收包那一层会把他拒掉，不用断）
                        var cs = session;
                        if (cs != null && cs.Role != "host" && recentOpp.Count > 0 && recentOpp[0] == o) StopSession();
                        // 自己是服务器大厅的主机、拉黑的是正连着的对手：马上放掉这条连接（房间立刻报空，被拉黑的人再加入时直接被拒）
                        if (cs != null && cs.Role == "host" && recentOpp.Count > 0 && recentOpp[0] == o)
                        {
                            var sl = cs.T as ServerLink;
                            if (sl != null) sl.KickReq = true;
                        }
                    }
                    break;
                case "unblock":    // 解除黑名单第 i 个（1 起）
                    {
                        int bi;
                        if (d.TryGetValue("i", out v) && int.TryParse(v, out bi) && Blacklist.Remove(bi - 1)) lastLog = L.T("已从黑名单移除", "Removed from the blacklist");
                    }
                    break;
                case "safemode":       // 0.34 安全模式 L0（本地硬开关）：开 = 断开、只留局域网 / 本地 AI、桥接平台全关
                    cfg.Safe = d.TryGetValue("on", out v) && v == "1"; cfg.Save();
                    if (cfg.Safe) { if (session != null && Mode != "lan" && Mode != "ai") StopSession(); if (waitSes != null && waitMode != "lan") StopWait(); if (Mode != "lan" && Mode != "ai") SetMode("lan"); }
                    EnforceLevel();
                    break;
                case "bridgeroom":      // 0.34 最终方案 3：房间设置"对局走 " + Bridge.Svc（Lua 那边已二次确认 steam_match）
                    {
                        int bm;     // mode=0/1/2；旧面板发 on=1/0 → 一直桥接 / 关闭
                        if (d.TryGetValue("mode", out v) && int.TryParse(v, out bm) && bm >= 0 && bm <= 2) cfg.BridgeMode = bm;
                        else if (d.TryGetValue("on", out v)) cfg.BridgeMode = v == "1" ? 2 : 0;
                        cfg.SyncMeshPrefs();
                        cfg.Save();
                    }
                    break;
                case "bridgefriends":   // 0.34 最终方案 2：在"最近"页显示平台好友 / 向好友公开"正在开房"（Lua 那边已二次确认 steam_friends）
                    cfg.BridgeFriends = d.TryGetValue("on", out v) && v == "1"; cfg.Save(); ApplyPresence();
                    if (cfg.BridgeFriends && !cfg.Safe && !Bridge.Init()) lastErr = Bridge.Error;     // 0.34 评审：不在桥接平台方式下桥从没 Init 过，好友列表会一直空
                    break;
                case "mpsize":         // 房主在房间里改人数上限（不在多人房 / 不是房主 = 只提示）
                    {
                        int n;
                        if (d.TryGetValue("n", out v) && int.TryParse(v, out n)) Session.ApplyMpSize(session, n, m => Warn(m));
                    }
                    break;
                case "mpnohost":       // 房主：哪些人不接任房主（只观战的），l=<编号,编号…>，空 = 谁都能接
                    {
                        var mhN = session != null ? session.T as IMpLink : null;
                        if (mhN != null && mhN.Mesh != null) mhN.Mesh.SetNoHost(d.TryGetValue("l", out v) ? v : "");
                    }
                    break;
                case "mpai":           // 多人本地 AI 数量 n=<0..MpMax-1>
                    {
                        int n;
                        if (d.TryGetValue("n", out v) && int.TryParse(v, out n))
                            Session.ApplyMpAi(session, n, cfg.AiLevel, cfg.AiLoad, m => Warn(m));
                    }
                    break;
                case "hideip":         // 多人房隐藏我的 IP（下次开 / 进多人房生效）
                    cfg.HideIp = d.TryGetValue("on", out v) && v == "1"; MpMesh.HideIpPref = cfg.HideIp; cfg.Save();
                    break;
                case "hide":           // 0.34 隐身：登记 / 广播不带主机标记，不写富状态
                    cfg.Hide = d.TryGetValue("on", out v) && v == "1"; Ident.Hidden = cfg.Hide; cfg.Save(); ApplyPresence();
                    break;
                case "clearhist":      // 0.34 清除本地联机记录：history.txt + netcfg 里的最近地址
                    History.Clear(); cfg.ClearRecent();
                    lastLog = DateTime.Now.ToString("HH:mm:ss ") + L.T("已清除本地联机记录", "Local play history cleared");
                    break;
                case "ext":       // X2 扩展包 → 自己的联机程序插件（Lua API.lobby.cmd 已查过同意；这里 send 时再查一次）
                    if (d.TryGetValue("plugin", out v) && !Ext.Cmd(v, d)) lastLog = L.T("扩展插件未载入：", "Extension plugin not loaded: ") + v;
                    break;
                case "cfgfetch":  // 0.34 最终方案 4：玩家在面板点"获取服务器数值表"（Lua 那边已二次确认）
                    cfgFetch.Request();
                    break;
                case "refresh":   // 游戏内面板打开房间列表页：马上重新问一次房间
                    if (Modes.IsServer(Mode)) lobbyList.Refresh();
                    break;
                case "show":
                    Show();
                    if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                    Activate();
                    break;
            }
            if (tick) Tick();
        }

        // 0.34 富状态 / 好友列表只在玩家开了"显示 " + Bridge.Svc + " 好友"且没隐身时才允许（桥命令 R），下线标志 L1 / L2 时一律关
        void ApplyPresence()
        {
            Bridge.AllowPresence(cfg.BridgeFriends && !cfg.Hide && !cfg.Safe);
        }
        void EnforceLevel()
        {
            int lv = cfg.Safe ? 2 : 0;
            if (lv == enforced) return;
            enforced = lv;
            ApplyPresence();
            var s = session;
            if (lv >= 2)
            {
                if (waitSes != null && waitMode != "lan") { NetLog.W("安全模式：关掉等人的房间"); StopWait(); }
                if (s != null && s.Mode != "lan" && s.Mode != "ai") { NetLog.W("安全模式：断开当前会话"); StopSession(); }
                if (Mode != "lan" && Mode != "ai") { cfg.Mode = "lan"; cfg.Save(); ApplyLang(); }
                lastLog = DateTime.Now.ToString("HH:mm:ss ") + SafeMsg();
            }
        }

        // 0.34 "最近"页的行：历史对手（对上现在的房间 / 好友就给加入目标），再加开了设置时正在开房的平台好友。
        // 只用当前方式已经在拿的列表（服务器大厅房间 / 局域网广播），不为这一页额外去问服务器
        List<string> RecentRows()
        {
            var rows = new List<string>();
            var byBh = new Dictionary<string, string>();
            var bySh = new Dictionary<string, string>();
            if (Modes.IsServer(Mode) && Consent.Has("server"))
                foreach (var r in lobbyList.Poll(cfg.Server))
                    if (r.Length > 9 && r[9].Length > 0 && r[3] != "1")
                        byBh[r[9]] = "room:" + r[0] + (r.Length > 4 && r[4].Trim().Length > 0 ? "@" + r[4].Trim() : "");
            if (Mode == "lan")
                foreach (var r in disc.Current())
                    if (r[6].Length > 0 && r[3] != "1")
                        byBh[r[6]] = r[0].EndsWith(":" + Session.GamePort) ? r[0].Substring(0, r[0].LastIndexOf(':')) : r[0];
            List<string[]> friends = FriendsNow();
            if (friends != null)
                foreach (var f in friends) if (f[2] == "1") bySh[Ident.BridgeHash(f[0])] = "bridge:" + f[0];
            var seen = new HashSet<string>();
            foreach (var e in History.Snapshot())
            {
                if (Blacklist.HidesRoom(e.Bh) || Blacklist.DeniesSh(e.Sh)) continue;     // 0.34 评审：拉黑的人不进"最近"
                string target = null;
                if (!(e.Bh.Length > 0 && byBh.TryGetValue(e.Bh, out target)) && !(e.Sh.Length > 0 && bySh.TryGetValue(e.Sh, out target))) target = "-";
                if (target != "-") seen.Add(target);
                rows.Add("hist|" + e.Src + "|" + e.At + "|" + Clean(e.Nick) + "|" + target);
                if (rows.Count >= 40) break;
            }
            // 桥接好友挪到单独一页（lobby.txt fn / f<i>，FriendRows）："最近"只留联机记录
            return rows;
        }

        // 0.34 评审：好友列表 15 秒读一次（说的 10–30 秒）；没开"显示桥接好友"、隐身、桥没就绪 = null（不读）
        List<string[]> FriendsNow()
        {
            if (!(cfg.BridgeFriends && !cfg.Hide && Bridge.Ready)) return null;
            if ((DateTime.UtcNow - friendsAt).TotalSeconds >= 15) { friendsAt = DateTime.UtcNow; friendsCache = Bridge.FriendsInGame(); }
            return friendsCache;
        }

        // 桥接好友页：fn / f<i> = <1 在开房 | 0 在玩没开房>|<昵称>|<能加入的目标 bridge:<ID>，没开房 = ->；开房的排前面，拉黑的不列
        List<string> FriendRows()
        {
            var rows = new List<string>();
            var friends = FriendsNow();
            if (friends == null) return rows;
            foreach (var hosting in new[] { true, false })
                foreach (var f in friends)
                {
                    if ((f[2] == "1") != hosting || Blacklist.DeniesBridge(Addr.BridgeId(f[0]))) continue;
                    bool isMpRoom = false;
                    string tgStr = "";
                    if (hosting && f.Length > 3 && !string.IsNullOrEmpty(f[3]))
                    {
                        tgStr = ParseMpCandTag(f[3], out isMpRoom);
                        if (isMpRoom)
                        {
                            roomMp["bridge:" + f[0]] = true;
                            roomMp[f[0]] = true;
                        }
                    }
                    rows.Add((hosting ? "1|" : "0|") + Clean(f[1]) + "|" + (hosting ? "bridge:" + f[0] : "-") + (hosting && isMpRoom ? "|" + tgStr : ""));
                    if (rows.Count >= 40) return rows;
                }
            return rows;
        }

        // 可加入目标：开房的平台好友 / 局域网房间 → 最近连过的。Tailscale 上的房间靠主机单播通知出现在局域网房间里（见 NetExtras.Tailscale）
        // 只留字母数字和 ._-（和 Session.BuildMpTag 一样）；不用 Regex：AOT 会多带 50 KB 正则引擎
        static string TagSafe(string v)
        {
            var sb = new StringBuilder(v.Length);
            foreach (char ch in v)
                if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '.' || ch == '_' || ch == '-') sb.Append(ch);
            return sb.ToString();
        }
        static string ParseMpCandTag(string raw, out bool isMp)
        {
            isMp = false;
            if (string.IsNullOrEmpty(raw)) return "k=1v1";
            var parts = raw.Trim().Split(';');
            string cur = "1", max = "4", k = "mp", m = "elim", tm = "0", st = "idle", ai = "", x = "";
            if (parts.Length > 0 && parts[0].IndexOf('/') >= 0)
            {
                var slash = parts[0].Split('/');
                if (slash.Length >= 2) { cur = slash[0]; max = slash[1]; }
            }
            for (int pi = 1; pi < parts.Length; pi++)
            {
                var p = parts[pi];
                if (p.StartsWith("k=")) k = p.Substring(2);
                else if (p.StartsWith("m=")) m = p.Substring(2);
                else if (p.StartsWith("tm=")) tm = p.Substring(3);
                else if (p.StartsWith("st=")) st = p.Substring(3);
                else if (p.StartsWith("ai=")) ai = p.Substring(3);     // 房主报的 AI 个数（对局外不算人数），面板显示"+ AI N"
                else if (p.StartsWith("x=")) x = TagSafe(p.Substring(2));     // 12-09 玩法附加说明（里武林 合作 / 无限时 / 难度），快捷入口按它认房间；以前这里丢了，快捷入口"在玩"一直 0
            }
            int maxInt;
            isMp = int.TryParse(max, out maxInt) && maxInt >= 2;
            return string.Format("k={0};n={1};max={2};m={3};tm={4};st={5}", k, cur, max, m, tm, st) + (ai.Length > 0 ? ";ai=" + ai : "") + (x.Length > 0 ? ";x=" + x : "");
        }

        void BuildCands()
        {
            cands.Clear();
            roomWatch.Clear();
            roomBridge.Clear();
            roomPolicySource.Clear();
            roomMp.Clear(); roomRank.Clear();
            candTags.Clear();
            var s = session;
            var seen = new HashSet<string>();
            Action<string, string, string> add = (k, label, target) => { if (seen.Add(target)) cands.Add(new[] { k, label, target }); };
            if (Mode == "bridge")
            {
                foreach (var f in Bridge.FriendsInGame())
                {
                    // 没开房的好友单独标 nohost：面板不算"可加入"、排在后面，点了直接提示（以前也标 friend，连过去注定超时）
                    if (Blacklist.DeniesBridge(Addr.BridgeId(f[0]))) continue;     // 拉黑的人
                    bool isMpRoom = false;
                    string tgStr = "";
                    if (f.Length > 3 && !string.IsNullOrEmpty(f[3]))
                    {
                        tgStr = ParseMpCandTag(f[3], out isMpRoom);
                    }
                    string target = "bridge:" + f[0];
                    if (isMpRoom)
                    {
                        roomMp[target] = true;
                        roomMp[f[0]] = true;
                    }
                    if (!string.IsNullOrEmpty(tgStr)) candTags[target] = tgStr;
                    add(f[2] == "1" ? (isMpRoom ? "room" : "friend") : "nohost", f[1] + (f[2] == "1" ? (isMpRoom ? "" : L.T("（在开房）", " (hosting)")) : L.T("（在玩，没开房）", " (playing, not hosting)")), target);
                    // 开房的好友再列一行"观战"（好友状态里看不出满没满：满了就看，没满也能先看着排队）
                    if (f[2] == "1") add("watchf", f[1], target);
                    if (f[2] == "1") roomWatch[target] = true;     // 好友状态看不出认不认观战：照试，主机不认会拒
                }
            }
            else if (Modes.IsServer(Mode))
            {
                var mine = s != null ? s.T as IRoomLink : null;
                if (mine != null && s.Role == "host" && mine.RoomId.Length > 0) { myOldRoom = mine.RoomId; myOldRoomAt = DateTime.UtcNow; }
                if (Consent.Has("server"))     // 0.34 评审：没同意过"服务器大厅"就不向服务器问房间列表（旧 netcfg mode=server 启动即发 LIST 的问题）
                foreach (var r in lobbyList.Poll(cfg.Server))
                {
                    if (mine != null && mine.RoomId == r[0] && (r.Length < 5 || r[4].Trim().Length == 0)) continue;     // 不列自己开的房间
                    // 自己刚关掉的房不列；换了房主接着开的（名字不是我了）照列，还能回去
                    if (mine == null && r[0] == myOldRoom && r[1].Trim() == cfg.Name.Trim() && (r.Length < 5 || r[4].Trim().Length == 0)
                        && (DateTime.UtcNow - myOldRoomAt).TotalSeconds < OldRoomSec) continue;
                    // 第 6 列 = 排位房间（旧服务器没有这列 = 不是）：服务器大厅只列普通房间，排位只列排位房间；第 7 列 = 称号
                    bool rk = r.Length > 5 && r[5] == "1";
                    // 12-22 服务器大厅也交出排位房，标签加 rk=1（装了排位玩法才交）：界面在"全部"里一起列，要加入先换到排位方式。旧面板按 rk=1 跳过
                    bool away = rk && Mode != "ranked";
                    if (!rk && Mode == "ranked" || away && (!RankedSupport.Available || !cfg.RankClassic)) continue;     // 老版本开的两人排位房，新版进不去：不列
                    bool rkMp = r.Length > 5 && r[5] == "2";     // 2 = 多人排位房：和普通多人房列在一起，加入时带排位编号
                    if (rkMp && !RankedSupport.Available) continue;
                    if (rkMp) roomRank[r[0].Trim().ToUpperInvariant()] = true;
                    if (r.Length > 9 && Blacklist.HidesRoom(r[9])) continue;     // 第 10 列 = 主机标记：拉黑的人开的房不列
                    var title = (rk || rkMp) && r.Length > 6 && r[6].Trim().Length > 0 ? "【" + r[6].Trim() + "】" : "";
                    // 第 5 列 = 所在服务器（空 = 就是我们连的这台；否则是互通过来的别的服务器）
                    var home = r.Length > 4 ? r[4].Trim() : "";
                    // 第 8 列 = 能观战（服务器开了中转、主机认观战）：满了的房间标 watch，点了以观战者身份经服务器看
                    bool watch = r[3] == "1" && r.Length > 7 && r[7] == "1";
                    bool sr = r.Length > 10 && r[10].Trim() == "1";     // 0.34 第 11 列 = 对局走桥接平台的房
                    roomBridge[r[0].Trim().ToUpperInvariant()] = sr;
                    roomPolicySource[r[0].Trim().ToUpperInvariant()] = home.Length > 0 ? home : cfg.Server.Trim();
                    var target = (watch ? "watch:" : "room:") + r[0] + (home.Length > 0 ? "@" + home : "");
                    bool isMpRoom;
                    string tgStr = ParseMpCandTag(r.Length > 11 ? r[11] : "", out isMpRoom);
                    if (isMpRoom)
                    {
                        roomMp[r[0].Trim().ToUpperInvariant()] = true;
                        roomMp["room:" + r[0].Trim().ToUpperInvariant()] = true;
                        roomMp[target] = true;
                    }
                    candTags[target] = tgStr + (away ? ";rk=1" : rkMp ? ";rk=2" : "");
                    roomFallback[r[0].Trim().ToUpperInvariant()] = r.Length > 10 && r[10].Trim() == "2";     // = 直连失败时走桥接
                    roomFbPid[r[0].Trim().ToUpperInvariant()] = ParseHostPidTag(r.Length > 11 ? r[11] : "");     // 多人房房主编号（hb=，桥接监听口跟着它）
                    // 新版房间满了 = 观众位也满了（观众算在房间人数里），不再标"观战"（以前点了经服务器转发看）
                    add(r[3] != "1" ? (sr ? "sroom" : "room") : watch && !isMpRoom ? "watch" : "full", (home.Length > 0 ? L.T("[互通] ", "[LINKED] ") : "") + title + r[1] + L.T("  地图 ", "  map ") + r[2]
                                + (r[3] == "1" ? L.T("  已满", "  full") : "") + L.T("  房间号 ", "  code ") + r[0],
                        target);
                    // 没满的房间记下能不能观战（"只观战"开着时点它 = 观战）；和 AI 对打时不再单列"观战"行
                    if (r[3] != "1") roomWatch["room:" + r[0] + (home.Length > 0 ? "@" + home : "")] = r.Length > 7 && r[7] == "1";
                }
            }
            else if (Mode == "lan")
            {
                foreach (var r in disc.Current())
                {
                    // 不列自己开的房间（同一台机器的每张网卡都会广播一份）
                    if (s != null && s.Role == "host" && r[0].EndsWith(":" + s.T.LocalPort) && (myIps.Contains(r[0].Substring(0, r[0].LastIndexOf(':'))) || r[0].StartsWith("127.0.0.")))
                        continue;
                    var addr = r[0].EndsWith(":" + Session.GamePort) ? r[0].Substring(0, r[0].LastIndexOf(':')) : r[0];
                    if (Blacklist.HidesRoom(r[6])) continue;
                    bool isMpRoom;
                    string tgStr = ParseMpCandTag(r.Length > 7 ? r[7] : "", out isMpRoom);
                    if (isMpRoom) roomMp[addr] = true;
                    candTags[addr] = tgStr;
                    // 满了、主机又认观战的房间标 watch（面板上能点"观战"），旧版主机的满房照旧 full（灰）
                    add(r[3] != "1" ? "room" : r[4] == "1" && !isMpRoom ? "watch" : "full",     // 同服务器大厅
                        r[1] + "  " + addr + L.T("  地图 ", "  map ") + r[2] + (r[3] == "1" ? L.T("  已满", "  full") : ""), addr);
                    if (r[3] != "1") roomWatch[addr] = r[4] == "1";
                }
            }
            if (Mode == "ai") return;     // 本地 AI 没有可加入的目标
            // 0.5.3：不再每次列可加入目标都去读剪贴板（定时读剪贴板是剪贴板窃取类木马的特征，杀毒软件会误报）。
            // 剪贴板只在玩家自己点的操作里读写：复制地址 / 房间号、导入排位密钥；地址可以在输入框里 Ctrl+V 粘贴
            foreach (var r in cfg.RecentOf(Mode))
                add("recent", L.T("最近：", "Recent: ") + (r.StartsWith("bridge:") ? Bridge.FriendName(Addr.BridgeId(r)) : r), r);
        }

        // 服务器大厅的房间号：6 位，字母表见服务端 newId
        static bool LooksLikeRoom(string s)
        {
            if (s == null || s.Length != 6) return false;
            foreach (var c in s.ToUpperInvariant()) if ("ABCDEFGHJKMNPQRSTUVWXYZ23456789".IndexOf(c) < 0) return false;
            return true;
        }

        ServerLink MyServerLink { get { var s = session; return s != null ? s.T as ServerLink : null; } }

        // 你的地址（发给朋友）：按连接方式挑
        string MyAddr() { return AddrOf(Mode, session); }

        // m = 连接方式，s = 那种方式的主机连接（等人的房间也用这个）
        string AddrOf(string m, Session s)
        {
            switch (m)
            {
                case "bridge": return Bridge.Ready ? Bridge.MyName + "  " + Bridge.Name + " ID " + Bridge.MyId : L.T("（桥接没连上）", "(bridge not connected)");
                case "server":
                case "ranked":
                    {
                        var sl = s != null ? s.T as IRoomLink : null;
                        if (cfg.Server.Length == 0) return L.T("（没填大厅服务器：设置里填，可自己架设）", "(no lobby server: set or host one)");
                        // 登记上了只显示房间号（朋友从列表 / 房间号加入，用不着 IP）；还没登记上才给 IP 直连的地址兜底
                        if (sl != null && s.Role == "host")
                            return sl.RoomId.Length > 0 ? L.T("房间号 ", "Room ") + sl.RoomId
                                   : L.T("正在登记到大厅 ", "Listing on ") + cfg.Server + L.T("  IP 直连 ", "  direct IP ") + PublicAddr();
                        return L.T("大厅 ", "Lobby ") + cfg.Server;
                    }
                case "ai": return L.T("本机 AI 对手（不联网）", "Local AI opponent (offline)");
                default:
                    {
                        // 局域网：真实网卡地址；装了 Tailscale / ZeroTier 再带上虚拟网卡地址
                        var lan = BestIp(0);
                        var vl = BestIp(1);
                        if (vl == null) return lan ?? L.T("（没找到局域网网卡）", "(no LAN adapter)");
                        return (lan != null ? lan + "  " : "") + L.T("虚拟 ", "VLAN ") + vl;
                    }
            }
        }

        // 复制给朋友的那一段：桥接平台只要平台账号 ID，其余是 IP（广域网带端口）
        string CopyAddr() { return CopyOf(Mode, session); }

        string CopyOf(string m, Session s)
        {
            switch (m)
            {
                case "bridge": return Bridge.Ready ? Bridge.MyId.ToString() : "";
                // 房间号；还没登记上（大厅服务器连不上）时复制 公网IP:端口，朋友用"输入 IP 直连"
                case "server": { var sl = s != null ? s.T as ServerLink : null; return sl == null ? "" : sl.RoomId.Length > 0 ? sl.RoomId : PublicAddr(); }
                case "ranked": { var sl = s != null ? s.T as IRoomLink : null; return sl == null ? "" : sl.RoomId; }     // 排位不能 IP 直连
                case "ai": return "";
                // 局域网：有虚拟网卡（Tailscale / ZeroTier）时复制它——要"发给朋友"的多半不在同一个路由器下，
                // 同一个路由器下的朋友在房间列表里直接能看到房间，用不着地址
                default: return BestIp(1) ?? BestIp(0) ?? "";
            }
        }

        // IP 直连用的地址：UPnP 拿到的公网 IP（没有就本机 IP）+ 设置里的端口。
        // UPnP 没拿到公网 IPv4、本机有公网 IPv6 时给 IPv6（"[v6]:端口"，多半比内网 IPv4 有用）
        string PublicAddr()
        {
            if (Upnp.PublicIp.Length == 0 && NetBind.V6)
            {
                var v6 = CachedV6();
                if (v6 != null) return Addr.Fmt(new IPEndPoint(v6, cfg.Port));
            }
            return (Upnp.PublicIp.Length > 0 ? Upnp.PublicIp : (BestIp(0) ?? L.T("公网IP", "public-IP"))) + ":" + cfg.Port;
        }
        static IPAddress CachedV6()
        {
            if ((DateTime.UtcNow - v6At).TotalSeconds > 30) { v6Cache = Addr.OutboundV6(); v6At = DateTime.UtcNow; }
            return v6Cache;
        }

        // "复制我的 IPv6 地址"：开着房就用房间真正监听的端口，没开房按这种方式会监听的端口；没有公网 IPv6 / 关了 IPv6 = ""
        string MyV6(Session s)
        {
            if (!NetBind.V6 || Mode == "ai" || Mode == "ranked" || Modes.IsBridge(Mode)) return "";
            if (s != null && s.Role != "host") return "";
            var v6 = CachedV6();
            if (v6 == null) return "";
            int port = s != null ? s.T.LocalPort : Modes.IsServer(Mode) ? cfg.Port : Session.GamePort;
            // 房间走桥接时（BridgeRoomLink / Bridge）没有 UDP 端口（LocalPort = 0），本机根本没监听，
            // 给出去的 "[v6]:0" 别人直连只会"认不出这个地址"——不给，面板就不显示复制按钮
            if (port <= 0) return "";
            return Addr.Fmt(new IPEndPoint(v6, port));
        }

        // 11-15 用户："联机界面加一项复制 ipv4 地址（没开 upnp 就提示需要成功开启 upnp 才能获取公开 ip 地址）"。
        // 本机只知道内网 IPv4，公网的只有 UPnP 成功时路由器报的那个（不去问外部服务）。只给服务器大厅的房主（IP 直连只有服务器大厅有）。
        // notPublic = "1"：路由器报的外网地址是内网 / 运营商 NAT 段（多层路由），朋友照这个连不进来——照样给，面板提醒
        string MyV4(Session s, out string notPublic)
        {
            notPublic = "";
            if (Mode != "server" || s == null || s.Role != "host") return "";
            IPAddress ip;
            if (Upnp.PublicIp.Length == 0 || Upnp.MappedPort == 0 || !IPAddress.TryParse(Upnp.PublicIp, out ip) || ip.AddressFamily != AddressFamily.InterNetwork) return "";
            var b = ip.GetAddressBytes();
            if (b[0] == 10 || b[0] == 127 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168)
                || (b[0] == 100 && b[1] >= 64 && b[1] < 128) || (b[0] == 169 && b[1] == 254) || b[0] == 0) notPublic = "1";
            return Upnp.PublicIp + ":" + Upnp.MappedPort;
        }

        static string BestIp(int score)
        {
            foreach (var r in IpRows()) if (r.Key == score) return r.Value[0];
            return null;
        }

        string AddrHint()
        {
            switch (Mode)
            {
                case "bridge":
                    return L.T("对方在你的好友列表里、也开着游戏和这个模组，选“桥接好友”即可看到你开的房。不用 IP、不用端口转发。",
                               "Your friend sees your room in their list (both need the game with this mod running). No IP or port forwarding needed.")
                           + (Bridge.Ready ? "" : "\n" + Bridge.Error);
                case "server":
                    return L.T("房间登记在大厅服务器上（右上角填地址）。加入时先试直连（打洞），" + ServerLink.Tries + " 次不通自动改走服务器中转。把房间号发给朋友也行。",
                               "Rooms are listed on the lobby server (address at top right). Joining tries a direct link first (hole punching); after " + ServerLink.Tries + " failures it relays through the server.")
                           + L.T("\n服务器连不上时：主机把路由器的 UDP " + cfg.Port + " 转发到本机（或勾 UPnP），朋友在\"加入\"里填 公网IP:端口 直连。",
                                 "\nIf the server is down: the host forwards UDP " + cfg.Port + " (or ticks UPnP); the friend enters public-IP:port to join directly.")
                           + (Upnp.Status.Length > 0 ? "\n" + Upnp.Status : "")
                           + (lobbyList.Error.Length > 0 ? "\n" + lobbyList.Error : "");
                case "ranked":
                    return L.T(GameInfo.RankedZh + (GameInfo.RankedZh == "排位" ? "" : "（排位）") + "：房间登记在大厅服务器上，和服务器大厅一样建房 / 加入，但只列排位房间；对局默认直连，按房间设置里的\"对局走桥接\"三档走（没装桥接扩展包时一律直连）。打完两边各报结果，对上才记分（Elo，每天同一对人记 3 场）；规则由服务器定（游戏内面板的\"房间设置\"里能看到）。",
                               "Ranked: rooms on the lobby server, host / join like the lobby server but only ranked rooms are listed. Matches go direct by default and follow the \"play over bridge\" setting (direct only without the bridge extension). Both sides report the result; it counts only if they agree (Elo, 3 rated matches per pair per day). The server sets the rules (see Room rules in the in-game panel).")
                           + (Rank.Me.Length > 0 ? "\n" + L.T("我的分数 ", "My rating ") + Rank.Me.Split('|')[0] : "")
                           + (Rank.Error.Length > 0 ? "\n" + Rank.Error : "")
                           + (lobbyList.Error.Length > 0 ? "\n" + lobbyList.Error : "");
                case "ai":
                    return L.T("和电脑里的 AI 打（照抄你的攻击属性和最大血量，武器 / 影之武装等在游戏内面板的\"AI 装备\"里选），不联网、不用别人。点\"开始 AI 对战\"后 AI 走到你身边，按 F1 开打。",
                               "Fight a computer opponent (copies your attack stats and max health; pick its gear in AI loadout in the in-game panel). Offline. Click \"Start AI battle\", then press F1 to fight.")
                           + L.T("\n勾\"同时开房等真人\"：打 AI 的同时用右边选的方式开一个房间，有人进来就结束 AI 对战、改成和他联机。",
                                 "\nTick \"Also host a room\" to host a room (method on the right) while fighting the AI; when someone joins, the AI battle ends and you play them.")
                           + (waitSes != null ? "\n" + L.T("等人的房间：", "Room: ") + AddrOf(waitMode, waitSes) : "");
                default:
                    return L.T("同一个路由器下，或两边装了同一个 Tailscale / ZeroTier 网络，房间会自动出现在列表里；也可以把地址发给朋友手动加入。",
                               "On the same router, or both on the same Tailscale / ZeroTier network, rooms show up in the list; or send your address.")
                           + "\n" + LocalIps();
            }
        }

        // 服务器大厅的排队要换连接：观战（WatchLink）轮到上场 → 带口令重新加入；客机被主机换下 → 改成观战连接
        void QueueSwitch()
        {
            var s = session;
            if (s == null) return;
            var wl = s.T as WatchLink;
            if (wl != null && wl.TurnToken != null && SpecCfg.NoQueue) wl.TurnToken = null;     // 只观战：服务器叫上场不理
            if (wl != null && wl.TurnToken != null && wl.SpecMode)
            {
                nextToken = wl.TurnToken;
                var room = wl.RoomId;
                NetLog.W("排队：轮到上场，用口令加入房间 " + room);
                StartSession("client", null, 0, room);
                return;
            }
            var sl = s.T as ServerLink;
            if (sl != null && s.Role == "spec" && sl.RoomId.Length > 0)
            {
                nextDown = true;
                var room = sl.RoomId;
                NetLog.W("排队：被换下场，改成观战房间 " + room);
                StartSession("spec", null, 0, room);
            }
        }
        static int ParseHostPidTag(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return 1;
            foreach (var part in raw.Split(';'))
            {
                int v;
                if (part.StartsWith("hb=", StringComparison.Ordinal) && int.TryParse(part.Substring(3), out v) && v > 0) return v;
            }
            return 1;
        }
        int FallbackHostPidOf(string room)
        {
            if (room == null) return 1;
            int at = room.IndexOf('@');
            var code = (at >= 0 ? room.Substring(0, at) : room).Trim().ToUpperInvariant();
            if (code.StartsWith("ROOM:")) code = code.Substring(5);
            int v;
            return roomFbPid.TryGetValue(code, out v) && v > 0 ? v : 1;
        }
        bool IsFallbackRoom(string room)
        {
            if (room == null) return false;
            int at = room.IndexOf('@');
            var code = (at >= 0 ? room.Substring(0, at) : room).Trim().ToUpperInvariant();
            if (code.StartsWith("ROOM:")) code = code.Substring(5);
            bool v;
            return roomFallback.TryGetValue(code, out v) && v;
        }
        bool IsBridgeRoom(string room)
        {
            if (room == null) return false;
            int at = room.IndexOf('@');
            var code = (at >= 0 ? room.Substring(0, at) : room).Trim().ToUpperInvariant();
            if (code.StartsWith("ROOM:")) code = code.Substring(5);
            bool v;
            return roomBridge.TryGetValue(code, out v) && v;
        }
        Opp OppAt(Dictionary<string, string> d)
        {
            string v;
            int i;
            if (!d.TryGetValue("who", out v) || !int.TryParse(v, out i)) i = 1;
            return i >= 1 && i <= recentOpp.Count ? recentOpp[i - 1] : null;
        }

        void NoteOpp(Session s)
        {
            if (s == null || s.Mode == "ai" || !s.PeerSeen) return;
            var t = s.T;
            var o = new Opp { Uid = s.Wire.PeerUid ?? "", Sh = s.Wire.PeerSh ?? "", Mode = s.Mode, Ver = s.Wire.PeerApp ?? "", Mt = s.LocalMt ?? "" };
            o.Nick = !string.IsNullOrEmpty(t.PeerNick) ? t.PeerNick : !string.IsNullOrEmpty(s.Wire.HelloNick) ? s.Wire.HelloNick : t.PeerName ?? "";
            ulong sid = t is BridgeLink ? ((BridgeLink)t).PeerBridgeId : t is BridgeRoomLink ? ((BridgeRoomLink)t).PeerBridgeId : 0;
            if (sid != 0 && o.Sh.Length == 0) o.Sh = Ident.BridgeHash(sid);     // 桥接平台验过的平台账号 ID，只留哈希（0.34）
            var rl = t as IRoomLink;
            if (rl != null) { o.Room = rl.RoomId ?? ""; o.Rk = rl.PeerRk ?? ""; }
            if (!o.HasId) return;
            var now = DateTime.UtcNow;
            var old = recentOpp.Find(x => x.Same(o));
            if (old == null) { o.First = now; old = o; }
            else
            {
                recentOpp.Remove(old);
                old.Merge(o);
            }
            old.Last = now;
            recentOpp.Insert(0, old);
            if (recentOpp.Count > OPP_MAX) recentOpp.RemoveAt(OPP_MAX);
        }
        void NoteMembers(Session s)
        {
            if (s == null || s.Mode == "ai") return;
            var ml = s.T as IMpLink;
            if (ml == null || ml.Mesh == null) return;
            var now = DateTime.UtcNow;
            if ((now - membersNotedAt).TotalSeconds < 2.0) return;
            membersNotedAt = now;
            foreach (var m in ml.Mesh.MemberIds())
            {
                var o = new Opp { Uid = m[1], Nick = m[2], Mode = s.Mode };
                var old = recentOpp.Find(x => x.Same(o));
                if (old != null) { old.Last = now; if (o.Nick.Length > 0) old.Nick = o.Nick; continue; }
                o.First = now; o.Last = now;
                recentOpp.Insert(0, o);
                if (recentOpp.Count > OPP_MAX) recentOpp.RemoveAt(OPP_MAX);
            }
        }

        void Tick()
        {
            var s = session;
            QueueSwitch();
            s = session;
            NoteOpp(s);
            NoteMembers(s);
            // 0.34 最近一起玩过：连着的真人连了 45 秒以上 / 已开打才记（本地 history.txt，不上传）
            if (s != null && s.Mode != "ai" && s.Role != "spec" && s.Connected && !s.Wire.PeerHidden && recentOpp.Count > 0 && recentOpp[0].HasId
                && ((DateTime.UtcNow - recentOpp[0].First).TotalSeconds >= 45 || (s.LocalMt ?? "").StartsWith("fight")))
                History.Note(recentOpp[0], s.Mode);
            // 0.34 从"最近"页连平台好友时临时切到了桥接平台方式：断开后切回原来的方式
            if (autoBridgeFrom != null && s == null) { var back = autoBridgeFrom; autoBridgeFrom = null; SetMode(back); }
            // 主机说我们在它的黑名单里：断开，别一直重连
            if (s != null && s.Role != "host" && s.Wire.Denied)
            {
                NetLog.W("被房主拒绝（在对方的黑名单里），断开");
                StopSession();
                Warn(L.T("被房主拒绝（你在对方的黑名单中）", "Refused by the host (you are on their blacklist)"));
                return;
            }
            var mRef = s != null && s.Role != "host" ? s.T as IMpLink : null;
            if (mRef != null && mRef.Mesh != null && mRef.Mesh.RefusedWhy != null)
            {
                string rmsg = !string.IsNullOrEmpty(mRef.Mesh.RefusedMsg) ? mRef.Mesh.RefusedMsg : L.T("被房主拒绝：", "Refused by the host: ") + mRef.Mesh.RefusedWhy;
                NetLog.W("多人房断开：" + rmsg);
                StopSession();
                Warn(rmsg);
                return;
            }
            var mpDenied = s != null && s.Role != "host" ? s.MpDeniedMsg : null;
            if (!string.IsNullOrEmpty(mpDenied))
            {
                NetLog.W("被房主/服务器拒绝（" + mpDenied + "），断开");
                StopSession();
                Warn(mpDenied);
                return;
            }
            var fLocal = Path.Combine(dir, "state_local.txt");
            var gp = GamePipe.For(dir);      // 走管道时 state_local.txt 不再更新
            bool gameOn = (gp != null && gp.Connected) || File.Exists(fLocal) && (DateTime.Now - File.GetLastWriteTime(fLocal)).TotalSeconds < 3;
            var w = waitSes;
            // 排位：在排位方式下（或正连着排位房间 / AI 对练同时开着排位等人的房间）往来；不在时也每 30 秒问一下服务器开没开排位（决定列不列这个标签）
            Consent.ServerAddr = cfg.Server ?? "";     // 0.34：server / ranked 的同意绑定地址
            // w 是 AI 等人房间：排位房要先把账号在服务器登记好（RHELLO / RREG 才会走），所以打开开关、选了排位就按"在用排位"问
            bool rankWant = Mode == "ranked" || (s != null && s.Mode == "ranked") || (w != null && w.Mode == "ranked")
                         || MpRankOn || RankView || (cfg.AiRoom && cfg.AiRoomMode == "ranked");
            if (Consent.Has("play"))     // 0.34 评审：没同意过任何一项就不向服务器发包（RTOP 探测也不发）；RHELLO 带昵称 / pid，要同意过 ranked
                Rank.Poll(cfg.Server, cfg.Name, rankWant && Consent.Has("ranked") && !cfg.Safe, s);
            // 排位的等人房间刚才没开成（排位还在探测 / 账号还没登记好）：每 5 秒再看一次，就绪了自动开
            if (waitRankPending && DateTime.UtcNow >= waitRankAt && RankWaitReady)
            {
                waitRankAt = DateTime.UtcNow.AddSeconds(RankWaitEvery);
                StartWait();
            }
            cfgFetch.Poll(cfg.Server, dir);     // 数值表：面板点了 cfgfetch 才向服务器要（0.34）
            online.Server = cfg.Server ?? ""; online.Dir = dir; online.Allowed = !cfg.Safe && Consent.Has("online"); online.Start();     // 12-21 在线模式：游戏经 ol_out.txt 说开不开
            Ext.LocalOnly = cfg.Safe; Ext.Tick();     // X2 插件每轮一次；安全模式下插件的 send 一律拒
            EnforceLevel();
            if (ShownKey != shownSupport && !modeBox.DroppedDown)
            {
                if (Mode == "ranked" && Rank.Support == 0 && s == null)
                {
                    lastLog = DateTime.Now.ToString("HH:mm:ss ") + L.T("此大厅服务器未开启" + GameInfo.RankedLongZh + "，换回服务器大厅", "This lobby server has no ranked mode; back to the lobby server");
                    cfg.Mode = "server"; cfg.Save();
                }
                ApplyLang();     // 重填连接方式下拉框（里面会再调 Tick，shownSupport 已经更新，不会再进来）
                if (!IsHandleCreated) Tick();
                return;
            }
            if (Modes.IsBridge(Mode) || (w != null && Modes.IsBridge(waitMode)) || (cfg.BridgeFriends && Bridge.Ready)) Bridge.Pump();
            if (w != null && s != null)
            {
                w.LocalMap = s.LocalMap;     // 等人的房间不读游戏的包，地图跟 AI 对战那边（房间列表里显示）
            }
            BuildCands();
            ipsBox.Text = MyAddr() + Environment.NewLine + AddrHint().Replace("\n", Environment.NewLine);
            lblJoin.Text = Modes.IsBridge(Mode) ? L.T("加入：桥接 ID", "Join: bridge ID")
                         : Modes.IsServer(Mode) ? L.T("加入：房间号", "Join: room code") : L.T("加入：主机 IP[:端口]", "Join: host IP[:port]");
            bool srvMode = Modes.IsServer(Mode);
            bool aiMode = Mode == "ai";
            srvBox.Visible = srvMode;
            aiBox.Visible = aiMode;
            portBox.Visible = upnpBox.Visible = !srvMode && !aiMode;
            aiRoomBox.Visible = aiRoomModeBox.Visible = aiMode;
            lblPort.Text = srvMode ? L.T("大厅", "Lobby") : aiMode ? "AI" : L.T("端口", "Port");
            if (s != null)
            {
                var t = s.T;
                var gpr = GamePipe.For(dir);
                var remote = gpr != null && gpr.Connected ? (gpr.LastRemote != null ? Kv.Parse(gpr.LastRemote) : null)
                                                         : Kv.Read(Path.Combine(dir, "state_remote.txt"));
                string rmap;
                if (remote != null && remote.TryGetValue("map", out rmap)) s.RemoteMap = rmap;
                var role = s.Role == "host" ? L.T("主机", "Host") : L.T("客机", "Client");
                var nick = !string.IsNullOrEmpty(t.PeerNick) ? t.PeerNick : t.PeerName;
                var who = nick.Length > 0 ? nick + " " : "";
                var conn = s.Connected ? L.T("已连接 ", "Connected ") + who + t.PeerStr
                                       : (s.Role == "host" ? L.T("等待对方…", "Waiting for opponent…") : L.T("连接中… ", "Connecting… ") + who + t.PeerStr);
                var warn = "";
                if (s.Connected && s.RemoteMap != "?" && s.RemoteMap != s.LocalMap)
                    warn = L.T("\n⚠ 两边不在同一张地图：你在 " + s.LocalMap + "，对方在 " + s.RemoteMap + "。请先去同一张地图",
                               "\n⚠ Different maps: you are on " + s.LocalMap + ", opponent on " + s.RemoteMap + ". Go to the same map first");
                var sl = t as IRoomLink;
                if (sl != null) conn += "  [" + RouteName(sl.Route) + "]" + (sl.Error.Length > 0 ? "\n" + sl.Error : "");
                // v0.22.0：签名 / 被拒数 / 可靠事件统计；版本不一致、密码对不上时的提示
                var hint = s.Wire.Hint();
                if (hint.Length > 0) warn += "\n⚠ " + hint;
                status.Text = role + " · " + Modes.Name(s.Mode) + (t.LocalPort > 0 ? L.T("，端口 ", ", port ") + t.LocalPort : "") + "\n" + conn
                              + L.T("\n收包 ", "\nRecv ") + s.RxSeen + L.T("  丢包 ", "  Lost ") + t.Gap
                              + "  ping " + (t.PingMs >= 0 ? Kv.F(t.PingMs, "0") + "ms" : "-")
                              + (s.Wire.Signed ? L.T("  签名开 ", "  Signed ") : "  ") + s.Wire.RejText() + "\n" + s.Rel.StatText() + "\n"
                              + (gameOn ? L.T("游戏运行中，地图 ", "Game running, map ") + s.LocalMap : L.T("游戏未运行 / 未读档", "Game not running / no save loaded")) + warn
                              + (w != null ? L.T("\n同时开着房间等真人（", "\nAlso hosting a room (") + Modes.Name(waitMode) + L.T("）", ")") : "");
            }
            else
            {
                status.Text = L.T("未连接。当主机点“创建房间”；加入别人就填地址点“加入”，或双击下面的一行。\n",
                                  "Not connected. To host, click \"Create room\". To join, enter the address and click \"Join\", or double-click a row below.\n")
                              + (gameOn ? L.T("游戏运行中", "Game running")
                                        : L.T("游戏未运行 / 未读档（先开游戏也行，后开也行）", "Game not running / no save loaded (start it before or after, either works)"));
            }
            logLabel.Text = lastLog;

            // 主机 / 客机互斥：联机中只能"断开"，其余入口灰掉；没联机时"断开"灰掉
            bool busy = s != null;
            hostBtn.Enabled = joinBtn.Enabled = ipBox.Enabled = nameBox.Enabled = roomList.Enabled = modeBox.Enabled = secretBox.Enabled = !busy;
            portBox.Enabled = upnpBox.Enabled = !busy && Modes.IsServer(Mode);
            srvBox.Enabled = !busy;
            stopBtn.Enabled = busy;
            if (s == null)
            {
                roleBig.Text = L.T("未联机", "OFFLINE"); roleBig.ForeColor = Color.Gray;
                roleSub.Text = "";
            }
            else
            {
                bool host = s.Role == "host";
                roleBig.Text = host ? L.T("主  机", "HOST") : L.T("客  机", "CLIENT");
                roleBig.ForeColor = host ? Color.FromArgb(30, 110, 220) : Color.FromArgb(140, 60, 200);
                roleSub.Text = s.Connected ? L.T("● 已连接", "● Connected")
                                           : (host ? L.T("○ 等待对方加入…", "○ Waiting for a player…") : L.T("○ 正在连接主机…", "○ Connecting to host…"));
                roleSub.ForeColor = s.Connected ? Color.FromArgb(20, 150, 60) : Color.FromArgb(200, 120, 0);
            }

            roomList.BeginUpdate();
            roomList.Items.Clear();
            foreach (var c in cands) roomList.Items.Add(c[1]);
            if (cands.Count == 0)
            {
                if (Mode == "lan" && !disc.Ok)
                    roomList.Items.Add(L.T("（房间发现端口 27016 被占用，只能手动输入 IP）", "(Room discovery port 27016 is in use; enter the IP manually)"));
                else if (Mode == "bridge")
                    roomList.Items.Add(Bridge.Ready ? L.T("（没有好友在玩" + GameInfo.GameZh + "并开着房）", "(No friend is playing and hosting)") : "(" + Bridge.Error + ")");
                else if (Modes.IsServer(Mode) && lobbyList.Error.Length > 0)
                    roomList.Items.Add("(" + lobbyList.Error + ")");
                else
                    roomList.Items.Add(s != null && s.Role == "host"
                        ? L.T("（你正在当主机；这里只列别人开的房间）", "(You are hosting; only other people's rooms are listed here)")
                        : L.T("（没发现房间。手动输入地址，或者复制到剪贴板）", "(No rooms found. Enter the address, or copy it to the clipboard)"));
            }
            roomList.EndUpdate();
            WriteLobby(true);
            AutoExit(gameOn);
        }

        static string RouteName(string r)
        {
            if (r == "relay") return L.T("服务器中转", "server relay");
            if (r == "bridge") return L.T("桥接", "bridge");                                               // 排位
            if (r == "bridgewait") return L.T("正在经桥接连接", "connecting via bridge");
            if (r == "join") return L.T("向大厅服务器报到", "joining via the lobby server");
            if (r == "direct") return L.T("直连", "direct");
            if (r == "wait") return L.T("等人加入", "waiting");
            if (r == "punch") return L.T("正在打洞", "punching");
            if (r.StartsWith("punch")) return L.T("直连第 " + r.Substring(5) + "/" + ServerLink.Tries + " 次", "direct try " + r.Substring(5) + "/" + ServerLink.Tries);
            return r;
        }

        static string Clean(string v) { return (v ?? "").Replace("\r", " ").Replace("\n", " ").Replace("|", "/"); }

        // net\lobby.txt：给游戏内联机面板（main.lua 的 NETUI）看
        void WriteLobby(bool alive)
        {
            var s = session;
            var sb = new StringBuilder();
            Action<string, string> kv = (k, v) => sb.Append(k).Append('=').Append(Clean(v)).Append('\n');
            kv("alive", alive ? Kv.F(Link.UnixNow(), "0.0") : "0");
            kv("ver", "1");
            kv("lang", L.En ? "en" : "zh");
            kv("mode", Mode);
            kv("role", s == null ? "none" : s.Role);
            Ext.Status(kv);     // X2 extp= / x.<名>.<k>=
            kv("connected", s != null && s.Connected ? "1" : "0");
            kv("peer", s == null ? "" : s.T.PeerStr);
            bool sMp = s != null && ((s.Role == "host" && MpCfg.Max >= 2) || s.MpJoin);
            kv("mp", sMp ? "1" : "0");
            var mhW = sMp ? (s.T as IMpLink) : null;
            kv("mpn", mhW != null ? (s.Role == "host" ? (mhW.MpPlayers().Count + 1).ToString() : mhW.MpSeen.ToString()) : "0");
            kv("mphostaddr", sMp ? s.VisibleMpHostAddr() : "");
            // 对方昵称优先；还没收到（或对方是旧版）时桥接平台用桥接平台名字，直连为空（面板退回显示地址）
            var pn = s == null ? "" : (!string.IsNullOrEmpty(s.T.PeerNick) ? s.T.PeerNick : s.T.PeerName);
            var psl = s != null && s.Mode == "ranked" ? s.T as IRoomLink : null;
            var ptitle = psl != null ? Rank.TitleOf(psl.PeerRk) : "";       // 对方是排位：昵称前加称号（称号只由服务器给）
            kv("peername", ptitle.Length > 0 && pn.Length > 0 ? "【" + ptitle + "】" + pn : pn);
            kv("ping", s != null && s.T.PingMs >= 0 ? Kv.F(s.T.PingMs, "0") : "-1");
            kv("port", s == null ? "0" : s.T.LocalPort.ToString());
            kv("myaddr", MyAddr());
            kv("myv6", MyV6(s));     // 有公网 IPv6 时给面板"复制我的 IPv6 地址"（空 = 没有 / 关了）
            { string v4np; kv("myv4", MyV4(s, out v4np)); kv("myv4np", v4np); }     // 11-15 UPnP 拿到的公网 IPv4:端口（空 = 没开 / 没成功）；myv4np=1 路由器报的不是公网地址
            kv("name", cfg.Name);
            kv("cfgport", cfg.Port.ToString());
            kv("upnpon", cfg.Upnp ? "1" : "0");
            kv("relayon", cfg.Relay ? "1" : "0");
            kv("maxspec", cfg.MaxSpec.ToString());     // 房间设置：观战人数上限
            kv("specnoq", SpecCfg.NoQueue ? "1" : "0");     // 只观战、不排队
            kv("hostspec", HostSpecCfg.On ? "1" : "0");
            kv("roomrules", s != null && !string.IsNullOrEmpty(s.RoomRulesStr) ? s.RoomRulesStr : (s != null && s.Role == "host" ? s.FormatRoomRules() : ""));
            // 联机省流：dz = 我当主机时的设置；dzhost = 主机的设置（客机看到的，-1 = 主机没说 / 旧版）；dzact = 这次连接实际在省流
            kv("dz", DzCfg.On ? "1" : "0");
            kv("dzhost", s == null ? "-1" : (s.Role == "host" ? (DzCfg.On ? "1" : "0") : s.T.Wire == null ? "-1" : s.T.Wire.PeerDzHost.ToString()));
            kv("dzact", s != null && s.DzActive ? "1" : "0");
            kv("dzwhy", s == null ? "" : s.DzWhy);
            kv("hasai", LocalAiSupport.Has ? "1" : "0");
            kv("gamesrc", GameInfo.Source);         // 0.5：游戏名字 / 协议名从哪来（default = 没读到适配 manifest，用的是 4net 中性名）
            kv("aisrc", LocalAiSupport.SourceName);     // 0.5：本地 AI 从哪来（none / built-in / plugin:<文件名> / plugin-failed:<原因>）
            kv("mpai", s == null ? "0" : s.MpAiActiveCount.ToString());
            kv("ailevel", cfg.AiLevel.ToString());
            cfg.AiLoad.LobbyKv(kv);                 // AI 装备（面板按这些值标出当前选的是哪个）；键名归游戏适配（F5）
            // AI 对战时同时开房等真人：开关、开房方式、房间开着没有（aiwait=1）、房间地址（服务器大厅 = 房间号）
            var w = waitSes;
            kv("airoom", cfg.AiRoom ? "1" : "0");
            kv("airoommode", cfg.AiRoomMode);
            kv("aiwait", w != null ? "1" : "0");
            kv("aiwaitaddr", w != null ? AddrOf(waitMode, w) : "");
            // v0.22.0：联机密码只告诉游戏"设没设"，不写密码本身；rej = 被拒的包数；hint = 版本 / 密码对不上的提示
            kv("secret", cfg.Secret.Length > 0 ? "1" : "0");
            kv("rej", s != null ? s.Wire.Rejected.ToString() : "0");
            kv("hint", s != null ? s.Wire.Hint(true) : "");     // 短句（面板一行放得下）；窗口里是长句
            kv("app", Proto.App);
            kv("modes", string.Join(",", ShownModes));      // 面板只显示联机程序有的方式（发布版没有桥接平台两种）
            // 服务器大厅：srv = 设置里的地址；route = 线路（direct 直连 / relay 中转 / punch1..3 第几次直连 / wait 主机等人）；
            // room = 自己开的房间号；srverr = 服务器那边的问题（没回应 / 没这个房间），面板没联机时也要能看到
            var sl = s != null ? s.T as IRoomLink : null;
            kv("srv", cfg.Server);
            kv("route", sl != null ? sl.Route : "");
            kv("room", sl != null ? sl.RoomId : "");
            kv("srverr", !Modes.IsServer(Mode) ? "" : sl != null ? sl.Error : lobbyList.Error);
            kv("bridge", Bridge.Ready ? "ok" : (Mode == "bridge" ? Bridge.Error : "off"));
            kv("bridgesvc", Bridge.Name);     // F4c-2 桥接服务的显示名（桥接 DLL 握手报的；面板文案用）
            // 桥在不在（游戏里的桥接 DLL 开了管道 / 已连上）。0.34 起 modes= 不列 bridge，面板以前拿 hasMode("bridge") 判断
            // "对局走桥接平台 / 显示平台好友 / 自检"三行显不显示 = 永远不显示；改看这一项
            kv("bridgeav", Modes.ShowBridge && Bridge.Available ? "1" : "0");
            // 0.34 "最近"页：开关 + 行（hn / h<i> = <hist|friend>|<来源>|<时间 unix>|<昵称>|<现在能加入的目标，没有 = ->）
            kv("bridgefriends", cfg.BridgeFriends ? "1" : "0");
            kv("hide", cfg.Hide ? "1" : "0");
            kv("hideip", cfg.HideIp ? "1" : "0");
            kv("bridgeroom", cfg.BridgeMode.ToString());     // 0 关闭 / 1 直连失败时走桥接 / 2 一直桥接     // 0.34 房间设置"对局走 " + Bridge.Svc
            // 安全模式：olevel 2 = 全关（只留局域网 / 本地 AI）；omsg 原因；safe 开关。（服务器下线标志 L1 X3 删了，olevel 不再有 1）
            kv("olevel", cfg.Safe ? "2" : "0");
            kv("omsg", cfg.Safe ? SafeMsg() : "");
            kv("safe", cfg.Safe ? "1" : "0");
            var hist = RecentRows();
            kv("hn", hist.Count.ToString());
            for (int i = 0; i < hist.Count; i++) sb.Append('h').Append(i + 1).Append('=').Append(hist[i]).Append('\n');
            var frows = FriendRows();     // 桥接好友页
            kv("fn", frows.Count.ToString());
            for (int i = 0; i < frows.Count; i++) sb.Append('f').Append(i + 1).Append('=').Append(frows[i]).Append('\n');
            // 0.34 数值表（手动获取）：cfgst = 上次获取的结果；cfgh / cfgat = 本地缓存 srvcfg.txt 的哈希 / 时间
            kv("cfgst", cfgFetch.Status);
            kv("cfgh", cfgFetch.Have);
            kv("cfgat", cfgFetch.HaveAt.ToString());
            kv("olst", online.Status);     // 12-21 在线模式状态（面板标题栏按钮的提示）
            kv("oln", online.Near.ToString());
            kv("upnp", Upnp.Status);
            kv("err", (DateTime.UtcNow - lastErrAt).TotalSeconds < 10 ? lastErr : "");
            kv("msg", lastLog);
            kv("ack", ack ?? "");
            // 房间列表还在取第一份：面板显示"正在获取房间…"（局域网 / 平台好友是现成的，不用等）
            kv("listing", Modes.IsServer(Mode) ? (lobbyList.Listing ? "1" : "0") : "0");
            kv("shown", Visible ? "1" : "0");
#if AOT
            kv("win", "0");     // 游戏进程里的 DLL 没有窗口：面板不显示"打开电脑上的联机窗口"
#else
            kv("win", "1");
#endif
            kv("rksup", Rank.Support.ToString());     // 这台服务器有没有排位：-1 还不知道 / 0 没有 / 1 有（不在排位方式下也报）
            if (cfg.RankClassic) kv("rankclassic", "1");
            Rank.WriteLobby(sb, Mode == "ranked" || MpRankOn, RankView);     // rk / rkme / rkrules / rktop / rkt1..
            // 最近的对手 opN = <已拉黑 0/1>|<连接方式>|<几秒前>|<昵称>；黑名单 blN = <连接方式>|<拉黑时间 unix>|<昵称或标识>；rpt = 举报结果
            kv("opn", recentOpp.Count.ToString());
            for (int i = 0; i < recentOpp.Count; i++)
            {
                var o = recentOpp[i];
                sb.Append("op").Append(i + 1).Append('=').Append(Blacklist.Has(o) ? "1" : "0").Append('|').Append(o.Mode).Append('|')
                  .Append((long)(DateTime.UtcNow - o.Last).TotalSeconds).Append('|').Append(Clean(o.Nick.Length > 0 ? o.Nick : o.Uid)).Append('\n');
            }
            var bl = Blacklist.Snapshot();
            kv("bln", bl.Count.ToString());
            for (int i = 0; i < bl.Count && i < 40; i++)
                sb.Append("bl").Append(i + 1).Append('=').Append(Clean(bl[i].Mode)).Append('|').Append(bl[i].At).Append('|')
                  .Append(Clean(bl[i].Nick.Length > 0 ? bl[i].Nick : bl[i].Uid.Length > 0 ? bl[i].Uid : bl[i].Sh)).Append('\n');
            // v0.19.1：8 → 40（跟大厅服务器一次给的上限一样），游戏内面板的"房间列表"页自己分页
            int n = Math.Min(cands.Count, 40);
            kv("n", n.ToString());
            // 目标行自己拼：kv 会把 | 换掉
            for (int i = 0; i < n; i++)
            {
                sb.Append('t').Append(i + 1).Append('=').Append(cands[i][0]).Append('|').Append(Clean(cands[i][1])).Append('|').Append(Clean(cands[i][2])).Append('\n');
                string tg;
                if (!candTags.TryGetValue(cands[i][2], out tg) || string.IsNullOrEmpty(tg)) tg = "k=1v1";
                sb.Append("tg").Append(i + 1).Append('=').Append(tg).Append('\n');
            }
            GamePipe.Out(Path.Combine(dir, "lobby.txt"), sb.ToString());      // 连着管道只在内存里（开着文件镜像才写盘）
        }
        void AutoExit(bool gameOn)
        {
            if (!bg || NoAutoExit) return;
            bool running = gameOn;
            if (!running) running = GameInfo.GameRunning();     // F5：游戏进程名由适配给
            if (running) { noGameSince = DateTime.MinValue; return; }
            if (noGameSince == DateTime.MinValue) noGameSince = DateTime.UtcNow;
            else if ((DateTime.UtcNow - noGameSince).TotalSeconds > 3) Quit();
        }
        public void Quit()
        {
            Ext.ShutdownAll();     // X2
            if (quitting) return;
            // v0.18.7：先立标志再 Close。19:05 实测窗口打开过时关不掉：Close → FormClosing → StopSession → Tick
            // → AutoExit → Quit 又 Close 一次（窗口正在关）→ 抛异常、这次关闭被取消，进程一直挂着，桥接平台不让重开游戏
            quitting = true;
            if (Visible) { Close(); return; }
            timer.Stop(); cmdTimer.Stop(); StopSession(); disc.Close(); lobbyList.Close(); cfgFetch.Close(); online.Close(); Bridge.Shutdown();
            WriteLobby(false);
            Application.ExitThread();
        }
        static List<KeyValuePair<int, string[]>> IpRows()
        {
            lock (ipRowsLock)
            {
                if (ipWatch == 0)
                {
                    try
                    {
                        NetworkChange.NetworkAddressChanged += delegate { ipRowsDirty = true; };
                        NetworkChange.NetworkAvailabilityChanged += delegate { ipRowsDirty = true; };
                        ipWatch = 1;
                    }
                    catch (Exception) { ipWatch = -1; }
                }
                bool stale = ipRowsDirty || ipRowsCache == null || (ipWatch != 1 && (DateTime.UtcNow - ipRowsAt).TotalSeconds > 30);
                if (stale)
                {
                    ipRowsDirty = false;
                    ipRowsCache = IpRowsScan();
                    ipRowsAt = DateTime.UtcNow;
                }
                return new List<KeyValuePair<int, string[]>>(ipRowsCache);
            }
        }
        static List<KeyValuePair<int, string[]>> IpRowsScan()
        {
            var rows = new List<KeyValuePair<int, string[]>>();
            var ov6 = NetBind.V6 ? CachedV6() : null;
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    var props = ni.GetIPProperties();
                    bool gw = false;
                    foreach (var g in props.GatewayAddresses)
                        if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) gw = true;
                    var tag = (ni.Name + " " + ni.Description).ToLowerInvariant();
                    foreach (var ua in props.UnicastAddresses)
                    {
                        // 公网 IPv6 只列系统往外发包用的那一个（一张网卡常有固定 + 临时好几个，主机回包用的是这个）；
                        // 排在虚拟局域网后面，BestIp(0/1) 不会挑到它。链路本地 / 内网 IPv6 跨网用不上，不列
                        if (ua.Address.AddressFamily == AddressFamily.InterNetworkV6)
                        {
                            if (ov6 != null && ua.Address.Equals(ov6))
                                rows.Add(new KeyValuePair<int, string[]>(3, new[] { "[" + ua.Address + "]", ni.Name }));
                            continue;
                        }
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        var a = ua.Address.ToString();
                        if (a.StartsWith("169.254.")) continue;
                        int score = 5;
                        if (tag.Contains("vmware") || tag.Contains("virtualbox") || tag.Contains("vethernet") || tag.Contains("hyper-v")) score = 9;
                        else if (tag.Contains("tailscale") || tag.Contains("zerotier") || Addr.IsVirtualLan(a)) score = 1;
                        else if (gw) score = 0;
                        rows.Add(new KeyValuePair<int, string[]>(score, new[] { a, ni.Name }));
                    }
                }
            }
            catch (Exception) { }
            rows.Sort((x, z) => x.Key.CompareTo(z.Key));
            return rows;
        }

        static string LocalIps()
        {
            var parts = new List<string>();
            foreach (var r in IpRows())
            {
                var note = r.Key == 0 ? L.T("（局域网）", " (LAN)")
                         : r.Key == 1 ? L.T("（虚拟局域网）", " (virtual LAN)")
                         : r.Key == 3 ? L.T("（IPv6，朋友可用 [地址]:端口 直连）", " (IPv6: friends can join with [address]:port)")
                         : r.Key == 9 ? L.T("（虚拟机网卡，一般用不上）", " (VM adapter, usually not useful)") : "";
                parts.Add(r.Value[0] + "  " + r.Value[1] + note);
            }
            return parts.Count > 0 ? string.Join(Environment.NewLine, parts) : "?";
        }
    }
}
