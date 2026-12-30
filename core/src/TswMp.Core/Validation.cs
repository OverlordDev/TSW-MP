using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TswMp.Api;

namespace TswMp.Core;

internal static class Validation
{
    private static readonly Regex FormationRegex =
        new(@"\A(?:[A-Za-z0-9_]{1,32}|/[A-Za-z0-9_/.\-]{1,63})\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex AvatarPartRegex =
        new(@"\A[A-Za-z0-9_]{0,48}\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static bool Identifier(string value) => value is { Length: > 0 and <= 64 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    internal static bool Text(string value, int maxRunes = 180, int maxBytes = 720)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2 * maxRunes ||
            Encoding.UTF8.GetByteCount(value) > maxBytes) return false;
        int count = 0;
        for (int i = 0; i < value.Length;)
        {
            if (!Rune.TryGetRuneAt(value, i, out var rune) || ++count > maxRunes ||
                Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
            i += rune.Utf16SequenceLength;
        }
        return true;
    }

    internal static bool Formation(string name) => name is { Length: > 0 and <= 64 } and not ("gone" or "clear")
        && FormationRegex.IsMatch(name);

    internal static bool Rail(RailPosition rail) => rail.Ribbon != Guid.Empty
        && double.IsFinite(rail.Fraction) && rail.Fraction is >= 0 and <= 1 && rail.Direction <= 1;

    internal static bool Geo(GeoPosition geo) =>
        double.IsFinite(geo.Latitude) && double.IsFinite(geo.Longitude) &&
        geo.Latitude is >= -90 and <= 90 && geo.Longitude is >= -180 and <= 180;

    internal static bool Newer(uint current, uint previous) =>
        unchecked(current - previous) is > 0 and < 0x80000000u;

    internal static bool Avatar(AvatarAppearance? appearance) =>
        appearance == null || (Enum.IsDefined(appearance.Gender) &&
            appearance.Head != null && appearance.Hair != null &&
            AvatarPartRegex.IsMatch(appearance.Head) && AvatarPartRegex.IsMatch(appearance.Hair));

    internal static bool KnownField(IReadOnlyDictionary<string, ITrainProfile> profiles, string formation,
        CabField field, ushort value, bool shared) =>
        profiles.TryGetValue(formation, out var profile) &&
        profile.SupportsCabField(field, shared) &&
        profile.IsValidCabValue(field, value);

    internal static bool Door(DoorState d, bool allowMissing)
    {
        if (d.IsMissing) return allowMissing;
        return (byte)d.State <= 2 && (byte)d.Target <= 2 && (byte)d.Lock <= 3;
    }

    internal static bool DoorSnapshot(IReadOnlyDictionary<string, ITrainProfile> profiles, string formation,
        DoorSnapshot snapshot, bool cabDoors)
    {
        if (snapshot.Doors.IsDefaultOrEmpty || !profiles.TryGetValue(formation, out var profile)) return false;
        bool supported = cabDoors
            ? profile.SupportsCabDoors(snapshot.Profile, snapshot.Doors.Length)
            : profile.SupportsPassengerDoors(snapshot.Profile, snapshot.Doors.Length);
        if (!supported) return false;
        bool anyKnown = false;
        foreach (var d in snapshot.Doors)
        {
            if (!Door(d, allowMissing: !cabDoors)) return false;
            if (!d.IsMissing) anyKnown = true;
        }
        return anyKnown;
    }

    internal static bool ExteriorLights(IReadOnlyDictionary<string, ITrainProfile> profiles, string formation,
        ExteriorLightState lights)
    {
        if (lights.Values.IsDefaultOrEmpty || !profiles.TryGetValue(formation, out var profile)) return false;
        if (!profile.SupportsExteriorLights(lights.Profile, lights.Values.Length)) return false;
        foreach (ushort v in lights.Values)
            if (v > 10000) return false;
        return true;
    }

    internal static bool Destinations(IReadOnlyDictionary<string, ITrainProfile> profiles, string formation,
        DestinationState state)
    {
        if (state.Cars.IsDefaultOrEmpty || !profiles.TryGetValue(formation, out var profile)) return false;
        if (!profile.SupportsDestinations(state.Profile, state.Cars.Length)) return false;
        foreach (var car in state.Cars)
            if (car.DestinationId > Br422.MaxDestinationId) return false;
        return true;
    }

    internal static bool Environment(WorldEnvironment env) =>
        Time(env.Time) && Weather(env.Weather);

    internal static bool Time(WorldTime t) =>
        t.DayOfYear is >= 1 and <= 366 &&
        double.IsFinite(t.TimeOfDaySeconds) && t.TimeOfDaySeconds is >= 0 and < 86400 &&
        float.IsFinite(t.TimeScale) && t.TimeScale is >= 0 and <= 60;

    internal static bool Weather(WeatherState w) =>
        Unit(w.Clouds) && Unit(w.Precipitation) && Unit(w.Fog) && Unit(w.Wetness) && Unit(w.Snow) &&
        float.IsFinite(w.WindStrength) && w.WindStrength is >= 0 and <= 100 &&
        float.IsFinite(w.WindDirection) && w.WindDirection is >= -360 and <= 360 &&
        float.IsFinite(w.TemperatureC) && w.TemperatureC is >= -60 and <= 60 &&
        (w.Preset == null || Text(w.Preset, 64, 64));

    private static bool Unit(float v) => float.IsFinite(v) && v is >= 0f and <= 1f;

    internal static bool SignalMeta(short routeIndex, SignalOccupation occupation, short axleCount)
    {
        if (routeIndex < -1) return false;
        if (!Enum.IsDefined(occupation)) return false;
        if (occupation == SignalOccupation.Unknown && axleCount == -1) return true;
        return routeIndex >= 0 && (sbyte)occupation is >= 0 and <= 2 && axleCount >= 0;
    }
}
