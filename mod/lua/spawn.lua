-- Spawn at a track address in the active Free Roam world.
-- Hooked up by tswmp.lua:  assert(loadfile(dir .. "spawn.lua"))()(commands, api)
-- api: log, valid, guid_text, components(), vehicle_guid(comp, owner), owner_of(comp),
--      later(seconds, name, fn)
--
--   near [metres]                                    where the game would put a train (reads only)
--   at <ribbon> <pos>                                where an address on the track is (reads only)
--   trains [part of an id]                           where the player and the vehicles are
--   spawn <formation> near [metres]                  put it there
--   spawn <formation> <ribbon> <pos> <dir>           put it at an exact place (dir 0 or 1)
--   remove <id> | clear [ids to keep]                take trains off the track
--   count                                            vehicles in the level (reads only)
--   where <id> <ribbon> <pos> | shift <ribbon> <pos> <m>   follow a train along the track (reads only)
--   locate <id> <ribbon> <pos> <dir> <ahead>         its address anew, from the track beside you
--
-- <formation> is a short name from FORMATIONS or a full asset path.
-- "ribbon pos dir" is what "near" prints. pos is 0..1 along the ribbon; the ribbons come with
-- the route, so the same address should mean the same place on every PC (not checked on two).

local FORMATIONS = {
    br422 = "/Wuppertal_Route_Gameplay/ScenarioDesigner/Formations/WPH_DB_422_4car_E.WPH_DB_422_4car_E",
    br185x10 = "/Wuppertal_Route_Gameplay/ScenarioDesigner/Formations/WPH_MRCE_185_ShimmnsX10_E.WPH_MRCE_185_ShimmnsX10_E",
    class66 = "/TrainingCentre_Route_Gameplay/ScenarioDesigner/Formations/TTC_Class66_Light.TTC_Class66_Light",
    br146 = "/TrainingCentre_Route_Gameplay/ScenarioDesigner/Formations/TTC_146_Light.TTC_146_Light",
}
local CLEAR = 30.0  -- m: nothing may stand closer than this to the spot
local REACH = 200.0 -- m: further from the player than asked plus this means the coordinates disagree
-- A loco stands within 0.15 m of its own track. 0.6 m was the other leg of a switch.
local ON_TRACK = 0.35 -- m

-- One number for this run of the game; "reload" keeps it. Controller names alone repeat between runs.
TSWMPSession = TSWMPSession or os.time()

