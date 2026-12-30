-- Lua 5.4: lua mod/tests/test_autoenter.lua <empty temporary directory>
-- Actual loader, command loop, file I/O and menu logic. Only the UE4SS API and clock are fake.
local src = arg[0]:match("^(.*[/\\])") or ""
src = src .. "../lua/"
local run = assert(arg[1], "provide an empty temporary directory") .. "/"
local files = { "cmd.txt", "auto.txt", "autoenter.txt", "mod.log" }
local function read(name)
    local f = io.open(run .. name, "r")
    if not f then return end
    local data = f:read("a")
    f:close()
    return data
end
local function write(name, value)
    local f = assert(io.open(run .. name, "w"))
    f:write(value, "\n")
    f:close()
end
for _, name in ipairs(files) do assert(not read(name), "refusing to overwrite " .. run .. name) end
local function cleanup()
    -- the last fake game's mod still holds its log open; a game that has quit does not
    TSWMPBeforeLoad = nil
    collectgarbage()
    collectgarbage()
    for _, name in ipairs(files) do os.remove(run .. name) end
end

local TC = "/TrainingCentre/RouteDefinition/TrainingCentreRouteDefinition.TrainingCentreRouteDefinition"
local WPH = "/Wuppertal/RouteDefinition/WuppertalRouteDefinition.WuppertalRouteDefinition"
local TRAIN = "/TrainingCentre_Route_Gameplay/Timetable/TC_Timetable.TC_Timetable"
local OSTEN = "/Wuppertal_Route_Gameplay/Timetable/WPH_Timetable.WPH_Timetable"
local epoch = 1800000000
local function value(x) return function() return x end end
local function text(s) return { ToString = value(s) } end
local function ref(s) return { GetObjectID = value({ GetAssetPathName = value(text(s)) }) } end
local function route(s) return { SoftObject = ref(s) } end
-- Real UE4SS can return two unequal userdata wrappers for the same UObject.
local function wrapper(o) return o and setmetatable({}, { __index = o }) end
local function obj(name, t)
    t = t or {}
    t.GetClass = value({ GetFName = value(text(name)) })
    t.GetFullName = value(name .. " " .. tostring(t))
    t.IsValid = function(self) return not self.dead end
    t.IsVisible = function(self) return not self.hidden end
    t.GetIsEnabled = function(self) return not self.disabled end
    t.IsInViewport = value(true)
    return t
end
local function button(action, prompt)
    local n = prompt and "2302" or "2"
    local b = obj(prompt and "SimplePromptButton_C" or "MainTileButton_C",
                  { TS2GameButton_277 = obj("Button"), Enabled = true, Blocked = false })
    b["BndEvt__TS2GameButton_277_K2Node_ComponentBoundEvent_" .. n .. "_OnButtonClickedEvent__DelegateSignature"] =
        function(self) assert(self == b) action() end
    return b
end

