-- people.lua against a pretend engine. lua test_people.lua <folder for the two files>
local run = (arg[1] or ".") .. "/"
local now, lines, actors, loads = 0, {}, {}, {}
local ORIGIN = { X = 1000000, Y = -200000, Z = 0 }
local function near(a, b, e) assert(math.abs(a - b) <= (e or .2), a .. " ~= " .. b) end
local function text(s) return { ToString = function() return s end } end
FName = text
local assets, dead_path = {}, nil
local function thing(name, more)
    local o = more or {}
    o.ok = true
    o.IsValid = o.IsValid or function(self) return self.ok end
    o.GetFullName = function() return name end
    return o
end
local head, hair = "/Game/Core/Characters/Male/Heads/Meshes_V3/CH_M_White02.CH_M_White02",
    "CharacterHair'/Game/Core/Characters/Male/Hair/DataAssets/Male_Hair_LowPonytail.Male_Hair_LowPonytail'"

-- the train: a view hanging in a model actor
local ID = ("A1B2"):rep(8)
local rvm = thing("RVM_TTC_BR146_C x")
rvm.RailVehiclePhysicsComponent = thing("comp")
local root = thing("root", { at = { X = 5000, Y = 700, Z = 100 }, turn = { Pitch = 2, Yaw = 170, Roll = 0 } })
root.K2_GetComponentLocation = function(self) return self.at end
root.K2_GetComponentRotation = function(self) return self.turn end
root.GetAttachParent = function() return thing("ModelChild", { GetOwner = function() return rvm end }) end
local rvv = thing("RVV x", { RootComponent = root })
rvm.GetViewActor = function() return rvv end

local function world_of(a)
    if not a.parent then return a.at end
    local r = a.parent.turn
    local p, y = math.rad(r.Pitch), math.rad(r.Yaw)
    local v = a.rel -- roll is 0 here
    return { X = a.parent.at.X + v.X * math.cos(p) * math.cos(y) - v.Y * math.sin(y) - v.Z * math.sin(p) * math.cos(y),
             Y = a.parent.at.Y + v.X * math.cos(p) * math.sin(y) + v.Y * math.cos(y) - v.Z * math.sin(p) * math.sin(y),
             Z = a.parent.at.Z + v.X * math.sin(p) + v.Z * math.cos(p) }
