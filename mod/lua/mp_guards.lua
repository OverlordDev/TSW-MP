-- Multiplayer runtime guards for TSW7:
-- 1. Anti-Pause: keeps the simulation world running when Esc / Pause Menu / Map is opened
--    (GameModeBase.bPauseable = false + SetGamePaused hook + unpause safeguard), so
--    multiplayer trains never freeze while a player opens the menu or map.
-- 2. Anti-SPAD / Mission-Fail Kick-Out: clears SignalAspectBase CDO bSPAD = false (restored
--    cleanly on unload), clears NetworkSignalProperty.bSPAD, and guards ScenarioManagerActor
--    failure callbacks so passing a red signal does NOT fail the run or boot the player off
--    the route — the server logs & announces the SPAD in F6 chat instead.
--
-- Hot-reload safe: loader.lua loads the new tswmp.lua BEFORE calling old.revert_all().
-- Using TSWMP_MP_GUARDS_OWNER + persistent saved-value tables ensures hot-reloads keep
-- the guards continuously armed and preserve the true original engine values for clean unload.

return function(commands, api)
    local log, valid = api.log, api.valid
    local active = true
    local my_token = {}
    TSWMP_MP_GUARDS_OWNER = my_token
    TSWMP_MP_GUARDS_ACTIVE = true
    TSWMP_MP_SAVED_PAUSEABLE = TSWMP_MP_SAVED_PAUSEABLE or {}
    TSWMP_MP_SAVED_SPAD = TSWMP_MP_SAVED_SPAD or {}

    local saved_bPauseable = TSWMP_MP_SAVED_PAUSEABLE
    local saved_bSPAD = TSWMP_MP_SAVED_SPAD
    local next_sweep = 0
    local next_pause_check = 0
    local last_world = nil
    local said = {}

    local function note(key, msg)
        if said[key] ~= msg then
            said[key] = msg
            log("mp_guards: " .. msg)
        end
    end

    local function gameplay_statics()
        return StaticFindObject("/Script/Engine.Default__GameplayStatics")
    end

    local function clear_cdo_spad(cdo)
        if not valid(cdo) then return false end
        local ok, fname = pcall(function() return cdo:GetFullName() end)
        if not ok or not fname then return false end
        local ok2, val = pcall(function() return cdo.bSPAD end)
        if not ok2 or val ~= true then return false end
        local ok3 = pcall(function() cdo.bSPAD = false end)
        if ok3 then
            if not saved_bSPAD[fname] then
                saved_bSPAD[fname] = { obj = cdo, orig = true }
                log("mp_guards: disabled native SPAD kick on " .. fname)
            else
                saved_bSPAD[fname].obj = cdo
            end
            return true
        end
        return false
    end

    local function cdo_from_class(cls)
        if not valid(cls) then return nil end
        local ok, full = pcall(function() return cls:GetFullName() end)
        if not ok or type(full) ~= "string" then return nil end
        -- "BlueprintGeneratedClass /Pkg/Path/Asset.Asset_C" -> "/Pkg/Path/Asset.Default__Asset_C"
        local pkg, cname = full:match("%s+([^%s]+)%." .. "([^%.%s]+)$")
        if not pkg or not cname then return nil end
        local cdo = StaticFindObject(pkg .. ".Default__" .. cname)
        return valid(cdo) and cdo or nil
    end

    local function disarm_scenario_fail(mgr)
        if not valid(mgr) then return end
        pcall(function()
            local was_failed = (mgr.bObjectiveFailed == true)
            if was_failed then
                mgr.bObjectiveFailed = false
                note("sc_fail", "suppressed ScenarioManagerActor.bObjectiveFailed")
            end
            if mgr.bIsPlayerOutOfBounds == true then
                mgr.bIsPlayerOutOfBounds = false
            end
            -- EScenarioManagerState: 3 = CheckActions, 4 = PlayOutro, 5 = Outro
            if was_failed and (mgr.State == 4 or mgr.State == 5) then
                mgr.State = 3
                note("sc_state", "reverted ScenarioManagerActor.State back to CheckActions")
            end
        end)
    end

    local function sweep_spad_aspects()
        local cleared = 0
        -- 1. Known Osten stop/caution aspect CDOs
        for _, base in ipairs({ "Asp_Hp0", "Asp_Hp00", "Asp_Hp0_Sh1", "Asp_Sh0", "Asp_Sh1", "Asp_Vr0", "Asp_Ks0", "Asp_Hp1", "Asp_Hp2" }) do
            local cdo = StaticFindObject("/Wuppertal/RailNetwork/Signals/Aspects/" .. base .. ".Default__" .. base .. "_C")
            if clear_cdo_spad(cdo) then cleared = cleared + 1 end
        end
        -- 2. Any SignalAspectBase class currently active on loaded signals (works on ALL routes/DLCs)
        local seen_cls = {}
        for _, c in ipairs(FindAllOf("NetworkSignalComponent") or {}) do
            if valid(c) and not c:GetFullName():find("Default__", 1, true) then
                pcall(function()
                    local asp = c:GetSignalAspect()
                    if valid(asp) then
                        local fn = asp:GetFullName()
                        if not seen_cls[fn] then
                            seen_cls[fn] = true
                            local cdo = cdo_from_class(asp)
                            if clear_cdo_spad(cdo) then cleared = cleared + 1 end
                        end
                    end
                    local out = {}
                    if c:GetSignalModel(out) and valid(out.SignalModel) then
                        local m = out.SignalModel
                        if m.bSPAD == true then m.bSPAD = false end
                    end
                end)
            end
        end
        -- 3. Any directly enumerated SignalAspectBase objects / CDOs
        for _, obj in ipairs(FindAllOf("SignalAspectBase") or {}) do
            if clear_cdo_spad(obj) then cleared = cleared + 1 end
        end
        -- 4. Any NetworkSignalProperty with bSPAD latched
        for _, prop in ipairs(FindAllOf("NetworkSignalProperty") or {}) do
            if valid(prop) and not prop:GetFullName():find("Default__", 1, true) then
                pcall(function()
                    if prop.bSPAD == true then prop.bSPAD = false end
                end)
            end
        end
        -- 5. Keep ScenarioManagerActor out of failed state
        for _, mgr in ipairs(FindAllOf("ScenarioManagerActor") or {}) do
            if valid(mgr) and not mgr:GetFullName():find("Default__", 1, true) then
                disarm_scenario_fail(mgr)
            end
        end
        return cleared
    end

    local function enforce_no_pause()
        local gm = FindFirstOf("TS2GameMode")
        if not valid(gm) then gm = FindFirstOf("GameModeBase") end
        if valid(gm) then
            pcall(function()
                local fn = gm:GetFullName()
                if gm.bPauseable == true then
                    gm.bPauseable = false
                    if not saved_bPauseable[fn] then
                        saved_bPauseable[fn] = { obj = gm, orig = true }
                        note("gm_" .. fn, "disabled world pause (GameMode.bPauseable=false)")
                    else
                        saved_bPauseable[fn].obj = gm
                    end
                end
            end)
        end

        local pc = FindFirstOf("TS2PrototypePlayerController")
        if valid(pc) then
            pcall(function()
                local gs = gameplay_statics()
                if valid(gs) and gs:IsGamePaused(pc) then
                    gs:SetGamePaused(pc, false)
                    note("unpaused", "unpaused world (multiplayer live simulation)")
                end
            end)
        end
    end

    -- Install UE4SS hooks once per game lifetime; gated by TSWMP_MP_GUARDS_ACTIVE.
    local function install_hooks()
        if TSWMP_MP_HOOKS_INSTALLED then return end
        TSWMP_MP_HOOKS_INSTALLED = true

        -- Intercept Blueprint SetGamePaused(WorldContext, true) -> force false in multiplayer.
        local ok_p, err_p = pcall(function()
            RegisterHook("/Script/Engine.GameplayStatics:SetGamePaused", function(_, _, bPaused)
                if not TSWMP_MP_GUARDS_ACTIVE then return end
                pcall(function()
                    if bPaused and bPaused:get() == true then
                        bPaused:set(false)
                    end
                end)
            end)
        end)
        log("mp_guards: hook SetGamePaused -> " .. (ok_p and "ok" or tostring(err_p)))

        -- Guard against native SPAD / scenario failure paths if any non-CDO route fires.
        local ok_s, err_s = pcall(function()
            RegisterHook("/Script/TS2Prototype.ScenarioManagerActor:OnAnySPAD", function(self, _, _, isFirst)
                if not TSWMP_MP_GUARDS_ACTIVE then return end
                pcall(function()
                    if isFirst and isFirst:get() == true then isFirst:set(false) end
                end)
                pcall(function()
                    local mgr = self:get()
                    if valid(mgr) then
                        mgr.bObjectiveFailed = false
                        if mgr.State == 4 or mgr.State == 5 then mgr.State = 3 end
                    end
                end)
                log("mp_guards: intercepted ScenarioManagerActor:OnAnySPAD (suppressed fail)")
            end)
        end)
        log("mp_guards: hook OnAnySPAD -> " .. (ok_s and "ok" or tostring(err_s)))

        local ok_f, err_f = pcall(function()
            RegisterHook("/Script/TS2Prototype.ScenarioManagerActor:OnFailure", function(self)
                if not TSWMP_MP_GUARDS_ACTIVE then return end
                pcall(function()
                    local mgr = self:get()
                    if valid(mgr) then
                        mgr.bObjectiveFailed = false
                        if mgr.State == 4 or mgr.State == 5 then mgr.State = 3 end
                    end
                end)
                log("mp_guards: intercepted ScenarioManagerActor:OnFailure (suppressed fail)")
            end)
        end)
        log("mp_guards: hook OnFailure -> " .. (ok_f and "ok" or tostring(err_f)))

        local ok_af, err_af = pcall(function()
            RegisterHook("/Script/TS2Prototype.ScenarioManagerActor:OnActionFailure", function(self)
                if not TSWMP_MP_GUARDS_ACTIVE then return end
                pcall(function()
                    local mgr = self:get()
                    if valid(mgr) then
                        mgr.bObjectiveFailed = false
                        if mgr.State == 4 or mgr.State == 5 then mgr.State = 3 end
                    end
                end)
                log("mp_guards: intercepted ScenarioManagerActor:OnActionFailure (suppressed fail)")
            end)
        end)
        log("mp_guards: hook OnActionFailure -> " .. (ok_af and "ok" or tostring(err_af)))
    end

    install_hooks()

    local guards = {}

    function guards.step(now)
        if not active then return end
        TSWMP_MP_GUARDS_ACTIVE = true
        if now >= next_pause_check then
            next_pause_check = now + 0.08
            pcall(enforce_no_pause)
        end
        if now >= next_sweep then
            next_sweep = now + 2.0
            pcall(function()
                local pc = FindFirstOf("TS2PrototypePlayerController")
                local wname = valid(pc) and pc:GetFullName() or nil
                if wname ~= last_world then
                    last_world = wname
                end
                sweep_spad_aspects()
            end)
        end
    end

    function guards.clear(why)
        active = false
        -- If a newer tswmp.lua already loaded and claimed ownership (hot-reload),
        -- do NOT disarm hooks or restore engine flags underneath the new instance.
        if TSWMP_MP_GUARDS_OWNER ~= my_token then return end
        TSWMP_MP_GUARDS_ACTIVE = false
        TSWMP_MP_GUARDS_OWNER = nil
        for _, entry in pairs(saved_bPauseable) do
            if valid(entry.obj) then pcall(function() entry.obj.bPauseable = entry.orig end) end
        end
        TSWMP_MP_SAVED_PAUSEABLE = {}
        saved_bPauseable = TSWMP_MP_SAVED_PAUSEABLE
        for _, entry in pairs(saved_bSPAD) do
            if valid(entry.obj) then pcall(function() entry.obj.bSPAD = entry.orig end) end
        end
        TSWMP_MP_SAVED_SPAD = {}
        saved_bSPAD = TSWMP_MP_SAVED_SPAD
        if why then log("mp_guards: restored engine defaults (" .. why .. ")") end
    end

    function commands.mpguards()
        local gm = FindFirstOf("TS2GameMode")
        if not valid(gm) then gm = FindFirstOf("GameModeBase") end
        local pc = FindFirstOf("TS2PrototypePlayerController")
        local gs = gameplay_statics()
        local hud = FindFirstOf("TS2GameHUDWidget")
        local mgr = FindFirstOf("ScenarioManagerActor")
        local gm_name = valid(gm) and gm:GetFName():ToString() or "nil"
        local pauseable = valid(gm) and tostring(gm.bPauseable) or "nil"
        local paused = (valid(pc) and valid(gs)) and tostring(gs:IsGamePaused(pc)) or "nil"
        local hud_paused = valid(hud) and tostring(hud.GamePaused) or "nil"
        local sc_state = valid(mgr) and tostring(mgr.State) or "nil"
        local obj_fail = valid(mgr) and tostring(mgr.bObjectiveFailed) or "nil"
        local spads = 0
        for _ in pairs(saved_bSPAD) do spads = spads + 1 end
        log(string.format("mpguards: active=%s gm=%s pauseable=%s paused=%s hud_paused=%s spad_cdos=%d sc_state=%s obj_fail=%s",
            tostring(active and TSWMP_MP_GUARDS_ACTIVE), gm_name, pauseable, paused, hud_paused, spads, sc_state, obj_fail))
    end

    return guards
end
