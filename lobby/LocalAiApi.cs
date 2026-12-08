// F5：本地 AI 对手归游戏适配（11-13 拆分）。基底只留这层接口（0.5 起本文件只有接口，联机程序和 AI 插件两边都编它；
// 联机程序怎么找到 AI 在 LocalAiPlugin.cs，插件那头的导出在 aiplugin\）：
// 开 / 停、难度名、装备配置的透传（netcfg 行 / aiload 命令 / lobby.txt 行），出招逻辑一行都不在基底里。
// 游戏的 AI 实现下面这几个接口：0.5 起做成插件 DLL（manifest 的 ai_plugin，推荐；联机程序 DLL 对所有游戏是同一个文件），
// 旧做法编进联机程序（FORNET_GAME_CS + partial 方法 LocalAiSupport.Register）还认一个版本，之后删。
// 都没有时：难度列表为空、装备配置没有任何键、开本地 AI 报"这个版本没有本地 AI"。
using System;
using System.Collections.Generic;
using System.Text;

namespace ForNet
{
    // 一个正在跑的本地 AI（对战中也能换难度 / 装备，下一帧生效）
    interface ILocalAi
    {
        int Level { set; }
        IAiLoad Load { set; }
        Action<string> Log { set; }
        void Start();
        void Stop();
    }

    // 多人本地 AI 的一个机器人实例（只在主机进程内跑，收发状态包正文，不碰网络与房间管理）
    interface IMpAiBot
    {
        int Pid { get; }
        string Name { get; }
        int Level { set; }
        IAiLoad Load { set; }
        Action<int, string> OnState { set; }
        Action<string> Log { set; }
        void Start();
        void Stop();
        void FeedPacket(int pid, string body);
        void RemovePlayer(int pid);
        void SetMeta(int hostPid, ICollection<int> aiPids);
    }

    // AI 装备：键名和取值规则都由适配定，基底只负责存取和转发
    interface IAiLoad
    {
        string[] CmdKeys { get; }                   // 面板命令 aiload 认的键
        bool Set(string cmdKey, string v);          // 面板命令 aiload 的一项；不合法返回 false（整条命令不改）
        bool LoadCfg(string cfgKey, string v);      // netcfg.txt 的一行；不是自己的键 / 不合法返回 false（照旧用默认）
        void SaveCfg(StringBuilder sb);             // 写回 netcfg.txt（每项一行 key=value\n）
        void LobbyKv(Action<string, string> kv);    // lobby.txt 里给面板标当前选择的行
        IAiLoad Clone();
    }

    interface ILocalAiImpl
    {
        int LevelCount { get; }
        string LevelName(int i);                    // 按当前语言
        IAiLoad NewLoad();
        // aiDir = AI 那个 Session 的目录（net\ai\）；backFrom = 真人离开后重开时离开的人
        ILocalAi Create(string aiDir, int level, IAiLoad load, string backFrom);
        IMpAiBot CreateMp(int pid, string name, int level, IAiLoad load);
        string[] SetupLogPrefixes();                // 开局那几行日志的开头：重开 AI 时先不盖掉"XXX 已离开房间"
    }
}
