-- fornet_ui_kit.lua —— 通用的 UMG 画布工具（0.36）：图片、文字、滚轮、点击，全部按坐标画。不认识任何游戏。
-- 用法：每一拍 K.begin() → 按顺序画（后画的在上面）→ K.finish()。写法像"每帧重画"，实际只有变了的属性才调引擎：
-- 控件按出现顺序复用，每个控件记着上次的值，一样就不碰（一次引擎调用约 20 微秒，控件多了会拖帧）。
-- 坐标是固定的 1600 x 900，ScaleBox 按屏幕等比缩放，宽屏 / 4:3 两边（上下）留空，底色铺满全屏。
-- 点击：整个画布底下只有一个真按钮（+ 一个吃滚轮的 ScrollBox），其余控件都不接鼠标；点中了谁由 Lua 按坐标算，
-- 所以每拍只读一次鼠标位置和一次按下状态，和控件个数无关。
-- 贴图：K.tex(路径) 按需载入，一拍最多载入一张（没载入好先返回 nil，调用方画替代的）；载入后挂在一个藏起来的 Image 上，不会被回收。
return function(ctx)
local out, now, valid, getPC = ctx.out, ctx.now, ctx.valid, ctx.getPC
local K = { W = 1600, H = 900, tickLoads = 0 }
local WLL = "/Script/UMG.Default__WidgetLayoutLibrary"
local WBL = "/Script/UMG.Default__WidgetBlueprintLibrary"
local MID = 200000.0            -- 吃滚轮的 ScrollBox 平时停在中间，读偏移量的变化
local S = nil                   -- 当前这份界面（换地图 / 重建时整个换掉）

local function new(cls) return StaticConstructObject(StaticFindObject("/Script/UMG." .. cls), S.w.WidgetTree) end
local function lin(c) return { R = c[1], G = c[2], B = c[3], A = c[4] or 1.0 } end
local function fill(slot)
    slot:SetAnchors({ Minimum = { X = 0.0, Y = 0.0 }, Maximum = { X = 1.0, Y = 1.0 } })
    slot:SetOffsets({ Left = 0.0, Top = 0.0, Right = 0.0, Bottom = 0.0 })
end

-- 建一份新的。成功返回根控件（调用方负责 AddToViewport 的时机：这里不加）；失败抛错
function K.build(pc)
    S = { pools = { img = {}, rect = {}, text = {}, disc = {}, line = {} }, n = { img = 0, rect = 0, text = 0, disc = 0, line = 0 }, tex = {}, font = {}, keep = 0, z = 0, pc = pc, hits = {} }
    S.w = StaticFindObject(WBL):Create(pc, StaticFindObject("/Script/UMG.UserWidget"), pc)
    local root = new("CanvasPanel")
    S.w.WidgetTree.RootWidget = root
    root:SetVisibility(4)
    S.root = root
    -- 铺满全屏的底：只在全屏页显示
    S.back = new("Image")
    fill(root:AddChildToCanvas(S.back))
    S.back:SetVisibility(1)
    -- 接鼠标：ScrollBox（滚轮）里一个很高的按钮（按下）
    local sb = new("ScrollBox")
    local ss = root:AddChildToCanvas(sb)
    fill(ss)
    pcall(function() sb:SetScrollBarVisibility(1) end)
    pcall(function() sb:SetAnimateWheelScrolling(false) end)
    pcall(function() sb.bAnimateWheelScrolling = false end)
    local tall = new("SizeBox")
    tall:SetHeightOverride(MID * 2)
    local b = new("Button")
    pcall(function()
        local st = b.WidgetStyle
        for _, k in ipairs({ "Normal", "Hovered", "Pressed", "Disabled" }) do
            st[k].DrawAs = 3
            st[k].TintColor = { SpecifiedColor = { R = 0, G = 0, B = 0, A = 0 }, ColorUseRule = 0 }
        end
        b:SetStyle(st)
    end)
    b:SetBackgroundColor({ R = 0, G = 0, B = 0, A = 0 })
    tall:SetContent(b)
    sb:AddChild(tall)
    S.scroll, S.btn, S.off = sb, b, nil
    -- 画布：ScaleBox 等比缩放
    local sc = new("ScaleBox")
    fill(root:AddChildToCanvas(sc))
    sc:SetStretch(2)                -- ScaleToFit
    sc:SetVisibility(3)
    local size = new("SizeBox")
    size:SetWidthOverride(K.W)
    size:SetHeightOverride(K.H)
    sc:SetContent(size)
    S.cv = new("CanvasPanel")
    size:SetContent(S.cv)
    S.keeper = new("CanvasPanel")
    root:AddChildToCanvas(S.keeper)
    S.keeper:SetVisibility(1)
    K.S = S
    return S.w
