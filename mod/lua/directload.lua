-- Direct native map launch for TSW7 (no UI menu clicking).
-- Uses TSW7's own C++ pipeline (DLCManagementFunctionLibrary + UIFunctionLibrary +
-- DriveModeSettings + TS2MainMenuWidget:Load) so auto-enter on startup AND future
-- server-browser "Connect" actions jump straight onto any route/station/time in one step.

local DESTINATIONS = {
    trainingcentre = {
        level = "TrainingCentreMap",
        route = "/TrainingCentre/RouteDefinition/TrainingCentreRouteDefinition.TrainingCentreRouteDefinition",
        timetable = "/TrainingCentre_Route_Gameplay/Timetable/TC_Timetable.TC_Timetable",
        gen8 = "/TrainingCentre_Route_Gameplay/Timetable/TC_Timetable_Gen8.TC_Timetable_Gen8",
        sandbox = false,
        clear_timetable = false,
    },
    osten = {
        level = "WuppertalMap",
        route = "/Wuppertal/RouteDefinition/WuppertalRouteDefinition.WuppertalRouteDefinition",
        timetable = "/Wuppertal_Route_Gameplay/Timetable/WPH_Timetable.WPH_Timetable",
        station = "Wuppertal Hbf",
        time = "12:00",
        sandbox = true,
        clear_timetable = true,
    },
}

local function valid(o) return o ~= nil and o:IsValid() end
local function same(a, b) return type(a) == "string" and type(b) == "string" and a:lower() == b:lower() end
local function lib(name, mod)
    local o = StaticFindObject("/Script/" .. (mod or "TS2Prototype") .. ".Default__" .. name)
    return valid(o) and o or nil
end

local function soft_ref_for(sys, asset_path)
    local sp = sys:MakeSoftObjectPath(asset_path)
    return sys:Conv_SoftObjPathToSoftObjRef(sp)
end

local function find_cached_route(dlc, sys, ctx, route_path)
    local sref = soft_ref_for(sys, route_path)
    local out = {}
    local ok = dlc:FindCachedRoute(ctx, sref, out)
    if not ok then return nil, nil, "FindCachedRoute returned false for " .. route_path end
    local content = out.RouteDefinition ~= nil and out or out.OutFoundContent
    local rdef = content and content.RouteDefinition
    if not rdef then return nil, nil, "FindCachedRoute missing RouteDefinition" end
    return rdef, sref, nil
end

local function parse_hhmm(raw)
    if type(raw) ~= "string" then return 12, 0 end
    local h, m = raw:match("^(%d%d?):(%d%d)$")
    h, m = tonumber(h), tonumber(m)
    if h and m and h >= 0 and h <= 23 and m >= 0 and m <= 59 then return h, m end
    return 12, 0
end

local function find_main_menu_widget(hud)
    -- Stack 0 = MAIN. HomeScreen_C (and most frontend main screens) inherit from TS2MainMenuWidget.
    if valid(hud) and not hud:IsStackEmpty(0) then
        local top = hud:GetTopMenuInStack(0)
        if valid(top) then return top end
    end
    local home = FindFirstOf("HomeScreen_C")
    if valid(home) then return home end
    local any = FindFirstOf("TS2MainMenuWidget")
    if valid(any) then return any end
    return nil
end