return function(commands, api)
    local log, valid = api.log, api.valid

    local function library(name, module)
        local lib = StaticFindObject("/Script/" .. (module or "TS2Prototype") .. ".Default__" .. name)
        assert(valid(lib), "missing library " .. name)
        return lib
    end

    local function player()
        local pc = FindFirstOf("TS2PrototypePlayerController")
        assert(valid(pc), "no player controller: is the level loaded?")
        local pawn = pc:GetDriverPawn()
        assert(valid(pawn), "no driver pawn")
        return pc, pawn
    end

    -- Out parameters: depending on the UE4SS build the fields land in the table itself
    -- or one level down under the parameter's name.
    local function field(out, name, parameter)
        if out[name] ~= nil then return out[name] end
        if out[parameter] ~= nil then return out[parameter][name] end
    end

    local function keys(t)
        local list = {}
        for k in pairs(t) do list[#list + 1] = tostring(k) end
        table.sort(list)
        return "{" .. table.concat(list, ",") .. "}"
    end

    local function metres(a, b)
        local dx, dy, dz = a.X - b.X, a.Y - b.Y, a.Z - b.Z
        return math.sqrt(dx * dx + dy * dy + dz * dz) / 100
    end

    local function actor_location(actor)
        local v = actor:K2_GetActorLocation()
        return { X = v.X, Y = v.Y, Z = v.Z }
    end

    -- The vehicle actors all stay at 0,0,0, so ask the component. It answers in "far" coordinates;
    -- the world (the player, the track transform) is relative to the current origin.
    local function vehicles(pc)
        local origin = library("GameplayStatics", "Engine"):GetWorldOriginLocation(pc)
        local ox, oy, oz = origin.X, origin.Y, origin.Z
        local list, seen = {}, {}
        for _, comp in ipairs(api.components()) do
            local owner = api.owner_of(comp)
            if valid(owner) and not (owner.IsActorBeingDestroyed and owner:IsActorBeingDestroyed()) then
                local far = comp:GetPosition()
                local at = { X = far.X - ox, Y = far.Y - oy, Z = far.Z - oz }
                list[#list + 1] = { id = api.vehicle_guid(comp, owner), at = at }
                seen[string.format("%.0f %.0f", far.X, far.Y)] = true
            end
        end
        -- Several vehicles all in one place means the positions cannot be trusted.
        assert(#list < 2 or next(seen, next(seen)), "cannot read where the vehicles stand")
        return list
    end

    local function guid_struct(hex)
        assert(#hex == 32 and not hex:find("%X"), "a ribbon is 32 hex digits")
        local out = {}
        for i, name in ipairs({ "A", "B", "C", "D" }) do
            local n = tonumber(hex:sub(i * 8 - 7, i * 8), 16)
            out[name] = n >= 0x80000000 and n - 0x100000000 or n -- int32 in the game
        end
        return out
    end

    local function position(pc, location)
        local out = {}
        local ok = library("NetworkBlueprintFunctionLibrary"):GetTransformAtTrackLocation(pc, location, out)
        local at = ok and field(out, "Translation", "Transform")
        if at then return { X = at.X, Y = at.Y, Z = at.Z } end
    end

    local function find_near(distance)
        local pc, pawn = player()
        local location, direction = {}, {}
        local found = library("TimetableRuntimeExtensionLibrary")
            :FindTrainSpawnLocationNearDriverPawn(pawn, distance * 100, location, direction)
        assert(found, "the game found no track near you")
        local ribbon = field(location, "RibbonReference", "OutRibbonLoc")
        local pos = field(location, "RibbonLocation", "OutRibbonLoc")
        local dir = direction.OutLocalSpawnDir
        local hex = ribbon and api.guid_text(ribbon)
        assert(hex and pos and dir, "unexpected answer: location " .. keys(location) .. " direction " .. keys(direction))
        return { ribbon = hex, pos = pos, dir = dir, pawn = actor_location(pawn) }
    end

    local function location_of(spot)
        return { RibbonReference = guid_struct(spot.ribbon), RibbonLocation = spot.pos }
    end

    local function nearest(pc, point)
        local best, id = math.huge, nil
        for _, v in ipairs(vehicles(pc)) do
            local d = metres(point, v.at)
            if d < best then best, id = d, v.id end
        end
        return best, id
    end

    local function describe(pc, spot)
        local at = position(pc, location_of(spot))
        local text = string.format("ribbon=%s pos=%.6f dir=%d", spot.ribbon, spot.pos, spot.dir)
        if not at then return text .. " (no coordinates)", nil end
        local free, id = nearest(pc, at)
        free = math.min(free, 99999) -- an empty track has no nearest vehicle
        return text .. string.format(" at=%.0f,%.0f,%.0f from_you=%.1fm nearest=%.1fm %s",
            at.X, at.Y, at.Z, spot.pawn and metres(at, spot.pawn) or -1, free, id or "-"), at
    end

    -- Read only: how the game describes the player right now.
    function commands.pawn()
        local pc, pawn = player()
        local function read(what, fn)
            local ok, value = pcall(fn)
            log("pawn: " .. what .. "=" .. tostring(value) .. (ok and "" or " (failed)"))
        end
        local function name(o) return valid(o) and o:GetFullName() or "none" end
        read("pawn", function() return name(pawn) end)
        read("same_as_possessed", function() return name(pc:K2_GetPawn()) == name(pawn) end)
        read("IsDriving", function() return pawn:IsDriving() end)
        read("seat", function() return name(pawn:GetAttachedSeatComponent()) end)
        local state = library("TS2GameplayFunctionLibrary"):GetTS2GameState(pc)
        read("bSpawnDriving", function() return state.CurrentSettings.bSpawnDriving end)
        read("sandboxMode", function() return state.CurrentSettings.bSandboxMode end)
        read("sandboxManager", function() return name(library("TS2GameplayFunctionLibrary"):GetSandboxManager(pc)) end)
    end

    function commands.level(mode)
        local pc = FindFirstOf("PlayerController")
        if not valid(pc) then return log("level: none") end
        local level = library("GameplayStatics", "Engine"):GetCurrentLevelName(pc, true):ToString()
        if mode == "osten" and level == "WuppertalMap" then
            local ts = library("TS2GameplayFunctionLibrary")
            local gs = ts:GetTS2GameState(pc)
            local settings = valid(gs) and gs.CurrentSettings
            if not settings or not valid(settings) or settings.bSandboxMode ~= true
                or settings.bClearTimetable ~= true or not valid(ts:GetSandboxManager(pc)) then
                return log("level: not-free-roam")
            end
        end
        log("level: " .. level)
    end

    -- Read only: where the player and every vehicle's actor are, in the game's centimetres.
    function commands.trains(text)
        local pc, pawn = player()
        local p = actor_location(pawn)
        log(string.format("trains: player at=%.0f,%.0f,%.0f", p.X, p.Y, p.Z))
        for _, v in ipairs(vehicles(pc)) do
            if not text or v.id:find(text, 1, true) then
                log(string.format("trains: %s at=%.0f,%.0f,%.0f from_player=%.1fm",
                    v.id, v.at.X, v.at.Y, v.at.Z, metres(p, v.at)))
            end
        end
    end

    function commands.near(distance)
        local pc = player()
        log("near: " .. (describe(pc, find_near(tonumber(distance) or 20))))
    end

    local function formation(name)
        local path = FORMATIONS[name] or name
        assert(path and path:sub(1, 1) == "/", "unknown formation " .. tostring(name))
        local entry = StaticFindObject(path)
        if not valid(entry) then
            LoadAsset(path)
            entry = StaticFindObject(path)
        end
        assert(valid(entry), "cannot load " .. path)
        return entry
    end

    -- Read only: where an address on the track is.
    function commands.at(ribbon, pos)
        local pc, pawn = player()
        local spot = { ribbon = tostring(ribbon), pos = tonumber(pos), dir = 0, pawn = actor_location(pawn) }
        assert(spot.pos and spot.pos >= 0 and spot.pos <= 1, "usage: at <ribbon> <pos 0..1>")
        log("at: " .. (describe(pc, spot)))
    end

    -- Vehicles in this level, and a name that changes every time a level is loaded.
    function commands.paused()
        local pc = player()
        log("paused: " .. tostring(library("GameplayStatics", "Engine"):IsGamePaused(pc)))
    end

    function commands.count()
        local pc = player()
        log(string.format("count: vehicles=%d session=%s@%d", #vehicles(pc), pc:GetFName():ToString(), TSWMPSession))
    end

    local function find_comp(id)
        for _, comp in ipairs(api.components()) do
            local owner = api.owner_of(comp)
            if valid(owner) and api.vehicle_guid(comp, owner) == id and not owner:IsActorBeingDestroyed() then
                return comp
            end
        end
    end

    local function dialogs()
        local list = {}
        for _, w in ipairs(FindAllOf("SandboxConfirmDialogWidget_C") or {}) do
            if valid(w) and not w:GetFullName():find("Default__", 1, true) then list[#list + 1] = w end
        end
        return list
    end

    -- Press "yes" on the window the removal has opened: a new one, else one the game has reused.
    local function say_yes(before)
        local found, how
        for _, w in ipairs(dialogs()) do
            if not before[w:GetFullName()] then
                found, how = w, "new window"
                break
            end
            if not found and w:IsVisible() then found, how = w, "old window" end
        end
        if not found then return end
        found.BndEvt__ConfirmButton_K2Node_ComponentBoundEvent_0_ButtonClicked__DelegateSignature(found)
        return how
    end

    -- The game's own sandbox removal: it only works from the manager's removing state, and it
    -- opens "are you sure?". The mod answers that in the same call, so no frame with the window
    -- is ever drawn and nobody has to press anything. done() gets how it went, or nil.
    local function remove_train(pc, comp, done)
        local manager = library("TS2GameplayFunctionLibrary"):GetSandboxManager(pc)
        assert(valid(manager), "this level has no sandbox manager")
        local before = {}
        for _, w in ipairs(dialogs()) do before[w:GetFullName()] = true end
        manager:SetRemovingState()
        manager:StartRemovingTrain(comp)
        local function finish(how)
            api.later(0.3, "keep", function()
                manager:SetIdleState()
                done(how)
            end)
        end
        local how = say_yes(before)
        if how then return finish("at once, " .. how) end
        local tries = 40 -- the window was not there yet: keep looking for two seconds
        local function look()
            local late = say_yes(before)
            if late then return finish("late, " .. late) end
            tries = tries - 1
            if tries == 0 then return finish() end
            api.later(0.05, "keep", look)
        end
        api.later(0.05, "keep", look)
    end

    local function on_foot(pawn)
        assert(not pawn:IsDriving() and not valid(pawn:GetAttachedSeatComponent()),
               "stand up first: the train you sit in would go too")
    end

    -- Take a train off the track. It is back after a level restart.
    function commands.remove(id)
        local pc, pawn = player()
        on_foot(pawn)
        local comp = find_comp(id)
        assert(comp, "no vehicle with id " .. tostring(id))
        log("remove: " .. id)
        remove_train(pc, comp, function(how)
            log("removed: " .. id .. (find_comp(id) and " is still there" or " is gone")
                .. " (" .. (how and ("answered " .. how) or "the game did not ask to confirm") .. ")")
        end)
    end

    -- Take every train off the track but the listed ones (comma separated ids).
    function commands.clear(keep)
        local pc, pawn = player()
        on_foot(pawn)
        local skip = {}
        for id in tostring(keep or ""):gmatch("%x+") do skip[id] = true end
        local removed, tried, at_once = 0, 0, 0
        local function step()
            for _, v in ipairs(vehicles(pc)) do
                local comp = not skip[v.id] and find_comp(v.id)
                if comp then
                    skip[v.id] = true -- one try each
                    return remove_train(pc, comp, function(how)
                        tried = tried + 1
                        if how and how:find("at once", 1, true) then at_once = at_once + 1 end
                        if not find_comp(v.id) then removed = removed + 1 end
                        step()
                    end)
                end
            end
            local left = 0
            for _, v in ipairs(vehicles(pc)) do
                if find_comp(v.id) then left = left + 1 end
            end
            log(string.format("clear: %d of %d windows answered before they were drawn", at_once, tried))
            log(string.format("cleared: %d trains removed, %d vehicles left", removed, left))
        end
        log("clear: started")
        step()
    end

    -- A point on the track that many metres from an address (negative: the other way).
    local function advanced(pc, spot, distance)
        local out, ok, rest = {}, {}, {}
        library("NetworkBlueprintFunctionLibrary"):AdvanceTrackLocation(pc, location_of(spot),
            math.abs(distance) * 100, distance < 0 and 1 or 0, out, ok, rest)
        if ok.OutSuccess == false then return end
        local ribbon = api.guid_text(field(out, "RibbonReference", "OutLocation"))
        local pos = field(out, "RibbonLocation", "OutLocation")
        if ribbon and pos then return { ribbon = ribbon, pos = pos } end
    end

    local function vehicle_at(pc, id)
        for _, v in ipairs(vehicles(pc)) do
            if v.id == id then return v.at end
        end
        error("no vehicle with id " .. tostring(id))
    end

    -- How many metres along the track from an address a point is, and how far off the track.
    local function along_track(pc, spot, point_near)
        local function point(d)
            local there = advanced(pc, spot, d)
            return assert(there and position(pc, location_of(there)), "the track ends before the vehicle")
        end
        local d = 0.0
        for _ = 1, 20 do
            local a, b = point(d), point(d + 1)
            local tx, ty, tz = b.X - a.X, b.Y - a.Y, b.Z - a.Z
            local length = tx * tx + ty * ty + tz * tz
            assert(length > 0, "cannot walk the track")
            local step = ((point_near.X - a.X) * tx + (point_near.Y - a.Y) * ty + (point_near.Z - a.Z) * tz) / length
            d = d + step
            if math.abs(step) < 0.05 then break end
        end
        return d, metres(point(d), point_near)
    end

    -- The address that many metres on, and whether its ribbon runs the other way round.
    local function moved(pc, spot, distance)
        local there = assert(advanced(pc, spot, distance), "the track ends there")
        -- The next ribbon may be laid the other way round: one metre on from both must be one place.
        local flip
        for _, step in ipairs({ 1, -1 }) do
            local a, b = advanced(pc, spot, distance + step), advanced(pc, there, step)
            local pa, pb = a and position(pc, location_of(a)), b and position(pc, location_of(b))
            if pa and pb then
                flip = metres(pa, pb) > 0.5
                break
            end
        end
        assert(flip ~= nil, "cannot tell which way the track runs there")
        return there, flip
    end

    -- Which way the ribbon runs at an address, as a vector on the ground.
    local function tangent(pc, spot)
        local here = assert(position(pc, location_of(spot)), "no coordinates for the address")
        for _, step in ipairs({ 1, -1 }) do
            local there = advanced(pc, spot, step)
            local p = there and position(pc, location_of(there))
            if p then return { X = (p.X - here.X) * step, Y = (p.Y - here.Y) * step } end
        end
        error("cannot tell which way the track runs there")
    end

    -- Read only: how many metres along the track a vehicle is from an address.
    function commands.where(id, ribbon, pos)
        local pc = player()
        local spot = { ribbon = tostring(ribbon), pos = tonumber(pos) }
        assert(spot.pos, "usage: where <id> <ribbon> <pos>")
        local d, off = along_track(pc, spot, vehicle_at(pc, id))
        assert(off < ON_TRACK, string.format("the vehicle is %.1f m off the track that runs from there", off))
        log(string.format("where: id=%s along=%.2f off=%.2f", id, d, off))
    end

    -- Read only: the address that many metres along the track from another one.
    function commands.shift(ribbon, pos, distance)
        local pc = player()
        local spot = { ribbon = tostring(ribbon), pos = tonumber(pos) }
        distance = tonumber(distance)
        assert(spot.pos and distance, "usage: shift <ribbon> <pos> <metres>")
        local there, flip = moved(pc, spot, distance)
        log(string.format("shift: ribbon=%s pos=%.6f flip=%d", there.ribbon, there.pos, flip and 1 or 0))
    end

    -- Read only: a new address for the train the player sits in, taken from the track beside them,
    -- for when the walk from its last address cannot get there: the game does not walk through
    -- every junction. <ahead> is how far the vehicle's middle is ahead of its address.
    function commands.locate(id, ribbon, pos, dir, ahead)
        local pc = player()
        local old = { ribbon = tostring(ribbon), pos = tonumber(pos) }
        dir, ahead = tonumber(dir), tonumber(ahead)
        assert(old.pos and (dir == 0 or dir == 1) and ahead, "usage: locate <id> <ribbon> <pos> <dir> <ahead>")
        local at = vehicle_at(pc, id)
        local spot = find_near(15)
        local d, off = along_track(pc, spot, at)
        assert(off < ON_TRACK, string.format("the track beside you is %.1f m from the vehicle: another one", off))
        -- A train does not turn round between two looks, so it still faces the same way on the ground.
        local a, b = tangent(pc, old), tangent(pc, spot)
        local facing = (a.X * b.X + a.Y * b.Y >= 0) and dir or 1 - dir
        local there, flip = moved(pc, spot, d - (facing == 1 and -ahead or ahead))
        log(string.format("locate: ribbon=%s pos=%.6f dir=%d", there.ribbon, there.pos,
                          flip and 1 - facing or facing))
    end

    -- Read a precise rail coordinate and time on the same game tick. "fix"
    -- yields a new spawn end, "align" measures the local reference car from
    -- that end, in the train's own direction. Never snap to a nearby track.
    function commands.rail(mode, id, ribbon, pos, dir, ahead)
        local pc = player()
        local spot = {ribbon=tostring(ribbon), pos=tonumber(pos)}
        dir, ahead = tonumber(dir), tonumber(ahead)
        assert(spot.pos and spot.pos >= 0 and spot.pos <= 1 and (dir == 0 or dir == 1)
               and (mode == "fix" or mode == "align"), "bad rail request")
        local comp = assert(find_comp(id), "missing car")
        local snap, stamp = api.rail_sample(comp, id)
        local at = vehicle_at(pc, id)
        local sign = dir == 1 and -1 or 1
        local d, off = along_track(pc, spot, at)
        assert(off < ON_TRACK, "different track")
        local centre, flip = moved(pc, spot, d)
        local axis = tangent(pc, centre)
        local norm = math.sqrt(axis.X^2 + axis.Y^2)
        local dot = sign * (flip and -1 or 1) * (axis.X * snap.fx + axis.Y * snap.fy)
        assert(norm > 1 and dot > norm * .94, "different facing")
        if mode == "align" then
            log(string.format("rail: along=%.3f off=%.3f v=%.3f ms=%.2f", d * sign, off, snap.v, stamp))
            return
        end
        assert(ahead and math.abs(ahead) <= 25, "unknown spawn offset")
        local nose, turned = moved(pc, spot, d - sign * ahead)
        log(string.format("rail: ribbon=%s pos=%.9f dir=%d ms=%.2f", nose.ribbon, nose.pos,
                          turned and 1-dir or dir, stamp))
    end

    -- The spawn address is at the leading end. A clear nose does not imply a clear tail.
    local long_sets = { br422 = {4, 78}, br185x10 = {11, 165} }
    local function check_space(pc, spot, length)
        local stock = vehicles(pc)
        local prev = position(pc, location_of(spot))
        for offset=5,length+5,5 do
            local dest = advanced(pc, spot, spot.dir == 0 and -offset or offset)
            local point = dest and position(pc, location_of(dest))
            assert(point and metres(prev, point) > 3 and metres(prev, point) < 7,
                   "not enough continuous track for the whole train")
            for _, v in ipairs(stock) do
                assert(metres(point, v.at) >= 16, "a vehicle is too close to the rear of this train")
            end
            prev = point
        end
    end

    -- Only this Lua instance can vouch for a transient replica. Never infer
    -- ownership from a nearby vehicle, a network ID or a previous save.
    local receipts = {}
    function commands.receipt(ticket)
        log(receipts[ticket] and receipts[ticket].line or "spawned: unknown ticket")
    end

    function commands.retire(ticket, packed)
        local r = receipts[ticket]
        assert(r and r.ids and table.concat(r.ids, ",") == packed, "not a temporary copy")
        local pc, pawn = player()
        on_foot(pawn)
        assert(not library("GameplayStatics", "Engine"):IsGamePaused(pc), "paused")
        for _, w in ipairs(dialogs()) do assert(not w:IsVisible(), "sandbox dialog open") end
        local first = assert(find_comp(r.ids[1]), "missing copy")
        local names, count = api.formation_names(first)
        assert(names and count == #r.ids, "changed formation")
        local near = actor_location(pawn)
        for _, id in ipairs(r.ids) do
            local comp = assert(find_comp(id), "missing copy member")
            local owner = api.owner_of(comp)
            assert(names[owner:GetFullName()] and api.can_retire(comp, id), "occupied or active copy")
            assert(metres(near, vehicle_at(pc, id)) > 60, "player nearby")
        end
        r.ids = nil
        remove_train(pc, first, function()
            for id in packed:gmatch("[^,]+") do
                if find_comp(id) then return log("retired: incomplete") end
            end
            receipts[ticket] = nil
            log("retired: " .. ticket .. " gone")
        end)
    end

    function commands.spawn(name, where, pos, dir, mode, ticket)
        if ticket then
            assert(mode == "moving" and FORMATIONS[name] and ticket:match("^%x+$"), "invalid ticket")
            if receipts[ticket] then return commands.receipt(ticket) end
        end
        local pc, pawn = player()
        local spot, asked
        if where == "near" then
            asked = tonumber(pos) or 20
            spot = find_near(asked)
        else
            spot = { ribbon = tostring(where), pos = tonumber(pos), dir = tonumber(dir),
                     pawn = actor_location(pawn) }
            -- pos is a share of the ribbon's length; outside 0..1 the game silently runs off the track
            assert(spot.pos and spot.pos >= 0 and spot.pos <= 1 and (spot.dir == 0 or spot.dir == 1),
                   "usage: spawn <formation> <ribbon> <pos 0..1> <0|1>")
        end
        local text, at = describe(pc, spot)
        assert(at, "cannot tell whether the spot is free: " .. text)
        assert(not asked or metres(at, spot.pawn) <= asked + REACH, "coordinates disagree: " .. text)
        local free = nearest(pc, at)
        assert(free >= CLEAR, string.format("the spot is taken, a vehicle stands %.1f m away: %s", free, text))
        local spec = long_sets[name]
        if spec then
            local level = library("GameplayStatics","Engine"):GetCurrentLevelName(pc,true):ToString()
            assert(level == "WuppertalMap", "this formation requires Rhein-Ruhr Osten")
            check_space(pc, spot, spec[2])
        end
        local entry = formation(name)
        local before = {}
        for _, v in ipairs(vehicles(pc)) do before[v.id] = true end
        if ticket then
            assert(not library("GameplayStatics", "Engine"):IsGamePaused(pc), "paused")
            receipts[ticket] = {line="spawned: pending"}
        end
        log("spawn: " .. tostring(name) .. " " .. text)
        library("TimetableRuntimeExtensionLibrary"):SpawnFormation(pc, entry, location_of(spot), spot.dir)
        -- The function returns nothing: look for new ids a little later.
        -- An arriving player cannot wait three seconds at line speed. Poll
        -- early only for the known models and never issue SpawnFormation twice.
        local quick = mode == "moving" and FORMATIONS[name] ~= nil
        local remaining = quick and 24 or 0
        local function report()
            local added = {}
            for _, v in ipairs(vehicles(pc)) do
                if not before[v.id] then
                    v.gap = metres(v.at, at)
                    added[#added+1] = v
                end
            end
            if remaining > 0 and #added < (spec and spec[1] or 1) then
                remaining = remaining - 1
                return api.later(0.1, "report", report)
            end
            -- Component enumeration order differs across PCs. Identify the reference
            -- car by distance to the spawn end, and verify membership before binding.
            table.sort(added, function(a,b) return a.gap < b.gap end)
            local anchor, ids = added[1], {}
            for i,v in ipairs(added) do ids[i] = v.id end
            if ticket and not spec and (#added ~= 1 or anchor.gap > 20) then
                return log("spawned: ambiguous vehicle")
            end
            if spec and #added ~= spec[1] then
                return log(string.format("spawned: expected %d vehicles, got %d", spec[1], #added))
            end
            if anchor and #added > 1 then
                local members, count = api.formation_names(find_comp(anchor.id))
                if not members or count ~= #added or anchor.gap > 20 then
                    return log("spawned: could not identify a single formation")
                end
                for _,v in ipairs(added) do
                    local owner = api.owner_of(find_comp(v.id))
                    if not valid(owner) or not members[owner:GetFullName()] then
                        return log("spawned: unrelated vehicles appeared")
                    end
                end
            end
            if anchor then
                local line = string.format("spawned: id=%s at=%.0f,%.0f,%.0f off_spot=%.1fm cars=%s",
                    anchor.id, anchor.at.X, anchor.at.Y, anchor.at.Z, anchor.gap, table.concat(ids, ","))
                if ticket then receipts[ticket] = {line=line, ids=ids} end
                log(line)
            end
            log("spawned: " .. #added .. " new vehicle(s)")
        end
        api.later(quick and 0.3 or 3, "report", report)
    end

    -- A refusal before SpawnFormation is safe to retry. Once dispatched,
    -- an uncertain answer must be resolved with receipt, never another spawn.
    local spawn = commands.spawn
    function commands.spawn(name, where, pos, dir, mode, ticket)
        if not ticket then return spawn(name, where, pos, dir, mode) end
        local ok, why = pcall(spawn, name, where, pos, dir, mode, ticket)
        if not ok then
            if not receipts[ticket] then return log("spawned: refused " .. tostring(why)) end
            error(why, 0)
        end
    end
end
