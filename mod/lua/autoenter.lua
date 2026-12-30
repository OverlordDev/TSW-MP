-- TSW7 build 27382530, UE4SS 30afe5ff. Called only on the game thread.
-- Keep only strings/numbers between polls: the frontend is destroyed on travel.
local destinations = {
    trainingcentre = {
        level = "TrainingCentreMap",
        route = "/TrainingCentre/RouteDefinition/TrainingCentreRouteDefinition.TrainingCentreRouteDefinition",
        timetable = "/TrainingCentre_Route_Gameplay/Timetable/TC_Timetable.TC_Timetable",
        gen8 = "/TrainingCentre_Route_Gameplay/Timetable/TC_Timetable_Gen8.TC_Timetable_Gen8",
    },
    osten = {
        level = "WuppertalMap",
        route = "/Wuppertal/RouteDefinition/WuppertalRouteDefinition.WuppertalRouteDefinition",
        timetable = "/Wuppertal_Route_Gameplay/Timetable/WPH_Timetable.WPH_Timetable",
        station = "Wuppertal Hbf", time = "12:00",
    },
}
local ROUTES = "/Game/Core/Assets/HUD/MenuScreens/FlowScreens/RouteSelectionMenu.RouteSelectionMenu_C"
local TILE = "BndEvt__TS2GameButton_277_K2Node_ComponentBoundEvent_2_OnButtonClickedEvent__DelegateSignature"
local PROMPT = "BndEvt__TS2GameButton_277_K2Node_ComponentBoundEvent_2302_OnButtonClickedEvent__DelegateSignature"
local MAIN, OVERLAY, DIALOG = 0, 1, 2
local screens = {
    home = "HomeScreen_C", hub = "TrainingCentreHub_C", routes = "RouteSelectionMenu_C",
    choice = "RouteSelectionMenu_C", weather = "OnFootMenu_C", place = "OnFootMenu_C", play = "OnFootMenu_C",
}
-- The HUD normally has persistent overlays even with no modal dialog open.
local overlays = { MainNavigationBar_C = true, MainMenuProfileHeader_C = true, TSWLogoImage_C = true,
                   ExitGameWidget_C = true, ButtonPromptWidget_C = true }

local function valid(o) return o ~= nil and o:IsValid() end
-- Repeated lookups can return unequal Lua wrappers for the same live UObject.
-- Compare full object paths (including outer and instance), never short class names.
local function same_object(a, b)
    return valid(a) and valid(b) and a:GetFullName() == b:GetFullName()
end
local function visible(o) return valid(o) and o:IsVisible() end
local function usable(o) return visible(o) and o:GetIsEnabled() end
local function class(o) return valid(o) and o:GetClass():GetFName():ToString() or "-" end
local function path(ref) return ref:GetObjectID():GetAssetPathName():ToString() end
local function same(a, b) return a:lower() == b:lower() end
local function library(name, module)
    local lib = StaticFindObject("/Script/" .. (module or "TS2Prototype") .. ".Default__" .. name)
    assert(valid(lib), "missing library " .. name)
    return lib
end

local function context()
    local gi = FindFirstOf("TS2GameInstance")
    if not valid(gi) then return nil, "game instance" end
    local world = gi:GetWorld()
    if not valid(world) then return nil, "world" end
    local statics = library("GameplayStatics", "Engine")
    local pc = statics:GetPlayerController(world, 0)
    if not valid(pc) or not pc:IsLocalPlayerController() then return nil, "local player controller" end
    if not same_object(pc:GetWorld(), world) then return nil, "controller world" end
    return { gi = gi, world = world, pc = pc, state = gi:GetGameInstanceState(),
             level = statics:GetCurrentLevelName(pc, true):ToString(),
             ts = library("TS2GameplayFunctionLibrary"), sys = library("KismetSystemLibrary", "Engine") }
end

local function top(hud, stack)
    if not hud:IsStackEmpty(stack) then return hud:GetTopMenuInStack(stack) end
end

