using System.Text.Json;
using TswMp.Api;

namespace TswMp.Protocol;

public sealed record CarPlatformPosition(
    int Number,
    PlatformVisit? Centre,
    PlatformSide? LocalSide,
    string[] FacingPlatform,
    string[] Edge,
    string[] Unknown,
    bool CentreKnown);

/// <summary>
/// BR 422 4-car door-to-platform geometry helper.
/// Geometric estimate only; never treated as a door release command.
/// </summary>
public sealed class PassengerGeometry
{
    private sealed record DoorGeom(string Id, double XM, PlatformSide Side, double HalfWidthM);
    private sealed record CarGeom(bool Flipped, double OriginXM, DoorGeom[] Doors);

    private static readonly HashSet<string> ExpectedDoorIds =
        new(["FL", "FR", "ML", "MR", "BL", "BR"], StringComparer.Ordinal);

    private readonly CarGeom[] _cars;

    private PassengerGeometry(CarGeom[] cars) => _cars = cars;

    public static PassengerGeometry Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        if (root.GetProperty("build").GetString() != "27382530" ||
            root.GetProperty("formation").GetString() != "WPH_DB_422_4car_E")
            throw new FormatException("Unsupported BR 422 geometry configuration.");

        var carsJson = root.GetProperty("cars").EnumerateArray().ToArray();
        if (carsJson.Length != 4 ||
            carsJson[0].GetProperty("flipped").GetBoolean() ||
            carsJson[1].GetProperty("flipped").GetBoolean() ||
            carsJson[2].GetProperty("flipped").GetBoolean() ||
            !carsJson[3].GetProperty("flipped").GetBoolean())
            throw new FormatException("Unsupported BR 422 car flip configuration.");

        var cars = new CarGeom[4];
        for (int c = 0; c < 4; c++)
        {
            var carEl = carsJson[c];
            bool flipped = carEl.GetProperty("flipped").GetBoolean();
            double originX = carEl.GetProperty("origin_x_m").GetDouble();
            double sign = flipped ? -1.0 : 1.0;
            if (originX is <= -70.0 or >= 0.0)
                throw new FormatException("Invalid car origin.");

            var doorsJson = carEl.GetProperty("doors").EnumerateArray().ToArray();
            if (doorsJson.Length != 6)
                throw new FormatException("Incomplete BR 422 car doors.");

            var doors = new DoorGeom[6];
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            for (int d = 0; d < 6; d++)
            {
                var de = doorsJson[d];
                string id = de.GetProperty("id").GetString() ?? "";
                seenIds.Add(id);
                double localX = de.GetProperty("local_x_m").GetDouble();
                double x = de.GetProperty("x_m").GetDouble();
                double hw = de.GetProperty("half_width_m").GetDouble();
                string sideStr = de.GetProperty("side").GetString() ?? "";
                var side = sideStr == "left" ? PlatformSide.Left
                    : sideStr == "right" ? PlatformSide.Right
                    : throw new FormatException("Invalid door side.");

                bool expectedLeft = (id.Length >= 2 && id[1] == 'L') != flipped;
                var expectedSide = expectedLeft ? PlatformSide.Left : PlatformSide.Right;
                if (side != expectedSide || x is <= -70.0 or >= 0.0 || hw is <= 0.0 or >= 2.0 ||
                    Math.Abs(originX + sign * localX - x) >= 1e-5)
                    throw new FormatException("Invalid BR 422 door geometry.");

                doors[d] = new DoorGeom(id, x, side, hw);
            }
            if (!seenIds.SetEquals(ExpectedDoorIds))
                throw new FormatException("Missing expected BR 422 door IDs.");
            cars[c] = new CarGeom(flipped, originX, doors);
        }

        return new PassengerGeometry(cars);
    }

    public CarPlatformPosition[] Positions(StationIndex index, RailPosition point, double margin = 0.15)
    {
        if (!double.IsFinite(margin) || margin < 0)
            throw new ArgumentOutOfRangeException(nameof(margin));

        (bool Valid, PlatformVisit? Visit) Locate(double x)
        {
            var p = index.Advance(point, x);
            return p is { } pt ? (true, index.At(pt)) : (false, null);
        }

        var result = new CarPlatformPosition[_cars.Length];
        for (int i = 0; i < _cars.Length; i++)
        {
            var car = _cars[i];
            var (centreKnown, centre) = Locate(car.OriginXM);
            PlatformSide? side = centre?.Side;
            if (side.HasValue && car.Flipped)
                side = side.Value == PlatformSide.Left ? PlatformSide.Right : PlatformSide.Left;

            var alongside = new List<string>();
            var edge = new List<string>();
            var unknown = new List<string>();

            foreach (var door in car.Doors)
            {
                double w = door.HalfWidthM + margin;
                var p0 = Locate(door.XM - w);
                var p1 = Locate(door.XM);
                var p2 = Locate(door.XM + w);
                if (!p0.Valid || !p1.Valid || !p2.Valid)
                {
                    unknown.Add(door.Id);
                    continue;
                }
                var hits = new List<string>(3);
                foreach (var probe in new[] { p0.Visit, p1.Visit, p2.Visit })
                    if (probe != null && probe.Side == door.Side)
                        hits.Add(probe.Platform.Marker);

                if (hits.Count == 3 && hits[0] == hits[1] && hits[1] == hits[2])
                    alongside.Add(door.Id);
                else if (hits.Count > 0)
                    edge.Add(door.Id);
            }

            result[i] = new CarPlatformPosition(i + 1, centre, side, [.. alongside], [.. edge], [.. unknown], centreKnown);
        }
        return result;
    }
}
