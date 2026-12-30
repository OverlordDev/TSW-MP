using System.Globalization;
using System.Text.RegularExpressions;

namespace TswMp.Client;

/// <summary>WGS84 Zone 32N transverse Mercator local projection.</summary>
public static class GeoProjection
{
    private static readonly Regex FwdRegex =
        new(@" fwd=(-?[\d.]+),(-?[\d.]+)", RegexOptions.Compiled);

    private static readonly Dictionary<string, (double Lat, double Lon, double Reach)> InitialOrigins = new(StringComparer.Ordinal)
    {
        ["E006B2E642D2A39979B223AED16FCAA4"] = (51.11733712108, 6.22391471067, 100.0),
        ["DE0E54984E5ED2D8C451539E1A78FBF8"] = (51.11743854413, 6.22391193150, 65.0),
    };

    public static bool IsTrainingArea((double Lat, double Lon) p) =>
        p.Lat is > 51.05 and < 51.19 && p.Lon is > 6.10 and < 6.35;

    public static bool IsSurveyed((double Lat, double Lon) p) =>
        IsTrainingArea(p) || (p.Lat is > 51.18 and < 51.43 && p.Lon is > 7.00 and < 7.58);

    public static (double East, double North) Flat((double Lat, double Lon) a, (double Lat, double Lon) b)
    {
        double lat = DegToRad((a.Lat + b.Lat) * 0.5);
        double dlon = DegToRad(b.Lon - a.Lon);
        double dlat = DegToRad(b.Lat - a.Lat);
        if (!(IsSurveyed(a) && IsSurveyed(b)))
            return (dlon * 6371000.0 * Math.Cos(DegToRad(a.Lat)), dlat * 6371000.0);

        const double e2 = 0.0066943799901413165;
        double cosLat = Math.Cos(lat);
        double sinLat = Math.Sin(lat);
        double w = 1.0 - e2 * sinLat * sinLat;
        double n = 6378137.0 / Math.Sqrt(w);
        double m = n * (1.0 - e2) / w;
        double aLon = DegToRad((a.Lon + b.Lon) * 0.5 - 9.0) * cosLat;
        double grid = 0.9996 * (1.0 + 0.5 * aLon * aLon * (1.0 + e2 / (1.0 - e2) * cosLat * cosLat));
        return (dlon * cosLat * n * grid, dlat * m * grid);
    }

    public static double Distance((double Lat, double Lon) a, (double Lat, double Lon) b)
    {
        var (east, north) = Flat(a, b);
        return Math.Sqrt(east * east + north * north);
    }

    public static (double X, double Y)? Axis(string line, (double Lat, double Lon) here)
    {
        var m = FwdRegex.Match(line);
        if (!m.Success || !IsSurveyed(here)) return null;
        double x = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        double y = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        double len = Math.Sqrt(x * x + y * y);
        if (len is <= 0.9 or >= 1.1) return null;
        double yaw = Math.Atan2(y, x) + DegToRad(here.Lon - 9.0) * Math.Sin(DegToRad(here.Lat));
        return (Math.Cos(yaw), -Math.Sin(yaw));
    }

    public static (double X, double Y)? InitialAxis(string vehicle, (double Lat, double Lon) here)
    {
        if (!InitialOrigins.TryGetValue(vehicle, out var origin)) return null;
        var (east, north) = Flat((origin.Lat, origin.Lon), here);
        double hx = Math.Cos(0.06116), hy = Math.Sin(0.06116);
        double along = east * hx + north * hy;
        double side = Math.Abs(east * hy - north * hx);
        return along >= -origin.Reach && along <= 2.0 && side < 0.35 ? (hx, hy) : null;
    }

    private static double DegToRad(double deg) => deg * (Math.PI / 180.0);
}
