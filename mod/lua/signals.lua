-- Read loaded signal actors only. The game dispatcher owns the aspect and route.
-- Do not retain streamed objects between calls or interpret missing data as clear.
return function(commands, api)
    local valid, hex = api.valid, api.guid_text
    local function point(a)
        local v = a:K2_GetActorLocation()
        return v.X, v.Y, v.Z
    end
    local function read(c)
        local ref = c.SignalPropertyReference
        local ribbon, guid = hex(ref.RibbonReference), hex(ref.PropertyReference)
        if not ribbon or not guid or not ribbon:find("[^0]") or not guid:find("[^0]") then return end
        local aspect = c:GetSignalAspect()
        if not valid(aspect) then return end
        local name = aspect:GetFName():ToString()
        if not name:match("^[%w_]+$") or #name > 32 then return end
        local out = {}
        if not c:GetSignalModel(out) then return end
        local m = out.SignalModel
        if not valid(m) or m:GetFullName():find("Default__", 1, true) then return end
        local id = m.SignalID:ToString():gsub("[^%w_,-]", "_"):sub(1, 48)
        local ix, occ, count = m:GetSignalAssignedRouteIndex(), -1, -1
        if ix >= 0 then
            local a, b, other = {}, {}, {}
            if m:GetSignalAssignedRouteOccupancyState(a, b, other) and
               type(a.OutOccupancyState) == "number" and type(b.OutTotalOccupationCount) == "number" then
                occ, count = a.OutOccupancyState, b.OutTotalOccupationCount
            end
        end
        return ribbon .. guid, string.format("%s/%s/%s/%d/%d/%d/%s",
            ribbon, guid, name, ix, occ, count, id ~= "" and id or "-")
    end

    function commands.signals(session)
        local pc = FindFirstOf("TS2PrototypePlayerController")
        assert(valid(pc) and session == string.format("%s@%d", pc:GetFName():ToString(), TSWMPSession),
               "signal session changed")
        local pawn = pc:GetDriverPawn()
        assert(valid(pawn), "no driver pawn")
        local x, y, z = point(pawn)
        local nearby = {}
        for _, c in ipairs(FindAllOf("NetworkSignalComponent") or {}) do
            if valid(c) and not c:GetFullName():find("Default__", 1, true) then
                local owner = c:GetOwner()
                if valid(owner) and not owner:IsActorBeingDestroyed() then
                    local a,b,h = point(owner)
                    nearby[#nearby+1] = { c=c, d=(a-x)^2+(b-y)^2+(h-z)^2 }
                end
            end
        end
        table.sort(nearby, function(a,b) return a.d < b.d end)
        local seen, rows = {}, {}
        for _, item in ipairs(nearby) do
            local ok, key, row = pcall(read, item.c)
            if ok and key and not seen[key] then
                seen[key], rows[#rows+1] = true, row
                if #rows == 16 then break end
            end
        end
        api.log("signals: " .. (#rows > 0 and table.concat(rows, " ") or "-"))
    end
end
