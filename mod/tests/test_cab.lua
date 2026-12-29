-- In-memory vehicle, no connection to TSW.
local controls, commands, lines = {}, {}, {}
local busy, mine, count, away = false, "BR146", 0, 5
FName = function(key) return key end
local v = {comp={GetAddress=function() return 20 end}, owner={}}
function v.owner:GetFullName() return "BR146" end
function v.owner:FindVirtualHIDComponent(name)
    if name == "Blind_BL" then return nil end
    if name:match("^CabDoor") and not controls[name] then
        -- As measured in the game: locked and closed when it appears; Open and Close do nothing while
        -- locked or when the position is already there; a written position changes neither target nor lock.
        controls[name] = {
            value = 0, target = 0, locked = true, ticking = false,
            GetNormalisedInputValue = function(self) return self.value end,
            SetNormalisedInputValue = function(self, n) self.value = n self.ticking = false end,
            IsComponentTickEnabled = function(self) return self.ticking end,
            IsTransitioning = function(self) return self.value ~= self.target end,
            Unlock = function(self) self.locked = false end,
            Go = function(self, to)
                if self.locked or self.value == to then return end
                self.target, self.ticking = to, true
                count = count + 1
            end,
            Open = function(self, how) assert(how == 0) self:Go(1) end,
            Close = function(self) self:Go(0) end,
            Hand = function(self) -- what a press does
                if self.target == 1 and self.value == 1 then self:Go(0) return true end
                if self.target == 0 and self.value == 0 then self.locked = false self:Go(1) return true end
                return false
            end,
            BeginIncreaseDigital = function(self) return self:Hand() end,
            EndChanging = function() return true end,
            Arrive = function(self) self.value, self.ticking = self.target, false end,
        }
    end
    controls[name] = controls[name] or {
        value = 0,
        GetNormalisedInputValue = function(self) return self.value end,
        SetNormalisedInputValue = function(self, n) self.value = n count = count + 1 end,
    }
    return controls[name]
end
local k = {car={id="copy",comp=v.comp}, cars={v}, multi=true, seen=100}
local kin_table = {copy=k}
local restore = assert(loadfile("cab.lua"))()(commands, {
    valid=function(o) return o ~= nil end, log=function(s) lines[#lines+1] = s end,
    kin=kin_table, lookup=function(id) assert(id=="copy") return v end,
    class_of=function() return "RVM_TTC_BR146_C" end, now=function() return 100.1 end,
    player_vehicle=function() return mine,true end, unsafe_set=function() return busy or mine end,
    each_vehicle=function() return {v} end, guid=function() return "copy" end,
    player_at=function() return 0 end, distance=function() return away end,
})
commands.cabread("copy")
local line=lines[1]:match("cabread: copy (.+)")
local values={}
for n in line:gmatch("%d+") do values[#values+1]=n end
assert(#values==42 and values[11]=="65535" and count==0)
values[1],values[14],values[33] = 10000,5000,1200
local frame=table.concat(values,",")
assert(not pcall(commands.cabapply,"copy",frame))
mine = nil
assert(not pcall(commands.cabread,"copy"))
assert(not pcall(commands.cabapply,"copy",frame .. ",0"))
assert(not pcall(commands.cabapply,"other",frame))
busy=true
assert(not pcall(commands.cabapply,"copy",frame))
busy=false
k.seen = 95
assert(not pcall(commands.cabapply,"copy",frame))
k.seen = 100
assert(count==0)
commands.cabapply("copy",frame)
local fl = controls.CabDoor_FL
assert(count==3 and fl.value==0 and fl.target==1 and not fl.locked and controls.HeadlightBrightness_B.value==.5)
commands.cabapply("copy",frame) -- still opening: asked again, nothing jumps
assert(fl.value==0 and fl.target==1)
fl:Arrive()
count=3
assert(controls.Throttle_F.value==.12)
commands.cabapply("copy",frame)
assert(count==3)
mine="BR146"
restore(k)
assert(count==3)
mine=nil
restore(k)
assert(count==4 and controls.Throttle_F.value==0)
-- On foot: a train nobody drives. Only doors and lights, never the driving handles.
lines = {}
commands.cabnear()
local near = lines[1]:match("^cabnear: copy/(.+)$")
local _, commas = near:gsub(",", "")
assert(commas == 41 and near:match("^10000,") and count == 4)
away = 41
commands.cabnear()
assert(lines[2] == "cabnear: -")
away = 5
mine = "BR146"
commands.cabnear()
assert(lines[3] == "cabnear: -")
local set = "0" .. ("," .. 65535):rep(28) .. ",700"
local function put(door, value)
    commands.cabset("copy", ("65535,"):rep(door - 1) .. value .. (",65535"):rep(30 - door))
    return lines[#lines]
end
-- Anybody's hand: with or without a driver, on the player's own train and on a driver's copy.
assert(not pcall(commands.cabset, "copy", set .. ",0"))
assert(not pcall(commands.cabset, "copy", (set:gsub("700", "10001"))))
assert(not pcall(put, 1, 5000)) -- a door is open or closed
assert(count == 4 and fl.value == 1 and fl.target == 1)
commands.cabset("copy", set)
assert(lines[#lines] == "cabset: copy written=2 failed=0" and count == 6)
assert(fl.value == 1 and fl.target == 0 and controls.WiperSwitch_B.value == .07 and controls.Throttle_F.value == 0)
fl:Arrive()
commands.cabset("copy", set)
assert(lines[#lines] == "cabset: copy written=0 failed=0" and count == 6)
mine = nil
-- Opened by us, closed by a hand, and the other way round.
put(1, 10000) fl:Arrive()
assert(fl:Hand() and fl.target == 0) fl:Arrive()
assert(fl:Hand() and fl.target == 1) fl:Arrive()
put(1, 0) fl:Arrive()
assert(fl.value == 0 and fl:Hand())
fl:Arrive()
-- What an older build left behind: open for the eye, closed and locked for the game.
local br = controls.CabDoor_BR
br.value, br.target, br.locked, br.ticking = 1, 0, true, false
assert(not br:Hand())
put(4, 10000) assert(br.value == 1 or br.target == 1)
if br.ticking then br:Arrive() end
assert(br.value == 1 or (put(4, 10000) and br.target == 1)) if br.ticking then br:Arrive() end
assert(br.value == 1 and br.target == 1 and br:Hand()) br:Arrive()
br.value, br.target, br.locked = 1, 0, true
put(4, 0) if br.ticking then br:Arrive() end
assert(br.value == 0 and br.target == 0 and br:Hand()) br:Arrive()
br.value, br.target, br.ticking = .4, 1, false -- stopped halfway
put(4, 10000) if br.ticking then br:Arrive() end
assert(br.value == 1 and br.target == 1)
FindFirstOf = function() return {} end
commands.door("copy", "CabDoor_BR", "press")
assert(lines[#lines]:find("took=true") and br.target == 0)
assert(not pcall(commands.door, "copy", "Throttle_F", "press"))
io.write("PASS\n")
