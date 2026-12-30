-- Switches of the track network. A switch is a junction object of the network; where the game shows one
-- it may also have a lever component, which knows where it is and can be asked to move it.
-- Hooked up by tswmp.lua:  assert(loadfile(dir .. "switches.lua"))()(commands, api)
-- api: log, valid, guid_text, components(), owner_of(comp)
--
--   switches [metres]     count them, and list those with a lever within that far (reads only)
--   switch <guid> <state | toggle>   move one, unless it is locked, moving or has a vehicle near
--   junctions <guids | snapshot | changed>   the switches of the network themselves (reads only)
--   poke <guid> <current> <target> [force]   write one that has no lever loaded ("force": any one)
--   jids / jstates <session>   ordered identifiers once, then one character per junction
--   jset <session> <guid> <state>   apply one server change
--   jstates <session> <token> / jalign <session> <token> <guid> <state> ...   join-time only

local KINDS = { "Turnout", "DoubleSlip", "SingleSlip", "3Way", "SwitchCrossing" }
local LISTED = 60

return function(commands, api)
    local log, valid = api.log, api.valid

    -- Calling into a class's default object can take the game down, so those are left out.
    local function loaded(class)
        local list = {}
        for _, object in ipairs(FindAllOf(class) or {}) do
            if valid(object) and not object:GetFullName():find("Default__", 1, true) then list[#list + 1] = object end
        end
        return list
    end

    local function junctions()
        local by_guid, counts, objects, kinds = {}, {}, {}, {}
        for _, kind in ipairs(KINDS) do
            local list = loaded("Network" .. kind .. "Junction")
            counts[#counts + 1] = kind .. "=" .. #list
            for _, junction in ipairs(list) do
                local guid = api.guid_text(junction.JctGuid)
                if guid then
                    by_guid[guid], objects[guid], kinds[guid] = junction, (objects[guid] or 0) + 1, kind
                end
            end
        end
        return by_guid, table.concat(counts, " "), objects, kinds
    end

    local function distance(a, b, shift)
        local dx, dy, dz = a.X - shift.X - b.X, a.Y - shift.Y - b.Y, a.Z - shift.Z - b.Z
        return math.sqrt(dx * dx + dy * dy + dz * dz) / 100
    end

    function commands.switches(metres)
        local reach = tonumber(metres) or 300
        local pc = FindFirstOf("TS2PrototypePlayerController")
        assert(valid(pc), "no player controller: is the level loaded?")
        local pawn = pc:GetDriverPawn()
        assert(valid(pawn), "no driver pawn")
        local at = pawn:K2_GetActorLocation()
        local here = { X = at.X, Y = at.Y, Z = at.Z }
        local origin = StaticFindObject("/Script/Engine.Default__GameplayStatics"):GetWorldOriginLocation(pc)

        local network, counts, objects = junctions()
        log("switches: in the network " .. counts)
        local levers = loaded("JunctionLeverComponent")
        log("switches: levers loaded " .. #levers)
        local near = {}
        for _, lever in ipairs(levers) do
            local p = lever:GetJunctionLocation()
            -- the answer may be in the world's coordinates or in the far ones, which ignore its origin
            local shift = { X = 0, Y = 0, Z = 0 }
            if distance(p, here, origin) < distance(p, here, shift) then shift = origin end
            local d = distance(p, here, shift)
            if d <= reach then
                near[#near + 1] = { lever = lever, metres = d, east = (p.X - shift.X - here.X) / 100,
                                    south = (p.Y - shift.Y - here.Y) / 100 }
            end
        end
        table.sort(near, function(a, b) return a.metres < b.metres end)
        for i = 1, math.min(#near, LISTED) do
            local lever = near[i].lever
            local guid = api.guid_text(lever.JunctionReference.JunctionReference) or "?"
            local junction = network[guid]
            local rest = "network=missing"
            if junction then
                rest = string.format("target=%d current=%.2f manual=%s needs_player=%s reverts=%s",
                    junction.TargetState, junction.CurrentState, tostring(junction.bManuallyControlled),
                    tostring(junction.bNeedsPlayerToggle), tostring(junction.bAutoRevertToDefaultState))
                if objects[guid] > 1 then rest = rest .. " objects=" .. objects[guid] end
            end
            log(string.format("switch: %s %.0fm state=%d of %d lock=%d moving=%s %s from_you=%.0f,%.0f", guid,
                near[i].metres, lever:GetJunctionState(), lever:GetJunctionStateCount(), lever:IsJunctionLocked(),
                tostring(lever:IsTransitioningState()), rest, near[i].east, near[i].south))
        end
        log(string.format("switches: done, %d within %.0f m", #near, reach))
    end

    -- The network's own object of a switch: it is there with or without a lever.
    local function state_of(junction)
        local ok, locks = pcall(function() return #junction.JctLocks end)
        return string.format("current=%.2f target=%d previous=%.2f default=%.2f moving=%s manual=%s "
            .. "needs_player=%s locks=%s", junction.CurrentState, junction.TargetState, junction.PreviousState,
            junction.DefaultState, tostring(junction.bIsTransitioning), tostring(junction.bManuallyControlled),
            tostring(junction.bNeedsPlayerToggle), ok and tostring(locks) or "?")
    end

    -- Where the node of a switch is on the ground, in far coordinates as vehicles answer.
    local function node_of(junction)
        local ok, at = pcall(function()
            local out = {}
            local node = FindFirstOf("TrackNetworkActor"):FindNode(junction.NodeGuid)
            assert(valid(node) and node:GetPosition(out))
            local p = out.X ~= nil and out or out.OutPos
            return { X = p.X, Y = p.Y, Z = p.Z }
        end)
        if ok then return at end
    end

    -- junctions <guid,guid...>   read those switches
    -- junctions snapshot         remember where every switch stands
    -- junctions changed          list those that stand differently now
    local snapshot
    function commands.junctions(what)
        local network = junctions()
        if what == "snapshot" then
            snapshot = {}
            local n = 0
            for guid, junction in pairs(network) do snapshot[guid], n = junction.CurrentState, n + 1 end
            log("junctions: snapshot of " .. n)
        elseif what == "changed" then
            assert(snapshot, "take a snapshot first")
            local n = 0
            for guid, junction in pairs(network) do
                local now = junction.CurrentState
                if snapshot[guid] ~= now then
                    n = n + 1
                    log(string.format("junction: %s %.2f -> %.2f", guid, snapshot[guid] or -1, now))
                end
            end
            log(string.format("junctions: done, %d changed", n))
        else
            for guid in tostring(what):gmatch("%x+") do
                local junction = network[guid]
                if junction then
                    local at = node_of(junction)
                    log(string.format("junction: %s %s node=%s", guid, state_of(junction),
                        at and string.format("%.0f,%.0f", at.X, at.Y) or "?"))
                else
                    log("junction: " .. guid .. " missing")
                end
            end
            log(string.format("junctions: done, %d objective components",
                #loaded("ObjectiveActionJunctionComponent")))
        end
    end

    local CLEAR = 40 -- m: a switch is not moved with a vehicle this near, that would derail it

    local function levers_of(guid)
        local levers = {} -- a switch may have more than one
        for _, candidate in ipairs(loaded("JunctionLeverComponent")) do
            if api.guid_text(candidate.JunctionReference.JunctionReference) == guid then
                levers[#levers + 1] = candidate
            end
        end
        return levers
    end

    -- Where a switch is, only its levers say: without one nothing here can tell what stands on it.
    local function assert_clear(levers, clearance, checked)
        if #levers == 0 then return end
        local pc = FindFirstOf("TS2PrototypePlayerController")
        local origin = StaticFindObject("/Script/Engine.Default__GameplayStatics"):GetWorldOriginLocation(pc)
        for _, comp in ipairs(checked or api.components()) do
            local owner = api.owner_of(comp)
            if valid(owner) and not (owner.IsActorBeingDestroyed and owner:IsActorBeingDestroyed()) then
                local far = comp:GetPosition() -- vehicles answer in far coordinates, the lever in either
                for _, each in ipairs(levers) do
                    local at = each:GetJunctionLocation()
                    local d = math.min(distance(far, at, origin), distance(far, at, { X = 0, Y = 0, Z = 0 }))
                    assert(d > (clearance or CLEAR), string.format("a vehicle stands %.0f m from the switch", d))
                end
            end
        end
    end

    -- Network objects live for the level. Levers stream in and out, never cache those.
    local cache
    local function check_session(session)
        local pc = FindFirstOf("TS2PrototypePlayerController")
        if not valid(pc) or session ~= string.format("%s@%d", pc:GetFName():ToString(), TSWMPSession) then
            cache = nil
            error("switch session changed")
        end
    end

    function commands.jids(session)
        check_session(session)
        local nodes, _, counts, kinds = junctions()
        local ids = {}
        for guid in pairs(nodes) do
            if counts[guid] == 1 then ids[#ids + 1] = guid else nodes[guid] = nil end
        end
        table.sort(ids)
        cache = { session = session, ids = ids, nodes = nodes, kinds = kinds }
        log("jids: " .. (#ids == 0 and "-" or table.concat(ids, ",")))
    end

    local function cached(session)
        check_session(session)
        assert(cache and cache.session == session, "refresh jids")
        return cache
    end

    local function position(junction)
        if junction.bIsTransitioning then return nil end
        local state = math.tointeger(junction.CurrentState)
        if state and state >= 0 and state <= 3 then return state end
    end

    local function sample(net)
        local states = {}
        for i, guid in ipairs(net.ids) do
            local node = net.nodes[guid]
            if not valid(node) then cache = nil error("refresh jids") end
            states[i] = tostring(position(node) or "x")
        end
        return #states == 0 and "-" or table.concat(states)
    end

    -- More restrictive than an ordinary dispatcher command. Check every loaded
    -- car, including unoccupied kinematic copies. Unknown speed is not zero.
    local function stopped()
        -- A freshly loaded map may still be empty: creating a remote copy
        -- may itself require READY. An enumeration failure must block instead.
        local cars = {}
        for _, comp in ipairs(api.components(true)) do
            assert(valid(comp), "invalid vehicle component")
            if not comp:GetFullName():find("Default__", 1, true) then
                local owner = api.owner_of(comp)
                assert(valid(owner), "unknown vehicle")
                if not owner:GetFullName():find("Default__", 1, true) then
                    assert(not owner:IsActorBeingDestroyed(), "vehicle unloading")
                    local v = tonumber(comp:GetForwardsVelocity())
                    assert(v and math.abs(v) < 0.02, "vehicle moving or unknown speed")
                    cars[#cars + 1] = comp
                end
            end
        end
        return cars
    end

    function commands.jstates(session, token)
        local net = cached(session)
        net.baseline = nil
        local states = sample(net)
        if not token then return log("jstates: " .. states) end
        if not states:find("x", 1, true) and pcall(stopped) then
            net.baseline = { token = token, states = states, at = os.clock() }
        end
        log("jstates: " .. states .. (net.baseline and " stopped" or " busy"))
    end

    function commands.jalign(session, token, ...)
        local net = cached(session)
        local base = net.baseline
        net.baseline = nil
        assert(base and base.token == token and os.clock() - base.at < 0.8, "expired sample")
        assert(sample(net) == base.states, "switch layout changed")
        local cars = stopped()
        local args, seen, requests = {...}, {}, {}
        assert(#args >= 2 and #args <= 6 and #args % 2 == 0, "bad junction list")
        -- Validate the entire batch in one game-thread call, before any throw.
        -- No direct network-object writes for a joining game's defaults.
        for i = 1, #args, 2 do
            local guid, target = args[i], math.tointeger(tonumber(args[i + 1]))
            local node = net.nodes[guid]
            assert(valid(node) and not seen[guid], "missing or duplicate switch")
            seen[guid] = true
            local now = position(node)
            assert(now and target and target >= 0 and target <= 3 and now ~= target, "invalid alignment")
            assert(#node.JctLocks == 0, "switch locked")
            local levers = levers_of(guid)
            assert(#levers > 0, "lever not loaded")
            for _, lever in ipairs(levers) do
                assert(lever:IsJunctionLocked() == 0 and not lever:IsTransitioningState(), "locked or moving")
                assert(lever:GetJunctionState() == now and target < lever:GetJunctionStateCount(), "lever disagrees")
            end
            assert_clear(levers, CLEAR, cars)
            requests[#requests + 1] = {lever = levers[1], target = target}
        end
        for _, req in ipairs(requests) do req.lever:TransitionToState(req.target) end
        log("jalign: requested " .. #requests)
    end

    function commands.jset(session, guid, state)
        local net = cached(session)
        local node = net.nodes[guid]
        assert(valid(node), "missing switch")
        state = math.tointeger(tonumber(state))
        assert(state and state >= 0 and state <= 3, "bad state")
        local now = position(node)
        if now == state then return log("jset: already " .. guid .. " " .. state) end
        assert(now, "moving or unknown state")
        assert(#node.JctLocks == 0, "switch locked")
        local levers = levers_of(guid)
        local lever = levers[1]
        if lever then
            assert(state < lever:GetJunctionStateCount(), "no such state")
            assert(lever:IsJunctionLocked() == 0 and not lever:IsTransitioningState(), "locked or moving")
            assert_clear(levers, 15) -- approximate centre-to-junction distance in metres
            lever:TransitionToState(state)
        else
            local limits = { Turnout = 2, DoubleSlip = 4, SingleSlip = 3, SwitchCrossing = 2 }
            local max_state = limits[net.kinds[guid]]
            assert(max_state and state < max_state, "waiting for a lever")
            node.CurrentState, node.TargetState = state, state
        end
        log("jset: " .. (lever and "lever " or "direct ") .. guid .. " " .. state)
    end

    -- poke <guid> <current> <target> [force]: write where a switch stands into the network's own object, for
    -- one the game has no lever loaded for. Nothing knows whether a train stands on such a one, so only far.
    -- "force" writes one that has a lever too (to see what a train does with a written switch).
    function commands.poke(guid, current, target, force)
        local usage = "poke <guid> <current> <target> [force]"
        current = assert(tonumber(current), usage)
        target = assert(math.tointeger(tonumber(target)), usage)
        assert(force == nil or force == "force", usage)
        local junction = assert(junctions()[guid], "no switch " .. tostring(guid))
        local levers = levers_of(guid)
        assert(force or #levers == 0, "it has a lever: use switch")
        assert(not junction.bIsTransitioning, "the switch is still moving")
        assert(#junction.JctLocks == 0, "the switch is locked")
        assert_clear(levers)
        local was = state_of(junction)
        junction.CurrentState, junction.TargetState = current, target
        log(string.format("poke: %s was %s", guid, was))
    end

    -- switch <guid> <state>: ask the lever of that switch to move it. "toggle" instead of a state is what
    -- the game's own lever blueprint calls, the way a player moves it.
    function commands.switch(guid, state)
        local toggle = state == "toggle"
        if not toggle then state = assert(math.tointeger(tonumber(state)), "switch <guid> <state | toggle>") end
        local levers = levers_of(guid)
        local lever = assert(levers[1], "no lever loaded for " .. tostring(guid) .. ": stand nearer")
        assert(toggle or (state >= 0 and state < lever:GetJunctionStateCount()), "this switch has no such state")
        assert(lever:IsJunctionLocked() == 0, "the switch is locked")
        assert(not lever:IsTransitioningState(), "the switch is still moving")
        assert_clear(levers)
        local before = lever:GetJunctionState()
        if toggle then lever:ToggleJunctionState(true) else lever:TransitionToState(state) end
        log(string.format("switch: %s asked to %s, was %d", guid,
            toggle and "toggle" or ("go to " .. state), before))
    end
end