end
function K.root() return S and S.w end
function K.alive() return S ~= nil and valid(S.w) end
function K.drop() S = nil; K.S = nil; K.navReset(); K.nav.hits, K.nav.areas = {}, {}; K.down, K.hookSeen = false, K.hookN or 0 end

-- ---------------------------------------------------------------- 资源
K.LOAD_PER_TICK = 1
local function loadObj(path)
    local full = path:find(".", 1, true) and path or (path .. "." .. path:match("([^/]+)$"))
    local o = StaticFindObject(full)
    if valid(o) then return o end
    if type(LoadAsset) ~= "function" then return nil end
    K.tickLoads = K.tickLoads + 1
    pcall(LoadAsset, full)
    o = StaticFindObject(full)
    return valid(o) and o or nil
end
-- 贴图；没有这张图返回 false（只试一次），还没轮到载入返回 nil
function K.tex(path)
    if not path or path == "" then return false end
    local t = S.tex[path]
    if t ~= nil then return t end
    if K.tickLoads >= K.LOAD_PER_TICK then S.waiting = true; return nil end
    local t0 = os.clock()
    local o
    if path:sub(1, 5) == "file:" then       -- 模组自带的 PNG
        K.tickLoads = K.tickLoads + 1
        local ok, r = pcall(function()
            return StaticFindObject("/Script/Engine.Default__KismetRenderingLibrary"):ImportFileAsTexture2D(S.pc, path:sub(6))
        end)
        o = ok and valid(r) and r or nil
    else o = loadObj(path) end
    local ms = (os.clock() - t0) * 1000
    K.loadMs, K.loadN, K.loadMax = (K.loadMs or 0) + ms, (K.loadN or 0) + 1, math.max(K.loadMax or 0, ms)
    if not o then
        out("!! 界面贴图：没有 %s", path)
        S.tex[path] = false
        return false
    end
    local im = new("Image")                 -- 挂住，免得没人用的那几帧被回收
    im:SetBrushFromTexture(o, false)
    S.keeper:AddChildToCanvas(im)
    S.keep = S.keep + 1
    S.tex[path] = { o = o, id = S.keep, path = path }
    return S.tex[path]
end
function K.font(path)
    if not path then return nil end
    local f = S.font[path]
    if f == nil then f = loadObj(path) or false; S.font[path] = f; if not f then out("!! 界面字体：没有 %s", path) end end
    return f or nil
end

-- ---------------------------------------------------------------- 画
function K.begin()
    S.n.img, S.n.rect, S.n.text, S.n.disc, S.n.line, S.z = 0, 0, 0, 0, 0, 0
    S.hits, K.tickLoads, S.waiting = {}, 0, false
end
local function take(kind)
    local i = S.n[kind] + 1
    S.n[kind] = i
    local p = S.pools[kind][i]
    if not p then
        local w = new(kind == "text" and "TextBlock" or "Image")
        p = { w = w, slot = S.cv:AddChildToCanvas(w), vis = 3 }
        w:SetVisibility(3)
        if kind == "text" then pcall(function() w:SetClipping(1) end) end
        S.pools[kind][i] = p
    end
    if p.vis ~= 3 then p.vis = 3; p.w:SetVisibility(3) end
    S.z = S.z + 1
    if p.z ~= S.z then p.z = S.z; p.slot:SetZOrder(S.z) end
    return p
