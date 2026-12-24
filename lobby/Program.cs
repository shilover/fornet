// 联机窗口（替代 launcher.py：不依赖 Python，用 Windows 自带的 .NET Framework 4 编译成单个 exe）。
// 编译：build.bat（用系统自带的 csc.exe，C# 5 语法：不能用 $"" 插值、?. 这类新语法）。
//
// 游戏里的 Lua 只读写 <exe 所在目录>\net\ 下的文本文件：
// state_local.txt 游戏写，本程序发给对方（起游戏连得上命名管道时走管道，见 GamePipe.cs；这两个文件是兜底）
// state_remote.txt 本程序收到对方的包后写，游戏读（同上）
// pipe.txt 本程序写：管道名（name=），游戏据此连管道
// session.txt 本程序写：role=host|client|none、connected、peer；游戏据此决定自己是主机还是客机
// lang.txt 本程序写：lang=zh|en（窗口右上角切换），游戏据此切换屏幕提示的语言
// lobby.txt 本程序写（每 0.5 秒）：给游戏内联机面板看的状态和可加入目标（net-ui，docs/NETWORK_UI.md）
// cmd.txt 游戏内联机面板写：host / join / stop / mode / show，本程序按 id 执行一次
// 房间发现：主机每秒往 UDP 27016 广播 "4NROOM|名字|端口|地图|是否已满|能观战"，加入方监听同一端口列出来。
// 第 6 段 起有（"1" = 这个主机认观战连接）；旧版主机只有 5 段，满房照旧不能点
// 连接方式（net-ui）：局域网（含 Tailscale / ZeroTier，见 NetExtras.cs）、
// 服务器大厅（自建服务端登记房间 + 打洞，服务器开了中转时不通走中转，含输入 IP 直连，ServerLobby.cs）、本地 AI 对战（接口 LocalAiApi.cs，AI 本身由游戏适配编进来）。
// 开发版另有平台好友（Bridge.cs）；平台大厅 v0.34 起移除；发布版不带（build.bat release）。
//
// 命令行（自动化测试用）：FornetLobby.exe --host | --join IP[:端口] [--seconds N] [--dir 目录] [--log 文件] [--no-backup]
// --bg 后台运行（不显示窗口；游戏启动时 / 游戏内联机面板用它启动；游戏退出 3 秒后自己退出，给了 --seconds 时不自动退）
// --steam-probe 只登录桥接平台、列出在玩这个游戏的好友，然后退出
// --sim-no-direct 服务器大厅：丢掉所有不是服务器发来的包（模拟打洞不通，测"直连 3 次失败改走中转"）
// --secret 密码 / --port 端口 命令行模式的联机密码（窗口模式用 netcfg.txt 的 secret=）/ 主机端口（给了就不广播）
// --sim-loss 0.3 / --sim-reorder / --sim-skew 秒 v0.22.0 测试：发出的包随机丢 / 30% 延后 20–200ms（乱序）/ 签名时间戳偏移
// 可靠事件：游戏写 net\rel_out.txt、读 net\rel_in.txt（Reliable.cs 文件头）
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
    // 只给离线测试用：环境变量 FORNET_LOOPBACK=1 或命令行 --loopback 时所有 UDP 都只绑 127.0.0.1，
    // 防火墙就不弹"已经阻止此应用的部分功能"；局域网广播也改成发给 127.0.0.1。游戏里的 dll / 玩家开的 exe 不设，照旧绑所有网卡。
    static class NetBind
    {
        public static bool Loopback = WireTag.Env("LOOPBACK") == "1" || WireTag.Env("LOOPBACK") == "6";
        public static IPAddress Addr { get { return Loopback ? IPAddress.Loopback : IPAddress.Any; } }

        // 单播只送到同一地址上的一个 socket，所以回环下每个联机程序的局域网发现各占一个地址 127.0.0.1~8（端口都是 27016），发房间时挨个发
        public static List<IPAddress> DiscoveryAddrs()
        {
            var list = new List<IPAddress>();
            for (int k = 1; k <= 8; k++) list.Add(new IPAddress(new byte[] { 127, 0, 0, (byte)k }));
            return list;
        }

        public static UdpClient DiscoverySocket()
        {
            foreach (var a in DiscoveryAddrs())
                try { return new UdpClient(new IPEndPoint(a, Session.BroadcastPort)); } catch (SocketException) { }
            throw new SocketException((int)SocketError.AddressAlreadyInUse);
        }

        // IPv6 直连。V6 = false（netcfg.txt 写 ipv6=0、命令行 --no-ipv6、环境变量 FORNET_NO_IPV6=1）时和以前一字不差：只开 IPv4。
        public static volatile bool V6 = WireTag.Env("NO_IPV6") != "1";
        // 回环测试下的 IPv6：FORNET_LOOPBACK=6 或 --loopback6 时主机绑 ::1（只收 IPv6，测 "[::1]:端口" 加入用）
        public static bool Loopback6 = WireTag.Env("LOOPBACK") == "6";

        // 对局用的 UDP（Link / ServerLink）：一个双栈 socket 绑 [::]:端口，同一个端口同时收 IPv4 和 IPv6，
        // 发给 IPv4 地址系统自己处理。收到的 IPv4 包地址是 ::ffff:a.b.c.d，收包处一律经 Norm 还原，后面的比较照旧。
        // 系统没装 IPv6 / 开不了双栈时退回只开 IPv4；端口被占照旧抛 SocketException（面板报"开不了端口"）。
        // peer = 客机要连的地址（主机传 null）
        public static UdpClient SessionUdp(int port, IPEndPoint peer)
        {
            bool peerV6 = peer != null && peer.AddressFamily == AddressFamily.InterNetworkV6;
            if (Loopback)
            {
                if (peerV6 || (peer == null && Loopback6)) return new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, port));
                return new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
            }
            if (!V6 && !peerV6) return new UdpClient(new IPEndPoint(IPAddress.Any, port));
            UdpClient u = null;
            try
            {
                u = new UdpClient(AddressFamily.InterNetworkV6);
                u.Client.DualMode = true;
            }
            catch (Exception)
            {
                // 这台机器开不了 IPv6 socket：还是 IPv4（客机要连 IPv6 就只能报错了）
                if (u != null) try { u.Close(); } catch (Exception) { }
                if (peerV6) throw;
                return new UdpClient(new IPEndPoint(IPAddress.Any, port));
            }
            try { u.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, port)); }
            catch (Exception) { try { u.Close(); } catch (Exception) { } throw; }
            return u;
        }

        // 和大厅服务器说话的小 socket（房间列表 / 数值表 / 观战 / 桥接房登记）：本机端口随便，IPv4 / IPv6 都能发（双栈）。
        // 回环测试下按要连的服务器的地址族绑 127.0.0.1 或 ::1；IPv6 关了（V6 = false）且服务器是 IPv4 时和以前一样只开 IPv4
        public static UdpClient QueryUdp(IPEndPoint server)
        {
            bool v6 = server != null && server.AddressFamily == AddressFamily.InterNetworkV6;
            if (Loopback) return new UdpClient(new IPEndPoint(v6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0));
            if (!V6 && !v6) return new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            UdpClient u = null;
            try
            {
                u = new UdpClient(AddressFamily.InterNetworkV6);
                u.Client.DualMode = true;
                u.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
                return u;
            }
            catch (Exception)
            {
                if (u != null) try { u.Close(); } catch (Exception) { }
                if (v6) throw;
                return new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            }
        }

        // 这个 socket 能不能往 ep 发（IPv4 socket 只能发 IPv4；IPv6 socket 开了双栈两种都能发；回环的只能发同一族）
        public static bool CanSend(UdpClient u, IPEndPoint ep)
        {
            if (u == null || ep == null) return false;
            try
            {
                var s = u.Client;
                if (s.AddressFamily == AddressFamily.InterNetwork) return ep.AddressFamily == AddressFamily.InterNetwork;
                if (ep.AddressFamily == AddressFamily.InterNetworkV6) return true;
                if (!s.DualMode) return false;
                var lp = s.LocalEndPoint as IPEndPoint;
                return lp == null || !IPAddress.IPv6Loopback.Equals(lp.Address);
            }
            catch (Exception) { return false; }
        }

        // :ffff:1.2.3.4 → 1.2.3.4（双栈 socket 收到的 IPv4 包）；别的原样
        public static IPAddress Norm(IPAddress a) { return a != null && a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a; }
        public static IPEndPoint Norm(IPEndPoint ep)
        {
            return ep != null && ep.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(ep.Address.MapToIPv4(), ep.Port) : ep;
        }
    }

    // 后台线程的入口一律经过这里：没接住的异常只记日志，不往外抛。
    // exe 里出事只是联机程序退出；联机程序编成 DLL 在游戏进程里跑时（fornet_lobby.dll），没接住的异常会直接结束游戏。
    static class Safe
    {
#if AOT
        public static Action<string, Exception> OnError = (w, ex) => { try { Console.Error.WriteLine("[" + w + "] " + ex); } catch (Exception) { } };
#else
        public static Action<string, Exception> OnError = delegate { };
#endif
        public static void Run(string where, Action a)
        {
            try { a(); }
            catch (ThreadAbortException) { }
            catch (Exception ex) { try { OnError(where, ex); } catch (Exception) { } }
        }
        public static Thread Thread(string name, Action a) { return new Thread(() => Run(name, a)) { IsBackground = true, Name = name }; }
        public static void Pool(string where, Action a) { ThreadPool.QueueUserWorkItem(delegate { Run(where, a); }); }
    }

    static class Kv
    {
        public static readonly Encoding Utf8 = new UTF8Encoding(false);   // 不能带 BOM，否则 Lua 读到的第一个键是乱的

        // 状态包里的昵称（nm=，Session 发包时加上）；没有就 null
        public static string NickOf(string packet)
        {
            string v;
            return Parse(packet).TryGetValue("nm", out v) && v.Trim().Length > 0 ? v.Trim() : null;
        }

        public static Dictionary<string, string> Parse(string text)
        {
            var d = new Dictionary<string, string>();
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                int i = line.IndexOf('=');
                if (i > 0) d[line.Substring(0, i).Trim()] = line.Substring(i + 1).Trim();
            }
            return d;
        }

        public static string ReadText(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Utf8))
                    return sr.ReadToEnd();
            }
            catch (Exception) { return null; }
        }

        public static Dictionary<string, string> Read(string path)
        {
            var t = ReadText(path);
            if (t == null) return null;
            var d = Parse(t);
            return d.Count > 0 ? d : null;
        }

        public static void WriteAtomic(string path, string text)
        {
            var tmp = path + ".tmp";
            try { File.WriteAllText(tmp, text, Utf8); }
            catch (Exception) { return; }
            // 游戏侧同一时刻可能正开着这个文件，Windows 会拒绝替换，重试几次
            for (int k = 0; k < 6; k++)
            {
                try
                {
                    if (File.Exists(path)) File.Replace(tmp, path, null);
                    else File.Move(tmp, path);
                    return;
                }
                catch (Exception) { Thread.Sleep(1); }
            }
            try { File.WriteAllText(path, text, Utf8); } catch (Exception) { }
            try { File.Delete(tmp); } catch (Exception) { }
        }

        public static string F(double v, string fmt) { return v.ToString(fmt, CultureInfo.InvariantCulture); }
    }

    // 收到的状态包排队写 state_remote.txt，Session.Run 每轮（~4ms）写一个，
    // 一批里一起到的几个包不再只留最新一个。积压超过 Max 个就丢最旧的（状态包是"最新覆盖"，不为补帧攒延迟）
    class RemoteOut
    {
        const int Max = 3;
        public volatile string Target;   // 等人的房间转正时从 net\wait\ 换到 net\（真人离开再换回去）
        readonly Queue<string> q = new Queue<string>();
        volatile GamePipe pipe;     // 游戏连着管道就交给管道，不写文件； 跟着 Retarget 换（只有 net\ 有管道）

        public RemoteOut(string path) { Retarget(path); }

        public void Retarget(string path) { Target = path; pipe = GamePipe.For(Path.GetDirectoryName(path)); }

        public void Push(string s)
        {
            if (pipe != null && pipe.PushRemote(s)) return;
            q.Enqueue(s);
            while (q.Count > Max) q.Dequeue();
        }

        public void Flush()
        {
            if (q.Count > 0) Kv.WriteAtomic(Target, q.Dequeue());
        }
    }

    // Windows 默认计时精度 15.6ms：Thread.Sleep(4) 实际睡 15.6ms。整个进程开 1ms 精度，退出时还原
    static class WinTimer
    {
        [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
        [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);
        static bool on;
        public static void Begin() { try { on = timeBeginPeriod(1) == 0; } catch (Exception) { } }
        public static void End() { if (on) { on = false; try { timeEndPeriod(1); } catch (Exception) { } } }
    }

    // F5：开局前备份存档搬到游戏适配（GameInfo.BackupSave，由适件给）

    // 界面语言（中文 / English）。选择存在 net\lang.txt（lang=zh|en），游戏里的 Lua 也读这个文件来切换屏幕提示
    static class L
    {
        public static volatile bool En;
        public static string T(string zh, string en) { return En ? en : zh; }

        static string FilePath(string dir) { return Path.Combine(dir, "lang.txt"); }

        public static void Load(string dir)
        {
            var d = Kv.Read(FilePath(dir));
            string v;
            if (d != null && d.TryGetValue("lang", out v)) En = v == "en";
            else En = !CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);   // 第一次：跟系统语言
        }

        public static void Save(string dir)
        {
            var text = "lang=" + (En ? "en" : "zh") + "\n";
            Kv.WriteAtomic(FilePath(dir), text);         // 设置，下次启动读；只在切换时写
            var p = GamePipe.For(dir);                   // 游戏经管道拿（不再每秒读一次文件）
            if (p != null) p.SetDown("lang.txt", text);
        }
    }

    // 监听房间发现广播（默认 27016）
    class Discovery
    {
        class Room { public string Name, Map, Bh, Mp; public bool Full, Watch, Ai; public DateTime Seen; }
        readonly Dictionary<string, Room> rooms = new Dictionary<string, Room>();
        readonly UdpClient sock;
        public readonly bool Ok;
        volatile bool stop;

        public Discovery()
        {
            try
            {
                if (NetBind.Loopback) sock = NetBind.DiscoverySocket();
                else
                {
                    sock = new UdpClient();
                    sock.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    sock.Client.Bind(new IPEndPoint(IPAddress.Any, Session.BroadcastPort));
                }
                Ok = true;
                Safe.Thread("discovery", Run).Start();
            }
            catch (Exception) { Ok = false; }
        }

        void Run()
        {
            while (!stop)
            {
                IPEndPoint from = null;
                byte[] data;
                try { data = sock.Receive(ref from); } catch (Exception) { if (stop) break; Thread.Sleep(200); continue; }
                var p = Kv.Utf8.GetString(data).Split('|');
                int port;
                if (p.Length >= 5 && p[0] == WireTag.P + "ROOM" && int.TryParse(p[2], out port))
                    lock (rooms) rooms[from.Address + ":" + port] = new Room { Name = p[1], Map = p[3], Full = p[4] == "1", Watch = p.Length >= 6 && p[5] == "1", Ai = p.Length >= 7 && p[6] == "1", Bh = p.Length >= 8 ? p[7] : "", Mp = p.Length >= 9 ? p[8] : "", Seen = DateTime.UtcNow };
            }
        }

        public List<string[]> Current()   // {地址:端口, 名字, 地图, 已满, 能观战, 和 AI 对打, 主机标记, 多人字段}
        {
            var list = new List<string[]>();
            lock (rooms)
                foreach (var kv in rooms)
                    if ((DateTime.UtcNow - kv.Value.Seen).TotalSeconds < 3.5)
                        list.Add(new[] { kv.Key, kv.Value.Name, kv.Value.Map, kv.Value.Full ? "1" : "0", kv.Value.Watch ? "1" : "0", kv.Value.Ai ? "1" : "0", kv.Value.Bh ?? "", kv.Value.Mp ?? "" });
            list.Sort((a, b) => string.CompareOrdinal(a[0], b[0]));
            return list;
        }

        public void Close() { stop = true; try { sock.Close(); } catch (Exception) { } }
    }

    static class Program
    {
        public static string BaseDir = AppDomain.CurrentDomain.BaseDirectory;   // AOT 版（游戏进程里的 DLL）由 AotEntry 改成 DLL 所在目录
        // 单实例锁 / 管道名后缀：exe 版空（一个 net 目录一个联机程序）；DLL 版是 "_p<游戏 pid>"——沙盒里双开时
        // 两份游戏看到的 net 目录路径一样（文件各在各的沙盒里），锁和管道却是全机共用的，不加 pid 第二份就被当成"已经开着"
        public static string InstanceSalt = "";
        public static bool SimNoDirect;     // --sim-no-direct（测试用，见文件头）
        // 测试用：排位照旧走 UDP（ServerLink， 那条路）。离线测试 / 假对手在一台电脑上没法走桥接平台（同一个桥接平台账号连不了自己），
        // 排位上报 / 记分 / 统计靠它测。--rank-udp 或 cmd=rankudp on=1 打开；不存盘、面板里没有
        public static volatile bool RankUdp;
        public static double SimLoss, SimSkew;   // --sim-loss 0..1 / --sim-skew 秒（测试用，见文件头）
        public static bool SimReorder;           // --sim-reorder（测试用）
        public static bool CliSpec;
        public static string CliHostServer, CliJoinRoom, CliName;
        public static double CliSpecUpAt = -1;     // --spec-up-at（测试用）：观战者第 N 秒把观战开关切回"排队"
        public static double CliRotateAt = -1, CliStepDownAt = -1, CliHostDownAt = -1, CliHostUpAt = -1;              // --spectate（测试用）：当观战者连 --spectate 给的主机
        public static bool CliBridge;             // --steam（测试用）：--host 时经桥接 DLL 开房
        public static int LanPort = Session.GamePort;   // --lan-port（测试用）：AI 对战时等人的房间用局域网方式时监听的端口，避开开着的游戏占的 27015

        [STAThread]
        static int Main(string[] args)
        {
            WinTimer.Begin();
            try { return Main2(args); }
            finally { WinTimer.End(); }
        }

        // 0.4.0 --print-game：读到的游戏配置（GameInfo / WireTag）写成 key=value，给适配作者和测试核对
        static int PrintGame(string path, bool backupNow)
        {
            var sb = new StringBuilder();
            Action<string, string> kv = (k, v) => sb.Append(k).Append('=').Append(v ?? "").Append('\n');
            kv("source", GameInfo.Source);
            kv("mod_name", GameInfo.ModName); kv("process", GameInfo.ProcessName);
            kv("game_zh", GameInfo.GameZh); kv("game_en", GameInfo.GameEn);
            kv("title_zh", GameInfo.TitleZh); kv("title_en", GameInfo.TitleEn);
            kv("app_version", GameInfo.AppVersion);
            kv("ranked_zh", GameInfo.RankedZh); kv("ranked_long_zh", GameInfo.RankedLongZh); kv("ranked_mode_zh", GameInfo.RankedModeZh);
            kv("wire_server", WireTag.S); kv("wire_peer", WireTag.P); kv("wire_salt", WireTag.Salt);
            kv("wire_env", WireTag.EnvPrefix); kv("wire_abi", WireTag.Abi); kv("wire_pipe", WireTag.Pipe);
            kv("backup", GameInfo.BackupSave != null ? "on" : "off");
            if (backupNow && GameInfo.BackupSave != null) kv("backup_result", GameInfo.BackupSave());
            try { File.WriteAllText(path, sb.ToString(), Kv.Utf8); return 0; } catch (Exception) { return 1; }
        }

        internal static int Main2(string[] args)
        {
            string dir = Path.Combine(BaseDir, "net"), log = null, join = null, guiJoin = null, secret = null;
            int port = 0;
            bool host = false, backup = true, bg = false, probe = false, selfTest = false;
            ulong selfTarget = 0;
            double seconds = 0;
            string printGame = null; bool backupNow = false;
            GameInfo.Load(BaseDir);     // 0.4.0：游戏的名字 / 协议名 / 版本 / 存档备份先从适配 manifest 读（用到任何名字之前）
            if (WireTag.Env("DUEL_TEST") == "1") MpMesh.TestInject = true;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--host": host = true; break;
                    case "--join": join = args[++i]; break;
                    case "--spectate": join = args[++i]; CliSpec = true; break;     // 测试：当观战者连主机
                    case "--mp": MpCfg.Max = Math.Min(int.Parse(args[++i]), MpCfg.Limit); break;     // 多人混战测试：主机的房间收几个人（连自己）
                    // 多人混战测试：按多人加入。两种写法都认：`--mp-join <地址>`（局域网测试）和
                    // `--mp-join --join 桥接平台:<平台账号 ID>`（的桥接平台多人房；不带地址时等 --join 给）
                    case "--mp-join": MpCfg.Join = true; if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) join = args[++i]; break;
                    case "--mp-watch": MpCfg.Join = true; MpCfg.JoinWatch = true; if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) join = args[++i]; break;     // 测试：按"观战"加入多人房（握手带 watch=1）
                    case "--duel-test": MpMesh.TestInject = true; break;                                  // 对决测试：允许 duellat 命令 / --duel-lat 注入延迟
                case "--duel-lat": MpMesh.TestInject = true; MpMesh.SetInject(args[++i]); break;      // 对决测试：按对注入固定 RTT（a-b:ms[:丢包率],…，只改测速摘要）
                case "--mp-block": MpMesh.SetBlock(args[++i]); break;                            // M3 测试：丢掉 a-b 这一对的直连包（a-b:开始秒:结束秒[:丢包率]）
                    case "--host-server": CliHostServer = args[++i]; host = true; break;   // 测试：经大厅服务器开房
                    case "--join-room": CliJoinRoom = args[++i]; join = "room"; break;     // 测试：经大厅服务器加入
                    case "--name": CliName = args[++i]; break;                              // 测试工具（tests/fake_net_dummy.py）：命令行会话用的昵称，不给 = 电脑名
                    case "--rotate-at": CliRotateAt = double.Parse(args[++i], CultureInfo.InvariantCulture); break;   // 测试：主机第 N 秒打完换人
                    case "--spec-up-at": CliSpecUpAt = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
                    case "--step-down-at": CliStepDownAt = double.Parse(args[++i], CultureInfo.InvariantCulture); break;   // 测试：客机第 N 秒下去观战
                    case "--host-down-at": CliHostDownAt = double.Parse(args[++i], CultureInfo.InvariantCulture); break;   // 测试：主机第 N 秒下场
                    case "--host-up-at": CliHostUpAt = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
                    case "--host-spec": HostSpecCfg.On = true; break;
                    case "--max-spec": SpecCfg.Max = int.Parse(args[++i]); break;     // 测试：观战人数上限
                    case "--no-queue": SpecCfg.NoQueue = true; break;     // 测试：只观战、不排队
                    case "--seconds": seconds = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
                    case "--dir": dir = args[++i]; break;
                    case "--print-game": printGame = args[++i]; break;     // 0.4.0：把读到的游戏配置写进这个文件后退出（适配作者核对 manifest 用）
                    case "--backup-now": backupNow = true; break;           // 0.4.0：和 --print-game 一起：按配置备份一次存档，结果写进同一个文件
                    case "--log": log = args[++i]; break;
                    case "--no-backup": backup = false; break;
                    case "--gui-join": guiJoin = args[++i]; break;
                    case "--bg": bg = true; break;
                    case "--bridge-probe": probe = true; break;
                    case "--bridge-selftest": selfTest = true; if (i + 1 < args.Length && Addr.BridgeId(args[i + 1]) != 0) selfTarget = Addr.BridgeId(args[++i]); break;
                    case "--bridge": CliBridge = true; break;
                    case "--sim-no-direct": SimNoDirect = true; break;
                    case "--rank-udp": RankUdp = true; break;
                    case "--consent-all": Consent.All = true; break;     // 0.34 测试：当 rules.txt 里全同意过（LIST / RTOP / RHELLO / 等人房间不被 Consent 挡）     // 0.34 测试：忽略下线标志
                    case "--loopback": NetBind.Loopback = true; break;
                    case "--loopback6": NetBind.Loopback = true; NetBind.Loopback6 = true; break;     // 测试：主机绑 ::1
                    case "--no-ipv6": NetBind.V6 = false; break;     // 只开 IPv4（和以前一样）
                    case "--sim-loss": SimLoss = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
                    case "--sim-reorder": SimReorder = true; break;
                    case "--lan-port": LanPort = int.Parse(args[++i]); break;
                    case "--disc-port": Session.BroadcastPort = int.Parse(args[++i]); break;
                    case "--sim-skew": SimSkew = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
                    case "--secret": secret = args[++i]; break;
                    case "--port": port = int.Parse(args[++i]); break;
                    case "--client-port": Session.ClientBindPort = int.Parse(args[++i]); break;
                }
            }
            if (printGame != null) return PrintGame(printGame, backupNow);
            Directory.CreateDirectory(dir);
            Bridge.LogDir = dir;     // 桥接连接诊断 net\steam_conn.log
            L.Load(dir);
            Ident.Load(dir);         // net\uid.txt
            Blacklist.Load(dir);     // net\blacklist.txt（只在启动时读这一次）
            History.Load(dir);       // 0.34 net\history.txt 最近一起玩过的人
            Consent.Init(dir);       // 0.34 评审：联机程序也看 Lua 的同意记录
            Ext.Load(dir);           // X2 扩展包的联机程序插件 ext/<名>/lobby_<名>.dll
            if (selfTest)
            {
                var w2 = new StreamWriter(log ?? Path.Combine(dir, "bridge_selftest_cli.log"), false, Kv.Utf8) { AutoFlush = true };
                int r2 = Bridge.SelfTestCli(selfTarget, m => w2.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff ") + m));
                w2.Close();
                return r2;
            }
            if (probe)
            {
                var w = new StreamWriter(log ?? Path.Combine(dir, "bridge_probe.log"), false, Kv.Utf8) { AutoFlush = true };
                Action<string> wl = m => w.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff ") + m);
                int r = Bridge.Probe(wl);
                w.Close();
                return r;
            }
            if (host || join != null) return RunCli(host, join, seconds, dir, log, backup, secret, port);
            // 单实例（按 net 目录区分，测试时两个 --dir 可以同时开）：已经开着就让它显示窗口，自己退出
            bool created;
            var mutex = new Mutex(true, "Local\\" + GameInfo.ModName + "_Lobby_" + Fnv(Path.GetFullPath(dir).ToLowerInvariant()) + InstanceSalt, out created);
            if (!created)
            {
                if (!bg) Kv.WriteAtomic(Path.Combine(dir, "cmd.txt"), "id=show-" + DateTime.UtcNow.Ticks + "\ncmd=show\n");
                return 0;
            }
            NetLog.Start(dir, true);    // 非桥接平台方式的连接诊断 net\net_conn.log（上一份改名 net_conn.prev.log）
            NetLog.W("联机程序启动：" + NetLog.Build + " v" + Proto.App + (bg ? "（后台）" : "（窗口）"));
            var pipe = GamePipe.Start(dir, Fnv(Path.GetFullPath(dir).ToLowerInvariant()) + InstanceSalt);   // （DLL 版带 pid）
            pipe.SetDown("lang.txt", "lang=" + (L.En ? "en" : "zh") + "\n");                  // 游戏经管道拿语言（只在切换时落盘）
            // 诊断：管道的连上 / 断开 / 出错记进 net\pipe_log.txt（只在这些事发生时写，平时不写）
            var pipeLog = Path.Combine(dir, "pipe_log.txt");
            pipe.Log = m => { try { File.AppendAllText(pipeLog, DateTime.Now.ToString("MM-dd HH:mm:ss.fff ") + m + "\r\n", Kv.Utf8); } catch (Exception) { } };
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var form = new MainForm(dir, backup, guiJoin, bg);
            var hwnd = form.Handle;   // 后台模式不显示窗口，也要先建好句柄：否则 Close 不触发 FormClosing / FormClosed
            var ctx = new ApplicationContext();
            form.FormClosed += delegate { ctx.ExitThread(); };
            form.NoAutoExit = seconds > 0;
            if (seconds > 0)
            {
                var t = new System.Windows.Forms.Timer { Interval = (int)(seconds * 1000) };
                t.Tick += delegate { t.Stop(); form.Quit(); };
                t.Start();
            }
            if (!bg) form.Show();
            Application.Run(ctx);
            pipe.Stop();
            GC.KeepAlive(mutex);
            return 0;
        }

        internal static string Fnv(string s)
        {
            uint h = 2166136261;
            foreach (var c in s) { h ^= c; h *= 16777619; }
            return h.ToString("x8");
        }

        internal static int RunCli(bool host, string join, double seconds, string dir, string logPath, bool backup, string secret, int port)
        {
            new Cfg(dir);     // 0.34 命令行方式也读一次 netcfg：steamfriends / hide 决定桥接 DLL 的富状态 / 好友列表开关
            logPath = logPath ?? Path.Combine(dir, "lobby_cli.log");
            var w = new StreamWriter(logPath, false, Kv.Utf8) { AutoFlush = true };
            Action<string> log = m => { lock (w) w.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff ") + m); };
            Safe.OnError = (where, ex) => log("[err] " + where + "：" + ex);      // 命令行测试里线程异常不要静默
            IPEndPoint peer = null;
            ITransport t = null;
            // 测试：--steam（主机）/ --join 桥接平台:<平台账号 ID>（客机）走桥接 DLL（tests	est_steam_bridge.py 用假桥）
            if (CliBridge || (join != null && join.StartsWith("bridge:")))
            {
                if (!Bridge.Init()) { log(Bridge.Name + "：" + Bridge.Error); w.Close(); return 2; }
                log("[lobby] " + Bridge.Name + " 桥 " + Bridge.PipeName + "：" + Bridge.MyName + " " + Bridge.MyId);
                try { t = new BridgeLink(host ? 0 : Addr.BridgeId(join), Path.Combine(dir, "state_remote.txt")); }
                catch (InvalidOperationException ex) { log(Bridge.Name + "：" + ex.Message); w.Close(); return 2; }
            }
            else if (CliSpec && join.StartsWith("watch:"))
            {
                // 测试：--spectate watch:<房间号>@<服务器 IP:端口>
                var rest = join.Substring(6);
                int at = rest.IndexOf('@');
                var srvW = LobbyServer.Resolve(rest.Substring(at + 1));     // [v6]:端口 / 域名也认
                if (srvW == null) { log("认不出大厅服务器地址：" + rest.Substring(at + 1)); w.Close(); return 2; }
                t = new WatchLink(srvW, rest.Substring(0, at), Path.Combine(dir, "state_remote.txt"));
            }
            else if (CliHostServer != null && host)
            {
                // 测试：--host-server <服务器 IP:端口> 经服务器大厅开房（ServerLink），房间号写进日志
                var srvH = LobbyServer.Resolve(CliHostServer);     // [v6]:端口 / localhost / 域名也认（A + AAAA）
                if (srvH == null) { log("认不出大厅服务器地址：" + CliHostServer); w.Close(); return 2; }
                var sl = new ServerLink(srvH, null, port, "CLI", Path.Combine(dir, "state_remote.txt"), false);
                if (MpCfg.Max >= 2) sl.AllowRelay = false; else sl.AllowRelay = true;
                t = sl;
            }
            else if (CliJoinRoom != null)
            {
                // 测试：--join-room <房间号>@<服务器 IP:端口> 经服务器大厅加入
                int at = CliJoinRoom.IndexOf('@');
                var srvJ = LobbyServer.Resolve(CliJoinRoom.Substring(at + 1));
                if (srvJ == null) { log("认不出大厅服务器地址：" + CliJoinRoom.Substring(at + 1)); w.Close(); return 2; }
                var sl = new ServerLink(srvJ, CliJoinRoom.Substring(0, at), 0, "CLI", Path.Combine(dir, "state_remote.txt"), Program.SimNoDirect);
                if (MpCfg.Join) sl.AllowRelay = false; else sl.AllowRelay = true;
                t = sl;
            }
            else if (join != null)
            {
                // "1.2.3.4[:端口]"、"[v6]:端口"、裸 IPv6 都认
                peer = Addr.ParseDirect(join, Session.GamePort);
                if (peer == null) { log("认不出这个地址：" + join); w.Close(); return 2; }
            }
            NetLog.Start(dir, false);    // 测试：两个进程可能共用一个目录，不改名
            var pipe = GamePipe.Start(dir, Fnv(Path.GetFullPath(dir).ToLowerInvariant()));   // （测试里的假游戏也能连）
            pipe.Log = log;
            pipe.SetDown("lang.txt", "lang=" + (L.En ? "en" : "zh") + "\n");
            Session s;
            // 给了 --port 时按非局域网方式（不往 27016 广播房间），不占默认端口，测试可以并行跑
            try { s = new Session(host ? "host" : CliSpec ? "spec" : "client", t is ServerLink || t is WatchLink ? "server" : t != null ? "bridge" : port > 0 ? "server" : "lan", t, peer, port > 0 ? port : Session.GamePort, CliName ?? "", dir, backup, secret); }
            catch (SocketException ex) { log("开不了端口：" + ex.Message); return 2; }
            s.Log = log;
            s.Start();
            log("[lobby] " + s.Role + " 端口 " + s.T.LocalPort + " 目录 " + dir);
            var end = seconds > 0 ? DateTime.UtcNow.AddSeconds(seconds) : DateTime.MaxValue;
            var rotateAt = CliRotateAt >= 0 ? DateTime.UtcNow.AddSeconds(CliRotateAt) : DateTime.MaxValue;
            var stepAt = CliStepDownAt >= 0 ? DateTime.UtcNow.AddSeconds(CliStepDownAt) : DateTime.MaxValue;
            var upAt = CliSpecUpAt >= 0 ? DateTime.UtcNow.AddSeconds(CliSpecUpAt) : DateTime.MaxValue;
            var hdAt = CliHostDownAt >= 0 ? DateTime.UtcNow.AddSeconds(CliHostDownAt) : DateTime.MaxValue;
            var huAt = CliHostUpAt >= 0 ? DateTime.UtcNow.AddSeconds(CliHostUpAt) : DateTime.MaxValue;
            var last = DateTime.MinValue;
            long lastLoops = 0, lastSendLoops = 0;
            string refWhy = null, refMsg = null, cliDenied = null;
            while (DateTime.UtcNow < end)
            {
                Thread.Sleep(200);
                var mlkRef = s.T as IMpLink;
                if (s.Role != "host" && mlkRef != null && mlkRef.Mesh != null && mlkRef.Mesh.RefusedWhy != null)
                {
                    refWhy = mlkRef.Mesh.RefusedWhy;
                    refMsg = mlkRef.Mesh.RefusedMsg;
                    log("[lobby] 被房主拒绝：" + (string.IsNullOrEmpty(refMsg) ? refWhy : refMsg));
                    break;
                }
                var cmdPath = Path.Combine(dir, "cmd.txt");
                if (File.Exists(cmdPath))
                {
                    try
                    {
                        var cmdd = Kv.Read(cmdPath);
                        string c;
                        if (cmdd != null && cmdd.TryGetValue("cmd", out c))
                        {
                            if (c == "mptag")
                            {
                                string m, tm, st, x;
                                cmdd.TryGetValue("m", out m);
                                cmdd.TryGetValue("tm", out tm);
                                cmdd.TryGetValue("st", out st);
                                cmdd.TryGetValue("x", out x);
                                s.SyncMpTag(Session.BuildMpTag(m, tm, st, x));
                                var sl = s.T as ServerLink;
                                if (sl != null) sl.UpdateMpTag(m, tm, st, x);
                            }
                            else if (c == "duel" || c == "duelset" || c == "duelphase" || c == "duellat")
                            {
                                Session.ApplyDuelCmd(s, c, cmdd, log);
                            }
                            else if (c == "mpsize")     // 命令行 / 测试用（游戏面板走 MainForm.RunCmd 那份）
                            {
                                string nv; int n;
                                if (cmdd.TryGetValue("n", out nv) && int.TryParse(nv, out n)) Session.ApplyMpSize(s, n, log);
                            }
                            else if (c == "mpnohost")   // 房主：哪些人不接任房主（命令行 / 测试用）
                            {
                                string lv;
                                var mhN = s.T as IMpLink;
                                if (mhN != null && mhN.Mesh != null) mhN.Mesh.SetNoHost(cmdd.TryGetValue("l", out lv) ? lv : "");
                            }
                            else if (c == "mpai")       // 多人本地 AI（命令行 / 测试用）
                            {
                                string nv; int n;
                                if (cmdd.TryGetValue("n", out nv) && int.TryParse(nv, out n))
                                    Session.ApplyMpAi(s, n, 1, null, log);
                            }
                            else if (c == "ailevel")    // 命令行 / 测试用：运行中调 AI 难度
                            {
                                string lvStr; int lv;
                                if (cmdd.TryGetValue("level", out lvStr) && int.TryParse(lvStr, out lv) && lv >= 0 && lv < LocalAiSupport.LevelCount)
                                    s.UpdateMpAiConfig(lv, null);
                            }
                            else if (c == "maxspec")     // 观战 / 排队人数上限（命令行 / 测试用；游戏面板走 MainForm.RunCmd 那份）：对决开着时观众上限跟着改
                            {
                                string nv; int mx;
                                if (cmdd.TryGetValue("n", out nv) && int.TryParse(nv, out mx) && mx >= 0 && mx <= 16)
                                {
                                    SpecCfg.Max = Math.Min(mx, SpecCfg.OldMax);
                                    log("[lobby] 观战 / 排队人数上限 = " + mx);
                                }
                            }
                            else if (c == "stop")
                            {
                                try { File.Delete(cmdPath); } catch (Exception) { }
                                break;
                            }
                        }
                        File.Delete(cmdPath);
                    }
                    catch (Exception) { }
                }
                cliDenied = s.Role != "host" ? s.MpDeniedMsg : null;
                if (!string.IsNullOrEmpty(cliDenied))
                {
                    log("[lobby] 拒绝加入：" + cliDenied);
                    break;
                }
                if (DateTime.UtcNow >= rotateAt) { rotateAt = DateTime.MaxValue; log("[lobby] 打完换人：" + s.Rotate("测试")); }
                if (DateTime.UtcNow >= stepAt) { stepAt = DateTime.MaxValue; log("[lobby] 下去观战：" + s.StepDown()); }
                if (DateTime.UtcNow >= upAt) { upAt = DateTime.MaxValue; SpecCfg.NoQueue = false; SpecCfg.WantUp(); log("[lobby] 切回排队"); }
                if (DateTime.UtcNow >= hdAt) { hdAt = DateTime.MaxValue; log("[lobby] 主机下场：" + s.HostDown()); }
                if (DateTime.UtcNow >= huAt) { huAt = DateTime.MaxValue; log("[lobby] 主机回来打：" + s.HostUp()); }
                // 测试：服务器大厅排队要换连接（同 MainForm.QueueSwitch）
                var wl = s.T as WatchLink;
                var sl3 = s.T as ServerLink;
                ITransport nt = null;
                string nrole = null;
                if (wl != null && wl.TurnToken != null && SpecCfg.NoQueue) wl.TurnToken = null;
                if (wl != null && wl.TurnToken != null && wl.SpecMode)
                {
                    nt = new ServerLink(wl.Server, wl.RoomId, 0, "CLI", Path.Combine(dir, "state_remote.txt"), false) { AllowRelay = true, JoinToken = wl.TurnToken };
                    nrole = "client";
                }
                else if (sl3 != null && s.Role == "spec" && sl3.RoomId.Length > 0)
                {
                    nt = new WatchLink(sl3.Server, sl3.RoomId, Path.Combine(dir, "state_remote.txt")) { Down = true };
                    nrole = "spec";
                }
                if (nt != null)
                {
                    s.Stop();
                    s = new Session(nrole, "server", nt, null, Session.GamePort, "", dir, backup, secret);
                    s.Log = log;
                    s.Start();
                    log("[lobby] 排队换连接 → " + nrole);
                }
                if ((DateTime.UtcNow - last).TotalSeconds >= 2)
                {
                    double secs = last == DateTime.MinValue ? 0 : (DateTime.UtcNow - last).TotalSeconds;
                    long loops = s.Loops, sendLoops = s.SendLoops;
                    last = DateTime.UtcNow;
                    log("[lobby] " + (s.Connected ? "已连接 " + s.PeerStr : "未连接") + " 收包 " + s.RxSeen + " 发包 " + s.T.Tx
                        + " 地图 " + s.LocalMap + " 缺口 " + s.T.Gap + " " + s.Wire.RejText() + " " + s.Rel.StatText()
                        + (s.Wire.Hint().Length > 0 ? " 提示：" + s.Wire.Hint() : "")
                        + (s.T is Link && s.Role == "host" ? " 观战者 " + s.Spectators + " 转发 " + ((Link)s.T).SpecTx : "")
                        + (s.T is Link && s.Role == "spec" ? " 收到 主机 " + ((Link)s.T).SrcH + " 对手 " + ((Link)s.T).SrcC + " 排第 " + ((Link)s.T).QPos : "")
                        + (s.T is WatchLink ? " 收到 主机 " + ((WatchLink)s.T).SrcH + " 对手 " + ((WatchLink)s.T).SrcC + " 观战人数 " + ((WatchLink)s.T).Watchers + " " + ((WatchLink)s.T).Error : "")
                        + (s.T is ServerLink ? " 房间 " + ((ServerLink)s.T).RoomId + " 观战者 " + ((ServerLink)s.T).Watchers + " 上传 " + ((ServerLink)s.T).WatchTx : "")
                        + (s.T is Link && s.Role == "host" && MpCfg.Max >= 2 ? " 多人 " + ((Link)s.T).MpCount + " 位 收 " + ((Link)s.T).MpRx + " 转 " + ((Link)s.T).MpTx : "")
                        + (s.T is ServerLink && s.Role == "host" && MpCfg.Max >= 2 ? " 多人 " + ((ServerLink)s.T).MpCount + " 位" : "")
                        + (s.T is IMpLink && s.MpJoin ? " 多人 我是 " + ((IMpLink)s.T).MyPid + " 房间 " + ((IMpLink)s.T).MpSeen + " 人" : "")
                        + " 角色 " + s.Role + " 观战者 " + s.Spectators
                        + (secs > 0 ? " 轮询 收 " + Kv.F((loops - lastLoops) / secs, "0") + " / 发 " + Kv.F((sendLoops - lastSendLoops) / secs, "0") + " 次/秒" : ""));
                    lastLoops = loops;
                    lastSendLoops = sendLoops;
                }
            }
            s.Stop();
            pipe.Stop();
            log("[lobby] 管道：连上 " + pipe.Connects + " 次，收本机包 " + pipe.LocalIn + "，交远端包 " + pipe.RemoteOut + "，取包 " + pipe.Requests + " 次");
            Kv.WriteAtomic(Path.Combine(dir, "session.txt"), "role=none\nconnected=0\npeer=\nt=0\n"
                + (refWhy != null ? "refused=" + refWhy + "\nrefusedmsg=" + (refMsg ?? "") + "\n" : "")
                + (!string.IsNullOrEmpty(cliDenied) ? "denied=" + cliDenied + "\n" : ""));
            log("[lobby] 结束");
            w.Close();
            return 0;
        }
    }
}
