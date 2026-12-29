-- Offline test of tswmp.lua against a fake game.
-- usage: lua.exe test_mock.lua <loader.lua> <empty temp folder ending with a slash> <tswmp.lua>
local MOD, DIR = arg[1], arg[2]
TSWMP_SOURCE = arg[3]
TSWMP_AUTO = false -- the manual commands are tested first
local now, tick_fn = 0, nil
os.clock = function() return now end
TSWMP_RUN_DIR = DIR
print = function() end
io.open(DIR .. "mod.log", "w"):close()

local function command(line)
    local f = assert(io.open(DIR .. "cmd.txt", "w"))
    f:write(line, "\n")
    f:close()
end
local function advance(seconds)
    for _ = 1, math.floor(seconds * 5 + 0.5) do
        now = now + 0.2
        tick_fn()
    end
end
local function fname(text) return { ToString = function() return text end } end
local function object(name, fields)
    fields = fields or {}
    fields.IsValid = function(self) return not self.dead end
    fields.GetFullName = function() return name end
    return fields
end

local calls = {}
local function param(name, kind)
    return { GetFName = function() return fname(name) end,
             GetClass = function() return { GetFName = function() return fname(kind) end } end }
end
local setter = {
    GetFName = function() return fname("SetSimpleEffortOrBrakeCoefficient") end,
    ForEachProperty = function(_, cb) cb(param("Value", "FloatProperty")) cb(param("bStop", "BoolProperty")) end,
}
local class = object("Class")
class.ForEachFunction = function(_, cb) cb(setter) end
class.GetSuperStruct = function() return nil end

