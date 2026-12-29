-- Offline test of switches.lua against fake objects.  usage: lua.exe test_switches.lua  (from mod/lua)
local function object(name, fields)
    fields = fields or {}
    fields.IsValid = function(self) return not self.dead end
    fields.GetFullName = function() return name end
    return fields
end
local A = { A = 1, B = 2, C = 3, D = 4 }
local B = { A = -1, B = 2, C = 3, D = 4 }
local junction = object("NetworkTurnoutJunction /Game/x.J1", { JctGuid = A, TargetState = 1, CurrentState = 1.0,
    bManuallyControlled = false, bNeedsPlayerToggle = true, bAutoRevertToDefaultState = false })
local function lever(name, ref, x)
    return object(name, { JunctionReference = { JunctionReference = ref },
        GetJunctionLocation = function() return { X = x, Y = 0, Z = 0 } end,
        GetJunctionState = function() return 1 end, GetJunctionStateCount = function() return 2 end,
        IsJunctionLocked = function() return 0 end, IsTransitioningState = function() return false end })
end
local ORIGIN = 500000.0
local world = {
    NetworkTurnoutJunction = { junction, object("NetworkTurnoutJunction /Script/x.Default__NetworkTurnoutJunction") },
    JunctionLeverComponent = { lever("Lever far", A, 900000.0), lever("Lever near", A, 5000.0),
        lever("Lever in far coordinates", B, ORIGIN + 2000.0), object("Default__JunctionLeverComponent"),
        { IsValid = function() return false end } },
}
FindAllOf = function(class) return world[class] end
local pawn = object("Pawn", { K2_GetActorLocation = function() return { X = 0, Y = 0, Z = 0 } end })
local pc = object("PC", { GetDriverPawn = function() return pawn end })
FindFirstOf = function() return pc end
StaticFindObject = function()
    return { GetWorldOriginLocation = function() return { X = ORIGIN, Y = 0, Z = 0 } end }
end

