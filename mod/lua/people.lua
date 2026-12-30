-- The other players as people. Two small files in run\, so the command mailbox stays free for the trains:
--   people.txt     written by the bridge ten times a second: a beat, one line per person, "end"
--   people-me.txt  written here ten times a second: where this player stands or sits
-- While the beat does not change the bridge is gone: nothing is written and nobody is shown.
--
-- A figure is three plain mesh actors (body, head, hair) without collision or any logic of the game.
-- On the ground it is placed in far coordinates. In a train it hangs on the root of the vehicle's
-- view, so it rides with the copy whatever the delay. Positions in a train are relative to that root.
--
-- Only engine functions here. The game's own maker of avatars (TS2PlayerProfileAvatar) crashes it
-- outside the profile menu.
--
-- The name hangs over the head as a picture (run\names\*.png, drawn by the bridge) and turns to the viewer.
local PEOPLE = "/Game/Core/Characters/"
local SEAT = 38       -- cm from the origin of a sitting pose up to the seat
local STALE = 2.5     -- s without a new beat, or without news of one person
local WALK, STOP = 0.3, 0.12  -- m/s: start and stop walking
local STRIDE = 1.35   -- m/s at which the walk is played at its own speed
local JUMP = 500      -- cm: farther than this in one step is not walking
local HEAD = { [0] = 194, [1] = 132 }  -- cm from the feet to the lower edge of the name, standing and sitting
local GLOW = 3        -- white on the picture against a sunlit wall; more than that shines at night
local TOO_NEAR = 40   -- cm: somebody standing inside me would only block the view

local LOOKS = {
    [0] = { kind = "Male", body = "NPC/C2020/Male/Meshes_V2/CH_M_SmartCasual_01", head = "CH_M_White01",
            hair = "Male_Hair_ShortSideSwept", idle = "Stand/CH_M_Stand1_Idle1", walk = "Locomotion/CH_M_Walk_Loop",
            sit = "Carriage/CH_M_CarSit1_Idle2" },
    [1] = { kind = "Female", body = "NPC/C2020/Female/Meshes_V2/CH_F_SmartCasual_01", head = "CH_F_White01",
            hair = "Female_Hair_ShortSideSwept", idle = "Stand/CH_F_Stand1_Idle1", walk = "Locomotion/CH_F_Walk_Loop",
            sit = "Carriage/CH_F_CarSit1_Idle2" },
}

-- Unreal's rotation matrix: the three axes of something turned by r.
local function axes(r)
    local p, y, l = math.rad(r.Pitch), math.rad(r.Yaw), math.rad(r.Roll)
    local sp, cp, sy, cy, sr, cr = math.sin(p), math.cos(p), math.sin(y), math.cos(y), math.sin(l), math.cos(l)
    return { cp * cy, cp * sy, sp },
           { sr * sp * cy - cr * sy, sr * sp * sy + cr * cy, -sr * cp },
           { -(cr * sp * cy + sr * sy), cy * sr - cr * sp * sy, cr * cp }
end
local function inside(at, root, turn)
    local d = { at.X - root.X, at.Y - root.Y, at.Z - root.Z }
    local out = {}
    for i, a in ipairs({ axes(turn) }) do out[i] = d[1] * a[1] + d[2] * a[2] + d[3] * a[3] end
    return { X = out[1], Y = out[2], Z = out[3] }
end
local function angle(a) return (a + 180) % 360 - 180 end
-- How tall the name is, in metres: a bit bigger far away. In a cab it has to fit under the roof.
local function tall(metres, pose, wide)
    if pose == 1 then return math.min(.1, .65 / wide) end
    return math.max(.13, math.min(metres * .017, .5))
end

