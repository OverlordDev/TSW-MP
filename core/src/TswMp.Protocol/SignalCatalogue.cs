using System.IO.Compression;
using System.Text.Json;
using TswMp.Api;

namespace TswMp.Protocol;

public sealed record CatalogSignal(
    Guid Guid,
    Guid Ribbon,
    string SignalIdText,
    double Pos,
    bool TowardIncreasing,
    bool TowardDecreasing,
    bool TableValid)
{
    public SignalId Key => new(Ribbon, Guid);
}

public sealed record SignalRoute(
    int Index,
    bool Enabled,
    string RouteClass,
    Guid? NextSignal,
    Guid? NextRibbon,
    double DistanceM,
    string[] Sections,
    Guid[] Junctions);

public sealed record SignalAhead(CatalogSignal Signal, double DistanceM);

/// <summary>
/// Read-only exported signal and route catalogue joined to StationIndex's rail graph.
/// </summary>
public sealed class SignalCatalogue
{
    private readonly Dictionary<SignalId, CatalogSignal> _signals;
    private readonly Dictionary<Guid, Dictionary<int, SignalRoute>> _routes;
    private readonly Dictionary<Guid, List<CatalogSignal>> _byRibbon = [];

    public StationIndex Stations { get; }
    public IReadOnlyDictionary<SignalId, CatalogSignal> Signals => _signals;

    public SignalCatalogue(
        StationIndex stations,
        Dictionary<SignalId, CatalogSignal> signals,
        Dictionary<Guid, Dictionary<int, SignalRoute>> routes)
    {
        Stations = stations;
        _signals = signals;
        _routes = routes;
        foreach (var sig in _signals.Values)
        {
            if (!_byRibbon.TryGetValue(sig.Ribbon, out var list)) _byRibbon[sig.Ribbon] = list = [];
            list.Add(sig);
        }
        foreach (var list in _byRibbon.Values)
            list.Sort((a, b) => a.Pos.CompareTo(b.Pos));
    }

    public static SignalCatalogue Load(string path, StationIndex stations)
    {
        using Stream raw = File.OpenRead(path);
        using Stream stream = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(raw, CompressionMode.Decompress)
            : raw;
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        if (root.GetProperty("version").GetInt32() != 1)
            throw new FormatException("Unsupported signal catalogue version.");

        var signals = new Dictionary<SignalId, CatalogSignal>();
        foreach (var el in root.GetProperty("signals").EnumerateArray())
        {
            if (!GuidWire.TryParseHex32(el.GetProperty("guid").GetString(), out var guid) ||
                !GuidWire.TryParseHex32(el.GetProperty("ribbon").GetString(), out var ribbon))
                throw new FormatException("Invalid signal GUID.");
            double pos = el.GetProperty("pos").GetDouble();
            if (!double.IsFinite(pos) || pos is < 0.0 or > 1.0)
                throw new FormatException("Invalid signal position.");
            var sig = new CatalogSignal(
                guid,
                ribbon,
                el.GetProperty("signal_id").GetString() ?? "",
                pos,
                el.GetProperty("toward_increasing").GetBoolean(),
                el.GetProperty("toward_decreasing").GetBoolean(),
                el.GetProperty("table_valid").GetBoolean());
            if (!signals.TryAdd(sig.Key, sig))
                throw new FormatException("Duplicate signal key.");
        }
        if (signals.Count == 0)
            throw new FormatException("Empty signal catalogue.");

        var routes = new Dictionary<Guid, Dictionary<int, SignalRoute>>();
        foreach (var el in root.GetProperty("routes").EnumerateArray())
        {
            if (!GuidWire.TryParseHex32(el.GetProperty("signal").GetString(), out var sigGuid))
                throw new FormatException("Invalid route signal GUID.");
            int ix = el.GetProperty("index").GetInt32();
            bool enabled = el.GetProperty("enabled").GetBoolean();
            string routeClass = el.GetProperty("route_class").GetString() ?? "";
            Guid? nextSig = ParseOptionalGuid(el.GetProperty("next_signal"));
            Guid? nextRib = ParseOptionalGuid(el.GetProperty("next_ribbon"));
            double distM = el.GetProperty("distance_m").GetDouble();

            var secs = el.GetProperty("sections").EnumerateArray()
                .Select(s => s.GetString() ?? "")
                .ToArray();
            var juncs = new List<Guid>();
            foreach (var jEl in el.GetProperty("junctions").EnumerateArray())
            {
                if (GuidWire.TryParseHex32(jEl.GetString(), out var jg) && !juncs.Contains(jg))
                    juncs.Add(jg);
            }

            if (!routes.TryGetValue(sigGuid, out var byIndex))
                routes[sigGuid] = byIndex = [];
            var route = new SignalRoute(ix, enabled, routeClass, nextSig, nextRib, distM, secs, [.. juncs]);
            if (!byIndex.TryAdd(ix, route))
                throw new FormatException("Duplicate signal route index.");
        }

        return new SignalCatalogue(stations, signals, routes);

        static Guid? ParseOptionalGuid(JsonElement e)
        {
            if (e.ValueKind != JsonValueKind.String) return null;
            string? s = e.GetString();
            if (string.IsNullOrEmpty(s)) return null;
            return GuidWire.TryParseHex32(s, out var g) && g != Guid.Empty ? g : null;
        }
    }

