// 在线模式（12-21）：没在房间里时开着"在线模式"，同一张图、离得近、也开着的玩家互相看得到（只显示，不打）。
// 只经大厅服务器转发（协议见 fornet/server/fornet-lobby-server.mjs 的"在线模式"段）：不打洞、对方拿不到你的 IP，
// 也不碰房间那套连接 —— 自己一个线程、自己一个小端口，开房 / 进房时游戏那边发 on=0 就停。
//
// 游戏 → 本程序：管道 "U ol_out.txt"，内容 on=<0/1>\narea=<地图>\nx=<米>\ny=<米>\nb=<一行状态>\n（游戏约 5 次 / 秒更新，最新覆盖）
// 本程序 → 游戏：管道的 ol_in.txt，st=<状态>\nme=<我的编号>\nn=<人数>\np<序号>=<编号>\t<状态>\n…（收到服务器回话就更新）
//   + 收到的邀请 i<序号>=<邀请人编号>\t<房间号>\t<昵称>\t<收到时刻（本程序启动后的秒）>（留 600 秒）、inv=<上次邀请发出几个>@<序号>
// 游戏 → 本程序：命令 olinv（room= / name= / ids=编号,编号,…）= 邀请附近的人进 room 这个房间（服务器只转给附近还在线的）
// 游戏 → 本程序：命令 olsay（id=短语编号 / name=）= 大厅快捷短语（只传编号）；收到的写进 ol_in.txt s<序号>=<说话人编号>\t<编号>\t<昵称>\t<流水号>（留最近 8 条）
// 只走管道：没连管道不写盘（不往硬盘高频写小文件），游戏那边没连管道也不会开在线模式。
// 同意：要 consent_online（Lua 的确认页问）；安全模式（只本地）一律不发。
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace ForNet
{
    class OnlinePresence
    {
        public const int SendMs = 200;
        public volatile string Server = "", Dir = "";
        public volatile bool Allowed;          // 主程序每轮写：同意过 online、不是安全模式
        public volatile string Status = "";    // 给面板（lobby.txt olst=）
        public volatile int Near;              // 附近人数（lobby.txt oln=）

        Thread th;
        volatile bool stop;
        UdpClient sock;
        ServerPick pick;
        string sockFor;
        string tok = "", lastIn = "";
        int myId;
        DateTime lastAns = DateTime.MinValue, sentAt = DateTime.MinValue;
        bool active;
        string nearBody = "", nearSt = "off";
        // 邀请：发出去的排队（命令线程放、本线程发），收到的留 600 秒
        readonly object invLock = new object();
        string invOut;                 // 要发的一条 OLINV 正文（只留最新一条）
        int invSeq, invSent = -1;
        class Inv { public int From; public string Room, Name; public DateTime At; }
        readonly List<Inv> invIn = new List<Inv>();
        string sayOut;                 // 要发的一条 OLSAY 正文（编号|昵称，只留最新一条）
        class Say { public int From, Id, Seq; public string Name; }
        readonly List<Say> sayIn = new List<Say>();
        int saySeq;
        static readonly DateTime T0 = DateTime.UtcNow;
        public const int InviteKeepSec = 600;     // 用户 12-21 定：同意的倒计时 600 秒

        // 命令线程调：邀请 ids 进 room（游戏那边已确认自己在这个房间里）
        public void Invite(string room, string name, string ids)
        {
            room = Esc(room).Trim(); name = Esc(name).Trim(); ids = Esc(ids).Trim();
            if (room.Length == 0 || ids.Length == 0) return;
            if (name.Length > 32) name = name.Substring(0, 32);
            lock (invLock) { invOut = room + "|" + name + "|" + ids; invSeq++; }
        }

        // 命令线程调：大厅快捷短语（只传编号）
        public void SayPhrase(string id, string name)
        {
            int n;
            if (!int.TryParse((id ?? "").Trim(), out n) || n < 1 || n > 64) return;
            name = Esc(name).Trim();
            if (name.Length > 32) name = name.Substring(0, 32);
            lock (invLock) sayOut = n + "|" + name;
        }

        public void Start()
        {
            if (th != null) return;
            th = new Thread(() => Safe.Run("online", Loop)) { IsBackground = true, Name = "online" };
            th.Start();
        }

        public void Close() { stop = true; }     // 线程自己收尾（发 OLBYE、关端口），不在别的线程碰端口

        static string Esc(string s) { return (s ?? "").Replace("\r", " ").Replace("\n", " ").Replace("|", " ").Replace("\t", " "); }

        void Loop()
        {
            while (!stop)
            {
                try { Step(); } catch (Exception ex) { Status = "err " + ex.Message; }
                Thread.Sleep(SendMs / 4);
            }
            try { Leave("关闭"); } catch (Exception) { }
        }

        void Step()
        {
            var dir = Dir;
            var gp = string.IsNullOrEmpty(dir) ? null : GamePipe.For(dir);
            Dictionary<string, string> want = null;
            if (gp != null && gp.Connected)
            {
                var t = gp.UpText("ol_out.txt");
                if (t != null) want = Kv.Parse(t);
            }
            string v;
            bool on = Allowed && want != null && want.TryGetValue("on", out v) && v == "1" && !string.IsNullOrWhiteSpace(Server);
            if (!on) { if (active) Leave("游戏那边关了 / 暂停"); return; }
            if (!Open()) return;
            active = true;
            Drain(gp);
            var now = DateTime.UtcNow;
            if ((now - sentAt).TotalMilliseconds < SendMs) return;
            sentAt = now;
            string area, x, y, b;
            want.TryGetValue("area", out area); want.TryGetValue("x", out x); want.TryGetValue("y", out y); want.TryGetValue("b", out b);
            int ix, iy;
            if (string.IsNullOrEmpty(area) || !int.TryParse(x, out ix) || !int.TryParse(y, out iy)) return;
            var text = WireTag.S + "|OL|" + (tok.Length > 0 ? tok : "-") + "|" + Esc(area) + "|" + ix + "|" + iy + "\n" + Esc(b);
            var bytes = Kv.Utf8.GetBytes(text);
            if (bytes.Length > 1300) return;
            pick.SendQuery(sock, bytes);
            string io = null;
            lock (invLock) { if (invOut != null && tok.Length > 0) { io = invOut; invOut = null; } }
            if (io != null) { pick.SendQuery(sock, Kv.Utf8.GetBytes(WireTag.S + "|OLINV|" + tok + "|" + io)); NetLog.W("在线模式：发邀请 " + io.Split('|')[0]); }
            string so = null;
            lock (invLock) { if (sayOut != null && tok.Length > 0) { so = sayOut; sayOut = null; } }
            if (so != null) pick.SendQuery(sock, Kv.Utf8.GetBytes(WireTag.S + "|OLSAY|" + tok + "|" + so));
            if (lastAns != DateTime.MinValue && (now - lastAns).TotalSeconds > 5) { Status = L.T("大厅服务器没回应", "No answer from the lobby server"); Near = 0; Push(gp, "noanswer", ""); lastAns = DateTime.MinValue; }
            else if (lastAns == DateTime.MinValue && Status == "") Status = L.T("正在连接", "Connecting");
        }

        bool Open()
        {
            var srv = (Server ?? "").Trim();
            if (sock != null && srv == sockFor) return true;
            CloseSock();
            var ep = LobbyServer.Resolve(srv);
            if (ep == null) { Status = L.T("大厅服务器地址解析不了", "Cannot resolve the lobby server"); return false; }
            try
            {
                sock = NetBind.QueryUdp(ep);
                try { sock.Client.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null); } catch (Exception) { }     // 收到 ICMP 不可达别抛
                pick = new ServerPick(ep, sock);
                sockFor = srv;
                tok = ""; myId = 0; lastAns = DateTime.MinValue; Status = "";
                return true;
            }
            catch (Exception ex) { sock = null; Status = L.T("开不了端口：", "Cannot open a socket: ") + ex.Message; return false; }
        }

        void Drain(GamePipe gp)
        {
            var oHead = WireTag.P + "O|";
            while (true)
            {
                int avail;
                try { avail = sock.Available; } catch (Exception) { return; }
                if (avail <= 0) return;
                IPEndPoint from = null;
                byte[] buf;
                try { buf = sock.Receive(ref from); } catch (Exception) { return; }
                from = NetBind.Norm(from);
                if (!pick.Is(from)) continue;
                pick.Got(from);
                var text = Kv.Utf8.GetString(buf);
                if (text.StartsWith(WireTag.S + "|OLTOK|"))
                {
                    var f = text.Split('|');
                    if (f.Length >= 4) { tok = f[2]; int.TryParse(f[3], out myId); }
                    lastAns = DateTime.UtcNow;
                    sentAt = DateTime.MinValue;     // 拿到口令马上带着发一次
                }
                else if (text.StartsWith(oHead))
                {
                    lastAns = DateTime.UtcNow;
                    int nl = text.IndexOf('\n');
                    var head = (nl < 0 ? text : text.Substring(0, nl)).Split('|');
                    int n = 0;
                    if (head.Length >= 3) int.TryParse(head[2], out n);
                    Near = n;
                    Status = n > 0 ? string.Format(L.T("附近 {0} 人", "{0} nearby"), n) : L.T("在线（附近没人）", "Online (nobody nearby)");
                    Push(gp, "ok", nl < 0 ? "" : text.Substring(nl + 1));
                }
                else if (text.StartsWith(WireTag.P + "OI|"))
                {
                    var f = text.Split('|');
                    int fromId;
                    if (f.Length >= 4 && int.TryParse(f[1], out fromId))
                    {
                        lock (invLock)
                        {
                            invIn.RemoveAll(x => x.From == fromId || (DateTime.UtcNow - x.At).TotalSeconds > InviteKeepSec);
                            invIn.Add(new Inv { From = fromId, Room = f[2], Name = f[3], At = DateTime.UtcNow });
                            if (invIn.Count > 8) invIn.RemoveAt(0);
                        }
                        NetLog.W("在线模式：收到邀请（房间 " + f[2] + "）");
                        Push(gp, nearSt, nearBody);
                    }
                }
                else if (text.StartsWith(WireTag.P + "OS|"))
                {
                    var f = text.Split('|');
                    int fromId, id;
                    if (f.Length >= 4 && int.TryParse(f[1], out fromId) && int.TryParse(f[2], out id) && id >= 1 && id <= 64)
                    {
                        lock (invLock)
                        {
                            sayIn.Add(new Say { From = fromId, Id = id, Name = Esc(f[3]), Seq = ++saySeq });
                            if (sayIn.Count > 8) sayIn.RemoveAt(0);
                        }
                        Push(gp, nearSt, nearBody);
                    }
                }
                else if (text.StartsWith(WireTag.S + "|OLINVOK|"))
                {
                    int n; int.TryParse(text.Split('|')[2], out n);
                    lock (invLock) invSent = n;
                    Push(gp, nearSt, nearBody);
                }
                else if (text.StartsWith(WireTag.S + "|ERR|-|noonline"))
                {
                    lastAns = DateTime.UtcNow;
                    Status = L.T("这台大厅服务器没开在线模式", "This lobby server has no online mode");
                    Near = 0;
                    Push(gp, "noonline", "");
                }
            }
        }

        // 写给游戏的 ol_in.txt（只在内容变了时换）
        void Push(GamePipe gp, string st, string body)
        {
            if (gp == null) return;
            var sb = new StringBuilder();
            sb.Append("st=").Append(st).Append('\n').Append("me=").Append(myId).Append('\n');
            int i = 0;
            if (body.Length > 0)
                foreach (var line in body.Split('\n'))
                {
                    if (line.Length == 0 || line.IndexOf('\t') <= 0) continue;
                    i++;
                    sb.Append('p').Append(i).Append('=').Append(line).Append('\n');
                }
            sb.Insert(0, "n=" + i + "\n");
            nearSt = st; nearBody = body;
            lock (invLock)
            {
                invIn.RemoveAll(x => (DateTime.UtcNow - x.At).TotalSeconds > InviteKeepSec);
                int k = 0;
                foreach (var x in invIn)
                    sb.Append('i').Append(++k).Append('=').Append(x.From).Append('\t').Append(x.Room).Append('\t').Append(x.Name).Append('\t')
                      .Append(((int)(x.At - T0).TotalSeconds).ToString()).Append('\n');
                if (invSent >= 0) sb.Append("inv=").Append(invSent).Append('@').Append(invSeq).Append('\n');
                int j = 0;
                foreach (var x in sayIn)
                    sb.Append('s').Append(++j).Append('=').Append(x.From).Append('\t').Append(x.Id).Append('\t').Append(x.Name).Append('\t').Append(x.Seq).Append('\n');
            }
            var s = sb.ToString();
            if (s == lastIn) return;
            lastIn = s;
            gp.SetDown("ol_in.txt", s);
        }

        void Leave(string why)
        {
            if (!active && sock == null) return;
            active = false;
            if (sock != null && tok.Length > 0) try { pick.SendQuery(sock, Kv.Utf8.GetBytes(WireTag.S + "|OLBYE|" + tok)); } catch (Exception) { }
            CloseSock();
            Near = 0;
            Status = "";
            lock (invLock) { invIn.Clear(); invOut = null; invSent = -1; sayIn.Clear(); sayOut = null; }
            var gp = string.IsNullOrEmpty(Dir) ? null : GamePipe.For(Dir);
            Push(gp, "off", "");
            NetLog.W("在线模式：停（" + why + "）");
        }

        void CloseSock()
        {
            if (sock != null) try { sock.Close(); } catch (Exception) { }
            sock = null; pick = null; sockFor = null; tok = ""; myId = 0;
        }
    }
}