-- Execute a direct native load from FrontendLevel (state == 3) straight onto dest.
-- Returns true, summary OR false, reason.
local function launch_from_frontend(c, dest, log)
    local sys = c.sys or lib("KismetSystemLibrary", "Engine")
    local dlc = lib("DLCManagementFunctionLibrary")
    local ui  = c.ui or lib("UIFunctionLibrary")
    local ts  = c.ts or lib("TS2GameplayFunctionLibrary")
    if not (valid(sys) and valid(dlc) and valid(ui) and valid(ts)) then
        return false, "missing engine libraries"
    end

    local menu = (valid(c.main) and c.main) or find_main_menu_widget(c.hud)
    if not valid(menu) then return false, "no TS2MainMenuWidget active" end

    -- 1. Resolve CachedRouteDefinition directly from DLC registry (no RouteSelectionMenu needed).
    local ok_r, rdef, sref, rerr = pcall(find_cached_route, dlc, sys, c.pc, dest.route)
    if not ok_r then return false, "FindCachedRoute error: " .. tostring(rdef) end
    if not rdef then return false, rerr or "route not found in DLC cache" end

    -- 2. Select route directly in UIFunctionLibrary (clearing any stale train/timetable selection).
    local ok_sel, sel_err = pcall(function()
        ui:DeselectOption(c.pc, 7) -- ESelectedOptionType::All
        ui:SetSelectedRoute(c.pc, rdef)
    end)
    if not ok_sel then return false, "SetSelectedRoute failed: " .. tostring(sel_err) end

    -- 3. Mount/load route DLC synchronously (exact same C++ call OnFootMenu.StartLevel uses).
    local is_sandbox = dest.sandbox ~= false and dest.station ~= nil
    local loaded_tt = false
    if not is_sandbox then
        pcall(function()
            local out_tt = {}
            if dlc:GetCachedDefaultTimetableForRoute(c.pc, sref, out_tt) then
                local tt = out_tt.RouteAsset ~= nil and out_tt or out_tt.OutCachedTimetable
                if tt then
                    ui:SetSelectedTimetable(c.pc, tt)
                    loaded_tt = dlc:RequestContentLoadForTimetableOnlySynchronous(c.pc, tt) == true
                end
            end
        end)
    end
    if not loaded_tt then
        local cat = is_sandbox and 3 or 1 -- 3=StandaloneRouteSetActive, 1=RouteWithExpansions
        local ok_dlc, dlc_err = pcall(function()
            dlc:RequestContentLoadSynchronous(c.pc, sref, cat, 1, 0) -- Complete, Automatic
        end)
        if not ok_dlc then return false, "RequestContentLoadSynchronous failed: " .. tostring(dlc_err) end
    end

    -- 4. Populate DriveModeSettings directly (no OnFootMenu sliders or map widgets).
    local dms = nil
    pcall(function() dms = menu:GetDriveModeSettings() end)
    if not valid(dms) then pcall(function() dms = c.gi.FrontEndDriveModeSettings end) end
    if not valid(dms) then return false, "DriveModeSettings unavailable" end

    local hh, mm = parse_hhmm(dest.time)
    local day, month, year = dest.day or 15, dest.month or 6, dest.year or 2026
    pcall(function()
        local us = ts:GetTS2GameUserSettings()
        if valid(us) and is_sandbox then us.WeatherModeIndex = 0 end
        dms.bUseLiveWeather = false
        pcall(function() menu:SetIsLiveWeather(false) end)
    end)

    pcall(function()
        menu:SetDriveModeSettingsTimeAndDate(hh, mm, 0, day, month, year)
    end)

    if dest.station then
        pcall(function() dms.SpawnLocationTag = dest.station end)
    end

    local ok_app, app_err = pcall(function()
        ui:ApplySelectionToSettings(c.pc, dms, 7) -- ESelectedOptionType::All
    end)
    if not ok_app then return false, "ApplySelectionToSettings failed: " .. tostring(app_err) end

    -- Re-apply Free Roam / on-foot flags AFTER ApplySelectionToSettings (matching OnFootMenu.StartLevel).
    pcall(function()
        dms.bSpawnDriving = false
        dms.bUseLiveWeather = false
        if is_sandbox then
            dms.bSandboxMode = true
            dms.bClearTimetable = dest.clear_timetable ~= false
            if dest.station then dms.SpawnLocationTag = dest.station end
        end
    end)

    -- Ensure the loading screen auto-completes without waiting for a manual keypress.
    pcall(function()
        local lss = c.gi.CurrentLoadingScreenSettings
        if lss then
            lss.bAutoCompleteWhenLoadingCompletes = true
            lss.bWaitForManualStop = false
            lss.bUseLoadingWidget = true
        end
    end)

    -- Verify DriveModeSettings actually resolved the RouteDefinition before loading.
    local ok_rt, loaded_route = pcall(function() return dms:GetRoute() end)
    if not ok_rt or not valid(loaded_route) then
        return false, "DriveModeSettings.GetRoute() invalid after ApplySelectionToSettings"
    end
    local actual_route = sys:GetPathName(loaded_route):ToString()
    if not same(actual_route, dest.route) then
        return false, "DriveModeSettings route mismatch: " .. tostring(actual_route)
    end

    -- 5. Set Driver mode, clear Frontend UI stacks, and trigger native TS2MainMenuWidget:Load()!
    local ok_go, go_err = pcall(function()
        c.gi:SetCurrentPlayerMode(1) -- EPlayerMode::Driver
        if valid(c.hud) then c.hud:ClearStacks() end
        c.pc:SetViewportControlMode(1)
        menu:Load()
    end)
    if not ok_go then return false, "TS2MainMenuWidget:Load failed: " .. tostring(go_err) end

    local info = string.format("direct load %s spawn=%s time=%02d:%02d sandbox=%s clearTT=%s",
        dest.level or actual_route, tostring(dest.station or "default"), hh, mm,
        tostring(is_sandbox), tostring(dms.bClearTimetable))
    if log then log("directload: " .. info) end
    return true, info
