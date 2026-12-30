-- Read loaded signal actors, apply server-directed signal aspects, and draw
-- Metrostroi-style 3D nameplates above nearby signals (same billboard plane as player nicknames).
-- The client never decides signal colours; it strictly displays aspects sent by the server.
local STALE = 4.0       -- s without a new beat in run\signal-labels.txt before hiding plates
local MAX_DIST = 45000  -- cm (450 m): draw 3D signal IDs up to 450 m from camera
local DROP_DIST = 50000 -- cm (500 m): hysteresis before removing an existing plate
local MAX_PLATES = 16   -- cap simultaneous billboard actors
local GLOW = 3          -- matches people.lua nickname brightness
local FALLBACK_Z = 540  -- cm above signal base (above mast head, readable from cab)

local function angle(a) return (a + 180) % 360 - 180 end

-- Readable from cab at 15..450 m without obstructing the signal lights.
local function plate_tall(metres, wide)
    local h = math.max(0.22, math.min(metres * 0.014, 1.35))
    return math.min(h, 4.2 / math.max(wide, 1.0))
end

return function(commands, api)
    local log, valid, hex, run = api.log, api.valid, api.guid_text, api.run
    local ALLOWED_ASPECTS = {
        Asp_Hp0_C = true, Asp_Hp1_C = true, Asp_Hp2_C = true,
        Asp_Ks1_C = true, Asp_Ks2_C = true,
        Asp_Vr0_C = true, Asp_Vr1_C = true, Asp_Vr2_C = true,
        Asp_Sh1_C = true, Asp_Zs7_C = true,
    }
    local aspect_cache = {}
    local vis_applied = {}   -- [64-hex key] = last aspect pushed to DESignalView_C
    local pc, pc_name = nil, nil
    local beat, alive, active = nil, -math.huge, false
    local wanted_tags = {}   -- [64-hex key] = tag_hash (PNG file in run\names\<tag>.png)
    local plates = {}        -- [64-hex key] = { actor, wide, tag, owner, z_off, size, yaw }
    local bad_tags = {}
    local next_read, next_scan, next_step, blocked = 0, 0, 0, 0
    local said = {}

    local function note(k, text)
        if said[k] ~= text then said[k] = text log("signals: " .. text) end
    end
    local function library(name) return StaticFindObject("/Script/Engine.Default__" .. name) end
    local function asset(path)
        path = path .. "." .. path:match("[^/]+$")
        local found = StaticFindObject(path)
        if not valid(found) then
            local k = library("KismetSystemLibrary")
            local ref = k:Conv_SoftObjPathToSoftObjRef(k:MakeSoftObjectPath(path))
            found = k:LoadAsset_Blocking(ref)
        end
        assert(valid(found), "no " .. path)
        return found
    end

    local function point(a)
        local v = a:K2_GetActorLocation()
        return v.X, v.Y, v.Z
    end

    local function find_aspect_class(name)
        if not ALLOWED_ASPECTS[name] then return nil end
        local cached = aspect_cache[name]
        if valid(cached) then return cached end
        -- Proven Osten path (research/26-signal-aspect.md & leg3/signal.lua):
        -- /Wuppertal/RailNetwork/Signals/Aspects/Asp_Hp1.Asp_Hp1_C
        local base = name:gsub("_C$", "")
        local wup_path = "/Wuppertal/RailNetwork/Signals/Aspects/" .. base .. "." .. name
        local found = StaticFindObject(wup_path)
        if not valid(found) then
            found = StaticFindObject("/Script/CoreUObject.Class'" .. name .. "'")
        end
        if not valid(found) then
            local ok, loaded = pcall(function()
                local k = library("KismetSystemLibrary")
                local ref = k:Conv_SoftObjPathToSoftClassRef(k:MakeSoftObjectPath(wup_path))
                return k:LoadClassAsset_Blocking(ref)
            end)
            if ok and valid(loaded) then found = loaded end
        end
        if not valid(found) then
            for _, c in ipairs(FindAllOf("NetworkSignalComponent") or {}) do
                if valid(c) and not c:GetFullName():find("Default__", 1, true) then
                    local ok, asp = pcall(function() return c:GetSignalAspect() end)
                    if ok and valid(asp) then
                        local aname = asp:GetFName():ToString()
                        if ALLOWED_ASPECTS[aname] then aspect_cache[aname] = asp end
                    end
                end
            end
            found = aspect_cache[name]
        end
        if not valid(found) then
            for _, cls in ipairs(FindAllOf("BlueprintGeneratedClass") or {}) do
                if valid(cls) and cls:GetFName():ToString() == name then
                    found = cls
                    break
                end
            end
        end
        if valid(found) then
            aspect_cache[name] = found
            return found
        end
        return nil
    end

    local function read(c)
        local ref = c.SignalPropertyReference
        local ribbon, guid = hex(ref.RibbonReference), hex(ref.PropertyReference)
        if not ribbon or not guid or not ribbon:find("[^0]") or not guid:find("[^0]") then return end
        local aspect = c:GetSignalAspect()
        if not valid(aspect) then return end
        local name = aspect:GetFName():ToString()
        if not name:match("^[%w_]+$") or #name > 32 then return end
        local out = {}
        if not c:GetSignalModel(out) then return end
        local m = out.SignalModel
        if not valid(m) or m:GetFullName():find("Default__", 1, true) then return end
        local id = m.SignalID:ToString():gsub("[^%w_,-]", "_"):sub(1, 48)
        local ix, occ, count = m:GetSignalAssignedRouteIndex(), -1, -1
        if ix >= 0 then
            local a, b, other = {}, {}, {}
            if m:GetSignalAssignedRouteOccupancyState(a, b, other) and
               type(a.OutOccupancyState) == "number" and type(b.OutTotalOccupationCount) == "number" then
                occ, count = a.OutOccupancyState, b.OutTotalOccupationCount
            end
        end
        return ribbon .. guid, string.format("%s/%s/%s/%d/%d/%d/%s",
            ribbon, guid, name, ix, occ, count, id ~= "" and id or "-")
    end

    function commands.signals(session)
        local p = FindFirstOf("TS2PrototypePlayerController")
        assert(valid(p) and session == string.format("%s@%d", p:GetFName():ToString(), TSWMPSession),
               "signal session changed")
        local pawn = p:GetDriverPawn()
        assert(valid(pawn), "no driver pawn")
        local x, y, z = point(pawn)
        local nearby = {}
        for _, c in ipairs(FindAllOf("NetworkSignalComponent") or {}) do
            if valid(c) and not c:GetFullName():find("Default__", 1, true) then
                local owner = c:GetOwner()
                if valid(owner) and not owner:IsActorBeingDestroyed() then
                    local a,b,h = point(owner)
                    nearby[#nearby+1] = { c=c, d=(a-x)^2+(b-y)^2+(h-z)^2 }
                end
            end
        end
        table.sort(nearby, function(a,b) return a.d < b.d end)
        local seen, rows = {}, {}
        for _, item in ipairs(nearby) do
            local ok, key, row = pcall(read, item.c)
            if ok and key and not seen[key] then
                seen[key], rows[#rows+1] = true, row
                if #rows == 16 then break end
            end
        end
        api.log("signals: " .. (#rows > 0 and table.concat(rows, " ") or "-"))
    end

    -- Map server-level German signal aspects (Hp0/Hp1/Hp2/Sh1) onto each signal's native
    -- SignalSystem (0 = Ks -> Asp_Ks1_C/Asp_Ks2_C, 1 = Hv -> Asp_Hp1_C/Asp_Hp2_C) so 3D
    -- DualMode lenses illuminate green/yellow instead of turning dark on Ks heads.
    local function resolve_aspect_for_model(m, wanted)
        local target = wanted
        local ok_sys, sys = pcall(function() return m.SignalSystem end)
        local ok_has2, has2 = pcall(function() return m["HasKs2/Hp2"] end)
        if ok_sys and sys == 0 then
            -- Ks system (Wuppertal Hbf / Steinbeck / Vohwinkel ESTW)
            if target == "Asp_Hp1_C" or target == "Asp_Vr1_C" then
                target = "Asp_Ks1_C"
            elseif target == "Asp_Hp2_C" or target == "Asp_Ks2_C" or target == "Asp_Vr2_C" then
                target = (ok_has2 and has2 == false) and "Asp_Ks1_C" or "Asp_Ks2_C"
            end
        elseif ok_sys and sys == 1 then
            -- Hv system (Unterbarmen / Oberbarmen / Schwelm / Hagen)
            if target == "Asp_Ks1_C" then
                target = "Asp_Hp1_C"
            elseif target == "Asp_Ks2_C" or target == "Asp_Hp2_C" then
                target = (ok_has2 and has2 == false) and "Asp_Hp1_C" or "Asp_Hp2_C"
            end
        end
        local cls = find_aspect_class(target)
        if not valid(cls) then cls = find_aspect_class(wanted) end
        if not valid(cls) then return nil, target end
        local ok_rm, mapped = pcall(function()
            local out = {}
            m:RemapAspect(cls, out)
            return out.Output or out[1]
        end)
        if ok_rm and valid(mapped) then
            cls = mapped
            target = cls:GetFName():ToString()
        end
        return cls, target
    end

    -- Apply authoritative server signal aspects to currently loaded signal actors.
    -- Usage: sigset <session> <RIBBON>/<GUID>/<Asp_Hp0_C|Asp_Hp1_C|Asp_Hp2_C|...> [...]
    function commands.sigset(session, ...)
        local p = FindFirstOf("TS2PrototypePlayerController")
        assert(valid(p) and session == string.format("%s@%d", p:GetFName():ToString(), TSWMPSession),
               "signal session changed")
        local wanted = {}
        for i = 1, select("#", ...) do
            local token = select(i, ...)
            local r, g, asp = token:match("^([0-9A-F]+)%s*/([0-9A-F]+)%s*/([%w_]+)$")
            if r and g and #r == 32 and #g == 32 and ALLOWED_ASPECTS[asp] then
                wanted[r .. g] = asp
            end
        end
        local applied, missing, failed = 0, 0, 0
        local seen = {}
        for _, c in ipairs(FindAllOf("NetworkSignalComponent") or {}) do
            if valid(c) and not c:GetFullName():find("Default__", 1, true) then
                local ok = pcall(function()
                    local ref = c.SignalPropertyReference
                    local ribbon, guid = hex(ref.RibbonReference), hex(ref.PropertyReference)
                    local key = (ribbon and guid) and (ribbon .. guid) or nil
                    local target = key and wanted[key]
                    if not target or seen[key] then return end
                    seen[key] = true
                    local out = {}
                    if not c:GetSignalModel(out) or not valid(out.SignalModel) then failed = failed + 1 return end
                    local m = out.SignalModel
                    local cls, resolved = resolve_aspect_for_model(m, target)
                    if not valid(cls) then failed = failed + 1 return end
                    local cur = c:GetSignalAspect()
                    local cur_name = valid(cur) and cur:GetFName():ToString() or nil
                    local owner = c:GetOwner()
                    if cur_name ~= resolved then
                        m:SetSignalAspect(cls)
                        vis_applied[key] = nil
                    end
                    -- Ensure DESignalView_C 3D lamp heads refresh when aspect changes or actor streams in.
                    if vis_applied[key] ~= resolved and valid(owner) and not owner:IsActorBeingDestroyed() then
                        pcall(function()
                            owner:BndEvt__SignalComponent_K2Node_ComponentBoundEvent_2_OnAspectChangedSignature__DelegateSignature(cls)
                        end)
                        pcall(function() owner:UpdateIndications() end)
                        vis_applied[key] = resolved
                    end
                    applied = applied + 1
                end)
                if not ok then failed = failed + 1 end
            end
        end
        for key in pairs(wanted) do
            if not seen[key] then missing = missing + 1 end
        end
        api.log(string.format("sigset: applied=%d missing=%d failed=%d", applied, missing, failed))
    end

    ---------------------------------------------------------------- 3D signal nameplates
    local function drop_plate(key)
        local p = plates[key]
        plates[key] = nil
        if p and valid(p.actor) then
            pcall(function() p.actor:K2_DestroyActor() end)
        end
    end

    local function clear_plates(why)
        local keys = {}
        for k in pairs(plates) do keys[#keys + 1] = k end
        for _, k in ipairs(keys) do drop_plate(k) end
        if #keys > 0 and why then log("signals: cleared " .. #keys .. " nameplates (" .. why .. ")") end
    end

    local function controller(now)
        if valid(pc) and pc:GetFullName() == pc_name then return pc end
        -- Level changed: old actors are gone with the old world and must not be touched.
        pc, pc_name, plates, vis_applied = nil, nil, {}, {}
        local found = FindFirstOf("TS2PrototypePlayerController")
        if not valid(found) then blocked = now + 1 return end
        pc, pc_name = found, found:GetFullName()
        return pc
    end

    local function read_labels(now)
        if not run then return false end
        local f = io.open(run .. "signal-labels.txt", "r")
        local text = f and f:read("a")
        if f then f:close() end
        local b, rows = (text or ""):match("^(%d+)\r?\n(.-)end\r?\n$")
        if b and b ~= beat then
            if beat then alive = now end
            beat = b
        end
        if now - alive > STALE then return false end
        local fresh = {}
        for line in (rows or ""):gmatch("[^\r\n]+") do
            local key, tag = line:match("^([0-9A-F]+)%s+([%x]+)$")
            if key and #key == 64 and tag and #tag >= 8 then
                fresh[key] = tag
            end
        end
        wanted_tags = fresh
        return true
    end

    local function compute_z_offset(owner)
        local ok, off = pcall(function()
            local loc = owner:K2_GetActorLocation()
            local o, e = {}, {}
            owner:GetActorBounds(false, o, e)
            if type(o.Z) == "number" and type(e.Z) == "number" and e.Z >= 50 and e.Z <= 1500 then
                local top = (o.Z + e.Z) - loc.Z + 60
                if top >= 160 and top <= 1100 then return top end
            end
        end)
        return (ok and off) or FALLBACK_Z
    end

    local function spawn_plate(owner, tag)
        local material = asset("/Engine/EngineMaterials/Widget3DPassThrough_Translucent")
        local square = asset("/Engine/BasicShapes/Plane")
        local picture = library("KismetRenderingLibrary"):ImportFileAsTexture2D(pc, run .. "names/" .. tag .. ".png")
        assert(valid(picture), "no signal picture " .. tag)
        local wide = picture:Blueprint_GetSizeX() / math.max(1, picture:Blueprint_GetSizeY())
        local at = owner:K2_GetActorLocation()
        local z_off = compute_z_offset(owner)
        -- Spawn directly in world space (unattached, because DESignalView_C is a Static actor)
        -- and track owner:K2_GetActorLocation() every step so World Origin Rebasing stays exact.
        local a = pc:GetWorld():SpawnActor(StaticFindObject("/Script/Engine.StaticMeshActor"),
            { X = at.X, Y = at.Y, Z = at.Z + z_off }, { Pitch = 0, Yaw = 0, Roll = 90 })
        assert(valid(a), "no signal plate actor")
        a:SetActorEnableCollision(false)
        local c = a.StaticMeshComponent
        c:SetMobility(2)
        c:SetStaticMesh(square)
        c:SetCastShadow(false)
        local m = c:CreateDynamicMaterialInstance(0, material, FName("None"))
        assert(valid(m), "no signal plate material")
        m:SetTextureParameterValue(FName("SlateUI"), picture)
        m:SetScalarParameterValue(FName("OpacityFromTexture"), 1)
        m:SetVectorParameterValue(FName("TintColorAndOpacity"), { R = GLOW, G = GLOW, B = GLOW, A = 1 })
        c:SetTranslucentSortPriority(10)
        return { actor = a, wide = wide, tag = tag, owner = owner, z_off = z_off }
    end

    local function update_plate_transform(p, eye)
        local at = p.owner:K2_GetActorLocation()
        local dx, dy, dz = eye.X - at.X, eye.Y - at.Y, eye.Z - (at.Z + p.z_off)
        local dist_cm = math.sqrt(dx * dx + dy * dy + dz * dz)
        local size = plate_tall(dist_cm / 100, p.wide)
        if not p.size or math.abs(size / p.size - 1) > 0.03 then
            p.actor:SetActorScale3D({ X = size * p.wide, Y = size, Z = 1 })
            p.size = size
        end
        local yaw = math.deg(math.atan(dy, dx)) - 90
        local loc = { X = at.X, Y = at.Y, Z = at.Z + p.z_off + size * 50 }
        local rot = { Pitch = 0, Yaw = angle(yaw), Roll = 90 }
        p.actor:K2_SetActorLocationAndRotation(loc, rot, false, {}, true)
        p.yaw = yaw
        return dist_cm
    end

    local function scan_signals(eye)
        local candidates = {}
        local seen = {}
        for _, c in ipairs(FindAllOf("NetworkSignalComponent") or {}) do
            if valid(c) and not c:GetFullName():find("Default__", 1, true) then
                pcall(function()
                    local ref = c.SignalPropertyReference
                    local ribbon, guid = hex(ref.RibbonReference), hex(ref.PropertyReference)
                    local key = (ribbon and guid) and (ribbon .. guid) or nil
                    local tag = key and wanted_tags[key]
                    if not tag or bad_tags[tag] or seen[key] then return end
                    local owner = c:GetOwner()
                    if not valid(owner) or owner:IsActorBeingDestroyed() then return end
                    local x, y, z = point(owner)
                    local dx, dy, dz = x - eye.X, y - eye.Y, z - eye.Z
                    local d2 = dx * dx + dy * dy + dz * dz
                    if d2 <= MAX_DIST * MAX_DIST then
                        seen[key] = true
                        candidates[#candidates + 1] = { key = key, tag = tag, owner = owner, d2 = d2 }
                    end
                end)
            end
        end
        table.sort(candidates, function(a, b) return a.d2 < b.d2 end)
        local keep = {}
        for i = 1, math.min(#candidates, MAX_PLATES) do
            local item = candidates[i]
            keep[item.key] = true
            local existing = plates[item.key]
            if existing and (not valid(existing.actor) or not valid(existing.owner) or existing.tag ~= item.tag or existing.owner ~= item.owner) then
                drop_plate(item.key)
                existing = nil
            end
            if not existing then
                local ok, built = pcall(spawn_plate, item.owner, item.tag)
                if ok then
                    plates[item.key] = built
                    pcall(update_plate_transform, built, eye)
                else
                    bad_tags[item.tag] = true
                    note("plate_" .. item.tag, "nameplate skipped: " .. tostring(built))
                end
            end
        end
        for key, p in pairs(plates) do
            if not keep[key] then
                local too_far = true
                if valid(p.owner) and wanted_tags[key] == p.tag then
                    local ok, x, y, z = pcall(point, p.owner)
                    if ok then
                        local dx, dy, dz = x - eye.X, y - eye.Y, z - eye.Z
                        too_far = (dx * dx + dy * dy + dz * dz) > DROP_DIST * DROP_DIST
                    end
                end
                if too_far then drop_plate(key) end
            end
        end
    end

    function commands.sigplates()
        local n = 0
        for _ in pairs(plates) do n = n + 1 end
        api.log(string.format("sigplates: active=%s shown=%d wanted=%d", tostring(active), n, (function()
            local c = 0 for _ in pairs(wanted_tags) do c = c + 1 end return c
        end)()))
    end

    function commands.sigdiag()
        local p = FindFirstOf("TS2PrototypePlayerController")
        local pawn = valid(p) and p:GetDriverPawn()
        local px, py, pz = 0, 0, 0
        if valid(pawn) then px, py, pz = point(pawn) end
        local list = {}
        for _, c in ipairs(FindAllOf("NetworkSignalComponent") or {}) do
            if valid(c) and not c:GetFullName():find("Default__", 1, true) then
                local owner = c:GetOwner()
                if valid(owner) and not owner:IsActorBeingDestroyed() then
                    local x, y, z = point(owner)
                    local d = math.sqrt((x-px)^2 + (y-py)^2 + (z-pz)^2) / 100
                    list[#list+1] = { c=c, owner=owner, d=d }
                end
            end
        end
        table.sort(list, function(a, b) return a.d < b.d end)
        local heads = {}
        for _, h in ipairs(FindAllOf("DE_HeadBase_C") or {}) do
            if valid(h) and not h:GetFullName():find("Default__", 1, true) then
                local pa = h:GetAttachParentActor()
                if valid(pa) then
                    local k = pa:GetAddress()
                    heads[k] = heads[k] or {}
                    heads[k][#heads[k]+1] = h
                end
            end
        end
        local lenses = {}
        for _, l in ipairs(FindAllOf("DE_Lens_DualMode_C") or {}) do
            if valid(l) and not l:GetFullName():find("Default__", 1, true) then
                local lo = l:GetOwner()
                if valid(lo) then
                    local k = lo:GetAddress()
                    lenses[k] = lenses[k] or {}
                    lenses[k][#lenses[k]+1] = l
                end
            end
        end
        for i = 1, math.min(#list, 8) do
            local it = list[i]
            local ok, msg = pcall(function()
                local asp = it.c:GetSignalAspect()
                local out = {}
                local m = it.c:GetSignalModel(out) and out.SignalModel or nil
                local sid = valid(m) and m.SignalID:ToString() or "?"
                local ok_s, sys = pcall(function() return m.SignalSystem end)
                local sys_s = ok_s and (sys == 0 and "Ks" or (sys == 1 and "Hv" or tostring(sys))) or "?"
                local lit = {}
                for _, h in ipairs(heads[it.owner:GetAddress()] or {}) do
                    for _, l in ipairs(lenses[h:GetAddress()] or {}) do
                        local ok_m, mat = pcall(function() return l:GetMaterial(l["Material Index"] or 0) end)
                        local mname = (ok_m and valid(mat)) and mat:GetFName():ToString() or ""
                        if mname ~= "" and not mname:find("Off", 1, true) then
                            lit[#lit+1] = l:GetClass():GetFName():ToString():gsub("^DE_Lens_DualMode_", "") .. ":" .. mname:gsub("^M_DE_DualModeLens_[^_]+_", "")
                        end
                    end
                end
                return string.format("sigdiag: %.0fm id=%s sys=%s asp=%s lit=[%s]",
                    it.d, sid, sys_s, valid(asp) and asp:GetFName():ToString() or "nil",
                    #lit > 0 and table.concat(lit, ",") or "DARK")
            end)
            api.log(ok and msg or ("sigdiag err: " .. tostring(msg)))
        end
    end

    local signals_api = {}
    signals_api.clear = clear_plates

    function signals_api.step(now)
        if now < blocked or now < next_step then return end
        next_step = now + 0.095
        local ok, why = pcall(function()
            if now >= next_read then
                next_read = now + 0.25
                local on = read_labels(now)
                if not on then
                    if active then active = false clear_plates("link closed") end
                    return
                end
                active = true
            end
            if not active then return end
            if not controller(now) then return end
            local cam = pc.PlayerCameraManager
            if not valid(cam) then return end
            local eye = cam:GetCameraLocation()
            if now >= next_scan then
                next_scan = now + 0.5
                scan_signals(eye)
            end
            for key, p in pairs(plates) do
                if not valid(p.actor) or not valid(p.owner) then
                    drop_plate(key)
                else
                    pcall(update_plate_transform, p, eye)
                end
            end
        end)
        if not ok then
            blocked = now + 5
            note("step", "nameplates paused: " .. tostring(why))
        end
    end

    return signals_api
end
