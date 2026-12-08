// 0.5：本地 AI 从哪来（联机程序这头）。
//   1. 编进来的（旧做法：游戏的 .cs 经 FORNET_GAME_CS 编进联机程序，实现 partial 方法 Register）——还认一个版本，之后删；
//   2. AI 插件 DLL（推荐）：适配 manifest 的 ai_plugin=<相对适配目录的 dll>。插件是 C ABI（下面"fnai_"那些导出），
//      联机程序用 LoadLibrary 载进来，外面包一层 PluginAi 实现 LocalAiApi.cs 的接口，Session / 面板那边看不出区别。
//      插件那头的通用导出代码在 aiplugin\AiPluginExports.cs（游戏把它和自己的 AI 一起编成 NativeAOT DLL）。
// ABI（版本 1，只追加不改序；docs/FORNET_ADAPTER.md "本地 AI 插件"）：字符串都是 UTF-8、以 0 结尾；
//   回字符串的导出都是 (…, byte* out, int cap) → 返回需要的字节数（不含结尾 0）；cap 不够时不写、调用方加大重来。
//   联机程序给插件的回调（FnaiCtx，cdecl）：
//     void log(int id, const char* s)                         某个 AI 的日志（id = 插件给的 AI 编号）
//     int  take(const char* dir, char* out, int cap)          取那个 AI 会话目录里对面最新的状态包；没有新的返回 -1
//     void set(const char* dir, const char* body)             交 AI 自己的状态包
//     void mpstate(int id, int pid, const char* body)         多人房 AI 机器人发状态包
//     int  lang(void)                                         1 = 英文
//     const char* plugin_dir / base_dir                       插件所在目录 / 联机程序所在目录（都以 \ 结尾）
// 只用 C# 5 语法（exe 用系统自带 csc 编）。
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ForNet
{
    static partial class LocalAiSupport
    {
        static readonly object gate = new object();
        static ILocalAiImpl builtIn, plugin;
        static bool builtInDone, pluginTried;
        public static string SourceName = "none";

        public static ILocalAiImpl Impl
        {
            get
            {
                lock (gate)
                {
                    if (!builtInDone)
                    {
                        builtInDone = true;
                        ILocalAiImpl i = null;
                        Register(ref i);
                        builtIn = i;
                        if (i != null) SourceName = "built-in";
                    }
                    if (builtIn != null) return builtIn;
                    if (!pluginTried && GameInfo.Loaded)        // 读完适配 manifest 才知道插件在哪；之前被问到就先当没有、不记住
                    {
                        pluginTried = true;
                        string why;
                        plugin = LocalAiPlugin.TryLoad(GameInfo.AiPlugin, out why);
                        SourceName = why;
                        if (!string.IsNullOrEmpty(GameInfo.AiPlugin)) NetLog.W("本地 AI 插件：" + why);
                    }
                    return plugin;
                }
            }
        }
        static partial void Register(ref ILocalAiImpl impl);     // 旧做法（编进来）；没有实现时编译器整个去掉这次调用

        public static bool Has { get { return Impl != null; } }
        public static int LevelCount { get { var i = Impl; return i != null ? i.LevelCount : 0; } }
        public static string LevelName(int n) { var i = Impl; return i != null ? i.LevelName(n) : ""; }
        public static IAiLoad NewLoad() { var i = Impl; return i != null ? i.NewLoad() : new NoLoad(); }
        public static IMpAiBot CreateMp(int pid, string name, int level, IAiLoad load) { var i = Impl; return i != null ? i.CreateMp(pid, name, level, load) : null; }
        public static string[] SetupLogPrefixes() { var i = Impl; return i != null ? i.SetupLogPrefixes() : new string[0]; }

        internal sealed class NoLoad : IAiLoad
        {
            public string[] CmdKeys { get { return new string[0]; } }
            public bool Set(string cmdKey, string v) { return false; }
            public bool LoadCfg(string cfgKey, string v) { return false; }
            public void SaveCfg(StringBuilder sb) { }
            public void LobbyKv(Action<string, string> kv) { }
            public IAiLoad Clone() { return this; }
        }
    }

    static class LocalAiPlugin
    {
        public const int AbiVersion = 1;

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string path);
        [DllImport("kernel32", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr mod, string name);

        [StructLayout(LayoutKind.Sequential)]
        struct Ctx
        {
            public int version, reserved;
            public IntPtr log, take, set, mpstate, lang, pluginDir, baseDir;
        }

        // 回调（插件 → 联机程序）
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void LogCb(int id, IntPtr s);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int TakeCb(IntPtr dir, IntPtr outp, int cap);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void SetCb(IntPtr dir, IntPtr body);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void MpStateCb(int id, int pid, IntPtr body);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int LangCb();

        // 导出（联机程序 → 插件）
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int InitFn(ref Ctx c);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int IntFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int StrFn(int what, int arg, byte[] outp, int cap);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int IdFn(int id);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void IdVoidFn(int id);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void IdIntFn(int id, int v);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int LoadGetFn(int h, int what, byte[] outp, int cap);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int LoadSetFn(int h, byte[] k, byte[] v);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int AiCreateFn(byte[] dir, int level, int load, byte[] backFrom);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int MpCreateFn(int pid, byte[] name, int level, int load);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void MpFeedFn(int id, int pid, byte[] body);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void MpMetaFn(int id, int hostPid, byte[] csv);

        static IntFn levelCount;
        static StrFn str;
        static IntFn loadNew;
        static IdFn loadClone;
        static IdVoidFn loadFree, logOn, mpStateOn, start, stop, free;
        static LoadGetFn loadGet;
        static LoadSetFn loadSet, loadCfg;
        static AiCreateFn aiCreate;
        static MpCreateFn mpCreate;
        static IdIntFn setLevel, setLoad, mpRemove;
        static MpFeedFn mpFeed;
        static MpMetaFn mpMeta;

        // 回调要一直活着（插件随时调）
        static LogCb logCb; static TakeCb takeCb; static SetCb setCb; static MpStateCb mpCb; static LangCb langCb;
        static IntPtr pluginDirMem, baseDirMem;
        internal static readonly Dictionary<int, Action<string>> Logs = new Dictionary<int, Action<string>>();
        internal static readonly Dictionary<int, Action<int, string>> MpStates = new Dictionary<int, Action<int, string>>();
        static readonly Dictionary<string, string> pending = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static ILocalAiImpl TryLoad(string path, out string why)
        {
            if (string.IsNullOrEmpty(path)) { why = "none"; return null; }
            var file = Path.GetFileName(path);
            try
            {
                if (!File.Exists(path)) { why = "plugin-failed:" + file + " 不存在"; return null; }
                var h = LoadLibraryW(path);
                if (h == IntPtr.Zero) { why = "plugin-failed:" + file + " LoadLibrary " + Marshal.GetLastWin32Error(); return null; }
                string missing = null;
                Func<string, Type, Delegate> get = (name, t) =>
                {
                    var p = GetProcAddress(h, name);
                    if (p == IntPtr.Zero) { if (missing == null) missing = name; return null; }
                    return Marshal.GetDelegateForFunctionPointer(p, t);
                };
                var init = (InitFn)get("fnai_init", typeof(InitFn));
                levelCount = (IntFn)get("fnai_level_count", typeof(IntFn));
                str = (StrFn)get("fnai_str", typeof(StrFn));
                loadNew = (IntFn)get("fnai_load_new", typeof(IntFn));
                loadClone = (IdFn)get("fnai_load_clone", typeof(IdFn));
                loadFree = (IdVoidFn)get("fnai_load_free", typeof(IdVoidFn));
                loadGet = (LoadGetFn)get("fnai_load_get", typeof(LoadGetFn));
                loadSet = (LoadSetFn)get("fnai_load_set", typeof(LoadSetFn));
                loadCfg = (LoadSetFn)get("fnai_load_cfg", typeof(LoadSetFn));
                aiCreate = (AiCreateFn)get("fnai_ai_create", typeof(AiCreateFn));
                mpCreate = (MpCreateFn)get("fnai_mp_create", typeof(MpCreateFn));
                setLevel = (IdIntFn)get("fnai_set_level", typeof(IdIntFn));
                setLoad = (IdIntFn)get("fnai_set_load", typeof(IdIntFn));
                logOn = (IdVoidFn)get("fnai_log_on", typeof(IdVoidFn));
                mpStateOn = (IdVoidFn)get("fnai_mp_state_on", typeof(IdVoidFn));
                start = (IdVoidFn)get("fnai_start", typeof(IdVoidFn));
                stop = (IdVoidFn)get("fnai_stop", typeof(IdVoidFn));
                free = (IdVoidFn)get("fnai_free", typeof(IdVoidFn));
                mpFeed = (MpFeedFn)get("fnai_mp_feed", typeof(MpFeedFn));
                mpRemove = (IdIntFn)get("fnai_mp_remove", typeof(IdIntFn));
                mpMeta = (MpMetaFn)get("fnai_mp_meta", typeof(MpMetaFn));
                if (missing != null) { why = "plugin-failed:" + file + " 缺导出 " + missing; return null; }

                logCb = OnLog; takeCb = OnTake; setCb = OnSet; mpCb = OnMpState; langCb = OnLang;
                pluginDirMem = Utf8Alloc(Path.GetDirectoryName(Path.GetFullPath(path)) + Path.DirectorySeparatorChar);
                baseDirMem = Utf8Alloc(Program.BaseDir);
                var c = new Ctx
                {
                    version = AbiVersion,
                    log = Marshal.GetFunctionPointerForDelegate(logCb),
                    take = Marshal.GetFunctionPointerForDelegate(takeCb),
                    set = Marshal.GetFunctionPointerForDelegate(setCb),
                    mpstate = Marshal.GetFunctionPointerForDelegate(mpCb),
                    lang = Marshal.GetFunctionPointerForDelegate(langCb),
                    pluginDir = pluginDirMem,
                    baseDir = baseDirMem,
                };
                int rc = init(ref c);
                if (rc != 0) { why = "plugin-failed:" + file + " init 返回 " + rc; return null; }
                why = "plugin:" + file;
                return new PluginImpl();
            }
            catch (Exception ex) { why = "plugin-failed:" + file + " " + ex.GetType().Name + " " + ex.Message; return null; }
        }

        // ---- 字符串工具 ----
        internal static byte[] Z(string s)
        {
            var b = Encoding.UTF8.GetBytes(s ?? "");
            var z = new byte[b.Length + 1];
            Buffer.BlockCopy(b, 0, z, 0, b.Length);
            return z;
        }
        static IntPtr Utf8Alloc(string s)
        {
            var z = Z(s);
            var p = Marshal.AllocHGlobal(z.Length);
            Marshal.Copy(z, 0, p, z.Length);
            return p;
        }
        internal static string FromPtr(IntPtr p)
        {
            if (p == IntPtr.Zero) return null;
            int n = 0;
            while (Marshal.ReadByte(p, n) != 0) n++;
            var b = new byte[n];
            Marshal.Copy(p, b, 0, n);
            return Encoding.UTF8.GetString(b);
        }
        // 调一个"回字符串"的导出：先 256 字节，不够按它说的再来一次
        internal static string Call(Func<byte[], int, int> f)
        {
            var buf = new byte[256];
            for (int k = 0; k < 3; k++)
            {
                int n = f(buf, buf.Length);
                if (n < 0) return null;
                if (n < buf.Length) return Encoding.UTF8.GetString(buf, 0, n);
                buf = new byte[n + 1];
            }
            return null;
        }
        internal static string[] Lines(string s)
        {
            if (string.IsNullOrEmpty(s)) return new string[0];
            return s.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
        }

        // ---- 回调 ----
        static void OnLog(int id, IntPtr s)
        {
            try
            {
                Action<string> a;
                lock (Logs) Logs.TryGetValue(id, out a);
                if (a != null) a(FromPtr(s));
            }
            catch (Exception) { }
        }
        static int OnTake(IntPtr dirP, IntPtr outp, int cap)
        {
            try
            {
                string dir = FromPtr(dirP), s;
                if (string.IsNullOrEmpty(dir)) return -1;
                lock (pending)
                {
                    if (!pending.TryGetValue(dir, out s) || s == null)
                    {
                        var pipe = GamePipe.For(dir);
                        s = pipe != null ? pipe.TakeLatestRemote() : null;
                        if (s == null) return -1;
                    }
                    var b = Encoding.UTF8.GetBytes(s);
                    if (b.Length + 1 > cap) { pending[dir] = s; return b.Length; }     // 留着，等它拿大一点的缓冲再来取
                    pending.Remove(dir);
                    Marshal.Copy(b, 0, outp, b.Length);
                    Marshal.WriteByte(outp, b.Length, 0);
                    return b.Length;
                }
            }
            catch (Exception) { return -1; }
        }
        static void OnSet(IntPtr dirP, IntPtr body)
        {
            try
            {
                string dir = FromPtr(dirP);
                var pipe = string.IsNullOrEmpty(dir) ? null : GamePipe.For(dir);
                if (pipe != null) pipe.SetLocal(FromPtr(body));
            }
            catch (Exception) { }
        }
        static void OnMpState(int id, int pid, IntPtr body)
        {
            try
            {
                Action<int, string> a;
                lock (MpStates) MpStates.TryGetValue(id, out a);
                if (a != null) a(pid, FromPtr(body));
            }
            catch (Exception) { }
        }
        static int OnLang() { return L.En ? 1 : 0; }

        // ---- 外面那层：实现 LocalAiApi.cs 的接口 ----
        sealed class PluginImpl : ILocalAiImpl
        {
            public int LevelCount { get { return levelCount(); } }
            public string LevelName(int i) { return Call((b, n) => str(1, i, b, n)) ?? ""; }
            public IAiLoad NewLoad() { int h = loadNew(); return h > 0 ? (IAiLoad)new PluginLoad(h) : new LocalAiSupport.NoLoad(); }
            public ILocalAi Create(string aiDir, int level, IAiLoad load, string backFrom)
            {
                var pl = load as PluginLoad;
                int id = aiCreate(Z(aiDir), level, pl != null ? pl.H : 0, Z(backFrom));
                return id > 0 ? new PluginAi(id) : null;
            }
            public IMpAiBot CreateMp(int pid, string name, int level, IAiLoad load)
            {
                var pl = load as PluginLoad;
                int id = mpCreate(pid, Z(name), level, pl != null ? pl.H : 0);
                return id > 0 ? new PluginMpBot(id, pid, name) : null;
            }
            public string[] SetupLogPrefixes() { return Lines(Call((b, n) => str(2, 0, b, n))); }
        }

        sealed class PluginLoad : IAiLoad
        {
            public readonly int H;
            public PluginLoad(int h) { H = h; }
            ~PluginLoad() { try { loadFree(H); } catch (Exception) { } }
            public string[] CmdKeys { get { return Lines(Call((b, n) => loadGet(H, 1, b, n))); } }
            public bool Set(string cmdKey, string v) { return loadSet(H, Z(cmdKey), Z(v)) != 0; }
            public bool LoadCfg(string cfgKey, string v) { return loadCfg(H, Z(cfgKey), Z(v)) != 0; }
            public void SaveCfg(StringBuilder sb) { sb.Append(Call((b, n) => loadGet(H, 2, b, n)) ?? ""); }
            public void LobbyKv(Action<string, string> kv)
            {
                foreach (var line in Lines(Call((b, n) => loadGet(H, 3, b, n))))
                {
                    int i = line.IndexOf('=');
                    if (i > 0) kv(line.Substring(0, i), line.Substring(i + 1));
                }
            }
            public IAiLoad Clone() { int h = loadClone(H); return h > 0 ? (IAiLoad)new PluginLoad(h) : new LocalAiSupport.NoLoad(); }
        }

        sealed class PluginAi : ILocalAi
        {
            readonly int id;
            public PluginAi(int id) { this.id = id; }
            public int Level { set { setLevel(id, value); } }
            public IAiLoad Load { set { var pl = value as PluginLoad; if (pl != null) setLoad(id, pl.H); } }
            public Action<string> Log { set { lock (Logs) Logs[id] = value; logOn(id); } }
            public void Start() { start(id); }
            public void Stop()
            {
                stop(id);
                free(id);
                lock (Logs) Logs.Remove(id);
            }
        }

        sealed class PluginMpBot : IMpAiBot
        {
            readonly int id, pid;
            readonly string name;
            public PluginMpBot(int id, int pid, string name) { this.id = id; this.pid = pid; this.name = name; }
            public int Pid { get { return pid; } }
            public string Name { get { return name; } }
            public int Level { set { setLevel(id, value); } }
            public IAiLoad Load { set { var pl = value as PluginLoad; if (pl != null) setLoad(id, pl.H); } }
            public Action<int, string> OnState { set { lock (MpStates) MpStates[id] = value; mpStateOn(id); } }
            public Action<string> Log { set { lock (Logs) Logs[id] = value; logOn(id); } }
            public void Start() { start(id); }
            public void Stop()
            {
                stop(id);
                free(id);
                lock (Logs) Logs.Remove(id);
                lock (MpStates) MpStates.Remove(id);
            }
            public void FeedPacket(int fromPid, string body) { mpFeed(id, fromPid, Z(body)); }
            public void RemovePlayer(int p) { mpRemove(id, p); }
            public void SetMeta(int hostPid, ICollection<int> aiPids)
            {
                var sb = new StringBuilder();
                if (aiPids != null) foreach (var p in aiPids) { if (sb.Length > 0) sb.Append(','); sb.Append(p); }
                mpMeta(id, hostPid, Z(sb.ToString()));
            }
        }
    }
}
