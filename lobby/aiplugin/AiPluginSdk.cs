// 0.5 本地 AI 插件 SDK（插件那头，通用）：游戏把自己的 AI 和本文件、AiPluginExports.cs、..\LocalAiApi.cs 一起编成 NativeAOT DLL，
// 适配 manifest 写 ai_plugin=<这个 dll>。联机程序本体（fornet_lobby.dll）对所有游戏是同一个文件，游戏代码一行都不进去。
// 游戏 AI 只经这里拿联机程序的东西（不碰 4net 内部类）：
//   AiHost.T(中文, 英文)   按联机程序当前语言选一个
//   AiHost.Now()          Unix 秒（double）
//   AiHost.Thread(名, 做什么)   开后台线程（异常只记日志）
//   AiHost.PluginDir / BaseDir   插件所在目录 / 联机程序所在目录（以 \ 结尾）
//   AiPipe.For(会话目录)   和那个 AI 会话交换状态包：TakeLatestRemote() 取对面最新的一包（没有新的 = null）、SetLocal(正文) 交自己的
//   AiKv                  4net 的 k=v 文本格式（Parse / F / Utf8）
// 游戏实现 partial 方法 AiPluginEntry.Register 给出自己的 ILocalAiImpl。
// 只用 C# 5 语法：游戏的单元测试可以用系统自带 csc 把 AI 连同本文件编成普通 exe（不编 AiPluginExports.cs，AiHost 用默认值）。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ForNet
{
    static class AiHost
    {
        public static Func<bool> LangEn;                    // 插件里由 AiPluginExports 接到联机程序；单元测试里没有 = 中文
        public static string PluginDir = AppDomain.CurrentDomain.BaseDirectory;
        public static string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
        public static string T(string zh, string en) { var f = LangEn; return f != null && f() ? en : zh; }
        public static double Now() { return (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds; }
        // 插件里的后台线程一律经这里：没接住的异常只记日志（插件在游戏进程里，漏出去的异常会直接结束游戏）
        public static Action<string> OnError = delegate { };
        public static System.Threading.Thread Thread(string name, Action a)
        {
            return new System.Threading.Thread(() =>
            {
                try { a(); }
                catch (System.Threading.ThreadAbortException) { }
                catch (Exception ex) { try { OnError("[" + name + "] " + ex); } catch (Exception) { } }
            }) { IsBackground = true, Name = name };
        }
    }

    sealed class AiPipe
    {
        public static Func<string, string> Take;            // (会话目录) → 对面最新一包 / null
        public static Action<string, string> Set;           // (会话目录, 正文)
        readonly string dir;
        AiPipe(string dir) { this.dir = dir; }
        public static AiPipe For(string dir) { return string.IsNullOrEmpty(dir) ? null : new AiPipe(dir); }
        public string TakeLatestRemote() { var f = Take; return f != null ? f(dir) : null; }
        public void SetLocal(string body) { var f = Set; if (f != null) f(dir, body); }
    }

    static class AiKv
    {
        public static readonly Encoding Utf8 = new UTF8Encoding(false);
        public static Dictionary<string, string> Parse(string text)
        {
            var d = new Dictionary<string, string>();
            foreach (var raw in (text ?? "").Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                int i = line.IndexOf('=');
                if (i > 0) d[line.Substring(0, i).Trim()] = line.Substring(i + 1).Trim();
            }
            return d;
        }
        public static string F(double v, string fmt) { return v.ToString(fmt, CultureInfo.InvariantCulture); }
    }

    static partial class AiPluginEntry
    {
        public static ILocalAiImpl Create() { ILocalAiImpl i = null; Register(ref i); return i; }
        static partial void Register(ref ILocalAiImpl impl);
    }
}