local function game(mode, request, auto)
    local osten = mode == "osten"
    local g = { now = 0, frame = 0, state = 3, level = "FrontendLevel", world = obj("World"),
                events = {}, profile = obj("Profile"), plays = 0, weather = osten and 2 or 1, time = "10:00",
                tag = 0, tags = osten and { "Hagen Hbf", "Wuppertal Hbf" } or { "Depot" },
                route = osten and WPH or TC, tt = osten and OSTEN or TRAIN }
    local function event(s) table.insert(g.events, s) end
    local function world() return g.world end
    local gi = obj("TS2GameInstance_BP_C", { GetWorld = world, GetGameInstanceState = function() return g.state end })
    local hud = obj("TS2FrontEndHUD_BP_C", { DialogWidgetStack = {},
        IsWaitingForGracePeriod = function() return g.grace end,
        GetTopMenuInStack = function(_, i) return ({ [0] = g.main, g.overlay, g.dialog })[i] end,
        IsStackEmpty = function(self, i) return self:GetTopMenuInStack(i) == nil end })
    g.hud, g.overlay = hud, obj("ButtonPromptWidget_C")
    g.pc = obj("Controller", { IsLocalPlayerController = value(true), GetWorld = function() return wrapper(g.world) end, GetHUD = value(hud),
        K2_GetPawn = function() return g.pawn end, GetDriverPawn = function() return g.driver end })
    local function screen(name)
        return obj(name, { bReadyForLoad = false, GetOwningPlayer = value(wrapper(g.pc)), GetWorld = function() return wrapper(g.world) end })
    end
    g.splash = screen("SplashScreenWidget_C")
    g.splash.GetCurrentSplashScreenIndex = function() return g.panel end
    g.splash.CanAdvance = function() return g.canAdvance end
    g.splash.ForwardPressed = function() event("splash" .. g.panel) end
    g.home, g.hub, g.routes = screen("HomeScreen_C"), screen("TrainingCentreHub_C"), screen("RouteSelectionMenu_C")
    g.main, g.home.HomeScreenGrid = g.home, obj("Grid")
    g.choice, g.foot = screen("GameplayChoiceWidget_C"), screen("OnFootMenu_C")
    local function select_route()
        hud.SelectedRoute = route(g.route)
        hud.SelectedTimetable = { SoftObject = ref(g.tt or "None"), RouteAsset = ref(g.ttRoute or g.route) }
    end
    g.home.TrainingButton = button(function() event("training") g.main = g.hub end)
    g.hub.OnFootButton = button(function() event("foot") select_route() g.main = g.foot end)
    local routesClass = obj("RouteSelectionMenu class")
    g.home.OpenMenu = function(_, c, back, overlay, stack, animate)
        assert(c == routesClass and back and not overlay and stack == 0 and animate)
        event("routes") g.main = g.routes return g.main
    end
    g.routes.FilteredRouteList = { route(TC), route(WPH:lower()) }
    g.tile = obj("ItemSelectionButton_C", { Index = 1 })
    g.routes.GetButtonForIndex = function(_, i, out) if i == 1 then out.Button = g.tile end end
    g.routes["Select Route"] = function(_, i)
        assert(i == 1) event("route" .. i) select_route()
        hud.DialogWidgetStack, g.dialog = { g.choice }, g.choice
    end
    g.choice.FreeRoamButton = button(function()
        event("free") g.main, g.dialog, hud.DialogWidgetStack = g.foot, nil, {}
    end)
    local foot = g.foot
    foot.bFreightHauler, foot.bSandboxMode, foot.bClearTimetable, foot.bIsLiveWeather = false, osten, osten, osten
    foot.DraggableRouteMapWidget = obj("Map", { RouteMapWidget = obj("RouteMap") })
    foot.StartAtButton = obj("Start", { GetSelectedOptionIndex = function() return g.tag end })
    foot.CustomEvent_4 = function(_, tag)
        assert(tag:ToString() == "Wuppertal Hbf" and g.weather == 0)
        event("station") if not g.rejectPlace then g.tag = 1 end
    end
    foot.TimeSliderWidget = obj("Time", { SetSelectedOption = function(_, t) g.time = t event(t) end,
                                         GetSelectedOption = function() return text(g.time) end })
    local settings = obj("UserSettings", { WeatherModeIndex = g.weather })
    foot.MainMenuWeatherEnvironmentSettings = obj("Weather", {
        ModeSlider = obj("Mode", { GetSelectedOptionIndex = function() return g.weather end,
            SetSelectedOptionIndex = function(_, i) event("weather" .. i) g.weather = i end }),
        UpdateMode = function() settings.WeatherModeIndex, foot.bIsLiveWeather = g.weather, g.weather == 2 end })
    foot.PlayNowButton = button(function()
        event("play") g.plays = g.plays + 1
        if g.clickError then error("exception after dispatch") end
    end, true)
    function g:travel()
        self.state, self.level, self.world = 4, osten and "WuppertalMap" or "TrainingCentreMap", obj("NewWorld")
        self.pawn = obj("DriverPawn", { IsPlayerControlled = value(true), IsDriving = value(false),
                                      GetAttachedSeatComponent = value(nil) })
        self.driver, self.sandbox = self.pawn, obj("Sandbox")
        -- as the game does it: Training says "driving" although the player stands
        self.gs = obj("GameState", { CurrentSettings = obj("Settings", { bSpawnDriving = not osten,
            SpawnLocationTag = text(self.tags[self.tag+1]), bSandboxMode = osten, bClearTimetable = osten }) })
        self.pc = obj("NewController", { IsLocalPlayerController = value(true), GetWorld = world,
            K2_GetPawn = function() return self.pawn end, GetDriverPawn = function() return wrapper(self.driver) end })
    end

    local libs = {
        GameplayStatics = { GetPlayerController = function(_, w, i) assert(w == g.world and i == 0) return g.pc end,
            GetCurrentLevelName = function(_, pc, remove) assert(pc == g.pc and remove) return text(g.level) end },
        KismetSystemLibrary = { GetFrameCount = function() return g.frame end,
            GetPathName = function(_, r) return text(r.path) end },
        TS2GameplayFunctionLibrary = { HasPendingDLC2 = function() return g.pending end,
            GetTS2GameUserSettings = value(settings), GetTS2GameState = function() return g.gs end,
            GetCurrentRoute = function() return obj("Route", { path = g.route }) end,
            GetSandboxManager = function() return g.sandbox end,
            GetTimetable = value(obj("Timetable", { GetTimetableRailVehicleCount = value(0) })) },
        PlayerProfileFunctionLibrary = { GetActivePlayerProfile = function() return g.profile end },
        UIFunctionLibrary = { IsFrontEndHUDLoaded = value(true), TryGetSelectedVehicle = function() return g.vehicle == true end,
            TryGetSelectedRoute = function(_, _, out) out.SoftObject = ref(g.route) return not g.lost end,
            TryGetSelectedTimetable = function(_, _, out)
                out.SoftObject, out.RouteAsset = hud.SelectedTimetable.SoftObject, hud.SelectedTimetable.RouteAsset
                return g.tt ~= nil and not g.noTimetable
            end },
        TS2MainMenuTimetableWidget = { FrontendGetSpawnPoints = function(_, menu, freight, out)
            assert(menu == foot and not freight)
            for i, tag in ipairs(g.tags) do out[i] = { get = value(text(tag)) } end
            return true
        end },
    }
    local env = setmetatable({ TSWMP_SOURCE = src .. "tswmp.lua", TSWMP_RUN_DIR = run, print = function() end,
        os = { clock = function() return g.now end, time = value(epoch), date = os.date, remove = os.remove },
        FindFirstOf = function(name) if name == "TS2GameInstance" then return gi end end,
        LoopInGameThreadWithDelay = function(ms, fn) assert(ms == 12) g.tick = fn end,
        StaticFindObject = function(p)
            if p == "/Game/Core/Assets/HUD/MenuScreens/FlowScreens/RouteSelectionMenu.RouteSelectionMenu_C" then return routesClass end
            local name = p:match("%.Default__(%w+)$")
            if name == "DLCManagementFunctionLibrary" then return nil end -- no list of add-ons: the menus are walked
            return obj(name, assert(libs[name], p))
        end }, { __index = _G })
    env.loadfile = function(p) return loadfile(p, "t", env) end
    write("auto.txt", auto or "0")
    write("cmd.txt", "0 stop") -- stale command should be ignored
    if mode then write("autoenter.txt", request or (mode .. " " .. (epoch + 300))) end
    assert(env.loadfile(src .. "loader.lua"))()
    assert(not read("autoenter.txt"), "request was not consumed")
    function g:advance(n, dt)
        for _ = 1, n or 1 do
            self.now = self.now + (dt or 0.25)
            if not self.freeze then self.frame = self.frame + 1 end
            assert(self.tick() == false)
        end
        self.log = read("mod.log")
        assert(not self.log:find("loader:", 1, true) and not self.log:find(" error:", 1, true), self.log)
    end
    function g:expect(s) assert(self.log:find(s, 1, true), "expected " .. s .. "\n" .. self.log) end
    function g:sequence(s) assert(table.concat(self.events, ",") == s, self.log) end
    return g
