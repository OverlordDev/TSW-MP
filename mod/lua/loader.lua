-- TSW:MP loader. This file is installed into the game once and never edited there.
-- The logic lives in the project folder, so it can be fixed and reloaded while the game runs.
-- Both globals are written at the top of the installed copy by install.ps1 -Action stage.
local SOURCE, RUN = TSWMP_SOURCE, TSWMP_RUN_DIR

local function say(text)
    local line = os.date("%H:%M:%S ") .. "loader: " .. text
    print("[TSWMP] " .. line .. "\n")
    local f = io.open(RUN .. "mod.log", "a")
    if f then f:write(line, "\n") f:close() end
end

local mod, idle = nil, 0

local function load_mod()
    local chunk, err = loadfile(SOURCE)
    local ok, result = false, err
    if chunk then ok, result = pcall(chunk) end
    if not ok then
        say("load failed, keeping previous: " .. tostring(result))
        return
    end
    if mod then mod.revert_all() end
    mod = result
end

local function step()
    if mod then
        local ok, action = pcall(mod.step)
        if not ok then say("step failed: " .. tostring(action))
        elseif action == "reload" then load_mod() end
    else
        idle = idle + 1
        if idle >= 160 then idle = 0 load_mod() end
    end
    return false
end

load_mod()
if LoopInGameThreadWithDelay then
    LoopInGameThreadWithDelay(12, step)
else
    LoopAsync(12, function() ExecuteInGameThread(step) return false end)
end
