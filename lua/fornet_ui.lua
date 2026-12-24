-- fornet_ui.lua —— fornet（4net）UE4SS 网络核：面板底座第一块（F3b）。
-- 从游戏模组的 main.lua 原样搬出来的 net-ui 核心段：联机程序拉起（DLL / exe）、lobby.txt / cmd.txt 文件协议、连接方式 / 线路名、
-- 面板的节流读取、等回话（BUSY）。不碰任何游戏对象、不认识任何全局：全部经 ctx 给。
-- 用法：local UI = require("fornet_ui")({ out=, now=, ROOT=, NET_DIR=, INST=, T=, fileWrite=, fileReadKV=, PIPE=, consent= })
-- UI.NETUI / UI.netuiRead / UI.netuiCmd / UI.netuiEnsure / UI.netuiLaunch / UI.netuiStarting / UI.netuiMode /
-- UI.netModeName / UI.netRouteName / UI.clipText / UI.lobbyAlive / UI.NETUI_QUICK / UI.NETUI_PER_PAGE / UI.GUI_PER_PAGE
-- 拆分大文件（docs/SPLIT_FILES.md）：整段原样搬出去的同目录子文件。原位置写 local a, b = PART("子文件名", { 用到的局部变量 })，
-- 子文件形如 return function(P__) … return 段外要用的名字 end，返回值原样交回来。先按本文件所在目录载入，再试 mod 宿主给的 M.require（玩法 mod 用 M.require 载入时），最后 require；载不进来直接报错。
local PART_MOD = ...     -- 玩法 mod 的文件经宿主 M.require 载入时，这里是 M（它的 require 按 mod 自己的目录找）
local PART_DIR = (function()
    local info = debug and debug.getinfo and debug.getinfo(1, "S")
    local s = info and info.source or ""
    return s:sub(1, 1) == "@" and s:sub(2):match("^(.*)[/\\]") or nil
end)()
local function PART(name, P)
    local ok, mk = false, nil
    if PART_DIR then ok, mk = pcall(dofile, PART_DIR .. "/" .. name .. ".lua") end
    if not (ok and type(mk) == "function") and type(PART_MOD) == "table" and type(PART_MOD.require) == "function" then
        local okM, mkM = pcall(PART_MOD.require, name)
        if okM and type(mkM) == "function" then ok, mk = okM, mkM else mk = tostring(mk) .. " / " .. tostring(mkM) end
    end
    if not (ok and type(mk) == "function") then
        local ok2, mk2 = pcall(require, name)
        if ok2 and type(mk2) == "function" then ok, mk = ok2, mk2 elseif not ok then mk = tostring(mk) .. " / " .. tostring(mk2) end
    end
    if not (ok and type(mk) == "function") then error("少了 " .. name .. ".lua 或载入失败：" .. tostring(mk)) end
    return mk(P)
end
return function(ctx)
local out, now, ROOT, NET_DIR, INST, T = ctx.out, ctx.now, ctx.ROOT, ctx.NET_DIR, ctx.INST, ctx.T
local fileWrite, fileReadKV, PIPE = ctx.fileWrite, ctx.fileReadKV, ctx.PIPE
local consent = ctx.consent or function() return nil end
local LOBBY_EXE = ctx.LOBBY_EXE or "FornetLobby.exe"     -- 退路 exe 的文件名（DLL 载不进来时才用；游戏可以经 ctx 改成自己的名字）
local U = {}
-- 画面就是上面的 HUD（最多 9 行）。内容来自联机窗口每 0.5 秒写的 net/lobby.txt；操作写 net/cmd.txt（id 每次不同，窗口只执行一次）。
-- 联机窗口没开着（lobby.txt 的 alive 超过 3 秒没更新）时自动以后台模式启动它（<退路 exe> --bg）：
-- v0.18.5 起模组一加载就拉起，打开面板时发现它没响应再拉一次。
-- 自动拉起最多连续 NETUI_AUTO_TRIES 次，之后只在面板上按 End 手动重试。
-- 启动计时一律用 os.time：now 在玩家生成前是 os.time、之后换成游戏时间，两种时基相减会算出负数（永远"正在启动"）
local NETUI = { open = false, sel = 1, cmdN = 0, lobby = nil, readAt = 0.0, launchAt = nil, tries = 0, items = {} }
local NETUI_AUTO_TRIES = 3
-- 发出后要等联机程序回话的命令（copy / show / refresh 不等：copy 自己闪提示，另两个面板上看不出变化）
NETUI.BUSY_SEC = 5.0
NETUI.BUSY = {
    host = { "正在创建房间", "CREATING THE ROOM" }, ai = { "正在开始 AI 对战", "STARTING THE AI BATTLE" },
    join = { "正在加入", "JOINING" }, stop = { "正在断开", "DISCONNECTING" }, mode = { "正在切换连接方式", "SWITCHING" },
    spectate = { "正在进入观战", "JOINING AS SPECTATOR" }, rotate = { "正在换人", "ROTATING" }, tospec = { "正在下场", "STEPPING DOWN" },
    hostdown = { "正在下场", "STEPPING DOWN" }, hostup = { "正在回来", "COMING BACK" },
}
-- 11-18 用户："调 AI 难度每次等好久、有时失败"：ailevel / aiload 只是写设置，联机程序立即生效，
-- 不走"正在保存 + 等 ack 5 秒"那一套（等不到就报失败）；去掉这两个的忙状态
for _, c in ipairs({ "name", "port", "upnp", "relay", "server", "secret", "lang", "airoom", "airoommode" }) do
    NETUI.BUSY[c] = { "正在保存", "SAVING" }
end
-- 这些命令重发会让联机程序把刚开的会话关掉重来，短时间内同一条只发一次（netuiCmd）
NETUI.DEDUP = { host = true, mphost = true, join = true, mpjoin = true, spectate = true, ai = true }
NETUI.DEDUP_SEC = 1.0
local LOBBY_FILE, CMD_FILE = NET_DIR .. "/lobby.txt", NET_DIR .. "/cmd.txt"
-- v0.20.2：虚拟局域网并进局域网（局域网顺带找 Tailscale 节点、显示虚拟网卡地址；联机程序把旧的 vlan 当 lan）
-- v0.20.3：广域网并进服务器大厅（"输入 IP 直连…"；联机程序把旧的 wan 当 server）
local NET_MODES = { "server", "lan", "ai" }   -- 顺序同联机程序的 Modes.All（End 按这个顺序换）； 本地 AI 在局域网后面；平台大厅 v0.34 删；平台好友 v0.34 并进"最近"页，不再是独立方式
-- 排位（ranked）排在服务器大厅后面。只有报 modes= 的新版联机程序才有它，所以不进上面那个"旧版联机程序"的兜底列表；
-- 鼠标面板的标签页按这个全集建（联机程序没报的方式藏起，见 guiTick）
-- F4c-2：桥接传输（扩展包装进游戏的外部联机服务，例如桥接平台）的显示名由联机程序从桥接 DLL 握手拿到（lobby.txt bridgesvc=）；文案里写 {SVC}
-- 给玩家看的文字一律写"桥接"，不写服务名（桥接平台等）；
-- 真实服务名（lobby.txt bridgesvc=）只进日志和扩展包自己的插件页
function NETUI.bridgeSvc() return T("桥接", "Bridge") end
function NETUI.svc(s) return (tostring(s):gsub("{SVC}", NETUI.bridgeSvc())) end
-- 11-15 用户："桥接好友……能跟之前一样显示成一个单独分类么，桥接平台插件的就是桥接平台好友"：好友标签 / 好友页按插件报的服务名叫（bridgesvc=桥接平台 → 平台好友），
-- 插件没报名字时叫"桥接好友"。其余文案照 写"桥接"
function NETUI.friendsName()
    local svc = NETUI.lobby and NETUI.lobby.bridgesvc or ""
    local C = consent()
    if (svc == "" or svc == "Bridge") and C and C.extSvc then svc = C.extSvc() or "" end     -- 11-15 实测：服务器大厅模式下桥接按需才初始化，联机程序报的还是默认 Bridge；先用插件 manifest 的 svc=
    if svc == "" or svc == "Bridge" then return T("桥接好友", "BRIDGE FRIENDS") end
    return T(svc .. " 好友", svc:upper() .. " FRIENDS")
