-- BR 146 profile 1. The wire contains only scaled numbers, never component names.
local names = {}
for _, key in ipairs({"CabDoor", "Window", "Blind"}) do
    for _, side in ipairs({"FL", "FR", "BL", "BR"}) do names[#names+1] = key .. "_" .. side end
end
for _, key in ipairs({"HeadlightBrightness", "SignalLights", "HighBeamLight", "CabLights",
        "InstrumentLights", "ConsoleLights", "ConsoleLightsDimmer", "PassengerLights", "WiperSwitch",
        "Reverser", "Throttle", "TrainBrake", "DynamicBrake", "DirectBrake", "AFB_Speed"}) do
    for _, side in ipairs({"F", "B"}) do names[#names+1] = key .. "_" .. side end
end
assert(#names == 42)

return function(commands, api)
    local function car(id)
        local v = api.lookup(id)
        assert(api.class_of(v.owner) == "RVM_TTC_BR146_C", "unsupported cab")
        return v
    end

    local function find(owner, key)
        local input = owner:FindVirtualHIDComponent(FName(key))
        if api.valid(input) then return input end
    end

    local function read(input)
        local v = input:GetNormalisedInputValue()
        if v and v >= -0.00001 and v <= 1.00001 then return math.floor(v * 10000 + 0.5) end
    end

    -- A cab door is a DoorV2Component: it has a lock and a target of its own and moves by itself.
    -- Writing its position leaves it open but "closed and locked", and then no hand can close it.
    -- IsTransitioning is true while position and target differ, also when nothing moves any more.
    local DOORS = 4
    local function move_door(d, open)
        local at, resting = read(d), not d:IsComponentTickEnabled()
        if not at then return end
        local touched = false
        if resting and at > 0 and at < 10000 then
            d:SetNormalisedInputValue(0)
            at = 0
        end
        if resting and d:IsTransitioning() then -- left so by a written position: go where the game thinks it is
            at = 10000 - at
            d:SetNormalisedInputValue(at / 10000)
            touched = true
        end
        if at ~= (open and 10000 or 0) then
            d:Unlock() -- a hand does the same
            if open then d:Open(0) else d:Close() end
            touched = true
        end
        return touched
    end

    local function snapshot(owner)
        local fields, count = {}, 0
        for i, key in ipairs(names) do
            local input = find(owner, key)
            local value = input and read(input)
            fields[i] = value or 65535
            if value then count = count + 1 end
        end
        assert(count > 0, "no BR146 controls found")
        return table.concat(fields, ",")
    end

    function commands.cabpeek(id)
        api.log("cabpeek: " .. id .. " " .. snapshot(car(id).owner))
    end

    function commands.cabread(id)
        local v = car(id)
        local mine, known = api.player_vehicle()
        assert(known and mine and mine ~= "?" and mine == v.owner:GetFullName(), "driver changed")
        api.log("cabread: " .. id .. " " .. snapshot(v.owner))
    end

    local function guarded(id)
        local k = api.kin[id]
        assert(k and k.multi and k.car.id == id and #k.cars == 1, "no single kinematic copy")
        local v = car(id)
        assert(v.comp:GetAddress() == k.car.comp:GetAddress(), "vehicle changed")
        k.check = 0
        local now = api.now()
        assert(k.seen and now - k.seen < 1 and not k.lost and not api.unsafe_set(k, now),
               "stale, occupied or simulating")
        return k, v.owner
    end

    function commands.cabapply(id, csv)
        local values = {}
        for token in csv:gmatch("[^,]+") do
            local n = tonumber(token)
            assert(n and n % 1 == 0 and ((n >= 0 and n <= 10000) or n == 65535), "invalid cab value")
            values[#values+1] = n
        end
        assert(#values == #names and table.concat(values, ",") == csv, "bad cab frame")
        local k, owner = guarded(id)
        k.cab_original = k.cab_original or {}
        local written, matched = 0, 0
        for i, key in ipairs(names) do
            local wanted = values[i]
            local input = wanted ~= 65535 and find(owner, key)
            local current = input and read(input)
            if current and i <= DOORS then
                matched = matched + 1 -- on its way counts; halfway positions of the driver's door are skipped
                if current ~= wanted and (wanted == 0 or wanted == 10000) and move_door(input, wanted == 10000) then
                    written = written + 1
                end
            elseif current then
                if math.abs(current - wanted) > 1 then
                    -- Track the initial driver handle positions for normal release.
                    if i > 30 and not k.cab_original[i] then k.cab_original[i] = current end
                    input:SetNormalisedInputValue(wanted / 10000)
                    written = written + 1
                    current = read(input)
                end
                if current and math.abs(current - wanted) <= 1 then matched = matched + 1 end
            end
        end
        api.log(string.format("cabapply: %s written=%d matched=%d", id, written, matched))
    end

    -- Doors and lights may be moved by anybody. One line for all trains near the player but his own.
    local LOOSE = 30
    function commands.cabnear()
        local out, mine, known = {}, api.player_vehicle()
        assert(known, "no player")
        local here = api.player_at()
        for _, v in ipairs(api.each_vehicle()) do
            if api.class_of(v.owner) == "RVM_TTC_BR146_C" and mine ~= v.owner:GetFullName()
                    and api.distance(v.comp, here) < 40 then
                out[#out+1] = api.guid(v.comp, v.owner) .. "/" .. snapshot(v.owner)
            end
        end
        api.log("cabnear: " .. (#out > 0 and table.concat(out, " ") or "-"))
    end

    function commands.cabset(id, csv)
        local v = car(id)
        local mine, known = api.player_vehicle()
        assert(known and mine ~= "?", "no player")
        local values = {}
        for token in csv:gmatch("[^,]+") do
            local n = tonumber(token)
            assert(n and n % 1 == 0 and ((n >= 0 and n <= 10000) or n == 65535), "invalid cab value")
            values[#values+1] = n
        end
        assert(#values == LOOSE and table.concat(values, ",") == csv, "bad cab frame")
        local written, failed = 0, 0
        for i = 1, LOOSE do
            local input = values[i] ~= 65535 and find(v.owner, names[i])
            local current = input and read(input)
            if current and i <= DOORS then
                assert(values[i] == 0 or values[i] == 10000, "a door is open or closed")
                if move_door(input, values[i] == 10000) then written = written + 1 end
            elseif current and math.abs(current - values[i]) > 1 then
                input:SetNormalisedInputValue(values[i] / 10000)
                written = written + 1
                current = read(input)
                if not current or math.abs(current - values[i]) > 1 then failed = failed + 1 end
            end
        end
        api.log(string.format("cabset: %s written=%d failed=%d", id, written, failed))
    end

    -- For tests in the game: what it thinks of a cab door, and a press like that of a hand.
    function commands.door(id, key, press)
        local d = find(car(id).owner, assert(key and key:match("^CabDoor_[FB][LR]$"), "door CabDoor_FL/FR/BL/BR"))
        local took = "-"
        if press == "press" then
            local pc = FindFirstOf("TS2PrototypePlayerController")
            -- The same press opens and closes; Decrease is refused both ways.
            took = tostring(d:BeginIncreaseDigital(pc))
            d:EndChanging(pc)
        end
        api.log(string.format("door: %s %s at=%s apart=%s ticking=%s took=%s", id, key, tostring(read(d)),
            tostring(d:IsTransitioning()), tostring(d:IsComponentTickEnabled()), took))
    end

    return function(k)
        if not k.cab_original then return end
        k.check = 0
        if api.unsafe_set(k, api.now()) then return end
        local owner = car(k.car.id).owner
        for i, value in pairs(k.cab_original) do
            local input = find(owner, names[i])
            if input then input:SetNormalisedInputValue(value / 10000) end
        end
    end
end
