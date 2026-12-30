-- WPH BR 422 diagnostics and driver-to-copy doors, cab visuals, headlights and destination boards. No traction control.
return function(commands, api)
    local types = {
        "RVM_WPH_DB_BR422_Cab_Base_C", "RVM_WPH_DB_BR432_Pantograph_C",
        "RVM_WPH_DB_BR432_NoPantograph_C", "RVM_WPH_DB_BR422_RearCab_C"
    }
    local function consist(id)
        local head = api.lookup(id)
        local names, count = api.formation_names(head.comp)
        assert(names and count == 4 and names[head.owner:GetFullName()] == 1, "expected BR 422 front car")
        local cars = {}
        for _, v in ipairs(api.each_vehicle()) do
            local i = names[v.owner:GetFullName()]
            if i then
                assert(not cars[i] and not v.owner:IsActorBeingDestroyed()
                       and api.class_of(v.owner) == types[i], "changed or unexpected BR 422")
                cars[i] = v
            end
        end
        for i = 1, 4 do assert(cars[i], "missing car") end
        return cars
    end

    local function marker(c, offset, info)
        local obj, inside, side = {}, {}, {}
        local ok, within, n
        if info then
            ok = c:GetOccupiedPlatformMarkerInfo(obj, offset, inside, side)
            within, n = inside.bIsWithinMarker, side.OutLineSide
        else
            ok = c:GetOccupiedPlatformMarkerData(offset, obj, inside, side)
            within, n = inside.bIsWithinPlatform, side.DoorSide
        end
        local function flag(b)
            if b == true then return "1" end
            if b == false then return "0" end
            return "?"
        end
        return flag(ok) .. "/" .. flag(within) .. "/" ..
               (type(n) == "number" and tostring(n) or "?")
    end

    local keys = {"FL","ML","BL","FR","MR","BR"}
    local function input_state(owner, key, detail)
        local input = owner:FindVirtualHIDComponent(FName("PassengerDoor_" .. key))
        if not api.valid(input) then return "?" end
        local v = input:GetNormalisedInputValue()
        if not v or v < -.00001 or v > 1.00001 then return "?" end
        local pos = math.floor(v * 10000 + 0.5)
        if not detail then return tostring(pos) end
        local kind = api.class_of(input)
        if kind ~= "RailVehicleDoorComponent" and kind ~= "DoorV2Component" then return kind end
        local output, state, target, lock, moving, pending = "?", "?", "?", "?", "?", "?"
        pcall(function() output = string.format("%.4f", input:GetCurrentOutputValue()) end)
        pcall(function() state = tostring(input:GetState()) end)
        pcall(function() target = tostring(input.TargetState) end)
        pcall(function() lock = tostring(input.LockState) end)
        pcall(function() moving = tostring(input:IsTransitioning()) end)
        pcall(function() pending = tostring(input:IsPendingLockOnClose()) end)
        return string.format("%d:%s:%s:%s:%s:%s:%s", pos, output, state, target, lock, moving, pending)
    end

    -- Each slot is state/target/lock (three digits), or --- for a missing door.
    -- The target is independent of the actual state during the BR 422 closing delay.
    local function door(owner, key)
        local d = owner:FindVirtualHIDComponent(FName("PassengerDoor_" .. key))
        if api.valid(d) and api.class_of(d) == "RailVehicleDoorComponent" then return d end
    end

    local function triple(d)
        if not d then return "---" end
        local a, b, c = d:GetState(), d.TargetState, d.LockState
        if not (a and b and c) then return "---" end
        local text = string.format("%d%d%d", a, b, c)
        return text:match("^[012][012][0123]$") or "---"
    end

    local function snapshot(cars)
        local data = {}
        for _, v in ipairs(cars) do
            for _, key in ipairs(keys) do
                local ok, value = pcall(function() return triple(door(v.owner, key)) end)
                data[#data+1] = ok and value or "---"
            end
        end
        return table.concat(data)
    end

    local function driver(cars)
        local mine, known = api.player_vehicle()
        assert(known and mine and (mine == cars[1].owner:GetFullName()
            or mine == cars[4].owner:GetFullName()), "BR 422 driver changed")
    end

    function commands.paxread(id)
        local cars = consist(id)
        driver(cars)
        api.log("paxread: " .. id .. " " .. snapshot(cars))
    end

    local function guard(id, cars, deadline, release)
        local k = api.kin[id]
        assert(k and k.multi and k.car == k.cars[1] and #k.cars == 4, "no active BR 422 copy")
        k.check = 0
        local now = api.now()
        assert(deadline and deadline >= now and deadline <= now+1 and k.seen
            and now-k.seen < .65 and not k.lost and not api.unsafe_set(k, now), "stale or occupied")
        for i, v in ipairs(cars) do
            assert(v.comp:GetAddress() == k.cars[i].comp:GetAddress()
                and api.guid(v.comp, v.owner) == k.cars[i].id, "consist changed")
            if release then
                assert(math.abs(v.comp:GetForwardsVelocity()) < .02 and math.abs(k.tv) < .02
                    and math.abs(k.cmd or 0) < .02 and math.abs(k.ts - k.s) < .15, "copy not stopped")
            end
        end
    end

    -- The reversed rear car has its own Headlights lever. Keep formation order,
    -- even when the driver changes ends or reverses direction.
    local function headlights(cars)
        local controls, values = {}, {}
        for i, car in ipairs({cars[1], cars[4]}) do
            local c = car.owner:FindVirtualHIDComponent(FName("Headlights"))
            assert(api.valid(c) and api.class_of(c) == "IrregularLeverComponent", "no Headlights lever")
            local v = c:GetNormalisedInputValue()
            assert(v and v >= 0 and v <= 1, "invalid Headlights input")
            controls[i], values[i] = c, math.floor(v * 10000 + .5)
        end
        return table.concat(values, ","), controls, values
    end

    function commands.lightread(id)
        local cars = consist(id)
        driver(cars)
        api.log("lightread: " .. id .. " " .. headlights(cars))
    end

    local function apply_lights(cars, csv)
        local front, rear = csv:match("^(%d+),(%d+)$")
        assert(front and #front <= 5 and #rear <= 5 and tonumber(front) <= 10000
               and tonumber(rear) <= 10000, "bad BR 422 lights")
        local _, controls, current = headlights(cars)
        for i, value in ipairs({tonumber(front), tonumber(rear)}) do
            if math.abs(current[i] - value) > 1 then
                controls[i]:SetNormalisedInputValue(value / 10000)
            end
        end
        return headlights(cars)
    end

    function commands.lightapply(id, csv, until_ms)
        local cars = consist(id)
        guard(id, cars, tonumber(until_ms) / 1000, false)
        api.log("lightapply: " .. id .. " " .. apply_lights(cars, csv))
    end

    -- Each car owns a separate 32-entry display. Keep ID 0 (not in service)
    -- distinct from ID 31 (blank). Only the display's own power flag is mirrored.
    local function boards(cars)
        local parts, displays = {}, {}
        for i, car in ipairs(cars) do
            local d = car.owner.DestinationDisplay
            assert(api.valid(d) and api.class_of(d) == "WPH_DB_BR422_DestinationDisplay_C"
                   and #d.DestinationList == 32, "unexpected BR 422 display")
            local n, powered, enabled = d.DestinationID, d.bIsPowered, d.bIsEnabled
            assert(type(n) == "number" and n % 1 == 0 and n >= 0 and n < 32
                   and type(powered) == "boolean" and type(enabled) == "boolean", "invalid display state")
            displays[i] = d
            parts[i] = string.format("%02d%d%d", n, powered and 1 or 0, enabled and 1 or 0)
        end
        return table.concat(parts), displays
    end

    function commands.destread(id)
        local cars = consist(id)
        driver(cars)
        api.log("destread: " .. id .. " " .. boards(cars))
    end

    local function apply_boards(cars, text)
        assert(text and #text == 16, "incomplete BR 422 boards")
        local wanted = {}
        for i = 1, 16, 4 do
            local n, p, e = text:sub(i,i+3):match("^(%d%d)([01])([01])$")
            assert(n and tonumber(n) < 32, "invalid BR 422 board")
            wanted[#wanted+1] = {id=tonumber(n), powered=p=="1", enabled=e=="1"}
        end
        -- Validate the entire consist before invoking any Blueprint. Its change
        -- event can update other cars too, so re-read each before writing it.
        local _, displays = boards(cars)
        for i, d in ipairs(displays) do
            local w = wanted[i]
            if not w.enabled and d.bIsEnabled then d:SetEnabledState(false) end
            if not w.powered and d.bIsPowered then d:SetPoweredState(false) end
            if d.DestinationID ~= w.id then d:SetDestinationByID(w.id) end
            if w.powered and not d.bIsPowered then d:SetPoweredState(true) end
            if w.enabled and not d.bIsEnabled then d:SetEnabledState(true) end
        end
        return boards(cars)
    end

    function commands.destapply(id, text, until_ms)
        local cars = consist(id)
        guard(id, cars, tonumber(until_ms) / 1000, false)
        api.log("destapply: " .. id .. " " .. apply_boards(cars, text))
    end

    local function follow_door(d, target, lock)
        -- Intermediate lock transitions carry no order. Never write positions, override
        -- interlocks or repeatedly restart a door's animation or closing delay.
        if not d or target == 0 or lock >= 2 or (target == 1 and lock ~= 0) then return end
        if lock == 0 and d.LockState == 1 then d:Unlock() end
        if target == 1 and d.LockState == 0 and d.TargetState ~= 1 then d:Open(0) end
        if target == 2 and d.TargetState ~= 2 then d:Close() end
        if lock == 1 and d.LockState == 0 and d.TargetState == 2 and not d:IsPendingLockOnClose() then
            d:Lock()
        end
    end

    local function apply_passengers(cars, text, id, deadline)
        assert(text and #text == 72 and text:find("%d"), "bad BR 422 snapshot")
        local release = false
        for i = 1, 72, 3 do
            local slot = text:sub(i, i+2)
            assert(slot == "---" or slot:match("^[012][012][0123]$"), "bad door")
            if slot:match("^.[12]0$") then release = true end
        end
        guard(id, cars, deadline, release)
        local got, i = {}, 1
        for _, v in ipairs(cars) do
            for _, key in ipairs(keys) do
                local slot = text:sub(i, i+2)
                local d = door(v.owner, key)
                if slot ~= "---" then
                    follow_door(d, tonumber(slot:sub(2,2)), tonumber(slot:sub(3,3)))
                end
                got[#got+1], i = triple(d), i+3
            end
        end
        return table.concat(got)
    end

    function commands.paxapply(id, text, until_ms)
        local value = apply_passengers(consist(id), text, id, tonumber(until_ms)/1000)
        api.log("paxapply: " .. id .. " " .. value)
    end

    -- Cab door order is local to each cab, including the reversed rear car.
    -- Only these six components can be addressed by the cab-door stream.
    local function cabdoors(cars, text)
        local refs, parts = {}, {}
        if text then assert(#text == 18, "bad cab doors") end
        for _, i in ipairs({1, 4}) do
            for _, key in ipairs({"CabDoor", "CabDoor_L", "CabDoor_R"}) do
                local d = cars[i].owner:FindVirtualHIDComponent(FName(key))
                assert(api.valid(d) and api.class_of(d) == "RailVehicleDoorComponent", "missing cab door")
                local slot = triple(d)
                assert(slot ~= "---", "bad cab door state")
                if text then
                    local offset = 3 * #refs + 1
                    assert(text:sub(offset,offset+2):match("^[012][012][0123]$"), "bad cab door")
                end
                refs[#refs+1], parts[#parts+1] = d, slot
            end
        end
        if text then
            for i, d in ipairs(refs) do
                local pos = i*3
                follow_door(d, tonumber(text:sub(pos-1,pos-1)), tonumber(text:sub(pos,pos)))
                parts[i] = triple(d)
            end
        end
        return table.concat(parts)
    end

    -- The model uses window buttons and several non-linear switches. Mirror
    -- their actual inputs only. No power, brake, key or traction inputs here.
    local simple, lever, button = "SimpleLeverComponent", "IrregularLeverComponent", "PushButtonComponent"
    local visual = {
        {"Blind", simple}, {"CabDoorBlind", simple}, {"CabWindowBlind", simple}, {"CabLight", lever},
        {"CabSpotLight", simple}, {"CabSpotLightDimmer", simple}, {"GaugeLightsDimmer", simple},
        {"PassengerLights", lever}, {"Window_L", button}, {"Window_R", button}, {"Wiper", lever}
    }
    local function scaled(c)
        local v = c:GetNormalisedInputValue()
        if v and v >= -0.00001 and v <= 1.00001 then return math.floor(v * 10000 + .5) end
    end

    local function cabvisual(cars, csv)
        local wanted, result, lamps = {}, {}, {}
        if csv then
            local present = false
            for token in csv:gmatch("[^,]+") do
                local n = tonumber(token)
                assert(n and n % 1 == 0 and (n == 65535 or (n >= 0 and n <= 10000)), "bad cab value")
                wanted[#wanted+1] = n
                if n ~= 65535 then present = true end
            end
            assert(present and #wanted == 2 * #visual + 2 and table.concat(wanted, ",") == csv, "bad cab frame")
            for n = 2 * #visual + 1, #wanted do
                assert(wanted[n] == 0 or wanted[n] == 1 or wanted[n] == 65535, "bad cab lamp")
            end
        end
        for _, i in ipairs({1, 4}) do
            for _, spec in ipairs(visual) do
                local idx = #result + 1
                local ok, value = pcall(function()
                    local c = cars[i].owner:FindVirtualHIDComponent(FName(spec[1]))
                    if not api.valid(c) or api.class_of(c) ~= spec[2] then return end
                    if spec[1] == "CabLight" then lamps[i] = c end
                    local current, target = scaled(c), wanted[idx]
                    if current and target and target ~= 65535 and math.abs(target-current) > 1 then
                        c:SetNormalisedInputValue(target/10000)
                        return scaled(c)
                    end
                    return current
                end)
                result[idx] = ok and value or 65535
            end
        end
        -- The lever springs to 0.5 after either action. Recreate a missed
        -- pulse through the lever only when it is back at rest, and release it
        -- immediately. The model owns bCabLight and its change notification.
        for j, i in ipairs({1, 4}) do
            local ok, value = pcall(function()
                local owner, c = cars[i].owner, lamps[i]
                local slot = (j-1)*#visual + 4
                local lamp = wanted[2 * #visual + j]
                if not c or type(owner.bCabLight) ~= "boolean" then return end
                if lamp and lamp ~= 65535 and wanted[slot] == 5000 and result[slot] == 5000
                       and (lamp == 1) ~= owner.bCabLight then
                    c:SetNormalisedInputValue(lamp)
                    c:SetNormalisedInputValue(.5)
                    result[slot] = scaled(c) or 65535
                end
                return owner.bCabLight and 1 or 0
            end)
            result[#result+1] = ok and value or 65535
        end
        return table.concat(result, ",")
    end

    -- One formation lookup and one mailbox round trip for all five streams.
    -- A missing component or rejected passenger release cannot block other streams.
    local readers = {cabdoors, cabvisual, headlights, boards, snapshot}
    local writers = {cabdoors, cabvisual, apply_lights, apply_boards, apply_passengers}
    local function combined(cars, mask)
        assert(mask:match("^[01][01][01][01][01]$"), "bad BR 422 mask")
        local result = {}
        for i, read in ipairs(readers) do
            result[i] = "-"
            if mask:sub(i,i) == "1" then
                local ok, value = pcall(read, cars)
                if ok then result[i] = value end
            end
        end
        return table.concat(result, " ")
    end

    function commands.brread(id, mask)
        local cars = consist(id)
        driver(cars)
        api.log("brread: " .. id .. " " .. combined(cars, mask))
    end

    function commands.brapply(id, until_ms, ...)
        assert(select("#", ...) == #writers, "bad BR 422 section count")
        local cars, deadline = consist(id), tonumber(until_ms) / 1000
        guard(id, cars, deadline, false)
        local result = {}
        for i, apply in ipairs(writers) do
            local section = select(i, ...)
            result[i] = "-"
            if section ~= "-" then
                local ok, value = pcall(apply, cars, section, id, deadline)
                if ok then result[i] = value end
            end
        end
        api.log("brapply: " .. id .. " " .. table.concat(result, " "))
    end

    function commands.paxmark(id, mode, car, ...)
        local cars = consist(id)
        if mode == "equipment" then
            api.log("paxmark: " .. id .. " equipment " .. combined(cars, "11111"))
            return
        end
        if mode == "snapshot" then
            api.log("paxmark: " .. id .. " snapshot " .. snapshot(cars))
            return
        end
        local result = {}
        if mode == "offsets" or mode == "info" then
            local c = assert(cars[tonumber(car)], "unknown car").comp
            local offsets = {...}
            assert(#offsets > 0 and #offsets <= 7, "need 1..7 offsets")
            for i, raw in ipairs(offsets) do
                local offset = tonumber(raw)
                assert(offset and math.abs(offset) <= 960, "offset out of range")
                result[i] = marker(c, offset, mode == "info")
            end
        else
            for i, v in ipairs(cars) do
                local c = v.comp
                if mode == "geometry" then
                    local f = c:GetForwardVector()
                    local p = c:GetPosition()
                    result[i] = string.format("%s/%.3f/%.3f/%.3f/%.6f/%.6f/%.3f/%.3f/%.3f/%.4f",
                        api.guid(c,v.owner), c:GetLength(), c:GetLengthBetweenCouplers(),
                        c:GetLengthWithinFormation(), f.X, f.Y, p.X, p.Y, p.Z, c:GetForwardsVelocity())
                elseif mode == "centres" then
                    result[i] = marker(c, 0.0)
                elseif mode == "markers" then
                    result[i] = marker(c, 0.0) .. ":" .. marker(c, 0.0, true)
                elseif mode == "doors" or mode == "hardware" then
                    local values = {}
                    for j, key in ipairs(keys) do
                        local ok, x = pcall(input_state, v.owner, key, mode == "hardware")
                        values[j] = ok and x or "?"
                    end
                    result[i] = table.concat(values, "/")
                    if mode == "hardware" then
                        result[i] = tostring(c:AreDoorsInFormationUnlocked(1)) .. ":" ..
                            tostring(c:AreDoorsInFormationUnlocked(2)) .. "|" .. result[i]
                    end
                else
                    error("expected geometry, centres, markers, offsets, info, doors, snapshot or hardware")
                end
            end
        end
        api.log("paxmark: " .. id .. " " .. mode .. " " .. table.concat(result, " "))
    end
end