end

local M = {
    destinations = DESTINATIONS,
    launch_from_frontend = launch_from_frontend,
}

-- Optional integration with tswmp.lua commands (loaddiag + directload).
function M.register(commands, api)
    local log = api.log
    local pending = nil -- { dest, stage, started, next_poll, menu_requested }

    local function build_dest(route_arg, station_arg, time_arg)
        local key = (route_arg or "osten"):lower()
        local base = DESTINATIONS[key]
        local d = {}
        if base then
            for k, v in pairs(base) do d[k] = v end
        elseif route_arg and route_arg:sub(1, 1) == "/" then
            d.route = route_arg
            d.level = nil
            d.sandbox = true
            d.clear_timetable = true
            d.time = "12:00"
        else
            error("unknown route '" .. tostring(route_arg) .. "' (use osten, trainingcentre, or /Pkg/RouteDefinition.Asset)", 0)
        end
        if station_arg and station_arg ~= "-" then
            d.station = station_arg:gsub("_", " ")
        end
        if time_arg and time_arg:match("^%d%d?:%d%d$") then
            d.time = time_arg
        end
        return d
    end

    -- Read-only diagnostic: inspect active DriveModeSettings and test FindCachedRoute without side effects.
    function commands.loaddiag(route_arg)
        local gi = FindFirstOf("TS2GameInstance")
        local statics = lib("GameplayStatics", "Engine")
        local sys = lib("KismetSystemLibrary", "Engine")
        local dlc = lib("DLCManagementFunctionLibrary")
        local ts = lib("TS2GameplayFunctionLibrary")
        local world = valid(gi) and gi:GetWorld() or nil
        local pc = (valid(world) and valid(statics)) and statics:GetPlayerController(world, 0) or nil
        local state = valid(gi) and gi:GetGameInstanceState() or -1
        local lvl = (valid(pc) and valid(statics)) and statics:GetCurrentLevelName(pc, true):ToString() or "?"
        log(string.format("loaddiag: state=%s level=%s", tostring(state), lvl))

        local dms = valid(gi) and (valid(gi.CurrentDriveModeSettings) and gi.CurrentDriveModeSettings or gi.FrontEndDriveModeSettings) or nil
        if valid(dms) then
            pcall(function()
                local rt = dms:GetRoute()
                local tt = dms:GetTimetable()
                local rpath = valid(rt) and sys:GetPathName(rt):ToString() or "nil"
                local tpath = valid(tt) and sys:GetPathName(tt):ToString() or "nil"
                log(string.format("loaddiag dms: route=%s tt=%s spawn='%s' driving=%s sandbox=%s clearTT=%s liveW=%s wOver=%s sbClass=%s",
                    rpath, tpath, tostring(dms.SpawnLocationTag:ToString()),
                    tostring(dms.bSpawnDriving), tostring(dms.bSandboxMode), tostring(dms.bClearTimetable),
                    tostring(dms.bUseLiveWeather), tostring(dms.WeatherSettingsOverriden),
                    valid(dms.SandboxManagerClass) and dms.SandboxManagerClass:GetFName():ToString() or "nil"))
            end)
        else
            log("loaddiag dms: nil")
        end

        if valid(pc) and valid(dlc) and valid(sys) then
            local key = (route_arg or "osten"):lower()
            local rpath = (DESTINATIONS[key] and DESTINATIONS[key].route) or route_arg
            local ok_f, rdef, _, err = pcall(find_cached_route, dlc, sys, pc, rpath)
            if ok_f and rdef then
                local ok_s, sp = pcall(function() return rdef.SoftObject:GetObjectID():GetAssetPathName():ToString() end)
                local ok_n, nm = pcall(function() return rdef.StatTrackingName:ToString() end)
                log(string.format("loaddiag FindCachedRoute(%s): OK stat=%s soft=%s",
                    key, ok_n and tostring(nm) or "?", ok_s and tostring(sp) or "?"))
            else
                log(string.format("loaddiag FindCachedRoute(%s): FAIL %s", key, tostring(err or rdef)))
            end
        end
    end

    -- Usage: directload <osten|trainingcentre|/Route/Path> [Station_With_Underscores] [HH:MM]
    -- Jumps straight onto the map from FrontendLevel (or returns to Frontend first if currently in-game).
    function commands.directload(route_arg, station_arg, time_arg)
        local dest = build_dest(route_arg, station_arg, time_arg)
        pending = { dest = dest, started = os.clock(), next_poll = 0, menu_requested = false }
        log(string.format("directload: queued %s station=%s time=%s",
            dest.route, tostring(dest.station or "default"), tostring(dest.time or "default")))
    end

    local runner = {}
    function runner.step(now)
        if not pending or now < pending.next_poll then return end
        pending.next_poll = now + 0.25
        if now - pending.started > 120 then
            log("directload: timeout after 120s")
            pending = nil
            return
        end
        local gi = FindFirstOf("TS2GameInstance")
        local statics = lib("GameplayStatics", "Engine")
        local sys = lib("KismetSystemLibrary", "Engine")
        local ui = lib("UIFunctionLibrary")
        local ts = lib("TS2GameplayFunctionLibrary")
        if not (valid(gi) and valid(statics) and valid(sys) and valid(ui) and valid(ts)) then return end
        local world = gi:GetWorld()
        if not valid(world) then return end
        local pc = statics:GetPlayerController(world, 0)
        if not valid(pc) or not pc:IsLocalPlayerController() then return end
        local state = gi:GetGameInstanceState()
        local level = statics:GetCurrentLevelName(pc, true):ToString()

        -- If currently in-game (state == 4), return to FrontendLevel first, then direct-load.
        if state == 4 and level ~= "FrontendLevel" then
            if not pending.menu_requested then
                pending.menu_requested = true
                log("directload: returning to FrontendLevel from " .. level)
                pcall(function() gi:LoadMainMenu(true, true, 3) end)
            end
            return
        end

        if state == 3 and level == "FrontendLevel" then
            if ts:HasPendingDLC2(pc) or not ui:IsFrontEndHUDLoaded(pc) then return end
            local hud = pc:GetHUD()
            if not valid(hud) or hud:IsWaitingForGracePeriod() then return end
            local main = find_main_menu_widget(hud)
            if not valid(main) then return end
            local c = { gi = gi, world = world, pc = pc, hud = hud, main = main, ui = ui, ts = ts, sys = sys, state = state, level = level }
            local ok, info = launch_from_frontend(c, pending.dest, log)
            if ok then
                pending = nil
            else
                log("directload: failed (" .. tostring(info) .. ")")
                pending = nil
            end
        end
    end

    function runner.clear()
        pending = nil
    end

    return runner
end

return M
