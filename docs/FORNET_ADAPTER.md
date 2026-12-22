# 4net 游戏适件接口（F6，2026-11-13；宿主 0.2.0）

> **注意**：适配层只做游戏适配（游戏 SDK），玩法搬进 `mods\<名>\`（基础联机包 + 往上堆的 mod），宿主 0.3.0 加了 mod 机制（`fornet_mods.lua`）。

> 给"想用 4net 给另一款 UE4SS 游戏做联机"的人看。宿主的实现在 `lua/fornet_host.lua`。这份文档不点名任何具体游戏；一个具体适件和这里各项的对照由那个适件自己的仓库维护。
> 宿主负责：找到适件、交出目录、执行适件、登记网络核模块实例、跑主循环的调度、检查适件接口表。适件负责：给每个网络核模块它要的游戏钩子（ctx）、每拍做什么、接口表里那几个函数。

## 1. 三层，各管什么

| 层 | 在哪 | 权限 | 一个安装里几个 |
|---|---|---|---|
| 宿主 + 网络核 | `<模组>\Scripts\main.lua`（宿主）+ `Scripts\fornet_*.lua` + 联机程序 `fornet_lobby.dll` | 不碰游戏对象 | 1 |
| 游戏适件 | `<模组>\games\<名字>\` | **全权限**（要生成替身、读血量、放招） | 1（`games\games.txt` 选） |
| 扩展包 | `<模组>\ext\<名字>\` | 沙箱 + 受限 API（`docs/EXTENSIONS_API.md`），碰不到游戏对象 | 多个 |

适件是"这款游戏怎么联机"，扩展包是"在已有的联机上加功能"。作者只为宿主和自己写的适件负责；扩展包各自负责。

## 2. 目录

```
<UE4SS>\Mods\<模组名>\
  Scripts\main.lua          宿主（UE4SS 只认这个文件）
  Scripts\fornet_*.lua      网络核 / 面板 / HUD / 对局框架 / 扩展包框架
  fornet_lobby.dll          联机程序（NativeAOT；游戏适件的 C# 可以编进来，见第 5 节）
  games\games.txt           可选：第一行非注释的名字 = 用哪个适件；没有就按目录名排序取第一个
  games\<名字>\manifest.txt
  games\<名字>\main.lua     适件入口（manifest 的 entry 可以换名字）
  ext\<名字>\…              扩展包
  net\  rec\  logs\         运行时数据（模组目录下，不在适件目录里）
