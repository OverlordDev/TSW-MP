// TSW7 build 27382530, UE4SS / Lua 5.4, game thread only.
// Sets the speed of an empty kinematic set through its master car; the game then moves every car
// along the rails by itself.
// No direct rail step, a road-speed limit, and errors are returned instead of raised
// (an error thrown from this DLL's own Lua copy through the host's Lua is not something to rely on).
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cstdint>
#include <cmath>
#include <cstdio>
#include <cstring>
#include "lua.hpp"

using Addr = uintptr_t;
using U = uint32_t;

static const double MAX_WRITE = 41.0;    // m/s, the mod keeps its own lower limit
static const double MAX_PRESENT = 43.0;  // m/s: faster than this and we do not touch it

// Class 323 has a fixed master ID. Generated WPH sets require a live consist check.
// Ordinary kinematic masters (state 1 / mode 2) are identified by their live RailVehicleID.
static constexpr char STOCK_323_PTS[] = "AA49275F4466E64ED8815292809F9C12";

template <class T> static T get(Addr a) { T bits; memcpy(&bits, (void*)a, sizeof(T)); return bits; }

static Addr game() {
    const auto b = (Addr)GetModuleHandleW(nullptr);
    if (!b || get<U>(b + 0x3c) != 0x1f0 || get<U>(b + 0x1f0 + 8) != 0x6b1ff47f ||
        get<U>(b + 0x1f0 + 0x50) != 0x593c000) return 0;
    return b;
}

struct Sample {
    int mode, state, role;
    U flags, sel, geom;
    double x, y, z, fx, fy, fz, v, target, effort;
};

static const char* inspect(Addr c, const char* expected, Sample* s) {
    __try {
        const Addr b = game();
        if (!b) return "wrong executable";
        if (!c || (c & 7)) return "invalid vehicle";
        if (get<Addr>(c + 0xb0) != b + 0x3eb28e8 || get<Addr>(c + 0xb8) != b + 0x3eb2998) return "wrong component";
        char guid[33];
        sprintf_s(guid, "%08X%08X%08X%08X", get<U>(c + 0xf0), get<U>(c + 0xf4), get<U>(c + 0xf8), get<U>(c + 0xfc));
        if (memcmp(guid, expected, 32)) return "wrong RailVehicleID";
        s->state = get<BYTE>(c + 0xdc4);
        s->mode = get<BYTE>(c + 0xdc5);
        s->role = get<BYTE>(c + 0x9b8);
        s->flags = get<U>(c + 0x9cc);
        s->sel = get<U>(c + 0xa34);
        s->geom = get<U>(c + 0x66c);
        const Addr pose = c + 0x518 + 0x70 * (s->geom & 1);
        s->x = get<double>(pose + 0x28);
        s->y = get<double>(pose + 0x30);
        s->z = get<float>(pose + 0x38);
        s->fx = get<float>(pose);
        s->fy = get<float>(pose + 4);
        s->fz = get<float>(pose + 8);
        s->v = get<float>(c + 0x9d8 + 32 * (s->sel & 1));
        s->target = get<float>(c + 0x9bc);
        s->effort = get<float>(c + 0x9c0);
        if (!std::isfinite(s->x) || !std::isfinite(s->y) || !std::isfinite(s->z) ||
            !std::isfinite(s->v) || !(std::fabs(s->fx*s->fx + s->fy*s->fy + s->fz*s->fz - 1) < 0.02))
            return "invalid pose or velocity";
        return nullptr;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return "unavailable component"; }
}

static const char* store(Addr c, U sel, float q) {
    __try {
        // both velocity buffers; the integrator's scratch value is left alone
        *reinterpret_cast<volatile float*>(c + 0x9d8 + 32 * (sel & 1)) = q;
        *reinterpret_cast<volatile float*>(c + 0x9d8 + 32 * (1 - (sel & 1))) = q;
        return nullptr;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return "unavailable component"; }
}

static int fail(lua_State* L, const char* why) {
    lua_pushnil(L);
    lua_pushstring(L, why);
    return 2;
}

static DWORD gameThread = 0;

// The id comes from the local actor, never from a network-supplied address.
// Bind each read and write to the exact GUID captured when arming the set.
static bool arguments(lua_State* L, Addr* c, const char** id, int index = 1) {
    int isAddress = 0;
    *c = (Addr)lua_tointegerx(L, index, &isAddress);
    if (!isAddress || lua_type(L, index + 1) != LUA_TSTRING) return false;
    size_t len = 0;
    *id = lua_tolstring(L, index + 1, &len);
    if (len != 32) return false;
    bool nonzero = false;
    for (size_t i = 0; i < len; ++i) {
        const char x = (*id)[i];
        if (!((x >= '0' && x <= '9') || (x >= 'A' && x <= 'F'))) return false;
        nonzero |= x != '0';
    }
    return nonzero;
}