local function vehicle(name, id, sim)
    local owner = object(name)
    local comp = object(name .. ".Comp", {
        RailVehicleID = { A = id, B = 2, C = 3, D = -1 },
        SimPhysicsEnabledState = sim and 2 or 1, CurrentPhysicsMode = sim and 0 or 2,
        bPhysicsRequired = false, sim = sim,
    })
    comp.GetOwner = function() return owner end
    comp.GetClass = function() return class end
    comp.SimulationComponentsEnabled = function(self) return self.sim end
    comp.GetForwardsVelocity = function() return 0.0 end
    comp.SetSimpleEffortOrBrakeCoefficient = function(self, value, stop)
        calls[#calls + 1] = { self = self, value = value, stop = stop }
    end
    return comp, owner
end
local mine, my_owner = vehicle("RVM_BR185_C x.Mine", 1, true)
local empty = vehicle("RVM_SD40_C x.Empty", 10, false)

local cvar = 2
local kismet = {
    GetConsoleVariableIntValue = function(_, _, _) return cvar end,
    ExecuteConsoleCommand = function(_, _, line) cvar = tonumber(line:match("(%d+)$")) end,
}
local pc_name = "PC"
local pc = object("PC")
pc.GetFullName = function() return pc_name end
local reserved = my_owner
pc.GetReservedDrivableActor = function() return reserved end
local template = vehicle("RVM_SD40_C x.Default__Template", 99, false)
FindAllOf = function(name) if name == "RailVehicleComponent" then return { template, mine, empty } end end
-- count enum reads so that "list" can be checked to make none
local enum_reads = 0
for _, comp in ipairs({ mine, empty }) do
    local state = comp.SimPhysicsEnabledState
    comp.SimPhysicsEnabledState = nil
    setmetatable(comp, { __index = function(_, key)
        if key == "SimPhysicsEnabledState" then enum_reads = enum_reads + 1 return state end
    end })
end
FindFirstOf = function() return pc end
StaticFindObject = function() return kismet end
LoopInGameThreadWithDelay = function(_, fn) tick_fn = fn end
local hooks = {}
RegisterLoadMapPreHook = function(fn) hooks[#hooks + 1] = fn end

command("0 cvar 100") -- stale command from an earlier session
assert(loadfile(MOD))()
advance(1)
assert(cvar == 2, "stale command was replayed")

command("1 list")
advance(0.2)
assert(enum_reads == 0, "list read enum properties")
command("2 target 1")
advance(0.2)
command("3 simple 0.1 3")
advance(0.2)
assert(#calls == 0, "drove the player's loco")

command("4 target 2")
advance(0.2)
command("5 simple 0.1 3")
advance(0.2)
assert(calls[1].self == empty and calls[1].value == 0.1 and calls[1].stop == false)
advance(3.4)
assert(calls[2].value == 0.0 and calls[2].stop == true, "no braking phase")
advance(8)
assert(#calls == 3 and calls[3].stop == true, "no final stop")

for _, call in ipairs(calls) do assert(call.value >= 0, "braked with a reverse effort") end
empty.GetForwardsVelocity = function() return -5.0 end
command("6a simple 0.1 6")
advance(0.6)
assert(calls[#calls].stop == true, "no speed limit")
empty.GetForwardsVelocity = function() return 0.0 end
command("6b stop")
advance(0.4)
local driven = #calls
command("6 simple 0.9 3")
advance(0.2)
assert(#calls == driven, "effort limit ignored")

command("7 required 5")
advance(0.4)
assert(empty.bPhysicsRequired == true)
advance(6)
assert(empty.bPhysicsRequired == false, "flag not restored")

command("8 cvar 5")
advance(0.4)
assert(cvar == 1)
advance(6)
assert(cvar == 2, "cvar not restored")

command("9 cvar 500")
advance(0.4)
command("10 nonsense")
advance(0.4)
assert(cvar == 2, "error did not restore cvar")

command("11 cvar 500")
advance(0.4)
command("12 stop")
advance(0.4)
assert(cvar == 2, "stop did not restore cvar")

command("13 simple 0.2 6")
advance(0.4)
command("14 stop")
advance(0.4)
assert(calls[#calls].stop == true, "stop did not stop the drive")

command("15 sig")
advance(0.2)
command("16 status")
advance(0.2)
command("17 count")
advance(0.2)
local getter = pc.GetReservedDrivableActor
pc.GetReservedDrivableActor = function() error("no such function") end
command("18 simple 0.1 3")
local before = #calls
advance(0.4)
assert(#calls == before, "drove without knowing the player's vehicle")
pc.GetReservedDrivableActor = getter
reserved = nil -- on foot: allowed, nothing is simulating the empty loco
command("18a simple 0.1 1")
advance(0.4)
assert(#calls == before + 1, "refused on foot")
command("18b stop")
advance(0.4)
reserved = my_owner

command("19 cvar 500")
advance(0.4)
assert(cvar == 1)
command("20 reload")
advance(0.4)
assert(cvar == 2, "reload did not restore cvar")
command("21 cvar 500") -- the reloaded logic still answers, and does not replay "reload"
advance(0.4)
assert(cvar == 1, "reloaded logic is deaf")
command("22 stop")
advance(0.4)
assert(cvar == 2)
-- auto mode
command("23 auto 1")
advance(5)
assert(cvar == 2, "switched on before the level settled")
advance(8)
assert(cvar == 1, "auto did not switch on")
advance(700)
assert(cvar == 1, "auto did not stay on")
cvar = 2
advance(2)
assert(cvar == 1, "auto did not restore its own switch")
command("24 nonsense")
advance(2)
assert(cvar == 1, "a command error turned auto off")
pc_name = "PC_new_level"
advance(1.4)
assert(cvar == 2, "still on after a level change")
advance(13)
assert(cvar == 1, "auto did not come back on the new level")
local vehicles = FindAllOf
FindAllOf = function() end
pc_name = "PC_menu"
advance(30)
assert(cvar == 2, "switched on with no trains")
FindAllOf = vehicles
advance(13)
assert(cvar == 1)
assert(#hooks == 1, "the load hook must be registered exactly once, reloads included")
hooks[1]()
assert(cvar == 2, "a level would load with physics on")
advance(13)
assert(cvar == 1, "auto did not come back after the load")
command("25 stop")
advance(20)
assert(cvar == 2, "stop did not turn auto off")
-- follow mode against a small train model: a = GAIN * effort, bStop brakes at 1.5 m/s2
local GAIN, v, x, effort, hold = 3.0, 0.0, 0.0, 0.0, true -- true gain differs from the assumed 3.7
empty.GetForwardsVelocity = function() return v end
empty.SetSimpleEffortOrBrakeCoefficient = function(_, e, stop) effort, hold = e, stop end
local seq = 1000
local dead, waited, fastest = 0.0, 0.0, 0.0 -- s the brakes take to let go from standstill
local function run(seconds, target_of)
    local worst = 0
    for i = 1, math.floor(seconds * 10 + 0.5) do
        now = now + 0.1
        local s, sv = target_of(i / 10)
        if s then
            seq = seq + 1
            local f = assert(io.open(DIR .. "target.txt", "w"))
            f:write(string.format("%d %.3f %.3f\n", seq, s, sv))
            f:close()
            worst = math.max(worst, math.abs(s - x))
        end
        tick_fn()
        if hold then
            waited = 0.0
            v = (v > 0) and math.max(0, v - 0.15) or math.min(0, v + 0.15)
        elseif v == 0 and waited < dead then
            waited = waited + 0.1
        else
            v = v + GAIN * effort * 0.1
        end
        fastest = math.max(fastest, math.abs(v))
        x = x + v * 0.1
    end
    return worst
end
command("28 list")
advance(0.2)
command("29 target 2")
advance(0.2)
command("30 follow 200 3.7")
advance(0.4)
assert(hold, "moved before any target")
-- ramp to 1.5 m/s, cruise, ramp down, then the same backwards
local function there(t)
    if t < 3 then return 0.25 * t * t, 0.5 * t end
    if t < 9 then return 2.25 + 1.5 * (t - 3), 1.5 end
    if t < 12 then local u = t - 9 return 11.25 + 1.5 * u - 0.25 * u * u, 1.5 - 0.5 * u end
    return 13.5, 0.0
end
local worst = run(20, there)
assert(worst < 1.5, "follows badly: " .. worst)
assert(math.abs(x - 13.5) < 0.4 and math.abs(v) < 0.01, "did not settle: " .. x)
worst = run(12, function(t) return math.max(5.5, 13.5 - 1.0 * t), (t < 8) and -1.0 or 0.0 end)
assert(math.abs(x - 5.5) < 0.6, "no reverse: " .. x)
run(4, function(t) return 5.5 + 1.0 * t, 1.0 end)
run(3, function() return nil end) -- the link goes silent
assert(hold and math.abs(v) < 0.01, "kept rolling on a stale target")
command("31 stop")
advance(0.4)
assert(hold)
-- commands the bridge relies on: the exact log lines matter
local function logged(text)
    local f = assert(io.open(DIR .. "mod.log", "r"))
    local all = f:read("a")
    f:close()
    return all:find(text, 1, true) ~= nil
end
local ID_MINE, ID_EMPTY = "0000000100000002" .. "00000003FFFFFFFF", "0000000A00000002" .. "00000003FFFFFFFF"
command("40 me")
advance(0.2)
assert(logged("me: id=" .. ID_MINE .. " class=RVM_BR185_C"), "me")
reserved = nil
command("41 me")
advance(0.2)
assert(logged("me: none"))
reserved = my_owner
command("42 select " .. ID_EMPTY)
advance(0.2)
assert(logged("select: id=" .. ID_EMPTY .. " class=RVM_SD40_C"), "select")
command("42a find effort")
advance(0.2)
assert(logged(".SetSimpleEffortOrBrakeCoefficient(Value:FloatProperty, bStop:BoolProperty)"), "find")
assert(logged("find: 1 functions matched effort"))
command("43 select 123")
advance(0.2)
assert(logged("error: no vehicle with id 123"))
command("44 follow 3600 3.7 5 500")
advance(0.2)
assert(logged("follow: started"))
v, x, effort, hold = 4.0, 0.0, 0.0, true -- above the default speed limit, below the requested one
run(0.5, function() return nil end)
assert(not logged("follow: stopped (limit)"), "custom speed limit ignored")
v = 0.0
run(1, function() return 50.0, 0.0 end)
assert(hold and logged("m away, holding"), "drove towards a target 50 m away")
v = 6.0
run(0.3, function() return nil end)
assert(logged("follow: stopped (limit)"), "no speed limit")
-- road speed with the limits the bridge now passes
v, x, effort, hold = 0.0, 0.0, 0.0, true
empty.SetSimpleEffortOrBrakeCoefficient = function(_, e, stop) effort, hold = e, stop end
command("44a select " .. ID_EMPTY)
advance(0.2)
command("44b follow 3600 2.9 8 500")
advance(0.4)
local function road(t)
    if t < 9 then return 0.4 * t * t, 0.8 * t end                       -- to 7.2 m/s
    if t < 19 then return 32.4 + 7.2 * (t - 9), 7.2 end
    if t < 28 then local u = t - 19 return 104.4 + 7.2 * u - 0.4 * u * u, 7.2 - 0.8 * u end
    return 136.8, 0.0
end
worst = run(36, road)
assert(worst < 5, "falls behind at speed: " .. worst)
assert(math.abs(x - 136.8) < 0.5 and math.abs(v) < 0.01, "did not settle after speed: " .. x)
command("44c stop")
advance(0.4)
-- as the bot's first runs met it: brakes 4 s late, a weak loco and a leader pulling away at 1 m/s2
GAIN, dead, fastest = 2.2, 4.0, 0.0
v, x, effort, hold = 0.0, 0.0, 0.0, true
command("44c2 follow 3600 2.9 10 500")
advance(0.4)
local function brisk(t)
    if t < 7.4 then return 0.5 * t * t, t end                             -- to 7.4 m/s
    if t < 19 then return 27.38 + 7.4 * (t - 7.4), 7.4 end
    if t < 28 then local u = t - 19 return 113.22 + 7.4 * u - 0.4 * u * u, 7.4 - 0.8 * u end
    return 147.42, 0.0
end
worst = run(45, brisk)
assert(worst < 30, "a late start loses the leader: " .. worst)
assert(fastest < 9.6, "catching up runs into the speed limit: " .. fastest)
assert(math.abs(x - 147.42) < 1.0 and math.abs(v) < 0.01, "did not settle after a late start: " .. x)
dead, GAIN = 0.0, 3.0
command("44c3 stop")
advance(0.4)
-- a train taken off the track while it is being followed must not be written to again
command("44d follow 3600 2.9 8 500")
advance(0.4)
local writes = 0
empty.SetSimpleEffortOrBrakeCoefficient = function() writes = writes + 1 end
empty:GetOwner().IsActorBeingDestroyed = function() return true end
advance(0.4)
assert(logged("follow: target disappeared") and writes == 0, "touched a removed train: " .. writes)
empty:GetOwner().IsActorBeingDestroyed = nil
empty.SetSimpleEffortOrBrakeCoefficient = function(_, e, stop) effort, hold = e, stop end
-- the startup switch written by start.ps1 -Coop
local f = assert(io.open(DIR .. "auto.txt", "w"))
f:write("0\n")
f:close()
TSWMP_AUTO = nil
cvar, v = 2, 0.0
command("45 reload")
advance(0.4)
advance(30)
assert(cvar == 2, "auto.txt did not keep auto off after a reload")
os.remove(DIR .. "auto.txt")
command("46 reload")
advance(0.4)
advance(30)
assert(cvar == 1, "auto is no longer on by default")
io.write("PASS\n")
