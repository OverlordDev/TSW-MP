-- Run from mod/lua with Lua 5.4: lua ../tests/test_passenger.lua. No game, network or filesystem writes.
local types = {
    "RVM_WPH_DB_BR422_Cab_Base_C", "RVM_WPH_DB_BR432_Pantograph_C",
    "RVM_WPH_DB_BR432_NoPantograph_C", "RVM_WPH_DB_BR422_RearCab_C"
}
local keys = {"FL", "ML", "BL", "FR", "MR", "BR"}
local commands, cars, names, writes = {}, {}, {}, {}
local mine, known, line = nil, true
local k = {multi=true, seen=99.9, tv=0, cmd=0, s=0, ts=0, cars={}}
FName = function(key) return key end

-- Like the live test, closing changes the target immediately. The mechanism
-- still shows open for a while and defers a lock until the close finishes.
local function door(id)
    local d = {kind="RailVehicleDoorComponent", state=2, TargetState=2, LockState=1, pending=false}
    local function record(method) writes[#writes+1] = id .. "." .. method end
    function d:GetState() return self.state end
    function d:IsPendingLockOnClose() return self.pending end
    function d:Unlock()
        record("unlock")
        self.LockState = 0
    end
    function d:Open(mode)
        assert(mode == 0 and self.LockState == 0)
        record("open")
        self.TargetState = 1
    end
    function d:Close()
        record("close")
        self.TargetState = 2
    end
    function d:Lock()
        record("lock")
        assert(self.TargetState == 2)
        if self.state == 2 then self.LockState = 1 else self.pending = true end
    end
    function d:arrive()
        self.state = self.TargetState
        if self.pending then self.LockState, self.pending = 1, false end
    end
    return d
end

for i, kind in ipairs(types) do
    local owner = {kind=kind, doors={}}
    function owner:GetFullName() return "car" .. i end
    function owner:IsActorBeingDestroyed() return self.dead end
    function owner:FindVirtualHIDComponent(name) return self.doors[name] end
    for _, key in ipairs(keys) do owner.doors["PassengerDoor_"..key] = door(i..key) end
    local comp = {guid="guid"..i, velocity=0}
    function comp:GetAddress() return 1000 + i end
    function comp:GetForwardsVelocity() return self.velocity end
    cars[i] = {owner=owner, comp=comp}
    names[owner:GetFullName()] = i
    k.cars[i] = {id=comp.guid, comp=comp}
end
k.car = k.cars[1]
local kin = {guid1=k}
assert(loadfile("passenger.lua"))()(commands, {
    lookup=function(id) assert(id == "guid1") return cars[1] end,
    formation_names=function() return names, 4 end,
    each_vehicle=function() return {cars[4], cars[2], cars[1], cars[3]} end,
    valid=function(o) return o ~= nil end, class_of=function(o) return o.kind end,
    player_vehicle=function() return mine, known end,
    unsafe_set=function(copy, now)
        assert(copy == k and copy.check == 0 and now == 100)
        if not known or names[mine] then return "player" end
    end,
    guid=function(comp) return comp.guid end, now=function() return 100 end,
    kin=kin, log=function(text) line = text end
})

local secured = ("221"):rep(24)
local function slot(i, value)
    return ("221"):rep(i-1) .. value .. ("221"):rep(24-i)
end
local function apply(frame, expected)
    commands.paxapply("guid1", frame, "100500")
    assert(line == "paxapply: guid1 " .. expected, line)
end
local function reject(reason, frame, deadline)
    local count = #writes
    local ok, why = pcall(commands.paxapply, "guid1", frame or slot(1, "110"), deadline or "100500")
    assert(not ok and why:find(reason, 1, true), tostring(why))
    assert(#writes == count, "part of a rejected frame was applied")
end

-- A late invalid slot or moving last vehicle must reject even a valid first opening.
reject("bad door", slot(1, "110"):sub(1,69) .. "229")
reject("bad BR 422 snapshot", ("---"):rep(24))
reject("bad BR 422 snapshot", secured:sub(2))
reject("stale or occupied", nil, "99999")
reject("stale or occupied", nil, "101001")
k.seen = 99
reject("stale or occupied")
k.seen, k.lost = 99.9, true
reject("stale or occupied")
k.lost, kin.guid1 = nil, nil
reject("no active BR 422 copy")
kin.guid1, mine = k, "car4"
reject("stale or occupied")
mine, known = nil, false
reject("stale or occupied")
known = true
cars[4].owner.kind = types[1]
reject("changed or unexpected BR 422")
cars[4].owner.kind = types[4]
cars[4].comp.guid = "replacement"
reject("consist changed")
cars[4].comp.guid = "guid4"
cars[4].comp.velocity = -.02
reject("copy not stopped")
reject("copy not stopped", slot(1, "220"))
cars[4].comp.velocity = 0
for key, value in pairs({tv=.02, cmd=-.02, ts=.15}) do
    k[key] = value
    reject("copy not stopped")
    k[key] = 0
end
assert(#writes == 0)

-- Local order must be stable even in the reversed rear car. A late joiner
-- sees 110 directly and has to perform both unlock and open on that slot.
for n = 1, 24 do
    local i, key = (n-1)//6+1, keys[(n-1)%6+1]
    local d = cars[i].owner.doors["PassengerDoor_"..key]
    local id = i..key
    writes = {}
    apply(slot(n, "110"), slot(n, "210"))
    d.state = 0
    apply(slot(n, "010"), slot(n, "010"))
    d:arrive()
    apply(slot(n, "110"), slot(n, "110"))
    assert(table.concat(writes, " ") == id..".unlock "..id..".open")
    for _, seat in ipairs({"car1", "car4"}) do
        mine = seat
        commands.paxread("guid1")
        assert(line == "paxread: guid1 " .. slot(n, "110"), line)
    end
    mine = nil
    apply(slot(n, "120"), slot(n, "120"))
    apply(slot(n, "120"), slot(n, "120"))
    d.state = 0
    apply(secured, slot(n, "020"))
    assert(d.pending and d.LockState == 0)
    apply(secured, slot(n, "020"))
    d:arrive()
    apply(secured, secured)
    assert(#writes == 4 and writes[3] == id..".close" and writes[4] == id..".lock")
end

-- Commands with no usable target leave the copy unchanged. A missing
-- component on the source must retain its slot in the 72-character report.
writes = {}
for _, value in ipairs({"---", "000", "111", "112", "113"}) do
    apply(slot(4, value), secured)
end
assert(not pcall(commands.paxread, "guid1"))
mine = "car2"
assert(not pcall(commands.paxread, "guid1"))
mine = "car1"
cars[1].owner.doors.PassengerDoor_FR = nil
commands.paxread("guid1")
assert(line == "paxread: guid1 " .. slot(4, "---"))
assert(#writes == 0)

-- Headlights are independent of speed and doors. Reject both writes if the
-- rear lever, copy, ownership or deadline is wrong.
local function lever(pos)
    local l = {kind="IrregularLeverComponent", pos=pos}
    function l:GetNormalisedInputValue() return self.pos end
    function l:SetNormalisedInputValue(v) self.pos=v writes[#writes+1]=v end
    return l
end
local front, rear = lever(1), lever(0)
cars[1].owner.doors.Headlights = front
cars[4].owner.doors.Headlights = rear
for _, seat in ipairs({"car1","car4"}) do
    mine = seat
    commands.lightread("guid1")
    assert(line == "lightread: guid1 10000,0")
    assert(not pcall(commands.lightapply, "guid1", "0,10000", "100500"))
end
mine = nil
assert(not pcall(commands.lightread, "guid1"))
for _, frame in ipairs({"1","0,10001","-1,0","0,0,0","1,0.3","0,65535"}) do
    assert(not pcall(commands.lightapply,"guid1",frame,"100500"))
end
assert(not pcall(commands.lightapply,"guid1","0,10000","99999"))
rear.kind="Other"
assert(not pcall(commands.lightapply,"guid1","0,10000","100500"))
rear.kind="IrregularLeverComponent"
assert(#writes==0)
k.tv, cars[1].comp.velocity = 27.8, 27.8
commands.lightapply("guid1","0,7500","100500")
assert(line=="lightapply: guid1 0,7500" and front.pos==0 and rear.pos==.75)
commands.lightapply("guid1","0,7500","100500")
assert(#writes==2)

local function display()
    local d={kind="WPH_DB_BR422_DestinationDisplay_C", DestinationList={}, DestinationID=0,
             bIsEnabled=true, bIsPowered=true}
    for n=1,32 do d.DestinationList[n]=n end
    function d:SetPoweredState(b) self.bIsPowered=b writes[#writes+1]="power" end
    function d:SetEnabledState(b) self.bIsEnabled=b writes[#writes+1]="enabled" end
    function d:SetDestinationByID(n) self.DestinationID=n writes[#writes+1]="id" end
    return d
end
writes={}
for _,car in ipairs(cars) do car.owner.DestinationDisplay=display() end
local mixed="2311241000013100"
local function refuse(frame,deadline)
    assert(not pcall(commands.destapply,"guid1",frame,deadline or "100500"))
    assert(#writes==0)
end
for _,seat in ipairs({"car1","car4"}) do
    mine=seat
    commands.destread("guid1")
    assert(line=="destread: guid1 "..("0011"):rep(4))
    refuse(mixed)
end
mine=nil
assert(not pcall(commands.destread,"guid1"))
refuse(mixed,"99999")
refuse(mixed:sub(1,15))
refuse(mixed:sub(1,12).."3201")
refuse(mixed:sub(1,12).."1112")
local last=cars[4].owner.DestinationDisplay
last.DestinationList[32]=nil
refuse(mixed)
last.DestinationList[32]=32
last.kind="Other"
refuse(mixed)
last.kind="WPH_DB_BR422_DestinationDisplay_C"
commands.destapply("guid1",mixed,"100500")
assert(line=="destapply: guid1 "..mixed and #writes==7, line)
commands.destapply("guid1",mixed,"100500")
assert(#writes==7)
for id=0,31 do
    local frame=string.format("%02d11",id):rep(4)
    commands.destapply("guid1",frame,"100500")
    assert(line=="destapply: guid1 "..frame)
end
-- BR 422 batch. Check local side order from both seats and independent
-- updates when a moving train rejects a passenger door release.
local ckeys = {"CabDoor","CabDoor_L","CabDoor_R"}
local vkeys = {"Blind","CabDoorBlind","CabWindowBlind","CabLight","CabSpotLight",
               "CabSpotLightDimmer","GaugeLightsDimmer","PassengerLights","Window_L","Window_R","Wiper"}
local visualKinds = {CabLight="IrregularLeverComponent", PassengerLights="IrregularLeverComponent",
                     Wiper="IrregularLeverComponent", Window_L="PushButtonComponent", Window_R="PushButtonComponent"}
local controls, doors, wanted = {}, {}, {}
for _,i in ipairs({1,4}) do
    local hid = cars[i].owner.doors
    for _,key in ipairs(ckeys) do
        hid[key] = door(i..key)
        doors[#doors+1] = hid[key]
    end
    for _,key in ipairs(vkeys) do
        local l = lever(0)
        l.kind = visualKinds[key] or "SimpleLeverComponent"
        hid[key], controls[#controls+1] = l, l
        wanted[#wanted+1] = l.kind=="PushButtonComponent" and 10000 or #controls*250
    end
end
cars[1].owner.doors.PassengerDoor_FR = door("1FR")
for _, i in ipairs({1, 4}) do
    local owner = cars[i].owner
    owner.bCabLight = false
    local l = owner.doors.CabLight
    local set = l.SetNormalisedInputValue
    function l:SetNormalisedInputValue(v)
        set(self,v)
        if v==1 then owner.bCabLight=true elseif v==0 then owner.bCabLight=false end
    end
end
wanted[23], wanted[24] = 0, 0
local shut, zeros, visuals = ("221"):rep(6), ("0,"):rep(23).."0", table.concat(wanted,",")
local function cabslot(n, value)
    return ("221"):rep(n-1)..value..("221"):rep(6-n)
end
local function batch(c,v,l,b,p)
    commands.brapply("guid1","100500",c or "-",v or "-",l or "-",b or "-",p or "-")
end
local function checkread(mask, expected)
    commands.brread("guid1",mask)
    assert(line=="brread: guid1 "..expected, line)
end
writes = {}
assert(not pcall(commands.brread,"guid1","11111"))
for _,seat in ipairs({"car1","car4"}) do
    mine = seat
    checkread("11111",shut.." "..zeros.." 0,7500 "..("3111"):rep(4).." "..secured)
    checkread("10000",shut.." - - - -")
    checkread("01000","- "..zeros.." - - -")
    checkread("00001","- - - - "..secured)
    assert(not pcall(batch,cabslot(3,"110"),visuals))
end
mine = nil
assert(not pcall(commands.brapply,"guid1","99999",shut,visuals,"-","-","-"))
k.seen = 99
assert(not pcall(batch,cabslot(3,"110"),visuals))
k.seen = 99.9
assert(#writes==0)

-- No partial writes when the last element of either profile is bad.
batch(cabslot(1,"110"):sub(1,15).."229", visuals:gsub("%d+$","10001"), "0,7500")
assert(line=="brapply: guid1 - - 0,7500 - -" and #writes==0, line)
local rearHid = cars[4].owner.doors
rearHid.CabDoor_R = nil
batch(cabslot(1,"110"),nil,"0,7500")
assert(line=="brapply: guid1 - - 0,7500 - -" and #writes==0, line)
rearHid.CabDoor_R = doors[6]

-- The train is still moving at 27.8 m/s. Duplicates must not restart animations.
for n,d in ipairs(doors) do
    local id = (n<=3 and 1 or 4)..ckeys[(n-1)%3+1]
    writes = {}
    for _=1,2 do
        batch(cabslot(n,"110"),nil,nil,nil,slot(1,"110"))
        assert(line=="brapply: guid1 "..cabslot(n,"210").." - - - -",line)
    end
    assert(table.concat(writes," ")==id..".unlock "..id..".open")
    d:arrive()
    mine="car4"
    checkread("10000",cabslot(n,"110").." - - - -")
    mine=nil
    batch(shut)
    batch(shut)
    assert(#writes==4 and writes[3]==id..".close" and writes[4]==id..".lock")
    d:arrive()
    batch(shut)
    assert(line=="brapply: guid1 "..shut.." - - - -" and #writes==4,line)
end

writes = {}
batch(nil,visuals)
batch(nil,visuals)
assert(line=="brapply: guid1 - "..visuals.." - - -" and #writes==22,line)
for i,l in ipairs(controls) do assert(l.pos==wanted[i]/10000, vkeys[(i-1)%11+1]) end
-- Missing inputs stay in their slots. No write for an absent source or a
-- locally replaced component of the wrong class.
wanted[1], wanted[22] = 65535, 0
controls[22].kind = "Other"
batch(nil,table.concat(wanted,","))
assert(#writes==22)
mine="car1"
wanted[1], wanted[22] = 250, 65535
checkread("01000","- "..table.concat(wanted,",").." - - -")
mine=nil
wanted[4],wanted[15],wanted[23],wanted[24]=5000,5000,1,1
local lit = table.concat(wanted,",")
batch(nil,lit)
assert(line=="brapply: guid1 - "..lit.." - - -",line)
assert(cars[1].owner.bCabLight and cars[4].owner.bCabLight)
assert(controls[4].pos==.5 and controls[15].pos==.5)
writes={}
batch(nil,lit)
assert(#writes==0)
wanted[23]=0
batch(nil,table.concat(wanted,","))
assert(not cars[1].owner.bCabLight and cars[4].owner.bCabLight and #writes==2)
wanted[24]=2
batch(nil,table.concat(wanted,","))
assert(line=="brapply: guid1 - - - - -" and #writes==2)
io.write("PASS\n")