local function frontend(c, stage)
    local hud = c.pc:GetHUD()
    if class(hud) ~= "TS2FrontEndHUD_BP_C" and class(hud) ~= "TS2FrontEndHUD" then
        return "frontend HUD (current: " .. class(hud) .. ")"
    end
    if c.ts:HasPendingDLC2(c.pc) then return "pending DLC" end
    if hud:IsWaitingForGracePeriod() then return "HUD transition" end
    for _, key in ipairs({ "BlockingWidget", "MasteryDialogWidget", "ControllerMethodDialogWidget" }) do
        local w = hud[key]
        if visible(w) and w:IsInViewport() then return key end
    end
    local overlay = top(hud, OVERLAY)
    if valid(overlay) and not overlays[class(overlay)] then return "overlay " .. class(overlay) end
    c.hud, c.main, c.dialog = hud, top(hud, MAIN), top(hud, DIALOG)
    if not hud:IsStackEmpty(DIALOG) then
        if stage ~= "choice" or class(c.dialog) ~= "GameplayChoiceWidget_C" or #hud.DialogWidgetStack ~= 1 then
            return "dialog " .. class(c.dialog)
        end
    elseif stage == "choice" then
        return "Free Roam dialog"
    end
    c.menu = stage == "choice" and c.dialog or c.main
    if not valid(c.main) or not usable(c.menu) then return "active menu " .. class(c.menu) end
    if not same_object(c.menu:GetOwningPlayer(), c.pc) then return "menu owner" end
    if not same_object(c.menu:GetWorld(), c.world) then return "menu world" end
    if c.state == 0 then return end
    c.ui = library("UIFunctionLibrary")
    if not c.ui:IsFrontEndHUDLoaded(c.pc) then return "HUD loading" end
    local profile = library("PlayerProfileFunctionLibrary"):GetActivePlayerProfile(c.pc)
    if not valid(profile) then return "choose a profile" end
    c.session = hud:GetFullName() .. "|" .. profile:GetFullName()
end

-- Call the button's own click event, which applies its Enabled/Blocked check
-- and dispatches the same delegate as a mouse click. Never broadcast directly.
local function check_button(button, kind)
    local prompt = kind == PROMPT
    assert(class(button) == (prompt and "SimplePromptButton_C" or "MainTileButton_C"), "wrong button class")
    assert(usable(button) and usable(button.TS2GameButton_277), "button hidden or disabled")
    if prompt then assert(button.Blocked == false, "Play Now blocked")
    else assert(button.Enabled == true, "tile disabled") end
end

local function route_index(menu, dest)
    local list, index = menu.FilteredRouteList, nil
    for i = 1, #list do
        if same(path(list[i].SoftObject), dest.route) then
            assert(index == nil, "duplicate Wuppertal route")
            index = i - 1 -- UE4SS TArray is 1-based, Blueprint selection is 0-based.
        end
    end
    assert(index ~= nil, "Wuppertal missing from available routes (DLC or filters)")
    local out = {}
    menu:GetButtonForIndex(index, out)
    local button = out.Button
    assert(class(button) == "ItemSelectionButton_C" and usable(button) and button.Index == index,
           "Wuppertal tile unavailable or index changed")
    return index
end

local function check_route(c, dest)
    local actual = path(c.hud.SelectedRoute.SoftObject)
    assert(same(actual, dest.route), "unexpected route " .. actual)
    local route = {}
    assert(c.ui:TryGetSelectedRoute(c.menu, route) and same(path(route.SoftObject), dest.route), "route lost")
end

local function check_timetable(c, dest)
    local tt = {}
    local selected = c.ui:TryGetSelectedTimetable(c.menu, tt)
    local cached = path(c.hud.SelectedTimetable.SoftObject)
    if selected == false then
        -- The no-vehicle branch of Select Route skips SetSelectedTimetable.
        -- Only OnFootMenu's empty Sandbox branch may load the route on its own.
        assert(dest.station and (cached == "None" or cached == ""), "missing or inconsistent timetable: " .. cached)
        return "none (sandbox route only)"
    end
    assert(selected == true and same(path(tt.SoftObject), cached) and same(path(tt.RouteAsset), dest.route),
           "timetable/route mismatch: " .. cached)
    assert(same(cached, dest.timetable) or (dest.gen8 and same(cached, dest.gen8)), "unexpected timetable: " .. cached)
    return cached
end

local function spawn_tags(menu)
    -- Array out parameters in this UE4SS revision contain RemoteUnrealParam.
    -- Copy FNames immediately; do not retain references to the output buffer.
    local out, tags = {}, {}
    assert(library("TS2MainMenuTimetableWidget"):FrontendGetSpawnPoints(menu, false, out), "no spawn points")
    for i = 1, #out do tags[i] = out[i]:get() end
    return tags
end

local function set_place(menu, dest)
    local tag
    for _, candidate in ipairs(spawn_tags(menu)) do
        if candidate:ToString() == dest.station then tag = candidate break end
    end
    assert(tag, "station unavailable: " .. dest.station)
    menu:CustomEvent_4(tag)
    menu.TimeSliderWidget:SetSelectedOption(dest.time)
end

