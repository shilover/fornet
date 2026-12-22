-- fornet_ui_panel.lua —— 从 fornet_ui.lua 原样搬出来的一段：F3b-5 面板内容拼装的骨架（拆分大文件，docs/SPLIT_FILES.md）。
-- 开头的 local 和结尾的 return 是生成的接线：用到的外面的局部变量从参数表 P__ 取，段外要用的名字从结尾 return 回去。
return function(P__)
local out, now, ROOT, T, fileReadKV, LOBBY_EXE, U, NETUI = P__.out, P__.now, P__.ROOT, P__.T, P__.fileReadKV, P__.LOBBY_EXE, P__.U, P__.NETUI
local MODE_NAME, VIA_SERVER, NOROOMS, GUI_TAB, MODE_HOST_LABEL, MODE_ROWS, MODE_NO_AIROOM, MODE_INROOM = P__.MODE_NAME, P__.VIA_SERVER, P__.NOROOMS, P__.GUI_TAB, P__.MODE_HOST_LABEL, P__.MODE_ROWS, P__.MODE_NO_AIROOM, P__.MODE_INROOM
local NETUI_QUICK, NETUI_PER_PAGE, GUI_PER_PAGE, netModeName, netRouteName, clipText, lobbyAlive, netuiRead = P__.NETUI_QUICK, P__.NETUI_PER_PAGE, P__.GUI_PER_PAGE, P__.netModeName, P__.netRouteName, P__.clipText, P__.lobbyAlive, P__.netuiRead
local netuiCmd, netuiLaunch, netuiStarting, netuiEnsure, netuiMode, upnpFit, upnpClip, COL_GRAY = P__.netuiCmd, P__.netuiLaunch, P__.netuiStarting, P__.netuiEnsure, P__.netuiMode, P__.upnpFit, P__.upnpClip, P__.COL_GRAY
local COL_LABEL, COL_ORANGE, COL_RED, COL_WHITE, itemCol, GUI, editBox, inputMode = P__.COL_LABEL, P__.COL_ORANGE, P__.COL_RED, P__.COL_WHITE, P__.itemCol, P__.GUI, P__.editBox, P__.inputMode
local editEnd, editStart, editCommit, editTick, netuiFlash, roomOpen, netuiTargets, joinItem = P__.editEnd, P__.editStart, P__.editCommit, P__.editTick, P__.netuiFlash, P__.roomOpen, P__.netuiTargets, P__.joinItem
local perPage, roomPages, filterRooms, GUI_ROWS, BG_ROW, BG_HOVER, BG_SEL, BG_DOWN = P__.perPage, P__.roomPages, P__.filterRooms, P__.GUI_ROWS, P__.BG_ROW, P__.BG_HOVER, P__.BG_SEL, P__.BG_DOWN
local BG_NONE, BG_OFF, guiLabel, guiBg, guiVis, guiClicked, guiRoot, netuiSetOpen = P__.BG_NONE, P__.BG_OFF, P__.guiLabel, P__.guiBg, P__.guiVis, P__.guiClicked, P__.guiRoot, P__.netuiSetOpen
local RECENT, BFRIENDS, LANG, PREF, COL_GREEN, HUD_ROWS = P__.RECENT, P__.BFRIENDS, P__.LANG, P__.PREF, P__.COL_GREEN, P__.HUD_ROWS
-- ---- 0.34 二次确认 CONSENT（原 main.lua 段；说明见那里的标题行）
-- 一张表管所有确认：key → { ver, zh = {...}, en = {...} }。同意过存 rules.txt consent_<key>=<ver>；文案改了把 ver +1 就会重新问。
-- PRIVACY.md 由 tools/gen_privacy.py 从这张表生成，弹窗和隐私说明逐字一致——改文案只改这里。
-- 用法：CONSENT.ask(key, fn)：同意过直接 fn，没同意翻到确认页，点"同意并继续"后 fn。
-- netuiCmd 里的 CONSENT.gate(cmd, extra, replay)：开房 / 加入 / AI 房等真人按当前方式查 play + 方式那个键。
local CONSENT = { pending = nil, PAGE = "consent" }
-- X1 给文件末尾的 ST.ext 用：T / netuiCmd / NETUI / 颜色都是这一段的 local，末尾那块看不见（11-12 冒烟：扩展页 T 为 nil）
local EXTCTX = { T = T, netuiCmd = netuiCmd, netuiFlash = netuiFlash, NETUI = NETUI, COL = { label = COL_LABEL, orange = COL_ORANGE, green = COL_GREEN, white = COL_WHITE } }