local moved = {}
for _, l in ipairs(world.JunctionLeverComponent) do
    l.TransitionToState = function(self, state) moved[#moved + 1] = state end
    l.ToggleJunctionState = function(self, forwards) moved[#moved + 1] = forwards and "toggled" or "back" end
end
local vehicle = { X = ORIGIN + 100000.0, Y = 0, Z = 0 } -- far coordinates
local car = { GetPosition = function() return vehicle end, owner = object("Car") }
-- a car that has been taken off the track, and a class default with no owner: neither may be asked anything
local gone = { GetPosition = function() error("asked a removed car") end,
    owner = object("Gone", { IsActorBeingDestroyed = function() return true end }) }
local default = { GetPosition = function() error("asked a class default") end }

local lines, commands = {}, {}
local confirmed = {}
assert(loadfile("switches.lua"))()(commands, {
    components = function(strict)
        if strict then return assert(confirmed, "cannot enumerate vehicles") end
        return { default, gone, car }
    end,
    owner_of = function(comp) return comp.owner end,
    log = function(s) lines[#lines + 1] = s end,
    valid = function(o) return o ~= nil and o:IsValid() end,
    guid_text = function(g) return string.format("%08X%08X%08X%08X", g.A & 0xFFFFFFFF, g.B, g.C, g.D) end,
})
commands.switches("100")
local all = table.concat(lines, "\n")
local function has(text) assert(all:find(text, 1, true), "missing: " .. text .. "\n" .. all) end
has("switches: in the network Turnout=1 DoubleSlip=0")
has("switches: levers loaded 3")
has("switch: 00000001000000020000000300000004 50m state=1 of 2 lock=0 moving=false target=1 current=1.00 manual=false needs_player=true reverts=false")
has("switch: FFFFFFFF000000020000000300000004 20m state=1 of 2 lock=0 moving=false network=missing")
has("switches: done, 2 within 100 m")
assert(all:find("FFFFFFFF0", 1, true) < all:find(" 50m ", 1, true), "nearest first: " .. all)

local GUID_B = "FFFFFFFF000000020000000300000004"
commands.switch(GUID_B, "0")
assert(#moved == 1 and moved[1] == 0, "not moved")
commands.switch(GUID_B, "toggle")
assert(#moved == 2 and moved[2] == "toggled", "not toggled")
table.remove(moved)
for _, case in ipairs({ { GUID_B, "2", "no such state" }, { "0", "0", "no lever" } }) do
    local ok, why = pcall(commands.switch, case[1], case[2])
    assert(not ok and tostring(why):find(case[3], 1, true), case[3] .. ": " .. tostring(why))
end
vehicle = { X = ORIGIN + 2000.0 + 3000.0, Y = 0, Z = 0 } -- 30 m from the lever in far coordinates
local ok, why = pcall(commands.switch, GUID_B, "0")
assert(not ok and tostring(why):find("a vehicle stands 30 m", 1, true), tostring(why))
vehicle = { X = ORIGIN + 5000.0 + 1000.0, Y = 0, Z = 0 } -- 10 m from a lever given in the world's own
ok, why = pcall(commands.switch, "00000001000000020000000300000004", "0")
assert(not ok and tostring(why):find("a vehicle stands", 1, true), tostring(why))
assert(#moved == 1, "moved although refused")
-- the network objects, with no lever involved
lines = {}
junction.PreviousState, junction.DefaultState, junction.bIsTransitioning, junction.JctLocks = 0.0, 0.0, false, {}
junction.NodeGuid = "node"
world.ObjectiveActionJunctionComponent = { object("Default__ObjectiveActionJunctionComponent") }
FindFirstOf = function(class)
    if class ~= "TrackNetworkActor" then return pc end
    return object("Net", { FindNode = function(self, guid)
        assert(guid == "node")
        return object("Node", { GetPosition = function(n, out) out.X, out.Y, out.Z = 1200.4, -30.0, 0 return true end })
    end })
end
commands.junctions("00000001000000020000000300000004,ABCD")
all = table.concat(lines, "\n")
has("junction: 00000001000000020000000300000004 current=1.00 target=1 previous=0.00 default=0.00 moving=false "
    .. "manual=false needs_player=true locks=0 node=1200,-30")
has("junction: ABCD missing")
has("junctions: done, 0 objective components")
lines = {}
commands.junctions("snapshot")
commands.junctions("changed")
junction.CurrentState = 0.0
commands.junctions("changed")
all = table.concat(lines, "\n")
has("junctions: snapshot of 1")
has("junctions: done, 0 changed")
has("junction: 00000001000000020000000300000004 1.00 -> 0.00")
has("junctions: done, 1 changed")

-- writing: only where no lever is loaded, and not through a lock or a transition
local HAS_LEVER = "00000001000000020000000300000004"
local ok, why = pcall(commands.poke, HAS_LEVER, "1", "1")
assert(not ok and tostring(why):find("use switch", 1, true), tostring(why))
-- "force" writes one with a lever too, but not under a vehicle: it is still 10 m from a lever here
ok, why = pcall(commands.poke, HAS_LEVER, "1", "0", "force")
assert(not ok and tostring(why):find("a vehicle stands", 1, true), tostring(why))
ok, why = pcall(commands.poke, HAS_LEVER, "1", "0", "yes")
assert(not ok and tostring(why):find("[force]", 1, true), tostring(why))
assert(junction.CurrentState == 0.0 and junction.TargetState == 1, "written although refused")
vehicle = { X = ORIGIN + 100000.0, Y = 0, Z = 0 }
commands.poke(HAS_LEVER, "1", "0", "force")
assert(junction.CurrentState == 1.0 and junction.TargetState == 0, "not written with force")
junction.CurrentState, junction.TargetState = 0.0, 1
world.JunctionLeverComponent = {}
junction.bIsTransitioning = true
ok, why = pcall(commands.poke, HAS_LEVER, "1", "1")
assert(not ok and tostring(why):find("still moving", 1, true), tostring(why))
junction.bIsTransitioning, junction.JctLocks = false, { "a lock" }
ok, why = pcall(commands.poke, HAS_LEVER, "1", "1")
assert(not ok and tostring(why):find("locked", 1, true), tostring(why))
junction.JctLocks = {}
assert(junction.CurrentState == 0.0 and junction.TargetState == 1, "written although refused")
commands.poke(HAS_LEVER, "1", "0")
assert(junction.CurrentState == 1.0 and junction.TargetState == 0, "not written")
-- Session-scoped snapshots are ordered, cheap, and never expose a switch mid-throw.
TSWMPSession = 123
pc.GetFName = function() return { ToString = function() return "PC" end } end
local session = "PC@123"
local remote = object("Turnout B", { JctGuid = B, CurrentState = 0.0, JctLocks = {} })
table.insert(world.NetworkTurnoutJunction, 1, remote)
local finds = 0
FindAllOf = function(kind) finds = finds + 1 return world[kind] end
commands.jids(session)
assert(lines[#lines] == "jids: " .. HAS_LEVER .. "," .. GUID_B)
commands.jstates(session)
assert(lines[#lines] == "jstates: 10")
remote.bIsTransitioning, junction.CurrentState = true, 0.25
commands.jstates(session)
assert(lines[#lines] == "jstates: xx" and finds == 5)
assert(not pcall(commands.jset, session, GUID_B, "1"))
remote.bIsTransitioning, junction.CurrentState = false, 1
assert(not pcall(commands.jset, session, GUID_B, "2"))
commands.jset(session, GUID_B, "1")
assert(remote.CurrentState == 1 and remote.TargetState == 1)
local before = finds
commands.jset(session, GUID_B, "1")
assert(finds == before)
remote.JctLocks = {"lock"}
assert(not pcall(commands.jset, session, GUID_B, "0"))
local handle = lever("Near", A, 5000)
world.JunctionLeverComponent = {handle}
handle.TransitionToState = function(self, state) moved[#moved + 1] = state end
vehicle.X = ORIGIN + 5000 + 1000
assert(not pcall(commands.jset, session, HAS_LEVER, "0"))
vehicle.X = ORIGIN + 5000 + 2000
commands.jset(session, HAS_LEVER, "0")
assert(#moved == 2 and moved[2] == 0 and junction.CurrentState == 1)
-- A baseline can use only a loaded, clear lever and the same game sample.
local function arm()
    commands.jstates(session, "ticket")
    assert(lines[#lines] == "jstates: 11 stopped", lines[#lines])
end
local function align(...)
    return pcall(commands.jalign, session, "ticket", HAS_LEVER, "0", ...)
end
arm()  -- empty station before a remote train has spawned
assert(not align(GUID_B, "0") and #moved == 2) -- locked second switch, first untouched
assert(not align()) -- token consumed on refusal
remote.JctLocks = {}
arm()
assert(not align(GUID_B, "0") and #moved == 2) -- no lever on B
assert(remote.CurrentState == 1)
confirmed = nil
commands.jstates(session, "ticket")
assert(lines[#lines] == "jstates: 11 busy" and not align())
local speed = 0
car = object("RV component", car)
car.owner.IsActorBeingDestroyed = function() return false end
car.GetForwardsVelocity = function() return speed end
confirmed = {car}
arm()
assert(not align()) -- 20 m away, normal jset above used the smaller clearance
vehicle.X = ORIGIN + 5000 + 9000
arm()
speed = -0.03
assert(not align()) -- train started between packet and command
commands.jstates(session, "ticket")
assert(lines[#lines] == "jstates: 11 busy")
speed = nil
commands.jstates(session, "ticket")
assert(lines[#lines] == "jstates: 11 busy")
speed = -0.00284
arm()
remote.bIsTransitioning = true
assert(not align())
remote.bIsTransitioning = false
arm()
junction.JctLocks = {"route"}
assert(not align())
junction.JctLocks = {}
arm()
local clock = os.clock
os.clock = function() return clock() + 2 end
assert(not align())
os.clock = clock
arm()
assert(not pcall(commands.jalign, session, "wrong", HAS_LEVER, "0"))
assert(#moved == 2)
arm()
assert(align() and #moved == 3 and moved[3] == 0)
assert(not align() and #moved == 3)
remote.dead = true
assert(not pcall(commands.jstates, session))
commands.jids(session)
assert(lines[#lines] == "jids: " .. HAS_LEVER)
TSWMPSession = 124
assert(not pcall(commands.jset, session, HAS_LEVER, "0"))
assert(not pcall(commands.jstates, "PC@124"))
io.write("PASS\n")
