# 杀毒误报：做法和发版检查

联机程序是没签名、会联网的原生 DLL，模组网站（例如 Nexus Mods）会自动扫毒，扫出来就隔离。
这份文档记 2026-12-15 排查出来、**已经确认**的结论，给 4net 自己和以后接 4net 的游戏用。

## 一、已确认的结论

| 结论 | 怎么确认的 |
|---|---|
| 杀毒引擎分两类：**按特征码 / 启发式判的**（ClamAV、Kaspersky 等）和**机器学习打分的**（Elastic、CrowdStrike、Cynet、APEX、DeepInstinct 等） | VirusTotal 上看报毒名：`Win.Malware.Xxx-数字`、`VHO:...gen` 是前一类；`Malicious (moderate Confidence)`、`malicious_confidence_60%`、`score: 100` 是后一类 |
| **模组网站拦的是前一类**。只剩机器学习类报毒的包，Nexus 照样放行 | 2026-12-15 一个只剩 Elastic 报毒的模组包，审核通过 |
| 机器学习类**改代码根治不了，也不稳定** | 空的 NativeAOT DLL 就有 Cynet 报；只做 DNS 查询的 30 行 NativeAOT DLL 4 家报；纯 MSVC C 写的 100 KB DLL（只做 DNS + UDP）也 4 家报；同一份代码只改版本号，结果从 0/69 变成 2/69 |
| ClamAV 的 `Win.Malware.Tedy-10056557-0` 命中的是 **.NET 自带的 HMAC 类** | 用 `sigtool` 解出这条特征码：5 段全是 `HMACSHA256` / BCrypt HMAC 句柄的内部名字。只要 NativeAOT 编进了 `System.Security.Cryptography.HMACSHA256` 就会中 |
| 手写 HMAC-SHA256（RFC 2104，只用 `SHA256`）可以去掉这条，结果和 `HMACSHA256` 逐字节一样 | 3000 组随机输入（含超过 64 字节的密钥）比对一致；新版和用 `HMACSHA256` 的旧版设同一个密码，签名互认 |
| 换掉 HMAC 之后，Kaspersky 的 `VHO:Trojan-PSW.Win32.Coins.gen` 也跟着没了 | 同一次改动前后对比（只这一项变化时 Kaspersky 消失；单独去掉剪贴板 / zip 时它只是改报 `Convagent`，没消失） |
| 调编译选项压机器学习分数**不可靠** | `OptimizationPreference=Size` 让 fornet_lobby.dll 从 1 家变 0 家，但让另一个插件从 1 家变 6 家；正式发布时只改了版本号又变回 2 家。0.5.4 因此撤回 |
| VirusTotal 页面上 "Crowdsourced Sigma Rules"（rundll32 被 Explorer 启动、未签名 DLL 被系统程序加载、生成可执行文件）和 `detect-debug-environment`、`long-sleeps` 标签**不用管** | 都是沙箱自己用 rundll32 加载 DLL、解压压缩包产生的，任何带 DLL 的包都会有；不影响模组网站审核 |

## 二、4net 里已经这么写了（别改回去）

| 写法 | 原因 | 代码位置 |
|---|---|---|
| HMAC-SHA256 自己算，**不用 `HMACSHA256` / `HMAC` 类** | ClamAV Tedy 特征码（见上） | `lobby/Reliable.cs` `HmacSha256` |
| 命名管道直接调 Win32（`RawPipe`），**不用 `System.IO.Pipes`** | 它会带进 `DuplicateTokenEx`、`SetThreadToken`、`ImpersonateLoggedOnUser` 等提权 / 模拟用户的导入 | `RawPipe` |
| DLL 版**不用 `System.Diagnostics.Process`** | 会带进 `CreateProcessW`、`K32EnumProcesses`、`OpenProcess`；DLL 本来就在游戏进程里，不用找游戏进程 | 开发用的 exe 照旧可以用 |
| **不从 DLL 启动外部程序**（以前会起 `tailscale.exe status`） | 起进程是典型的可疑行为 | Tailscale 节点改成手填 100.x 地址 |
| **不定时读剪贴板** | 读剪贴板 + 加密 + 联网 = 偷币 / 盗号木马的典型组合 | 只在用户点"复制"时写剪贴板 |

改完后 fornet_lobby.dll 的导入表少了 24 项。剩下的 `AdjustTokenPrivileges`、`OpenProcessToken`、`LookupPrivilegeValueW` 是 NativeAOT 运行时自带的，只做计算的 DLL 里也有，去不掉。

以后加功能时，下面这些会把同类导入 / 特征带回来，**能不用就不用**：`HMAC*` 类、`System.IO.Pipes`、`Process`、`Process.Start`、定时读剪贴板。要用就先编出来本机扫一遍。

## 三、发版前检查

1. 编出要发的 DLL 和整包。
2. **本机 ClamAV 扫**：`clamscan.exe --database=<病毒库目录> <文件>`，必须 OK。
   命中了就用 `sigtool --find-sigs=<报毒名> --datadir=<病毒库目录>` 解出特征码，看命中的是哪段字节 / 哪几个字符串，只改那一处。
3. **VirusTotal 按哈希查**（没有再上传）：只看按特征码 / 启发式判的那一类（ClamAV、Kaspersky、带 `.gen` / `-数字` 名字的），必须是 0。
   机器学习类（Elastic、CrowdStrike、Cynet 等）不追，记下家数就行。
4. 整包被报时，把包里的 DLL 分别单独查，先找出是哪个文件。

## 四、模组网站审核

- 扫毒之外，Nexus 还会**按文件类型**隔离（它的隔离说明里写了"可执行文件及类似类型"和"压缩包里套压缩包"）。2026-12-15 一个只有 JS / 文本 + 一个 `.sh` 脚本的服务端包，VirusTotal 0/73 也被隔离了（推测是 `.sh`，去掉后的包审核结果还没出来）。给模组网站的包里尽量别放 `.sh` / `.bat` / `.ps1` 和嵌套压缩包（运维脚本放 GitHub）。
- 被隔离后发邮件到 support@nexusmods.com，写明：包里有哪些编译出来的文件、源码在哪（GitHub 链接）、怎么编（同一个提交编出来逐字节一样，可以对哈希）。
