// ServerLobby.cs 拆出来的部分（拆分大文件，docs/SPLIT_FILES.md）：代码原样搬过来，没改。
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ForNet
{
    partial class ServerLink
    {

        void Punch(DateTime now, string what)
        {
            if ((now - lastPunch).TotalSeconds < 0.2 || sid == null) return;
            lastPunch = now;
            foreach (var c in cands) Raw(what, c);
        }

        void HostTick(DateTime now)
        {
            if (isMpHost) MpPlayers();
            bool skipReg = false;
            if (!rehostConfirmed && !string.IsNullOrEmpty(rehostOldSid))
            {
                // 等待 / 申请中不发登记：新密钥服务器还不认识，这时登记会另开一个房间
                if (now < rehostDue) skipReg = true;
                else if ((now - rehostSent).TotalSeconds >= 2.0)
                {
                    NetLog.W("换房主未收到服务器确认（可能旧版服务器），改成重新登记房间");
                    rehostConfirmed = true;
                    roomId = "";
                    lastReg = DateTime.MinValue;
                }
                else
                {
                    if ((now - rehostLastTx).TotalSeconds >= 0.5) { rehostLastTx = now; SendRehost(); }
                    skipReg = true;
                }
            }
            if (!skipReg && (now - lastReg).TotalSeconds > 2)
            {
                lastReg = now;
                int listedCur = MpMesh.Listed(mesh, MpCount + 1);     // 对局外 AI 不算人数（真人来了会挤掉 AI）
                bool full = isMpHost ? (listedCur >= MpMax) : (now - lastFromPeer).TotalSeconds < 3;
                if (!regLogged) { regLogged = true; NetLog.W("开始登记房间：大厅服务器 " + ServerDiag + "，本机内网 " + NetLog.Ip(LobbyServer.LocalAddr(LocalPort)) + "，允许中转 " + (AllowRelay ? "是" : "否") + "（每 2 秒一次）"); }
                bool mpFb = MpFbHost || (isMpHost && MpAlwaysBridge && mesh != null && FallbackMyId != 0);     // 桥暂不可用也保留强制策略，不能谎报成直连房
                string mpExtra = isMpHost ? ("|" + (mpFb ? (MpAlwaysBridge ? "1" : "2") : "0") + "|" + MpMax + "|" + listedCur + "|" + LobbyServer.Clean(MpTag + MpMesh.ListedTag(mesh) + (mpFb && mesh.MyPid > 1 ? ";hb=" + mesh.MyPid : ""))) : "";
                Raw(WireTag.S + "|REG|" + key + "|" + LobbyServer.Clean(name) + "|" + LobbyServer.Clean(MapOf()) + "|" + (full ? "1" : "0")
                    + "|" + LobbyServer.LocalAddr(LocalPort) + "|" + (AllowRelay ? "1" : "0")
                    + (RankPid != null ? "|1|" + RankPid + "|" : "|0||") + ((fb != null && !isMpHost) || mpFb ? FallbackMyId.ToString() : "") + "|" + (SpecCfg.Max > 0 ? "1" : "0") + "|" + SpecCfg.Max + "|" + (AiRoom ? "1" : "0")
                    + "|" + Ident.MyRoomHash + (isMpHost ? mpExtra : fb != null ? "|2" : ""), server);
                if (pick.Answered && pick.Other != null && !string.IsNullOrEmpty(roomId)) Raw(WireTag.S + "|ALT|h|" + key, pick.Other);     // 另一族也报到（客机那一族和我不一样时服务器介绍这个）     // 第 11 段 = 主机桥接 ID、第 16 段 = 2（直连失败时走桥接）；桥接监听没开就不带； 多人房第 16 段固定 0（一律直连）、17–19 段 = 上限 / 人数 / 标签     // 第 12 段 = 认观战（排位房间服务器不给看），第 13 段 = 人数上限； 第 15 段 = 主机标记
                if (lastFromServer == DateTime.MinValue ? (now - attemptAt).TotalSeconds > 5 : ServerQuiet)
                    error = L.T("大厅服务器没回应：", "The lobby server is not answering: ") + LobbyServer.Show(ServerName, server);
            }
            if (isMpHost)
            {
                if ((now - lastPunch).TotalSeconds >= 0.2)
                {
                    lastPunch = now;
                    var expired = new List<string>();
                    foreach (var kv in mpPunches)
                    {
                        if (now < kv.Value.Until)
                        {
                            var b = Kv.Utf8.GetBytes(WireTag.P + "PUNCH\nsid=" + kv.Value.Sid + "\n");
                            if (kv.Value.Pub != null) Raw(b, kv.Value.Pub);
                            if (kv.Value.Local != null && !kv.Value.Local.Equals(kv.Value.Pub)) Raw(b, kv.Value.Local);
                            if (kv.Value.Alt != null) Raw(b, kv.Value.Alt);
                        }
                        else expired.Add(kv.Key);
                    }
                    for (int i = 0; i < expired.Count; i++) mpPunches.Remove(expired[i]);
                }
                return;
            }
            // 收到客机的包之后也接着打：带 ack=1 告诉客机"你的包我收到了"（客机靠它确认双向通）
            if (!relay && now < punchUntil) Punch(now, WireTag.P + "PUNCH\nsid=" + sid + "\n" + (peer != null ? "ack=1\n" : ""));
            if (sid != null && peer == null && !relay && now >= punchUntil && !punchEndLogged)
            {
                punchEndLogged = true;
                NetLog.W("打洞时间到了，还没收到客机的包（不在候选里的包 " + unknownPkts + " 个）：等客机重试或改走中转");
            }
            // 对方走了：清掉，等下一个人
            if ((peer != null || relay || bridged) && (now - lastFromPeer).TotalSeconds > LostAfter)
            {
                log(L.T("对方 " + LostAfter + " 秒没动静，房间重新开放", "No packets for " + LostAfter + " s, room open again"));
                NetLog.W("对方 " + LostAfter + " 秒没动静，房间重新开放（之前" + (bridged ? "经桥接" : relay ? "经中转，中转收包 " + relayRx + " 个" : "直连 " + NetLog.Ip(peer))
                         + "，这个会话收状态包 " + rx.Rx + " 个）");
                peer = null; relay = false; relayOk = false; sid = null; cands.Clear();
                if (bridged || buUp || buAsked) CloseFb();     // 关掉这条桥接连接，下一轮 EnsureHostFb 重开监听
                BuReset();
            }
        }

        void ClientTick(DateTime now)
        {
            if (serverRoom)
            {
                // 服务器房：每 1 秒重发一次 JOIN（掉线 / 服务器重启后自动回来），不再走原来的打洞 / 中转状态机
                if ((now - lastSrvJoin).TotalSeconds > 1.0)
                {
                    lastSrvJoin = now;
                    sendSrv(WireTag.S + "|JOIN|" + roomId + "|" + LobbyServer.LocalAddr(LocalPort)
                        + (serverToken.Length > 0 ? "||" + serverToken : ""));     // 第 6 段 = 会话口令（换端口重新握手用）
                }
                if (mesh != null)
                {
                    // 直连 5 秒还没通：请服务器替这一对中转（服务器开 --relay 才同意）
                    var pids = mesh.Pids();
                    for (int i = 0; i < pids.Count; i++)
                    {
                        var p = mesh.Get(pids[i]);
                        if (p == null || p.DirectVerified) continue;
                        if ((now - p.BornAt).TotalSeconds < 5.0 || srvRelayAsk.Contains(p.Pid)) continue;
                        srvRelayAsk.Add(p.Pid);
                        sendSrv(WireTag.S + "|SRELAY|" + p.Pid + "|" + serverToken);
                    }
                }
                return;
            }
            if (isMpJoin)
            {
                if (mpFbH != 0)
                {
                    MpFbTick(now);
                    return;
                }
                if (!joined && (now - lastJoin).TotalSeconds > 0.5)
                {
                    lastJoin = now;
                    if (!joinLogged) { joinLogged = true; joinAt = now; NetLog.W("发多人加入请求（JOIN）：房间 " + roomId + "，本机内网 " + NetLog.Ip(LobbyServer.LocalAddr(LocalPort)) + "，第 " + attempt + " 次"); }
                    string brMp = FallbackRoom && FallbackMyId != 0 ? FallbackMyId.ToString() : "";     // 多人房直连失败走桥接：第 6 段 = 自己的桥接 ID
                    Raw(WireTag.S + "|JOIN|" + roomId + "|" + LobbyServer.LocalAddr(LocalPort)
                        + (RankPid != null || brMp != "" ? "|" + (RankPid ?? "") : "") + (brMp != "" ? "|" + brMp : ""), server);     // 第 5 段 = 排位编号（排位房才带）
                }
                if (MpAlwaysBridge)
                {
                    // PEER 已给出会话号和桥接 ID；不等三轮 UDP，也绝不回落直连。
                    // 桥接当场拒绝（句柄 0：桥没就绪、对方 ID 不对、同一账号连自己…）时隔 MpFbRetrySec 秒再试：
                    // 以前每轮 Tick（约 6 ms）都重连一次，一分钟往 net_conn.log / bridge_conn.log 各写四千多行
                    if (sid != null && (now - mpFbTryAt).TotalSeconds >= MpFbRetrySec)
                    {
                        mpFbTryAt = now;
                        if (!TryMpBridgeFallback(now))
                        {
                            joined = false;
                            if (error.Length > 0) noRelay = true;     // 提示留到下次重试（重发 JOIN 拿到的 PEER 不清），进了房才收
                        }
                    }
                    return;
                }
                Punch(now, WireTag.P + "HELLO\nsid=" + sid + "\nmp=1\nlan=" + LobbyServer.LocalAddr(LocalPort) + "\n" + (MpMesh.HideIpPref ? "hideip=1\n" : "") + (MpCfg.JoinWatch ? "watch=1\n" : "") + MpMesh.V6HelloLine(LocalPort));     // watch=1 观战加入     //
                if ((now - attemptAt).TotalSeconds < TryWindow) return;
                if (sid == null)
                {
                    if (error.Length == 0 || ServerQuiet) error = L.T("大厅服务器没回应：", "The lobby server is not answering: ") + LobbyServer.Show(ServerName, server);
                    attemptAt = now;
                    return;
                }
                if (myPid <= 0 && attempt < Tries)
                {
                    attempt++;
                    attemptAt = now;
                    joined = false;
                    joinLogged = false;
                    log(L.T("多人直连没通，第 " + attempt + " 次重试", "No direct link yet, try " + attempt));
                    NetLog.W("第 " + (attempt - 1) + " 次直连 " + TryWindow + " 秒没通");
                    return;
                }
                if (myPid <= 0)
                {
                    if (TryMpBridgeFallback(now)) return;     // 房主允许直连失败时走桥接
                    if (!FallbackRoom) error = L.T("直连不通（对局不经服务器中转）：房主可在房间设置里把\"对局走桥接\"设成直连失败时走桥接，或转发端口 / 用局域网", "Direct failed (no match relay): the host can set \"play over bridge\" in room settings, or forward the host's port / use LAN");
                    if (error.Length > 0) noRelay = true;     // 提示留着（下一轮 PEER 不清），直到真的进了房
                    log(L.T("多人直连 " + Tries + " 次都没通，重新加入再试", "Direct failed " + Tries + " times, joining again"));
                    Restart(now);
                    return;
                }
                return;
            }
            if (bridged)     // 已改走桥接：没动静就从头再来（重新加入、再试直连）
            {
                var f0 = fb;
                if ((now - lastFromPeer).TotalSeconds > LostAfter + (f0 != null && f0.Linked ? 0 : 6))
                {
                    log(L.T("桥接断了，重新加入", "Bridge lost, joining again"));
                    NetLog.W("客机：桥接 " + LostAfter + " 秒没动静（连上过 " + (f0 != null && f0.Linked ? "是" : "否") + "），重新加入");
                    Restart(now);
                }
                return;
            }
            if (relay)
            {
                if (!relayOk && !noRelay && (now - lastRelayReq).TotalSeconds > 0.5) { lastRelayReq = now; Raw(WireTag.S + "|RELAY|" + sid, server); }
                if ((now - lastFromPeer).TotalSeconds > LostAfter + (relayOk ? 0 : 4))
                {
                    log(L.T("中转也断了，重新加入", "Relay lost, joining again"));
                    NetLog.W((relayRx == 0 ? "中转一直没收到对方的包" : "中转断了") + "，重新加入（服务器同意中转 " + (relayOk ? "是" : "否")
                             + "，中转收包 " + relayRx + " 个，" + (relayRx == 0 ? "切到中转后 " + Ms(relayAt, now) : "最后收包在 " + Ms(lastFromPeer, now) + " 前") + "）");
                    if (relayRx == 0) { blocked = true; error = BlockedHint; }
                    Restart(now);
                }
                return;
            }
            if (peer != null)
            {
                if ((now - lastFromPeer).TotalSeconds > LostAfter)
                {
                    log(L.T("直连断了，重新加入", "Direct link lost, joining again"));
                    NetLog.W("直连断了：" + LostAfter + " 秒没收到对方的包，重新加入");
                    Restart(now);
                }
                return;
            }
            // 打洞中：没拿到会话前每 0.5 秒发 JOIN；拿到后每 0.2 秒往主机的公网 / 局域网地址发握手
            if (!joined && (now - lastJoin).TotalSeconds > 0.5)
            {
                lastJoin = now;
                if (!joinLogged) { joinLogged = true; joinAt = now; NetLog.W("发加入请求（JOIN）：房间 " + roomId + "，本机内网 " + NetLog.Ip(LobbyServer.LocalAddr(LocalPort)) + "，第 " + attempt + " 次"); }
                string brF = FallbackRoom && FallbackMyId != 0 ? FallbackMyId.ToString() : "";     // 第 6 段 = 自己的桥接 ID（房间允许 + 同意过才带）
                Raw(WireTag.S + "|JOIN|" + roomId + "|" + LobbyServer.LocalAddr(LocalPort)
                    + (RankPid != null || brF != "" || JoinToken != null ? "|" + (RankPid ?? "") : "")
                    + (brF != "" || JoinToken != null ? "|" + brF : "")
                    + (JoinToken != null ? "|" + JoinToken : ""), server);     // 第 7 段 = 上场口令     // 第 7 段 = 上场口令
            }
            Punch(now, WireTag.P + "HELLO\nsid=" + sid + "\n");
            if ((now - attemptAt).TotalSeconds < TryWindow) return;
            if (sid == null)
            {
                // 连服务器都没回：没法中转，一直重试 JOIN
                if (error.Length == 0 || ServerQuiet) error = L.T("大厅服务器没回应：", "The lobby server is not answering: ") + LobbyServer.Show(ServerName, server);
                attemptAt = now;
                return;
            }
            if (attempt < Tries)
            {
                attempt++;
                attemptAt = now;
                joined = false;                // 重新 JOIN 一次：服务器重发 PEER 给主机，主机再打一轮洞
                joinLogged = false;
                log(L.T("直连没通，第 " + attempt + " 次重试", "No direct link yet, try " + attempt));
                NetLog.W("第 " + (attempt - 1) + " 次直连 " + TryWindow + " 秒没通（不在候选里的包 " + unknownPkts + " 个，没带 ack 的打洞包 " + noAckPkts + " 个）");
                unknownPkts = noAckPkts = 0;
                return;
            }
            if (TryBridgeFallback(now)) return;     // 主机允许直连失败时走桥接
            if (!AllowRelay && !noRelay)
            {
                // 0.34（最终方案 3）：对局不再经服务器中转。直连不通 = 告诉玩家另两条路：房间设置"对局走 " + Bridge.Svc（需桥接平台）、主机转发端口 / 局域网
                noRelay = true;
                noRelayWhy = "0.34 对局不中转";
                if (!FallbackRoom) error = L.T("直连不通（对局不经服务器中转）：主机可在房间设置里把\"对局走桥接\"设成直连失败时走桥接，或转发端口 / 用局域网", "Direct failed (no match relay): the host can set \"play over bridge\" in room settings, or forward the host's port / use LAN");
                log(L.T("直连 " + Tries + " 次都没通，对局不中转，重新加入再试", "Direct failed " + Tries + " times, no match relay; joining again"));
                NetLog.W("直连 " + Tries + " 次都没通，0.34 对局不中转，重新加入再试");
                Restart(now);
                return;
            }
            if (noRelay)
            {
                // 已经知道服务器没开中转：不再进中转，从头再来一轮直连（对方开了端口转发 / UPnP 之后就能连上）
                log(L.T("直连 " + Tries + " 次都没通，服务器没开中转，重新加入再试", "Direct failed " + Tries + " times, no relay on the server; joining again"));
                NetLog.W("直连 " + Tries + " 次都没通，中转用不了（" + noRelayWhy + "），重新加入再试");
                Restart(now);
                return;
            }
            relay = true;
            relayOk = false;
            lastFromPeer = now;
            rx.Reset();
            relayAt = relayReqAt = now; relayRx = 0;
            log(L.T("直连 " + Tries + " 次都没通，改走服务器中转", "Direct failed " + Tries + " times, using server relay"));
            NetLog.W("直连 " + Tries + " 次都没通（最后一次：不在候选里的包 " + unknownPkts + " 个，没带 ack 的打洞包 " + noAckPkts + " 个），请求服务器中转（RELAY）");
        }

        // ---- 直连失败时走桥接
        void HookFb(BridgeLink f0)
        {
            f0.Log = log;
            f0.Wire = wire;
        }
        void CloseFb()
        {
            var f0 = fb;
            fb = null;
            bridged = false;
            buUp = false;
            buAsked = false;
            if (f0 != null) { try { f0.Close(); } catch (Exception) { } }
        }
        // 主机：允许直连失败走桥接时一直开着桥接监听（只收服务器介绍的那个客机）
        void EnsureHostFb()
        {
            if (!host || isMpHost || FallbackMyId == 0 || fb != null || fbFailed || serverRoom || (peer != null && buGaveUp)) return;     // 多人房的桥接归 MpMesh
            try
            {
                var f0 = new BridgeLink(0, outq);
                f0.AllowPeer = id => id != 0 && id == fbPeer;
                HookFb(f0);
                fb = f0;
                Bridge.SetHosting(false);     // 同 BridgeRoomLink：服务器大厅的房不出现在好友列表的"在开房"里
                NetLog.W("主机：直连失败时走桥接，桥接监听已开（桥接 ID 只经大厅服务器介绍给加入的客机）");
            }
            catch (Exception ex) { fbFailed = true; NetLog.W("主机：桥接监听开不了，这间房只走直连：" + ex.Message); }
        }
        int PumpFallback(DateTime now)
        {
            if (host) EnsureHostFb();
            var f0 = fb;
            if (f0 == null || relay || (peer != null && !bridged)) return 0;     // 直连先通了：桥接那边不管
            int g = 0;
            try { g = f0.Pump(); } catch (Exception ex) { NetLog.W("桥接收包出错：" + ex.Message); }
            if (f0.Linked)
            {
                if (!bridged && host)
                {
                    bridged = true;
                    lastFromPeer = now;
                    log(L.T("对方直连不通，经桥接连进来了", "The player could not connect directly and came in over the bridge"));
                    NetLog.W("主机：客机经桥接连进来（会话 " + sid + "）");
                }
                if (g > 0) lastFromPeer = now;
            }
            return g;
        }
        // 多人房客机：直连 Tries 次都不通 → 房主允许、自己也同意过桥接时改经桥接连房主（连接归 MpMesh，包回到 MpJoinText）。
        // 经桥接进来的人按"隐藏 IP"成员算（和别的成员之间都经房主转发，不直连、不报地址）
        bool TryMpBridgeFallback(DateTime now)
        {
            if (host || !isMpJoin || !FallbackRoom || mesh == null) return false;
            if (FallbackMyId == 0)
            {
                error = L.T("直连不通。房主允许直连失败时走桥接，但你这边没启用桥接扩展包或没同意桥接（系统设置 → 已加载的扩展）",
                            "Direct failed. The host allows the bridge, but you have not enabled the bridge extension or agreed to it (System settings -> Extensions)");
                return false;
            }
            if (fbPeer == 0)
            {
                error = L.T("直连不通，大厅服务器没给房主的桥接 ID（服务器是旧版，或房主的桥接没开）", "Direct failed; the lobby server gave no bridge ID for the host (old server, or the host's bridge is off)");
                return false;
            }
            if (!Bridge.Init()) { error = L.T("直连不通，桥接也用不了：", "Direct failed and the bridge is unavailable: ") + Bridge.Error; return false; }
            uint h = mesh.ConnectJoinBridge(fbPeer, FallbackHostPid);
            if (h == 0) { error = L.T("直连不通，桥接也没连上", "Direct failed and the bridge did not connect"); NetLog.W("客机：桥接连接没建起来"); return false; }
            mpFbH = h;
            mpFbAt = now;
            mpFbHelloAt = DateTime.MinValue;
            mesh.HideMe = true;
            error = "";
            log(MpAlwaysBridge ? L.T("新版房一直桥接，直接经桥接连房主", "Always-bridge room: joining the host over the bridge")
                : L.T("多人直连 " + Tries + " 次都没通，改经桥接连房主", "Direct failed " + Tries + " times, joining the host over the bridge"));
            NetLog.W("客机：" + (MpAlwaysBridge ? "新版房一直桥接，直接经桥接连房主" : "多人直连 " + Tries + " 次都没通，改经桥接连房主") + "（房主编号 " + FallbackHostPid + "）");
            return true;
        }
        void MpFbTick(DateTime now)
        {
            if (mesh == null) { CloseMpFb(); return; }
            if (myPid <= 0)
            {
                if (mesh.JoinBridgeLost || (now - mpFbAt).TotalSeconds > 20)
                {
                    log(L.T("经桥接也没进房，重新加入再试", "Could not join over the bridge either; joining again"));
                    NetLog.W("客机：经桥接 " + (mesh.JoinBridgeLost ? "连接断了" : "20 秒没拿到编号") + "（连上过 " + (mesh.JoinBridgeUp ? "是" : "否") + "），重新加入");
                    Restart(now);
                    return;
                }
                if ((now - mpFbHelloAt).TotalSeconds >= 0.5)
                {
                    mpFbHelloAt = now;
                    var hello = Kv.Utf8.GetBytes(WireTag.P + "HELLO\nsid=" + sid + "\nmp=1\nhideip=1\n" + (MpCfg.JoinWatch ? "watch=1\n" : ""));
                    RawTo(hello, mpFbH);
                }
                return;
            }
            if (mesh.JoinBridgeLost && !mpFbLostLogged)
            {
                mpFbLostLogged = true;     // 之后照普通掉线处理（会话那边按收包超时判）；mpFbH 留着，免得又往房主打洞、被当成新人再分一个编号
                NetLog.W("客机：连房主的桥接断了（已在房里，编号 " + myPid + "）");
                if (MpAlwaysBridge) error = L.T("房主桥接已断开：请重新加入；房主离开后需要重开房间", "Host bridge disconnected: rejoin; if the host left, create a new room");
            }
        }
        void CloseMpFb()
        {
            if (mpFbH == 0) return;
            mpFbH = 0;
            mpFbLostLogged = false;
            if (mesh != null) { try { mesh.CloseJoinBridge(); } catch (Exception) { } mesh.HideMe = MpAlwaysBridge || MpMesh.HideIpPref; }
        }

        // 客机：直连 Tries 次都不通 → 主机允许、自己也同意过桥接时改经桥接连。返回 true = 已切过去
        bool TryBridgeFallback(DateTime now)
        {
            if (host || !FallbackRoom) return false;
            if (FallbackMyId == 0)
            {
                error = L.T("直连不通。主机允许直连失败时走桥接，但你这边没启用桥接扩展包或没同意桥接（系统设置 → 已加载的扩展）",
                            "Direct failed. The host allows the bridge, but you have not enabled the bridge extension or agreed to it (System settings -> Extensions)");
                return false;
            }
            if (fbPeer == 0)
            {
                error = L.T("直连不通，大厅服务器没给主机的桥接 ID（服务器是旧版，或主机的桥接没开）", "Direct failed; the lobby server gave no bridge ID for the host (old server, or the host's bridge is off)");
                return false;
            }
            if (!Bridge.Init()) { error = L.T("直连不通，桥接也用不了：", "Direct failed and the bridge is unavailable: ") + Bridge.Error; return false; }
            try
            {
                var f0 = new BridgeLink(fbPeer, outq);
                HookFb(f0);
                fb = f0;
                bridged = true;
                peer = null;
                rx.Reset();
                lastFromPeer = now;
                error = "";
                log(L.T("直连 " + Tries + " 次都没通，改经桥接连主机", "Direct failed " + Tries + " times, connecting to the host over the bridge"));
                NetLog.W("客机：直连 " + Tries + " 次都没通，改经桥接连主机（会话 " + sid + "）");
                return true;
            }
            catch (Exception ex)
            {
                error = L.T("直连不通，桥接也没连上：", "Direct failed and the bridge did not connect: ") + ex.Message;
                NetLog.W("客机：桥接连接失败：" + ex.Message);
                return false;
            }
        }

        void BuReset()
        {
            buAsked = false; buUp = false; buGaveUp = false; buPeerCan = false; buPeerSeen = false;
            buStartAt = buSwitchedAt = buCheckAt = DateTime.MinValue;
            buLastDirPing = buLastFbPing = buLastGo = buFbLastRx = DateTime.MinValue;
            buDirSamples.Clear(); buFbSamples.Clear();
            buDirPing = -1; buFbPing = -1;
        }
        static void BuAddSample(List<double> list, double val)
        {
            list.Add(val);
            if (list.Count > 8) list.RemoveAt(0);
        }
        static double BuMedian(List<double> list)
        {
            int n = list.Count;
            if (n == 0) return -1;
            var a = new List<double>(list);
            a.Sort();
            return (n & 1) == 1 ? a[n / 2] : (a[n / 2 - 1] + a[n / 2]) * 0.5;
        }
        static double BuSpread(List<double> list)
        {
            int n = list.Count;
            if (n < 3) return 0;
            var a = new List<double>(list);
            a.Sort();
            return a[n - 2] - a[1];
        }
        void BuHook(BridgeLink f0)
        {
            f0.NoOut = true;
            f0.NoReconnect = true;
            f0.OnRole = rv => { var cb = OnRole; if (cb != null) cb(rv); };
            f0.OnAny = s => { buFbLastRx = DateTime.UtcNow; BuCtl(s, true); };
            f0.OnState = s =>
            {
                lastFromPeer = DateTime.UtcNow;
                if (rx.Take(s))
                {
                    buGot++;
                    if (!NoOut) outq.Push(s);
                    var fw = OnPeerState;
                    if (fw != null) fw(s);
                }
            };
        }
        void BuGiveUp(DateTime now, string why, bool backToDirect)
        {
            bool was = buUp || buAsked;
            buGaveUp = true;
            if (backToDirect)
                log(L.T("桥接不稳或较慢，切回直连", "Bridge slower or unstable, switched back to direct"));
            if (was || why != null)
                NetLog.W("桥接自动切线：" + (why ?? "放弃，继续直连"));
            CloseFb();
        }
        bool BuCtl(string s, bool viaBridge)
        {
            if (!s.StartsWith(WireTag.P + "BU", StringComparison.Ordinal)) return false;
            if (s.StartsWith(WireTag.P + "BUPING", StringComparison.Ordinal))
            {
                var d = Kv.Parse(s);
                string tv, vv;
                if (!viaBridge && d.TryGetValue("v", out vv)) { buPeerSeen = true; buPeerCan = vv == "1"; }
                if (d.TryGetValue("t", out tv))
                {
                    var reply = wire.Seal(WireTag.P + "BUPONG\nt=" + tv + "\nv=" + (BuCan ? "1" : "0") + "\n");
                    if (viaBridge) { var f0 = fb; if (f0 != null) f0.SendCtl(reply); }
                    else if (peer != null) Raw(reply, peer);
                }
                return true;
            }
            if (s.StartsWith(WireTag.P + "BUPONG", StringComparison.Ordinal))
            {
                var d = Kv.Parse(s);
                string tv, vv;
                long t0;
                if (!viaBridge && d.TryGetValue("v", out vv)) { buPeerSeen = true; buPeerCan = vv == "1"; }
                if (d.TryGetValue("t", out tv) && long.TryParse(tv, out t0))
                {
                    long raw = BuNowMs() - t0;
                    if (raw >= 0 && raw < 10000)
                    {
                        if (!viaBridge) { BuAddSample(buDirSamples, raw + BuDirectAddMs); buDirPing = BuMedian(buDirSamples); }
                        else { BuAddSample(buFbSamples, raw + BuBridgeAddMs); buFbPing = BuMedian(buFbSamples); }
                    }
                }
                return true;
            }
            if (s.StartsWith(WireTag.P + "BUGO", StringComparison.Ordinal))
            {
                if (!host && !buAsked && !buUp && !buGaveUp && !bridged && peer != null && !relay && BuCan && fb == null)
                {
                    try
                    {
                        var f0 = new BridgeLink(fbPeer, outq);
                        HookFb(f0);
                        BuHook(f0);
                        fb = f0;
                        buAsked = true;
                        buStartAt = DateTime.UtcNow;
                        buFbSamples.Clear();
                        buLastFbPing = DateTime.MinValue;
                        buFbLastRx = buStartAt;
                        NetLog.W("桥接自动切线：直连偏慢，主机通知试连桥接（目标 " + fbPeer + "）");
                    }
                    catch (Exception ex) { BuGiveUp(DateTime.UtcNow, "客机开桥接失败：" + ex.Message, false); }
                }
                return true;
            }
            if (s.StartsWith(WireTag.P + "BUUSE", StringComparison.Ordinal))
            {
                if (!host && !buUp && !buGaveUp && !bridged && fb != null && fb.Linked)
                {
                    buUp = true;
                    buAsked = false;
                    buSwitchedAt = DateTime.UtcNow;
                    buFbLastRx = buSwitchedAt;
                    log(L.T("直连延迟高，已切换经桥接发包", "High direct latency; switched sending to bridge"));
                    NetLog.W("桥接自动切线：收到主机 " + WireTag.P + "BUUSE，切换经桥接发包");
                }
                return true;
            }
            if (s.StartsWith(WireTag.P + "BUOFF", StringComparison.Ordinal))
            {
                if (!host && (buUp || buAsked))
                {
                    bool wasUp = buUp;
                    BuGiveUp(DateTime.UtcNow, wasUp ? "收到主机 " + WireTag.P + "BUOFF，切回直连" : "收到主机 " + WireTag.P + "BUOFF，继续直连", wasUp);
                }
                return true;
            }
            return false;
        }
        int BuTick(DateTime now)
        {
            buGot = 0;
            if (bridged || relay || peer == null || !BuRoomOk) return 0;
            if (!buUp && buGaveUp) return 0;
            // 未切换过（且两边都还满足条件）或已经切走桥接后：直连每 0.5 秒测一次 RTT
            if ((buUp || BuCan) && (now - buLastDirPing).TotalSeconds >= 0.5)
            {
                buLastDirPing = now;
                if (buStartAt == DateTime.MinValue) buStartAt = now;
                if (host || buUp || buAsked || (now - buStartAt).TotalSeconds <= 10.0)
                    Raw(wire.Seal(WireTag.P + "BUPING\nt=" + BuNowMs() + "\nv=" + (BuCan ? "1" : "0") + "\n"), peer);
            }
            // 阶段 1：主机直连收满 8 个样本后只判一次
            if (host && !buAsked && !buUp && !buGaveUp && BuCan && buDirSamples.Count >= 8)
            {
                double dirMed = BuMedian(buDirSamples);
                if (dirMed <= BridgeUpMs)
                {
                    BuGiveUp(now, "直连中位 " + dirMed.ToString("0") + " ms <= " + BridgeUpMs + " ms，继续直连", false);
                    return 0;
                }
                if (!buPeerSeen || !buPeerCan)
                {
                    BuGiveUp(now, "直连中位 " + dirMed.ToString("0") + " ms 偏慢，但对方桥接不可用，继续直连", false);
                    return 0;
                }
                EnsureHostFb();
                if (fb == null)
                {
                    BuGiveUp(now, "直连偏慢但主机桥接监听开不了，继续直连", false);
                    return 0;
                }
                BuHook(fb);
                buAsked = true;
                buStartAt = now;
                buLastGo = DateTime.MinValue;
                buFbSamples.Clear();
                buLastFbPing = DateTime.MinValue;
                buFbLastRx = now;
                NetLog.W("桥接自动切线：直连中位 " + dirMed.ToString("0") + " ms > " + BridgeUpMs + " ms，通知客机试连桥接");
            }
            if (!buAsked && !buUp) return 0;
            var f0 = fb;
            if (host && buAsked && (f0 == null || !f0.Linked) && (now - buLastGo).TotalSeconds >= 1.0)
            {
                buLastGo = now;
                Raw(wire.Seal(WireTag.P + "BUGO\n"), peer);
            }
            if (f0 != null)
            {
                try { f0.Pump(); } catch (Exception ex) { NetLog.W("桥接自动切线：桥接收包出错：" + ex.Message); }
            }
            // 阶段 2：试连 / 测速超时（主机 15 秒 / 客机 20 秒）
            if (buAsked && !buUp)
            {
                double lim = host ? 15.0 : 20.0;
                if ((now - buStartAt).TotalSeconds > lim)
                {
                    if (host && peer != null) Raw(wire.Seal(WireTag.P + "BUOFF\n"), peer);
                    BuGiveUp(now, lim + " 秒内没连上或没完成桥接测速", false);
                    return buGot;
                }
            }
            // 阶段 2 & 3：桥接每 0.5 秒测一次 RTT
            if (f0 != null && f0.Linked && (now - buLastFbPing).TotalSeconds >= 0.5)
            {
                buLastFbPing = now;
                f0.SendCtl(wire.Seal(WireTag.P + "BUPING\nt=" + BuNowMs() + "\nv=1\n"));
            }
            // 阶段 2 决策：主机收集满 6 个桥接样本后比较中位数
            if (host && buAsked && !buUp && buFbSamples.Count >= 6 && buDirSamples.Count > 0)
            {
                double fbMed = BuMedian(buFbSamples), dirMed = BuMedian(buDirSamples);
                if (fbMed + 20.0 < dirMed)
                {
                    buUp = true;
                    buAsked = false;
                    buSwitchedAt = now;
                    buCheckAt = now;
                    buFbLastRx = now;
                    var u = wire.Seal(WireTag.P + "BUUSE\n");
                    Raw(u, peer);
                    if (f0 != null) f0.SendCtl(u);
                    log(L.T("直连延迟高，已切换经桥接发包", "High direct latency; switched sending to bridge"));
                    NetLog.W("桥接自动切线：切换经桥接发包（桥接中位 " + fbMed.ToString("0") + " ms + 20 < 直连中位 " + dirMed.ToString("0") + " ms）");
                }
                else
                {
                    Raw(wire.Seal(WireTag.P + "BUOFF\n"), peer);
                    BuGiveUp(now, "桥接不够快（桥接中位 " + fbMed.ToString("0") + " ms，直连中位 " + dirMed.ToString("0") + " ms），继续直连", false);
                }
                return buGot;
            }
            // 阶段 3 监控：断流 / 断开（超过 1 秒无包或桥断开）或切换 4 秒后主机检查质量变差
            if (buUp)
            {
                if (f0 == null || !f0.Linked || (now - buFbLastRx).TotalSeconds > 1.0)
                {
                    if (host && peer != null) Raw(wire.Seal(WireTag.P + "BUOFF\n"), peer);
                    BuGiveUp(now, (f0 == null || !f0.Linked) ? "桥接断开，切回直连" : "桥接超过 1 秒无包，切回直连", true);
                    return buGot;
                }
                if (host && (now - buSwitchedAt).TotalSeconds >= 4.0 && (now - buCheckAt).TotalSeconds >= 0.5)
                {
                    buCheckAt = now;
                    if (buFbSamples.Count >= 8 && buDirSamples.Count >= 8)
                    {
                        double fbMed = BuMedian(buFbSamples), dirMed = BuMedian(buDirSamples);
                        double fbSpread = BuSpread(buFbSamples), dirSpread = BuSpread(buDirSamples);
                        if (fbMed > dirMed + 20.0 || (fbSpread > 100.0 && fbSpread > dirSpread + 50.0))
                        {
                            if (peer != null) Raw(wire.Seal(WireTag.P + "BUOFF\n"), peer);
                            BuGiveUp(now, "桥接变差（桥接中位 " + fbMed.ToString("0") + " / 抖动 " + fbSpread.ToString("0")
                                         + " ms，直连中位 " + dirMed.ToString("0") + " / 抖动 " + dirSpread.ToString("0") + " ms），切回直连", true);
                        }
                    }
                }
            }
            return buGot;
        }

        void Restart(DateTime now)
        {
            CloseMpFb();
            CloseFb();
            BuReset();
            peer = null; relay = false; relayOk = false; joined = false; sid = null; cands.Clear();
            attempt = 1; attemptAt = now; rx.Reset();
            joinLogged = false; lastErrWhy = ""; unknownPkts = noAckPkts = relayIgnored = relayBadSid = 0; relayRx = 0;
        }

        public void Close()
        {
            if (mesh != null && mesh.MyPid > 0)     // 成员也告别（只告诉房主）
            {
                mesh.BroadcastBye();
                try { System.Threading.Thread.Sleep(30); } catch (Exception) { }
            }
            if (serverRoom) sendSrv(WireTag.S + "|SLEAVE|" + serverToken);
            else if (host) Raw(WireTag.S + "|UNREG|" + key, server);
            NetLog.W(host ? "关房间：向大厅服务器注销" : "客机离开");
            CloseMpFb();
            if (mesh != null) { try { mesh.CloseJoinBridge(); } catch (Exception) { } }
            CloseFb();
            BuReset();
            try { udp.Close(); } catch (Exception) { }
        }
    }
}