static int snapshot(lua_State* L) {
    Addr c;
    const char* id;
    Sample s{};
    if (!arguments(L, &c, &id)) return fail(L, "bad arguments");
    if (auto e = inspect(c, id, &s)) return fail(L, e);
    if (!gameThread) gameThread = GetCurrentThreadId();
    if (GetCurrentThreadId() != gameThread) return fail(L, "not the game thread");
    lua_createtable(L, 0, 16);
#define FIELD(k) lua_pushnumber(L, (lua_Number)s.k); lua_setfield(L, -2, #k)
    FIELD(mode); FIELD(state); FIELD(role); FIELD(flags);
    FIELD(x); FIELD(y); FIELD(z); FIELD(fx); FIELD(fy); FIELD(fz); FIELD(v); FIELD(target); FIELD(effort);
#undef FIELD
    return 1;
}

// Lua resolves the exact WPH classes and membership before arming. Arguments
// 4..N are the live address and ID of each OTHER car in front-to-back order.
// Both verified formations have their physics master in the second car.
static bool wphSet(lua_State* L, const Sample& master) {
    const int argc = lua_gettop(L);
    if (argc != 9 && argc != 23) return false;
    const bool emu = argc == 9;
    const int count = emu ? 4 : 11;
    Sample previous = master;
    for (int i = 0; i < count; ++i) {
        if (i == 1) continue;
        Addr addr;
        const char* id;
        Sample s{};
        const int index = (i == 0) ? 4 : 4 + (i - 1) * 2;
        if (!arguments(L, &addr, &id, index) || inspect(addr, id, &s)) return false;
        const bool end = i == 0 || i == count - 1;
        if (s.role != 2 || s.state != (end ? 1 : 0) || s.mode != (end ? 2 : 3)) return false;
        const double expected = emu ? (i == 2 ? 15.77 : 15.59) : (i == 0 ? 15.48 : 12.04);
        const double dx = s.x - previous.x, dy = s.y - previous.y, dz = s.z - previous.z;
        const double along = (dx * previous.fx + dy * previous.fy + dz * previous.fz) * .01;
        const double facing = s.fx * previous.fx + s.fy * previous.fy + s.fz * previous.fz;
        if (std::fabs(std::sqrt(dx*dx + dy*dy + dz*dz) * .01 - expected) > 1.5 ||
            along * (i == 0 ? 1 : -1) < expected * .9 ||
            facing * (emu && i == 3 ? -1 : 1) < .9 || std::fabs(s.v) >= MAX_PRESENT) return false;
        if (i > 1) previous = s;
    }
    return true;
}

static int speed(lua_State* L) {
    Addr c;
    const char* id;
    int isNumber = 0;
    Sample s{};
    if (!arguments(L, &c, &id)) return fail(L, "bad arguments");
    const double q = lua_tonumberx(L, 3, &isNumber);
    if (!isNumber || !std::isfinite(q) || std::fabs(q) > MAX_WRITE) return fail(L, "speed rejected");
    if (auto e = inspect(c, id, &s)) return fail(L, e);
    if (!gameThread || GetCurrentThreadId() != gameThread) return fail(L, "not the game thread");
    if (s.role != 1) return fail(L, "not the master car");
    if (lua_gettop(L) > 3) {
        if (s.state != 0 || s.mode != 3 || !wphSet(L, s)) return fail(L, "WPH set changed");
    } else if (!((s.state == 1 && s.mode == 2) || (s.state == 0 && s.mode == 3 && !strcmp(id, STOCK_323_PTS))))
        return fail(L, "not kinematic");
    if (!(s.flags & 1) || !(std::fabs(s.target) < 0.001) || !(std::fabs(s.effort) < 0.005))
        return fail(L, "not held with zero effort");
    if (!(std::fabs(s.v) < MAX_PRESENT)) return fail(L, "moving too fast");
    if (auto e = store(c, s.sel, (float)q)) return fail(L, e);
    lua_pushboolean(L, 1);
    return 1;
}

// Milliseconds of the Windows performance counter: the same clock the bridge stamps targets with.
static int clockms(lua_State* L) {
    LARGE_INTEGER count, frequency;
    QueryPerformanceCounter(&count);
    QueryPerformanceFrequency(&frequency);
    lua_pushnumber(L, (lua_Number)count.QuadPart * 1000.0 / (lua_Number)frequency.QuadPart);
    return 1;
}

extern "C" __declspec(dllexport) int luaopen_tswkin(lua_State* L) {
    const luaL_Reg functions[] = { {"snapshot", snapshot}, {"speed", speed}, {"ms", clockms}, {nullptr, nullptr} };
    luaL_newlib(L, functions);
    lua_pushinteger(L, 4);
    lua_setfield(L, -2, "api");
    return 1;
}