end
local plates, pictures, no_picture = {}, 0, false
local function plate_actor(at)
    local a = thing("plate", { at = at, hidden = false, turns = 0 })
    a.StaticMeshComponent = { SetMobility = function(self, m) self.mobility = m end,
        SetStaticMesh = function(self, m) assert(self.mobility == 2 and m.path:find("Plane")) self.mesh = m end,
        SetCastShadow = function(self, on) self.shadow = on end, SetTranslucentSortPriority = function() end,
        SetAbsolute = function(self, l, r, s) assert(not l and r and s and a.leader) self.absolute = true end,
        CreateDynamicMaterialInstance = function(self, i, m)
            assert(i == 0 and m.path:find("Widget3DPassThrough_Translucent"))
            self.material = thing("mid", { SetTextureParameterValue = function(m2, n, t) assert(n:ToString() == "SlateUI") m2.picture = t end,
                SetScalarParameterValue = function() end, SetVectorParameterValue = function(_, n, c) assert(n:ToString() == "TintColorAndOpacity" and c.A == 1) end })
            return self.material
        end }
    a.SetActorEnableCollision = function(self, on) self.collides = on end
    a.K2_AttachToActor = function(self, to) assert(to.ok) self.leader = to end
    a.K2_SetActorRelativeLocation = function(self, v) assert(self.leader) self.rel = v end
    a.K2_SetActorRotation = function(self, r) assert(self.StaticMeshComponent.absolute and r.Roll == 90) self.yaw, self.turns = r.Yaw, self.turns + 1 end
    a.SetActorScale3D = function(self, v) self.scale = v end
    a.SetActorHiddenInGame = function(self, h) self.hidden = h end
    a.K2_DestroyActor = function(self) assert(self.ok, "destroyed twice") self.ok = false end
    plates[#plates + 1] = a
    return a
end
local function named() local c = 0 for _, a in ipairs(plates) do if a.ok then c = c + 1 end end return c, plates[#plates] end
local eye = { X = 100, Y = 200, Z = 250 }
local function spawn(_, class, at)
    if class.name == "StaticMeshActor" then return plate_actor(at) end
    assert(class.name == "SkeletalMeshActor")
    local a = thing("figure", { at = at, hidden = false })
    a.SkeletalMeshComponent = { plays = 0,
        SetSkeletalMesh = function(self, m) self.mesh = m end,
        PlayAnimation = function(self, x, loop) assert(loop) self.anim, self.rate, self.plays = x.path:match("[^.]+$"), 1, self.plays + 1 end,
        SetPlayRate = function(self, r) self.rate = r end }
    a.SetActorEnableCollision = function(self, on) self.collides = on end
    a.K2_AttachToActor = function(self, to) self.leader = to end
    a.K2_AttachToComponent = function(self, to) assert(to.ok) self.parent = to end
    a.K2_DetachFromActor = function(self) self.parent = nil end
    a.K2_SetActorLocationAndRotation = function(self, v, r) assert(not self.parent) self.at, self.yaw = v, r.Yaw end
    a.K2_SetActorRelativeLocation = function(self, v) assert(self.parent) self.rel = v end
    a.K2_SetActorRelativeRotation = function(self, r) self.yaw = r.Yaw end
    a.K2_GetActorLocation = world_of
    a.SetActorHiddenInGame = function(self, h) self.hidden = h end
    a.K2_DestroyActor = function(self) assert(self.ok, "destroyed twice") self.ok = false end
    actors[#actors + 1] = a
    return a
end

local pawn = thing("pawn", { at = { X = 100, Y = 200, Z = 185 }, yaw = 56 })
pawn.K2_GetActorLocation = function(self) return self.at end
pawn.K2_GetActorRotation = function(self) return { Yaw = self.yaw } end
pawn.CapsuleComponent = { GetScaledCapsuleHalfHeight = function() return 85 end }
pawn.GetAttachedSeatComponent = function(self) return self.seat end
pawn.GetMovementBaseActor = function(self) return self.base end
pawn.IsMaleCharacter = function() return true end
local station = thing("station", { RootComponent = thing("r", { GetAttachParent = function() end }) })
pawn.base = station
local function controller(name)
    return thing(name, { GetDriverPawn = function() return pawn end, GetWorld = function() return { SpawnActor = spawn } end,
        PlayerCameraManager = { GetCameraLocation = function() return eye end } })
end
local pc = controller("PC_1")
FindFirstOf = function() return pc end
StaticFindObject = function(path)
    if path:find("SkeletalMeshActor") then return thing("class", { name = "SkeletalMeshActor" }) end
    if path:find("StaticMeshActor") then return thing("class", { name = "StaticMeshActor" }) end
    if path:find("KismetRenderingLibrary") then
        return { ImportFileAsTexture2D = function(_, _, file)
            pictures = pictures + 1
            if no_picture then return end
            return thing("picture", { file = file, Blueprint_GetSizeX = function() return 440 end, Blueprint_GetSizeY = function() return 88 end })
        end }
    end
    if path:find("GameplayStatics") then return { GetWorldOriginLocation = function() return ORIGIN end } end
    if path:find("PlayerProfile") then
        return { GetActivePlayerProfile = function() return { AvatarInfo = { bIsMaleCharacter = true, HairModel = text(hair),
            CharacterBase = { Head = { AssetPathName = text(head) } } } } end }
    end
    if path:find("KismetSystemLibrary") then
        return { MakeSoftObjectPath = function(_, p) return p end, Conv_SoftObjPathToSoftObjRef = function(_, p) return p end,
            Conv_SoftObjectReferenceToString = function(_, p) return text(p) end,
            LoadAsset_Blocking = function(_, p)
                loads[#loads + 1] = p
                if dead_path and p:find(dead_path, 1, true) then return end
                assets[p] = thing(p, { path = p, HairMesh = { AssetPathName = text("/Game/Core/Characters/Male/Hair/Meshes_V2/M.M") } })
                return assets[p]
            end }
    end
    return assets[path]
end

local lookups = 0
local people = assert(loadfile("people.lua"))()({ run = run, log = function(s) lines[#lines + 1] = s end,
    valid = function(o) return o ~= nil and o ~= false and o.IsValid ~= nil and o:IsValid() end,
    vehicle_guid = function() return ID end,
    lookup = function(id) lookups = lookups + 1 assert(id == ID, "no vehicle") return { owner = rvm, comp = {} } end })

local function put(name, s) local f = assert(io.open(run .. name, "w")) f:write(s) f:close() end
local function mine()
    local f = io.open(run .. "people-me.txt") if not f then return end
    local w = {} for x in f:read("a"):gmatch("%S+") do w[#w + 1] = x end f:close() return w
end
local beat, n = 100, 0
local function send(rows) beat = beat + 1 put("people.txt", beat .. "\n" .. (rows or "") .. "end\n") end
local tag = "-"
local function row(who, frame, x, y, z, yaw, pose, look) n = n + 1
    return string.format("%s %d %s %.1f %.1f %.1f %.1f %d %s " .. tag .. "\n", who, n, frame, x, y, z, yaw, pose, look or "0 CH_M_White02 Male_Hair_LowPonytail") end
local function steps(seconds, each)
    local stop = now + seconds
    local tenth = now
    while now < stop do
        if each and now >= tenth then tenth = tenth + .1 each() end
        people.step(now) now = now + .0125
    end
end
local function living() local c = 0 for _, a in ipairs(actors) do if a.ok then c = c + 1 end end return c end

-- a file left from another day shows nobody and tells nothing
os.remove(run .. "people-me.txt")
put("people.txt", "99\n" .. row(1, "-", 0, 0, 0, 0, 0) .. "end\n")
steps(1)
assert(#actors == 0 and not mine())

-- on the ground: three parts, feet on the spot, looking the right way
local X, Y = ORIGIN.X + 380, ORIGIN.Y + 550
steps(.5, function() send(row(1, "-", X, Y, 66, 56, 0)) end)
assert(living() == 3)
local body = actors[1]
near(body.at.X, 380) near(body.at.Y, 550) near(body.at.Z, 66) near(body.yaw, 56 - 90)
assert(actors[2].leader == body and actors[3].leader == body and body.collides == false)
assert(body.SkeletalMeshComponent.anim == "CH_M_Stand1_Idle1" and actors[2].SkeletalMeshComponent.mesh.path:find("CH_M_White02"))
assert(body.SkeletalMeshComponent.plays == 1)
-- and what is told about me: ground, feet, look
local w = mine()
assert(#w == 15 and w[2] == "-" and w[15] == "end" and w[11] == "0" and w[13] == "CH_M_White02" and w[14] == "Male_Hair_LowPonytail")
assert(people.onboard() == nil)
near(tonumber(w[7]), ORIGIN.X + 100) near(tonumber(w[9]), 100) near(tonumber(w[10]), 56)

-- walking: moves smoothly, all parts walk at the pace, stops again
local last, most = nil, 0
local stop = now + 2
local tenth = now
while now < stop do
    if now >= tenth then tenth = tenth + .1 X = X + 15 send(row(1, "-", X, Y, 66, 0, 0)) end
    people.step(now) now = now + .0125
    if last then most = math.max(most, math.abs(body.at.X - last)) end
    last = body.at.X
end
assert(most < 6, "jerks " .. most)
near(body.at.X + ORIGIN.X, X, 25)
for i = 1, 3 do
    assert(actors[i].SkeletalMeshComponent.anim == "CH_M_Walk_Loop") near(actors[i].SkeletalMeshComponent.rate, 1.5 / 1.35, .15)
end
-- the world's origin moves while walking
ORIGIN = { X = 1010000, Y = -200000, Z = 0 }
steps(.6, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
near(body.at.X + ORIGIN.X, X, .5)
steps(.6, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
assert(body.SkeletalMeshComponent.anim == "CH_M_Stand1_Idle1" and body.SkeletalMeshComponent.rate == 1 and living() == 3)

-- into the driver's seat: hangs on the train and rides with it without any news
steps(.3, function() send(row(1, ID, 738, 60, 185, 0, 1)) end)
assert(body.parent == root and body.SkeletalMeshComponent.anim == "CH_M_CarSit1_Idle2" and lookups == 1)
local a = world_of(body)
root.at = { X = 9000, Y = 700, Z = 120 }
near(world_of(body).X - a.X, 4000)
-- the place told in the train is the place shown in it, uphill too
local back = people.inside(world_of(body), root.at, root.turn)
near(back.X, 738) near(back.Y, 60) near(back.Z, 185)

-- the train is out of sight, then drawn anew
rvv.ok, root.ok = false, false
steps(.5, function() send(row(1, ID, 738, 60, 185, 0, 1)) end)
assert(body.hidden)
local root2 = setmetatable({ ok = true }, { __index = root })
rvv.ok, rvv.RootComponent = true, root2
steps(1.6, function() send(row(1, ID, 738, 60, 185, 0, 1)) end)
assert(body.parent == root2 and not body.hidden and living() == 3)

-- back on the ground
steps(.3, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
assert(not body.parent) near(body.at.X + ORIGIN.X, X)
-- standing inside me: hidden, one step aside: seen
steps(.3, function() send(row(1, "-", ORIGIN.X + 110, ORIGIN.Y + 200, 100, 0, 0)) end)
assert(body.hidden)
steps(.5, function() send(row(1, "-", ORIGIN.X + 190, ORIGIN.Y + 200, 100, 0, 0)) end)
assert(not body.hidden)

-- me in the train: told relative to it; sitting: from the seat
pawn.base, pawn.at, pawn.yaw = rvv, { X = 9000 - 700, Y = 700, Z = 300 }, 80
steps(.2, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
w = mine()
local want = people.inside({ X = 8300, Y = 700, Z = 215 }, root2.at, root2.turn)
assert(w[2] == ID) near(tonumber(w[3]), want.X) near(tonumber(w[4]), want.Y) near(tonumber(w[5]), want.Z) near(tonumber(w[6]), -90)
assert(people.onboard() == ID)
pawn.seat = thing("seat", { GetOwner = function() return rvv end, GetFName = function() return text("Driver_F (Seat)") end,
    K2_GetComponentLocation = function() return { X = 8300, Y = 650, Z = 330 } end, K2_GetComponentRotation = function() return { Yaw = 170 } end })
pawn.RootComponent = thing("capsule", { GetAttachParent = function(self) return self.cab end })
steps(.2, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
w = mine()
assert(w[11] == "1") near(tonumber(w[6]), 0) near(tonumber(w[9]), 292)

-- under way the seats lose the train and give their place in the cab as the world's (seen in the game, rear cab)
local function under_way(cab_yaw, x, y)
    local cab = thing("Cab", { K2_GetComponentLocation = function() return root2.at end,
        K2_GetComponentRotation = function() return { Pitch = 0, Yaw = root2.turn.Yaw + cab_yaw, Roll = 0 } end })
    local a = math.rad(root2.turn.Yaw)
    pawn.RootComponent.cab = cab
    pawn.at = { X = root2.at.X + (x - 3) * math.cos(a) - y * math.sin(a), Y = root2.at.Y + (x - 3) * math.sin(a) + y * math.cos(a), Z = root2.at.Z + 182 }
    pawn.seat.RelativeLocation, pawn.seat.RelativeRotation = { X = 738, Y = 60, Z = 223 }, { Pitch = 0, Yaw = 0, Roll = 0 }
    pawn.seat.K2_GetComponentLocation = function() return { X = 738, Y = 60, Z = 223 } end
    pawn.seat.K2_GetComponentRotation = function() return { Yaw = 0 } end
    steps(.2, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
    return mine()
end
local flat_turn = root2.turn
root2.turn = { Pitch = 0, Yaw = flat_turn.Yaw, Roll = 0 }
for _, case in ipairs({ { 0, 738, 60 }, { 180, -738, -60 } }) do
    w = under_way(table.unpack(case))
    assert(w[2] == ID and w[11] == "1")
    near(tonumber(w[3]), case[2], .2) near(tonumber(w[4]), case[3], .2) near(tonumber(w[5]), 185, .2)
    near(math.abs(tonumber(w[6])), case[1], .2)
end
-- not even the cab helps: beside the player, never far away
pawn.seat.RelativeLocation = { X = 9000, Y = 0, Z = 0 }
steps(.2, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
w = mine()
near(tonumber(w[3]), -741, .5) near(tonumber(w[4]), -60, .5) near(tonumber(w[5]), 185, .5)
root2.turn, pawn.at = flat_turn, { X = 9000 - 700, Y = 700, Z = 300 }

-- two people, one with an unknown head: a common one instead, and only one try
dead_path = "CH_M_Nobody"
local before = #loads
steps(.5, function() send(row(1, "-", X, Y, 66, 0, 0) .. row(2, "-", X + 300, Y, 66, 0, 0, "0 CH_M_Nobody -")) end)
assert(living() == 6)
local tries = 0
for i = before + 1, #loads do if loads[i]:find("Nobody") then tries = tries + 1 end end
assert(tries == 1 and actors[5].SkeletalMeshComponent.mesh.path:find("CH_M_White01"))
-- the second one leaves
steps(3, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
assert(living() == 3 and body.ok)

-- a half written file changes nothing
put("people.txt", "5000\n1 77 - 1.0 2.")
steps(.3)
assert(living() == 3)

-- another level: old figures are not touched, new ones are made
for _, x in ipairs(actors) do x.ok = false end
pc.ok = false
pc = controller("PC_2")
steps(.5, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
assert(living() == 3)

-- the engine refuses: said once, tried again later, and the caller never sees an error
local count = #lines
local real = pc.GetWorld
pc.GetWorld = function() error("no world") end
people.clear()
steps(5, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
local told = 0
for i = count + 1, #lines do if lines[i]:find("not shown") then told = told + 1 end end
assert(told == 1 and living() == 0)
pc.GetWorld = real
steps(12, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
assert(living() == 3)
people.report()

-- a name over the head: one picture, turned to the eye, bigger from afar, never a reason to lose the figure
assert(#plates == 0)
tag = "ab12"
ORIGIN = { X = 1010000, Y = -200000, Z = 0 }
eye = { X = X - ORIGIN.X, Y = Y - ORIGIN.Y - 500, Z = 230 } -- five metres to the "south" of the figure
steps(.5, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
local count_named, sign = named()
assert(count_named == 1 and pictures == 1 and sign.StaticMeshComponent.material.picture.file:find("names/ab12.png", 1, true))
assert(sign.collides == false and sign.StaticMeshComponent.shadow == false and sign.leader.ok and sign.rel.Z > 190)
near(sign.yaw, -180, .5) near(sign.scale.X / sign.scale.Y, 5) near(sign.scale.Y, .13, .001)
local turned = sign.turns
steps(.5, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
assert(sign.turns == turned)                                     -- nothing moved: no work
eye = { X = X - ORIGIN.X + 2000, Y = Y - ORIGIN.Y, Z = 230 }       -- twenty metres to the "east"
steps(.2, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
near(sign.yaw, -90, .5) near(sign.scale.Y, .34, .02)
-- sitting: lower and small
steps(.3, function() send(row(1, ID, 738, 60, 185, 0, 1)) end)
assert(sign.rel.Z < 160 and sign.scale.Y < .13 and named() == 1)
-- hidden and shown with the figure
steps(.3, function() send(row(1, "-", ORIGIN.X + 8300, ORIGIN.Y + 700, 215, 0, 0)) end)
steps(.3, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
assert(sign.hidden == false)
rvv.ok, root2.ok = false, false
steps(.3, function() send(row(1, ID, 738, 60, 185, 0, 1)) end)
assert(sign.hidden and sign.ok)
rvv.ok, root2.ok = true, true
steps(1.6, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
assert(not sign.hidden)
-- another name: another plate instead of the first
tag = "cd34"
steps(.3, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
assert(named() == 1 and not sign.ok and pictures == 2)
-- a picture that cannot be read: said once, tried once, the figure stays
no_picture, tag = true, "ef56"
count = #lines
steps(2, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
assert(named() == 0 and living() == 3 and pictures == 3 and #lines == count + 1 and lines[#lines]:find("name not shown"))
no_picture, tag = false, "cd34"
steps(.3, function() send(row(1, "-", X, Y, 66, 0, 0)) end)
assert(named() == 1)
people.report()
assert(lines[#lines - 1]:find("name=0.34"))

-- the link is closed: nobody stays behind, and nothing more is told about me
steps(4)
assert(living() == 0 and named() == 0)
os.remove(run .. "people-me.txt")
steps(2)
assert(not mine())
print("PASS")
