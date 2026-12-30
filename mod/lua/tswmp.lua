-- TSW:MP, the part inside the game: moves the empty copies of the other players' trains.
-- Commands come from run\cmd.txt as "<id> <command> [args]".
-- Every change is reverted by a timer, on "stop", or on any error.
-- Loaded by loader.lua (installed as main.lua); edit this file and send "reload", no game restart needed.
local RUN = assert(TSWMP_RUN_DIR, "TSWMP_RUN_DIR is not set")
local CMD, LOG = RUN .. "cmd.txt", RUN .. "mod.log"
local CVAR = "ts2.dbg.RailVehiclePhysicsEnabled"
local SETTER = "SetSimpleEffortOrBrakeCoefficient"
local MAX_SPEED = 3.0 -- m/s

-- The log stays open. Closing it after every line held up a frame for 6 ms on a PC where the antivirus
-- reads a file again each time it is closed, and every command writes two lines.
local log_file
local function log(s)
    local line = os.date("%H:%M:%S ") .. s
    print("[TSWMP] " .. line .. "\n")
    log_file = log_file or io.open(LOG, "a")
    if log_file and not (log_file:write(line, "\n") and log_file:flush()) then
        log_file:close()
        log_file = nil
    end
end

local function try(fn)
    local ok, result = pcall(fn)
    if ok then return result end
end
local function valid(o) return o ~= nil and try(function() return o:IsValid() end) == true end
local function full(o) return try(function() return o:GetFullName() end) or "?" end
local function prop(o, name) return try(function() return o[name] end) end
local function show(v)
    local t = type(v)
    if t == "number" or t == "boolean" or t == "string" then return tostring(v) end
    return "n/a"
end

local function guid_text(v)
    if v == nil then return end
    local a, b, c, d = prop(v, "A"), prop(v, "B"), prop(v, "C"), prop(v, "D")
    if math.type(a) == "integer" and math.type(b) == "integer"
        and math.type(c) == "integer" and math.type(d) == "integer" then
        return string.format("%08X%08X%08X%08X", a & 0xFFFFFFFF, b & 0xFFFFFFFF, c & 0xFFFFFFFF, d & 0xFFFFFFFF)
    end
    local s = try(function() return v:ToString() end)
    if type(s) == "string" and s ~= "" then return s end
end

local function vehicle_guid(comp, owner)
    for _, o in ipairs({ comp, owner }) do
        for _, name in ipairs({ "RailVehicleID", "VehicleGuid", "VehicleID" }) do
            local g = guid_text(prop(o, name))
            if g then return g end
        end
    end
    return "unknown"
end

local function components(strict)
    for _, class in ipairs({ "RailVehicleComponent", "RailVehiclePhysicsComponent" }) do
        local ok, found = pcall(FindAllOf, class)
        if strict then assert(ok, "cannot enumerate vehicles") end
        if ok and found and #found > 0 then return found end
    end
    return {}
end

-- Second result: could the game be asked at all? On foot the answer is "no vehicle", which is fine.
local function player_vehicle()
    local pc = try(function() return FindFirstOf("TS2PrototypePlayerController") end)
    if not valid(pc) then return nil, false end
    local asked = false
    for _, name in ipairs({ "GetReservedDrivableActor", "GetDrivableActor" }) do
        local ok, actor = pcall(function() return pc[name](pc) end)
        if ok then
            asked = true
            if valid(actor) then return full(actor), true end
        end
    end
    return nil, asked
end

local function owner_of(comp) return try(function() return comp:GetOwner() end) end
-- A train that has been taken off the track: its parts stay "valid" for a moment, but must not be touched.
local function gone(comp)
    if not valid(comp) then return true end
    local owner = owner_of(comp)
    return try(function() return owner:IsActorBeingDestroyed() end) == true
end
local function simulating(comp) return try(function() return comp:SimulationComponentsEnabled() end) end
local function velocity(comp) return try(function() return comp:GetForwardsVelocity() end) end

-- Enum properties are read only here, once per command (UE4SS can crash on hot enum reads).
local function describe(comp)
    local owner = owner_of(comp)
    return string.format("id=%s state=%s mode=%s required=%s sim=%s vel=%s player=%s %s",
        vehicle_guid(comp, owner),
        show(prop(comp, "SimPhysicsEnabledState")), show(prop(comp, "CurrentPhysicsMode")),
        show(prop(comp, "bPhysicsRequired")), show(simulating(comp)), show(velocity(comp)),
        show(valid(owner) and full(owner) == player_vehicle()), full(owner))
end

local listed, target = {}, nil
local pending, drive = {}, nil

