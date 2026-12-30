-- Offline test of the kinematic follow (kfollow) against a fake game and a fake tswkin.
-- usage: lua.exe test_kin.lua <loader.lua> <empty temp folder ending with a slash> <tswmp.lua>
local MOD, DIR = arg[1], arg[2]
TSWMP_SOURCE, TSWMP_RUN_DIR, TSWMP_AUTO = arg[3], DIR, false
local now, tick_fn = 100.0, nil
os.clock = function() return now end
print = function() end
io.open(DIR .. "mod.log", "w"):close()

local function object(name, fields)
    fields = fields or {}
    fields.IsValid = function(self) return not self.dead end
    fields.GetFullName = function() return name end
    return fields
end
local function fname(text) return { ToString = function() return text end } end
local function param(n, kind)
    return { GetFName = function() return fname(n) end,
             GetClass = function() return { GetFName = function() return fname(kind) end } end }
end
local setter = {
    GetFName = function() return fname("SetSimpleEffortOrBrakeCoefficient") end,
    ForEachProperty = function(_, cb) cb(param("Value", "FloatProperty")) cb(param("bStop", "BoolProperty")) end,
}
local class = object("Class")
class.ForEachFunction = function(_, cb) cb(setter) end
class.GetSuperStruct = function() return nil end

-- The track: a circle, arc length s -> position in cm and the unit tangent.
local RADIUS = 300.0
local origin = { x = 0.0, y = 0.0 }
local function track(s)
    local a = s / RADIUS
    return origin.x + 100 * RADIUS * math.sin(a), origin.y + 100 * RADIUS * (1 - math.cos(a)), math.cos(a), math.sin(a)
end

local IDS = { "E006B2E642D2A39979B223AED16FCAA4", "DE0E54984E5ED2D8C451539E1A78FBF8",
              "AA49275F4466E64ED8815292809F9C12", "526D1E8C4E22635C5C8D03951EF611BE" }
IDS[5], IDS[6] = ("5"):rep(32), ("6"):rep(32)
local HOLD = 0.92 -- m/s2, what the game's hold brake takes off a written speed
-- consist: s = arc position of its first car, v = m/s in the master's own frame
local sets = { sd = { s = 0.0, v = 0.0, master = 1 }, emu = { s = 0.0, v = 0.0, master = 3 } }
sets.br146 = { s = 0, v = 0, master = 5 }
sets.br185 = { s = 0, v = 0, master = 6 }
local cars, by_address, components = {}, {}, {}
local specs = { { "sd", 0, 1, "RVM_TTC_SD40-2_C" }, { "emu", 0, 1, "RVM_TTC_Class323_DMS_A_C" },
                        { "emu", -23, -1, "RVM_TTC_Class323_PTS_C" }, { "emu", -46, -1, "RVM_TTC_Class323_DMS_B_C" },
                        { "br146", 0, 1, "RVM_BR146_C" }, { "br185", 0, 1, "RVM_BR185_C" } }