end
-- 好友标签能不能点：桥在、没在联机（联机中没有标签栏，和换连接方式一样）
function NETUI.friendsTab(lb) return NETUI.hasBridge() and ((lb or NETUI.lobby or {}).role or "none") == "none" end
NETUI.TABS = { "server", "lan", "friends", "ai" }     -- 11-15 friends = 桥接好友标签（不是连接方式，点了只换到 bfriends 页；装了桥接插件才显示，名字按插件报的服务名，如"平台好友"）；0.34：没有平台好友标签（mode=桥接平台只是内部传输，从"最近"页进）；F4b：排位等注册进来的方式经 U.addMode 插在 after 之后
-- F4b：方式注册表（名字 / 标签 / 底下走不走服务器大厅 / 没房间时的话 / 开房按钮 / 主页行 / 能不能当 AI 等人房间）。基底只有桥接平台 / server / lan / ai；
-- 排位等由 U.addMode 加进来（game_ranked.lua）
local MODE_NAME = { bridge = { "{SVC}好友", "{SVC} FRIENDS" }, server = { "服务器大厅", "LOBBY SERVER" }, ai = { "本地 AI", "LOCAL AI" }, lan = { "局域网", "LAN" } }
local VIA_SERVER = { server = true }
local NOROOMS = { bridge = { "（没有好友在开房）", "(NO FRIEND IS HOSTING)" }, server = { "（大厅里没有房间）", "(NO ROOMS ON THE SERVER)" } }
local GUI_TAB = { friends = { "{SVC}好友", "{SVC}" }, bridge = { "{SVC}好友", "{SVC}" }, lan = { "局域网", "LAN" }, server = { "服务器大厅", "SERVER" }, ai = { "本地 AI", "LOCAL AI" } }
local MODE_HOST_LABEL, MODE_ROWS, MODE_NO_AIROOM, MODE_INROOM = {}, {}, { ai = true }, {}
-- 实际能用的方式以联机程序报的 lobby.txt modes= 为准（发布版不带桥接平台方式）；旧版联机程序没这一项时用 NET_MODES
NETUI.modes = function()
    local s = NETUI.lobby and NETUI.lobby.modes or ""
    if s == "" then return NET_MODES end
    if NETUI.modesKey ~= s then
        local l = {}
        for m in s:gmatch("[^,]+") do l[#l + 1] = m end
        NETUI.modesKey, NETUI.modesList = s, (#l > 0 and l or NET_MODES)
    end
    return NETUI.modesList
end
NETUI.hasMode = function(m)
    for _, x in ipairs(NETUI.modes()) do if x == m then return true end end
    return false
end
-- 装了桥接扩展包、游戏里的桥在（联机程序报 bridgeav=1，或已经连上 bridge=ok）。0.34 起 modes= 不列 bridge，
-- 所以别拿 hasMode("bridge") 判断桥在不在（以前那三行桥接平台设置因此永远不显示）
NETUI.hasBridge = function()
    local lb = NETUI.lobby or {}
    return lb.bridgeav == "1" or lb.bridge == "ok" or NETUI.hasMode("bridge")
end
-- 排位（ranked）底下走的就是服务器大厅那一套：房间列表、建房、房间号、复制、线路都和 server 一样（只是没有 IP 直连）
NETUI.viaServer = function(m) return VIA_SERVER[m] == true end
-- v0.19.1：房间多了放到单独的"房间列表"页。
-- 以前主页最多列 3 个、联机程序最多给 8 个，多出来的根本看不到。现在：主页只放剪贴板 / 最近（快捷加入，最多 NETUI_QUICK 个）
-- 和一行"房间列表（N 个）…"；房间列表页每页 NETUI_PER_PAGE 个，在页首 / 页尾再往上 / 往下自动翻页
local NETUI_QUICK = 2
local NETUI_PER_PAGE = 6
local GUI_PER_PAGE = 8       -- v0.20.1 鼠标面板的房间列表页不受屏幕文字 12 行的限制，每页多放几个

local function netModeName(m)
    local n = MODE_NAME[m] or MODE_NAME.lan
    return NETUI.svc(T(n[1], n[2]))
end

-- 服务器大厅的线路（lobby.txt 的 route）：直连 / 中转 / 第几次直连
local function netRouteName(r)
    if r == "direct" then return T("直连", "DIRECT")
    elseif r == "relay" then return T("服务器中转", "RELAY")
    -- 排位的对局走桥接平台：桥接平台已连上 / 正在经桥接平台连 / 还在向大厅服务器报到
    elseif r == "bridge" then return NETUI.bridgeSvc()
    elseif r == "bridgewait" then return T("正在经" .. NETUI.bridgeSvc() .. "连接", "CONNECTING VIA " .. NETUI.bridgeSvc():upper())
    elseif r == "join" then return T("向大厅服务器报到", "JOINING VIA LOBBY") end
    local k = (r or ""):match("^punch(%d)$")
    if k then return T("直连第 " .. k .. "/3 次", "DIRECT TRY " .. k .. "/3") end
    return nil
end

-- 按字符截断（中文是多字节）：太长的行会出屏
local function clipText(s, n)
    s = tostring(s or "")
    local ok, len = pcall(utf8.len, s)
    if not ok or not len or len <= n then return s end
    return s:sub(1, utf8.offset(s, n + 1) - 1) .. ".."
end

local function lobbyAlive(lb)
    return lb ~= nil and (tonumber(lb.alive) or 0) > os.time() - 3
end

local function netuiRead(tn, force)
    -- v0.24.0：now 在玩家控制器就绪前退回 os.time（约 17 亿秒），之后才是游戏秒数；那时定下的 readAt 会让这里永远不再读文件
    -- （对手血条一直拿不到 peername）。下次读的时间比现在晚 5 秒以上 = 时间基准变了，立即重读
    if not force and tn < NETUI.readAt and NETUI.readAt - tn < 5 then return NETUI.lobby end
    NETUI.readAt = tn + (NETUI.busy and 0.05 or NETUI.open and 0.25 or 1.0)
    if NETUI.busy and PIPE then PIPE.blobAt = 0 end      -- 等命令回话：管道这次不按 BLOB_SEC 节流，马上问
    -- v0.18.6：联机程序每 0.5 秒整个替换一次 lobby.txt，正好碰上时读不到 → 以前面板会闪一下红字"没响应"。
    -- 读失败就沿用上一次的内容；程序真没了的话，上一次的 alive 时间戳 3 秒后自然过期
    local kv = fileReadKV(LOBBY_FILE)
    if kv or not NETUI.lobby then NETUI.lobby = kv end
    if U.onLobby then U.onLobby(NETUI.lobby) end
    -- 联机省流开 / 关和原因变了记一行（联机程序不进面板状态行，报在 lobby.txt dzwhy=）
    local why = kv and kv.dzwhy
    if why and why ~= "" and why ~= NETUI.dzWhy then
        NETUI.dzWhy = why
        out("联机省流：%s", ({ on = "开（只发变了的字段）", ["peer-old"] = "对方联机程序是旧版，发完整包",
                              ["host-off"] = "主机关了，发完整包", ["host-old"] = "主机联机程序是旧版，发完整包" })[why] or why)
    end
    return NETUI.lobby
end

local function netuiCmd(cmd, extra)
    -- 0.34 总原则：开房 / 加入 / AI 房等真人之前，先过一次性同意（CONSENT.gate 没过就翻到确认页，同意后原样重放这条命令）
    local CONSENT = consent()     -- F3b：同意框架由调用方给（main.lua 的全局 CONSENT）
    if CONSENT and CONSENT.gate and not CONSENT.gate(cmd, extra, function() netuiCmd(cmd, extra) end) then return end
    -- 0.5：联机程序（所有游戏同一个文件）报的 gamesrc= 不是本游戏适配的 manifest = 它没读到适配目录，用的是 4net 中性协议名，
    -- 和装了这个游戏的玩家、服务器互相不认。开房 / 加入前拦下并说清楚（旧联机程序不报 gamesrc，不拦）
    local src, want = (NETUI.lobby or {}).gamesrc, FORNET and FORNET.GAME
    if NETUI.DEDUP[cmd] and src and src ~= "" and want and src ~= "manifest:" .. want then
        out("!! 联机程序没读到游戏适配的 manifest（gamesrc=%s，应为 manifest:%s），不发 %s", src, want, cmd)
        NETUI.flash = { text = T("联机程序没读到 games\\" .. want .. "\\manifest.txt，连不上别人：请重新安装模组",
                                 "THE ONLINE HELPER DID NOT FIND games\\" .. want .. "\\manifest.txt: PLEASE REINSTALL THE MOD"),
                        till = os.time() + 6, col = ctx.COL_RED }
        return
    end
    -- 开房 / 加入 / 观战命令 1 秒内同一条只发一次。11-25 22:28:44 面板把一次点击算成两次，连发两个 mpjoin，
    -- 联机程序把刚开的会话关掉重开，多用掉一次服务器的桥接介绍名额（随后 needsteam）
    if NETUI.DEDUP[cmd] then
        local key, t = ((NETUI.lobby or {}).mode or "") .. "\n" .. cmd .. "\n" .. (extra or ""), now()     -- 换了连接方式（局域网 → 本地 AI）再开房不算重复
        local last = NETUI.lastCmd
        if last and last.key == key and t - last.at >= 0 and t - last.at < NETUI.DEDUP_SEC then
            out("联机面板：%s %s 刚发过（%.2f 秒前），这次不重复发", cmd, ((extra or ""):gsub("\n", " ")), t - last.at)
            return
        end
        NETUI.lastCmd = { key = key, at = t }
    end
    NETUI.cmdN = NETUI.cmdN + 1
    local id = string.format("%d-%d", os.time(), NETUI.cmdN)
    local ok = fileWrite(CMD_FILE, string.format("id=%s\ncmd=%s\n%s", id, cmd, extra or ""))
    out("联机面板 → 联机窗口：%s %s（id=%s，%s）", cmd, ((extra or ""):gsub("\n", " ")), id, ok and "已写" or "写失败")
    NETUI.readAt = 0.0
    -- 等联机程序回话（lobby.txt 的 ack = 这条命令的 id）：状态行显示"正在…"，按钮变灰点不了，5 秒没回话报错
    local w = ok and NETUI.BUSY[cmd]
    if w then
        if cmd == "host" and (NETUI.lobby or {}).mode == "ai" then w = NETUI.BUSY.ai end
        NETUI.busy = { id = id, cmd = cmd, zh = w[1], en = w[2], at = now() }
    end
end

-- 以后台模式启动联机窗口。v0.23.0 起 exe 叫 <退路 exe>（以前是中文名的 exe：os.execute 走 ANSI 代码页，中文名传不过去，
-- 只能让 cmd 展开 旧名字*.exe 通配符；那样新旧两个 exe 都在时会都被拉起来，所以改成英文名、按全名启动）
-- 先试 fornet_lobby.dll：联机程序编成原生 DLL、在游戏进程里跑（不再多一个后台进程）。package.loadlib 拿它导出的
-- fornet_lobby_start 调一次：它只起一个后台线程（已经在跑就什么也不做），不碰 lua_State。没有这个 DLL / 载不进来 /
-- 连着 2 次拉起后还没响应，退回启动 <退路 exe>（两者用同一个 net 目录的单实例锁，不会同时跑两份）
-- 联机程序没起来时，面板要写真正的原因。以前一律落到"退路 exe 不存在"（没有退路 exe），
-- 可 0.34 起发布包根本不带那个 exe，最常见的原因（DLL 被 Windows 应用控制策略 / 杀软拦了）被彻底盖住，
-- 玩家和作者都看不出问题。这里把每一步的真实原因记进 NETUI.launchErr / launchWhy。
-- 系统给的是本机 ANSI（中文系统 = GBK）字节，画到屏幕上会乱码：认出来的给人话，认不出的只在日志里留原文。
local function isAppControl(s)
    if s:find("应用程序控制", 1, true) or s:find("Application Control", 1, true) or s:find("0x800711C7", 1, true) then return true end
    return s:find("\xD3\xA6\xD3\xC3\xB3\xCC\xD0\xF2\xBF\xD8\xD6\xC6", 1, true) ~= nil     -- GBK：应用程序控制
end
-- Windows 的 FormatMessage 结尾带 \r\n：以前会把这行日志和面板撑成两行
local function oneLine(s)
    return (tostring(s or ""):gsub("[\r\n]+$", ""):gsub("[\r\n]", " "))
end
local function setLaunchErr(why, raw)
    NETUI.launchWhy = why
    if why == "appcontrol" then NETUI.launchErr = T("被系统的应用控制策略拦住", "BLOCKED BY WINDOWS APP CONTROL")
    elseif why == "missing" then NETUI.launchErr = T("缺少 fornet_lobby.dll", "FORNET_LOBBY.DLL IS MISSING")
    elseif why == "noloadlib" then NETUI.launchErr = T("这个 UE4SS 载入不了 DLL", "THIS UE4SS CANNOT LOAD DLLS")
    elseif why == "silent" then NETUI.launchErr = T("拉起 2 次都没响应", "STARTED TWICE, NO REPLY")
    elseif raw and raw ~= "" and not raw:find("[\128-\255]") then NETUI.launchErr = raw     -- 英文系统给的 ASCII 原文：直接显示
    else NETUI.launchErr = T("载入 DLL 失败（详情看日志）", "DLL LOAD FAILED (SEE THE LOG)") end     -- 非 UTF-8：别画到屏幕上
end

local function netuiLaunchDll()
    if NETUI.dllOff then     -- 第二份也用 DLL（DLL 自己判断用 net2）；也让外面再拉时原因照旧（别退回"没有退路 exe"）
        setLaunchErr(NETUI.dllOff, NETUI.dllRaw)
        return false
    end
    local dll = (ROOT .. "/fornet_lobby.dll"):gsub("/", "\\")
    local f = io.open(dll, "rb")
    if not f then
        NETUI.dllOff = "missing"
        setLaunchErr("missing")
        out("联机面板：模组目录里没有 fornet_lobby.dll（%s），改用 %s", dll, LOBBY_EXE)
        return false
    end
    f:close()
    if type(package) ~= "table" or type(package.loadlib) ~= "function" then
        NETUI.dllOff = "noloadlib"
        setLaunchErr("noloadlib")
        out("!! 联机面板：这个 UE4SS 的 Lua 没有 package.loadlib，改用 %s", LOBBY_EXE)
        return false
    end
    NETUI.dllTries = (NETUI.dllTries or 0) + 1
    if NETUI.dllTries > 2 then
        NETUI.dllOff = "silent"
        setLaunchErr("silent")
        out("!! 联机面板：fornet_lobby.dll 拉起 2 次都没响应，改用 %s（原因看 net/lobby_errors.log）", LOBBY_EXE)
        return false
    end
    local fn, err = package.loadlib(dll, "fornet_lobby_start")
    if type(fn) ~= "function" then
        local e = oneLine(err)
        NETUI.dllOff, NETUI.dllRaw = isAppControl(e) and "appcontrol" or "raw", e
        setLaunchErr(NETUI.dllOff, e)
        out("!! 联机面板：载入 %s 失败 %s，改用 %s", dll, e, LOBBY_EXE)
        return false
    end
    local ok, e = pcall(fn)
    out("联机面板：启动联机程序（游戏进程内）%s -> %s %s", dll, ok and "已执行" or "失败", tostring(e or ""))
    if not ok then
        NETUI.dllOff, NETUI.dllRaw = "raw", oneLine(e)
        setLaunchErr("raw", NETUI.dllRaw)
        return false
    end
    return true
end

local function netuiLaunch()
    NETUI.launchAt = os.time()
    NETUI.launchErr, NETUI.launchWhy = nil, nil
    if netuiLaunchDll() then return end
    if type(os) ~= "table" or type(os.execute) ~= "function" then
        NETUI.launchErr = "no os.execute"
        out("!! 联机面板：这个 UE4SS 的 Lua 没有 os.execute，请手动打开 %s", LOBBY_EXE)
        return
    end
    local dir = ROOT:gsub("/", "\\")
    -- 发布包 / deploy 早就不带 <退路 exe> 了；文件不在时 "cmd /c start" 会弹"找不到文件"框，os.execute 一直等 → 游戏线程卡死
    local fe = io.open(dir .. "\\" .. LOBBY_EXE, "rb")
    if not fe then
        -- 退路 exe 发布包早就不带了：它不在不是失败原因，真正的原因 netuiLaunchDll 已经记下
        if not NETUI.launchErr then setLaunchErr("raw", "no " .. LOBBY_EXE) end
        out("联机面板：没有 %s，不再退回启动它（真正原因：%s；重启游戏会重新载入 fornet_lobby.dll）", LOBBY_EXE, tostring(NETUI.launchErr))
        return
    end
    fe:close()
    local cmd = string.format('cmd /c start "" "%s\\%s" --bg', dir, LOBBY_EXE)
    if INST.slot == 2 then cmd = cmd .. string.format(' --dir "%s"', NET_DIR:gsub("/", "\\")) end
    local ok, r = pcall(os.execute, cmd)
    NETUI.launchErr, NETUI.launchWhy = (not ok) and oneLine(r) or nil, (not ok) and "exe" or nil
    out("联机面板：启动联机窗口 %s -> %s %s", cmd, ok and "已执行" or "失败", tostring(r))
end

-- 刚拉起、还在等它写 lobby.txt（8 秒内）
local function netuiStarting()
    return NETUI.launchAt ~= nil and os.time() - NETUI.launchAt < 8 and not NETUI.launchErr
end

-- 联机程序没响应就自动拉起（模组加载时、打开面板时）。10 秒内不重复拉；连续失败 NETUI_AUTO_TRIES 次后不再自动拉
local function netuiEnsure(why, tn)
    -- 实测（11-14 22:08 / 22:11）：多人房房主的联机程序忙时 lobby.txt 的 alive 落后 1.5–4 秒，这里按"没运行"重启，
    -- 第 3 次退到 <退路 exe> → 游戏卡死。管道连着就是活着（真断了有 NETUI.watchPipe 管），不看 alive
    if (PIPE and PIPE.on) or lobbyAlive(netuiRead(tn, true)) then NETUI.tries = 0; NETUI.dllTries = 0; return end
    if NETUI.launchAt and os.time() - NETUI.launchAt < 10 then return end
    if NETUI.tries >= NETUI_AUTO_TRIES then return end
    NETUI.tries = NETUI.tries + 1
    out("联机面板：联机程序没运行（%s），自动启动第 %d 次", why, NETUI.tries)
    netuiLaunch()
end

-- 管道断开（联机程序退出 / 崩了）4 秒后还没连回来就自动拉起，不等玩家打开面板。
-- 2026-11-05 19:56 内测：联机窗口点 × 退出后 4 分多钟没有联机程序，直到玩家在面板上手动点"重新启动联机程序"。
-- 每次断开算新的一轮（次数清零）；10 秒内不重复拉、连续 NETUI_AUTO_TRIES 次的限制照旧在 netuiEnsure 里
function NETUI.watchPipe(tn)
    if not PIPE.lostAt then return end
    if PIPE.on then PIPE.lostAt = nil; return end
    if os.time() - PIPE.lostAt < 4 then return end
    PIPE.lostAt, NETUI.tries = nil, 0
    netuiEnsure("管道断开", tn)
end

-- 当前显示的连接方式：刚在面板上换过、窗口还没跟上（2 秒内）时以面板的选择为准，连按左右才不会从旧值算
local function netuiMode(lb, tn)
    local w = NETUI.want
    if w and lb.mode ~= w.mode and tn - w.at < 2.0 then return w.mode end
    NETUI.want = nil
    return lb.mode or "lan"
end



-- ---- 文本按半角宽度折行 / 截断（原在 UPnP 提示旁；CONSENT.wrap 也用）
-- 宽度 w 以内能放下的字节数，以及其中最后一个能折行的位置（优先 ， ；之后，其次空格之后；太靠前的不算）
local function upnpFit(s, w)
    local x, last, punct, space = 0, 0, nil, nil
    for p, c in utf8.codes(s) do
        x = x + (c >= 0x1100 and 2 or 1)
        if x > w then return last, punct or space end
        last = p + #utf8.char(c) - 1
        if x > w // 3 then
            if c == 0xFF0C or c == 0x2C or c == 0xFF1B then punct = last elseif c == 0x20 then space = last end
        end
    end
    return #s, nil
end
local function upnpClip(s, w)
    local n = upnpFit(s, w)
    return n >= #s and s or s:sub(1, upnpFit(s, w - 2)) .. ".."
end

-- ============================================================ F3b-2：游戏内输入框 + 鼠标面板 GUI（从 main.lua 原样搬出）
-- 两段互相引用（输入框用 GUI 表 / guiRoot，GUI 用 editBox / inputMode / WBL），一起搬。UMG 控件只经 UE4SS 的 StaticFindObject /
-- 控件库建，不碰游戏对象；屏幕文字 HUD / 颜色 / 游戏适配 G / 切图 MAPGO / 硬直 STG / 好友 FRIEND 等经 ctx 给，CONSENT 经 consent 调用时取
local G, HUD, HUD_Y, umgColor, umgRoot = ctx.G, ctx.HUD, ctx.HUD_Y, ctx.umgColor, ctx.umgRoot
local MAPGO, STG, FRIEND, ST, full, status = ctx.MAPGO, ctx.STG, ctx.FRIEND, ctx.ST, ctx.full, ctx.status
local COL_GRAY, COL_LABEL, COL_ORANGE, COL_RED, COL_WHITE = ctx.COL_GRAY, ctx.COL_LABEL, ctx.COL_ORANGE, ctx.COL_RED, ctx.COL_WHITE
-- 11-13 冒烟：valid / getP1PC 以前是裸全局（main.lua 的 local，游戏里是 nil），鼠标面板建不起来又没日志。经 ctx 给；缺了用保守默认
local valid = ctx.valid or function(o) return o ~= nil end
local getP1PC = ctx.getP1PC or function() return nil end

-- 11-18 用户：面板里"结束 XX / 退出 XX"这类按钮的文字改成红色，一眼看出会中断当前玩法。
-- 只认能点的按钮（act，忙碌时 act 被摘掉、留 off）；说明行 / 菜单入口（"…"）不动；item.col 写了的按写的。
local END_BTN = { "^结束", "^退出", "^断开", "^离开", "^解散", "^中止", "^取消.*对局",
                  "^END ", "^DISCONNECT", "^LEAVE ", "^QUIT", "^EXIT" }
-- 和默认不同的设置（item.changed = true）字变金色，一眼看出改过哪些
local COL_GOLD = ctx.COL_GOLD or { R = 255, G = 200, B = 50, A = 255 }
local function itemCol(it)
    if it.col then return it.col end
    if it.changed then return COL_GOLD end
    if not (it.act or it.off) then return nil end
    local s = it.label or ""
    for i = 1, #END_BTN do if s:find(END_BTN[i]) then return COL_RED end end
    return nil
end

-- ---- v0.18.6 游戏内输入框（原 main.lua 段；说明见那里的标题行）
-- UMG 的 EditableTextBox 放在屏幕文字的界面里；输入时 SetInputMode_UIOnlyEx，键盘只给输入框（游戏收不到，角色不动、Esc 不开菜单）。
-- 18:28 实机原型：打字 / Ctrl+V 正常；按回车后输入框丢焦点、而且读出来的字已经被清空 → 打字时每帧把内容记在 e.text，
-- 回车（UE4SS 键位，见文件末尾）用记下的内容提交；Esc 取消。切出窗口回来焦点会丢：丢焦点 0.3 秒内没等到回车就把焦点拿回来
local WBL = "/Script/UMG.Default__WidgetBlueprintLibrary"

-- v0.29.3 输入框字色。SetForegroundColor 只改没焦点时的字色，
-- 打字时输入框有焦点，用的是 WidgetStyle.FocusedForegroundColor（引擎默认浅灰）→ 三种状态和 TextStyle 都写成深色。
-- 要在输入框加进界面（建出 Slate 控件）之前写样式；之后再 SetForegroundColor 一次兜底
local EB_DARK = { R = 0.05, G = 0.05, B = 0.05, A = 1.0 }
local function ebStyle(eb)
    local ok, err = pcall(function()
        local st = eb.WidgetStyle
        for _, k in ipairs({ "ForegroundColor", "FocusedForegroundColor", "ReadOnlyForegroundColor" }) do
            st[k] = { SpecifiedColor = EB_DARK, ColorUseRule = 0 }
        end
        st.TextStyle.ColorAndOpacity = { SpecifiedColor = EB_DARK, ColorUseRule = 0 }
    end)
    if not ok then out("!! 输入框字色样式改不了：%s", tostring(err)) end
end
local function ebColor(eb)
    pcall(function() eb:SetForegroundColor(EB_DARK) end)
end

-- v0.20.0 鼠标面板。
-- 面板开着时放出鼠标（bShowMouseCursor + SetInputMode_UIOnlyEx，Phantom Pact 的面板也是这么放鼠标的），
-- 每行是真的 UMG Button，连接方式是一排标签页。UE4SS 的 Lua 绑不了按钮的 OnClicked 事件，所以每 33ms 查一次
-- IsHovered / IsPressed：上一次按着、这次松开且鼠标还在上面 = 点了一下。键盘 PgUp/PgDn/End 照样能用。
-- 建不起来（GUI.failed）就退回原来的文字面板。函数在 netuiRows 后面（guiShow 等），这里只放状态
local GUI = { on = false, failed = false }

-- v0.27.12 鼠标面板还是这张地图上建的那个（2026-11-05 19:05 崩溃：坐铃切图后按 Home，把旧地图的面板控件交给
-- SetInputMode_UIOnlyEx，引擎对失效控件 TakeWidget 崩了）。换过地图就不碰 GUI.w，只丢掉引用，guiRoot 重建
GUI.fresh = function()
    return GUI.w ~= nil and GUI.gen == ST.mapLoads and valid(GUI.w)
end
GUI.drop = function()
    if GUI.skin then GUI.skin = nil; pcall(U.skin.drop) end
    GUI.w, GUI.on, GUI.shownVis, GUI.pc = nil, false, nil, nil
    if NETUI.box and NETUI.box.gui then NETUI.box = nil end
end

local function editBox()
    if HUD.failed then return nil end
    if GUI.on and GUI.fresh() and valid(GUI.eb) then     -- 鼠标面板里自带输入框
        local b = NETUI.box
        if not (b and b.eb == GUI.eb) then NETUI.box = { eb = GUI.eb, w = GUI.w, gui = true } end
        return NETUI.box
    end
    local b = NETUI.box
    if b and b.w == HUD.w and HUD.gen == ST.mapLoads and valid(HUD.w) and valid(b.eb) then return b end
    local cv = umgRoot()
    if not cv then return nil end
    local ok, r = pcall(function()
        local eb = StaticConstructObject(StaticFindObject("/Script/UMG.EditableTextBox"), HUD.w.WidgetTree)
        ebStyle(eb)
        local sl = cv:AddChildToCanvas(eb)
        sl:SetAnchors({ Minimum = { X = 0.5, Y = HUD_Y }, Maximum = { X = 0.5, Y = HUD_Y } })
        sl:SetAlignment({ X = 0.5, Y = 0.5 })
        sl:SetSize({ X = 460, Y = 44 })
        ebColor(eb)   -- 18:45 实测默认字色太浅
        eb:SetVisibility(1)
        return { eb = eb, sl = sl, w = HUD.w }
    end)
    if not ok then out("!! 输入框建不起来：%s", tostring(r)); return nil end
    NETUI.box = r
    return r
end

local function inputMode(ui)
    local okP, pc = pcall(getP1PC)
    if not (okP and valid(pc)) then return end
    -- 鼠标面板开着：不在输入时也是 UIOnly（游戏收不到键盘鼠标，角色不动），并显示鼠标
    -- v0.27.12 面板是旧地图的：先丢掉、这次按没有面板处理（只给游戏），下一轮 guiShow → guiRoot 重建后再放鼠标
    if GUI.on and not GUI.fresh() then out("鼠标面板：地图换过了，旧面板不用，重建"); GUI.drop() end
    local mouse = (NETUI.open and GUI.on) and true or false
    -- 手柄（宿主给 U.pad = { active, hold, release }）：UIOnly 时引擎不把手柄键交给游戏，谁也读不到 → 改成"游戏和界面都收"，
    -- 游戏那边的动作键由宿主先摘掉（hold）；摘不掉就照旧 UIOnly，只能用鼠标
    local P = U.pad
    local pad = P ~= nil and (ui or mouse) and P.active() and P.hold() or false
    local ok, err = pcall(function()
        local lib = StaticFindObject(WBL)
        if ui then
            if not (NETUI.box and valid(NETUI.box.eb)) then error("输入框没了") end
            if pad then lib:SetInputMode_GameAndUIEx(pc, NETUI.box.eb, 0, false, false) else lib:SetInputMode_UIOnlyEx(pc, NETUI.box.eb, 0, false) end
            NETUI.box.eb:SetKeyboardFocus()
        elseif mouse and pad then
            lib:SetInputMode_GameAndUIEx(pc, nil, 0, false, false)
            lib:SetFocusToGameViewport()      -- 焦点在界面按钮上的话，方向键 / A 会被它吃掉
        elseif mouse then lib:SetInputMode_UIOnlyEx(pc, GUI.focusable and GUI.w or nil, 0, false)
        elseif STG.locked then lib:SetInputMode_UIOnlyEx(pc, nil, 0, false)     -- 硬直关着输入：关面板也别开回
        else lib:SetInputMode_GameOnly(pc, false) end
        pc.bShowMouseCursor = mouse
    end)
    GUI.lostAt = nil            -- v0.26.4 guiMouseTick：重新开始数"面板丢焦点"
    if not ok then out("!! 切换输入模式失败：%s", tostring(err)) end
    if P and not (pad and ok) then P.release() end
end
U.inputMode = inputMode
function U.focusGame() pcall(function() StaticFindObject(WBL):SetFocusToGameViewport() end) end

-- 硬直关输入：面板 / 输入框开着时不另外关；开回时按面板的状态来（先把 locked 放下再调 inputMode）
STG.uiBusy = function() return (NETUI.open and GUI.on) or NETUI.edit ~= nil end
STG.restoreInput = function()
    if STG.uiBusy() then STG.locked = false; return end      -- 面板 / 输入框开着：它关的时候 inputMode 会开回游戏
    local ok, err = G.gameInputBlock(false)
    if not ok then error(err) end
    STG.locked = false
end

local function editEnd(why)
    if not NETUI.edit then return end
    out("联机面板：输入框关闭（%s）", why)
    local kind = NETUI.edit.kind
    NETUI.edit = nil
    if NETUI.box and valid(NETUI.box.eb) then pcall(function() NETUI.box.eb:SetVisibility(1) end) end
    inputMode(false)
end

-- kind = join / name / port。没有 UMG 时只能退回打开电脑上的联机窗口。
-- 不预填当前值（18:45 实测：预填后打字会接在后面，SelectAllTextWhenFocused 不生效），当前值放在灰色提示文字里
local function editStart(kind, prompt, init, hint)
    local b = editBox()
    if not b then out("联机面板：没有游戏内输入框，改为打开联机窗口"); netuiCmd("show"); return end
    local ok, err = pcall(function()
        b.eb:SetText(FText(init or ""))
        b.eb:SetHintText(FText(hint or ""))
        b.eb:SetVisibility(0)             -- Visible：能接收键盘
    end)
    if not ok then out("!! 输入框打不开：%s", tostring(err)); netuiCmd("show"); return end
    pcall(function() b.eb:SetIsPassword(kind == "secret") end)       -- v0.22.0 输密码时显示成圆点（同一个输入框，别的项要关掉）
    NETUI.edit = { kind = kind, prompt = prompt, text = init or "", lostAt = nil }
    inputMode(true)
    out("联机面板：输入框打开（%s）", kind)
end

local function editCommit()
    local e = NETUI.edit
    if not e then return end
    local s = (e.text or ""):gsub("[\r\n|]", " "):gsub("^%s+", ""):gsub("%s+$", "")
    editEnd("回车")
    if s == "" then return end
    out("联机面板：输入「%s」→ %s", e.kind == "secret" and "***" or s, e.kind)   -- 密码不进日志
    if e.fn then      -- 玩法 mod 自己要的一段文字（ui.ask）
        local ok, err = pcall(e.fn, s)
        if not ok then out("!! 输入框回调出错：%s", tostring(err)) end
    elseif e.kind == "join" then NETUI.sel = 1; netuiCmd("join", "target=" .. s .. "\n")
    elseif e.kind == "mpjoin" then NETUI.sel = 1; netuiCmd("mpjoin", "target=" .. s .. "\n")     -- 多人混战 ②
    elseif e.kind == "name" then netuiCmd("name", "name=" .. s .. "\n")
    elseif e.kind == "port" then netuiCmd("port", "port=" .. s .. "\n")
    elseif e.kind == "server" then netuiCmd("server", "server=" .. s .. "\n")
    elseif e.kind == "secret" then netuiCmd("secret", "secret=" .. (s == "-" and "" or s) .. "\n")
    end
end

-- 每帧（netuiRows）：有焦点时记下内容；丢了焦点等 0.3 秒回车，没等到就拿回焦点
local function editTick()
    local e, b = NETUI.edit, NETUI.box
    if not e then return end
    if not (b and valid(b.eb)) then editEnd("输入框没了"); return end
    local y = (not b.gui) and HUD.rowY and HUD.rowY[3]
    if y and y ~= b.y then b.y = y; pcall(function() b.sl:SetPosition({ X = 0.0, Y = y }) end) end
    local okF, focus = pcall(function() return b.eb:HasKeyboardFocus() end)
    if okF and focus then
        e.lostAt = nil
        local okT, s = pcall(function() return b.eb:GetText():ToString() end)
        if okT and type(s) == "string" then e.text = s end
        return
    end
    local t = now()             -- 墙钟（os.clock 是 CPU 时间，多线程下跑得快）
    if not e.lostAt then e.lostAt = t
    elseif t - e.lostAt > 0.3 then e.lostAt = nil; inputMode(true) end
end

local function netuiFlash(s, col)
    NETUI.flash = { text = s, till = os.time() + 3, col = col }
end

-- 每帧（netuiRows）：联机程序回了这条命令（ack）→ 结束等待；超时 → 红字提示
function NETUI.busyStep(lb, tn)
    local b = NETUI.busy
    if not b then return end
    if tn < b.at then b.at = tn end                  -- now 的时间基准变了（见 netuiRead）
    if lb and lb.ack == b.id then
        NETUI.busy = nil
        out("联机面板：%s 已执行（等了 %d ms）", b.cmd, math.floor((tn - b.at) * 1000 + 0.5))
    elseif tn - b.at > NETUI.BUSY_SEC then
        NETUI.busy = nil
        out("!! 联机面板：%s 等了 %.0f 秒联机程序没回话", b.cmd, NETUI.BUSY_SEC)
        netuiFlash(T("联机程序没回应，再点一次试试", "THE ONLINE HELPER DID NOT ANSWER, TRY AGAIN"), COL_RED)
    end
end

-- 房间列表的显示名：联机程序给的"地图 Map_DengDingShanDao"换成游戏里的大区域名（game_places 里没有的照旧）；
-- 已满的房间把末尾的"已满"（长名字会被截掉看不到）挪到最前面做标记。排序（可加入的在前）在 netuiTargets 里
local function parseTg(s)
    if not s or s == "" then return nil end
    local tg = {}
    for k, v in s:gmatch("([^;=]+)=([^;=]*)") do
        tg[k] = v
    end
    if not tg.k then tg.k = "1v1" end
    return tg
end

local function roomLabel(kind, label, tg, ranked)
    label = label:gsub("(" .. T("地图 ", "map ") .. ")(%S+)", function(pre, lv)
        local r = MAPGO.PLACES and MAPGO.PLACES.regions[string.lower(lv)]
        return pre .. (r and T(r[1], r[2]) or lv)
    end)
    -- 11-15 用户："房间的 tag [旧版][淘汰][积分][对决] 要在房间名前面显示清楚"：最前面固定是玩法，再是 [服务器房]、[对局中] / [已满]，
    -- 再是人数（多人房）和分队，最后房间名。没有 tg（老版本联机程序开的）和 k = 1v1 的都是旧版 1v1
    if kind == "nohost" then return label end     -- 在玩但没开房的好友：不是房间，不标玩法
    local full = kind == "full" or kind == "watch"     -- watch = 满了但能观战
    if full then label = label:gsub(T("  已满", "  full"), "", 1) end
    if kind == "sroom" then label = "[" .. NETUI.bridgeSvc() .. T("房] ", "] ") .. label end     -- 0.34 房主开了"对局走桥接平台"
    local isMp = tg and (tg.k == "mp" or tg.k == "srv")
    if isMp and tonumber(tg.n) and tonumber(tg.max) and tonumber(tg.n) >= tonumber(tg.max) then full = true end     -- 多人房人数到上限 = 满（busyNoJoin 也这么判），标签跟着写 [已满]
    local mode
    if not isMp and ranked then mode = nil     -- 排位房就算还是旧版 1v1，列表上也别写"旧版"
    elseif not isMp then mode = T("[旧版]", "[CLASSIC]")
    elseif tg.m == "duel" then mode = T("[对决]", "[DUEL]")
    elseif U.ROOM_TAG and U.ROOM_TAG[tg.m] then mode = T(U.ROOM_TAG[tg.m][1], U.ROOM_TAG[tg.m][2])     -- 玩法 mod 自己登记的（U.addRoomTag）
    elseif tg.m == "score" then mode = T("[积分]", "[SCORE]")
    elseif tg.m == nil or tg.m == "" or tg.m == "elim" then mode = T("[淘汰]", "[ELIM]")
    else mode = T("[其他玩法]", "[OTHER]") end     -- 11-24 用户：本机没装的玩法 mod 开的房（如庞镇 royale）以前被兜成 [淘汰]
    local tags = { mode }     -- mode = nil 时就是空表
    if tg and tg.k == "srv" then tags[#tags + 1] = T("[服务器房]", "[SERVER]") end
    if full then tags[#tags + 1] = T("[已满]", "[FULL]") end     -- 满了排在对局中前面：多人房对局中能进，满了才是进不去的原因
    if tg and (tg.st == "fight" or tg.st == "cd") then tags[#tags + 1] = T("[对局中]", "[IN MATCH]") end
    local count = ""
    if isMp then
        local n, mx = tg.n or "1", tg.max or "4"
        count = n .. "/" .. mx
        -- 对局外 AI 不算人数（真人来了挤掉 AI），房主另报 ai=<个数>
        if tonumber(tg.ai) and tonumber(tg.ai) > 0 then count = count .. " + AI " .. tg.ai end
        if tg.m ~= "duel" and (tg.tm == "1" or tg.tm == "3") then
            count = count .. "·" .. ((tg.tm == "3" and T("三队", "3 TEAMS")) or (tonumber(mx) == 4 and "2v2") or T("两队", "TEAMS"))     -- 三队
        end
        count = count .. "  "
    end
    local head = table.concat(tags, " ")
    return (head ~= "" and head .. " " or "") .. count .. label
end

-- 能点"加入"的房间：kind = full（已满的房间）、watch（满了、能观战）和 nohost（在玩但没开房的平台好友）列出来但不算"可加入"
-- 对局中（st == "fight" 或 st == "cd"）不可加入
-- 多人房（淘汰 / 积分 / 对决）对局中也能进：进去这局先观战，下局参加。
-- 旧版 1v1 的房对局中照旧不能点
local function busyNoJoin(tg)
    if not tg then return false end
    local mp = tg.k == "mp" or tg.k == "srv" or (tonumber(tg.max) or 0) >= 2
    if mp and tonumber(tg.n) and tonumber(tg.max) and tonumber(tg.n) >= tonumber(tg.max) then return true end     -- 多人房人数到上限 = 满（不靠联机程序标 full）
    if not (tg.st == "fight" or tg.st == "cd") then return false end
    return not mp
end
local function roomOpen(t)
    if t.kind == "full" or t.kind == "nohost" or t.kind == "watch" or t.kind == "watchf" then return false end
    if busyNoJoin(t.tg) then return false end
    return true
end

-- lobby.txt 里的加入目标分两类：剪贴板 / 最近（快捷加入，放主页）和房间（局域网房间、开房的平台好友、服务器 / 平台大厅的房间、
-- Tailscale 节点，放房间列表页）。kind = full 是已满的房间（v0.19.1 起联机程序单独标），列出来但选不中
-- 第三个返回值 = 排位房（联机程序在服务器大厅方式下也给，标签 rk=1）：这种方式进不去，要先换到排位方式，所以单独放，不混进能直接点的那份
local function netuiTargets(lb)
    local quick, rooms, away = {}, {}, {}
    for i = 1, tonumber(lb.n) or 0 do
        local kind, label, target = (lb["t" .. i] or ""):match("^(%w+)|([^|]*)|(.*)$")
        if kind then
            local tg = parseTg(lb["tg" .. i])
            local t = { kind = kind, label = label, raw = label, target = target, tg = tg }     -- raw：联机程序给的原文（图形界面自己拆房名 / 地图）
            if kind == "clip" or kind == "recent" then quick[#quick + 1] = t else
                local far = lb.mode ~= "ranked" and tg and tg.rk == "1"
                t.label = roomLabel(kind, label, tg, far or lb.mode == "ranked")
                local to = far and away or rooms
                to[#to + 1] = t
            end
        end
    end
    -- 固定顺序：可加入的在前，再按显示名、target 排。20:32 实测大厅服务器每次给的顺序都不一样，
    -- 列表每 2 秒刷新一次就整个打乱，光标下的房间会突然换成另一个（按 End 可能进错房间）
    local function before(a, b)
        local oa, ob = roomOpen(a), roomOpen(b)
        if oa ~= ob then return oa end
        if a.label ~= b.label then return a.label < b.label end
        return a.target < b.target
    end
    table.sort(rooms, before)
    table.sort(away, before)
    return quick, rooms, away
end

-- inList = 房间列表页：不加"加入"前缀，多留几个字给末尾的房间号
local ROOM_CLIP = 60     -- 11-15 房间列表每行截到这么多字（原来 40；面板宽见 GUI_W_ROOMS）
local function joinItem(t, inList)
    if t.kind == "full" or busyNoJoin(t.tg) then
        return { label = clipText(t.label, ROOM_CLIP), target = t.target }   -- 已满 / 旧版 1v1 对局中：说明行（灰、跳过）； 多人房对局中能点
    end
    -- 满了、主机认观战的局域网房间（联机程序标 watch）/ 开房的平台好友（watchf）：点了以观战者身份连进去
    if t.kind == "watch" or t.kind == "watchf" then
        return { label = clipText(T("观战 ", "WATCH ") .. t.label, ROOM_CLIP), target = t.target,
                 act = function() netuiCmd("spectate", "target=" .. t.target .. "\n") end }
    end
    if t.kind == "nohost" then     -- 没开房的好友：能点，但只提示，不发起注定超时的连接
        return { label = clipText(t.label, ROOM_CLIP), target = t.target,
                 act = function() netuiFlash(T("对方还没开房", "THEY ARE NOT HOSTING YET"), COL_ORANGE) end }
    end
    local isMp = t.tg and (t.tg.k == "mp" or (tonumber(t.tg.max) or 0) >= 2)
    local rk = t.tg and t.tg.rk == "2" and "rk=1\n" or ""     -- 多人排位房：适配层先确认条款 / 账号再放行
    local watchRoom = NETUI.roomWatch and inList     -- 11-18 观战选房页：点房间 = 观战
    if t.kind == "sroom" then     -- 0.34 对局走桥接平台的房：自己没开"对局走桥接平台"就先确认（steam_match），join 带桥接平台=1 让联机程序顺手开
        return { label = inList and clipText(t.label, ROOM_CLIP) or (T("加入 ", "JOIN ") .. clipText(t.label, 30)), target = t.target,
                 act = function()
                     if not NETUI.hasBridge() then     -- 没装桥接扩展包（公开版 / 没有桥接平台扩展）：进不了，提示而不是发注定被拒的 join
                         local svc = NETUI.bridgeSvc()
                         netuiFlash(T("这间房只能走" .. svc .. "，你这边没有可用的" .. svc .. "，请换一间房", "THIS ROOM IS " .. svc:upper() .. "-ONLY AND NONE IS AVAILABLE HERE; PICK ANOTHER ROOM"), COL_ORANGE); return
                     end
                     local cmdName = watchRoom and "spectate" or (isMp and "mpjoin" or "join")
                     -- 主机设成一直桥接的房：客机不看自己的设置，只要同意过桥接（没同意就先问）
                     consent().ask("bridge_match", function() netuiCmd(cmdName, "target=" .. t.target .. "\nbridge=1\n" .. rk) end)
                 end }
    end
    if isMp then
        return { label = inList and clipText(t.label, ROOM_CLIP) or (T("加入 ", "JOIN ") .. clipText(t.label, 30)), target = t.target,
                 act = function() netuiCmd(watchRoom and "spectate" or "mpjoin", "target=" .. t.target .. "\n" .. rk) end }
    end
    return { label = inList and clipText(t.label, ROOM_CLIP) or (T("加入 ", "JOIN ") .. clipText(t.label, 30)), target = t.target,
             act = function() netuiCmd(watchRoom and "spectate" or "join", "target=" .. t.target .. "\n") end }
end

local function noRoomsText(mode)
    local t = NOROOMS[mode]
    return t and T(t[1], t[2]) or T("（没发现房间）", "(NO ROOMS FOUND)")
end

-- 还在取第一份房间列表时说"正在获取"，别说"没有房间"：联机程序说还在取（listing=1，最多 10 秒），
-- 或者刚打开面板 / 进房间列表页 / 换连接方式 1.5 秒内（局域网房间每秒广播一次）
function NETUI.noRooms(lb, mode, tn)
    local age = tn - (NETUI.listFrom or -100)
    if age < 0 then NETUI.listFrom, age = tn, 0 end
    if age < 10 and (lb.listing == "1" or age < 1.5) then return T("（正在获取房间…）", "(LOOKING FOR ROOMS...)") end
    return noRoomsText(mode)
end

-- 进房间列表页：马上让联机程序重新问一次房间（服务器大厅 / 平台大厅本来 2–3 秒问一次）
function NETUI.openRooms()
    -- 0.34 冒烟（11-12）：没同意过时联机程序不发 LIST，页面只会一直"没有房间"，玩家不知道为什么——先按方式问一次同意
    do local lb = netuiRead(now()) or {}
       local mk = consent().MODE_KEY[lb.mode or ""]
       if mk then
           if not consent().has("play") then return consent().ask("play", NETUI.openRooms) end
           if not consent().has(mk) then return consent().ask(mk, NETUI.openRooms) end
       end
    end
    NETUI.page, NETUI.sel, NETUI.roomPage, NETUI.listFrom = "rooms", 1, 1, now()
    NETUI.roomsFresh = true      -- 筛选行在最上面：刚打开时光标放到第一个房间（房间列表到了才知道在哪），自己动过光标就不管
    netuiCmd("refresh")
end

-- 房间列表页一共几页（至少 1）
-- 每页几个房间：鼠标面板 GUI_PER_PAGE，文字面板 NETUI_PER_PAGE
local function perPage()
    return (GUI.on and not GUI.failed) and GUI_PER_PAGE or NETUI_PER_PAGE
end

local function roomPages(rooms)
    return math.max(1, math.ceil(#rooms / perPage()))
end

-- 房间筛选（本机偏好 room_filter）：读一次记在内存里，面板每帧画列表不再读盘
function NETUI.roomFilter()
    if NETUI.roomFilterV == nil then NETUI.roomFilterV = (PREF and PREF.get and PREF.get("room_filter")) or "all" end
    return NETUI.roomFilterV
end
function NETUI.setRoomFilter(f)
    NETUI.roomFilterV = f
    if PREF and PREF.set then PREF.set("room_filter", f) end
end

local function filterRooms(rooms)
    local f = NETUI.roomFilter()
    if f == "all" then return rooms end
    local res = {}
    for _, r in ipairs(rooms) do
        if f == "1v1" then
            if not r.tg or r.tg.k == "1v1" or r.tg.m == "duel" then res[#res + 1] = r end
        elseif f == "multi" then
            if r.tg and (r.tg.k == "mp" or r.tg.k == "srv" or (tonumber(r.tg.max) or 0) >= 2) and r.tg.m ~= "duel" then res[#res + 1] = r end
        elseif f == "open" then
            if roomOpen(r) then res[#res + 1] = r end
        else
            res[#res + 1] = r
        end
    end
    return res
end

function NETUI.hasMpRooms(rooms)
    for _, r in ipairs(rooms or {}) do
        if r.tg and (r.tg.k == "mp" or r.tg.k == "srv" or (tonumber(r.tg.max) or 0) >= 2) then return true end
    end
    return false
end

-- ---- v0.20.0 鼠标面板（原 main.lua 段）
local GUI_Z = 460            -- 比屏幕文字（450）高
local GUI_ROWS = 17           -- 各页底下多了"房间设置…"一行，16 → 17；房间设置单独一页后最多 11 项，回到 16； 曾 16 项 / 18；v0.27.6 设置页已有 12 项，留两行余量；v0.27.21 13 项（感谢名单），14 → 15； 14 项（服务器中转），15 → 16
-- 12-02 用户"每个标签页的宽度也不同，统一规格"：所有页同一个固定宽度（最小 = 最大 = GUI_W，Slate 单位）。
-- 以前普通页只设最小 640、房间列表页 1000，长说明行会把面板撑宽 → 各标签页宽度不一样；现在超长的行在面板里折行（guiButton 开自动折行）
-- （11-15 房间列表页 1000、每行截到 ROOM_CLIP 字的规矩不变）
-- 12-22 1000 → 1240：标题栏右边有四个按钮（排行榜 / 附近 / 中英 / 关闭），房间列表的标题被盖住。
-- 4:3 屏幕换算后视口宽 1440，连边距 1284 放得下
local GUI_W = 1240
local GUI_W_ROOMS = GUI_W
-- 行按钮（22 号字）一行最多放这么多半角再折行：11-15 实测 640 宽约 46 半角 → 1240 宽约 89，留点余量
local GUI_WRAP = 84
U.GUI_W, U.GUI_W_ROOMS = GUI_W, GUI_W_ROOMS
local BG_ROW = { R = 0.10, G = 0.10, B = 0.12, A = 0.92 }
local BG_HOVER = { R = 0.24, G = 0.24, B = 0.28, A = 0.95 }
local BG_SEL = { R = 0.42, G = 0.30, B = 0.08, A = 0.95 }      -- 键盘选中 / 当前的连接方式：金
local BG_DOWN = { R = 0.60, G = 0.44, B = 0.12, A = 1.0 }
local BG_NONE = { R = 0.0, G = 0.0, B = 0.0, A = 0.0 }
local BG_OFF = { R = 0.10, G = 0.10, B = 0.12, A = 0.45 }      -- 等回话时的按钮：底色淡一半

local function guiNew(cls)
    return StaticConstructObject(StaticFindObject("/Script/UMG." .. cls), GUI.w.WidgetTree)
end

local function guiFont(tb, size)
    local f = tb.Font
    f.Size = size
    f.OutlineSettings.OutlineSize = 1
    f.OutlineSettings.OutlineColor = { R = 0, G = 0, B = 0, A = 0.8 }
    tb:SetFont(f)
end

local function guiText(size, col)
    local tb = guiNew("TextBlock")
    guiFont(tb, size)
    tb:SetColorAndOpacity(umgColor(col))
    return tb
end

-- 按钮：三种状态都画成白色方块（没贴图的 Image），颜色每帧由 BackgroundColor 按 悬停 / 选中 / 按下 自己染；
-- 改样式失败就用引擎默认样式（照样能点）。halign：1 左 / 2 中
local function guiButton(size, halign)
    local b = guiNew("Button")
    local okS, errS = pcall(function()
        local st = b.WidgetStyle
        for _, k in ipairs({ "Normal", "Hovered", "Pressed", "Disabled" }) do
            st[k].DrawAs = 3
            st[k].TintColor = { SpecifiedColor = { R = 1, G = 1, B = 1, A = 1 }, ColorUseRule = 0 }
        end
        b:SetStyle(st)
    end)
    if not okS and not GUI.styleErr then GUI.styleErr = true; out("!! 鼠标面板：按钮样式改不了（用默认样式）：%s", tostring(errS)) end
    local tb = guiText(size, COL_WHITE)
    local s = b:SetContent(tb)
    pcall(function()
        s:SetPadding({ Left = 14, Top = 5, Right = 14, Bottom = 5 })
        s:SetHorizontalAlignment(halign)
        s:SetVerticalAlignment(2)
    end)
    -- 12-02 面板固定宽度后，比面板宽的行要折行。UMG 的 AutoWrapText 不可靠（两次上线都折成一行两三个字，
    -- 切标签页后按上一页的宽度折），不用它；左对齐的行按钮由 guiLabel 按半角宽度自己插换行（GUI_WRAP）
    return { b = b, tb = tb, s = s, wrap = halign == 1 and GUI_WRAP or nil }
end

-- 下面三个只在值变了时才调引擎
-- 12-02 按半角宽度 w 插换行（中文算 2，优先在逗号 / 空格后折）；原有的换行保留
local function guiWrap(s, w)
    local out_ = {}
    for ln in (s .. "\n"):gmatch("(.-)\n") do
        local line = ln
        while true do
            local n, brk = upnpFit(line, w)
            if n >= #line then out_[#out_ + 1] = line; break end
            local cut = brk or n
            if cut <= 0 then out_[#out_ + 1] = line; break end
            out_[#out_ + 1] = line:sub(1, cut)
            line = line:sub(cut + 1):gsub("^ +", "")
            if line == "" then break end
        end
    end
    return table.concat(out_, "\n")
end
U.guiWrap = guiWrap

local function guiLabel(p, s, col)
    local key = string.format("%s|%d,%d,%d", s, col.R, col.G, col.B)
    if p.key == key then return end
    p.key = key
    if p.wrap then s = guiWrap(s, p.wrap) end
    p.tb:SetText(FText(s))
    p.tb:SetColorAndOpacity(umgColor(col))
end

local function guiBg(p, c)
    if p.bg == c then return end
    p.bg = c
    p.b:SetBackgroundColor(c)
end

-- 0 Visible（能点）/ 1 Collapsed / 3 HitTestInvisible（只显示）
local function guiVis(p, v)
    if p.vis == v then return end
    p.vis = v
    if v ~= 0 then p.down, p.hov = false, false end
    (p.b or p):SetVisibility(v)
end

-- 11-14 快速点击：面板每拍才查一次 IsPressed，按下和松开都落在两拍之间的点击（很快的点、触摸板轻点）以前收不到。
-- 另一条路：左键钩子（main.lua 绑 LEFT_MOUSE_BUTTON → U.lmbDown，只在面板开着时记）数按下次数；每拍开头 U.guiTickBegin 看这一拍有没有新的按下，
-- 有就交给这一拍里鼠标悬停的那个按钮（同一拍只给一个）。钩子已经替某个按钮点过时，那一下松开就不再按老办法再点一次
local LMB = { n = 0, seen = 0, pending = false }
function U.lmbDown()
    if not NETUI.open then return end
    LMB.n = LMB.n + 1
    if GUI.skin then U.skin.lmb() end
end
function U.guiTickBegin() LMB.pending = LMB.n > LMB.seen; LMB.seen = LMB.n end
-- 这次查询算不算点了一下：上一次按着、这次松开且鼠标还在上面；或者这一拍左键钩子记到一次按下、鼠标在它上面
-- 钩子往往比按钮早一帧知道左键按下（那一拍 IsPressed 还是 false）。以前只有当拍已按下才记"钩子点过了"，
-- 于是下一拍按钮进按下、松开时又算一次 = 一按两次（11-25 22:28:44 加入房间连发两个 mpjoin）。
-- 现在钩子点过就记时间，之后 HOOK_HOLD 秒内看到的那次松开不再算；看到松开就清掉
local HOOK_HOLD = 1.5
local function guiClicked(p)
    local okP, pressed = pcall(function() return p.b:IsPressed() end)
    local okH, hov = pcall(function() return p.b:IsHovered() end)
    pressed, hov = okP and pressed == true, okH and hov == true
    local released = p.down == true and not pressed
    local click = released and hov
    local t = now()
    local fresh = p.hookedAt ~= nil and t - p.hookedAt >= 0 and t - p.hookedAt < HOOK_HOLD
    if click and fresh then click = false end          -- 这一按钩子已经点过了
    if released or (not pressed and not fresh) then p.hookedAt = nil end
    if not click and LMB.pending and hov then click = true; LMB.pending = false; p.hookedAt = t end
    p.entered = hov and not p.hov
    p.down, p.hov = pressed, hov
    return click
end

local function guiBuild()
    local okP, pc = pcall(getP1PC)
    if not (okP and valid(pc)) then
        if not GUI.noPcLogged then GUI.noPcLogged = true; out("鼠标面板：拿不到玩家控制器（%s），这次先用文字面板，下次打开再试", okP and "nil" or tostring(pc)) end
        return false
    end
    -- 0.36 图形界面：宿主给了皮肤（U.skin = { want, build, drop, lmb, tick }）就先用它；建不起来记一次、以后都用下面的老面板
    if U.skin and U.skin.want() then
        local okS, w = pcall(U.skin.build, pc)
        if okS and w then
            GUI.w, GUI.skin = w, true
            local okA, errA = pcall(function() w:AddToViewport(GUI_Z) end)
            if okA then
                GUI.pc, GUI.gen = pc, ST.mapLoads
                GUI.focusable = pcall(function() w:SetIsFocusable(true) end) or pcall(function() w.bIsFocusable = true end)
                out("图形界面已建好")
                return true
            end
            w = errA
        end
        if okS and w == nil then w = "皮肤没有返回控件" end
        U.skin.bad = true
        out("!! 图形界面建不起来：%s，改用老面板", tostring(w))
        GUI.drop()
    end
    local ok, err = pcall(function()
        GUI.w = StaticFindObject(WBL):Create(pc, StaticFindObject("/Script/UMG.UserWidget"), pc)
        local cv = guiNew("CanvasPanel")
        GUI.w.WidgetTree.RootWidget = cv
        cv:SetVisibility(4)                      -- SelfHitTestInvisible：空白处不挡
        local win = guiNew("Border")
        win:SetBrushColor({ R = 0.02, G = 0.02, B = 0.03, A = 0.88 })
        win:SetPadding({ Left = 22, Top = 16, Right = 22, Bottom = 16 })
        local sl = cv:AddChildToCanvas(win)
        sl:SetAnchors({ Minimum = { X = 0.5, Y = 0.45 }, Maximum = { X = 0.5, Y = 0.45 } })
        sl:SetAlignment({ X = 0.5, Y = 0.5 })
        sl:SetAutoSize(true)
        local size = guiNew("SizeBox")
        size:SetMinDesiredWidth(GUI_W)
        pcall(function() size:SetMaxDesiredWidth(GUI_W) end)     -- 12-02 固定宽度：长行不再把面板撑宽
        GUI.size, GUI.sizeW = size, GUI_W     -- main.lua 的 guiShow 按页换宽（现在各页一样）
        win:SetContent(size)
        local vb = guiNew("VerticalBox")
        size:SetContent(vb)
        local function add(child, top, halign)
            local s = vb:AddChildToVerticalBox(child)
            s:SetPadding({ Left = 0, Top = top or 0, Right = 0, Bottom = 0 })
            s:SetHorizontalAlignment(halign or 0)     -- 0 = 撑满
            return s
        end
        local head = guiNew("HorizontalBox")
        add(head)
        GUI.title = { tb = guiText(26, COL_LABEL) }
        local hs = head:AddChildToHorizontalBox(GUI.title.tb)
        hs:SetSize({ SizeRule = 1, Value = 1.0 })     -- 占满剩下的宽度，关闭按钮靠右
        hs:SetVerticalAlignment(2)
        pcall(function() GUI.title.tb:SetClipping(1) end)     -- 12-22 标题再长也只裁掉自己，不画到右边按钮底下（ClipToBounds）
        -- 12-11 标题栏右边、关闭左边的一个可选按钮（页里 nav = "head" 的那一行；没有就藏起来）
        GUI.head = guiButton(18, 2)
        head:AddChildToHorizontalBox(GUI.head.b):SetPadding({ Left = 0, Top = 0, Right = 10, Bottom = 0 })
        GUI.head.b:SetVisibility(1)
        -- 12-21 中英切换左边的在线模式开关（宿主填文字、处理点击；不填就藏着）
        GUI.online = guiButton(18, 2)
        head:AddChildToHorizontalBox(GUI.online.b):SetPadding({ Left = 0, Top = 0, Right = 10, Bottom = 0 })
        GUI.online.b:SetVisibility(1)
        -- 12-17 关闭左边的中 / 英切换按钮（宿主填文字、处理点击；不填就藏着）
        GUI.lang = guiButton(18, 2)
        head:AddChildToHorizontalBox(GUI.lang.b):SetPadding({ Left = 0, Top = 0, Right = 10, Bottom = 0 })
        GUI.lang.b:SetVisibility(1)
        GUI.close = guiButton(18, 2)
        head:AddChildToHorizontalBox(GUI.close.b)
        GUI.status = { tb = guiText(20, COL_GRAY), wrap = GUI_WRAP + 6 }     -- 12-02 固定宽度：状态行太长折行（20 号字放得多一点）
        add(GUI.status.tb, 8)
        GUI.tabBox = { b = guiNew("HorizontalBox") }
        add(GUI.tabBox.b, 12)
        GUI.tabs = {}
        for i, m in ipairs(NETUI.TABS) do
            local t = guiButton(18, 2)
            t.mode = m
            local ts = GUI.tabBox.b:AddChildToHorizontalBox(t.b)
            ts:SetSize({ SizeRule = 1, Value = 1.0 })
            ts:SetPadding({ Left = i > 1 and 4 or 0, Top = 0, Right = 0, Bottom = 0 })
            GUI.tabs[i] = t
        end
        GUI.rows = {}
        for i = 1, GUI_ROWS do
            GUI.rows[i] = guiButton(22, 1)
            add(GUI.rows[i].b, i == 1 and 12 or 4)
        end
        -- v0.20.1 房间列表页底下的翻页栏：上一页 / 第 p/P 页 / 下一页 …… 返回
        -- 12-02 面板固定 1000 宽后，一行放不下六个按钮（翻到面板外面，用户截图）→ 分两行：
        -- 上行 进入方式 / 筛选，下行 上一页 / 第 p/P 页 / 下一页 …… 返回。GUI.navBox 是包住两行的竖框，显隐照旧一起管
        GUI.navBox = { b = guiNew("VerticalBox") }
        add(GUI.navBox.b, 12)
        local navTop, navBot = guiNew("HorizontalBox"), guiNew("HorizontalBox")
        GUI.navBox.b:AddChildToVerticalBox(navTop)
        GUI.navBox.b:AddChildToVerticalBox(navBot):SetPadding({ Left = 0, Top = 8, Right = 0, Bottom = 0 })
        GUI.prev, GUI.next, GUI.back = guiButton(20, 2), guiButton(20, 2), guiButton(20, 2)
        GUI.filter = guiButton(20, 2)
        GUI.enterMode = guiButton(20, 2)     -- 11-18 房间列表：进入方式（上场 / 只观战），小按钮放翻页栏
        GUI.quick = guiButton(20, 2)         -- 12-06 房间列表：快捷入口显示 / 隐藏（nav = "quick" 的行），放在筛选右边，不占房间行
        GUI.pageNo = { tb = guiText(20, COL_WHITE) }
        local es = navTop:AddChildToHorizontalBox(GUI.enterMode.b)
        es:SetPadding({ Left = 0, Top = 0, Right = 12, Bottom = 0 })
        navTop:AddChildToHorizontalBox(GUI.filter.b)
        navTop:AddChildToHorizontalBox(GUI.quick.b):SetPadding({ Left = 12, Top = 0, Right = 0, Bottom = 0 })
        navBot:AddChildToHorizontalBox(GUI.prev.b)
        local ps = navBot:AddChildToHorizontalBox(GUI.pageNo.tb)
        ps:SetPadding({ Left = 16, Top = 0, Right = 16, Bottom = 0 })
        ps:SetVerticalAlignment(2)
        navBot:AddChildToHorizontalBox(GUI.next.b)
        local gap = guiNew("Spacer")
        navBot:AddChildToHorizontalBox(gap):SetSize({ SizeRule = 1, Value = 1.0 })   -- 把"返回"推到最右
        navBot:AddChildToHorizontalBox(GUI.back.b)
        GUI.eb = guiNew("EditableTextBox")
        ebStyle(GUI.eb)
        add(GUI.eb, 14)
        ebColor(GUI.eb)
        GUI.eb:SetVisibility(1)
        GUI.editBox = { b = guiNew("HorizontalBox") }
        add(GUI.editBox.b, 10, 3)                    -- 靠右
        GUI.ok, GUI.cancel = guiButton(20, 2), guiButton(20, 2)
        GUI.editBox.b:AddChildToHorizontalBox(GUI.ok.b)
        GUI.editBox.b:AddChildToHorizontalBox(GUI.cancel.b):SetPadding({ Left = 8, Top = 0, Right = 0, Bottom = 0 })
        -- 12-06 底栏：左边提示，右下角版本号（GUI.ver，宿主填文字；不填就空着）
        local foot = guiNew("HorizontalBox")
        add(foot, 14)
        GUI.hint = { tb = guiText(16, COL_LABEL) }
        local fh = foot:AddChildToHorizontalBox(GUI.hint.tb)
        fh:SetSize({ SizeRule = 1, Value = 1.0 })
        fh:SetVerticalAlignment(2)
        GUI.ver = { tb = guiText(16, COL_GRAY) }
        local fv = foot:AddChildToHorizontalBox(GUI.ver.tb)
        fv:SetPadding({ Left = 12, Top = 0, Right = 0, Bottom = 0 })
        fv:SetVerticalAlignment(2)
        GUI.w:AddToViewport(GUI_Z)
        GUI.pc, GUI.gen = pc, ST.mapLoads
    end)
    -- v0.26.4 面板能拿键盘焦点：放鼠标时焦点给它，guiMouseTick 看焦点被抢走（切出窗口回来）就重新放鼠标。拿不到焦点也能用，只是少一种检测
    if ok then
        GUI.focusable = pcall(function() GUI.w:SetIsFocusable(true) end)
                        or pcall(function() GUI.w.bIsFocusable = true end)
        if not GUI.focusable then out("鼠标面板：设不了可焦点，切窗口回来只靠鼠标指针 / 暂停检测") end
    end
    if not ok then
        GUI.failed = true
        out("!! 鼠标面板建不起来：%s，改用文字面板", tostring(err))
        pcall(function() GUI.w:RemoveFromParent() end)
        GUI.w = nil
        return false
    end
    out("鼠标面板已建好")
    return true
end

-- 换地图后旧的界面会被引擎回收：重建，并重新放出鼠标（玩家控制器可能也换了）
local function guiRoot()
    if GUI.rebuild then      -- 换面板样式：拆掉重建
        GUI.rebuild = nil
        if GUI.fresh() then pcall(function() GUI.w:RemoveFromParent() end) end
        GUI.drop()
    end
    if GUI.fresh() then
        local okV, inVp = pcall(function() return GUI.w:IsInViewport() end)
        if okV and inVp then return true end
    end
    GUI.drop()
    if not guiBuild() then return false end
    GUI.on = true
    if NETUI.edit then editEnd("鼠标面板重建") else inputMode(false) end
    return true
end

local function guiHide()
    if GUI.fresh() and GUI.shownVis ~= 1 then
        GUI.shownVis = 1
        pcall(function() GUI.w:SetVisibility(1) end)
    end
end

local function netuiSetOpen(open, why)
    editEnd(why)
    NETUI.open = open
    if U.pad and U.pad.onOpen then U.pad.onOpen(open, why) end
    out("联机面板 %s（%s）", open and "打开" or "关闭", why)
    if open then
        local C = consent()
        if C and C.betaSweep then C.betaSweep() end     -- 11-15 内测包默认同意（玩法 mod / 扩展包的项启动后才登记）
        netuiEnsure("打开面板", now())
        NETUI.sel, NETUI.page, NETUI.listFrom = 1, "main", now()
    else
        guiHide()
    end
    if GUI.on then inputMode(false) end             -- 放出 / 收回鼠标
end



-- ============================================================ F3b-3："最近"页（从 main.lua 原样搬出；lobby.txt 的 hn / h<i> 由联机程序给）
-- ---- 0.34 "最近"页（原 main.lua 段；说明见那里的标题行）
-- lobby.txt：hn / h<i> = <hist|friend>|<来源>|<时间 unix>|<昵称>|<现在能加入的目标，没有 = ->；steamfriends= / hide= 两个开关。
-- 没有独立的平台好友标签页了：点平台好友那行 = join target=桥接平台:<id>（联机程序临时切到桥接平台方式、断开后切回；二次确认 steam_match）。
local RECENT = {}     -- main.lua 里是全局（RECENT = UI.RECENT）
function RECENT.ago(sec)
    local d = os.time() - sec
    if d < 3600 then return T("刚才", "JUST NOW") end
    if d < 86400 then return string.format(T("%d 小时前", "%d H AGO"), math.floor(d / 3600)) end
    return string.format(T("%d 天前", "%d D AGO"), math.floor(d / 86400))
end
function RECENT.rows(lb)
    local rows = {}
    for i = 1, tonumber(lb.hn) or 0 do
        local kind, src, at, nick, target = (lb["h" .. i] or ""):match("^(%w+)|([^|]*)|(%d+)|([^|]*)|(.*)$")
        if kind then rows[#rows + 1] = { kind = kind, src = src, at = tonumber(at) or 0, nick = nick ~= "" and nick or "?", target = target ~= "-" and target ~= "" and target or nil } end
    end
    return rows
end
function RECENT.items(lb, items, page)
    local rows = RECENT.rows(lb)
    if #rows == 0 then items[#items + 1] = { label = T("（还没有一起玩过的人）", "(NOBODY YET)") } end
    for _, r in ipairs(rows) do
        local srcName = r.src == "bridge" and (NETUI.bridgeSvc() .. T("好友", " FRIEND")) or netModeName(r.src)
        local when = r.kind == "friend" and T("在开房", "HOSTING") or RECENT.ago(r.at)
        local tail = r.target and (r.kind == "hist" and T("  [在开房 → 加入]", "  [HOSTING → JOIN]") or T("  [加入]", "  [JOIN]")) or ""
        local target = r.target
        items[#items + 1] = { label = clipText(r.nick, 14) .. "  " .. srcName .. "  " .. when .. tail,
                              act = target and function() netuiCmd("join", "target=" .. target .. "\n") end or nil }
    end
    if NETUI.hasBridge() then     -- 桥接好友挪到单独一页
        items[#items + 1] = { label = T("桥接好友在单独一页：联机面板首页 → 桥接好友…", "BRIDGE FRIENDS HAVE THEIR OWN PAGE: MAIN PAGE -> BRIDGE FRIENDS..."), col = COL_LABEL }
    end
    local hide = lb.hide == "1"
    items[#items + 1] = { label = T("隐身（别人的最近 / 好友列表里看不到我）：", "INVISIBLE (OTHERS WON'T SEE ME): ") .. (hide and T("开", "ON") or T("关", "OFF")),
                          act = function() netuiCmd("hide", "on=" .. (hide and "0" or "1") .. "\n") end }
    items[#items + 1] = { label = T("清除本地联机记录", "CLEAR LOCAL HISTORY"),
                          act = function() netuiCmd("clearhist"); netuiFlash(T("已清除", "CLEARED")) end }
    items[#items + 1] = { label = T("（记录只在你电脑上，30 天自动删；点一行加入对方正在开的房）", "(LOCAL ONLY, AUTO-DELETED AFTER 30 DAYS; CLICK A ROW TO JOIN)") }
    items[#items + 1] = { label = T("返回", "BACK"), act = page("main") }
end



-- ============================================================ 桥接好友页
-- 只在装了桥接扩展包、桥在时出现（NETUI.hasBridge）：扩展包停用 = 首页入口和这一页一起没了。lobby.txt fn / f<i> =
-- <1 在开房 | 0 在玩没开房>|<昵称>|<目标 bridge:<ID> 或 ->（联机程序 FriendRows；没开"显示桥接好友"时是 0 行）。
-- "开房（好友可见）"= cmd host bridge=1：联机程序临时切到桥接方式开房（同从好友行加入），断开后切回；要同意 bridge_match（开房）
local BFRIENDS = {}
function BFRIENDS.rows(lb)
    local rows = {}
    for i = 1, tonumber(lb.fn) or 0 do
        local hosting, nick, target, tgRaw = (lb["f" .. i] or ""):match("^([01])|([^|]*)|([^|]*)|?(.*)$")
        if hosting then
            local tg = parseTg(tgRaw)
            local isMp = tg and (tg.k == "mp" or tg.k == "srv")
            rows[#rows + 1] = {
                hosting = hosting == "1",
                nick = nick ~= "" and nick or "?",
                target = target ~= "-" and target ~= "" and target or nil,
                tg = tg,
                isMp = isMp
            }
        end
    end
    return rows
end
function BFRIENDS.items(lb, items, page)
    local on = lb.bridgefriends == "1"
    if (lb.role or "none") == "none" then     -- 11-15：好友是一个标签，这页顶上也画标签栏（文字面板里是"连接方式"那行，End / 左右换）
        items[#items + 1] = { label = T("连接方式：", "VIA: ") .. "< " .. NETUI.friendsName() .. " >", mode = true, act = function() NETUI.step(1) end }
    end
    local fname = NETUI.friendsName()
    items[#items + 1] = { label = T("显示" .. (fname:match("^%w") and " " or "") .. fname .. "、让好友看到我在开房：", "SHOW " .. fname .. " / LET THEM SEE I'M HOSTING: ") .. (on and T("开", "ON") or T("关", "OFF")),
                          act = function()
                              local function sfGo() netuiCmd("bridgefriends", "on=" .. (on and "0" or "1") .. "\n") end
                              if on then sfGo() else consent().ask("bridge_friends", sfGo) end      -- 开之前确认（读好友列表、公开在开房）
                          end }
    local inSession = (lb.role or "none") ~= "none"
    if not on then
        items[#items + 1] = { label = T("（打开上面这项才会读好友列表，好友也才看得到你开的房）", "(TURN THIS ON TO READ YOUR FRIEND LIST AND LET FRIENDS SEE YOUR ROOM)") }
    elseif lb.hide == "1" then
        items[#items + 1] = { label = T("（你开着隐身：不读好友列表，好友也看不到你；在「最近一起玩过的人」页里关）", "(INVISIBLE IS ON: FRIEND LIST NOT READ, FRIENDS CAN'T SEE YOU; TURN IT OFF ON THE RECENT PAGE)"), col = COL_ORANGE }
    else
        local rows = BFRIENDS.rows(lb)
        if #rows == 0 then items[#items + 1] = { label = T("（现在没有好友在玩这个游戏）", "(NO FRIEND IS PLAYING RIGHT NOW)") } end
        for _, r in ipairs(rows) do
            local target = r.target
            local isMp = r.isMp
            local label
            if r.hosting and isMp then
                label = roomLabel("room", clipText(r.nick, 16), r.tg) .. "  " .. T("[加入]", "[JOIN]")
            else
                label = clipText(r.nick, 16) .. "  " .. (r.hosting and T("在开房  [加入]", "HOSTING  [JOIN]") or T("在玩，没开房", "PLAYING, NOT HOSTING"))
            end
            local canAct = (target and not inSession)
            -- 多人房对局中也能进（进去先观战）；旧版 1v1 不走这里
            items[#items + 1] = {
                label = label,
                act = canAct and function()
                    if isMp then
                        netuiCmd("mpjoin", "target=" .. target .. "\n")
                    else
                        netuiCmd("join", "target=" .. target .. "\n")
                    end
                end or nil
            }
        end
        if not inSession then
            items[#items + 1] = { label = T("开房（好友可见）", "HOST A ROOM (VISIBLE TO FRIENDS)"),
                                  act = function() consent().ask("bridge_match", function() netuiCmd("host", "bridge=1\n") end) end }
            -- 11-19：没装 / 没启用多人模块时没有 mp 那条同意，「开房（最多 N 人）」点了只会卡在同意页 → 不显示
            local mpn = (BASEHOOK and BASEHOOK.mp and BASEHOOK.mp.cfg and BASEHOOK.mp.cfg.size) or 4
            if BASEHOOK and BASEHOOK.mp then
                items[#items + 1] = { label = string.format(T("开房（好友可见，最多 %d 人）", "HOST A ROOM (VISIBLE TO FRIENDS, UP TO %d)"), mpn),
                                      act = function() consent().ask("bridge_match", function() netuiCmd("mphost", "bridge=1\nn=" .. mpn .. "\n") end) end }
            end
        end
    end
    -- 11-15 用户："好友页里没必要再加一个（隐身），主面板上有最近的入口"：隐身开关只在"最近一起玩过的人"页，这里不再重复
    items[#items + 1] = { label = T("（好友开的房经桥接直接连，不经大厅服务器；好友在服务器大厅开的房在服务器大厅里找）", "(FRIEND ROOMS CONNECT OVER THE BRIDGE, NOT THE LOBBY SERVER; ROOMS ON THE LOBBY SERVER ARE LISTED THERE)") }
    items[#items + 1] = { label = T("返回", "BACK"), act = page("main") }
end

-- ============================================================ F3b-4：二次确认 CONSENT 框架 + 文案表 + EXTCTX + 拉黑 / 对手页 OPP（从 main.lua 原样搬出）
-- 文案写的全是联机功能（lan / server / ranked / 桥接平台 / upnp / cfg_fetch），是 fornet 概念；游戏适配 / 扩展包经 CONSENT.TEXT 加自己的键。
-- PREF（本地偏好）和 LANG 来自 fornet_core（调用方给同一份）
local LANG, PREF, COL_GREEN = ctx.LANG, ctx.PREF, ctx.COL_GREEN
local HUD_ROWS = ctx.HUD_ROWS     -- F3b-5：屏幕文字最多几行（netuiRows 截断用）
-- ↓ F3b-5 面板内容拼装的骨架 搬到 fornet_ui_panel.lua（拆分大文件，docs/SPLIT_FILES.md）
GUI_TAB, MODE_HOST_LABEL, MODE_ROWS, MODE_NO_AIROOM, upnpFit = PART("fornet_ui_panel", {
    out = out, now = now, ROOT = ROOT, T = T,
    fileReadKV = fileReadKV, LOBBY_EXE = LOBBY_EXE, U = U, NETUI = NETUI,
    MODE_NAME = MODE_NAME, VIA_SERVER = VIA_SERVER, NOROOMS = NOROOMS, GUI_TAB = GUI_TAB,
    MODE_HOST_LABEL = MODE_HOST_LABEL, MODE_ROWS = MODE_ROWS, MODE_NO_AIROOM = MODE_NO_AIROOM, MODE_INROOM = MODE_INROOM,
    NETUI_QUICK = NETUI_QUICK, NETUI_PER_PAGE = NETUI_PER_PAGE, GUI_PER_PAGE = GUI_PER_PAGE, netModeName = netModeName,
    netRouteName = netRouteName, clipText = clipText, lobbyAlive = lobbyAlive, netuiRead = netuiRead,
    netuiCmd = netuiCmd, netuiLaunch = netuiLaunch, netuiStarting = netuiStarting, netuiEnsure = netuiEnsure,
    netuiMode = netuiMode, upnpFit = upnpFit, upnpClip = upnpClip, COL_GRAY = COL_GRAY,
    COL_LABEL = COL_LABEL, COL_ORANGE = COL_ORANGE, COL_RED = COL_RED, COL_WHITE = COL_WHITE,
    itemCol = itemCol, GUI = GUI, editBox = editBox, inputMode = inputMode,
    editEnd = editEnd, editStart = editStart, editCommit = editCommit, editTick = editTick,
    netuiFlash = netuiFlash, roomOpen = roomOpen, netuiTargets = netuiTargets, joinItem = joinItem,
    perPage = perPage, roomPages = roomPages, filterRooms = filterRooms, GUI_ROWS = GUI_ROWS,
    BG_ROW = BG_ROW, BG_HOVER = BG_HOVER, BG_SEL = BG_SEL, BG_DOWN = BG_DOWN,
    BG_NONE = BG_NONE, BG_OFF = BG_OFF, guiLabel = guiLabel, guiBg = guiBg,
    guiVis = guiVis, guiClicked = guiClicked, guiRoot = guiRoot, netuiSetOpen = netuiSetOpen,
    RECENT = RECENT, BFRIENDS = BFRIENDS, LANG = LANG, PREF = PREF,
    ebStyle = ebStyle, ebColor = ebColor,
    COL_GREEN = COL_GREEN, HUD_ROWS = HUD_ROWS,
})
return U
end