-- A "report" entry only logs; everything else undoes a change and also runs on stop or error.
local function later(seconds, name, fn)
    pending[#pending + 1] = { at = os.clock() + seconds, name = name, fn = fn }
end

local function run_entry(entry)
    local ok, err = pcall(entry.fn)
    if entry.name ~= "report" and entry.name ~= "keep" then
        log((ok and "reverted " or "REVERT FAILED ") .. entry.name .. (ok and "" or (": " .. tostring(err))))
    elseif not ok then
        log("report failed: " .. tostring(err))
    end
end

local function stop_drive()
    if not drive then return end
    local d = drive
    drive = nil
    if valid(d.comp) then
        local ok, err = pcall(function() d.comp[SETTER](d.comp, 0.0, true) end)
        log(ok and "drive: stopped" or ("drive: STOP FAILED " .. tostring(err)))
    end
end

local follow = nil

local function stop_follow(why)
    if not follow then return end
    local f = follow
    follow = nil
    if valid(f.comp) then
        local ok, err = pcall(function() f.comp[SETTER](f.comp, 0.0, true) end)
        log(ok and ("follow: stopped (" .. why .. ")") or ("follow: STOP FAILED " .. tostring(err)))
    end
end

-- Kinematic follow (kfollow): write the speed of the consist, the game moves it along the rails.
local KIN_K, KIN_CORRECTION = 2.5, 1.5 -- 1/s and m/s: how hard the position error is taken out
local KIN_ACCEL = 2.5  -- m/s2: how much faster than the friend's own the written speed may change
local KIN_BRAKE = 1.5  -- m/s2: slowing down when there is nothing to follow
local KIN_STALE = 0.8  -- s without a new target before it counts as lost
local KIN_LEAD = 0.03  -- s: delay the time stamp cannot see (one frame and the fastest trip)
local KIN_CREEP = 0.043 -- m/s: the game's hold brake eats smaller speeds
-- Indexed by local RailVehicleID, including trains that are braking after a disconnect.
-- The manual "kfollow" command keeps the original target.txt interface.
local kin, braking, native = {}, {}, nil
local function kin_log(k, msg)
    log((k.multi and ("copy " .. k.car.id .. " ") or "") .. "follow: " .. msg)
end

local function clamp(x, limit) return math.max(-limit, math.min(limit, x)) end

local function load_native()
    if native then return native end
    local open, err = package.loadlib(RUN .. "..\\native\\tswkin4.dll", "luaopen_tswkin")
    if not open then error("cannot load tswkin4.dll: " .. tostring(err), 0) end
    local lib = open()
    if lib.api ~= 4 then error("tswkin4.dll needs the local vehicle ID interface (v4)", 0) end
    native = lib
    return native
end

-- EActorConnectionIterationMode::FrontToBack. Resolve the actual consist in this
-- world. Only local actors and their RailVehicleIDs are passed to the DLL.
local function formation_names(comp)
    local actors = try(function() return comp:GetFormation(2) end)
    if type(actors) ~= "table" or #actors == 0 then return end
    local names = {}
    for i, actor in ipairs(actors) do
        actor = try(function() return actor:get() end) or actor
        if not valid(actor) then return end
        local name = full(actor)
        if name == "?" or names[name] then return end
        names[name] = i
    end
    return names, #actors
end

local function same_formation(k)
    local names, count = formation_names(k.car.comp)
    if not names or count ~= #k.cars then return false end
    for _, c in ipairs(k.cars) do
        if not names[c.name] or vehicle_guid(c.comp, owner_of(c.comp)) ~= c.id then return false end
    end
    return true
end

-- No additional speed writes (including the braking ramp) after a change of
-- ownership, composition or physics mode. Read the player's seat every frame.
local function unsafe_set(k, now)
    local mine, known = player_vehicle()
    if not known or mine == "?" or (mine and k.names[mine]) then return "player" end
    for _, c in ipairs(k.cars) do
        if gone(c.comp) then return "gone" end
    end
    if now >= k.check then
        k.check = now + 0.2
        if not same_formation(k) then return "native: formation changed" end
        for _, c in ipairs(k.cars) do
            if simulating(c.comp) ~= false then return "native: simulating" end
            if try(function() return c.comp:IsDerailed() end) ~= false then return "native: derailed" end
        end
    end
end

local function write_speed(master, cmd)
    if master.wph then
        return native.speed(master.comp:GetAddress(), master.id, cmd * master.sign, table.unpack(master.wph))
    end
    return native.speed(master.comp:GetAddress(), master.id, cmd * master.sign)
end

local restore_cab, restore_train
local function kin_end(k, why)
    if kin[k.car.id] ~= k then return end
    if restore_cab and k.cab_original and why ~= "player" and why ~= "gone" and not why:find("^native") then
        local ok, err = pcall(restore_cab, k)
        if not ok then kin_log(k, "cab release: " .. tostring(err)) end
    end
    if restore_train and k.train then
        local ok, err = pcall(restore_train, k)
        if not ok then kin_log(k, "train release: " .. tostring(err)) end
    end
    kin[k.car.id] = nil
    kin_log(k, why == "gone" and "target disappeared" or ("stopped (" .. why .. ")"))
    -- The game's hold brake takes over if the car is unsafe to touch.
    if why ~= "player" and why ~= "gone" and not why:find("^native") and k.cmd and math.abs(k.cmd) > 0.01 then
        k.last, k.check = native.ms() / 1000, 0
        braking[k.car.id] = k
    end
end

local function brake_step(b)
    local now = native.ms() / 1000
    if unsafe_set(b, now) then return false end
    local step = KIN_BRAKE * math.min(now - b.last, 0.1)
    b.last = now
    b.cmd = b.cmd > 0 and math.max(0, b.cmd - step) or math.min(0, b.cmd + step)
    return write_speed(b.master, b.cmd) and b.cmd ~= 0
end

local people, signals, mp_guards, directload
local function revert_all()
    if directload then directload.clear() end
    if mp_guards then mp_guards.clear("mod reset") end
    if people then people.clear("mod reset") end
    if signals then signals.clear("mod reset") end
    for _, k in pairs(kin) do kin_end(k, "revert") end
    stop_follow("revert")
    stop_drive()
    local kept = {} -- half-done sandbox removals: dropping one would leave its dialog on the screen
    while #pending > 0 do
        local entry = table.remove(pending)
        if entry.name == "keep" then
            table.insert(kept, 1, entry)
        elseif entry.name ~= "report" then
            run_entry(entry)
        end
    end
    for _, entry in ipairs(kept) do pending[#pending + 1] = entry end
    if log_file then log_file:close() log_file = nil end -- a reload opens it anew
end

local function require_target()
    if not valid(target) then error("no target, use: list <text> then target <number>", 0) end
    return target
end

local function require_unoccupied(comp)
    comp = comp or require_target()
    local owner = owner_of(comp)
    local mine, known = player_vehicle()
    if not known then error("cannot tell which vehicle is the player's", 0) end
    if mine and valid(owner) and full(owner) == mine then error("target is the player's vehicle", 0) end
    if simulating(comp) == true then error("target is already simulating, pick the empty loco", 0) end
    return comp
end

local function signature(obj, fname)
    local class = try(function() return obj:GetClass() end)
    while valid(class) do
        local found
        class:ForEachFunction(function(f)
            if f:GetFName():ToString() == fname then found = f return true end
        end)
        if found then
            local list = {}
            found:ForEachProperty(function(p)
                list[#list + 1] = { p:GetFName():ToString(), p:GetClass():GetFName():ToString() }
            end)
            return list
        end
        class = class:GetSuperStruct()
    end
end

local function signature_text(list)
    if not list then return "not found" end
    local parts = {}
    for _, p in ipairs(list) do parts[#parts + 1] = p[1] .. ":" .. p[2] end
    return "(" .. table.concat(parts, ", ") .. ")"
end

local function library() return StaticFindObject("/Script/Engine.Default__KismetSystemLibrary") end
local function controller() return FindFirstOf("PlayerController") end

local function read_cvar()
    local v = try(function() return library():GetConsoleVariableIntValue(controller(), CVAR) end)
    if v == nil then v = try(function() return library():GetConsoleVariableIntValue(CVAR) end) end
    return v
end

local function write_cvar(value)
    local pc = controller()
    library():ExecuteConsoleCommand(pc, CVAR .. " " .. value, pc)
end

local function number_arg(value, low, high, label)
    local n = tonumber(value)
    if not n or n ~= n or n < low or n > high then
        error(string.format("%s must be %s..%s", label, low, high), 0)
    end
    return n
end

-- Auto mode: keep physics on for every vehicle while a level with trains is loaded.
-- It is switched on only after the level has settled, the way it was tested, and off again on a level change.
local SETTLE, CHECK = 10, 1 -- seconds
local auto = TSWMP_AUTO ~= false
do -- start.ps1 -Coop and -AutoEnter write 0 so auto physics stays off in that session
    local f = io.open(RUN .. "auto.txt", "r")
    if f then
        if f:read("l") == "0" then auto = false end
        f:close()
    end
end
local level = { id = nil, since = nil, on = false, next = 0 }

local function count_vehicles()
    local n = 0
    for _, comp in ipairs(components()) do
        if valid(comp) and not full(owner_of(comp)):find("Default__", 1, true) then n = n + 1 end
    end
    return n
end

local function keep_physics(now)
    if not auto or now < level.next then return end
    level.next = now + CHECK
    local pc = controller()
    local id = valid(pc) and full(pc) or nil
    if id ~= level.id then
        -- the player controller is recreated with every level
        if level.on then
            write_cvar(2)
            log("auto: level changed, switch back to 2")
        end
        level.id, level.since, level.on = id, nil, false
    end
    if not id then return end
    if not level.on then
        local n = count_vehicles()
        if n == 0 then level.since = nil return end
        level.since = level.since or now
        if now - level.since < SETTLE then return end
        level.on = true
        log(string.format("auto: physics on for %d vehicles", n))
    end
    if read_cvar() ~= 1 then write_cvar(1) end
end

-- A level that loads with the switch already on derailed a parked consist (seen in game 27.12),
-- so switch it off before the load starts. A hook cannot be removed, hence the global indirection:
-- it is registered once per game session and a reload only replaces the function it calls.
TSWMPBeforeLoad = function()
    if not level.on then return end
    write_cvar(2)
    level.id, level.since, level.on = nil, nil, false
    log("auto: level is about to load, switch back to 2")
end
if RegisterLoadMapPreHook and not TSWMPHooked then
    local ok, err = pcall(RegisterLoadMapPreHook, function()
        if TSWMPBeforeLoad then pcall(TSWMPBeforeLoad) end
    end)
    TSWMPHooked = ok
    log(ok and "map load hook registered" or ("map load hook failed: " .. tostring(err)))
end

-- Follow mode: copy another train's movement with simple physics.
-- run\target.txt holds "<seq> <signed distance along the track, m> <speed, m/s>", written by the bridge.
local TARGET = RUN .. "target.txt"
local KP, KV, MAX_EFFORT, STALE = 0.8, 1.6, 0.7, 1.0
local MAX_GAP = 40 -- m: a jump this big is a restart or a mistake, not movement. Above the bridge's 35 m
                   -- halt: after a freeze at speed the copy closes the gap or is halted, never left holding
local MAX_LAG = 40 -- m: the effort follow catches up this far; a late brake release alone costs 20 m
local CATCH_UP = 2.0 -- m/s: at most this much over the leader's speed to close a gap
local LEAD = 0.25 -- s: the train answers late, so aim where the leader is about to be

local function read_target(path)
    local f = io.open(path or TARGET, "r")
    if not f then return end
    local line = f:read("l")
    f:close()
    if not line then return end
    local seq, s, v = line:match("^(%d+) (%S+) (%S+)")
    s, v = tonumber(s), tonumber(v)
    -- kfollow only: when the state was true, in ms on native.ms()'s clock
    local stamp = tonumber(line:match("^%d+ %S+ %S+ (%S+)"))
    if seq and s and v and math.abs(s) < math.huge and math.abs(v) < math.huge
        and (not stamp or math.abs(stamp) < math.huge) then return seq, s, v, stamp end
end

local function follow_step(now)
    local f = follow
    if gone(f.comp) then
        follow = nil
        log("follow: target disappeared")
        return
    end
    local v = tonumber(velocity(f.comp))
    if not v then return stop_follow("no velocity") end
    f.s = f.s + v * math.min(now - f.last, 0.5)
    f.last = now
    if now > f.ends then return stop_follow("time") end
    if math.abs(f.s) > f.limit or math.abs(v) > f.max_speed then return stop_follow("limit") end

    local seq, s, tv = read_target()
    if seq and seq ~= f.seq then
        if f.seen and now > f.seen and now - f.seen <= STALE then
            local a = math.max(-1.0, math.min(1.0, (tv - f.tv) / (now - f.seen)))
            f.ta = 0.6 * f.ta + 0.4 * a
        else
            f.ta = 0.0
        end
        f.seq, f.ts, f.tv, f.seen = seq, s, tv, now
    end

    local effort, hold = 0.0, true
    local want, speed = f.s, 0.0
    if f.seen and now - f.seen <= STALE then
        local ahead = now - f.seen + LEAD
        want, speed = f.ts + f.tv * ahead, f.tv + f.ta * LEAD
        if speed * f.tv < 0 or math.abs(f.tv) < 0.05 then speed, want = f.tv, f.ts end
        local err = want - f.s
        if math.abs(err) > MAX_LAG then
            if not f.lost then log(string.format("follow: target is %.1f m away, holding", err)) end
            f.lost = true
        elseif not (math.abs(speed) < 0.05 and math.abs(err) < 0.25) then
            -- close the gap without racing into the speed limit
            local top = math.max(f.max_speed - 0.5, f.max_speed * 0.8)
            local aim = speed + math.max(-CATCH_UP, math.min(CATCH_UP, KP / KV * err))
            local accel = f.ta + KV * (math.max(-top, math.min(top, aim)) - v)
            -- an opposite effort brakes weakly and ends up reversing; the stop flag brakes about 1.3 m/s2
            if accel * v < 0 and math.abs(accel) > 0.3 and math.abs(v) > 0.15 then
                effort, hold = 0.0, true
            else
                effort, hold = math.max(-MAX_EFFORT, math.min(MAX_EFFORT, accel / f.gain)), false
            end
        end
    end
    f.comp[SETTER](f.comp, effort, hold)
    if now >= f.report then
        f.report = now + 1
        log(string.format("follow: want=%.2f at=%.2f v=%.2f/%.2f effort=%.2f hold=%s",
            want, f.s, v, speed, effort, tostring(hold)))
    end
end

local commands = {}

function commands.auto(value)
    auto = number_arg(value, 0, 1, "auto") == 1
    level.id, level.since, level.on = nil, nil, false
    if not auto then write_cvar(2) end
    log("auto: " .. (auto and "enabled" or "disabled"))
end

-- find <text>: names and parameters of the selected vehicle's functions that contain the text.
-- Nothing is called or read; this is how to learn what the game offers about the track.
function commands.find(text)
    local comp = require_target()
    if not text then error("usage: find <text>", 0) end
    local seen, count = {}, 0
    for _, object in ipairs({ comp, owner_of(comp) }) do
        local class = try(function() return object:GetClass() end)
        while valid(class) and not seen[full(class)] do
            seen[full(class)] = true
            local matched = {}
            class:ForEachFunction(function(f)
                local name = f:GetFName():ToString()
                if name:lower():find(text:lower(), 1, true) then matched[#matched + 1] = { name, f } end
            end)
            for _, m in ipairs(matched) do
                count = count + 1
                if count <= 60 then
                    local params = {}
                    m[2]:ForEachProperty(function(p)
                        params[#params + 1] = { p:GetFName():ToString(), p:GetClass():GetFName():ToString() }
                    end)
                    log(string.format("find: %s.%s%s", full(class):match("[^%./]+$"), m[1], signature_text(params)))
                end
            end
            class = class:GetSuperStruct()
        end
    end
    log(string.format("find: %d functions matched %s", count, text))
end

-- No enum reads here: many vehicles in one tick is the case UE4SS can crash on.
function commands.list(text)
    listed = {}
    local total, mine, players = 0, player_vehicle(), 0
    for _, comp in ipairs(components()) do
        if valid(comp) then
            local owner = owner_of(comp)
            local name = full(owner)
            if not name:find("Default__", 1, true) then
                total = total + 1
                if name == mine then players = players + 1 end
                if not text or name:lower():find(text:lower(), 1, true) then
                    listed[#listed + 1] = comp
                    if #listed <= 40 then
                        log(string.format("#%d id=%s sim=%s player=%s %s", #listed, vehicle_guid(comp, owner),
                            show(simulating(comp)), show(name == mine), name))
                    end
                end
            end
        end
    end
    log(string.format("list: %d matched of %d vehicles, player vehicles %d", #listed, total, players))
end

function commands.target(number)
    local comp = listed[math.tointeger(tonumber(number)) or 0]
    if not valid(comp) then error("unknown number, run list first", 0) end
    revert_all()
    target = comp
    log("target " .. describe(comp))
end

function commands.status()
    log("status " .. describe(require_target()))
    log("cvar " .. CVAR .. "=" .. show(read_cvar()))
end

function commands.sig()
    log(SETTER .. " " .. signature_text(signature(require_target(), SETTER)))
end

-- How many vehicles currently simulate (function calls only, no enum reads).
function commands.count()
    local on, total = 0, 0
    for _, comp in ipairs(components()) do
        if valid(comp) then
            total = total + 1
            if simulating(comp) == true then on = on + 1 end
        end
    end
    log(string.format("count: simulating %d of %d", on, total))
end

-- Phase 1: simple physics on the empty loco. Accelerate, then stop with bStop.
-- A negative effort is NOT a brake: it drives the train the other way (seen in game 27.12).
function commands.simple(effort, seconds)
    local comp = require_unoccupied()
    effort = number_arg(effort, -0.3, 0.3, "effort")
    seconds = number_arg(seconds, 1, 6, "seconds")
    local list = signature(comp, SETTER)
    if not (list and #list == 2 and list[1][2] == "FloatProperty" and list[2][2] == "BoolProperty") then
        error("unexpected signature " .. signature_text(list), 0)
    end
    stop_drive()
    log("drive: before " .. describe(comp))
    comp[SETTER](comp, effort, false)
    local now = os.clock()
    drive = { comp = comp, brake_at = now + seconds, stop_at = now + seconds + 8, report_at = now, braking = false }
end

-- Phase 2: ask for full physics on this vehicle only.
function commands.required(seconds)
    revert_all()
    local comp = require_unoccupied()
    seconds = number_arg(seconds, 1, 600, "seconds")
    local before = prop(comp, "bPhysicsRequired")
    if type(before) ~= "boolean" then error("bPhysicsRequired is not readable", 0) end
    later(seconds, "bPhysicsRequired=" .. tostring(before), function()
        if valid(comp) then comp.bPhysicsRequired = before end
    end)
    comp.bPhysicsRequired = true
    log("required: set true")
    later(2, "report", function() if valid(comp) then log("required: after 2 s " .. describe(comp)) end end)
end

-- Phase 3: the game's own global switch. Affects every vehicle on the map.
function commands.cvar(seconds)
    seconds = number_arg(seconds, 1, 600, "seconds")
    revert_all()
    local before = read_cvar()
    -- 0 can also mean "not found"; the player's loco simulates, so only 1 or 2 are believable.
    local restore = (before == 1 or before == 2) and before or 2
    later(seconds, CVAR .. "=" .. restore, function() write_cvar(restore) end)
    write_cvar(1)
    log(string.format("cvar: before=%s after=%s restore=%d", show(before), show(read_cvar()), restore))
    later(2, "report", function()
        commands.count()
        if valid(target) then log("cvar: after 2 s " .. describe(target)) end
    end)
end

local reload_requested = false

function commands.reload()
    reload_requested = true
end

-- lead <number> <effort>: nudge a SECOND empty loco for 4 s while follow keeps running (test leader).
function commands.lead(number, effort)
    local comp = listed[math.tointeger(tonumber(number)) or 0]
    if not valid(comp) then error("unknown number, run list first", 0) end
    if follow and full(owner_of(comp)) == full(owner_of(follow.comp)) then error("that is the follower", 0) end
    if simulating(comp) == true then error("that loco is already simulating", 0) end
    effort = number_arg(effort, -0.2, 0.2, "effort")
    stop_drive()
    comp[SETTER](comp, effort, false)
    local now = os.clock()
    drive = { comp = comp, brake_at = now + 4, stop_at = now + 8, report_at = now, braking = false }
    log("lead: " .. describe(comp))
end

local function class_of(owner) return full(owner):match("^(%S+)") end

local function each_vehicle()
    local found = {}
    for _, comp in ipairs(components()) do
        if valid(comp) then
            local owner = owner_of(comp)
            if valid(owner) and not full(owner):find("Default__", 1, true) then
                found[#found + 1] = { comp = comp, owner = owner }
            end
        end
    end
    return found
end

-- The vehicle the player is in, so the bridge can say which loco to send.
function commands.me()
    local mine = player_vehicle()
    for _, v in ipairs(each_vehicle()) do
        if full(v.owner) == mine then
            log(string.format("me: id=%s class=%s", vehicle_guid(v.comp, v.owner), class_of(v.owner)))
            return
        end
    end
    log("me: none")
end

local function lookup(id)
    for _, v in ipairs(each_vehicle()) do
        if not gone(v.comp) and vehicle_guid(v.comp, v.owner) == id then return v end
    end
    error("no vehicle with id " .. tostring(id), 0)
end

function commands.select(id)
    local v = lookup(id)
    revert_all()
    target = v.comp
    log(string.format("select: id=%s class=%s", id, class_of(v.owner)))
end

-- Query without changing the manual selection or stopping other trains.
function commands.kinfo(id)
    local v = lookup(id)
    log(string.format("kinfo: id=%s class=%s", id, class_of(v.owner)))
end

-- follow <seconds> <gain: m/s2 per unit of effort> [max speed m/s] [max distance m]
function commands.follow(seconds, gain, max_speed, max_distance)
    if auto then
        commands.auto(0)
        error("auto physics was on; it is off now, send follow again", 0)
    end
    revert_all()
    local comp = require_unoccupied()
    seconds = number_arg(seconds, 5, 3600, "seconds")
    gain = number_arg(gain or "3.7", 0.2, 20, "gain")
    max_speed = number_arg(max_speed or MAX_SPEED, 0.5, 10, "max speed")
    max_distance = number_arg(max_distance or 60, 5, 2000, "max distance")
    local list = signature(comp, SETTER)
    if not (list and #list == 2 and list[1][2] == "FloatProperty" and list[2][2] == "BoolProperty") then
        error("unexpected signature " .. signature_text(list), 0)
    end
    local now = os.clock()
    follow = { comp = comp, gain = gain, ta = 0.0, s = 0.0, last = now, ends = now + seconds, report = now,
               limit = max_distance, max_speed = max_speed, seq = read_target() } -- a leftover target is not a fresh one
    log("follow: started")
end

local function start_kin(seconds, max_speed, max_distance, expected, multi, join_seq)
    if auto then
        commands.auto(0)
        error("auto physics was on; it is off now, send follow again", 0)
    end
    if not multi then revert_all() end
    if multi and (drive or follow) then error("manual drive active", 0) end
    local comp = require_unoccupied(multi and lookup(expected).comp or nil)
    seconds = number_arg(seconds, 5, 3600, "seconds")
    max_speed = number_arg(max_speed or MAX_SPEED, 0.5, 41, "max speed") -- tswkin4.dll refuses more
    max_distance = number_arg(max_distance or 60, 5, 100000, "max distance")
    load_native()

    local names, count = formation_names(comp)
    if not names then error("cannot resolve the current formation", 0) end
    local anchor = full(owner_of(comp))
    if not names[anchor] then error("selected vehicle missing from formation", 0) end
    local cars, ids, car = {}, {}, nil
    for _, v in ipairs(each_vehicle()) do
        local name = full(v.owner)
        local index = names[name]
        if index then
            local id = vehicle_guid(v.comp, v.owner)
            if #id ~= 32 or not id:match("^[A-F0-9]+$") or not id:find("[^0]") or gone(v.comp) then
                error("invalid vehicle in formation", 0)
            end
            if cars[index] or ids[id] then error("duplicate car in formation", 0) end
            local c = { comp = v.comp, name = name, id = id }
            cars[index], ids[id] = c, true
            if name == anchor then car = c end
        end
    end
    if not car or car.comp:GetAddress() ~= comp:GetAddress() or (expected and car.id ~= expected) then
        error("selected vehicle changed", 0)
    end
    local mine, known = player_vehicle()
    if not known or mine == "?" or (mine and names[mine]) then error("the player is in this set", 0) end
    local master, a, b
    for i = 1, count do
        local c = cars[i]
        if not c then error("a car of the set is missing", 0) end
        if simulating(c.comp) ~= false then error("a car of the set is simulating", 0) end
        if try(function() return c.comp:IsDerailed() end) ~= false then error("derailed or unavailable", 0) end
        local s, why = native.snapshot(c.comp:GetAddress(), c.id)
        if not s then error("native: " .. tostring(why), 0) end
        if c == car then a = s end
        if s.role == 1 then
            if master then error("two master cars", 0) end
            master, b = c, s
        end
    end
    if not master then error("no master car", 0) end
    -- Only known WPH sets use a generated mode-3 master. The DLL rechecks the
    -- GUID, role, relative position and physics mode of every member on every write.
    if b.state == 0 and b.mode == 3 then
        if master.id ~= "AA49275F4466E64ED8815292809F9C12" then
            local classes = {}
            for i, item in ipairs(cars) do classes[i] = class_of(owner_of(item.comp)) end
            local emu = count == 4 and classes[1] == "RVM_WPH_DB_BR422_Cab_Base_C"
                       and classes[2] == "RVM_WPH_DB_BR432_Pantograph_C"
                       and classes[3] == "RVM_WPH_DB_BR432_NoPantograph_C"
                       and classes[4] == "RVM_WPH_DB_BR422_RearCab_C"
            local freight = count == 11 and classes[1] == "RVM_WPH_MRCE_BR185-5_C"
            for i = 2, count do
                if classes[i] ~= "RVM_WPH_Shimmns-TTU_722_C" then freight = false end
            end
            if master ~= cars[2] or not (emu or freight) then
                error("native: unsupported mode-3 formation", 0)
            end
            master.wph = {}
            for _, item in ipairs(cars) do
                if item ~= master then
                    table.insert(master.wph, item.comp:GetAddress())
                    table.insert(master.wph, item.id)
                end
            end
        end
    elseif b.state ~= 1 or b.mode ~= 2 then
        error("native: master is not kinematic", 0)
    end
    local facing = a.fx * b.fx + a.fy * b.fy + a.fz * b.fz
    if math.abs(facing) < 0.9 then error("the cars of the set are not aligned", 0) end
    master.sign = facing > 0 and 1 or -1 -- the master may be turned the other way

    -- Two different vehicle IDs may belong to the same set. Never write its master twice.
    local function overlaps(other)
        for name in pairs(names) do if other.names[name] then return true end end
    end
    for _, other in pairs(kin) do
        if overlaps(other) then error("formation already controlled", 0) end
    end
    local path = multi and (RUN .. "target-" .. car.id .. ".txt") or TARGET
    local now = native.ms() / 1000
    local k = { car = car, multi = multi, path = path, began = now, cars = cars, names = names, master = master, x = a.x, y = a.y, z = a.z,
            s = 0.0, ta = 0.0, last = now, ends = now + seconds, read = 0, check = 0, report = now,
            limit = max_distance, max_speed = max_speed, seq = read_target(path) }
    if join_seq then
        -- Only use the exact timestamped target requested by this bridge.
        -- Do not accelerate from rest while the real train runs away.
        local seq, s, v, stamp = read_target(path)
        local age = stamp and (now - stamp/1000)
        if not multi or seq ~= join_seq or not age or age < -0.05 or age > 0.45
           or math.abs(v) > max_speed - 0.1 or math.abs(s + v * age) > 12
           or (math.abs(a.v) > 0.5 and math.abs(a.v - v) > 4) then
            error("moving join stale or outside envelope", 0)
        end
        k.ts, k.tv, k.stamp, k.seen, k.cmd = s, v, stamp/1000, now, v
        kin_log(k, string.format("joining moving train v=%.3f gap=%.3f", v, s + v*age))
    end
    master.comp[SETTER](master.comp, 0.0, true)
    for id, other in pairs(braking) do
        if overlaps(other) then braking[id] = nil end
    end
    if multi then k.passenger_cars = ids end
    kin[car.id] = k
    kin_log(k, string.format("started (kinematic) anchor=%s master=%s cars=%d sign=%d fwd=%.5f,%.5f",
        car.id, master.id, count, master.sign, a.fx, a.fy))
end

function commands.kfollow(seconds, max_speed, max_distance, expected)
    start_kin(seconds, max_speed, max_distance, expected, false)
end

-- kadd <local ID> <seconds> <speed cap> <distance cap> / kdrop <local ID>
function commands.kadd(id, seconds, max_speed, max_distance, join_seq)
    if not id then error("expected vehicle ID", 0) end
    start_kin(seconds, max_speed, max_distance, id, true, join_seq)
end

function commands.kdrop(id)
    local k = kin[id]
    if k and k.multi then kin_end(k, "release") end
    log("kdrop: done " .. tostring(id))
end

-- The copy a passenger rides in is steered by what is felt inside, not by where it is. Uneven frames
-- and states a few decimetres off make the error jump though nobody did anything, and a PC that stands
-- still for half a second leaves the copy metres behind: the game never gives that time back. Chased at
-- full gain all of it is felt as the train jerking to and fro. So with somebody aboard the friend's own
-- speed and braking come through at once, and on top of them the copy never changes speed faster than
-- RIDE_ACCEL, however far behind it is. From outside the lag cannot be seen. Only when its speed is far
-- from the friend's, after the link was gone or they stopped dead, may it hurry: left that far off it
-- falls MAX_GAP behind and gives up.
-- Every other copy keeps the precise follow. Numbers from replays of real rides.
local RIDE_K = 0.5                          -- per second
local RIDE_ACCEL = 0.4                      -- m/s2
local RIDE_CATCH = 1.0                      -- m/s at most to make up lost ground
local RIDE_SMOOTH, RIDE_BAND = 0.3, 0.15    -- s the error is averaged over; m of it left alone
local function ride_correction(k, dt, speed, err)
    local car = people and people.onboard()
    if car and k.passenger_cars and k.passenger_cars[car] then k.aboard = k.last end
    -- Walking from one car to the next the game loses the train under the player for a moment.
    if k.aboard and k.last - k.aboard < 2.0 then
        local prev = k.ride_error or err
        k.ride_error = prev + (err - prev) * (1 - math.exp(-math.max(0, dt) / RIDE_SMOOTH))
        local e = k.ride_error
        e = e > 0 and math.max(0, e - RIDE_BAND) or math.min(0, e + RIDE_BAND)
        local off = math.abs(speed - (k.cmd or speed))
        -- A long way behind a moving friend it may make up ground a bit faster: at 35 m the bridge gives up.
        local top = e * k.tv > 0 and math.max(RIDE_CATCH, math.min(KIN_CORRECTION, math.abs(e) / 10)) or RIDE_CATCH
        local catch = clamp(RIDE_K * e, top)
        -- Standing, the friend's position is exact and the bridge checks it: end on it, braking in time.
        if math.abs(k.tv) < 0.05 then
            catch = clamp((err < 0 and -1 or 1) * math.sqrt(RIDE_ACCEL * math.abs(err)), top)
        end
        -- one m/s2 more for every m/s off beyond the catch-up, never quicker than the precise follow
        return catch, math.min(KIN_ACCEL, RIDE_ACCEL + math.max(0, off - top))
    end
    k.ride_error = nil
    return clamp(KIN_K * err, KIN_CORRECTION), KIN_ACCEL
end

local function kin_step(k)
    local now = native.ms() / 1000
    local reason = unsafe_set(k, now)
    if reason then return kin_end(k, reason) end
    -- A killed bridge cannot send kdrop. Retire only that stale binding after braking starts.
    if k.multi and now - (k.seen or k.began) > 5 then return kin_end(k, "timeout") end

    local snap, why = native.snapshot(k.car.comp:GetAddress(), k.car.id)
    if not snap then return kin_end(k, "native: " .. tostring(why)) end
    local dt = now - k.last
    k.last = now
    local v = snap.v
    local step = ((snap.x - k.x) * snap.fx + (snap.y - k.y) * snap.fy + (snap.z - k.z) * snap.fz) * 0.01
    k.x, k.y, k.z = snap.x, snap.y, snap.z
    -- snap is in far coordinates, which do not move with the world origin, and the game advances a train
    -- in 1/60 s steps that need not match this clock: several can land between two samples a few ms apart.
    -- All of that was travelled; only a jump no catch-up could explain is left uncounted.
    if math.abs(step) > (math.abs(v) + 2) * (dt + 1.0) + 0.5 then step = v * dt end
    k.s = k.s + step
    if now > k.ends then return kin_end(k, "time") end
    if math.abs(k.s) > k.limit or math.abs(v) > k.max_speed + 0.5 then return kin_end(k, "limit") end

    if now >= k.read then
        k.read = now + 0.025
        local seq, s, tv, stamp = read_target(k.path)
        if seq and seq ~= k.seq then
            stamp = stamp and stamp / 1000 or now
            if not k.seen or now - k.seen > KIN_STALE then
                k.ta = 0.0
            elseif stamp > k.stamp + 0.02 then
                k.ta = 0.5 * k.ta + 0.5 * clamp((tv - k.tv) / (stamp - k.stamp), 2.0)
            end
            k.seq, k.ts, k.tv, k.stamp, k.seen = seq, s, tv, stamp, now
        end
    end

    local goal, rate, age, want, err = 0.0, KIN_BRAKE, 0.0, k.s, 0.0
    if k.seen and now - k.seen <= KIN_STALE then
        age = math.max(0.0, math.min(now - k.stamp, KIN_STALE)) + KIN_LEAD
        local moving = math.abs(k.tv) >= 0.05
        local speed = moving and k.tv + k.ta * age or k.tv
        if speed * k.tv < 0 then speed = 0.0 end -- coming to a stop, not turning round
        want = k.ts + (moving and (k.tv + speed) / 2 * age or 0.0)
        err = want - k.s
        if math.abs(err) > MAX_GAP then
            if not k.lost then kin_log(k, string.format("target is %.1f m away, holding", err)) end
            k.lost = true
        else
            -- The friend's own acceleration comes on top: a ramp hardly quicker than theirs never closes a
            -- gap opened while both speed up. At rest k.ta is 0.
            local correction, accel = ride_correction(k, dt, speed, err)
            k.lost, rate = false, accel + math.abs(k.ta)
            if moving or math.abs(err) >= 0.003 then
                goal = speed + correction
                if not moving and math.abs(goal) < KIN_CREEP then goal = err > 0 and KIN_CREEP or -KIN_CREEP end
            end
        end
    end

    if not k.seen or now - k.seen > KIN_STALE or k.lost then k.ride_error = nil end
    local cmd = k.cmd or v
    cmd = clamp(cmd + clamp(goal - cmd, rate * math.min(dt, 0.1)), k.max_speed - 0.1)
    k.cmd = cmd
    if cmd ~= 0 or math.abs(v) > 0.0005 then
        local ok, refused = write_speed(k.master, cmd)
        if not ok then return kin_end(k, "native: " .. tostring(refused)) end
    end
    if now >= k.report then
        k.report = now + 0.5
        kin_log(k, string.format("want=%.3f at=%.3f v=%.2f cmd=%.2f err=%+.3f age=%.0f",
            want, k.s, v, cmd, err, age * 1000))
    end
end

-- "stop" means everything off, auto mode included ("auto 1" turns it back on).
function commands.stop()
    revert_all()
    if auto then commands.auto(0) end
    log("stop: done")
end

local function read_command()
    local f = io.open(CMD, "r")
    if not f then return end
    local line = f:read("l")
    f:close()
    if not line then return end
    local words = {}
    for w in line:gmatch("%S+") do words[#words + 1] = w end
    return words[1], words[2], { table.unpack(words, 3) }
end

-- near / spawn live in their own file; without it everything else still works.
local spawn_loaded, spawn_why = pcall(function()
    local dir = TSWMP_SOURCE:match("^(.*[/\\])") or ""
    assert(loadfile(dir .. "spawn.lua"))()(commands, {
        log = log, valid = valid, guid_text = guid_text, components = components,
        vehicle_guid = vehicle_guid, owner_of = owner_of, later = later, formation_names = formation_names,
        can_retire = function(comp, id)
            local mine, known = player_vehicle()
            if not known or mine or drive or follow or auto or simulating(comp) ~= false then return false end
            local name = full(owner_of(comp))
            for _, pool in ipairs({kin, braking}) do
                for _, k in pairs(pool) do if k.names[name] then return false end end
            end
            local s = load_native().snapshot(comp:GetAddress(), id)
            return s and math.abs(s.v) < 0.02 and comp:IsDerailed() == false
        end,
        rail_sample = function(comp, id)
            local lib = load_native()
            return assert(lib.snapshot(comp:GetAddress(), id)), lib.ms()
        end,
    })
end)
if not spawn_loaded then log("spawn.lua not loaded: " .. tostring(spawn_why)) end
local switches_loaded, switches_why = pcall(function()
    local dir = TSWMP_SOURCE:match("^(.*[/\\])") or ""
    assert(loadfile(dir .. "switches.lua"))()(commands, { log = log, valid = valid, guid_text = guid_text,
                                                       components = components, owner_of = owner_of })
end)
if not switches_loaded then log("switches.lua not loaded: " .. tostring(switches_why)) end

local cab_loaded, cab_why = pcall(function()
    local dir = TSWMP_SOURCE:match("^(.*[/\\])") or ""
    restore_cab = assert(loadfile(dir .. "cab.lua"))()(commands, {
        log = log, lookup = lookup, valid = valid, class_of = class_of, player_vehicle = player_vehicle,
        kin = kin, unsafe_set = unsafe_set, now = function() return native.ms() / 1000 end,
        each_vehicle = each_vehicle, guid = vehicle_guid,
        -- Vehicle actors stay at 0,0,0: the component answers in far coordinates, the player in near ones.
        player_at = function()
            local pc = FindFirstOf("TS2PrototypePlayerController")
            local pawn = pc:GetDriverPawn()
            assert(valid(pawn), "no driver pawn")
            local at = pawn:K2_GetActorLocation()
            local origin = StaticFindObject("/Script/Engine.Default__GameplayStatics"):GetWorldOriginLocation(pc)
            return { X = at.X + origin.X, Y = at.Y + origin.Y, Z = at.Z + origin.Z }
        end,
        distance = function(comp, at)
            local p = comp:GetPosition()
            return math.sqrt((p.X - at.X)^2 + (p.Y - at.Y)^2 + (p.Z - at.Z)^2) / 100
        end,
    })
end)
if not cab_loaded then log("cab.lua not loaded: " .. tostring(cab_why)) end

-- The controls of any train that has a file in mod/trains. Not published yet: without train.lua nothing changes.
local train_loaded, train_why = pcall(function()
    local dir = TSWMP_SOURCE:match("^(.*[/\\])") or ""
    local there = io.open(dir .. "train.lua")
    if not there then return end
    there:close()
    restore_train = assert(loadfile(dir .. "train.lua"))()(commands, {
        run = RUN, log = log, lookup = lookup, valid = valid, class_of = class_of, player_vehicle = player_vehicle,
        kin = kin, unsafe_set = unsafe_set, now = function() return native.ms() / 1000 end,
        each_vehicle = each_vehicle, guid = vehicle_guid, formation_names = formation_names,
    })
end)
if not train_loaded then log("train.lua not loaded: " .. tostring(train_why)) end

-- The other players as people: files of its own, no commands, and never a reason to stop a train.
local people_loaded, people_why = pcall(function()
    local dir = TSWMP_SOURCE:match("^(.*[/\\])") or ""
    people = assert(loadfile(dir .. "people.lua"))()({ log = log, valid = valid, run = RUN, lookup = lookup,
                                                      vehicle_guid = vehicle_guid })
end)
if not people_loaded then log("people.lua not loaded: " .. tostring(people_why)) end
function commands.people() assert(people, "people.lua is not loaded").report() end

local pax_loaded, pax_why = pcall(function()
    local dir = TSWMP_SOURCE:match("^(.*[/\\])") or ""
    assert(loadfile(dir .. "passenger.lua"))()(commands, {
        log=log, valid=valid, lookup=lookup, class_of=class_of, each_vehicle=each_vehicle,
        formation_names=formation_names, guid=vehicle_guid, player_vehicle=player_vehicle, kin=kin,
        unsafe_set=unsafe_set, now=function() return native.ms() / 1000 end
    })
end)
if not pax_loaded then log("passenger.lua not loaded: " .. tostring(pax_why)) end

local signals_loaded, signals_why = pcall(function()
    local dir = TSWMP_SOURCE:match("^(.*[/\\])") or ""
    signals = assert(loadfile(dir .. "signals.lua"))()(commands, { log=log, valid=valid, run=RUN, guid_text=guid_text })
end)
if not signals_loaded then log("signals.lua not loaded: " .. tostring(signals_why)) end

local guards_loaded, guards_why = pcall(function()
    local dir = TSWMP_SOURCE:match("^(.*[/\\])") or ""
    mp_guards = assert(loadfile(dir .. "mp_guards.lua"))()(commands, { log=log, valid=valid })
end)
if not guards_loaded then log("mp_guards.lua not loaded: " .. tostring(guards_why)) end

local dl_loaded, dl_why = pcall(function()
    local dir = TSWMP_SOURCE:match("^(.*[/\\])") or ""
    directload = assert(loadfile(dir .. "directload.lua"))().register(commands, { log=log, valid=valid })
end)
if not dl_loaded then log("directload.lua not loaded: " .. tostring(dl_why)) end

-- A command left over from an earlier session is never replayed.
local last_id = read_command()

-- Questions that change nothing: the co-op bridge asks them while the menus are still being walked.
local HARMLESS = { paxmark = true, receipt = true, paused = true, pawn = true, me = true, level = true, trains = true, at = true, near = true, count = true,
                   jids = true, jstates = true, signals = true, sigplates = true, sigdiag = true, mpguards = true, loaddiag = true, cabread = true, cabpeek = true, cabnear = true, trainread = true, people = true,
                   brread = true, paxread = true, lightread = true, destread = true,
                   where = true, shift = true, locate = true, rail = true, switches = true, junctions = true }

-- Consume the launcher's one-shot request before loading any menu code. A
-- mod reload, a map change or a return to Home must never repeat Play Now.
local function begin_entry()
    if TSWMPEntryChecked then return end
    TSWMPEntryChecked = true
    local path = RUN .. "autoenter.txt"
    local f = io.open(path, "r")
    if not f then return end
    local line = f:read(64) or ""
    f:close()
    assert(os.remove(path), "could not consume autoenter.txt")
    local mode, expires = line:match("^(%a+) (%d+)\r?\n?$")
    local ttl = expires and tonumber(expires) - os.time()
    assert(#line < 64 and ttl and ttl > 0 and ttl <= 300, "invalid or expired autoenter.txt")
    assert(not auto, "auto physics must be off")
    local dir = TSWMP_SOURCE:match("^(.*[/\\])") or ""
    return assert(loadfile(dir .. "autoenter.lua"))()(mode, log)
end

local loaded, entry = pcall(begin_entry)
if not loaded then log("autoenter STOP: " .. tostring(entry)) entry = nil end

local function tick()
    local id, name, args = read_command()
    if id and name and id ~= last_id then
        last_id = id
        if entry and not HARMLESS[name] then entry = nil log("autoenter STOP: command " .. name) end
        log("> " .. table.concat({ id, name, table.unpack(args) }, " "))
        if HARMLESS[name] or name == "jset" or name == "jalign" or name == "sigset" or name == "directload" or name == "cabapply" or name == "cabset" or name == "door"
            or name == "trainapply"
            or name == "kinfo" or name == "kadd" or name == "kdrop" or name == "brapply" or name == "paxapply" or name == "lightapply" or name == "destapply"
            or name == "spawn" or name == "retire" or name == "remove" or name == "clear" then
            -- A refused world operation or a bad train must not stop the other copies.
            local ok, why = pcall(commands[name], table.unpack(args))
            if not ok then log("error: " .. tostring(why)) end
        elseif commands[name] then commands[name](table.unpack(args)) else error("unknown command " .. name, 0) end
    end
    local now = os.clock()
    if entry then
        local ok, finished = pcall(entry, now)
        if not ok or finished then entry = nil end
        if not ok then log("autoenter STOP: " .. tostring(finished)) end
    end
    if drive then
        if gone(drive.comp) then
            drive = nil
            log("drive: target disappeared")
        else
            if now >= drive.report_at then
                drive.report_at = now + 1
                log(string.format("drive: vel=%s sim=%s", show(velocity(drive.comp)), show(simulating(drive.comp))))
            end
            local speed = tonumber(velocity(drive.comp)) or 0
            if now >= drive.stop_at then
                stop_drive()
            elseif not drive.braking and (now >= drive.brake_at or math.abs(speed) > MAX_SPEED) then
                drive.braking = true
                drive.comp[SETTER](drive.comp, 0.0, true)
                log("drive: braking")
            end
        end
    end
    for i = #pending, 1, -1 do
        if pending[i] and now >= pending[i].at then run_entry(table.remove(pending, i)) end
    end
    if follow then follow_step(now) end
    keep_physics(now)
end

local next_tick = 0

-- Called every frame or so. Everything but the kinematic follow keeps its old pace of 10 a second.
local function step()
    local ok, err = true, nil
    if os.clock() >= next_tick then
        next_tick = os.clock() + 0.095
        ok, err = pcall(tick)
    end
    if ok then
        for id, k in pairs(kin) do
            local moved, why = pcall(kin_step, k)
            if not moved then
                kin[id] = nil
                kin_log(k, "stopped (native: " .. tostring(why) .. ")")
            end
        end
    end
    if people then people.step(os.clock()) end
    if signals then
        signals.step(os.clock())
    end
    if mp_guards then
        mp_guards.step(os.clock())
    end
    if directload then
        directload.step(os.clock())
    end
    for id, b in pairs(braking) do
        local braked, more = pcall(brake_step, b)
        if not braked or not more then braking[id] = nil end
        if not braked then log("brake " .. id .. " failed: " .. tostring(more)) end
    end
    if not ok then
        log("error: " .. tostring(err))
        revert_all()
    end
    if reload_requested then
        reload_requested = false
        return "reload"
    end
end

log("loaded " .. _VERSION)
return { step = step, revert_all = revert_all }