    public CatalogSignal? GetSignal(Guid ribbon, Guid guid) =>
        _signals.TryGetValue(new SignalId(ribbon, guid), out var sig) ? sig : null;

    public CatalogSignal? GetSignal(SignalId key) =>
        _signals.TryGetValue(key, out var sig) ? sig : null;

    public IReadOnlyDictionary<int, SignalRoute> RoutesFrom(CatalogSignal signal) =>
        _routes.TryGetValue(signal.Guid, out var map) ? map : EmptyRoutes;

    private static readonly Dictionary<int, SignalRoute> EmptyRoutes = [];

    public List<(SignalRoute Route, Dictionary<Guid, byte> RequiredSwitches)> CompatibleRoutes(
        CatalogSignal signal, IReadOnlyDictionary<Guid, byte> switchStates,
        IReadOnlyDictionary<(string Node, Guid InRibbon), Guid>? confirmedPath = null)
    {
        var result = new List<(SignalRoute, Dictionary<Guid, byte>)>();
        if (!_signals.ContainsKey(signal.Key)) return result;

        var turnoutPath = confirmedPath ?? Stations.RouteFor(switchStates);
        foreach (var candidate in RoutesFrom(signal).Values)
        {
            if (!candidate.Enabled || !candidate.NextSignal.HasValue || !candidate.NextRibbon.HasValue ||
                candidate.DistanceM <= 0)
                continue;

            var required = new Dictionary<Guid, byte>(candidate.Junctions.Length);
            bool allKnown = true;
            foreach (var jGuid in candidate.Junctions)
            {
                if (!switchStates.TryGetValue(jGuid, out byte state) || state > 3)
                {
                    allKnown = false;
                    break;
                }
                required[jGuid] = state;
            }
            if (!allKnown) continue;

            byte[] dirs = signal.TowardIncreasing && signal.TowardDecreasing
                ? [0, 1]
                : signal.TowardIncreasing ? [0] : signal.TowardDecreasing ? [1] : [];

            foreach (byte dir in dirs)
            {
                var after = Stations.Advance(new RailPosition(signal.Ribbon, signal.Pos, dir), 0.02, turnoutPath);
                if (after is not { } afterPt) continue;
                var ahead = NextSignal(afterPt, turnoutPath, candidate.DistanceM + 5.0);
                if (ahead != null &&
                    ahead.Signal.Guid == candidate.NextSignal.Value &&
                    ahead.Signal.Ribbon == candidate.NextRibbon.Value &&
                    Math.Abs(ahead.DistanceM - candidate.DistanceM) <= 10.0)
                {
                    result.Add((candidate, required));
                    break;
                }
            }
        }
        return result;
    }

    public SignalAhead? NextSignal(
        RailPosition point,
        IReadOnlyDictionary<(string Node, Guid InRibbon), Guid>? route = null,
        double limit = 10000.0,
        double minDistance = 0.0)
    {
        if (!Stations.IsValid(point) || !double.IsFinite(limit) || limit < 0)
            throw new ArgumentException("Invalid signal search origin.", nameof(point));

        SignalAhead? best = null;
        foreach (var (ribbon, pos, dir, total, span) in Stations.Walk(point, limit, route))
        {
            double length = Stations.RailLength(ribbon);
            if (_byRibbon.TryGetValue(ribbon, out var sigs))
            {
                foreach (var sig in sigs)
                {
                    double offset;
                    if (dir == 0)
                    {
                        if (!sig.TowardIncreasing || sig.Pos < pos) continue;
                        offset = (sig.Pos - pos) * length;
                    }
                    else
                    {
                        if (!sig.TowardDecreasing || sig.Pos > pos) continue;
                        offset = (pos - sig.Pos) * length;
                    }
                    double distance = total + offset;
                    if (distance + 1e-7 < minDistance || distance > limit) continue;
                    if (best == null || distance < best.DistanceM)
                        best = new SignalAhead(sig, distance);
                }
            }
            if (best != null && best.DistanceM <= total + span)
                return best;
        }
        return best;
    }
}