end

local passed = 0
local function test(name, fn)
    local ok, why = xpcall(fn, debug.traceback)
    local log = read("mod.log") or ""
    cleanup()
    assert(ok, name .. ": " .. tostring(why) .. "\n" .. log)
    passed = passed + 1
    print("ok   " .. name)
end
for _, mode in ipairs({ "trainingcentre", "osten" }) do
    test(mode .. ": async travel, no replay on Home or reload", function()
        local g = game(mode)
        g:advance(40)
        g:sequence(mode == "osten" and "routes,route1,free,weather0,station,12:00,play" or "training,foot,play")
        assert(g.plays == 1 and not g.log:find("OK "))
        g:travel()
        local pawn = g.pawn
        g.pawn = nil g:advance(2) g:expect("WAIT controlled driver pawn")
        g.pawn = pawn g:advance(2)
        g:expect(mode == "osten" and "OK WuppertalMap spawn=Wuppertal Hbf" or "OK TrainingCentreMap spawn=Depot")
        g.main, g.state, g.level = g.home, 3, "FrontendLevel"
        g:advance(20) write("cmd.txt", "1 reload") g:advance(20)
        assert(g.plays == 1 and not g.log:find("STOP"))
    end)
end
test("sandbox with empty timetable", function()
    local g = game("osten") g.tt = nil g:advance(30) g:expect("timetable=none (sandbox route only)")
    g:travel() g.sandbox = nil g:advance() g:expect("WAIT sandbox manager")
    g.sandbox = obj("Sandbox") g:advance() g:expect("OK WuppertalMap")
end)
test("splash, DLC, sign-in, profile, modal dialog and stable frames", function()
    local g = game("trainingcentre")
    g.state, g.main, g.panel, g.canAdvance = 0, g.splash, 0, true
    g:advance(3) g.panel, g.canAdvance = 1, false g:advance(3) g:sequence("")
    g.canAdvance = true g:advance(3) g.panel = 2 g:advance(3) g.panel = 3 g:advance(3) g.panel = 4 g:advance(3)
    g.state, g.main, g.pending = 1, g.home, true g:advance(3)
    g.state = 3 g:advance(3) g:expect("WAIT pending DLC")
    local profile = g.profile
    g.pending, g.profile = false, nil g:advance(3) g:expect("WAIT choose a profile")
    g.profile, g.dialog = profile, obj("Mandatory_C") g:advance(5) g:expect("WAIT dialog Mandatory_C")
    g.dialog, g.freeze = nil, true g:advance(6) g:sequence("splash1,splash3,splash4")
    g.freeze = false g:advance(1) g:sequence("splash1,splash3,splash4,training")
    g.tt = TRAIN:gsub("TC_Timetable", "TC_Timetable_Gen8") g:advance(20) g:expect("ACTION Play Now")
end)
local function reject(name, mode, change, expected, clicks)
    test(name, function()
        local g = game(mode) change(g) g:advance(35) g:expect("STOP") g:expect(expected)
        assert(g.plays == (clicks or 0))
        if not clicks then assert(not g.log:find("ACTION Play Now")) end
    end)