end
local function place(p, x, y, w, h)
    if p.x ~= x or p.y ~= y then p.x, p.y = x, y; p.slot:SetPosition({ X = x, Y = y }) end
    if p.sw ~= w or p.sh ~= h then p.sw, p.sh = w, h; p.slot:SetSize({ X = w, Y = h }) end
end
local function tint(p, c)
    local a = c[4] or 1.0
    if p.c1 ~= c[1] or p.c2 ~= c[2] or p.c3 ~= c[3] or p.c4 ~= a then
        p.c1, p.c2, p.c3, p.c4 = c[1], c[2], c[3], a
        return true
    end
end
function K.rect(x, y, w, h, c)
    local p = take("rect")
    place(p, x, y, w, h)
    if tint(p, c) then p.w:SetColorAndOpacity(lin(c)) end
end
function K.frame(x, y, w, h, c, t)
    t = t or 1
    K.rect(x, y, w, t, c); K.rect(x, y + h - t, w, t, c)
    K.rect(x, y + t, t, h - 2 * t, c); K.rect(x + w - t, y + t, t, h - 2 * t, c)
end
-- 圆：c = 里面的颜色，ring / t = 边线颜色和粗细（不给就没有边）。用引擎自带的圆角画法，不要贴图，放多大都清楚
function K.disc(cx, cy, r, c, ring, t)
    local p = take("disc")
    place(p, cx - r, cy - r, r * 2, r * 2)
    local k = ring and string.format("%.3f,%.3f,%.3f,%.3f,%g", ring[1], ring[2], ring[3], ring[4] or 1, t or 1) or ""
    if p.rk ~= k then
        p.rk = k
        local ok, err = pcall(function()
            local b = p.w.Brush
            b.DrawAs = 4                         -- RoundedBox
            local o = b.OutlineSettings
            o.RoundingType = 1                   -- 半径 = 半高：正方形就是圆
            o.Width = ring and (t or 1) or 0
            o.Color = { SpecifiedColor = lin(ring or { 0, 0, 0, 0 }), ColorUseRule = 0 }
            o.bUseBrushTransparency = false
            p.w:SetBrush(b)
        end)
        if not ok and not K.discErr then K.discErr = true; out("!! 界面画不出圆：%s", tostring(err)) end
    end
    if tint(p, c) then p.w:SetColorAndOpacity(lin(c)) end
end
-- 斜线：从 (x1, y1) 到 (x2, y2)，t = 粗细
function K.line(x1, y1, x2, y2, t, c)
    local p = take("line")
    local dx, dy = x2 - x1, y2 - y1
    local len = math.sqrt(dx * dx + dy * dy)
    place(p, (x1 + x2 - len) / 2, (y1 + y2 - t) / 2, len, t)
    local a = math.deg(math.atan(dy, dx))
    if p.ang ~= a then p.ang = a; p.w:SetRenderTransformAngle(a) end
    if tint(p, c) then p.w:SetColorAndOpacity(lin(c)) end
end
local WHITE = { 1, 1, 1, 1 }
-- o.tint 染色；o.box 九宫格边距（0–0.5 的比例，上下左右一样或 {l,t,r,b}）；o.uv = {u0,v0,u1,v1} 只画贴图的一块
function K.img(path, x, y, w, h, o)
    local t = K.tex(path)
    if not t then return t end
    o = o or {}
    local p = take("img")
    place(p, x, y, w, h)
    local bx, uv = o.box, o.uv
    local bk = bx and (type(bx) == "table" and table.concat(bx, ",") or tostring(bx)) or ""
    local uk = uv and table.concat(uv, ",") or ""
    if p.tid ~= t.id or p.bk ~= bk or p.uk ~= uk then
        p.tid, p.bk, p.uk = t.id, bk, uk
        p.w:SetBrushFromTexture(t.o, false)
        local b = p.w.Brush
        if bx then
            local m = type(bx) == "table" and bx or { bx, bx, bx, bx }
            b.DrawAs = 1
            b.Margin = { Left = m[1], Top = m[2], Right = m[3], Bottom = m[4] }
        else b.DrawAs = 3 end
        local u = uv or { 0.0, 0.0, 1.0, 1.0 }
        b.UVRegion.Min.X, b.UVRegion.Min.Y, b.UVRegion.Max.X, b.UVRegion.Max.Y = u[1], u[2], u[3], u[4]
        b.UVRegion.bIsValid = uv ~= nil
        p.w:SetBrush(b)
    end
    local c = o.tint or WHITE
    if tint(p, c) then p.w:SetColorAndOpacity(lin(c)) end
    return true
