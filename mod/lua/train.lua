-- Doors, lights and handles of any train that has a file in mod/trains. train_file.py checks the file and
-- turns it into run/train-NAME.txt; no train is named here. Values travel in the order of that list, one
-- section at a time: a door as state, target and lock (three digits), anything else as 0..10000, "-" for
-- what is not there.
return function(commands, api)
    local SECTIONS = { "shared", "driver", "passenger_doors" }
    local DOOR = { DoorV2Component = true, RailVehicleDoorComponent = true }
    local ONCE = { button = true, spring = true } -- pressing again would switch it back
    local plans = {}
    local refused = {} -- copies that woke up from a handle: only doors and lights from then on

    local function plan_of(name, hash)
        assert(name and name:match("^[a-z0-9_-]+$") and hash, "bad train name")
        if plans[name] and plans[name].hash == hash then return plans[name] end
        local f = assert(io.open(api.run .. "train-" .. name .. ".txt", "r"), "no list of " .. name)
        local text = f:read("a")
        f:close()
        local title, found = text:match("^train\t([^\t\n]+)\t(%x+)\n")
        assert(title == name and found == hash, "another file of " .. name)
        local plan = { name = name, hash = hash, cars = {}, shared = {}, driver = {}, passenger_doors = {} }
        for section, rest in text:gsub("^[^\n]*\n", ""):gmatch("([%w_]+)\t([^\n]+)\n") do
            if section == "car" then
                plan.cars[#plan.cars + 1] = rest
            else
                local car, kind, key = rest:match("^(%d+)\t(%l+)\t(.+)$")
                table.insert(assert(plan[section], "bad list"), { car = math.tointeger(tonumber(car)), kind = kind, key = key })
            end
        end
        assert(#plan.cars > 0, "bad list")
        plans[name] = plan
        return plan
    end

    -- The cars in the order of the file, whichever end the game counts from.
    local function consist(id, plan)
        local names, count = api.formation_names(api.lookup(id).comp)
        assert(names and count == #plan.cars, "not as many cars as in the file")
        local found = {}
        for _, v in ipairs(api.each_vehicle()) do
            local i = names[v.owner:GetFullName()]
            if i then
                assert(not found[i] and not v.owner:IsActorBeingDestroyed(), "the train is changing")
                found[i] = v
            end
        end
        for _, back in ipairs({ false, true }) do
            local cars, same = {}, true
            for i, class in ipairs(plan.cars) do
                cars[i] = assert(found[back and count + 1 - i or i], "a car is missing")
                same = same and api.class_of(cars[i].owner) == class
            end
            if same then return cars end
        end
        error("other cars than in the file", 0)
    end

    -- The class is checked every time: a door must never be moved by its position, whatever the file says.
    local function find(v, item)
        local c = v.owner:FindVirtualHIDComponent(FName(item.key))
        if api.valid(c) and (DOOR[api.class_of(c)] or false) == (item.kind == "door") then return c end
    end

    local function read(c, item)
        if item.kind == "door" then
            local state, target, lock = c:GetState(), c.TargetState, c.LockState
            local text = state and target and lock and string.format("%d%d%d", state, target, lock)
            return text and text:match("^[012][012][0123]$")
        end
        local v = c:GetNormalisedInputValue()
        if v and v >= -0.00001 and v <= 1.00001 then return math.floor(v * 10000 + 0.5) end
    end

    local function show(cars, items)
        local out = {}
        for i, item in ipairs(items) do
            local ok, value = pcall(function()
                local c = find(cars[item.car], item)
                return c and read(c, item)
            end)
            out[i] = ok and value or "-"
        end
        return #out > 0 and table.concat(out, ",") or "-"
    end

    function commands.trainread(id, name, hash)
        local plan = plan_of(name, hash)
        local cars = consist(id, plan)
        local mine, known = api.player_vehicle()
        local seated = false
        for _, v in ipairs(cars) do seated = seated or mine == v.owner:GetFullName() end
        assert(known and seated, "driver changed")
        local out = {}
        for i, section in ipairs(SECTIONS) do out[i] = show(cars, plan[section]) end
        api.log(string.format("trainread: %s %s %s %s", id, name, hash, table.concat(out, " ")))
    end

    local function guard(id, cars, deadline)
        local k = api.kin[id]
        assert(k and k.multi and k.car.id == id and #k.cars == #cars, "no active copy")
        k.check = 0
        local now = api.now()
        assert(deadline and deadline >= now and deadline <= now + 1, "too late")
        assert(k.seen and now - k.seen < 0.65 and not k.lost and not api.unsafe_set(k, now),
               "stale, occupied or simulating")
        local own = {}
        for _, c in ipairs(k.cars) do own[c.id] = c.comp:GetAddress() end
        for _, v in ipairs(cars) do
            assert(own[api.guid(v.comp, v.owner)] == v.comp:GetAddress(), "the train has changed")
        end
        return k
    end

    local function stopped(k, cars)
        for _, v in ipairs(cars) do
            if math.abs(v.comp:GetForwardsVelocity()) >= 0.02 then return false end
        end
        return math.abs(k.tv) < 0.02 and math.abs(k.cmd or 0) < 0.02 and math.abs(k.ts - k.s) < 0.15
    end

    -- Orders, never positions: a written position leaves a door open and locked, and no hand can close it.
    -- What the door is doing right now (unlocking, locking) is not an order.
    local function move_door(d, wanted, may_open)
        local target, lock = tonumber(wanted:sub(2, 2)), tonumber(wanted:sub(3, 3))
        if target == 0 or lock >= 2 or (target == 1 and lock ~= 0) then return end
        if lock == 0 and may_open then
            if d.LockState == 1 then d:Unlock() end
            if target == 1 and d.LockState == 0 and d.TargetState ~= 1 then d:Open(0) end
        end
        if target == 2 and d.TargetState ~= 2 then d:Close() end
        if lock == 1 and d.LockState == 0 and d.TargetState == 2 and not d:IsPendingLockOnClose() then d:Lock() end
    end

    local function wishes(text, items)
        local out = {}
        for token in (text .. ","):gmatch("([^,]*),") do
            local item, n = items[#out + 1], tonumber(token)
            assert(item and (token == "-" or (item.kind == "door" and token:match("^[012][012][0123]$"))
                or (item.kind ~= "door" and token:match("^%d+$") and n <= 10000)), "bad values")
            out[#out + 1] = token ~= "-" and (item.kind == "door" and token or math.tointeger(n))
        end
        assert(#out == #items, "bad values")
        return out
    end

    local function apply(k, cars, plan, section, text, may_open)
        local items, t = plan[section], k.train
        local wanted, sum = wishes(text, items), { same = 0, all = 0, missing = {} }
        -- A reverser may be blocked until the throttle has moved: what did not follow is tried once more.
        for pass = 1, section == "driver" and 2 or 1 do
            sum.same, sum.all, sum.missing = 0, 0, {}
            for i, item in ipairs(items) do
                local want = wanted[i]
                if want then
                    sum.all = sum.all + 1
                    local ok, now = pcall(function()
                        local v = cars[item.car]
                        local c = assert(find(v, item), "missing")
                        local at = assert(read(c, item), "no value")
                        if item.kind == "door" then
                            if at:sub(2) ~= want:sub(2) then move_door(c, want, may_open) end
                            return read(c, item)
                        end
                        local key, vehicle = section .. i, api.guid(v.comp, v.owner)
                        local handle = vehicle .. "/" .. item.key
                        if math.abs(at - want) > 1 and not (ONCE[item.kind] and t.sent[key] == want) then
                            if section == "driver" and not t.moved[handle] then
                                t.moved[handle] = true
                                table.insert(t.before, { id = vehicle, item = item, value = at })
                            end
                            c:SetNormalisedInputValue(want / 10000)
                            at = read(c, item)
                        end
                        t.sent[key] = want
                        return at
                    end)
                    if not ok or not now then
                        sum.missing[#sum.missing + 1] = item.key .. "/" .. item.car
                    elseif item.kind == "door" and now:sub(2) == want:sub(2)
                        or item.kind ~= "door" and math.abs(now - want) <= 1 then
                        sum.same = sum.same + 1
                    end
                end
            end
            if sum.same == sum.all then break end
        end
        return sum
    end

    local function put_back(k)
        local t, owners = k.train, {}
        for _ = 1, 2 do
            for i = #t.before, 1, -1 do
                local was = t.before[i]
                pcall(function()
                    local v = owners[was.id] or api.lookup(was.id)
                    owners[was.id] = v
                    local c = find(v, was.item)
                    if math.abs(read(c, was.item) - was.value) > 1 then
                        c:SetNormalisedInputValue(was.value / 10000)
                    end
                end)
            end
        end
    end

    -- trainapply <id> <name> <hash> <valid until, ms> <shared> <driver> <passenger doors>, "-" for nothing.
    -- A section that fails is reported and does not hold up the others.
    function commands.trainapply(id, name, hash, until_ms, ...)
        assert(select("#", ...) == #SECTIONS, "bad values")
        local texts, plan = { ... }, plan_of(name, hash)
        local cars = consist(id, plan)
        local k = guard(id, cars, tonumber(until_ms) / 1000)
        if not k.train or k.train.hash ~= hash then
            local old = k.train or { moved = {}, before = {} } -- what the handles were does not change with the file
            k.train = { hash = hash, sent = {}, said = {}, moved = old.moved, before = old.before }
        end
        local t, out = k.train, {}
        local function say(section, text)
            if text and t.said[section] ~= text then api.log(string.format("trainapply: %s %s: %s", id, section, text)) end
            t.said[section] = text
        end
        for i, section in ipairs(SECTIONS) do
            local text = texts[i]
            out[i] = "-"
            if section == "driver" and refused[id] then
                text = "-"
                out[i] = "off"
            end
            if text ~= "-" then
                local ok, sum = pcall(function()
                    return apply(k, cars, plan, section, text, section ~= "passenger_doors" or stopped(k, cars))
                end)
                out[i] = ok and sum.same .. "/" .. sum.all or "failed"
                say(section, not ok and tostring(sum) or #sum.missing > 0 and "no " .. table.concat(sum.missing, ", ") or nil)
                if section == "driver" and #t.before > 0 then
                    k.check = 0
                    local why = api.unsafe_set(k, api.now())
                    if why then
                        k.check = 0 -- not our copy any more: it must end in this very frame, see below
                        break
                    end
                end
            end
        end
        for i = #out + 1, #SECTIONS do out[i] = "-" end
        api.log(string.format("trainapply: %s done shared=%s driver=%s doors=%s", id, table.unpack(out)))
    end

    -- When a copy is let go: the handles go back to where they were before the first order. Also when the
    -- game woke it up, or an empty train would drive off by itself; it gets no more handles after that.
    -- Not when somebody sits in it: then they are his.
    return function(k)
        if #k.train.before == 0 then return end
        k.check = 0
        local why = api.unsafe_set(k, api.now())
        if why and why ~= "native: simulating" then return end
        put_back(k)
        if why then
            refused[k.car.id] = true
            api.log("trainapply: " .. k.car.id .. " driver: no more handles for this copy, the game woke it up")
        end
    end
end
