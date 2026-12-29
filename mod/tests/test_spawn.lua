-- Offline test of spawn.lua against a fake game: lua.exe test_spawn.lua
-- Checks the command logic only; what UE4SS really returns is checked in the game.
local src = (arg[0]:match("^(.*[/\\])") or "") .. "../lua/"
local logs, later, calls = {}, {}, {}
local function valid(o) return o ~= nil and o.gone ~= true end
local function actor(x, y) return { K2_GetActorLocation = function() return { X = x, Y = y, Z = 0 } end } end
local ORIGIN = 100000 -- the world origin has moved: vehicles answer in far coordinates
local function vehicle(id, x, y)
    return { id = id, owner = actor(0, 0), -- the actor itself stays at zero, as in the game
             GetPosition = function() return { X = x + ORIGIN, Y = y, Z = 0 } end }
end

local RIBBON = "C24E692B412B4055C64408A7A63F8CDA"
local parked = { vehicle("OLD", 100000, 0) }
local spot_x, loaded, nested = 2000, {}, false

local function struct(hex)
    return { hex = hex }
end
local pawn = actor(0, 0)
local pc = { GetDriverPawn = function() return pawn end }
local libs = {
    GameplayStatics = { GetWorldOriginLocation = function() return { X = ORIGIN, Y = 0, Z = 0 } end },
    TimetableRuntimeExtensionLibrary = {
        FindTrainSpawnLocationNearDriverPawn = function(_, p, cm, location, direction)
            assert(p == pawn and cm > 0)
            local target = location
            if nested then location.OutRibbonLoc = {} target = location.OutRibbonLoc end
            target.RibbonReference, target.RibbonLocation = struct(RIBBON), 0.125
            direction.OutLocalSpawnDir = 1
            return true
        end,
        SpawnFormation = function(_, context, entry, location, dir)
            calls[#calls + 1] = { context = context, entry = entry, location = location, dir = dir }
            parked[#parked + 1] = vehicle("NEW", spot_x, 0)
        end,
    },
    NetworkBlueprintFunctionLibrary = {
        GetTransformAtTrackLocation = function(_, _, _, out)
            out.Translation = { X = spot_x, Y = 0, Z = 0 }
            return true
        end,
    },
}
FindFirstOf = function() return pc end
StaticFindObject = function(path)
    local name = path:match("Default__(%w+)$")
    if name then return libs[name] end
    return loaded[path]
end
LoadAsset = function(path) loaded[path] = { path = path } end

local commands = {}
assert(loadfile(src .. "spawn.lua"))()(commands, {
    log = function(s) logs[#logs + 1] = s end,
    valid = valid,
    guid_text = function(v) return v.hex end,
    components = function() return parked end,
    owner_of = function(c) return c.owner end,
    vehicle_guid = function(c) return c.id end,
    later = function(_, name, fn) assert(name == "report") later[#later + 1] = fn end,
})

local function last(n) return table.concat(logs, "\n", math.max(1, #logs - (n or 1) + 1)) end
local function ok(name) print("ok   " .. name) end
local function fails(text, ...)
    local done, why = pcall(...)
    assert(not done and tostring(why):find(text, 1, true), tostring(why))
end

-- This map is also used for regular timetables, which the bridge must leave alone.
local map = "WuppertalMap"
local opts = { bSandboxMode=true, bClearTimetable=true }
libs.GameplayStatics.GetCurrentLevelName = function() return {ToString=function() return map end} end
libs.TS2GameplayFunctionLibrary = {
    GetTS2GameState=function() return { CurrentSettings=opts } end,
    GetSandboxManager=function() return {} end,
}
commands.level("osten")
assert(last() == "level: WuppertalMap")
opts.bClearTimetable = false
commands.level("osten")
assert(last() == "level: not-free-roam")
opts.bClearTimetable, opts.bSandboxMode = true, false
commands.level("osten")
assert(last() == "level: not-free-roam")
map = "TrainingCentreMap"
commands.level("osten")
assert(last() == "level: TrainingCentreMap")
ok("Osten accepts Free Roam only")

commands.near("25")
assert(last():find("ribbon=" .. RIBBON .. " pos=0.125000 dir=1", 1, true) and last():find("from_you=20.0m", 1, true), last())
assert(#calls == 0)
ok("near only reports")

nested = true
commands.near()
assert(last():find("pos=0.125000", 1, true), last())
nested = false
ok("out parameters one level down are read too")

commands.spawn("class66", "near", "25")
assert(#calls == 1 and calls[1].entry.path:find("TTC_Class66_Light", 1, true) and calls[1].dir == 1)
local guid = calls[1].location.RibbonReference
assert(guid.A == 0xC24E692B - 0x100000000 and guid.B == 0x412B4055 and calls[1].location.RibbonLocation == 0.125)
later[#later]()
assert(last(2):find("spawned: id=NEW", 1, true) and last():find("1 new vehicle", 1, true), last(2))
ok("spawn: int32 guid, the new vehicle is found")

fails("the spot is taken", commands.spawn, "class66", "near", "25")
assert(#calls == 1)
ok("refuses a taken spot")

spot_x = 50000
commands.spawn("br146", RIBBON, "0.4", "0")
assert(#calls == 2 and calls[2].dir == 0 and calls[2].location.RibbonLocation == 0.4)
ok("spawn at an exact place")

spot_x = 3000000
fails("coordinates disagree", commands.spawn, "class66", "near", "25")
fails("usage", commands.spawn, "class66", RIBBON, "0.4", "2")
fails("usage", commands.spawn, "class66", RIBBON, "40", "0")
fails("32 hex", commands.spawn, "class66", "XYZ", "0.4", "0")
spot_x = 6000
fails("unknown formation", commands.spawn, "nope", "near", "25")
assert(#calls == 2)
ok("bad input spawns nothing")

-- Removal: the game asks "are you sure?" and the mod has to answer for the player.
local shown, windows, mode, state, clicks = {}, 0, "at once", "idle", {}
local function window()
    windows = windows + 1
    local w = { name = "Dialog_" .. windows, visible = true }
    w.GetFullName = function() return w.name end
    w.IsVisible = function() return w.visible end
    shown[#shown + 1] = w
    return w
end
local asked_about
local function ask(w)
    w.BndEvt__ConfirmButton_K2Node_ComponentBoundEvent_0_ButtonClicked__DelegateSignature = function()
        clicks[#clicks + 1] = w.name
        w.visible = false
        for i, comp in ipairs(parked) do
            if comp == asked_about then table.remove(parked, i) break end
        end
    end
end
libs.TS2GameplayFunctionLibrary = { GetSandboxManager = function()
    return {
        SetRemovingState = function() state = "removing" end,
        SetIdleState = function() state = "idle" end,
        StartRemovingTrain = function(_, comp)
            assert(state == "removing")
            asked_about = comp
            if mode == "at once" then ask(window()) end
        end,
    }
end }
FindAllOf = function() return shown end
parked[#parked].id = "CAFE" -- the two spawns above made the same fake id
for _, comp in ipairs(parked) do comp.owner.IsActorBeingDestroyed = function() return false end end
pawn.IsDriving = function() return false end
pawn.GetAttachedSeatComponent = function() return nil end

local queue = {}
local retire_ok = false
libs.GameplayStatics.IsGamePaused = function() return false end
commands = {}
assert(loadfile(src .. "spawn.lua"))()(commands, {
    log = function(s) logs[#logs + 1] = s end,
    valid = valid,
    guid_text = function(v) return v.hex end,
    components = function() return parked end,
    owner_of = function(c) return c.owner end,
    vehicle_guid = function(c) return c.id end,
    later = function(_, name, fn) assert(name == "keep" or name == "report") queue[#queue + 1] = fn end,
    can_retire = function() return retire_ok end,
    rail_sample = function() return {fx=1, fy=0, v=10}, 123456 end,
    formation_names = function()
        local names = {}
        for i, c in ipairs(parked) do names[c.owner:GetFullName()] = i end
        return names, #parked
    end,
})
local function tick() table.remove(queue, 1)() end
local function drain() while queue[1] do tick() end end

local mine = window() -- the player's own question, already on the screen
mine.BndEvt__ConfirmButton_K2Node_ComponentBoundEvent_0_ButtonClicked__DelegateSignature = function()
    error("pressed the player's own window")
end
commands.remove("OLD")
assert(#clicks == 1 and clicks[1] == "Dialog_2", "not answered within the call")
drain()
assert(state == "idle" and last():find("OLD is gone (answered at once, new window)", 1, true), last())
ok("the window is answered before it can be drawn, and only the new one")

shown, mode = {}, "late"
commands.remove("NEW")
assert(#clicks == 1)
tick()
ask(window())
drain()
assert(#clicks == 2 and last():find("is gone (answered late, new window)", 1, true), last())
ok("a window that comes later is still answered")

shown = {}
commands.remove("CAFE")
assert(#clicks == 2)
drain()
assert(state == "idle" and last():find("is still there (the game did not ask", 1, true), last())
ok("gives up when nothing is asked")

mode = "at once"
parked[#parked + 1] = vehicle("BEEF", 0, 0)
for _, comp in ipairs(parked) do comp.owner.IsActorBeingDestroyed = function() return false end end
commands.clear("BEEF")
drain()
assert(#parked == 1 and parked[1].id == "BEEF" and state == "idle")
assert(last(2):find("1 of 1 windows answered before", 1, true), last(2))
assert(last():find("cleared: 1 trains removed, 1 vehicles left", 1, true), last())
ok("clear keeps the listed trains")

pawn.IsDriving = function() return true end
local had = #clicks
fails("stand up first", commands.remove, "BEEF")
assert(#clicks == had and #parked == 1)
ok("nothing is removed under a seated player")
-- A track along x: ribbon A runs 0..100 m with it, ribbon B 100..200 m against it.
local A, B = string.rep("A", 32), string.rep("B", 32)
local function hex_of(ref)
    if ref.hex then return ref.hex end
    local text = ""
    for _, k in ipairs({ "A", "B", "C", "D" }) do text = text .. string.format("%08X", ref[k] % 0x100000000) end
    return text
end
local function x_of(location)
    local ribbon = hex_of(location.RibbonReference)
    return ribbon == A and location.RibbonLocation * 100 or 200 - location.RibbonLocation * 100, ribbon == A and 1 or -1
end
local wall = -1e9 -- walks from ribbon A do not get past this x
libs.NetworkBlueprintFunctionLibrary = {
    GetTransformAtTrackLocation = function(_, _, location, out)
        out.Translation = { X = x_of(location) * 100, Y = 0, Z = 0 }
        return true
    end,
    AdvanceTrackLocation = function(_, _, location, cm, back, out, ok)
        local from, way = x_of(location)
        local x = from + cm / 100 * (back == 1 and -1 or 1) * way
        ok.OutSuccess = x >= 0 and x <= 200 and not (from < wall and x > wall)
        if not ok.OutSuccess then return end
        out.RibbonReference = struct(x <= 100 and A or B)
        out.RibbonLocation = x <= 100 and x / 100 or (200 - x) / 100
    end,
}
libs.TimetableRuntimeExtensionLibrary.FindTrainSpawnLocationNearDriverPawn = function(_, _, _, location, direction)
    location.RibbonReference, location.RibbonLocation = struct(B), 0.45 -- x = 155
    direction.OutLocalSpawnDir = 0
    return true
end
parked = { vehicle("MINE", 15000, 0) } -- its middle at x = 150

commands.where("MINE", A, "0.9")
assert(last():find("along=60.00", 1, true), last())
commands.shift(A, "0.9", "20")
assert(last():find("ribbon=" .. B .. " pos=0.900000 flip=1", 1, true), last())
ok("where and shift walk over a joint")
parked[1].owner.IsActorBeingDestroyed = function() return false end
commands.rail("fix", "MINE", A, "0.9", "0", "-10")
assert(last():find("ribbon=" .. B .. " pos=0.400000000 dir=1 ms=123456.00",1,true),last())
commands.rail("align", "MINE", B, "0.4", "1")
assert(last():find("along=-10.000 off=0.000 v=10.000",1,true),last())
fails("different facing", commands.rail, "align", "MINE", B, "0.4", "0")
ok("rail fix, reversed ribbon, signed local alignment and opposite facing")

wall = 120
fails("the track ends before the vehicle", commands.where, "MINE", A, "0.2")
fails("the track ends there", commands.shift, A, "0.2", "140")
-- It faced +x at the old address, its middle 10 m short of the address: so the address is x = 160.
commands.locate("MINE", A, "0.2", "0", "-10")
assert(last():find("locate: ribbon=" .. B .. " pos=0.400000 dir=1", 1, true), last())
commands.locate("MINE", A, "0.2", "1", "-10") -- facing -x: the address is x = 140
assert(last():find("locate: ribbon=" .. B .. " pos=0.600000 dir=0", 1, true), last())
ok("locate takes the address from the track beside the player, facing as before")
for _, off in ipairs({ 400, 60 }) do -- a neighbouring track, and the other leg of a switch
    parked = { vehicle("MINE", 15000, off) }
    fails("another one", commands.locate, "MINE", A, "0.2", "0", "-10")
    wall = -1e9
    fails("m off the track", commands.where, "MINE", A, "0.9")
    wall = 120
end
ok("locate does not take a neighbouring track")

-- Same track, either direction. A free nose does not imply space for 11 cars.
pawn.IsDriving = function() return false end
wall, parked = -1e9, {}
fails("requires Rhein-Ruhr Osten", commands.spawn, "br422", A, "0.95", "0")
map = "WuppertalMap"
fails("not enough continuous track", commands.spawn, "br422", A, "0.5", "0")
fails("not enough continuous track", commands.spawn, "br185x10", A, "0.5", "1")
parked = {vehicle("OTHER", 16000, 0)}
fails("too close to the rear", commands.spawn, "br185x10", A, "0.1", "1")
parked = {vehicle("OTHER", 2000, 0)}
fails("too close to the rear", commands.spawn, "br422", A, "0.95", "0")
assert(#calls == 2, "a refused formation reached SpawnFormation")
ok("route, tail clearance and continuous track in both directions")

libs.TimetableRuntimeExtensionLibrary.SpawnFormation = function(_, _, entry, location, dir)
    local count = entry.path:find("Shimmns",1,true) and 11 or 4
    local x, axis = x_of(location)
    for i=count,1,-1 do
        local c = vehicle(tostring(i), 100*(x + axis*(dir == 0 and -1 or 1)*(9+13*(i-1))), 0)
        c.owner.IsActorBeingDestroyed = function() return false end
        c.owner.GetFullName = function() return "Car" .. c.id end
        parked[#parked+1] = c
    end
end
parked = {}
commands.spawn("br422", A, "0.95", "0", "moving", "abc")
drain()
assert(last(2):find("id=1 ",1,true) and last(2):find("cars=1,2,3,4",1,true), last(2))
commands.receipt("abc")
assert(last():find("cars=1,2,3,4", 1, true))
commands.spawn("br422", A, "0.95", "0", "moving", "abc")
assert(#parked == 4 and last():find("cars=1,2,3,4", 1, true))
commands.spawn("br422", A, "0.95", "0", "moving", "def")
assert(last():find("spawned: refused", 1, true))
fails("not a temporary copy",commands.retire,"abc","1,2,3")
fails("not a temporary copy",commands.retire,"def","1,2,3,4")
pawn.IsDriving = function() return true end
fails("stand up first",commands.retire,"abc","1,2,3,4")
pawn.IsDriving = function() return false end
shown = {}
fails("occupied or active",commands.retire,"abc","1,2,3,4")
retire_ok = true
pawn.K2_GetActorLocation = function() return {X=8500,Y=0,Z=0} end
fails("player nearby",commands.retire,"abc","1,2,3,4")
pawn.K2_GetActorLocation = function() return {X=-10000,Y=0,Z=0} end
commands.retire("abc","1,2,3,4")
drain()
assert(last() == "retired: incomplete" and #parked == 3, last())
ok("lost reply, duplicate ticket, changed IDs, active/nearby copy and incomplete removal")
parked = {}
commands.spawn("br185x10", A, "0.1", "1")
drain()
assert(last(2):find("id=1 ",1,true) and last(2):find("cars=1,2,3,4,5,6,7,8,9,10,11",1,true), last(2))
ok("both formations bind from the spawn end despite reversed enumeration")
print("PASS")