end
-- 按 w:h 裁出贴图中间一块（tw:th 是贴图宽高比），fx / fy = 0–1 取哪一段
function K.cover(tw, th, w, h, fx, fy)
    fx, fy = fx or 0.5, fy or 0.5
    local rt, r = tw / th, w / h
    if rt > r then local k = r / rt; local u = (1 - k) * fx; return { u, 0.0, u + k, 1.0 } end
    local k = rt / r
    local v = (1 - k) * fy
    return { 0.0, v, 1.0, v + k }
end

-- 文字：size = 画布上的像素高；(x, y) = 这块文字框的左边和竖直中线；align 0 左 1 中 2 右。返回估算宽度
K.LINE = 1.36
function K.text(s, x, y, w, size, c, align, font)
    local p = take("text")
    local h = size * K.LINE
    place(p, x, y - h / 2, w, h)
    if p.size ~= size or p.font ~= font then
        p.size, p.font = size, font
        local f = p.w.Font
        f.Size = size * 0.75                -- UMG 的字号按 96/72 换算
        local fo = K.font(font or K.FONT)
        if fo then f.FontObject = fo; f.TypefaceFontName = FName("Default") end
        p.w:SetFont(f)
    end
    align = align or 0
    if p.al ~= align then p.al = align; p.w:SetJustification(align) end
    if p.s ~= s then p.s = s; p.w:SetText(FText(s)) end
    if tint(p, c) then p.w:SetColorAndOpacity({ SpecifiedColor = lin(c), ColorUseRule = 0 }) end