```

## 3. 宿主做什么 / 交给适件什么

1. 从自己的路径（`debug.getinfo`）或 UE4SS 放进 `package.path` 的 `Scripts\` 推出模组目录。
2. 列 `games\`（先读 `games.txt`，没有再 `dir /b /ad`），选一个，读 `manifest.txt`：

   | 键 | 必填 | 说明 |
   |---|---|---|
   | `name` | 是 | 和目录名一致，不一致就跳过 |
   | `entry` | 否 | 入口文件，默认 `main.lua`；只能是本目录下的文件名 |
   | `needsFornet` | 否 | 宿主版本下限，宿主比它旧就跳过 |
   | `title` | 否 | 日志里显示 |

3. `package.path` 前面加 `games\<名字>\?.lua;Scripts\?.lua;`——适件自己的模块优先，`require("fornet_core")` 等照常能找到。
4. 设全局 `FORNET`，然后 `loadfile` + `pcall` 执行入口；任何一步不对只往 UE4SS 控制台打一行 `[fornet] …`，不抛出、不影响游戏。

`FORNET` 表：

| 字段 | 含义 |
|---|---|
| `VERSION` | 宿主版本（现在 `0.2.0`） |
| `ROOT` | 模组目录（`net\` `ext\` `logs\` 和联机程序 DLL 都在这） |
| `GAME` / `GAME_DIR` | 适件名字 / 适件目录 |
| `SCRIPTS` | `Scripts\`（fornet 模块） |
| `manifest` | 读到的 manifest 表 |
| `log(fmt, ...)` | 往控制台打 `[fornet]` 行 |
| `verCmp(a, b)` | 版本比较（-1 / 0 / 1） |
| `adopt(name, mk)` | 包一层网络核模块的构造函数：构造一次、实例登记到 `mods[name]`（0.2.0） |
| `mods` | 已登记的网络核模块实例：`mods.fornet_match` 等（0.2.0） |
| `loop.paced(sec, tick, alive, idle)` | 主循环调度：每帧检查、按时钟累加到点跑 `tick`、落后超过 0.1 秒不补；`alive` 假时循环自己停；`idle` 每帧先调。退路：固定间隔 → 异步链。返回 `"frame"` / `"delay"` / `"async"` / nil（0.2.0） |
| `loop.frame(fn)` / `loop.async(ms, fn)` | 每帧（游戏线程）/ 异步定时；没有这个能力返回 false（0.2.0） |
| `adapter` | **适件设**：接口表（第 4 节），宿主执行完入口后检查、记一行 |
| `IFACE` | 接口表要的键名列表 |

适件应该：模组目录用 `FORNET.ROOT`；自己的数据文件用 `FORNET.GAME_DIR`。单独跑（没有宿主，比如测试）时自己补一个 `FORNET = { ROOT = …, GAME_DIR = …, standalone = true }`。

## 4. 接口表和网络核模块

### 4.1 接口表 `FORNET.adapter`（适件在入口里设）

| 键 | 是什么 |
|---|---|
| `name` / `version` | 适件名字 / 版本 |
| `tick` | 每拍做什么（宿主 `loop.paced` 按拍调） |
| `makePacket(p1, tn)` | 生成并发出我的状态包 |
| `applyPacket(p1, tn)` | 收对方的包、驱动替身 |
| `spawnPuppet` / `removePuppet` | 生成 / 收起替身 |
| `matchDeps` | 返回 `{ step =, follow = }`：对局框架回调游戏的钩子表（倒下、关输入、归位、无敌、清状态…），给 `fornet_match.hostStep / clientStep / followHost` |
| `onMapChange(...)` | 切图前：冻结循环、藏替身、丢旧引用 |

宿主缺哪项会在控制台写"接口表缺 …"，但照样跑——接口表是给扩展、工具和以后的第二个适件认的约定，不是开关。

### 4.2 网络核模块：适件给钩子，宿主登记

每个模块是 `require("fornet_xxx")` 返回的构造函数，`mk(ctx)` 装出实例。**ctx 里是这款游戏的钩子**（字体路径、怎么判断对象有效、怎么拿玩家控制器…），只有适件知道，所以模块由适件构造；
有宿主时经 `FORNET.adopt` 包一层，实例登记进 `FORNET.mods`，同一个模块只构造一次：

```lua
local ok, mk = pcall(require, "fornet_match")
if ok and FORNET and FORNET.adopt then mk = FORNET.adopt("fornet_match", mk) end
FMATCH = mk({ out = out, MATCH = MATCH, ... })
```

| 模块 | ctx 要什么 | 适件挂进去的点 |
|---|---|---|
| `fornet_log` | ROOT / LOG / TAG / keyPrints | `out(fmt, ...)` 写日志 |
| `fornet_core` | out / NET_DIR / F_LOCAL / valid / short / pathOf / zhFont | 文件 / 命名管道 / 中英文 `T` / 本地偏好 `PREF` |
| `fornet_net` | out / NET_DIR / fileWrite / fileReadKV | 可靠事件 `REL.on[<类型>] = fn`；延迟测量 `LAT` |
| `fornet_match` | 见文件头 | `stepDeps / followDeps`（= 接口表 matchDeps）、`on / fire`、`addRules`、`addRows`、`addWire`、`guard` |
| `fornet_hud` | out / valid / getP1PC / gstat / LANG / … | 屏幕文字底座 |
| `fornet_ui` | out / now / ROOT / NET_DIR / T / fileWrite / fileReadKV / PIPE / consent / … | `page` / `pagePrefixReg` / `addMode` / `statusPre` / `pollHooks` / `defaultItems` / `pingMs` |
| `fornet_ext` | out / ROOT / T / CONSENT / PREF / COL / readKV / writeFile / netuiCmd / transport | 扫 `ext\`、"已加载的扩展"页 |

### 4.3 适件直接用到的网络核字段

各模块返回的表（`NETUI.*`、`FMATCH.*`、`LAT.*` …）上的字段就是网络核给适件的 API。建议适件仓库从自己的代码生成一份"用到了哪些字段"的清单（分"读 / 调用"和"往里写的扩展点"），
并用测试卡住清单和代码一致：网络核改了清单里的名字 = 接口变更，适件用到新字段时先更新清单。

### 4.4 主循环

调度在宿主（`FORNET.loop.paced`，和老代码一字不差地搬过去）；每拍做什么、空帧里补发上一拍的包、看门狗诊断（卡在管道里没有）还是适件的。
看门狗重启主循环时给新的代号，旧循环靠 `alive` 返回假自己退出。没有宿主时（老布局 / 测试）适件走自己原来那份调度。

## 5. 联机程序里的游戏部分（0.5 起：manifest + 插件，不编进联机程序）

**原则：联机程序 `fornet_lobby.dll` 对所有游戏是同一个文件。** 游戏不往里编任何代码；游戏要给的东西只有两条路：
数据写在适配 `manifest.txt` 里，代码做成插件 DLL（C ABI）。4net 缺什么能力，就在 4net 里加一个对任何游戏都讲得通的挂接点。

### 5.1 manifest 里给联机程序的键（启动时读，`GameInfo.Load`）

| 键 | 作用 |
|---|---|
| `mod_name` `process` `game_zh` `game_en` `title_zh` `title_en` `app_version` `ranked_zh` `ranked_long_zh` `ranked_mode_zh` | 名字、进程名、版本号（握手时发给对方）、排位方式的名字 |
| `wire_server` `wire_peer` `wire_salt` `wire_env` `wire_abi` `wire_pipe` | 线上协议名（见 [USAGE.md 第 4 节](USAGE.md)）：已经有玩家在用某套名字时一个字节都不能改 |
| `save_dir` `save_file` `save_backup_dir` | 开局前备份存档 |
| `identity_save_root` `identity_slot` `identity_account` | 本机存档身份 `localstore=`（下面 5.3） |
| `ai_plugin` | 本地 AI 插件 DLL，相对适配目录（下面 5.2） |

- manifest 在哪：命令行 `--game-manifest <文件或目录>` > 环境变量 `FORNET_GAME_MANIFEST` > 联机程序所在目录的 `games\<名>\manifest.txt`（同 Lua 宿主的选法）。
  在模组目录外跑联机程序的测试 / 工具用前两种，或者在联机程序旁边摆一份同样的 `games\` 目录。
- `GameInfo` / `WireTag` 第一次被用到时就读 manifest，所以静态字段里读名字、读 `<wire_env>XXX` 环境变量的地方都拿得到游戏的值。
- 联机程序在 lobby.txt 报 `gamesrc=`（`manifest:<适配名>` / `default`）和 `aisrc=`（`none` / `plugin:<文件>` / `plugin-failed:<原因>` / `built-in`）。
  Lua 面板见到 `gamesrc` 不是本适配的 manifest 就拦下开房 / 加入（不然会用中性协议名、和装了这个游戏的人互相不认）。
- `--print-game <文件>`：把读到的全部值写出来后退出，适配作者核对用。

### 5.2 本地 AI 插件（`ai_plugin=`，ABI 版本 1）

- 游戏实现 `lobby\LocalAiApi.cs` 里的接口（`ILocalAiImpl` / `ILocalAi` / `IMpAiBot` / `IAiLoad`），和 4net 的插件 SDK
  `lobbyiplugin\AiPluginSdk.cs` + `AiPluginExports.cs` + `lobby\LocalAiApi.cs` 一起编成 NativeAOT 原生 DLL；
  在自己的代码里实现 partial 方法 `AiPluginEntry.Register(ref ILocalAiImpl)`。
- 游戏 AI 只经 SDK 拿联机程序的东西：`AiHost.T / Now / Thread / PluginDir / BaseDir`、`AiPipe.For(会话目录)`（取对面最新状态包、交自己的）、`AiKv`。
- 联机程序用 LoadLibrary 载它，只认 `fnai_*` 导出（`fnai_init / fnai_level_count / fnai_str / fnai_load_* / fnai_ai_create / fnai_mp_create / fnai_set_* / fnai_log_on / fnai_mp_state_on / fnai_start / fnai_stop / fnai_free / fnai_mp_*`），
  外面包一层实现同一套接口（`lobby\LocalAiPlugin.cs`），Session / 面板看不出区别。ABI 只追加、不改序（`fnai_abi` 报版本）。
- 插件和联机程序是两个独立映像，不共享托管对象；插件里的线程一律经 `AiHost.Thread`（异常只记日志，不把游戏带崩）。

### 5.3 本机存档身份（`localstore=`）

`identity_save_root` = 存档根目录（相对路径，从 net 目录往上一级一级找）；`identity_slot` = 账号目录里必须有的存档文件；
`identity_account` = `bridge_id`（账号目录名是纯数字的桥接 ID：桥接就绪时选自己 ID 那个，否则只有一个账号时选它）或 `single`。
环境变量 `<wire_env>SAVE_ACCOUNT_DIR` 可指定账号目录。结果是哈希，只写本机 session.txt，永远不进任何包。

### 5.4 旧做法（0.6 删除）

编进联机程序：环境变量 `FORNET_GAME_CS` = 分号分隔的 `.cs` 绝对路径，实现 partial 方法 `GameInfo.Configure` / `WireTag.Configure` / `LocalAiSupport.Register`。
这样编出来的联机程序就不是通用的了；0.5 还认（编进去的优先），下一个版本删掉。

## 6. 房间控制消息与能力边界（2026-11-22）

- `mptag` 命令接收 `m=<适件模式名>` / `tm=0|1` / `st=idle|cd|fight`，生成 `m=...;tm=...;st=...`。模式名没有枚举白名单；玩家开的服务器大厅房通过 REG 第 19 段原样登记，列表第 12 列带回标签。不要靠标签显示推断玩法已经实现。
- 多人网络入房已经允许中途加入：`MpCfg.MidJoin=true`，局域网 / 桥接 / 玩家开的服务器大厅房共用此规则；大厅 JOIN 仅检查满员等既有条件。服务器自己开的 `--room mp` 也允许 cd/fight 时加入。新成员是否参加当前对局、个人计时、初始化与观战由游戏玩法决定，不由网络分配编号决定。旧版 1v1 的既有规则不变。
- `--room mp` 的列表模式不读取玩家房的 REG / mptag，而是读取当前对局主机经过鉴权的 `SSTATE` 正文 `mpx=<模式>:<分队>:...` 与 `mpm=<阶段>:...`。因此适件新模式还要发送对应的状态字段。
- 控制消息沿用现有 `@duel:<正文>` 约定。玩家开的房由房主可靠聊天路径盖章；服务器自己开的房由 `serverRoomChat` 验证会话端点与口令后盖为 `@duel@<真实 pid>:<正文>`，拒绝客户端提交的 `@duel@`。控制正文保留 `|`，普通聊天仍清洗分隔符。接收方拿到 `chatn <昵称>|<带盖章正文>`，仍必须验证正文声称的身份与盖章一致；盖章不证明伤害、掉落、物品或击杀属实。
- 官方服务器房的 SCHAT 是 UDP 广播，不是带 ACK 的可靠事件，且不回送给发送者。聊天在 `InterceptEnqueue` 直接发送一次，不进入永远收不到 ACK 的可靠队列，避免同批后续聊天被首条阻塞。需要上层超时重试、请求编号、回执与幂等；不得把它描述成可靠同步。控制文本（含 `@duel:` 前缀）最多 1024 个 UTF-8 字节，C# 发送端和服务器均整条拒绝超长输入，不截断结构化协议；普通聊天仍为 200 个 JS 字符。服务器控制包入口默认上限 1400 字节，1024 字节控制文本加口令/包头仍在上限内；8192 字节只适用于另一条状态转发路径。自建服可用 `--smax-packet` 调低包上限，适件不能假设所有运营者都用默认值。
- `MpMesh.BroadcastState` 可以传递适件构造的状态包；`BroadcastAiState` 只为房主登记的本地机器人编号代发状态，`IMpAiBot` 接收与生成状态正文。这些都不是引擎 Actor 复制接口。基底没有原生 NPC/Boss 的网络实体 ID、生成/销毁复制、行为与动画驱动、权威血量/伤害裁决、死亡/掉落单次结算或中途加入快照。
- 所以发送 Boss 名字/位置通报不等于共享 Boss，发送血量数值也不等于共享伤害。原生共享敌人需要游戏适件实现上述全部生命周期与权威校验；现有本地机器人不能直接当成任意原生敌人的复制能力。

- 服务器房里哪些聊天算结构化控制信封、拿独立的 control 预算（`--srate-control` / `--sburst-control`），由 `--control-head` / `--control-ops`（`WIRE_DEFAULTS.controlHead / controlOps`）配置；4net 默认空 = 不给任何聊天 control 预算。信封格式属于游戏 / 玩法 mod，游戏的生成服务端填默认值（填它自己玩法 mod 的信封头）。
- 本机存档身份 `localstore=`（`LocalStorageIdentity`，适件注入 `Resolve`）按需：只有启用着的 mod（`mods\<名>\on.txt`）在 `manifest.txt` 里写 `localstore=1` 时，联机程序才解析并写进 session.txt（`Wanted`，5 秒缓存）；永远不进任何包。

回归测试：`python -X utf8 -I tests/test_mp_admission.py`（只需 Node.js，无游戏或联机程序构建），覆盖真实 UDP 标签透传、中途加入、满员拒绝、服务器控制盖章及伪造拒绝。加参数 `lobby/FornetLobby-base.exe` 可验证编译程序的同批连续控制发送和盖章回包交付，`tests/run_all.py` 默认包含这项。它不证明游戏已经完成新成员初始化或原生敌人同步。

## 7. 版本

宿主 `0.5.8`：`U.skin`（可选）= 整页自己画（画布在 `fornet_ui_kit.lua`），出错退回原来的面板；服务器大厅方式也列排位房（标签 `rk=1`，`UI.netuiTargets` 第三个返回值）；房间端口不许用房间发现端口。宿主 `0.5.7`：局域网方式和其他方式同一套规则，开房 / 加入 / 观战 / 开房间列表先要同意（0.5.6 不问）。`0.5.6`：加"附近的人"（服务器只介绍，玩家之间直连，直连不通时走桥接）；局域网方式开房 / 加入 / 观战和单纯看标签页不再要同意，数据要经服务器或桥接时照旧要；排位方式不再自动拉数值表；游戏有自己的统一协议页时给 `CONSENT.unified(键)` 返回 true，那些项就不在插件页列；面板加宽到 1240，标题栏多中英切换按钮。`0.5.5`：局域网开房时主机又会把房间通知发给每个 Tailscale 在线节点，两边装了同一个 Tailscale 网络时房间会自动出现在局域网列表里（0.5.3 去掉过）；可加入列表不再列 Tailscale 在线节点（在线不等于开了房）。`0.5.4` 撤回、没发布。`0.5.3`：联机程序 DLL 去掉容易被杀毒软件误报的写法（HMAC 自己算、命名管道直接调 Win32、DLL 里不用 `Process`、不启动外部程序、不定时读剪贴板），行为不变（局域网里 Tailscale 上的房间不再自动出现，0.5.5 恢复）。`0.5.2`：房主卡几秒时客机不急着接任，接任后旧房主回来并回同一间房；lobby 状态键名允许带点（插件回话能收到）；面板标题栏可选按钮（`nav = "head"`）。`0.5.1`：联机程序 DLL 可重复编译，同一个提交在任何目录编出来逐字节一样，游戏可以核对自己带的 4net 没被改过。`0.5.0`：联机程序 DLL 对所有游戏是同一个文件（第 5 节）。更早：`0.2.0`（0.1.0 = F6 第一步：找适件 / 交目录；0.2.0 = 第二步：adopt / mods / loop / 接口表检查）。manifest 的 `needsFornet` 按它比；适件只用到第一步的东西就写 0.1.0，用到第二步的（adopt / loop）要么写 0.2.0，要么先判断 `FORNET.adopt` / `FORNET.loop` 在不在。
