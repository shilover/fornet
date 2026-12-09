// 0.5 本地 AI 插件的 C ABI 导出（插件那头，通用；只在 NativeAOT 插件里编，.NET 8）。ABI 说明见 ..\LocalAiPlugin.cs 开头。
// 游戏不用改这个文件：把它和 AiPluginSdk.cs、..\LocalAiApi.cs、自己的 AI 一起编成 DLL 就行。
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace ForNet
{
    static unsafe class AiPluginExports
    {
        const int AbiVersion = 1;

        [StructLayout(LayoutKind.Sequential)]
        struct Ctx
        {
            public int version, reserved;
            public delegate* unmanaged[Cdecl]<int, byte*, void> log;
            public delegate* unmanaged[Cdecl]<byte*, byte*, int, int> take;
            public delegate* unmanaged[Cdecl]<byte*, byte*, void> set;
            public delegate* unmanaged[Cdecl]<int, int, byte*, void> mpstate;
            public delegate* unmanaged[Cdecl]<int> lang;
            public byte* pluginDir, baseDir;
        }

        static Ctx ctx;
        static ILocalAiImpl impl;
        static readonly object gate = new object();
        static readonly Dictionary<int, IAiLoad> loads = new Dictionary<int, IAiLoad>();
        static readonly Dictionary<int, object> ais = new Dictionary<int, object>();     // ILocalAi / IMpAiBot
        static int nextId;

        // ---- 字符串 ----
        static string S(byte* p)
        {
            if (p == null) return null;
            int n = 0;
            while (p[n] != 0) n++;
            return Encoding.UTF8.GetString(p, n);
        }
        static int Put(string s, byte* outp, int cap)
        {
            var b = Encoding.UTF8.GetBytes(s ?? "");
            if (b.Length + 1 <= cap && outp != null)
            {
                for (int i = 0; i < b.Length; i++) outp[i] = b[i];
                outp[b.Length] = 0;
            }
            return b.Length;
        }
        static void WithZ(string s, Action<IntPtr> a)
        {
            var b = Encoding.UTF8.GetBytes(s ?? "");
            var z = new byte[b.Length + 1];
            Buffer.BlockCopy(b, 0, z, 0, b.Length);
            fixed (byte* p = z) a((IntPtr)p);
        }
        static T Get<T>(Dictionary<int, T> d, int id) where T : class { lock (gate) { T v; return d.TryGetValue(id, out v) ? v : null; } }
        static int Add<T>(Dictionary<int, T> d, T v) { lock (gate) { int id = ++nextId; d[id] = v; return id; } }

        static void Log(int id, string s)
        {
            if (ctx.log == null) return;
            WithZ(s, p => ctx.log(id, (byte*)p));
        }

        [UnmanagedCallersOnly(EntryPoint = "fnai_init", CallConvs = new[] { typeof(CallConvCdecl) })]
        static int Init(Ctx* c)
        {
            try
            {
                if (c == null || c->version < 1) return -1;
                ctx = *c;
                AiHost.LangEn = () => ctx.lang != null && ctx.lang() == 1;
                AiHost.OnError = m => Log(0, m);     // id 0 = 不属于某个 AI 的日志，联机程序写进 net_conn.log
                if (ctx.pluginDir != null) AiHost.PluginDir = S(ctx.pluginDir);
                if (ctx.baseDir != null) AiHost.BaseDir = S(ctx.baseDir);
                AiPipe.Take = dir =>
                {
                    if (ctx.take == null) return null;
                    string got = null;
                    var buf = new byte[65536];
                    for (int k = 0; k < 3 && got == null; k++)
                    {
                        int n = 0;
                        var d = Encoding.UTF8.GetBytes(dir + "\0");
                        fixed (byte* dp = d) fixed (byte* bp = buf) n = ctx.take(dp, bp, buf.Length);
                        if (n < 0) return null;
                        if (n + 1 <= buf.Length) got = Encoding.UTF8.GetString(buf, 0, n);
                        else buf = new byte[n + 1];
                    }
                    return got;
                };
                AiPipe.Set = (dir, body) =>
                {
                    if (ctx.set == null) return;
                    var d = Encoding.UTF8.GetBytes(dir + "\0");
                    var b = Encoding.UTF8.GetBytes((body ?? "") + "\0");
                    fixed (byte* dp = d) fixed (byte* bp = b) ctx.set(dp, bp);
                };
                impl = AiPluginEntry.Create();
                return impl != null ? 0 : -2;
            }
            catch (Exception) { return -3; }
        }

        [UnmanagedCallersOnly(EntryPoint = "fnai_abi", CallConvs = new[] { typeof(CallConvCdecl) })]
        static int Abi() { return AbiVersion; }

        [UnmanagedCallersOnly(EntryPoint = "fnai_level_count", CallConvs = new[] { typeof(CallConvCdecl) })]
        static int LevelCount() { try { return impl != null ? impl.LevelCount : 0; } catch (Exception) { return 0; } }

        // what：1 = 难度名（arg = 第几档），2 = 开局日志前缀（每行一个）
        [UnmanagedCallersOnly(EntryPoint = "fnai_str", CallConvs = new[] { typeof(CallConvCdecl) })]
        static int Str(int what, int arg, byte* outp, int cap)
        {
            try
            {
                if (impl == null) return -1;
                if (what == 1) return Put(impl.LevelName(arg), outp, cap);
                if (what == 2) return Put(string.Join("\n", impl.SetupLogPrefixes() ?? new string[0]), outp, cap);
                return -1;
            }
            catch (Exception) { return -1; }
        }

        // ---- 装备 ----
        [UnmanagedCallersOnly(EntryPoint = "fnai_load_new", CallConvs = new[] { typeof(CallConvCdecl) })]
        static int LoadNew() { try { var l = impl != null ? impl.NewLoad() : null; return l != null ? Add(loads, l) : 0; } catch (Exception) { return 0; } }

        [UnmanagedCallersOnly(EntryPoint = "fnai_load_clone", CallConvs = new[] { typeof(CallConvCdecl) })]
        static int LoadClone(int h) { try { var l = Get(loads, h); return l != null ? Add(loads, l.Clone()) : 0; } catch (Exception) { return 0; } }

        [UnmanagedCallersOnly(EntryPoint = "fnai_load_free", CallConvs = new[] { typeof(CallConvCdecl) })]
        static void LoadFree(int h) { lock (gate) loads.Remove(h); }

        // what：1 = 命令键（每行一个），2 = netcfg 行（SaveCfg 原样），3 = lobby.txt 行（k=v，每行一个）
        [UnmanagedCallersOnly(EntryPoint = "fnai_load_get", CallConvs = new[] { typeof(CallConvCdecl) })]
        static int LoadGet(int h, int what, byte* outp, int cap)
        {
            try
            {
                var l = Get(loads, h);
                if (l == null) return -1;
                if (what == 1) return Put(string.Join("\n", l.CmdKeys ?? new string[0]), outp, cap);
                var sb = new StringBuilder();
                if (what == 2) l.SaveCfg(sb);
                else if (what == 3) l.LobbyKv((k, v) => sb.Append(k).Append('=').Append((v ?? "").Replace("\n", " ")).Append('\n'));
                else return -1;
                return Put(sb.ToString(), outp, cap);
            }
            catch (Exception) { return -1; }
        }

        [UnmanagedCallersOnly(EntryPoint = "fnai_load_set", CallConvs = new[] { typeof(CallConvCdecl) })]
        static int LoadSet(int h, byte* k, byte* v) { try { var l = Get(loads, h); return l != null && l.Set(S(k), S(v)) ? 1 : 0; } catch (Exception) { return 0; } }

        [UnmanagedCallersOnly(EntryPoint = "fnai_load_cfg", CallConvs = new[] { typeof(CallConvCdecl) })]
        static int LoadCfg(int h, byte* k, byte* v) { try { var l = Get(loads, h); return l != null && l.LoadCfg(S(k), S(v)) ? 1 : 0; } catch (Exception) { return 0; } }

        // ---- AI ----
        [UnmanagedCallersOnly(EntryPoint = "fnai_ai_create", CallConvs = new[] { typeof(CallConvCdecl) })]
        static int AiCreate(byte* dir, int level, int load, byte* backFrom)
        {
            try
            {
                if (impl == null) return 0;
                var l = Get(loads, load) ?? impl.NewLoad();
                var bf = S(backFrom);
                var a = impl.Create(S(dir), level, l, string.IsNullOrEmpty(bf) ? null : bf);
                return a != null ? Add(ais, (object)a) : 0;
            }
            catch (Exception) { return 0; }
        }

        [UnmanagedCallersOnly(EntryPoint = "fnai_mp_create", CallConvs = new[] { typeof(CallConvCdecl) })]
        static int MpCreate(int pid, byte* name, int level, int load)
        {
            try
            {
                if (impl == null) return 0;
                var b = impl.CreateMp(pid, S(name), level, Get(loads, load));
                return b != null ? Add(ais, (object)b) : 0;
            }
            catch (Exception) { return 0; }
        }

        [UnmanagedCallersOnly(EntryPoint = "fnai_set_level", CallConvs = new[] { typeof(CallConvCdecl) })]
        static void SetLevel(int id, int lv)
        {
            try
            {
                var o = Get(ais, id);
                var a = o as ILocalAi; if (a != null) a.Level = lv;
                var b = o as IMpAiBot; if (b != null) b.Level = lv;
            }
            catch (Exception) { }
        }

        [UnmanagedCallersOnly(EntryPoint = "fnai_set_load", CallConvs = new[] { typeof(CallConvCdecl) })]
        static void SetLoad(int id, int load)
        {
            try
            {
                var o = Get(ais, id);
                var l = Get(loads, load);
                if (l == null) return;
                var a = o as ILocalAi; if (a != null) a.Load = l.Clone();
                var b = o as IMpAiBot; if (b != null) b.Load = l.Clone();
            }
            catch (Exception) { }
        }

        [UnmanagedCallersOnly(EntryPoint = "fnai_log_on", CallConvs = new[] { typeof(CallConvCdecl) })]
        static void LogOn(int id)
        {
            try
            {
                var o = Get(ais, id);
                Action<string> f = s => Log(id, s);
                var a = o as ILocalAi; if (a != null) a.Log = f;
                var b = o as IMpAiBot; if (b != null) b.Log = f;
            }
            catch (Exception) { }
        }

        [UnmanagedCallersOnly(EntryPoint = "fnai_mp_state_on", CallConvs = new[] { typeof(CallConvCdecl) })]
        static void MpStateOn(int id)
        {
            try
            {
                var b = Get(ais, id) as IMpAiBot;
                if (b == null) return;
                b.OnState = (pid, body) =>
                {
                    if (ctx.mpstate == null) return;
                    WithZ(body, p => ctx.mpstate(id, pid, (byte*)p));
                };
            }
            catch (Exception) { }
        }

        [UnmanagedCallersOnly(EntryPoint = "fnai_start", CallConvs = new[] { typeof(CallConvCdecl) })]
        static void Start(int id)
        {
            try
            {
                var o = Get(ais, id);
                var a = o as ILocalAi; if (a != null) a.Start();
                var b = o as IMpAiBot; if (b != null) b.Start();
            }
            catch (Exception) { }
        }

        [UnmanagedCallersOnly(EntryPoint = "fnai_stop", CallConvs = new[] { typeof(CallConvCdecl) })]
        static void Stop(int id)
        {
            try
            {
                var o = Get(ais, id);
                var a = o as ILocalAi; if (a != null) a.Stop();
                var b = o as IMpAiBot; if (b != null) b.Stop();
            }
            catch (Exception) { }
        }

        [UnmanagedCallersOnly(EntryPoint = "fnai_free", CallConvs = new[] { typeof(CallConvCdecl) })]
        static void Free(int id) { lock (gate) ais.Remove(id); }

        [UnmanagedCallersOnly(EntryPoint = "fnai_mp_feed", CallConvs = new[] { typeof(CallConvCdecl) })]
        static void MpFeed(int id, int pid, byte* body) { try { var b = Get(ais, id) as IMpAiBot; if (b != null) b.FeedPacket(pid, S(body)); } catch (Exception) { } }

        [UnmanagedCallersOnly(EntryPoint = "fnai_mp_remove", CallConvs = new[] { typeof(CallConvCdecl) })]
        static void MpRemove(int id, int pid) { try { var b = Get(ais, id) as IMpAiBot; if (b != null) b.RemovePlayer(pid); } catch (Exception) { } }

        [UnmanagedCallersOnly(EntryPoint = "fnai_mp_meta", CallConvs = new[] { typeof(CallConvCdecl) })]
        static void MpMeta(int id, int hostPid, byte* csv)
        {
            try
            {
                var b = Get(ais, id) as IMpAiBot;
                if (b == null) return;
                var list = new List<int>();
                foreach (var part in (S(csv) ?? "").Split(','))
                {
                    int p;
                    if (int.TryParse(part.Trim(), out p)) list.Add(p);
                }
                b.SetMeta(hostPid, list);
            }
            catch (Exception) { }
        }
    }
}