-- Synthetic WPH formations. Preserve the car order, approximate spacing, and
-- second-car physics master recorded in the two live station runs.
sets.pax = {s=0, v=0, master=8, first=7, last=10}
sets.freight = {s=0, v=0, master=12, first=11, last=21}
specs[7] = {"pax", 0, 1, "RVM_WPH_DB_BR422_Cab_Base_C"}
specs[8] = {"pax", -15.59, 1, "RVM_WPH_DB_BR432_Pantograph_C"}
specs[9] = {"pax", -31.36, 1, "RVM_WPH_DB_BR432_NoPantograph_C"}
specs[10] = {"pax", -46.95, -1, "RVM_WPH_DB_BR422_RearCab_C"}
specs[11] = {"freight", 0, 1, "RVM_WPH_MRCE_BR185-5_C"}
for i=12,21 do specs[i] = {"freight", -15.48-(i-12)*12.04, 1, "RVM_WPH_Shimmns-TTU_722_C"} end
for i=7,21 do IDS[i] = string.format("%032X", i) end
for i, spec in ipairs(specs) do
    local set, offset, facing, kind = sets[spec[1]], spec[2], spec[3], spec[4]
    local owner = object(kind .. " x.Car" .. i)
    local id = IDS[i]
    local comp = object(kind .. ".Comp" .. i, {
        RailVehicleID = { A = tonumber(id:sub(1, 8), 16), B = tonumber(id:sub(9, 16), 16),
                          C = tonumber(id:sub(17, 24), 16), D = tonumber(id:sub(25, 32), 16) },
        sim = false, held = 0,
    })
    comp.GetOwner = function() return owner end
    comp.GetClass = function() return class end
    comp.GetAddress = function() return 4096 + i * 8 end
    comp.IsDerailed = function() return false end
    comp.SimulationComponentsEnabled = function(self) return self.sim end
    comp.GetForwardsVelocity = function() return set.v end
    comp.SetSimpleEffortOrBrakeCoefficient = function(self, value, stop)
        assert(value == 0.0 and stop == true, "kinematic follow asked for effort")
        self.held = self.held + 1
    end
    cars[i] = { comp = comp, owner = owner, set = set, offset = offset, facing = facing, i = i }
    by_address[comp.GetAddress()] = cars[i]
    components[#components + 1] = comp
end

for _, car in ipairs(cars) do
    car.comp.GetFormation = function(_, mode)
        assert(mode == 2)
        local actors = {}
        for _, c in ipairs(cars) do
            if c.set == car.set then actors[#actors+1] = {get=function() return c.owner end} end
        end
        return actors
    end
end

local writes, refuse = 0, nil
local fake = {
    api = 4,
    ms = function() return now * 1000 end,
    snapshot = function(address, i)
        local car = by_address[address]
        if not car or IDS[car.i] ~= i then return nil, "wrong RailVehicleID" end
        local x, y, tx, ty = track(car.set.s + car.offset)
        local master = cars[car.set.master]
        local inner = car.set.first and car.i > car.set.first and car.i < car.set.last
        return { x = x, y = y, z = 0.0, fx = tx * car.facing, fy = ty * car.facing, fz = 0.0,
                 v = car.set.v * car.facing * master.facing, role = car.i == car.set.master and 1 or 2,
                 state = inner and 0 or 1, mode = inner and 3 or 2 }
    end,
    speed = function(address, i, q, ...)
        local car = by_address[address]
        if not car or IDS[car.i] ~= i then return nil, "wrong RailVehicleID" end
        if refuse then return nil, refuse end
        if car.i ~= car.set.master then return nil, "not the master car" end
        if car.set.first then
            local rest = {...}
            assert(#rest == 2*(car.set.last - car.set.first), "missing WPH car")
            local n = 1
            for j=car.set.first, car.set.last do
                if j ~= car.i then
                    assert(by_address[rest[n]] == cars[j] and rest[n+1] == IDS[j], "WPH member out of order")
                    n = n+2
                end
            end
        else
            assert(select("#", ...) == 0)
        end
        assert(math.abs(q) <= 41, "over the native limit")
        car.set.v = q
        writes = writes + 1
        return true
    end,
}
local library_missing = false
package.loadlib = function(path, entry)
    assert(path:find("tswkin4.dll", 1, true) and entry == "luaopen_tswkin")
    if library_missing then return nil, "not found" end
    return function() return fake end
end

local reserved = nil
local pc = object("PC")
pc.GetReservedDrivableActor = function() return reserved end
FindFirstOf = function() return pc end
FindAllOf = function(n) if n == "RailVehicleComponent" then return components end end
local cvar = 2
StaticFindObject = function()
    return { GetWorldOriginLocation = function() return {X=0,Y=0,Z=0} end, GetConsoleVariableIntValue = function() return cvar end,
             ExecuteConsoleCommand = function(_, _, line) cvar = tonumber(line:match("(%d+)$")) end }
end
LoopInGameThreadWithDelay = function(ms, fn) assert(ms <= 20, "too slow for speed writes") tick_fn = fn end
RegisterLoadMapPreHook = function() end

local number = 0
-- The game moves in its own steps: while stalled, time passes for the mod but not for the trains, and
-- what they are owed lands in the first frame after.
local owed, stalled = 0.0, false
local function frame(dt)
    now = now + dt
    owed = owed + dt
    if not stalled then
        for _, set in pairs(sets) do
            local drop = HOLD * owed
            set.v = set.v > 0 and math.max(0, set.v - drop) or math.min(0, set.v + drop)
            set.s = set.s + set.v * cars[set.master].facing * owed
        end
        owed = 0.0
    end
    tick_fn()
end
local function wait(seconds) for _ = 1, math.floor(seconds / 0.0167) do frame(0.0167) end end
local function command(line)
    number = number + 1
    local f = assert(io.open(DIR .. "cmd.txt", "w"))
    f:write(number, " ", line, "\n")
    f:close()
    wait(0.25)
end
local function log_from(offset)
    local f = assert(io.open(DIR .. "mod.log", "r"))
    f:seek("set", offset or 0)
    local all = f:read("a")
    f:close()
    return all
end
local function mark() local f = assert(io.open(DIR .. "mod.log", "r")) local n = f:seek("end") f:close() return n end
local function logged(since, text) return log_from(since):find(text, 1, true) ~= nil end

-- A friend's run: top speed both ways with a stop between. Returns s, v at time t.
local function ramp(t, length, top, accel)
    local up = top / accel
    local total = 2 * up + (length - top * up) / top
    if t >= total then return length, 0.0, total end
    if t < up then return accel * t * t / 2, accel * t, total end
    if t < total - up then return top * up / 2 + top * (t - up), top, total end
    local left = total - t
    return length - accel * left * left / 2, accel * left, total
end
local function there_and_back(length, top, accel)
    local _, _, total = ramp(0, length, top, accel)
    return function(t)
        if t < total + 4 then local s, v = ramp(t, length, top, accel) return s, v end
        local s, v = ramp(t - total - 4, length, top, accel)
        return length - s, -v
    end, 2 * total + 10
end

local seq = 0
-- Drive the friend; options: delay range in s, loss fraction, silent from..to, hook(t)
local function run(set, path, seconds, options)
    options = options or {}
    local queue, began, next_send, worst = {}, now, now, 0.0
    local start = set.s
    local low = options.delay and options.delay[1] or 0.03 -- the trip the mod assumes it cannot see
    local high = options.delay and options.delay[2] or 0.03
    math.randomseed(7)
    while now - began < seconds do
        local t = now - began
        if now >= next_send then
            next_send = next_send + 0.1
            local s, v = path(t)
            local silent = options.silent and t >= options.silent[1] and t < options.silent[2]
            if not silent and math.random() >= (options.loss or 0) then
                seq = seq + 1
                -- what the bridge writes: the time it was true, plus the fastest trip seen
                queue[#queue + 1] = { at = now + low + (high - low) * math.random(),
                                      line = string.format("%d %.3f %.3f %.1f", seq, s, v, (now + low) * 1000) }
            end
        end
        for i = #queue, 1, -1 do
            if queue[i].at <= now then
                local f = assert(io.open(DIR .. "target.txt", "w"))
                f:write(queue[i].line, "\n")
                f:close()
                table.remove(queue, i)
            end
        end
        frame(0.012 + 0.012 * math.random())
        local s, v = path(now - began)
        if math.abs(v) > 0.1 then worst = math.max(worst, math.abs((set.s - start) - s)) end
        if options.hook then options.hook(now - began) end
    end
    return worst, set.s - start
end

local function reset()
    command("stop")
    wait(8)
    for _, set in pairs(sets) do set.s, set.v = 0.0, 0.0 end
    reserved, refuse, origin.x = nil, nil, 0.0
    os.remove(DIR .. "target.txt")
end
local function select_car(i) command("select " .. IDS[i]) end
local function follow(i)
    reset()
    select_car(i)
    local since = mark()
    command("kfollow 3600 8 500")
    assert(logged(since, "follow: started (kinematic)"), "did not start: " .. log_from(since))
    return since
end

-- Run the very same Lua controller against four UDP bots in test_multi_bot.py.
-- The Python clock drives this game double. Master speed is signed in the anchor's frame.
local anchors = { 5, 6, 2, 1 }
if arg[4] == "pipe" and arg[5] == "station" then
    anchors = {7,11,5,1}
    -- One occupied signal as seen by the spectator. The UDP bot will temporarily
    -- disagree, then report the same aspect and count again.
    TSWMPSession = 7
    pc.GetFName = function() return fname("Station") end
    pc.GetDriverPawn = function() return pc end
    pc.K2_GetActorLocation = function() return {X=0,Y=0,Z=0} end
    pc.IsActorBeingDestroyed = function() return false end
    local model = object("SignalModel", {SignalID=fname("134")})
    model.GetSignalAssignedRouteIndex = function() return 0 end
    model.GetSignalAssignedRouteOccupancyState = function(_, a,b)
        a.OutOccupancyState, b.OutTotalOccupationCount = 2, 11
        return true
    end
    local red = object("Aspect", {GetFName=function() return fname("Asp_Hp0_C") end})
    local signal = object("Signal", {
        GetOwner=function() return pc end,
        SignalPropertyReference={RibbonReference=fname(("AB"):rep(16)), PropertyReference=fname(("12"):rep(16))},
        GetSignalAspect=function() return red end,
        GetSignalModel=function(_, out) out.SignalModel=model return true end,
    })
    FindAllOf = function(n)
        if n == "RailVehicleComponent" then return components end
        if n == "NetworkSignalComponent" then return {signal,signal} end
    end
end
if arg[4] == "pipe" then
    io.stdout:setvbuf("no")
    now = tonumber(io.read("l"))
    assert(loadfile(MOD))()
    for _, i in ipairs(anchors) do
        io.write(IDS[i], " ", cars[i].owner:GetFullName():match("^%S+"), "\n")
    end
    for line in io.lines() do
        frame(tonumber(line) - now)
        for _, i in ipairs(anchors) do
            local set = cars[i].set
            io.write(string.format("%.6f %.6f ", set.s, set.v * cars[set.master].facing))
        end
        io.write("\n")
    end
    return
end

assert(loadfile(MOD))()
wait(1)

for name, case in pairs({ ["SD40-2"] = { 1, sets.sd }, ["Class 323, master turned"] = { 2, sets.emu } }) do
    follow(case[1])
    local path, seconds = there_and_back(150, 7, 1.0)
    local worst, final = run(case[2], path, seconds)
    assert(worst < 0.15, name .. ": falls behind " .. worst)
    assert(math.abs(final) < 0.01 and case[2].v == 0.0, name .. ": did not settle " .. final)
    io.write(string.format("ok   %s: 25 km/h there and back, worst %.3f m, end %.4f m\n", name, worst, final))
end

follow(2)
local path, seconds = there_and_back(150, 7, 1.0)
local worst, final = run(sets.emu, path, seconds, { delay = { 0.02, 0.15 }, loss = 0.2 })
assert(worst < 0.6 and math.abs(final) < 0.01, "bad network: " .. worst .. " " .. final)
io.write(string.format("ok   uneven delay 20..150 ms and 20%% loss: worst %.3f m\n", worst))

local since = follow(1)
local written
run(sets.sd, path, 20, { silent = { 12, 99 }, hook = function(t)
    if t > 19 and not written then written = writes end
end })
assert(sets.sd.v == 0.0 and writes == written, "kept moving without data")
-- 59.5 m when the data ends, then 0.8 s of trusting it (5.6 m) and 1.5 m/s2 from 7 m/s (16.3 m)
assert(sets.sd.s < 85, "took too long to stop: " .. sets.sd.s)
run(sets.sd, path, seconds)
assert(math.abs(sets.sd.s) < 0.01, "did not recover after the silence: " .. sets.sd.s)
io.write("ok   silence at 25 km/h: stops, then picks up again\n")

since = follow(2)
local boarded
run(sets.emu, path, 15, { hook = function(t)
    if t > 10 and not reserved then reserved = cars[4].owner end
    if t > 10.3 and not boarded then boarded = writes end
end })
assert(writes == boarded and logged(since, "follow: stopped (player)"), "kept writing with the player aboard")
io.write("ok   player boards the set: writing stops\n")

since = follow(1)
run(sets.sd, path, 15, { hook = function(t) if t > 10 then refuse = "not kinematic" end end })
assert(logged(since, "follow: stopped (native: not kinematic)"), "refusal not reported")
io.write("ok   the native part refuses: follow ends\n")

follow(1)
local shifted = false
worst, final = run(sets.sd, path, seconds, { hook = function(t)
    if t > 10 and not shifted then shifted, origin.x = true, 500000.0 end
end })
assert(worst < 0.15 and math.abs(final) < 0.01, "a 5 km jump was taken for movement: " .. worst)
io.write("ok   a 5 km jump mid-run is not counted as distance\n")

-- Eight 1/60 s steps of movement showing up in one short frame are still distance travelled.
follow(1)
local from
worst, final = run(sets.sd, path, seconds, { hook = function(t)
    if t > 10 and not from then from, stalled = t, true end
    if stalled and t > from + 0.133 then stalled = false end
end })
assert(from and math.abs(final) < 0.01, "late physics steps were thrown away: end " .. final)
io.write(string.format("ok   late physics steps are counted: worst %.3f m, end %.4f m\n", worst, final))

-- The game freezes for 0.4 s at 100 km/h and never gives that time back: there are 11 m to close.
reset()
select_car(1)
since = mark()
command("kfollow 3600 41 5000")
local froze = false
worst, final = run(sets.sd, function(t) return ramp(t, 1200, 28, 1.0) end, 90, { hook = function(t)
    if t > 35 and not froze then froze, now = true, now + 0.4 end
end })
assert(froze and math.abs(final - 1200) < 0.01, "did not catch up after a freeze: end " .. final)
assert(not logged(since, "holding"), "gave up on a gap it can close")
io.write(string.format("ok   0.4 s freeze at 100 km/h: closes the gap, worst %.1f m, end %.4f m\n", worst, final - 1200))

-- The same at 140 km/h over 3 km, with the limits the bridge sends: further than the old 2 km cap.
reset()
select_car(1)
since = mark()
command("kfollow 3600 41 100000")
froze = false
local top = 0.0
worst, final = run(sets.sd, function(t) return ramp(t, 3000, 38.9, 1.0) end, 140, { hook = function(t)
    if t > 60 and not froze then froze, now = true, now + 0.4 end
    top = math.max(top, math.abs(sets.sd.v))
end })
assert(froze and math.abs(final - 3000) < 0.01, "did not finish at 140 km/h: end " .. final)
assert(not logged(since, "holding") and not logged(since, "follow: stopped"), "gave up at 140 km/h")
io.write(string.format("ok   140 km/h over 3 km with a freeze: worst %.1f m, top %.1f km/h, end %.4f m\n",
                       worst, top * 3.6, final - 3000))

-- A friend speeding up almost as fast as the copy's speed may be changed, and the game freezing
-- meanwhile: the copy must still be able to gain on them before they level off.
reset()
select_car(1)
command("kfollow 3600 41 5000")
froze = false
local function sprint(t) return ramp(t, 900, 38.0, 2.3) end
local left
run(sets.sd, sprint, 40, { hook = function(t)
    if t > 8 and not froze then froze, now = true, now + 0.4 end
    if t > 15.5 and not left then left = math.abs(sets.sd.s - sprint(t)) end
end })
assert(froze and left < 0.5, "cannot gain on a friend who is speeding up: " .. tostring(left) .. " m behind")
io.write(string.format("ok   0.4 s freeze while speeding up at 2.3 m/s2: %.2f m left 7 s later\n", left))

since = follow(1)
run(sets.sd, path, 12)
assert(sets.sd.v > 6, "not at speed")
command("stop")
assert(sets.sd.v > 5, "stopped dead")
wait(6)
assert(sets.sd.v == 0.0, "did not stop")
io.write("ok   stop command at 25 km/h: slows down smoothly\n")

reset()
select_car(1)
since = mark()
command("kfollow 3600 3 500")
run(sets.sd, path, 15)
assert(sets.sd.v <= 3.0, "over the requested limit")
assert(not logged(since, "follow: stopped (limit)"), "the cap tripped its own limit")
io.write("ok   speed limit caps the copy\n")

reset()
select_car(1)
since = mark()
command("kfollow 3600 8 20")
run(sets.sd, path, 20)
-- past the limit it still needs the length of its smooth stop
assert(logged(since, "follow: stopped (limit)") and sets.sd.v == 0.0 and sets.sd.s < 40, "distance limit " .. sets.sd.s)
io.write("ok   distance limit\n")

reset()
select_car(1)
reserved = cars[1].owner
since = mark()
command("kfollow 3600 8 500")
assert(logged(since, "error: target is the player's vehicle"))
reserved = cars[3].owner
select_car(2)
since = mark()
command("kfollow 3600 8 500")
assert(logged(since, "error: the player is in this set"))
io.write("ok   refuses a set with the player in it\n")

reset()
-- A respawn changes the ID. The old handle must no longer drive this component.
local orig, comp = IDS[1], cars[1].comp
local function respawn(hex)
    IDS[1] = hex
    comp.RailVehicleID = { A=tonumber(hex:sub(1,8),16), B=tonumber(hex:sub(9,16),16),
                           C=tonumber(hex:sub(17,24),16), D=tonumber(hex:sub(25),16) }
end
respawn("3000CAFE888888881111111155555555")
since = follow(1)
local active = writes
run(sets.sd, path, 3)
assert(writes > active and sets.sd.s > 2)
respawn("AAAA5555F00000001122222200888888")
wait(0.4)
assert(logged(since, "follow: stopped (native: formation changed)") or logged(since, "follow: stopped (native: wrong RailVehicleID)"))
reset()
select_car(1)
since = mark()
command("kfollow 3600 8 500 " .. orig)
assert(logged(since, "selected vehicle changed") and not logged(since, "follow: started"))
since = follow(1)
local get = comp.GetFormation
comp.GetFormation = function() return {cars[1].owner, cars[3].owner} end
wait(0.5)
assert(logged(since, "follow: stopped (native: formation changed)"))
since = mark()
command("kfollow 3600 8 500")
assert(logged(since, "two master cars"))
comp.GetFormation = function() return {} end
since = mark()
command("kfollow 3600 8 500")
assert(logged(since, "cannot resolve the current formation"))
comp.GetFormation = get
respawn(orig)
io.write("ok   dynamic IDs, stale binding, changed or ambiguous consist\n")

since = follow(1)
command("jset WrongSession NOT_A_SWITCH 0")
assert(logged(since, "error: ") and not logged(since, "follow: stopped"), log_from(since))
io.write("ok   refused junction change leaves kfollow active\n")
-- A generated mode-3 master is accepted only for these exact car sequences.
for _, i in ipairs({7, 11}) do
    local set = cars[i].set
    local pos = follow(i)
    local n = writes
    run(set, path, 4)
    assert(writes > n and set.s > 2 and not logged(pos, "follow: stopped"), log_from(pos))
    refuse = "WPH set changed"
    run(set, path, 1)
    assert(logged(pos, "follow: stopped (native: WPH set changed)"), log_from(pos))
    reset()
    local owner = cars[set.last].owner
    local name = owner.GetFullName
    owner.GetFullName = function() return "RVM_Unverified_C x.Car" .. set.last end
    pos, n = mark(), writes
    command("kadd " .. IDS[i] .. " 3600 8 500")
    assert(logged(pos, "unsupported mode-3 formation") and writes == n, log_from(pos))
    owner.GetFullName = name
    -- A different middle vehicle is not an interchangeable master.
    set.master = i+2
    pos = mark()
    command("kadd " .. IDS[i] .. " 3600 8 500")
    assert(logged(pos, "unsupported mode-3 formation") and writes == n, log_from(pos))
    set.master = i+1
end
io.write("ok   BR 422 and freight: mode-3 order, master, unexpected class and native refusal\n")
-- Four independent profiles on synthetic tracks, including a reversed master.
reset()
local function bind(i) command("kadd " .. IDS[i] .. " 3600 41 100000") end
local function send(i, n, s, v)
    local f = assert(io.open(DIR .. "target-" .. IDS[i] .. ".txt", "w"))
    f:write(string.format("%d %.6f %.6f %.3f\n", n, s, v, (now + 0.03) * 1000))
    f:close()
end
since = mark()
for _, i in ipairs(anchors) do
    bind(i)
    assert(logged(since, "copy " .. IDS[i] .. " follow: started"), log_from(since))
end
bind(4)  -- the other end of the EMU is already owned
command("kadd BAD 3600 41 100000")
command("kinfo BAD")
assert(logged(since, "formation already controlled") and not logged(since, "follow: stopped"))
local function profile(i, t)
    if i == 5 then return ramp(t, 3000, 140/3.6, 1.25) end
    if i == 6 then local s,v = ramp(t, 2150, 100/3.6, 1.1) return -s,-v end
    if i == 2 then return ramp(t, 670, 16, 0.9) end
    if t < 33 then return ramp(t, 95, 4, 0.8) end
    local s,v = ramp(t-33, 70, 4, 0.8)
    return 95-s,-v
end
local peaks, errors = {}, {}
for n = 0, 7800 do
    for _, i in ipairs(anchors) do
        local s,v = profile(i, n/60)
        if n % 6 == 0 then send(i, n+1, s, v) end
        local set = cars[i].set
        peaks[i] = math.max(peaks[i] or 0, math.abs(set.v))
        errors[i] = math.max(errors[i] or 0, math.abs(s - set.s))
    end
    frame(1/60)
end
assert(not logged(since, "follow: stopped"), "an active copy stopped")
for _, i in ipairs(anchors) do
    local set = cars[i].set
    local diff = math.abs(set.s - profile(i,130))
    io.write(string.format("fleet #%d peak=%.2f km/h worst=%.3f m end=%.4f m\n", i, peaks[i]*3.6, errors[i], diff))
    assert(errors[i] < 0.75 and diff < 0.02 and set.v == 0)
end

-- Drop one car, board a second, let a third go stale, keep the fourth moving.
for n = 1, 840 do
    for _, i in ipairs(anchors) do
        if i == 5 or n < 280 then
            local t = n/60
            send(i,n+8000,profile(i,130) + (t < 3 and 0.5*t*t or 3*t-4.5), math.min(3,t))
        end
    end
    if n == 280 then
        for _, i in ipairs(anchors) do assert(math.abs(cars[i].set.v) > 2) end
        command("kdrop " .. IDS[1])
        reserved = cars[4].owner
    end
    frame(1/60)
end
assert(sets.sd.v == 0 and sets.emu.v == 0 and sets.br185.v == 0 and sets.br146.v > 2)
assert(logged(since, "copy " .. IDS[1] .. " follow: stopped (release)"))
assert(logged(since, "copy " .. IDS[2] .. " follow: stopped (player)"))
assert(logged(since, "copy " .. IDS[6] .. " follow: stopped (timeout)"))
assert(not logged(since, "copy " .. IDS[5] .. " follow: stopped"))
command("stop")
wait(3)
assert(sets.br146.v == 0)
io.write("ok   four independent trains, duplicate refused, isolated drop, boarding, timeout and global stop\n")
reset()
-- Join already moving, for a single car as well as both multi-car sets.
for _, pair in ipairs({{5,140/3.6}, {7,-100/3.6}, {11,22}}) do
    local i, v = table.unpack(pair)
    local set, pos = cars[i].set, mark()
    local function attach(n) command("kadd " .. IDS[i] .. " 3600 41 100000 " .. n) end
    send(i, 42, 0, v)
    attach(41)
    assert(logged(pos,"moving join stale") and set.v==0)
    wait(0.5)
    attach(42)
    assert(set.v==0)
    send(i, 43, 25, v)
    attach(43)
    assert(set.v==0)
    send(i, 44, -v*.06, v)
    attach(44)
    assert(logged(pos,"joining moving train") and math.abs(set.v-v)<1.5, log_from(pos))
    command("kdrop " .. IDS[i])
    reset()
end
io.write("ok   rolling entry at 140 km/h, reverse EMU and freight, stale/wrong/distant target refused\n")
-- Controls by the file of the train, through the whole mod: a refused command does not touch the other
-- copies, and a copy that is let go gets its handles back.
do
    local since, wiper, handle = mark(), { value = 0 }, { value = 0.5 }
    FName = function(key) return key end
    for _, c in ipairs({ wiper, handle }) do
        c.IsValid = function() return true end
        c.GetFullName = function() return "IrregularLeverComponent x" end
        c.GetNormalisedInputValue = function(self) return self.value end
        c.SetNormalisedInputValue = function(self, n) self.value = n end
    end
    for i = 7, 10 do
        cars[i].owner.IsActorBeingDestroyed = function() return false end
        cars[i].owner.FindVirtualHIDComponent = function(_, key)
            return i == 10 and ({ Wiper = wiper, MasterController = handle })[key] or nil
        end
    end
    local f = assert(io.open(DIR .. "train-br422.txt", "wb"))
    f:write("train\tbr422\t0123abcd\n")
    for i = 7, 10 do f:write("car\t", specs[i][4], "\n") end
    f:write("shared\t4\tlever\tWiper\ndriver\t4\tlever\tMasterController\n")
    f:close()
    local function put(hash, rest)
        send(5, number + 9000, 0, 0) send(7, number + 9000, 0, 0)
        frame(1/60) -- the copy reads its target in the frame after a command
        command(string.format("trainapply %s br422 %s %d %s", IDS[7], hash, math.floor((now + 0.9) * 1000), rest))
    end
    send(5, 9000, 0, 0) send(7, 9000, 0, 0)
    bind(5) bind(7)
    put("0123abcd", "7000 9000 -")
    assert(logged(since, "done shared=1/1 driver=1/1 doors=-") and wiper.value == 0.7 and handle.value == 0.9, log_from(since))
    put("ffffffff", "1000 1000 -")
    put("0123abcd", "1000,1000 - -")
    command("trainapply")
    command("trainread " .. IDS[7] .. " br422 0123abcd")
    assert(logged(since, "error: ") and logged(since, "another file of br422") and logged(since, "driver changed"), log_from(since))
    assert(wiper.value == 0.7 and handle.value == 0.9 and not logged(since, "follow: stopped"), log_from(since))
    command("kdrop " .. IDS[7])
    assert(wiper.value == 0.7 and handle.value == 0.5 and not logged(since, "copy " .. IDS[5] .. " follow: stopped"))
    reserved = cars[9].owner
    command("trainread " .. IDS[7] .. " br422 0123abcd")
    assert(logged(since, "trainread: " .. IDS[7] .. " br422 0123abcd 7000 5000 -"), log_from(since))
    reserved = nil
    -- A handle wakes the copy up: no more speed for it, and the handle goes back.
    reset()
    since = mark()
    send(7, 9900, 0, 0)
    bind(7)
    send(7, 9901, 0.5, 2)
    for _ = 1, 20 do frame(1/60) end
    local plain, woken, speeds, frames = handle.SetNormalisedInputValue, nil, 0, 0
    handle.SetNormalisedInputValue = function(self, n)
        self.value = n
        if not woken then woken, cars[7].comp.sim = writes, true end
    end
    number = number + 1
    f = assert(io.open(DIR .. "cmd.txt", "w"))
    f:write(string.format("%d trainapply %s br422 0123abcd %d - 9000 -\n", number, IDS[7], math.floor((now + 0.9) * 1000)))
    f:close()
    while not woken do
        frames = frames + 1
        assert(frames < 30, log_from(since))
        send(7, 9901 + frames, 0.5, 2)
        frame(1/60)
    end
    for _ = 1, 3 do frame(1/60) end
    speeds = writes - woken
    assert(speeds <= 1 and handle.value == 0.5, speeds .. " more speed writes\n" .. log_from(since))
    assert(logged(since, "copy " .. IDS[7] .. " follow: stopped (native: simulating)") and logged(since, "no more handles"), log_from(since))
    cars[7].comp.sim, handle.SetNormalisedInputValue = false, plain
    reset()
end
io.write("ok   controls by the train file: refused alone, handles back when the copy is dropped\n")
command("reload") -- forget the loaded library
library_missing = true
select_car(1)
since = mark()
command("kfollow 3600 8 500")
assert(logged(since, "error: cannot load tswkin4.dll") and not logged(since, "follow: started"))
io.write("ok   no DLL: an error, not a silent fallback\n")
io.write("PASS\n")