end
reject("missing DLC", "osten", function(g) g.routes.FilteredRouteList[2] = nil end, "Wuppertal missing")
reject("wrong route tile", "osten", function(g) g.tile.Index = 0 end, "tile unavailable")
reject("wrong route", "osten", function(g) g.route = TC end, "unexpected route")
reject("failed route lookup", "osten", function(g) g.lost = true end, "route lost")
reject("disabled tile", "trainingcentre", function(g) g.home.TrainingButton.Enabled = false end, "tile disabled")
reject("hidden Free Roam", "osten", function(g) g.choice.FreeRoamButton.hidden = true end, "hidden or disabled")
reject("blocked Play Now", "osten", function(g) g.foot.PlayNowButton.Blocked = true end, "Play Now blocked")
reject("missing sandbox flags", "osten", function(g) g.foot.bClearTimetable = false end, "Free Roam flags")
reject("vehicle pre-selected", "trainingcentre", function(g) g.vehicle = true end, "vehicle already selected")
reject("live weather in Training", "trainingcentre", function(g) g.foot.bIsLiveWeather = true end, "live weather")
reject("spawn selection failed", "osten", function(g) g.rejectPlace = true end, "selection changed")
reject("wrong timetable", "osten", function(g) g.tt = TRAIN end, "unexpected timetable")
reject("timetable belongs to another route", "osten", function(g) g.ttRoute = TC end, "timetable/route mismatch")
reject("stale timetable in HUD", "osten", function(g) g.noTimetable = true end, "missing or inconsistent timetable")
reject("no timetable in Training", "trainingcentre", function(g) g.tt = nil end, "missing or inconsistent timetable")
reject("profile changed", "osten", function(g) g:advance(1) g.profile = obj("Profile") end, "profile changed")
reject("manual menu change", "osten", function(g) g:advance(1) g.main = g.hub end, "unexpected menu")
reject("controller from another world", "osten", function(g)
    g.pc.GetWorld = value(obj("World")) g:advance() g:advance(1, 300)
end, "timeout: controller world")
reject("wrong menu owner", "trainingcentre", function(g)
    g.home.GetOwningPlayer = value(obj("Controller")) g:advance() g:advance(1, 300)
end, "timeout: menu owner")
reject("Home timeout", "osten", function(g) g.pending = true g:advance() g:advance(1, 300) end, "timeout: pending DLC")
reject("route list timeout", "osten", function(g) g.routes.FilteredRouteList = {} g:advance(8) g:advance(1, 46) end, "timeout: available routes")
reject("loading timeout", "osten", function(g) g:advance(25) g:advance(1, 301) end, "timeout:", 1)
reject("exception after click", "osten", function(g) g.clickError = true end, "exception after dispatch", 1)
reject("wrong world", "osten", function(g) g:advance(25) g:travel() g.level = "OtherMap" end, "wrong world", 1)
reject("player seated", "osten", function(g) g:advance(25) g:travel() g.pawn.IsDriving = value(true) end, "not on foot", 1)
reject("world flags changed", "osten", function(g) g:advance(25) g:travel() g.gs.CurrentSettings.bSandboxMode = false end, "flags in world", 1)
test("the bridge asking for the seat does not cancel", function()
    local g = game("osten") g:advance(3) write("cmd.txt", "1 me") g:advance(40)
    g:sequence("routes,route1,free,weather0,station,12:00,play") assert(not g.log:find("STOP"), g.log)
end)
for _, cmd in ipairs({ "stop", "reload" }) do
    test("cancel on " .. cmd, function()
        local g = game("osten") g:advance(3) write("cmd.txt", "1 " .. cmd) g:advance(30)
        g:expect("STOP: command " .. cmd) g:sequence("routes")
    end)
end
for _, request in ipairs({ "osten " .. (epoch-1), "osten " .. (epoch+301), "osten", "osten 1800000100\nextra", "unknown 1800000100" }) do
    test("invalid request: " .. request:gsub("\n", "/"), function()
        local g = game("osten", request) g:advance(30) g:sequence("") g:expect("autoenter STOP:")
    end)
end
test("auto physics conflict", function()
    local g = game("osten", nil, "1") g:advance(30) g:expect("auto physics must be off") g:sequence("")
end)
test("ordinary launch and late request on reload", function()
    local g = game() g:advance(10) write("autoenter.txt", "osten 1800000100")
    write("cmd.txt", "1 reload") g:advance(32) g:sequence("") assert(not g.log:find("autoenter"))
end)
print("PASS: " .. passed .. " cases")