local function check_world(c, dest)
    if c.state ~= 4 or c.level == "FrontendLevel" then return nil, "state=" .. c.state .. " level=" .. c.level end
    assert(c.level == dest.level, "wrong world: " .. c.level)
    local route, gs = c.ts:GetCurrentRoute(c.pc), c.ts:GetTS2GameState(c.pc)
    if not valid(route) or not valid(gs) or not valid(gs.CurrentSettings) then return nil, "world settings" end
    local actual = c.sys:GetPathName(route):ToString()
    assert(same(actual, dest.route), "loaded route: " .. actual)
    local settings, pawn = gs.CurrentSettings, c.pc:K2_GetPawn()
    if not valid(pawn) or not pawn:IsPlayerControlled() or not same_object(pawn, c.pc:GetDriverPawn()) then
        return nil, "controlled driver pawn"
    end
    -- The pawn itself says whether the player is on foot. Training keeps bSpawnDriving=true
    -- even after its "On Foot" button (seen in the game), so only Free Roam is held to it.
    assert(pawn:IsDriving() == false and not valid(pawn:GetAttachedSeatComponent()), "player is not on foot")
    assert(not dest.station or settings.bSpawnDriving == false, "spawned driving")
    local station = settings.SpawnLocationTag:ToString()
    local details = ""
    if dest.station then
        assert(settings.bSandboxMode == true and settings.bClearTimetable == true, "wrong Free Roam flags in world")
        assert(station == dest.station, "loaded spawn: " .. station)
        if not valid(c.ts:GetSandboxManager(c.pc)) then return nil, "sandbox manager" end
        -- A snapshot counts vehicles, including parked ones. It cannot establish whether AI runs.
        local timetable = c.ts:GetTimetable(c.pc)
        details = " timetableVehicles=" .. (valid(timetable) and tostring(timetable:GetTimetableRailVehicleCount()) or "n/a")
    end
    return c.level .. " spawn=" .. station .. " on foot; clearTimetable=" .. tostring(settings.bClearTimetable) .. details
end