end
-- 坏掉的 UTF-8（被截断的昵称之类）：坏字节换成 ?，不然下面按字算宽会报错
local function clean(s)
    if utf8.len(s, 1, -1, true) then return s end
    local o, i = {}, 1
    while i <= #s do
        local ok, bad = utf8.len(s, i, -1, true)
        if ok then o[#o + 1] = s:sub(i); break end
        o[#o + 1] = s:sub(i, bad - 1) .. "?"
        i = bad + 1
        while i <= #s and s:byte(i) >= 0x80 and s:byte(i) < 0xC0 do i = i + 1 end
    end
    return table.concat(o)
end
K.clean = clean
-- 估宽：中文按一个字高，西文按 K.LATIN
K.LATIN = 0.5
K.UPPER = 1.45                  -- 大写字母比小写宽这么多倍
function K.tw(s, size)
    s = clean(s)
    local n = 0
    for _, cp in utf8.codes(s, true) do
        if cp >= 0x2E80 then n = n + 1.0 elseif cp >= 0x41 and cp <= 0x5A then n = n + K.LATIN * K.UPPER else n = n + K.LATIN end
    end
    return n * size
end
function K.cut(s, size, w)
    s = clean(s)
    if K.tw(s, size) <= w then return s end
    local n, last = size, 0                 -- 留一个省略号的位置
    for pos, cp in utf8.codes(s, true) do
        n = n + (cp >= 0x2E80 and size or size * K.LATIN * ((cp >= 0x41 and cp <= 0x5A) and K.UPPER or 1))
        if n > w then return s:sub(1, last) .. "…" end
        last = pos + #utf8.char(cp) - 1
    end
    return s
end
-- 折行：西文尽量在空格处断；最多 max 行，放不下末行截断
local NOHEAD = {}
for _, c in utf8.codes("、，。；：！？）」』”…,.;:!?)") do NOHEAD[c] = true end      -- 不放在行首的标点
function K.wrap(s, size, w, max)
    s = clean(s)
    local lines = {}
    for ln in (s .. "\n"):gmatch("(.-)\n") do
        local from, n, brk, i = 1, 0, nil, 1
        while i <= #ln do
            local cp = utf8.codepoint(ln, i, i, true)
            local len = #utf8.char(cp)
            local cw = cp >= 0x2E80 and size or size * K.LATIN * ((cp >= 0x41 and cp <= 0x5A) and K.UPPER or 1)
            if n + cw > w and i > from and not (NOHEAD[cp] and n <= w) then
                local at = brk and brk > from and brk or i
                lines[#lines + 1] = ln:sub(from, at - 1)
                from = at
                while ln:sub(from, from) == " " do from = from + 1 end
                i, n, brk = from, 0, nil
            else
                n = n + cw
                i = i + len
                if cp == 32 or cp >= 0x2E80 then brk = i end
            end
        end
        lines[#lines + 1] = ln:sub(from)
    end
    if max and #lines > max then
        lines[max] = K.cut(lines[max] .. lines[max + 1], size, w)
        for i = #lines, max + 1, -1 do lines[i] = nil end
    end
    return lines
end

function K.finish()
    for kind, pool in pairs(S.pools) do
        for i = S.n[kind] + 1, #pool do
            local p = pool[i]
            if p.vis == 1 then break end      -- 后面的早就藏了
            p.vis = 1; p.w:SetVisibility(1)
        end
    end
end
-- 全屏底：path = 铺满的图，c = 染色；nil = 藏起
function K.backdrop(c)
    local k = c and string.format("%.3f,%.3f,%.3f,%.3f", c[1], c[2], c[3], c[4]) or ""
    if S.backK == k then return end
    S.backK = k
    if not c then S.back:SetVisibility(1); return end
    S.back:SetColorAndOpacity(lin(c)); S.back:SetVisibility(3)
end

-- ---------------------------------------------------------------- 鼠标
-- 每拍开头调一次。K.mx / K.my = 画布坐标（读不到 = nil）；K.press = 这一拍按下；K.held = 按着；K.wheel = 滚轮格数（向下为正）
-- 按下有两个来源：左键钩子计数（K.hookN，由宿主加）和按钮的 IsPressed；很快的点击只有钩子看得到，两边都看到的只算一次
K.hookN, K.hookSeen = 0, 0
function K.input()
    K.press, K.wheel = false, 0
    local ok, err = pcall(function()
        local wll = StaticFindObject(WLL)
        local m = wll:GetMousePositionOnViewport(S.pc)
        local size, scale = wll:GetViewportSize(S.pc), wll:GetViewportScale(S.pc)
        local vw, vh = size.X / scale, size.Y / scale
        local k = math.min(vw / K.W, vh / K.H)
        K.k, K.vw, K.vh = k, vw, vh
        K.mx, K.my = (m.X - (vw - K.W * k) / 2) / k, (m.Y - (vh - K.H * k) / 2) / k
    end)
    if not ok then
        if not K.mouseErr then K.mouseErr = true; out("!! 界面读不到鼠标位置：%s", tostring(err)) end
        K.mx, K.my = nil, nil
    end
    local okD, down = pcall(function() return S.btn:IsPressed() end)
    down = okD and down == true
    local t = now()
    local hook = K.hookN > K.hookSeen
    K.hookSeen = K.hookN
    -- 左键钩子是全局的：切到别的窗口点一下它也会响，坐标又照样读得到。鼠标真在这个窗口上（按钮悬停着）才算
    if hook then local okH, hov = pcall(function() return S.btn:IsHovered() end); if okH and hov == false then hook = false end end
    -- 手柄（K.pad，宿主开）：引擎的界面框架会吃掉手柄 A、换成一次鼠标左键（点在它自己摆的指针那里）。真鼠标左键一定有钩子计数，
    -- 没有钩子的按下 = 手柄 A：不当点击，记成 K.padA（按着期间为 true）给宿主读。钩子可能晚一拍到，所以等一拍再认；一拍内就松开的也认
    K.padA = false
    if K.pad then
        if down and not K.down and not hook and not (K.hookAt and t - K.hookAt < 0.2) then K.synth = t; K.synthN = 0 end
        if hook then K.synth = nil end
        if K.synth then
            K.synthN = K.synthN + 1
            if K.synthN > 1 or not down then K.padA = true end
            if not down then K.synth, K.padUp = nil, true end      -- padUp：焦点跑到按钮上了，宿主要还给游戏窗口
        end
    else K.synth = nil end
    if hook and not (K.edgeAt and t - K.edgeAt < 0.2) then K.press, K.hookAt = true, t
    elseif K.pad then      -- 上面已经认过了
    elseif down and not K.down and not (K.hookAt and t - K.hookAt < 0.2) then K.press, K.edgeAt = true, t end
    K.down, K.held = down, down
    pcall(function()
        local o = S.scroll:GetScrollOffset()
        if not S.off then S.off = MID; S.scroll:SetScrollOffset(MID); return end
        local d = o - S.off
        if d ~= 0 then
            K.wheel = d
            if math.abs(o - MID) > MID * 0.5 then S.off = MID; S.scroll:SetScrollOffset(MID) else S.off = o end
        end
    end)
    K.navStep()
end
-- ---------------------------------------------------------------- 方向焦点（手柄）
-- 不逐页改：每个 K.hit 都登记自己的方块，方向键在上一拍的方块里挑那个方向最近的；选中的方块中心当鼠标位置用，
-- 所以悬停高亮、点击、按钮动作全走原来的代码。宿主：K.nav.on 开关；K.navKey("up"/"down"/"left"/"right"/"ok"/"scrollup"/"scrolldown")；
-- 换页时 K.navReset()。能滚的区域用 K.area 登记，走到边上就滚一格
K.nav = { on = false, hits = {}, areas = {}, q = {}, nudge = 0 }
function K.navKey(what) local q = K.nav.q; if #q < 4 then q[#q + 1] = what end; K.nav.at = now() end
function K.navReset() local N = K.nav; N.x, N.y, N.cur, N.q = nil, nil, nil, {} end
local function inBox(b, x, y) return x >= b.x and x < b.x + b.w and y >= b.y and y < b.y + b.h end
local function gapOf(a1, a2, b1, b2) return math.max(0, b1 - a2, a1 - b2) end
-- cur 往 dir 方向最近的一个：先看隔多远，再看有没有错开
function K.navPick(list, cur, dir)
    local best, bs
    local ccx, ccy = cur.x + cur.w / 2, cur.y + cur.h / 2
    for _, b in ipairs(list) do
        local cx, cy = b.x + b.w / 2, b.y + b.h / 2
        local ahead, along, side, off
        if dir == "up" or dir == "down" then
            ahead = dir == "down" and cy - ccy or ccy - cy
            along, side, off = gapOf(cur.y, cur.y + cur.h, b.y, b.y + b.h), gapOf(cur.x, cur.x + cur.w, b.x, b.x + b.w), math.abs(cx - ccx)
        else
            ahead = dir == "right" and cx - ccx or ccx - cx
            along, side, off = gapOf(cur.x, cur.x + cur.w, b.x, b.x + b.w), gapOf(cur.y, cur.y + cur.h, b.y, b.y + b.h), math.abs(cy - ccy)
        end
        if ahead > 4 and not (along == 0 and side > 0) then      -- 前进方向上根本没错开、只是旁边的，不算
            local s = along + side * 2.5 + off * 0.12 + ahead * 0.02
            if not bs or s < bs then best, bs = b, s end
        end
    end
    return best
end
function K.navStep()
    local N = K.nav
    local last, areas = N.hits, N.areas
    N.hits, N.areas, N.nudge = {}, {}, 0
    if not N.on then N.q, N.cur, N.mx = {}, nil, nil; return end
    -- 鼠标动了（离上次按手柄 0.3 秒以上，游戏自己会挪一下指针）= 换回鼠标，再按方向键又回来
    local t = now()
    if #N.q > 0 then N.mouse = false end
    if K.mx then
        if t - (N.at or 0) < 0.3 or not N.mx then N.mx, N.my = K.mx, K.my
        elseif math.abs(K.mx - N.mx) > 6 or math.abs(K.my - N.my) > 6 then
            -- 指针也可能是界面框架替手柄挪的：宿主说现在用的还是手柄（isPad 返回 true）就不算鼠标
            if not N.mouse and (K.synth or K.padA or N.isPad and N.isPad()) then N.mx, N.my = K.mx, K.my else N.mouse = true end
        end
    end
    if N.mouse then N.cur = nil; if K.press then N.clicked = true end; return end
    local ev = table.remove(N.q, 1)
    K.press, K.held, K.wheel = false, false, 0
    if #last == 0 then K.mx, K.my, N.cur = nil, nil, nil; if ev then table.insert(N.q, 1, ev) end; return end
    local cur
    if N.x then
        for _, b in ipairs(last) do if inBox(b, N.x, N.y) and not (cur and cur.w * cur.h < b.w * b.h) then cur = b end end
        if not cur then
            local bs
            for _, b in ipairs(last) do
                local s = gapOf(N.x, N.x, b.x, b.x + b.w) + gapOf(N.y, N.y, b.y, b.y + b.h) * 1.5
                if not bs or s < bs then cur, bs = b, s end
            end
        end
    end
    if not cur then      -- 刚换页：正文里最上面、最左边的
        for _, b in ipairs(last) do
            if b.y >= K.NAV_TOP and (not cur or b.y < cur.y - 8 or math.abs(b.y - cur.y) <= 8 and b.x < cur.x) then cur = b end
        end
        cur = cur or last[1]
    end
    local cx, cy = cur.x + cur.w / 2, cur.y + cur.h / 2
    if ev == "ok" then K.press = true
    elseif ev == "scrollup" or ev == "scrolldown" then
        local a
        for _, r in ipairs(areas) do if inBox(r, cx, cy) then a = r end end
        if not a then for _, r in ipairs(areas) do if not a or r.w * r.h > a.w * a.h then a = r end end end
        if a then
            K.wheel = ev == "scrolldown" and 1 or -1
            if not inBox(a, cx, cy) then K.mx, K.my, N.x, N.y, N.cur = a.x + a.w / 2, a.y + a.h / 2, cx, cy, cur; return end
        end
    elseif ev then
        if cur.nudge and (ev == "left" or ev == "right") then N.nudge = ev == "right" and 1 or -1
        else
            local to = K.navPick(last, cur, ev)
            if ev == "up" or ev == "down" then
                for _, r in ipairs(areas) do
                    if inBox(r, cx, cy) and (ev == "down" and r.more or ev == "up" and r.less)
                        and not (to and inBox(r, to.x + to.w / 2, to.y + to.h / 2)) then
                        K.wheel, to = ev == "down" and 1 or -1, nil
                    end
                end
            end
            if to then cur = to; cx, cy = cur.x + cur.w / 2, cur.y + cur.h / 2 end
        end
    end
    N.x, N.y, N.cur = cx, cy, cur
    K.mx, K.my = cx, cy
end
K.NAV_TOP = 90            -- 顶栏以下算正文
-- 能滚的区域：less / more = 上面 / 下面还有没露出来的
function K.area(x, y, w, h, less, more)
    if K.nav.on and K.layer >= K.modal then K.nav.areas[#K.nav.areas + 1] = { x = x, y = y, w = w, h = h, less = less, more = more } end
end
function K.over(x, y, w, h)
    return K.mx ~= nil and K.mx >= x and K.mx < x + w and K.my >= y and K.my < y + h
end
-- 可点的一块：返回 悬停, 这一拍点了。弹窗打开时下面的都不响应（K.modal = 当前层号，低于它的不接）
K.layer, K.modal = 0, 0
-- nudge = 左右方向键不移焦点、改数值（K.nav.nudge = ±1，只在焦点就在这块上那一拍）
function K.hit(x, y, w, h, nudge)
    if K.nav.on and K.layer >= K.modal then K.nav.hits[#K.nav.hits + 1] = { x = x, y = y, w = w, h = h, nudge = nudge } end
    if K.layer < K.modal or not K.over(x, y, w, h) then return false, false end
    if K.press then K.press = false; return true, true end
    return true, false
end
return K
end