-- 主机开了 UPnP：显示联机程序给的结果（lobby.txt 的 upnp=，文案是联机程序按语言给的，这里不另拼）。
-- 正在请求橙、已转发绿、失败红；太长折成两行（先在句号处分开，让"请手动转发"单独一行；每行再长就截断），说明行不占光标。
-- 宽度按半角算（中文 2），鼠标面板一行大约放 46 个半角。
-- 这是基底功能，F4b 误搬进 game_ranked.lua、11-13 又跟着进了排位扩展包 → 排位包停用时房间里开面板每帧报 nil，搬回基底
NETUI.UPNP_W = 44
function NETUI.upnpInfo(lb, items)
    local s = lb.upnp or ""
    if lb.role ~= "host" or lb.upnpon ~= "1" or s == "" then return end
    local col = (s:find("失败", 1, true) or s:find("failed", 1, true)) and COL_RED
             or (s:find("正在", 1, true) or s:find("asking", 1, true)) and COL_ORANGE or COL_GREEN
    local w = NETUI.UPNP_W
    -- 折成最多 max 行：在逗号 / 空格处折，都没有就硬切；最后一行还放不下就截断
    local function wrap(t, max)
        while t ~= "" and max > 0 do
            local n, brk = upnpFit(t, w)
            if n >= #t then items[#items + 1] = { label = t, col = col }; return end
            if max == 1 then items[#items + 1] = { label = upnpClip(t, w), col = col }; return end
            local cut = brk or n
            items[#items + 1] = { label = (t:sub(1, cut):gsub("%s+$", "")), col = col }
            t, max = t:sub(cut + 1):gsub("^%s+", ""), max - 1
        end
    end
    -- 有句号就在句号处分（失败时第二句是"请手动转发"，单独一行）：前一句最多两行、后一句一行；没有句号就整句最多两行
    local p = s:find("。", 1, true) or s:find(". ", 1, true)
    if p then
        local cut = s:sub(p, p) == "." and p or p + 2
        wrap(s:sub(1, cut), 2)
        wrap((s:sub(cut + 1):gsub("^%s+", "")), 1)
    else
        wrap(s, 2)
    end
end
CONSENT.TEXT = {
    play = { ver = 1,
        zh = { "和对手联机时，会把你的位置、出招、血量 / 杀气、装备外观、快捷语发给对手，每个包带本机随机生成的安装号（net\\uid.txt，只用来拉黑 / 记最近一起玩过，不是任何平台账号）；", "接受房主的房间规则和数值表（只在这一局生效、不保存）；", "本机记一条\"最近一起玩过\"（只在你电脑上，30 天后自动删）。" },
        en = { "While playing online, your position, moves, health / energy, outfit and quick phrases are sent to the opponent, each packet tagged with a random install id generated on this PC (net\\uid.txt; only for blocking / recent players, not a platform account);", "the host's room rules and stat table apply for this match only (not saved);", "a local 'recently played with' entry is kept on your PC only (auto-deleted after 30 days)." } },
    lan = { ver = 1,
        zh = { "局域网方式会向同一局域网广播你的昵称、房间名和地图。" },
        en = { "LAN mode broadcasts your name, room name and map to the local network." } },
    server = { ver = 2,
        zh = { "连上后，模组会把你的昵称、安装号哈希、房间名和地图登记到这台服务器；它还能看到你的 IP 地址。服务器只负责介绍双方直连，对局数据不经过它；房主开了\"允许观战\"时，观战流经它转发。",
               "服务端程序是开源的，任何人都能架设。这台服务器由谁运营、怎样处理这些数据、是否安全，模组无法验证，也不对此负责。",
               "请只连接你知道来源、信得过的服务器。换了地址会再问一次。点\"同意并继续\"即表示你已了解并自行承担连接这台服务器的风险。" },
        en = { "Once connected, the mod registers your name, install-id hash, room name and map on this server; it can also see your IP address. The server only introduces both sides for a direct connection; match traffic does not pass through it. If the host allows spectators, the spectator stream is relayed by it.",
               "The server software is open source and anyone can run one. The mod cannot verify who runs this server, how it handles this data or whether it is safe, and takes no responsibility for it.",
               "Only connect to servers whose origin you know and trust. You will be asked again if the address changes. By choosing Agree you confirm that you understand and accept the risk of connecting to this server." } },
    -- mp（多人房：房里所有人都能看到你的 IP）、spec（观众收到你的对局数据）归各自的玩法 mod，经 U.addConsent 登记
    -- F4c-2：bridge_match / bridge_friends（对局走外部服务 / 显示外部服务好友）的文案由提供桥接 DLL 的扩展包经 API.consent.registerBase 登记（ext\桥接平台\init.lua），基底不写任何具体服务
    cfg_fetch = { ver = 1,
        zh = { "从大厅服务器下载一份数值表（标准数值基准 + 武器平衡，只有数字，不含代码）；", "保存在本机 net\\srvcfg.txt，以后开局按它算。" },
        en = { "Downloads a stat table (standard stats + weapon balance; numbers only, no code) from the lobby server;", "it is saved locally as net\\srvcfg.txt and used in later matches." } },
    upnp = { ver = 1,
        zh = { "UPnP 会在你的路由器上开一条端口映射（UDP，联机程序的端口），关掉时撤销。" },
        en = { "UPnP opens a port mapping (UDP, the helper's port) on your router; it is removed when you turn it off." } },
    -- 12-21 在线模式（标题栏开关）：没在房间里时，同一张图、离得近、也开着的玩家互相看得到（只显示）
    -- 大厅服务器只介绍、玩家之间直连；ver 改了会再问一次
    online = { ver = 3,
        zh = { "开着「附近」时，模组每秒约 1 次把你所在的地图和大概位置发给你填的大厅服务器；服务器只把同一张图、离你近、也开着「附近」的几位玩家互相介绍（给彼此的地址），不转发你的数据，不存盘，几秒没收到就忘。",
               "之后你的昵称、位置、朝向、当前动作、外观（皮肤 / 武器）、邀请和快捷短语（只传编号）每秒约 5 次直接发给这几位玩家（在房间里时只每秒 1 次、标\"房间中\"），他们的也直接发给你。直连时附近的玩家能看到你的 IP 地址。",
               "直连打洞不通时改走桥接：要是对方不是你的桥接好友，服务器会把你的桥接平台账号转给这一位一次（服务器不记），他能看到你的账号；桥接也不通就互相看不到。",
               "开了「隐藏我的 IP」时不和服务器说话、不和任何人直连，只能经桥接看到你的桥接好友（对方也只能这样看到你；要先在系统设置里打开显示桥接好友）。",
               "只显示、不能互相攻击，也不会改你的存档；邀请要你点\"加入\"才会进房。随时在标题栏关掉；换了服务器地址会再问一次。" },
        en = { "While Nearby is on, the mod sends your map and rough position to the lobby server you set about once a second; the server only introduces a few nearby players on the same map who also have Nearby on to each other (giving each other's address). It does not relay your data, stores nothing and forgets you after a few seconds.",
               "Your name, position, facing, current move, look (outfit / weapons), invites and quick phrases (numbers only) then go directly to those players about 5 times a second (once a second inside a room, marked 'in a room'), and theirs come directly to you. With a direct connection, nearby players can see your IP address.",
               "If a direct connection cannot be made, the bridge is used instead: if that player is not your bridge friend, the server passes your bridge account to that one player once (the server keeps nothing), so they can see your account. If the bridge fails too, you do not see each other.",
               "With 'Hide my IP' on you do not talk to the server or connect to anyone directly: you can only see your bridge friends over the bridge (and they only see you that way; showing bridge friends must be on in system settings).",
               "Display only: nobody can attack anyone and your save is not changed; you only enter a room if you choose Join. Turn it off any time from the title bar; you are asked again if the server address changes." } },
}
CONSENT.MODE_KEY = { lan = "lan", server = "server", bridge = "bridge_match" }     -- F4b：注册进来的方式（排位）经 U.addMode 加
-- 隐私说明的固定部分（PRIVACY.md 的头 / 尾也从这里生成，改文字只改这里）。不写任何指向特定人 / 特定服务器的描述（没有"作者""默认那台""所在地"），只写通用事实
CONSENT.PRIVACY_PLACE = { "", "" }     -- 以前放服务器所在地；现在不写，占位保留给 gen_privacy.py
CONSENT.PRIVACY_HEAD = {
    zh = { "这个模组是单人游戏的第三方联机 MOD。你没同意过下面任何一项时，它不会发出任何带你标识的数据（唯一的例外是末尾说的\"联机是否可用\"查询，不带标识）。",
           "下面每一项第一次用到时都会在游戏里问你一次；同意记在你电脑上的 net\\rules.txt，文案改了会再问。",
           "大厅服务器就是你在系统设置里填的那台（服务端程序开源，任何人都能架设）；本模组附带的服务端程序不保存任何外部联机服务的账号标识，日志里的地址只留前两段。" },
    en = { "This is a third-party online mod for a single-player game. Until you agree to one of the items below it sends nothing that identifies you (the only exception is the identifier-free availability query described at the end).",
           "Each item below is asked once in-game the first time it is needed; your answer is stored in net\\rules.txt on your PC and asked again if the text changes.",
           "The lobby server is whichever address is set in system settings (the server software is open source; anyone can run one); the bundled server software stores no external-service account identifiers and logs only the first two octets of addresses." } }
CONSENT.PRIVACY_TAIL = {
    zh = { "本机留存：net\\history.txt（最近一起玩过的人，30 天）、net\\blacklist.txt（黑名单，只存哈希）、net\\netcfg.txt（最近连过的地址）、net\\*.log。",
           "面板\"最近一起玩过的人\"页有\"清除本地联机记录\"；黑名单在\"拉黑 / 黑名单\"页逐条解除；删 net\\ 目录 = 全部清空。",
           "没有游戏内举报；作弊 / 骚扰请联系你所用那台服务器的管理员。",     -- 11-13：排行榜那半挪到排位扩展包的插件页 / 它自己的 PRIVACY.md
           "安全模式（系统设置）一键只留局域网 / 本地 AI，不连任何服务器、不碰任何外部联机服务。",
           "本模组是玩家自制的非商业项目：开源，不收费、不接受付费服务，不含游戏本体的任何资产，不修改游戏付费内容、不绕过任何保护机制。它不是游戏开发商或任何平台方的产品，与它们无关。开发商或权利人提出要求时，作者会配合下架或修改。" },
    en = { "Kept on this PC: net\\history.txt (recently played with, 30 days), net\\blacklist.txt (hashes only), net\\netcfg.txt (recent addresses), net\\*.log.",
           "Clear history from the 'Recently played with' page; unblock from the 'Block / blacklist' page; deleting the net\\ folder clears everything.",
           "There is no in-game reporting; contact the admin of the server you use about cheating / harassment.",
           "Safe mode (system settings) keeps only LAN / local AI, connects to no server and never touches any external online service.",
           "This mod is a non-commercial, fan-made project: open source, free of charge, no paid services, contains no game assets, does not alter paid content or bypass any protection. It is not a product of the game developer or any platform holder and is unaffiliated with them. If the developer or a rights holder asks, the author will take it down or change it." } }
CONSENT.PRIVACY_ORDER = { "play", "lan", "server", "online", "cfg_fetch", "upnp" }     -- F4b：排位的键由 U.addMode 插在 server 后面
CONSENT.PRIVACY_TITLE = { play = { "联机对局", "Playing online" }, lan = { "局域网", "LAN" }, server = { "服务器大厅", "Lobby server" },
                          cfg_fetch = { "获取服务器数值表", "Fetch the server table" }, upnp = { "UPnP", "UPnP" }, online = { "附近（显示附近的玩家）", "Nearby players" } }
-- 面板"隐私说明"页：头 + 每项标题 + 文案 + 尾（每项是否已同意也标出来）
-- 0.34 冒烟（11-12）：整页 60 多行超过鼠标面板的行数上限（后面的行连"撤回 / 返回"都画不出来），改成分页：第 1 页总说明、每项一页、最后一页本机留存 + 撤回
function CONSENT.privacyPages()
    local Z = LANG.zh
    local pages, cur = {}, nil
    local function newPage(title) cur = { title = title, lines = {} }; pages[#pages + 1] = cur end
    local function add(l, indent, col) CONSENT.wrap(cur.lines, l, indent, col) end
    newPage(T("总说明", "OVERVIEW"))
    for _, l in ipairs(Z and CONSENT.PRIVACY_HEAD.zh or CONSENT.PRIVACY_HEAD.en) do add((l:gsub("{SERVER_PLACE}", T(CONSENT.PRIVACY_PLACE[1], CONSENT.PRIVACY_PLACE[2])))) end
    for _, k in ipairs(CONSENT.PRIVACY_ORDER) do
        local tx, tt = CONSENT.TEXT[k], CONSENT.PRIVACY_TITLE[k]
        if tx and not tx.ext then     -- 11-13：扩展包的同意项只在它的插件页
            newPage(T(tt[1], tt[2]))
            cur.lines[#cur.lines + 1] = { label = "■ " .. T(tt[1], tt[2]) .. (CONSENT.has(k) and T("（已同意）", " (agreed)") or T("（未同意）", " (not yet)")), col = COL_LABEL }
            for _, l in ipairs(Z and tx.zh or tx.en) do add(l, "  ") end
        end
    end
    -- 11-14：装着的玩法 mod 登记的项也列在这里（只读；同意 / 撤回在"已装的玩法"它那一栏）。扩展包（插件）的项只在它的插件页，基底页不写任何平台名
    local owned = {}
    for k, tx in pairs(CONSENT.TEXT) do if tx.ext and tx.mod then owned[#owned + 1] = k end end
    table.sort(owned)
    for _, k in ipairs(owned) do
        local tx, tt = CONSENT.TEXT[k], CONSENT.PRIVACY_TITLE[k] or { k, k }
        newPage(T(tt[1], tt[2] or tt[1]))
        cur.lines[#cur.lines + 1] = { label = "■ " .. T(tt[1], tt[2] or tt[1]) .. string.format(T("（来自 %s）", " (from %s)"), tostring(tx.ext))
                                          .. (CONSENT.has(k) and T("（已同意）", " (agreed)") or T("（未同意）", " (not yet)")), col = COL_LABEL }
        for _, l in ipairs(Z and tx.zh or tx.en) do add(l, "  ") end
    end
    newPage(T("本机留存 / 撤回", "LOCAL DATA / WITHDRAW"))
    -- 0.35 冒烟（11-12）：尾段全放一页超过面板行数（"撤回全部同意"画不出来）→ 最后一段（非商业声明）单独一页，撤回按钮跟在它后面
    local tail = Z and CONSENT.PRIVACY_TAIL.zh or CONSENT.PRIVACY_TAIL.en
    for i, l in ipairs(tail) do
        if i == #tail and i > 1 then newPage(T("声明 / 撤回", "NOTICE / WITHDRAW")) end
        add(l)
    end
    return pages
end
function CONSENT.privacyItems(lb, items, page)
    local pages = CONSENT.privacyPages()
    local pg = math.min(math.max(1, NETUI.privPg or 1), #pages)
    NETUI.privPg, NETUI.privPages = pg, #pages
    items[#items + 1] = { label = string.format(T("第 %d / %d 页 · %s", "PAGE %d / %d · %s"), pg, #pages, pages[pg].title), col = COL_LABEL }
    for _, it in ipairs(pages[pg].lines) do items[#items + 1] = it end
    if pg < #pages then
        items[#items + 1] = { label = T("下一页", "NEXT PAGE"), nav = "next", act = function() NETUI.privPg = pg + 1; NETUI.sel = 1 end }
    end
    if pg > 1 then
        items[#items + 1] = { label = T("上一页", "PREVIOUS PAGE"), nav = "prev", act = function() NETUI.privPg = pg - 1; NETUI.sel = 1 end }
    end
    if pg == #pages then
        items[#items + 1] = { label = T("撤回全部同意（下次用到时会再问）", "WITHDRAW ALL CONSENT (ASKED AGAIN NEXT TIME)"),
                              act = function() CONSENT.revokeAll(); netuiFlash(T("已撤回", "WITHDRAWN")) end }
    end
    items[#items + 1] = { label = T("返回", "BACK"), nav = "back", act = function() NETUI.privPg = 1; page("settings")() end }
end

-- 0.34：服务器大厅 / 排位的同意绑定当时填的那台服务器地址——换了地址就是另一台，要再问一次
CONSENT.PER_SERVER = { server = true, online = true }     -- F4b：排位的键由 U.addMode 加
CONSENT.WITH_MP = {}     -- 玩法 mod 的同意项里标了 withMp 的（U.addConsent）：开 / 进多人房时和 mp 一起问
function CONSENT.serverAddr()
    local lb = netuiRead(now()) or {}
    return ((lb.srv or ""):gsub("^%s+", ""):gsub("%s+$", "")):lower()
end
-- F4c-2：提供桥接 DLL 的扩展包登记基底里这两个固定键的文案（fornet_ext 的 API.consent.registerBase 调）。
-- 11-13 拆干净：也认 manifest 里 consent=@<键> 声明归这个包的键（CONSENT.EXT_OWN，fornet_ext 扫包时填）。
-- 扩展包登记的项（TEXT[key].ext = 包名）**不进基底的隐私说明页、不用基底的确认页**：要问时跳到那个包的插件页（ext:<包名>），文案和同意按钮只在那里
CONSENT.BASE_KEYS = { bridge_match = true, bridge_friends = true }
CONSENT.EXT_OWN = {}
function CONSENT.registerBase(key, d, who)
    if not CONSENT.BASE_KEYS[key] and CONSENT.EXT_OWN[key] ~= who then error("registerBase：只能登记 bridge_match / bridge_friends 或 manifest 里 consent=@ 声明的键", 2) end
    local zh, en = d.zh, d.en
    if type(zh) == "string" then zh = { zh } end
    if type(en) == "string" then en = { en } end
    if type(zh) ~= "table" or #zh == 0 then error("registerBase：要有 zh 文案", 2) end
    CONSENT.TEXT[key] = { ver = tonumber(d.ver) or 1, zh = zh, en = (type(en) == "table" and #en > 0) and en or zh, ext = who }
    CONSENT.PRIVACY_TITLE[key] = { d.title or key, d.titleEn or d.title or key }
    if d.perServer then CONSENT.PER_SERVER[key] = true end
end
-- 这个键归哪个扩展包（nil = 基底自己的）
function CONSENT.owner(key) local t = CONSENT.TEXT[key]; return t and t.ext or nil end
function CONSENT.revoke(key) PREF.set("consent_" .. key, nil); PREF.set("consent_" .. key .. "_addr", nil) end
-- 11-15 内测包（打包脚本放 <模组目录>\beta_defaults.txt，仓库 / 公开版没有这个文件）：每一项默认同意。
-- 每项第一次查到时同意一次并记 consent_<键>_auto=<ver>：撤回过的不再自动同意；文案改了（ver +1）再自动同意一次。
-- 按服务器的项（服务器大厅 / 排位）绑定包里预填的那台（server=）；玩家改填别的服务器照常问。
function CONSENT.beta()
    if CONSENT.BETA == nil then
        local kv = fileReadKV and fileReadKV(ROOT .. "/beta_defaults.txt")
        CONSENT.BETA = type(kv) == "table" and { server = ((kv.server or ""):gsub("%s+", "")):lower(), seen = {} } or false
        if CONSENT.BETA then out("内测包：同意项默认同意（beta_defaults.txt，预填服务器 %s）", CONSENT.BETA.server) end
    end
    return CONSENT.BETA
end
-- 启动后 / 打开面板时把已登记的项都过一遍：联机程序也查 rules.txt（Consent.Has，2 秒才重读一次），要在它发房间列表 / 开房之前就写好
function CONSENT.betaSweep() if CONSENT.beta() then for k in pairs(CONSENT.TEXT) do CONSENT.has(k) end end end
function CONSENT.has(key)
    local t = CONSENT.TEXT[key]
    if not t then return true end
    local b = CONSENT.beta()
    if b and b.seen[key] ~= t.ver then     -- seen：本次启动看过的项不再读盘
        b.seen[key] = t.ver
        if tonumber(PREF.get("consent_" .. key .. "_auto") or "") ~= t.ver then
            PREF.set("consent_" .. key .. "_auto", t.ver)
            PREF.set("consent_" .. key, t.ver)
            if CONSENT.PER_SERVER[key] then PREF.set("consent_" .. key .. "_addr", b.server ~= "" and b.server or "*") end
            out("内测包：默认同意 %s", key)
        end
    end
    -- F4c-2：0.34 记的是 consent_steam_match / consent_steam_friends；同一件事换了键名，照认并改写成新键（不重复问）
    if key:sub(1, 7) == "bridge_" and PREF.get("consent_" .. key) == nil and PREF.get("consent_steam_" .. key:sub(8)) ~= nil then PREF.set("consent_" .. key, t.ver) end
    if tonumber(PREF.get("consent_" .. key) or "") ~= t.ver then return false end
    if CONSENT.PER_SERVER[key] then
        local rec = PREF.get("consent_" .. key .. "_addr") or ""
        return rec == "*" or (rec ~= "" and rec == CONSENT.serverAddr())     -- "*" = grantAll（测试 / 安全模式重置）给的任意地址
    end
    return true
end
function CONSENT.grant(key)
    local t = CONSENT.TEXT[key]
    if not t then return end
    PREF.set("consent_" .. key, t.ver)
    if CONSENT.PER_SERVER[key] then PREF.set("consent_" .. key .. "_addr", CONSENT.serverAddr()) end
end
function CONSENT.grantAll() for k in pairs(CONSENT.TEXT) do CONSENT.grant(k); if CONSENT.PER_SERVER[k] then PREF.set("consent_" .. k .. "_addr", "*") end end end     -- 测试 / 安全模式重置用（地址绑定给 *）
function CONSENT.revokeAll()
    for k in pairs(CONSENT.TEXT) do PREF.set("consent_" .. k, nil); PREF.set("consent_" .. k .. "_addr", nil) end
    -- 0.34 评审：撤回同意时把靠这些同意开着的东西也关掉（不然富状态 / UPnP / 桥接平台房照旧）
    local lb = netuiRead(now()) or {}
    if lb.bridgefriends == "1" then netuiCmd("bridgefriends", "on=0\n") end
    -- "对局走桥接"三档不跟着关：没同意就不会用桥接（1 档只走直连，2 档开房时再问）
    netuiCmd("upnp", "on=0\n")
    if (lb.role or "none") ~= "none" then netuiCmd("stop", "") end
end

-- 同意过直接做；没同意翻到确认页（记下回来要做的事和原来的页）
function CONSENT.ask(key, fn)
    if CONSENT.has(key) then fn(); return true end
    local own = CONSENT.owner(key)
    local dest = (own and CONSENT.extRoute and (CONSENT.extHas == nil or CONSENT.extHas(own))) and ("ext:" .. own) or CONSENT.PAGE     -- 11-13：扩展包的项去它的插件页问（fornet_ext 装上后 extRoute = true）；L3：主人是玩法 mod（不在 ext\）的走基底确认页
    CONSENT.pending = { key = key, fn = fn, back = (NETUI.page ~= CONSENT.PAGE and NETUI.page ~= dest) and NETUI.page or "main" }
    NETUI.page, NETUI.sel = dest, 1
    return false
end
-- 插件页用：同意 / 取消待办（和基底确认页的两个按钮一样）
function CONSENT.agreePending()
    local pd = CONSENT.pending
    if not pd then return end
    local t = CONSENT.TEXT[pd.key]
    CONSENT.grant(pd.key)
    CONSENT.pending = nil
    NETUI.page, NETUI.sel = pd.back or "main", 1
    out("二次确认：同意 %s（文案版本 %d）", pd.key, t and t.ver or 0)
    if pd.fn then pd.fn() end
end
function CONSENT.cancelPending()
    local pd = CONSENT.pending
    if not pd then return end
    CONSENT.pending = nil
    NETUI.page, NETUI.sel = pd.back or "main", 1
    out("二次确认：取消 %s", pd.key)
end

-- netuiCmd 的闸门：host / join / airoom on=1 按方式查需要的键；都同意过返回 true
-- 12-22：数据只在局域网里（不经服务器、不走桥接）就不用问。加入 / 观战只认内网地址；公网 IP、域名、虚拟局域网的公网段照旧问。
-- 联机程序 Program.LanOnly 是同一套规则，改要两边一起改
function CONSENT.lanAddr(t)
    t = (t or ""):gsub("%s+", ""):lower()
    local v6 = t:match("^%[([%x:%%%w]+)%]")
    if not v6 and select(2, t:gsub(":", "")) > 1 then v6 = t end
    if v6 then return v6 == "::1" or v6:match("^fe[89ab]%x:") ~= nil or v6:match("^f[cd]%x%x:") ~= nil end
    local a, b, c, d = t:match("^(%d+)%.(%d+)%.(%d+)%.(%d+)$")
    if not a then a, b, c, d = t:match("^(%d+)%.(%d+)%.(%d+)%.(%d+):%d+$") end
    if not a then return false end
    a, b = tonumber(a), tonumber(b)
    return a == 10 or a == 127 or (a == 192 and b == 168) or (a == 172 and b >= 16 and b <= 31) or (a == 169 and b == 254)
end
function CONSENT.lanOnly(cmd, extra, lb)
    extra = extra or ""
    if cmd == "airoom" or cmd == "airoommode" then return (extra:match("mode=(%w+)") or lb.airoommode or "lan") == "lan" end
    if cmd == "host" and lb.mode == "ai" then return (lb.airoommode or "lan") == "lan" end
    if lb.mode ~= "lan" or extra:find("bridge=1", 1, true) then return false end
    if cmd == "host" then return lb.bridgeroom ~= "2" end
    return CONSENT.lanAddr(extra:match("target=([^\n]*)"))
end
function CONSENT.gate(cmd, extra, replay)
    local keys
    local isMp = cmd == "mphost" or cmd == "mpjoin"     -- 11-14：多人房另加 mp（房里所有人都能看到你的 IP）
    if cmd == "mphost" then cmd = "host" elseif cmd == "mpjoin" then cmd = "join" end     -- 0.35 mesh 多人房：开 / 进房和 1v1 一样要同意
    local lan = (cmd == "host" or cmd == "join" or cmd == "spectate" or cmd == "airoom" or cmd == "airoommode")
                and CONSENT.lanOnly(cmd, extra, netuiRead(now()) or {})
    if cmd == "mode" and not (extra or ""):find("mode=bridge", 1, true) then
        return true     -- 12-22 用户：看标签页不问。没同意时联机程序不向服务器发任何东西，局域网标签只听广播；开房 / 加入 / 开房间列表时再问
    elseif lan then keys = {}
    elseif cmd == "mode" then     -- 0.34 评审：切到服务器大厅 / 排位 / 局域网就会向服务器 / 局域网发查询，选标签时就问（本地 AI 不问）
        local m = (extra or ""):match("mode=(%w+)")
        if not m or m == "ai" then return true end
        keys = { "play", CONSENT.MODE_KEY[m] or m }
    elseif cmd == "airoommode" then     -- AI 等人房间换方式：按新方式问
        local m = (extra or ""):match("mode=(%w+)")
        if not m or (netuiRead(now()) or {}).airoom ~= "1" then return true end     -- 开关没开：只记下方式，打开时再问
        keys = { "play", CONSENT.MODE_KEY[m] or m }
    elseif cmd == "host" or cmd == "join" or cmd == "spectate" then
        local lb = netuiRead(now()) or {}
        if cmd == "spectate" then     -- 观战也发握手（uid / 昵称 / 地址），按 join 的规则问
            local mk = CONSENT.MODE_KEY[lb.mode or ""]
            if (extra or ""):find("target=bridge:", 1, true) then mk = "bridge_match" end
            keys = { "play", mk }
        elseif lb.mode == "ai" then     -- 本地 AI 不发数据；但 netcfg 里 airoom=1（AI 对战时同时开房等真人）会去登记房间，按等人房间的方式问
            if lb.airoom ~= "1" then return true end
            keys = { "play", CONSENT.MODE_KEY[lb.airoommode or "lan"] }
            if lb.upnpon == "1" then keys[#keys + 1] = "upnp" end     -- 0.34 冒烟：0.33 留下的 upnp=1 开房会直接改路由器，先问
        else
        local mk = CONSENT.MODE_KEY[lb.mode or ""]
        if cmd == "join" and (extra or ""):find("target=bridge:", 1, true) then mk = "bridge_match" end     -- "最近"页点平台好友：经桥接平台连
        keys = { "play", mk }
        if cmd == "join" and (extra or ""):find("\nbridge=1", 1, true) then keys[#keys + 1] = "bridge_match" end     -- 进桥接平台房
        if cmd == "host" and lb.bridgeroom == "2" then keys[#keys + 1] = "bridge_match" end                        -- 开桥接平台房
        if cmd == "host" and lb.upnpon == "1" then keys[#keys + 1] = "upnp" end                                 -- 0.34 冒烟：upnp=1 开房会改路由器，先问
        end
    elseif cmd == "airoom" and (extra or ""):find("on=1", 1, true) then
        local lb = netuiRead(now()) or {}
        keys = { "play", CONSENT.MODE_KEY[lb.airoommode or "lan"] }
    else return true end
    -- 11-19：没装 / 没启用多人模块时没人登记 mp 这条同意。以前照样把 "mp" 加进 keys，面板翻到一条没有文案的同意页
    -- （只写 "This needs your consent first (the text is missing)"），房开不出来也进不去。这里直接拦下并说清楚。
    if isMp and not CONSENT.TEXT.mp then
        netuiFlash(T("没装多人模块：只能开 / 加入旧版 1v1 房间", "NO MULTIPLAYER MODULE: CLASSIC 1V1 ROOMS ONLY"))
        return false
    end
    if isMp and not lan then
        keys[#keys + 1] = "mp"
        local extra = {}
        for k in pairs(CONSENT.WITH_MP) do if CONSENT.TEXT[k] then extra[#extra + 1] = k end end
        table.sort(extra)
        for _, k in ipairs(extra) do keys[#keys + 1] = k end
    end
    if not isMp and CONSENT.TEXT.spec and keys[2] ~= nil and (cmd == "host" or cmd == "join" or cmd == "spectate")
       and not ((netuiRead(now()) or {}).mode == "ai") then keys[#keys + 1] = "spec" end     -- 11-14：观战 mod 的项（观众收到你的对局数据）
    for _, k in ipairs(keys) do
        if k and not CONSENT.has(k) then return CONSENT.ask(k, replay) end
    end
    return true
end

-- 0.34 冒烟（11-12）：同意文案一句一行会把面板撑得比屏幕还宽（1080p 全屏都截两头），按 CONSENT.W 格折行（中文算 2 格，逗号 / 空格处折）
CONSENT.W = 56
function CONSENT.wrap(items, line, indent, col)
    local w = CONSENT.W - #(indent or "")
    local first = true
    while line ~= "" do
        local n, brk = upnpFit(line, w)
        local cut = (n >= #line) and #line or (brk or n)
        items[#items + 1] = { label = (first and (indent or "") or (indent or "") .. "  ") .. (line:sub(1, cut):gsub("%s+$", "")), col = col }
        line = (line:sub(cut + 1):gsub("^%s+", ""))
        first = false
    end
end
function CONSENT.items(lb, items, page)
    local pd = CONSENT.pending
    local t = pd and CONSENT.TEXT[pd.key]
    if not t then NETUI.page = "main"; return end
    if CONSENT.PER_SERVER[pd.key] then     -- 客户端自己告知：将连的是哪台（你填的地址），不是服务器说什么就是什么
        local addr = CONSENT.serverAddr()
        items[#items + 1] = { label = string.format(T("将连接的大厅服务器：%s（你在系统设置里填的）", "LOBBY SERVER TO CONNECT: %s (SET BY YOU IN SYSTEM SETTINGS)"), addr ~= "" and addr or T("未填", "NOT SET")), col = COL_ORANGE }
    end
    for _, line in ipairs(LANG.zh and t.zh or t.en) do CONSENT.wrap(items, line) end
    items[#items + 1] = { label = T("（同意后不再问；文案更新会再问一次。详见 PRIVACY.md）", "(ASKED ONCE; ASKED AGAIN IF THIS TEXT CHANGES. SEE PRIVACY.md)") }
    items[#items + 1] = { label = T("同意并继续", "AGREE AND CONTINUE"),
                          act = function()
                              CONSENT.grant(pd.key)
                              CONSENT.pending = nil
                              NETUI.page, NETUI.sel = pd.back or "main", 1
                              out("二次确认：同意 %s（文案版本 %d）", pd.key, t.ver)
                              if pd.fn then pd.fn() end
                          end }
    items[#items + 1] = { label = T("取消", "CANCEL"),
                          act = function() CONSENT.pending = nil; NETUI.page, NETUI.sel = pd.back or "main", 1; out("二次确认：取消 %s", pd.key) end }
end

-- 11-15 用户："这种多个平级的确认会导致界面放不下，要么多一层 title 各自显示"、"我同意协议和启用应该是一个意思"：
-- 插件页 / 玩法页只列条款标题，点进来这一页看全文（只看，不在这里同意 / 撤回）；启用 = 同意它的全部条款，停用 = 撤回（CONSENT.grantKeys / revokeKeys）
function CONSENT.title(k)
    local tt = CONSENT.PRIVACY_TITLE[k]
    return tt and T(tt[1], tt[2] or tt[1]) or k
end
function CONSENT.textItems(items, k, indent)
    local t = CONSENT.TEXT[k]
    if not t then return end
    if CONSENT.PER_SERVER[k] then
        local addr = CONSENT.serverAddr()
        items[#items + 1] = { label = (indent or "") .. string.format(T("将连接的大厅服务器：%s（你在系统设置里填的）", "LOBBY SERVER: %s (SET BY YOU IN SYSTEM SETTINGS)"), addr ~= "" and addr or T("未填", "NOT SET")), col = COL_ORANGE }
    end
    for _, line in ipairs(LANG.zh and t.zh or t.en) do CONSENT.wrap(items, line, indent) end
end
function CONSENT.showText(key, back)
    NETUI.ctext = { key = key, back = back or NETUI.page, sel = NETUI.sel }
    NETUI.page, NETUI.sel = "ctext", 1
end
function CONSENT.grantKeys(keys) for _, k in ipairs(keys) do CONSENT.grant(k) end end
function CONSENT.revokeKeys(keys)
    for _, k in ipairs(keys) do
        CONSENT.revoke(k)
        if k == "bridge_friends" and (netuiRead(now()) or {}).bridgefriends == "1" then netuiCmd("bridgefriends", "on=0\n") end     -- 靠这项开着的好友列表一起关
    end
end
-- 条款标题行（插件页 / 玩法详情页共用）：· 标题（已同意 / 未同意）… 点了看全文
function CONSENT.titleRows(items, keys)
    for _, k in ipairs(keys) do
        local has = CONSENT.has(k)
        items[#items + 1] = { label = "  · " .. CONSENT.title(k) .. (has and T("（已同意）", " (AGREED)") or T("（未同意）", " (NOT AGREED)")) .. "…",
                              act = function() CONSENT.showText(k) end }
    end
end
function CONSENT.textPage(lb, tn, items, page)
    local c = NETUI.ctext
    if not (c and CONSENT.TEXT[c.key]) then NETUI.page = "main"; return end
    items[#items + 1] = { label = "■ " .. CONSENT.title(c.key) .. (CONSENT.has(c.key) and T("（已同意）", " (AGREED)") or T("（未同意）", " (NOT AGREED)")), col = COL_LABEL }
    CONSENT.textItems(items, c.key)
    items[#items + 1] = { label = T("返回", "BACK"), act = function() NETUI.page, NETUI.sel, NETUI.ctext = c.back or "main", c.sel or 1, nil end }
end

-- 拉黑（举报 0.34 整个删了， / ——玩家有问题直接联系作者）。
-- 名单、标识、拒绝连入都在联机程序里（lobby/NetExtras.cs Blacklist，只存安装号 / 平台账号 ID哈希，不存 IP），面板只发命令：
-- block who=<第几个最近对手> / unblock i=<黑名单第几个>。lobby.txt：
-- opn / op<i> = <已拉黑 0/1>|<连接方式>|<几秒前>|<昵称>；bln / bl<i> = <连接方式>|<拉黑时间 unix>|<昵称>
local OPP = { who = 1, pg = 1, PER = 8 }
-- 0.34：联系作者的提示（举报没了）。文案和 PRIVACY.md 同一处来源，别写两份
OPP.CONTACT = { "遇到作弊 / 骚扰请联系你所用服务器的管理员（没有游戏内举报）", "FOR CHEATS / HARASSMENT, CONTACT THE ADMIN OF THE SERVER YOU USE (NO IN-GAME REPORTS)" }

function OPP.opp(lb, i)
    local b, mode, ago, nick = (lb["op" .. i] or ""):match("^([01])|([^|]*)|(%d+)|(.*)$")
    if not b then return nil end
    return { blocked = b == "1", mode = mode, ago = tonumber(ago) or 0, nick = nick ~= "" and nick or "?" }
end

local function blkAgo(sec)
    if sec < 60 then return T("刚才", "JUST NOW") end
    if sec < 3600 then return string.format(T("%d 分钟前", "%d MIN AGO"), math.floor(sec / 60)) end
    return string.format(T("%d 小时前", "%d H AGO"), math.floor(sec / 3600))
end

-- 系统设置页"感谢名单…"下面的入口
function OPP.entry(lb, items, page)
    items[#items + 1] = { label = T("拉黑 / 黑名单…", "BLOCK / BLACKLIST..."), act = page("opp") }
end

-- 最近的对手（最多 5 个）：选一个 → 拉黑
function OPP.oppItems(lb, items, page)
    local n = tonumber(lb.opn) or 0
    for i = 1, n do
        local o = OPP.opp(lb, i)
        if o then
            items[#items + 1] = { label = clipText(o.nick, 16) .. "  " .. netModeName(o.mode) .. "  " .. blkAgo(o.ago) .. (o.blocked and T("  [已拉黑]", "  [BLOCKED]") or ""),
                                  act = function() OPP.who = i; page("oppact")() end }
        end
    end
    if n == 0 then items[#items + 1] = { label = T("（还没有对手）", "(NO OPPONENT YET)") } end
    items[#items + 1] = { label = string.format(T("黑名单（%d）…", "BLACKLIST (%d)..."), tonumber(lb.bln) or 0), act = function() OPP.pg = 1; page("blist")() end }
    items[#items + 1] = { label = T(OPP.CONTACT[1], OPP.CONTACT[2]) }
    items[#items + 1] = { label = T("返回", "BACK"), act = page("settings") }
end

function OPP.actItems(lb, items, page)
    local o = OPP.opp(lb, OPP.who)
    if not o then page("opp")(); return end
    items[#items + 1] = { label = T("对手：", "OPPONENT: ") .. clipText(o.nick, 16) .. "（" .. netModeName(o.mode) .. "，" .. blkAgo(o.ago) .. "）" }
    if o.blocked then
        items[#items + 1] = { label = T("已在黑名单里（上一页的\"黑名单\"里可以解除）", "ALREADY BLOCKED (UNBLOCK IT IN THE BLACKLIST)") }
    else
        items[#items + 1] = { label = T("拉黑（以后不让他进我的房、不列他的房）", "BLOCK (REFUSE HIM, HIDE HIS ROOMS)"),
                              act = function() netuiCmd("block", "who=" .. OPP.who .. "\n"); netuiFlash(T("已拉黑", "BLOCKED")) end }
    end
    items[#items + 1] = { label = T("返回", "BACK"), act = page("opp") }
end

-- 系统设置 → 黑名单：点一行解除
function OPP.listItems(lb, items, page)
    local n = tonumber(lb.bln) or 0
    local shown = math.min(n, 40)
    local pages = math.max(1, math.ceil(shown / OPP.PER))
    OPP.pg = math.min(math.max(OPP.pg, 1), pages)
    if n == 0 then items[#items + 1] = { label = T("（黑名单是空的）", "(THE BLACKLIST IS EMPTY)") } end
    for i = (OPP.pg - 1) * OPP.PER + 1, math.min(OPP.pg * OPP.PER, shown) do
        local mode, at, nick = (lb["bl" .. i] or ""):match("^([^|]*)|(%d+)|(.*)$")
        if mode then
            items[#items + 1] = { label = T("解除：", "UNBLOCK: ") .. clipText(nick, 16) .. "  " .. netModeName(mode) .. "  " .. os.date("%m-%d", tonumber(at) or 0),
                                  act = function() netuiCmd("unblock", "i=" .. i .. "\n"); netuiFlash(T("已解除", "UNBLOCKED")) end }
        end
    end
    if OPP.pg < pages then items[#items + 1] = { label = T("下一页", "NEXT PAGE"), nav = "next", act = function() OPP.pg = OPP.pg + 1; NETUI.sel = 1 end } end
    if OPP.pg > 1 then items[#items + 1] = { label = T("上一页", "PREVIOUS PAGE"), nav = "prev", act = function() OPP.pg = OPP.pg - 1; NETUI.sel = 1 end } end
    items[#items + 1] = { label = T("返回", "BACK"), act = page("opp") }
end



-- ============================================================ F3b-5：面板内容拼装的骨架（原 main.lua netuiStatus / netuiRows / netuiItems / NETUI.step / setMode）
-- 页按名字注册：U.page(name, items, title, head)。items(lb, tn, items, page, mode) 往 items 里加行，返回 false = 交给默认内容；
-- title = { zh, en } 页名；head(lb, tn) → 页名, 标题行, 视图附加字段（翻页栏用）。U.pagePrefixReg 按前缀注册（扩展页 ext / ext:*）。
-- 默认内容（主页 / 房间列表 / 系统设置 / 房间设置）由适配层 U.defaultItems(lb, tn, items, page, mode, settingsBtns) 给。
-- 状态行：U.statusPre 前置钩子列表（返回文字就盖过其他状态）；U.pingMs 往返毫秒。每次拼装前跑 U.pollHooks（扩展包轮询）。
U.pages, U.pagePrefix, U.statusPre, U.pollHooks = {}, {}, {}, {}
-- F4b：连接方式注册。d = { key, zh, en, after（标签插在哪个方式之后，默认末尾）, tab = { zh, en }（鼠标面板标签文字，默认同名字）, viaServer（底下走服务器大厅那一套）,
-- noRooms = { zh, en }（房间列表空时的话）, hostLabel = { zh, en }（开房按钮）, rows = fn(lb, items, page, inRoom)（主页上这个方式自己的行）, noAiRoom（不能当 AI 等人房间）,
-- inRoom = fn(lb)（房间里 lobby 的 mode 不是它时，怎么认出这间房是它的，比如排位的 rk=1）,
-- consent = { key, text = { ver, zh, en }, title = { zh, en }, perServer, after }（同意键：切到这个方式 / 开房 / 加入都要先同意；文案进隐私说明页，排在 after 之后） }
U.GUI_TAB, U.MODE_HOST_LABEL, U.MODE_ROWS, U.MODE_NO_AIROOM, U.MODE_INROOM = GUI_TAB, MODE_HOST_LABEL, MODE_ROWS, MODE_NO_AIROOM, MODE_INROOM
U.svc = NETUI.svc     -- F4c-2：文案里的 {SVC} → 桥接服务显示名
-- 房间里（连着 / 开着房）这间房算不算某个注册方式的：lobby 的 mode 等于它，或它自己的 inRoom(lb) 说是（排位房间 lobby 的 mode 可能是 server，靠 rk=1 认）
function U.modeRowsInRoom(lb, items, page)
    for key, fn in pairs(MODE_ROWS) do
        local chk = MODE_INROOM[key]
        if lb.mode == key or (chk and chk(lb)) then fn(lb, items, page, true) end
    end
end
U.GUI_ROWS = GUI_ROWS     -- 鼠标面板一页几行（测试用）
function U.addMode(d)
    MODE_NAME[d.key] = { d.zh, d.en }
    GUI_TAB[d.key] = d.tab or { d.zh, d.en }
    if d.viaServer then VIA_SERVER[d.key] = true end
    if d.noRooms then NOROOMS[d.key] = d.noRooms end
    if d.hostLabel then MODE_HOST_LABEL[d.key] = d.hostLabel end
    if d.rows then MODE_ROWS[d.key] = d.rows end
    if d.inRoom then MODE_INROOM[d.key] = d.inRoom end
    if d.noAiRoom then MODE_NO_AIROOM[d.key] = true end
    local tabs, at = NETUI.TABS, #NETUI.TABS + 1
    for _, m in ipairs(tabs) do if m == d.key then return end end     -- 重复注册不加第二次
    for i, m in ipairs(tabs) do if m == d.after then at = i + 1 end end
    table.insert(tabs, at, d.key)
    local c = d.consent
    if c then
        CONSENT.MODE_KEY[d.key] = c.key
        if c.text then
            CONSENT.TEXT[c.key] = c.text
            if c.owner then c.text.ext = c.owner end     -- 11-13：归扩展包（排位）——不进基底隐私说明，问的时候去 ext:<owner> 插件页
            if c.owner and c.mod then c.text.mod = true end     -- 11-14：排位现在是玩法 mod：隐私说明页也列
        end
        if c.title then CONSENT.PRIVACY_TITLE[c.key] = c.title end
        if c.perServer then CONSENT.PER_SERVER[c.key] = true end
        if c.owner then return end
        local o, pos = CONSENT.PRIVACY_ORDER, #CONSENT.PRIVACY_ORDER + 1
        for i, k in ipairs(o) do if k == (c.after or "server") then pos = i + 1 end end
        table.insert(o, pos, c.key)
    end
end
-- 11-14：玩法 mod 登记自己的同意项（不是连接方式的那种：多人 mp、观战 spec）。d = { key, title = {zh, en}, text = {ver, zh, en}, perServer }；
-- owner = mod 名（manifest 里也要写 consent=@<key>，"已装的玩法"页按它列）。归 mod 的项不进基底 PRIVACY.md，问的时候走确认页
function U.addConsent(d, owner)
    if type(d) ~= "table" or type(d.key) ~= "string" or type(d.text) ~= "table" then error("addConsent：要 { key, title, text = { ver, zh, en } }", 2) end
    d.text.ext = owner or d.owner or "?"
    d.text.mod = true     -- 玩法 mod 的项（隐私说明页也列）；插件的项没有这个标记
    if d.withMp then CONSENT.WITH_MP[d.key] = true end     -- 往多人房上加的玩法 mod：开 / 进多人房时和 mp 一起问
    CONSENT.TEXT[d.key] = d.text
    if d.title then CONSENT.PRIVACY_TITLE[d.key] = d.title end
    if d.perServer then CONSENT.PER_SERVER[d.key] = true end
end
-- 玩法 mod 查 / 问自己的同意项（按当前服务器地址算，同 CONSENT.has / CONSENT.ask）：同意绑的是别的服务器时插件发包会被拒，页面要能看出来
function U.consentHas(key) return CONSENT.has(key) end
function U.consentAsk(key, fn) return CONSENT.ask(key, fn) end
-- 玩法 mod 往多人房加的玩法：房间列表里的玩法标签（tg.m = 玩法名）。没登记的显示成 [其他玩法]（11-24 以前兜成 [淘汰]）
U.ROOM_TAG = {}
function U.addRoomTag(m, zh, en)
    if type(m) ~= "string" or not m:match("^[%a_]+$") or type(zh) ~= "string" then return false end
    U.ROOM_TAG[m] = { zh, en or zh }
    return true
end
function U.page(name, items, title, head) U.pages[name] = { items = items, title = title, head = head } end
function U.pagePrefixReg(prefix, items, title, head) U.pagePrefix[prefix] = { items = items, title = title, head = head } end
local function pageReg(p)
    local r = U.pages[p]
    if r then return r end
    for pre, rr in pairs(U.pagePrefix) do if p:sub(1, #pre) == pre then return rr end end
    return nil
end
-- 核心自己的页
U.page("consent", function(lb, tn, items, page) CONSENT.items(lb, items, page) end)            -- 0.34 二次确认页
U.page("recent", function(lb, tn, items, page) RECENT.items(lb, items, page) end)              -- 0.34 最近一起玩过的人
U.page("bfriends", function(lb, tn, items, page) BFRIENDS.items(lb, items, page) end)          -- 桥接好友
U.page("privacy", function(lb, tn, items, page) CONSENT.privacyItems(lb, items, page) end)     -- 0.34 隐私说明
U.page("opp", function(lb, tn, items, page) OPP.oppItems(lb, items, page) end)                 -- 拉黑
U.page("oppact", function(lb, tn, items, page) OPP.actItems(lb, items, page) end)
U.page("blist", function(lb, tn, items, page) OPP.listItems(lb, items, page) end)
U.page("ctext", CONSENT.textPage, { "联机 · 条款全文", "ONLINE · TERMS" })     -- 11-15 条款全文（插件页 / 玩法页点标题进来）

local function netuiItems(lb, tn)
    local items = {}
    if not lobbyAlive(lb) then
        if not netuiStarting() then
            items[#items + 1] = { label = T("重新启动联机程序", "RESTART THE ONLINE HELPER"),
                                  act = function()     -- 手动重试要真的再试一次 DLL（以前 dllOff 一旦置上，按多少次都只往死路上撞）
                                      NETUI.tries, NETUI.dllTries, NETUI.dllOff = 0, 0, nil
                                      netuiLaunch() end }
            -- 说明行：讲真正该怎么办。发布包没有 <退路 exe>（联机程序是游戏里的 fornet_lobby.dll），
            -- 只有 exe 真在时才叫人手动打开它
            local exe = io.open((ROOT .. "/" .. LOBBY_EXE):gsub("/", "\\"), "rb")
            if exe then exe:close() end
            local md = "Mods\\" .. (tostring(ROOT):match("([^/\\]+)[/\\]*$") or "?")     -- F5：模组目录名不写死
            local why = NETUI.launchWhy
            local hint
            if exe then hint = T("（还不行：手动打开 " .. md .. "\\" .. LOBBY_EXE .. "）", "(STILL NOT: OPEN " .. md .. "\\" .. LOBBY_EXE .. ")")
            elseif why == "appcontrol" then hint = T("（Windows 拦的：关掉“智能应用控制”后重启游戏）", "(BLOCKED BY WINDOWS: TURN OFF SMART APP CONTROL, THEN RESTART)")
            elseif why == "missing" then hint = T("（从压缩包重新解压 fornet_lobby.dll，杀软里放行）", "(RE-EXTRACT fornet_lobby.dll AND ALLOW IT IN YOUR ANTIVIRUS)")
            elseif why == "noloadlib" then hint = T("（换能载 DLL 的 UE4SS 版本）", "(USE A UE4SS BUILD THAT CAN LOAD DLLS)")
            elseif why == "silent" then hint = T("（原因看 " .. md .. "\\net\\lobby_errors.log；重启游戏再试）", "(SEE " .. md .. "\\net\\lobby_errors.log; RESTART AND RETRY)")
            else hint = T("（重启游戏；详情看 logs\\<日期>\\mp_probe.log）", "(RESTART THE GAME; DETAILS IN logs\\<date>\\mp_probe.log)") end
            items[#items + 1] = { label = hint, col = (why == "appcontrol") and COL_RED or nil }
        end
        return items
    end
    local mode = netuiMode(lb, tn)
    local function page(p) return function() NETUI.page = p; NETUI.sel = 1 end end
    -- 每页底下：通用对局规则…（原"房间设置…"，11-18 用户改名）在 系统设置… 上面
    local function settingsBtns()
        local rc = NETUI.roomChanged and NETUI.roomChanged(lb)       -- 有和默认（排位规则）不同的 → 金色
        items[#items + 1] = { label = T("通用对局规则…", "GENERAL MATCH RULES..."), act = page("room"), changed = rc or nil }
        items[#items + 1] = { label = T("系统设置…", "SYSTEM SETTINGS..."), act = page("settings") }
    end
    for _, h in ipairs(U.pollHooks) do pcall(h, lb) end     -- 原来只在没被前面的页截走时跑（X1 ST.ext.poll）；现在每次都跑
    local r = pageReg(NETUI.page)
    if r and r.items(lb, tn, items, page, mode) ~= false then return items end
    if U.defaultItems then     -- 默认内容可以返回另一份 items（原 netuiItems 里"联机了就回主页"那条是 return netuiItems(lb, tn)）
        local r2 = U.defaultItems(lb, tn, items, page, mode, settingsBtns)
        if type(r2) == "table" then return r2 end
    end
    return items
end

-- 状态行：文字 + 颜色
local function netuiStatus(lb, tn)
    for _, h in ipairs(U.statusPre) do local t, c = h(lb, tn); if t then return t, c end end     -- F3b-5：前置钩子（Phantom Pact 共存等，适配层注册；返回文字就盖过其他状态）
    if not lobbyAlive(lb) then
        if netuiStarting() then
            return T("正在启动联机程序…", "STARTING THE ONLINE HELPER..."), COL_ORANGE
        end
        if NETUI.launchErr then
            return T("联机程序启动失败：", "HELPER FAILED: ") .. clipText(NETUI.launchErr, 24), COL_RED
        end
        return T("联机程序没响应", "THE ONLINE HELPER IS NOT RESPONDING"), COL_RED
    end
    local b = NETUI.busy
    if b then return T(b.zh, b.en) .. ({ ".", "..", "..." })[math.floor(tn * 3) % 3 + 1], COL_ORANGE end   -- 点会动
    if (lb.err or "") ~= "" then return clipText(lb.err, 34), COL_RED end
    -- 安全模式（olevel 2）：红字一直显示原因（服务器下线标志 L1 X3 删了）
    if (lb.olevel or "0") ~= "0" and (lb.omsg or "") ~= "" and lb.connected ~= "1" then return clipText(lb.omsg, 34), lb.olevel == "2" and COL_RED or COL_ORANGE end
    -- v0.22.0：密码对不上 / 版本不一致的提示（联机程序给的短句）；没连上时红色，连着时橙色
    if (lb.hint or "") ~= "" then return clipText(lb.hint, 34), lb.connected == "1" and COL_ORANGE or COL_RED end
    if NETUI.flash and os.time() < NETUI.flash.till then return NETUI.flash.text, NETUI.flash.col or COL_GREEN end
    if lb.mode == "bridge" and lb.bridge ~= "ok" then return clipText(lb.bridge, 34), COL_RED end
    -- 服务器大厅：服务器没回应 / 没这个房间 / 没填地址
    if NETUI.viaServer(lb.mode) and (lb.srverr or "") ~= "" and lb.connected ~= "1" then return clipText(lb.srverr, 34), COL_RED end
    local role, conn = lb.role or "none", lb.connected == "1"
    if role == "none" then
        if lb.mode == "ai" then return T("未开始  和本机 AI 对战，不联网", "NOT STARTED  OFFLINE, AGAINST THE COMPUTER"), COL_GRAY end
        return T("未联机", "OFFLINE") .. "  " .. clipText(lb.myaddr, 40), COL_GRAY
    end
    local who = (lb.peername or "") ~= "" and lb.peername or (lb.peer or "")
    local route = NETUI.viaServer(lb.mode) and netRouteName(lb.route) or nil
    if conn then
        local ping = (U.pingMs and U.pingMs()) or tonumber(lb.ping) or -1     -- F3b-5：往返毫秒由适配层给（LAT），没有就用联机程序的
        local ha = (lb.mp == "1" and (lb.room or "") ~= "") and (T("  房间号 ", "  ROOM ") .. lb.room)
                   or (lb.mp == "1" and (lb.mphostaddr or "") ~= "") and (T("  房主地址 ", "  HOST ") .. clipText(lb.mphostaddr, 28)) or ""
        return T("已连接 ", "CONNECTED ") .. clipText(who, 18) .. (ping >= 0 and string.format("  %dms", ping) or "")
               .. (route and ("  " .. route) or "") .. ha
               .. (lb.aiwait == "1" and (T("  房间开着：", "  ROOM: ") .. clipText(lb.aiwaitaddr, 22)) or ""), COL_GREEN
    end
    -- 实测：多人房里 connected 是旧 1v1 的"有对手包"，对决没人上场时为 0 → 4 人的房间房主写"等对方加入"、客机写"正在连接"。
    -- 房里有别人就按多人房显示
    local mpn = tonumber(lb.mpn) or 0
    if lb.mp == "1" and mpn >= 2 then
        -- 服务器大厅开的房有房间号（lobby.txt room=）就显示房间号（发给朋友用），没有才显示房主地址
        local ha = ((lb.room or "") ~= "") and (T("  房间号 ", "  ROOM ") .. lb.room)
                   or ((lb.mphostaddr or "") ~= "") and (T("  房主地址 ", "  HOST ") .. clipText(lb.mphostaddr, 28)) or ""
        return string.format(T("房间 %d 人", "ROOM: %d"), mpn) .. ha, COL_GREEN
    end
    if role == "host" then
        local ha = (lb.mp == "1" and (lb.room or "") ~= "") and (T("房间号 ", "ROOM ") .. lb.room)
                   or (lb.mp == "1" and (lb.mphostaddr or "") ~= "") and (T("房主地址 ", "HOST ") .. clipText(lb.mphostaddr, 28)) or clipText(lb.myaddr, 22)
        return T("主机：等对方加入  ", "HOSTING: WAITING  ") .. ha, COL_ORANGE
    end
    if route then return T("正在连接（", "CONNECTING (") .. route .. T("）", ")"), COL_ORANGE end
    return T("正在连接 ", "CONNECTING ") .. clipText(who, 24), COL_ORANGE
end

local function netuiRows(tn)
    local lb = netuiRead(tn)
    if NETUI.edit then
        editTick()
        local e = NETUI.edit
        if e then
            NETUI.view = { edit = true, title = T("联机", "ONLINE"), prompt = e.prompt }
            -- 第 3 行留空给输入框（umgHud 记下每行的位置，输入框摆到这一行）
            local rows = { { c = T("联机   [Home] 关闭", "ONLINE   [HOME] CLOSE"), col = COL_LABEL, size = 0.8 },
                           { c = e.prompt, col = COL_WHITE, size = 0.7 },
                           { c = " ", col = COL_WHITE, size = 1.0 },
                           { c = T("回车 确定   Esc 取消   Ctrl+V 粘贴", "ENTER OK   ESC CANCEL   CTRL+V PASTE"), col = COL_LABEL, size = 0.55 } }
            return rows
        end
    end
    NETUI.busyStep(lb, tn)
    local items = netuiItems(lb, tn)
    -- 等回话时按钮点不了；off = 本来是按钮（鼠标面板照样画按钮底、整个变暗，不像说明行那样只剩字）
    if NETUI.busy then for _, it in ipairs(items) do if it.act then it.act, it.off = nil, true end end end
    -- 房间列表页：刷新后光标跟着同一个房间（按 target 认）；房间没了就留在原位置
    if NETUI.page == "rooms" and NETUI.selTarget then
        for i, it in ipairs(items) do
            if it.target == NETUI.selTarget and it.act then NETUI.sel = i; break end
        end
    end
    if NETUI.page == "rooms" and NETUI.roomsFresh and not NETUI.selTarget then
        for i, it in ipairs(items) do
            if it.room and it.act then NETUI.sel, NETUI.roomsFresh = i, nil; break end
        end
    end
    NETUI.items = items
    if NETUI.sel > #items then NETUI.sel = #items end
    if NETUI.sel < 1 then NETUI.sel = 1 end
    -- 光标落在选不中的行（说明行、已满的房间：比如翻到全是已满房间的那一页）就往下找第一个能选的，没有再往上找
    if items[NETUI.sel] and not items[NETUI.sel].act then
        local found
        for i = NETUI.sel, #items do if items[i].act then found = i; break end end
        if not found then for i = NETUI.sel, 1, -1 do if items[i].act then found = i; break end end end
        NETUI.sel = found or NETUI.sel
    end
    local st, col = netuiStatus(lb, tn)
    local title = T("联机   [Home] 关闭", "ONLINE   [HOME] CLOSE")
    -- F3b-5：注册过的页由注册方给标题 / 标题行 / 视图附加字段（head），没 head 的用 title；核心自己的页在下面的链里
    local reg, headExtra = pageReg(NETUI.page), nil
    local name
    if reg and reg.head then
        local n, t, extra = reg.head(lb, tn)
        name, headExtra = n, extra
        if t then title = t end
    elseif reg and reg.title then name = T(reg.title[1], reg.title[2]) end
    name = name or (NETUI.page == "settings" and T("联机 · 系统设置", "ONLINE · SYSTEM SETTINGS")
              or NETUI.page == "settings:net" and T("系统设置 · 网络与连接", "SETTINGS · NETWORK")     -- 11-15 系统设置分类
              or NETUI.page == "settings:match" and T("系统设置 · 对局", "SETTINGS · MATCH")
              or NETUI.page == "settings:ui" and T("系统设置 · 界面与语言", "SETTINGS · DISPLAY & LANGUAGE")
              or NETUI.page == "room" and T("联机 · 房间设置", "ONLINE · ROOM RULES")
              or (NETUI.page == "opp" or NETUI.page == "oppact") and T("联机 · 拉黑", "ONLINE · BLOCK")
              or NETUI.page == "blist" and T("联机 · 黑名单", "ONLINE · BLACKLIST")
              or NETUI.page == "consent" and T("联机 · 请确认", "ONLINE · PLEASE CONFIRM")
              or NETUI.page == "recent" and T("联机 · 最近", "ONLINE · RECENT")
              or NETUI.page == "bfriends" and T("联机 · ", "ONLINE · ") .. NETUI.friendsName()
              or NETUI.page == "privacy" and T("联机 · 隐私说明", "ONLINE · PRIVACY")
              or T("联机", "ONLINE"))
    if NETUI.page == "rooms" then
        local _, allRooms = netuiTargets(lb)
        local rooms = filterRooms(allRooms)
        title = string.format(T("房间列表  第 %d/%d 页   [Home] 关闭", "ROOMS  PAGE %d/%d   [HOME] CLOSE"), NETUI.roomPage or 1, roomPages(rooms))
        local open = 0
        for _, r in ipairs(rooms) do if roomOpen(r) then open = open + 1 end end
        name = string.format(T("房间列表（%d 个，可加入 %d）", "ROOM LIST (%d, %d OPEN)"), #rooms, open)   -- 页码在鼠标面板底下的翻页栏
    end
    -- 鼠标面板用的同一份内容（guiShow 读）
    NETUI.view = { title = name, status = st, col = col, items = items, mode = lobbyAlive(lb) and netuiMode(lb, tn) or nil,
                   rooms = NETUI.page == "rooms" and lobbyAlive(lb), noq = lb ~= nil and lb.specnoq == "1", roomPage = NETUI.roomPage or 1, busy = NETUI.busy ~= nil }
    if NETUI.view.rooms then NETUI.view.pages = roomPages(filterRooms(select(2, netuiTargets(lb)))) end
    if NETUI.page == "privacy" then     -- 0.34 隐私说明分页：上一页 / 下一页 / 返回 走底下的翻页栏（不然行数上限之外的按钮画不出来）
        NETUI.view.priv, NETUI.view.roomPage, NETUI.view.pages = true, NETUI.privPg or 1, NETUI.privPages or 1
    end
    -- 排行榜页也用底下的翻页栏（rank = true；页码来自 lobby.txt 的 rktop）
    if headExtra then for k, v in pairs(headExtra) do NETUI.view[k] = v end end     -- F3b-5：注册页的翻页栏 / 页码等（排行榜 rank=、规则 rules=、统计 stat=）
    local rows = { { c = title, col = COL_LABEL, size = 0.8 },
                   { c = st, col = col, size = 0.7 } }
    NETUI.selTarget = items[NETUI.sel] and items[NETUI.sel].target or nil
    -- 项目比屏幕行多（房间设置页最多 15 项 + 标题 / 状态 / 说明 = 18 > HUD_ROWS）：只显示选中项附近一段，
    -- 上下各留一行"还有 N 项"，PgUp/PgDn 走到哪段就显示哪段（以前是截掉最后几项，"返回"选得到却看不见）
    local cap, first, last = HUD_ROWS - 3, 1, #items
    if #items > cap then
        local w = cap - 2
        first = math.max(1, math.min((NETUI.sel or 1) - w // 2, #items - w + 1))
        last = first + w - 1
        rows[#rows + 1] = first > 1 and { c = T("（上面还有 " .. (first - 1) .. " 项）", "(" .. (first - 1) .. " MORE ABOVE)"), col = COL_GRAY, size = 0.55 } or nil
    end
    for i = first, last do
        local it = items[i]
        local sel = i == NETUI.sel and it.act
        rows[#rows + 1] = { c = sel and ("> " .. it.label .. " <") or it.label, col = sel and COL_WHITE or itemCol(it) or COL_GRAY, size = 0.7 }
    end
    if last < #items then
        rows[#rows + 1] = { c = T("（下面还有 " .. (#items - last) .. " 项）", "(" .. (#items - last) .. " MORE BELOW)"), col = COL_GRAY, size = 0.55 }
    end
    rows[#rows + 1] = { c = T("PgUp/PgDn 选择   End 确定 / 换方式", "PGUP/PGDN SELECT   END OK / CHANGE VIA"),
                        col = COL_LABEL, size = 0.55 }
    while #rows > HUD_ROWS do table.remove(rows, #rows - 1) end
    return rows
end

-- 换连接方式（d = ±1）
function NETUI.step(d)
    local lb = NETUI.lobby
    if not lobbyAlive(lb) or NETUI.busy then return end
    if (lb.role or "none") ~= "none" then out("联机面板：联机中不能换连接方式，先断开"); return end
    local cur, shown = 1, netuiMode(lb, now())
    local ms = NETUI.modes()
    if NETUI.friendsTab(lb) then     -- 11-15 好友标签排在局域网后面（同 NETUI.TABS）
        local l, at = {}, nil
        for i, m in ipairs(ms) do l[#l + 1] = m; if m == "lan" then at = i + 1 end end
        table.insert(l, at or #l + 1, "friends")
        ms = l
        if NETUI.page == "bfriends" then shown = "friends" end
    end
    for i, m in ipairs(ms) do if m == shown then cur = i end end
    NETUI.pickTab(ms[(cur - 1 + d) % #ms + 1])
end

-- 11-15 点标签 / 换方式：friends 只换到好友页；别的方式回首页，和现在的方式不一样才让联机程序换
function NETUI.pickTab(m)
    local lb = NETUI.lobby
    if m == "friends" then
        if NETUI.friendsTab(lb) then NETUI.page, NETUI.sel = "bfriends", 1 end
        return
    end
    if NETUI.page == "bfriends" then NETUI.page = "main" end
    if lobbyAlive(lb) and m ~= netuiMode(lb, now()) then NETUI.setMode(m) end
end

-- 直接换到某种连接方式（鼠标面板点标签页）
function NETUI.setMode(m)
    local lb = NETUI.lobby
    if not lobbyAlive(lb) or NETUI.busy then return end
    NETUI.listFrom = now()
    if (lb.role or "none") ~= "none" then out("联机面板：联机中不能换连接方式，先断开"); return end
    NETUI.want = { mode = m, at = now() }
    netuiCmd("mode", "mode=" .. m .. "\n")
end

-- ---- v0.20.0 鼠标面板（说明见 GUI 的定义处）

-- 导出（main.lua 取别名；名字和搬之前一样）
U.netuiStatus, U.netuiRows, U.netuiItems = netuiStatus, netuiRows, netuiItems     -- F3b-5
U.netuiItemCol = itemCol     -- 11-18 结束 / 退出类按钮的红字（main.lua 的鼠标面板取）
U.upnpFit, U.upnpClip = upnpFit, upnpClip     -- F3b-4
U.CONSENT, U.EXTCTX, U.OPP = CONSENT, EXTCTX, OPP     -- F3b-4
U.RECENT = RECENT     -- F3b-3
-- F3b-2 输入框 / GUI
U.GUI = GUI
U.editBox = editBox
U.editCommit = editCommit
U.editEnd = editEnd
U.editStart = editStart
U.editTick = editTick
U.inputMode = inputMode
U.joinItem = joinItem
U.netuiFlash = netuiFlash
U.netuiTargets = netuiTargets
U.perPage = perPage
U.roomOpen = roomOpen
U.roomPages = roomPages
U.filterRooms = filterRooms
NETUI.filterRooms = filterRooms
U.BG_DOWN = BG_DOWN
U.BG_HOVER = BG_HOVER
U.BG_NONE = BG_NONE
U.BG_OFF = BG_OFF
U.BG_ROW = BG_ROW
U.BG_SEL = BG_SEL
U.guiBg = guiBg
U.guiClicked = guiClicked
U.guiLabel = guiLabel
U.guiRoot = guiRoot
U.guiVis = guiVis
U.netuiSetOpen = netuiSetOpen
U.NETUI = NETUI
U.NETUI_QUICK = NETUI_QUICK
U.NETUI_PER_PAGE = NETUI_PER_PAGE
U.GUI_PER_PAGE = GUI_PER_PAGE
U.netModeName = netModeName
U.netRouteName = netRouteName
U.clipText = clipText
U.lobbyAlive = lobbyAlive
U.netuiRead = netuiRead
U.netuiCmd = netuiCmd
U.netuiLaunch = netuiLaunch
U.netuiStarting = netuiStarting
U.netuiEnsure = netuiEnsure
U.netuiMode = netuiMode
return GUI_TAB, MODE_HOST_LABEL, MODE_ROWS, MODE_NO_AIROOM, upnpFit
end