return function(mode, log)
    local dest = assert(destinations[mode], "unknown auto-enter destination")
    local stage, started, deadline, poll = "home", os.clock(), nil, 0
    local session, previous, pinned, routeMenu, footMenu, firstFrame, since, lastReason
    local advanced = {}
    local function note(message)
        log(("autoenter %s +%.1fs %s: %s"):format(mode, os.clock() - started, stage, message))
    end
    local function wait(reason)
        firstFrame = nil
        if reason ~= lastReason then note("WAIT " .. reason) lastReason = reason end
    end
    local function move(c, nextStage, message)
        note("ACTION " .. message)
        previous, stage = c.main:GetFullName(), nextStage
        deadline = os.clock() + (stage == "loading" and 300 or 45)
        pinned, firstFrame, lastReason = nil, nil, nil
    end
    local function click(c, nextStage, message, button, kind)
        check_button(button, kind)
        move(c, nextStage, message)
        button[kind](button)
    end
    deadline = started + 300
    note("armed once")

    local function step(now)
        if now < poll then return end
        poll = now + 0.2
        assert(now < deadline, "timeout: " .. (lastReason or "screen did not settle"))
        local c, missing = context()
        if not c then return wait(missing) end
        if stage == "loading" then
            local result, reason = check_world(c, dest)
            if not result then return wait(reason) end
            note("OK " .. result)
            return true
        end
        assert(c.state ~= 4, "already in game; leaving controls alone")
        if c.level ~= "FrontendLevel" or (c.state ~= 3 and c.state ~= 0) then
            assert(stage == "home", "left frontend")
            return wait("state=" .. c.state .. " level=" .. c.level)
        end
        assert(c.state == 3 or stage == "home", "returned to splash")
        local blocked = frontend(c, stage)
        if blocked then return wait(blocked) end
        local menu = c.menu
        if c.state == 0 then
            if class(menu) ~= "SplashScreenWidget_C" then return wait("splash " .. class(menu)) end
            local i = menu:GetCurrentSplashScreenIndex()
            local key = menu:GetFullName() .. ":" .. i
            if (i == 1 or i == 3 or i == 4) and not advanced[key] and menu:CanAdvance() then
                advanced[key] = true
                note("ACTION splash " .. i)
                menu:ForwardPressed()
            else return wait("splash " .. i) end
            return
        end

        local id = c.main:GetFullName()
        assert(not session or session == c.session, "HUD or profile changed")
        if class(c.main) ~= screens[stage] then
            if stage == "home" and not pinned then return wait("Home (current: " .. class(c.main) .. ")") end
            if id == previous and not pinned then return wait(screens[stage]) end
            error("unexpected menu: " .. class(c.main), 0)
        end
        if stage == "home" and not visible(menu.HomeScreenGrid) then return wait("Home grid") end
        if routeMenu and (stage == "routes" or stage == "choice") then assert(id == routeMenu, "route menu replaced") end
        if footMenu then assert(id == footMenu, "on-foot menu replaced") end
        local key = id .. "|" .. menu:GetFullName()
        assert(not pinned or pinned == key, "active widget replaced")
        pinned, session = key, c.session
        -- OnWidgetOpen and Construct reset earlier selections. Require a stable
        -- active widget in at least two different rendered game frames.
        local frame = c.sys:GetFrameCount()
        if not firstFrame then firstFrame, since = frame, now return end
        if frame == firstFrame or now - since < 0.35 then return end
        assert(c.ui:TryGetSelectedVehicle(menu, {}) == false, "vehicle already selected")

        if stage == "home" then
            assert(menu.bReadyForLoad == false, "Home already loading")
            -- Direct native map launch: bypass RouteSelectionMenu / GameplayChoice / OnFootMenu clicks.
            -- Falls back to the legacy menu path if directload.lua or DLCManagementFunctionLibrary is unavailable.
            local dl_dir = (TSWMP_SOURCE and TSWMP_SOURCE:match("^(.*[/\\])")) or ""
            local ok_dl, dl = pcall(function() return assert(loadfile(dl_dir .. "directload.lua"))() end)
            if ok_dl and dl and dl.launch_from_frontend then
                local launched, info = dl.launch_from_frontend(c, dest, log)
                if launched then
                    move(c, "loading", "DIRECT " .. tostring(info))
                    return
                else
                    note("directload fallback (" .. tostring(info) .. ")")
                end
            end
            if mode == "trainingcentre" then
                click(c, "hub", "Training", menu.TrainingButton, TILE)
            else
                -- MainMenu hard-references this class. Do not load a map or set a DLC state.
                local widgetClass = StaticFindObject(ROUTES)
                assert(valid(widgetClass), "RouteSelectionMenu class unavailable")
                move(c, "routes", "open route selection")
                local opened = menu:OpenMenu(widgetClass, true, false, MAIN, true)
                assert(class(opened) == screens.routes, "route selection failed to open")
                routeMenu = opened:GetFullName()
            end
        elseif stage == "hub" then
            assert(menu.bReadyForLoad == false, "Training already loading")
            click(c, "weather", "On Foot", menu.OnFootButton, TILE)
        elseif stage == "routes" then
            if #menu.FilteredRouteList == 0 then return wait("available routes") end
            local index = route_index(menu, dest)
            move(c, "choice", "Wuppertal index=" .. index)
            menu["Select Route"](menu, index)
        elseif stage == "choice" then
            check_route(c, dest)
            click(c, "weather", "Free Roam", menu.FreeRoamButton, TILE)
        else
            check_route(c, dest)
            assert(menu.bFreightHauler == false and menu.bReadyForLoad == false, "freight or load already pending")
            if dest.station then
                assert(menu.bSandboxMode == true and menu.bClearTimetable == true, "Free Roam flags missing")
            end
            local weather, settings = menu.MainMenuWeatherEnvironmentSettings, c.ts:GetTS2GameUserSettings()
            if not valid(weather) or not valid(weather.ModeSlider) or not valid(settings) then return wait("weather menu") end
            local index = weather.ModeSlider:GetSelectedOptionIndex()
            if stage == "weather" then
                footMenu = id
                if not dest.station then
                    move(c, "play", "keep Training defaults")
                else
                    assert(index == 0 or usable(weather.ModeSlider), "weather mode disabled")
                    move(c, "place", "weather mode 0 (was " .. index .. ")")
                    if index ~= 0 then
                        weather.ModeSlider:SetSelectedOptionIndex(0)
                        if settings.WeatherModeIndex ~= 0 then weather:UpdateMode() end
                    end
                end
                return
            end
            assert((index == 0 or (not dest.station and index == 1)) and settings.WeatherModeIndex == index
                   and menu.bIsLiveWeather == false, "live weather or weather setting mismatch")
            if not valid(menu.StartAtButton) or not valid(menu.TimeSliderWidget) then return wait("spawn/time controls") end
            if stage == "place" then
                local map = menu.DraggableRouteMapWidget
                if not valid(map) or not valid(map.RouteMapWidget) then return wait("route map") end
                move(c, "play", dest.station .. " " .. dest.time)
                set_place(menu, dest)
                return
            end
            local tags, i = spawn_tags(menu), menu.StartAtButton:GetSelectedOptionIndex()
            assert(i >= 0 and i < #tags, "spawn index out of range")
            local tag, time = tags[i + 1]:ToString(), menu.TimeSliderWidget:GetSelectedOption():ToString()
            assert(tag ~= "" and tag ~= "None" and time:match("^%d%d:%d%d$"), "empty spawn/time")
            if dest.station then assert(tag == dest.station and time == dest.time, "selection changed: " .. tag .. " " .. time) end
            local timetable = check_timetable(c, dest)
            click(c, "loading", "Play Now " .. tag .. " " .. time .. " timetable=" .. timetable, menu.PlayNowButton, PROMPT)
        end
    end

    -- Terminal even if a widget throws after having already dispatched a click.
    local done = false
    return function(now)
        if done then return true end
        local ok, result = pcall(step, now)
        done = not ok or result == true
        if not ok then note("STOP " .. tostring(result)) end
        return done
    end
end
