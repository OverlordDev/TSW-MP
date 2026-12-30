-- lua train_moves.lua <run folder/> <br146 hash> <br422 hash>, started by test_train_moves.py. No game.
-- Fake trains made from the lists train_file.py wrote for the real files.
local RUN, HASH = arg[1], { br146 = arg[2], br422 = arg[3] }
FName = function(key) return key end
local lines, trains, clock, mine, sim, formation = {}, {}, 100.0, nil, false, nil
local function said(text) return lines[#lines]:find(text, 1, true) ~= nil end
local function named(text) for _, l in ipairs(lines) do if l:find(text, 1, true) then return true end end return false end

-- The mod catches the errors of a single control, so what must never happen is written down here.
local wrong = {}
local function never(fact, why) if not fact then wrong[#wrong + 1] = why end end

local function door(class)
    local d = { TargetState = 2, LockState = 1, state = 2, orders = 0 }
    function d:GetFullName() return class .. " x" end
    function d:GetState() return self.state end
    function d:Unlock() self.orders = self.orders + 1 self.LockState = 0 end
    function d:Open(how) never(how == 0 and self.LockState == 0, "opened while locked") self.orders = self.orders + 1 self.TargetState = 1 end
    function d:Close() self.orders = self.orders + 1 self.TargetState = 2 end
    function d:Lock() never(self.state == 2, "locked while open") self.orders = self.orders + 1 self.LockState = 1 end
    function d:IsPendingLockOnClose() return self.state ~= 2 end
    function d:GetNormalisedInputValue() return self.state == 1 and 1 or 0 end
    function d:SetNormalisedInputValue() never(false, "the position of a door was written") end
    function d:arrive() self.state = self.TargetState end
    return d
end
local function lever(class, value)
    local c = { value = value, writes = 0 }
    function c:GetFullName() return class .. " x" end
    function c:GetNormalisedInputValue() if self.broken then error("broken") end return self.value end
    function c:SetNormalisedInputValue(n)
        self.writes = self.writes + 1
        if not (self.blocked and self.blocked()) then self.value = n end
        if self.wakes then sim = true end
    end
    return c
end

local function train(name, prefix)
    local t = { name = name, id = prefix .. "1", cars = {}, order = {} }
    for l in io.lines(RUN .. "train-" .. name .. ".txt") do
        local a, b, c, d = l:match("^([^\t]+)\t([^\t]+)\t?([^\t]*)\t?(.*)$")
        if a == "car" then
            local n = #t.cars + 1
            local v = { id = prefix .. n, class = b, parts = {}, speed = 0 }
            v.owner = { GetFullName = function() return v.class .. " " .. v.id end, IsActorBeingDestroyed = function() return false end,
                        FindVirtualHIDComponent = function(_, key) return v.parts[key] end }
            v.comp = { GetAddress = function() return v.id end, GetForwardsVelocity = function() return v.speed end }
            t.cars[n] = v
        elseif a ~= "train" then
            t.cars[tonumber(b)].parts[d] = c == "door" and door("RailVehicleDoorComponent")
                or lever(c == "button" and "PushButtonComponent" or "IrregularLeverComponent", c == "spring" and 0.5 or 0)
            t.order[#t.order + 1] = { section = a, car = tonumber(b), kind = c, key = d }
        end
    end
    trains[#trains + 1] = t
    return t
end

local function of(id) for _, t in ipairs(trains) do for i, v in ipairs(t.cars) do if v.id == id then return t, v, i end end end end
local kin = {}
local api = {
    run = RUN, kin = kin, log = function(s) lines[#lines + 1] = s end, now = function() return clock end,
    valid = function(o) return o ~= nil end,
    class_of = function(o) return o:GetFullName():match("^(%S+)") end,
    lookup = function(id) local _, v = of(id) return assert(v, "no vehicle") end,
    guid = function(comp) return comp:GetAddress() end,
    each_vehicle = function() local all = {} for _, t in ipairs(trains) do for _, v in ipairs(t.cars) do all[#all + 1] = v end end return all end,
    formation_names = function(comp)
        local t, names = of(comp:GetAddress()), {}
        for i, v in ipairs(t.cars) do names[v.owner:GetFullName()] = t.back and #t.cars + 1 - i or i end
        return names, #t.cars
    end,
    player_vehicle = function() return mine, true end,
    unsafe_set = function(k)
        if mine then for _, v in ipairs(k.cars) do if v.owner:GetFullName() == mine then return "player" end end end
        return formation or sim and "native: simulating" or nil
    end,
    player_at = function() return 0 end, distance = function() return 0 end,
}
local commands = {}
local restore = assert(loadfile("train.lua"))()(commands, api)

local function copy(t)
    local k = { multi = true, seen = clock, ts = 5, tv = 0, s = 5, cmd = 0, cars = {} }
    for i, v in ipairs(t.cars) do k.cars[i] = { id = v.id, comp = v.comp, owner = v.owner } end
    k.car = k.cars[1]
    kin[t.id] = k
    return k
end
-- The values of one section, by "car/name"; what is not named stays "-".
local function values(t, section, want)
    local out, used = {}, 0
    for _, o in ipairs(t.order) do
        if o.section == section then
            local v = want[o.car .. "/" .. o.key] or want[o.kind]
            out[#out + 1] = v or "-"
            used = used + (want[o.car .. "/" .. o.key] and 1 or 0)
        end
    end
    for key in pairs(want) do if key:find("/") then used = used - 1 end end
    assert(used == 0, "a name in this test is not in the file")
    return table.concat(out, ",")
end
local function send(t, shared, driver, doors)
    commands.trainapply(t.id, t.name, HASH[t.name], tostring((clock + 0.5) * 1000), shared or "-", driver or "-", doors or "-")
    return lines[#lines]
end
local function part(t, car, key) return assert(t.cars[car].parts[key], key) end

-- 1. Reading: a value of its own on every control, so test_train_moves.py can see that the order is the same.
local own = { train("br146", "S"), train("br422", "T") }
for _, t in ipairs(own) do
    for _, o in ipairs(t.order) do
        local sum = o.car * 1000
        for _, byte in ipairs({ o.key:byte(1, -1) }) do sum = sum + byte end
        local c = part(t, o.car, o.key)
        if o.kind == "door" then
            if sum % 2 == 0 then c.state, c.TargetState, c.LockState = 1, 1, 0 end
        else
            c.value = sum / 10000
        end
    end
    mine = nil
    assert(not pcall(commands.trainread, t.id, t.name, HASH[t.name]), "read without a driver")
    mine = t.cars[#t.cars].owner:GetFullName() -- in any car of it
    commands.trainread(t.id, t.name, HASH[t.name])
    print("READ " .. lines[#lines])
    assert(not pcall(commands.trainread, t.id, t.name, "00000000"), "another file was accepted")
    assert(not pcall(commands.trainread, t.id, "../" .. t.name, HASH[t.name]))
end
assert(not pcall(commands.trainread, own[1].id, "br422", HASH.br422), "a file of another train was accepted")
-- Counted from the other end it is the same train.
local before = lines[#lines]
own[2].back = true
commands.trainread(own[2].id, "br422", HASH.br422)
assert(lines[#lines] == before)
own[2].cars[2].class = "Other_C"
assert(not pcall(commands.trainread, own[2].id, "br422", HASH.br422), "other cars were accepted")
own[2].cars[2].class = "RVM_WPH_DB_BR432_Pantograph_C"
mine = nil

-- 2. BR 146: levers and buttons end up where the code written for this train puts them.
local a, b = train("br146", "A"), train("br146", "B")
local ka, kb = copy(a), copy(b)
local old_commands = {}
assert(loadfile("cab.lua"))()(old_commands, api)
-- The order of cab.lua, which is the order of the old messages.
local wire = {}
for _, key in ipairs({ "CabDoor", "Window", "Blind" }) do for _, side in ipairs({ "FL", "FR", "BL", "BR" }) do wire[#wire + 1] = key .. "_" .. side end end
for _, key in ipairs({ "HeadlightBrightness", "SignalLights", "HighBeamLight", "CabLights", "InstrumentLights", "ConsoleLights",
        "ConsoleLightsDimmer", "PassengerLights", "WiperSwitch", "Reverser", "Throttle", "TrainBrake", "DynamicBrake", "DirectBrake",
        "AFB_Speed" }) do for _, side in ipairs({ "F", "B" }) do wire[#wire + 1] = key .. "_" .. side end end
local frame, want = {}, { shared = {}, driver = { ["1/AFB_F"] = 10000, ["1/AFB_B"] = 0 } }
local where = {}
for _, o in ipairs(a.order) do where[o.key] = o.section end
for i, key in ipairs(wire) do
    frame[i] = i <= 4 and 65535 or i * 200
    if i > 4 then want[where[key]]["1/" .. key] = i * 200 end
end
old_commands.cabapply(a.id, table.concat(frame, ","))
assert(send(b, values(b, "shared", want.shared), values(b, "driver", want.driver)):find("shared=26/26 driver=14/14 doors=-", 1, true), lines[#lines])
for i, key in ipairs(wire) do if i > 4 then assert(part(a, 1, key).value == part(b, 1, key).value and part(b, 1, key).value > 0, key) end end
assert(part(b, 1, "AFB_F").value == 1)
restore(kb)
for _, o in ipairs(b.order) do
    if o.section == "driver" then assert(part(b, 1, o.key).value == 0, o.key .. " was not put back") end
end
assert(part(b, 1, "WiperSwitch_F").value > 0) -- only the handles go back

-- 3. BR 422.
local t = train("br422", "C")
local k = copy(t)
local fl, first = part(t, 2, "PassengerDoor_FL"), part(t, 1, "FirstClassDoor")
send(t, values(t, "shared", { ["1/FirstClassDoor"] = "110", ["4/CabDoor_L"] = "110", ["4/Headlights"] = 5000 }))
assert(said("shared=3/3") and first.TargetState == 1 and part(t, 4, "CabDoor_L").TargetState == 1 and part(t, 1, "CabDoor_L").orders == 0)
assert(part(t, 4, "Headlights").value == 0.5 and part(t, 1, "Headlights").value == 0)
first:arrive()
local n = first.orders
for _, undecided in ipairs({ "122", "123", "103" }) do send(t, values(t, "shared", { ["1/FirstClassDoor"] = undecided })) end
assert(first.orders == n and first.TargetState == 1)
send(t, values(t, "shared", { ["1/FirstClassDoor"] = "110" }))
assert(first.orders == n) -- an open door is not told again
send(t, values(t, "shared", { ["1/FirstClassDoor"] = "121" })) -- shut and lock: first shut, lock once it is
send(t, values(t, "shared", { ["1/FirstClassDoor"] = "121" }))
assert(first.TargetState == 2 and first.LockState == 0)
first:arrive()
send(t, values(t, "shared", { ["1/FirstClassDoor"] = "221" }))
assert(first.LockState == 1 and said("shared=1/1"))
n = first.orders
for _, undecided in ipairs({ "202", "003", "111" }) do send(t, values(t, "shared", { ["1/FirstClassDoor"] = undecided })) end
assert(first.orders == n)

-- Passenger doors: not on the move, and lights in the same command are not held up.
for _, moving in ipairs({ function() k.tv = 3 end, function() t.cars[3].speed = 0.5 end, function() k.ts = 6 end }) do
    k.tv, k.ts, t.cars[3].speed = 0, 5, 0
    moving()
    part(t, 1, "Wiper").value = 0
    send(t, values(t, "shared", { ["1/Wiper"] = 2500 }), nil, values(t, "passenger_doors", { ["2/PassengerDoor_FL"] = "110" }))
    assert(said("shared=1/1 driver=- doors=0/1") and fl.orders == 0 and part(t, 1, "Wiper").value == 0.25, lines[#lines])
end
k.tv, k.ts, t.cars[3].speed = 0, 5, 0
send(t, nil, nil, values(t, "passenger_doors", { ["2/PassengerDoor_FL"] = "110" }))
assert(said("doors=1/1") and fl.TargetState == 1 and fl.LockState == 0)
fl:arrive()
k.tv = 3 -- shutting and locking is always allowed
send(t, nil, nil, values(t, "passenger_doors", { ["2/PassengerDoor_FL"] = "221" }))
fl:arrive()
send(t, nil, nil, values(t, "passenger_doors", { ["2/PassengerDoor_FL"] = "221" }))
assert(fl.state == 2 and fl.LockState == 1)
k.tv = 0

-- A switch that returns by itself: one press for one press, however often the values come.
local lamp, window = part(t, 1, "CabLight"), part(t, 1, "Window_L")
local function press(l, w) send(t, values(t, "shared", { ["1/CabLight"] = l, ["1/Window_L"] = w })) end
press(5000, 0)
assert(lamp.writes == 0 and window.writes == 0)
press(10000, 10000)
lamp.value, window.value = 0.5, 0 -- both have returned
for _ = 1, 5 do press(10000, 10000) end
assert(lamp.writes == 1 and window.writes == 1)
press(5000, 0) press(10000, 10000)
assert(lamp.writes == 2 and window.writes == 2)

-- One broken control, one missing, one of another kind: the rest goes on, and it is said once.
part(t, 1, "Blind").broken = true
t.cars[4].parts.Blind = nil
t.cars[4].parts.Wiper = door("DoorV2Component")
for _ = 1, 3 do send(t, values(t, "shared", { ["1/Blind"] = 100, ["4/Blind"] = 100, ["4/Wiper"] = 100, ["1/CabSpotLight"] = 700 })) end
assert(said("shared=1/4") and part(t, 1, "CabSpotLight").value == 0.07 and t.cars[4].parts.Wiper.orders == 0)
n = 0
for _, l in ipairs(lines) do if l:find("no Blind/1, Blind/4, Wiper/4", 1, true) then n = n + 1 end end
assert(n == 1)

-- Handles: the reverser moves only with the throttle at rest, the throttle only with the reverser set.
local mc, rev = part(t, 1, "MasterController"), part(t, 1, "Reverser")
mc.value, rev.value = 0.5, 0.5
mc.blocked = function() return rev.value == 0.5 end
rev.blocked = function() return mc.value ~= 0.5 end
local drive = values(t, "driver", { ["1/MasterController"] = 8000, ["1/Reverser"] = 10000 })
assert(send(t, nil, drive):find("driver=2/2", 1, true) and mc.value == 0.8 and rev.value == 1)
local slower = values(t, "driver", { ["1/MasterController"] = 6000, ["1/Reverser"] = 10000 })
send(t, nil, slower)
assert(mc.value == 0.6)

-- Nothing is written to a copy that is stale, lost, changed or somebody's.
n = mc.writes
local function refuse(why, change, undo)
    change()
    assert(not pcall(send, t, nil, drive), why)
    undo()
end
refuse("stale", function() k.seen = clock - 1 end, function() k.seen = clock end)
refuse("lost", function() k.lost = true end, function() k.lost = nil end)
refuse("player", function() mine = t.cars[4].owner:GetFullName() end, function() mine = nil end)
refuse("changed", function() formation = "native: formation changed" end, function() formation = nil end)
refuse("other car", function() k.cars[3].id = "X" end, function() k.cars[3].id = t.cars[3].id end)
refuse("no copy", function() kin[t.id] = nil end, function() kin[t.id] = k end)
assert(not pcall(commands.trainapply, t.id, "br422", HASH.br422, tostring((clock - 0.01) * 1000), "-", drive, "-"), "too late")
assert(not pcall(commands.trainapply, t.id, "br422", "00000000", tostring((clock + 0.5) * 1000), "-", drive, "-"), "other file")
for _, bad in ipairs({ "1", drive .. ",0", (drive:gsub("8000", "10001")), (drive:gsub("8000", "0.5")), (drive:gsub("8000", "-1")) }) do
    assert(send(t, nil, bad):find("driver=failed", 1, true), bad)
end
assert(send(t, values(t, "shared", { ["1/CabDoor"] = "10000" })):find("shared=failed", 1, true))
assert(mc.writes == n)

-- Letting go. Not when somebody sits in it, not when it is another train now.
mine = t.cars[1].owner:GetFullName() restore(k) mine = nil
formation = "gone" restore(k) formation = "native: formation changed" restore(k) formation = nil
assert(mc.value == 0.6 and rev.value == 1)
restore(k)
assert(mc.value == 0.5 and rev.value == 0.5)

-- The game wakes the copy up because of a handle: back with it, and no more handles after that.
k = copy(t)
mc.wakes = true
send(t, nil, drive, values(t, "passenger_doors", { ["2/PassengerDoor_FL"] = "110" }))
assert(sim and said("doors=-") and fl.LockState == 1) -- the rest of the command is dropped
restore(k)
assert(mc.value == 0.5 and rev.value == 0.5 and named("no more handles for this copy"))
sim, mc.wakes = false, nil
k = copy(t)
n = mc.writes
assert(send(t, values(t, "shared", { ["1/CabSpotLight"] = 900 }), drive):find("shared=1/1 driver=off", 1, true) and mc.writes == n)
restore(k)
assert(#wrong == 0, wrong[1])
io.write("PASS\n")