return function(api)
    local log, valid, run = api.log, api.valid, api.run
    local shown, bad, said = {}, {}, {}
    local beat, alive, active, next_look, blocked, number = nil, -math.huge, false, 0, 0, 0
    local pc, pc_name, look, look_at, me, views = nil, nil, nil, -math.huge, nil, {}

    local function note(key, text)
        if said[key] ~= text then said[key] = text log("people: " .. text) end
    end
    local function library(name) return StaticFindObject("/Script/Engine.Default__" .. name) end

    -- The mod loader's LoadAsset does not know these files; the engine loads them by path.
    local function asset(path)
        path = path .. "." .. path:match("[^/]+$")
        local found = StaticFindObject(path)
        if not valid(found) then
            local k = library("KismetSystemLibrary")
            local ref = k:Conv_SoftObjPathToSoftObjRef(k:MakeSoftObjectPath(path))
            assert(k:Conv_SoftObjectReferenceToString(ref):ToString() == path, "path lost: " .. path)
            found = k:LoadAsset_Blocking(ref)
        end
        assert(valid(found), "no " .. path)
        return found
    end

    ---------------------------------------------------------------- this player
    local function controller(now)
        if valid(pc) and pc:GetFullName() == pc_name then return pc end
        -- Another level: its figures are gone with it and must not be touched.
        pc, pc_name, look, shown, views = nil, nil, nil, {}, {}
        local found = FindFirstOf("TS2PrototypePlayerController")
        if not valid(found) then blocked = now + 1 return end
        pc, pc_name = found, found:GetFullName()
        return pc
    end

    local function part(path, folder)
        local where, name = tostring(path):match("(/Game/Core/Characters/%a+/[%w_/]+/)([%w_]+)%.")
        return where and #name <= 48 and where:find(folder, 1, true) and name or "-"
    end
    local function my_look(pawn, now)
        if not look or now - look_at > 5 then
            look_at = now
            local lib = StaticFindObject("/Script/TS2Prototype.Default__PlayerProfileFunctionLibrary")
            local ok, text = pcall(function()
                local a = lib:GetActivePlayerProfile(pc).AvatarInfo
                return string.format("%d %s %s", a.bIsMaleCharacter and 0 or 1,
                    part(a.CharacterBase.Head.AssetPathName:ToString(), "/Heads/Meshes_V3/"),
                    part(a.HairModel:ToString(), "/Hair/DataAssets/"))
            end)
            look = ok and text or (pawn:IsMaleCharacter() and "0 - -" or "1 - -")
        end
        return look
    end

    -- The vehicle whose view this actor is: its id and the root everything in it hangs on.
    local function vehicle_under(view)
        if not valid(view) then return end
        local root = view.RootComponent
        local parent = valid(root) and root:GetAttachParent()
        local owner = valid(parent) and parent:GetOwner()
        if not valid(owner) or not owner:GetFullName():find("RVM_", 1, true) then return end
        local id = api.vehicle_guid(owner.RailVehiclePhysicsComponent, owner)
        if #id == 32 then return id, root end
    end

    -- Where the seat is and which way it looks. Once the train moves, the game may stop carrying the seats
    -- along: they lose their parent and give their place in the cab as if it were in the world. The player
    -- hangs on the cab itself, so the seat is looked for there first, and never far from the player.
    local function seat_place(seat, pawn)
        local here = pawn:K2_GetActorLocation()
        local function near(p) return (p.X - here.X) ^ 2 + (p.Y - here.Y) ^ 2 + (p.Z - here.Z) ^ 2 < 120 ^ 2 end
        local cab = pawn.RootComponent:GetAttachParent()
        local turn = valid(cab) and cab:K2_GetComponentRotation()
        if turn then
            local o, l, p = cab:K2_GetComponentLocation(), seat.RelativeLocation, {}
            local a, b, c = axes(turn)
            for i, k in ipairs({ "X", "Y", "Z" }) do p[k] = o[k] + l.X * a[i] + l.Y * b[i] + l.Z * c[i] end
            if near(p) then return p, turn.Yaw + seat.RelativeRotation.Yaw end
        end
        local p = seat:K2_GetComponentLocation()
        if near(p) then return p, seat:K2_GetComponentRotation().Yaw end
        return { X = here.X, Y = here.Y, Z = here.Z + 41 }, turn and turn.Yaw or pawn:K2_GetActorRotation().Yaw
    end

    local function origin()
        local o = library("GameplayStatics"):GetWorldOriginLocation(pc)
        return o.X, o.Y, o.Z
    end

    local function tell(now)
        local pawn = pc:GetDriverPawn()
        if not valid(pawn) then me = nil return end
        local at, yaw, pose, view = pawn:K2_GetActorLocation(), pawn:K2_GetActorRotation().Yaw, 0, nil
        at = { X = at.X, Y = at.Y, Z = at.Z - pawn.CapsuleComponent:GetScaledCapsuleHalfHeight() }
        local seat = pawn:GetAttachedSeatComponent()
        if valid(seat) then
            view = seat:GetOwner()
            local name = seat:GetFName():ToString()
            if not (name:find("Shunt") or name:find("Stand") or name:find("Step") or name:find("Ladder")) then
                local s, facing = seat_place(seat, pawn)
                at, yaw, pose = { X = s.X, Y = s.Y, Z = s.Z - SEAT }, facing, 1
            end
        else
            view = pawn:GetMovementBaseActor(pawn)
        end
        local id, root = vehicle_under(view)
        local ox, oy, oz = origin()
        me = { frame = id or "-", x = at.X + ox, y = at.Y + oy, z = at.Z + oz, yaw = angle(yaw) }
        local r = { X = 0, Y = 0, Z = 0 }
        local ryaw = 0
        if id then
            local turn = root:K2_GetComponentRotation()
            r, ryaw = inside(at, root:K2_GetComponentLocation(), turn), angle(yaw - turn.Yaw)
            me.x, me.y, me.z = r.X, r.Y, r.Z
        end
        number = (number + 1) % 4294967296
        local f = io.open(run .. "people-me.txt", "w")
        if not f then return end
        f:write(string.format("%d %s %.1f %.1f %.1f %.1f %.1f %.1f %.1f %.1f %d %s end\n", number, id or "-",
            r.X, r.Y, r.Z, ryaw, at.X + ox, at.Y + oy, at.Z + oz, angle(yaw), pose, my_look(pawn, now)))
        f:close()
    end

    ---------------------------------------------------------------- the others
    local function unname(p)
        local a = p.plate and p.plate.actor
        p.plate = nil
        if valid(a) then pcall(function() a:K2_DestroyActor() end) end
    end

    local function drop(who, why)
        local p = shown[who]
        shown[who] = nil
        if p then
            for _, a in ipairs(p.parts or {}) do if valid(a) then pcall(function() a:K2_DestroyActor() end) end end
            unname(p)
            if p.parts then log("people: " .. who .. " gone (" .. why .. ")") end
        end
    end

    local function build(p)
        local d = LOOKS[p.gender]
        local names = { head = p.head ~= "-" and p.head or d.head, hair = p.hair ~= "-" and p.hair or d.hair }
        local function mesh_of(kind)
            local folder = kind == "head" and "/Heads/Meshes_V3/" or "/Hair/DataAssets/"
            for _, name in ipairs({ names[kind], d[kind] }) do
                local path = PEOPLE .. d.kind .. folder .. name
                if not bad[path] then
                    local ok, found = pcall(function()
                        local a = asset(path)
                        if kind == "head" then return a end
                        local m = a.HairMesh.AssetPathName:ToString()
                        return m ~= "None" and asset(m:match("^[^.]+")) or false
                    end)
                    if ok then return found end
                    bad[path] = true
                    log("people: part skipped (" .. tostring(found) .. ")")
                end
            end
        end
        local meshes = { asset(PEOPLE .. d.body), mesh_of("head"), mesh_of("hair") }
        local class = StaticFindObject("/Script/Engine.SkeletalMeshActor")
        p.parts, p.state, p.fixed = {}, nil, nil
        for i = 1, 3 do
            if meshes[i] then
                local a = pc:GetWorld():SpawnActor(class, { X = 0, Y = 0, Z = -100000 }, { Pitch = 0, Yaw = 0, Roll = 0 })
                assert(valid(a), "no figure")
                p.parts[#p.parts + 1] = a
                a:SetActorEnableCollision(false)
                a.SkeletalMeshComponent:SetSkeletalMesh(meshes[i], true)
                if i > 1 then a:K2_AttachToActor(p.parts[1], FName("None"), 2, 2, 2, false) end
            end
        end
    end

    -- Every part plays the pose itself: hair has bones the body lacks, and led by the body they stay behind.
    local function play(p, state, rate)
        if p.state ~= state then
            local d = LOOKS[p.gender]
            local anim = asset(PEOPLE .. d.kind .. "/Anims/" .. d[state])
            for _, a in ipairs(p.parts) do a.SkeletalMeshComponent:PlayAnimation(anim, true) end
            p.state, p.rate = state, 1
        end
        if math.abs(rate - p.rate) > .1 or (rate == 1 and p.rate ~= 1) then
            for _, a in ipairs(p.parts) do a.SkeletalMeshComponent:SetPlayRate(rate) end
            p.rate = rate
        end
    end

    -- The engine's flat square with the name on it. Its material is the one the engine shows interface with.
    local function name_plate(p)
        local k = "Widget3DPassThrough_Translucent"
        local material = asset("/Engine/EngineMaterials/" .. k)
        local square = asset("/Engine/BasicShapes/Plane")
        local picture = library("KismetRenderingLibrary"):ImportFileAsTexture2D(pc, run .. "names/" .. p.tag .. ".png")
        assert(valid(picture), "no picture " .. p.tag)
        local wide = picture:Blueprint_GetSizeX() / picture:Blueprint_GetSizeY()
        local a = pc:GetWorld():SpawnActor(StaticFindObject("/Script/Engine.StaticMeshActor"),
            { X = 0, Y = 0, Z = -100000 }, { Pitch = 0, Yaw = 0, Roll = 0 })
        assert(valid(a), "no name plate")
        p.plate = { actor = a, wide = wide }
        a:SetActorEnableCollision(false)
        local c = a.StaticMeshComponent
        c:SetMobility(2)
        c:SetStaticMesh(square)
        c:SetCastShadow(false)
        local m = c:CreateDynamicMaterialInstance(0, material, FName("None"))
        assert(valid(m), "no material")
        m:SetTextureParameterValue(FName("SlateUI"), picture)
        m:SetScalarParameterValue(FName("OpacityFromTexture"), 1)
        m:SetVectorParameterValue(FName("TintColorAndOpacity"), { R = GLOW, G = GLOW, B = GLOW, A = 1 })
        c:SetTranslucentSortPriority(10)
        a:K2_AttachToActor(p.parts[1], FName("None"), 2, 2, 2, false)
        c:SetAbsolute(false, true, true)  -- goes with the figure, turns and grows by itself
    end

    local function show_name(p, now)
        if p.plate and (p.plate.tag or p.tag) ~= p.tag then unname(p) end
        if p.tag == "-" or bad[p.tag] then return end
        if not p.plate or not valid(p.plate.actor) then
            p.plate = nil
            local ok, why = pcall(name_plate, p)
            if not ok then
                unname(p)
                bad[p.tag] = true
                return log("people: name not shown: " .. tostring(why))
            end
            p.plate.tag = p.tag
        end
        local n, a = p.plate, p.plate.actor
        if n.pose ~= p.pose then n.pose, n.size = p.pose, nil end
        if n.hidden ~= p.hidden then a:SetActorHiddenInGame(p.hidden) n.hidden = p.hidden end
        if p.hidden then return end
        local eye, at = pc.PlayerCameraManager:GetCameraLocation(), p.parts[1]:K2_GetActorLocation()
        local dx, dy, dz = eye.X - at.X, eye.Y - at.Y, eye.Z - at.Z - HEAD[p.pose]
        local size = tall(math.sqrt(dx * dx + dy * dy + dz * dz) / 100, p.pose, n.wide)
        if not n.size or math.abs(size / n.size - 1) > .03 then
            a:SetActorScale3D({ X = size * n.wide, Y = size, Z = 1 })
            a:K2_SetActorRelativeLocation({ X = 0, Y = 0, Z = HEAD[p.pose] + size * 50 }, false, {}, true)
            n.size = size
        end
        local yaw = math.deg(math.atan(dy, dx)) - 90
        if not n.yaw or math.abs(angle(yaw - n.yaw)) > .4 then
            a:K2_SetActorRotation({ Pitch = 0, Yaw = angle(yaw), Roll = 90 }, true)
            n.yaw = yaw
        end
    end

    local function view_root(id, now)
        local v = views[id]
        if v and valid(v.root) then return v.root end
        if v and now < v.again then return end
        views[id] = { again = now + 1 }
        local ok, vehicle = pcall(api.lookup, id)
        if not ok then return end
        local view = vehicle.owner:GetViewActor()  -- not loaded while the train is far away
        local root = valid(view) and view.RootComponent
        if valid(root) then views[id].root = root return root end
    end

    -- p.at: where it is drawn; p.from, p.to: this step. All in the terms of p.frame.
    local function arrive(who, row, now)
        local p = shown[who]
        if p and (p.gender ~= row.gender or p.head ~= row.head or p.hair ~= row.hair) then
            drop(who, "other look")
            p = nil
        end
        if not p then
            p = { gender = row.gender, head = row.head, hair = row.hair, speed = 0 }
            shown[who] = p
        end
        p.tag = row.tag
        if p.n == row.n then return end
        local steps = p.n and row.n > p.n and math.min(row.n - p.n, 10) or 1
        p.heard = now
        local far = not p.at or p.frame ~= row.frame or p.pose ~= row.pose
        if not far then
            local dx, dy, dz = row.x - p.to.x, row.y - p.to.y, row.z - p.to.z
            local d = math.sqrt(dx * dx + dy * dy + dz * dz)
            far = d > JUMP
            p.speed = p.speed + ((far and 0 or d / 100 / (steps * .1)) - p.speed) * .5
        end
        p.frame, p.pose, p.n = row.frame, row.pose, row.n
        p.to = { x = row.x, y = row.y, z = row.z, yaw = row.yaw }
        if far then p.at, p.speed = { x = row.x, y = row.y, z = row.z, yaw = row.yaw }, 0 end
        p.from, p.since, p.span = { x = p.at.x, y = p.at.y, z = p.at.z, yaw = p.at.yaw }, now, math.min(steps * .1, .3) + .02
        p.moving = true
    end

    local function read(now)
        local f = io.open(run .. "people.txt", "r")
        local text = f and f:read("a")
        if f then f:close() end
        local b, rows = (text or ""):match("^(%d+)\r?\n(.-)end\r?\n$")
        if b and b ~= beat then
            if beat then alive = now end  -- the first one may be left over from another day
            beat = b
        end
        if now - alive > STALE then return false end
        local rest = {}
        for line in (rows or ""):gmatch("[^\r\n]+") do
            local who, n, frame, x, y, z, yaw, pose, gender, head, hair, tag = line:match(
                "^(%d+) (%d+) (%S+) (%S+) (%S+) (%S+) (%S+) ([01]) ([01]) ([%w_-]+) ([%w_-]+) ([%x-]+)$")
            local row = who and { n = tonumber(n), frame = frame, x = tonumber(x), y = tonumber(y), z = tonumber(z),
                yaw = tonumber(yaw), pose = tonumber(pose), gender = tonumber(gender), head = head, hair = hair, tag = tag }
            if row and row.x and row.y and row.z and row.yaw then arrive(who, row, now) end
        end
        for who, p in pairs(shown) do if now - p.heard > STALE then rest[#rest + 1] = who end end
        for _, who in ipairs(rest) do drop(who, "no news") end
        return true
    end

    local function hide(p, yes)
        if p.hidden ~= yes then
            for _, a in ipairs(p.parts) do a:SetActorHiddenInGame(yes) end
            p.hidden = yes
        end
    end

    local function draw(who, p, now)
        if p.parts then
            for _, a in ipairs(p.parts) do if not valid(a) then p.parts = nil break end end
            if not p.parts then unname(p) end
        end
        local root
        if p.frame ~= "-" then
            root = view_root(p.frame, now)
            if not root then  -- the train is not here, or too far to be drawn
                if p.parts then hide(p, true) show_name(p, now) p.fixed = nil end
                return
            end
        end
        if not p.parts then
            build(p)
            p.hidden, p.moving = false, true
            log(string.format("people: %s here, %s", who, root and "in " .. p.frame or "on the ground"))
        end
        local home = root and p.frame or "-"
        if p.fixed ~= home or (root and p.root ~= root) then
            if p.fixed and p.fixed ~= "-" then p.parts[1]:K2_DetachFromActor(1, 1, 1) end
            if root then p.parts[1]:K2_AttachToComponent(root, FName("None"), 1, 1, 1, false) end
            p.fixed, p.root, p.moving = home, root, true
        end
        if p.moving then
            local s = math.min((now - p.since) / p.span, 1)
            local a, b, at = p.from, p.to, p.at
            at.x, at.y, at.z = a.x + (b.x - a.x) * s, a.y + (b.y - a.y) * s, a.z + (b.z - a.z) * s
            at.yaw = a.yaw + angle(b.yaw - a.yaw) * s
            p.moving = s < 1
            local turn = { Pitch = 0, Yaw = angle(at.yaw - 90), Roll = 0 }  -- the models look along their Y
            if root then
                p.parts[1]:K2_SetActorRelativeLocation({ X = at.x, Y = at.y, Z = at.z }, false, {}, true)
                p.parts[1]:K2_SetActorRelativeRotation(turn, false, {}, true)
            else
                local ox, oy, oz = origin()
                p.parts[1]:K2_SetActorLocationAndRotation({ X = at.x - ox, Y = at.y - oy, Z = at.z - oz }, turn, false, {}, true)
            end
        end
        if p.pose == 1 then play(p, "sit", 1)
        elseif p.speed > (p.state == "walk" and STOP or WALK) then
            play(p, "walk", math.max(.5, math.min(p.speed / STRIDE, 2.5)))
        else play(p, "idle", 1) end
        local near = me and me.frame == p.frame and math.abs(me.z - p.at.z) < 100
            and (me.x - p.at.x)^2 + (me.y - p.at.y)^2 < TOO_NEAR^2
        hide(p, near == true)
        show_name(p, now)
    end

    local people = {}

    -- The car the player is in, nil on the ground. A ride in a friend's copy is smoothed by it.
    function people.onboard()
        if active and me and me.frame ~= "-" then return me.frame end
    end

    function people.clear(why)
        local all = {}
        for who in pairs(shown) do all[#all + 1] = who end
        for _, who in ipairs(all) do drop(who, why or "stopped") end
    end

    -- Every frame or so. A failure here may never reach the trains.
    function people.step(now)
        if now < blocked then return end
        local ok, why = pcall(function()
            if now >= next_look then
                next_look = now + .095
                local on = read(now)
                if not on then
                    if active then active, me = false, nil people.clear("link closed") end
                    return
                end
                active = true
                if not controller(now) then return end
                tell(now)
            end
            if active and valid(pc) then
                for who, p in pairs(shown) do
                    if now >= (p.again or 0) then
                        local drawn, problem = pcall(draw, who, p, now)
                        if not drawn then
                            for _, a in ipairs(p.parts or {}) do if valid(a) then pcall(function() a:K2_DestroyActor() end) end end
                            unname(p)
                            p.parts, p.again = nil, now + 10
                            note(who, who .. " not shown: " .. tostring(problem))
                        end
                    end
                end
            end
        end)
        if not ok then
            blocked = now + 5
            note("step", "paused: " .. tostring(why))
        end
    end

    -- For tests in the game: who is drawn, where and how.
    function people.report()
        for who, p in pairs(shown) do
            local a = p.parts and p.parts[1]
            local at = valid(a) and a:K2_GetActorLocation()
            log(string.format("people: %s frame=%s at=%.0f,%.0f,%.0f world=%s pose=%d state=%s speed=%.2f hidden=%s look=%d %s %s name=%s",
                who, p.frame, p.at.x, p.at.y, p.at.z, at and string.format("%.0f,%.0f,%.0f", at.X, at.Y, at.Z) or "none",
                p.pose, tostring(p.state), p.speed, tostring(p.hidden), p.gender, p.head, p.hair,
                p.plate and string.format("%.2f", p.plate.size or 0) or "none"))
        end
        log("people: me " .. (me and string.format("frame=%s %.0f,%.0f,%.0f", me.frame, me.x, me.y, me.z) or "unknown")
            .. " active=" .. tostring(active))
    end

    people.inside = inside  -- for the tests
    return people
end
