using System.Text.Json;
using TswMp.Api;

namespace TswMp.Protocol;

/// <summary>Stop detector.</summary>
public sealed class StopTracker
{
    public const double StopMps = 0.02;
    public const double DwellSeconds = 2.0;
    public const double ExitSeconds = 0.5;
    public const double MaxGapSeconds = 0.65;

    public readonly record struct StopEvent(bool IsArrival, string PlatformMarker, double ConfirmedAtSeconds);

    private double? _last;
    private string? _arrived;
    private string? _candidate;
    private double? _stoppedSince;
    private double? _outsideSince;

    public string? ArrivedMarker => _arrived;

    private void BreakContinuity()
    {
        _candidate = null;
        _stoppedSince = null;
        _outsideSince = null;
    }

    public StopEvent? Update(double nowSeconds, double speedMps, string? platformMarker, bool valid = true)
    {
        if (!double.IsFinite(nowSeconds) || (_last.HasValue && nowSeconds <= _last.Value))
            return null;
        if (_last.HasValue && nowSeconds - _last.Value > MaxGapSeconds)
            BreakContinuity();
        _last = nowSeconds;
        if (!valid || !double.IsFinite(speedMps) || platformMarker == "")
        {
            BreakContinuity();
            return null;
        }
        if (platformMarker == _arrived)
        {
            BreakContinuity();
            return null;
        }
        if (platformMarker == null || Math.Abs(speedMps) > StopMps)
        {
            _candidate = null;
            _stoppedSince = null;
        }
        else if (_candidate != platformMarker)
        {
            _candidate = platformMarker;
            _stoppedSince = nowSeconds;
        }

        if (_arrived != null)
        {
            _outsideSince ??= nowSeconds;
            if (nowSeconds - _outsideSince.Value < ExitSeconds) return null;
            string old = _arrived;
            _arrived = null;
            _outsideSince = null;
            return new StopEvent(IsArrival: false, old, nowSeconds);
        }

        if (_stoppedSince.HasValue && nowSeconds - _stoppedSince.Value >= DwellSeconds && _candidate != null)
        {
            _arrived = _candidate;
            BreakContinuity();
            return new StopEvent(IsArrival: true, _arrived, nowSeconds);
        }
        return null;
    }
}

/// <summary>Track-relative station/platform lookup.</summary>
public sealed partial class StationIndex
{
    private readonly record struct RailRow(double LengthM, string NodeA, string NodeB);
    private readonly record struct SegmentRow(PlatformInfo Platform, double A, double B, byte Dir, PlatformSide Side, double OffsetM);
    private readonly record struct TurnoutRow(Guid SwitchId, Guid Ingoing, Guid Outgoing, Guid Turnout);

    private readonly Dictionary<Guid, RailRow> _rails = [];
    private readonly Dictionary<string, List<(Guid Ribbon, byte End)>> _links = new(StringComparer.Ordinal);
    private readonly HashSet<string> _portals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TurnoutRow> _turns = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, SegmentRow> _parts = [];
    private readonly Dictionary<string, PlatformInfo> _byMarker = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, PlatformInfo> PlatformsByMarker => _byMarker;

    private StationIndex() { }

    public static StationIndex Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        if (root.GetProperty("version").GetInt32() != 1)
            throw new FormatException("Unsupported station index version.");

        var idx = new StationIndex();
        foreach (var prop in root.GetProperty("rails").EnumerateObject())
        {
            if (!GuidWire.TryParseHex32(prop.Name, out var ribbon)) throw new FormatException("Bad rail GUID.");
            var arr = prop.Value;
            double len = arr[0].GetDouble();
            string a = arr[1].GetString() ?? "";
            string b = arr[2].GetString() ?? "";
            if (!(len > 0) || !double.IsFinite(len) || string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || a == b)
                throw new FormatException("Bad rail row.");
            idx._rails[ribbon] = new RailRow(len, a, b);
            AddLink(idx._links, a, (ribbon, 0));
            AddLink(idx._links, b, (ribbon, 1));
        }

        if (root.TryGetProperty("portals", out var portals))
            foreach (var p in portals.EnumerateArray())
                if (p.GetString() is { } s) idx._portals.Add(s);

        if (root.TryGetProperty("turns", out var turns))
        {
            foreach (var prop in turns.EnumerateObject())
            {
                var v = prop.Value;
                if (!GuidWire.TryParseHex32(v.GetProperty("id").GetString(), out var sw) ||
                    !GuidWire.TryParseHex32(v.GetProperty("Ingoing").GetString(), out var ing) ||
                    !GuidWire.TryParseHex32(v.GetProperty("Outgoing").GetString(), out var outg) ||
                    !GuidWire.TryParseHex32(v.GetProperty("Turnout").GetString(), out var trn))
                    throw new FormatException("Bad turnout.");
                idx._turns[prop.Name] = new TurnoutRow(sw, ing, outg, trn);
            }
        }

        if (root.TryGetProperty("double_slips", out var slips))
            idx.LoadDoubleSlips(slips);
        if (root.TryGetProperty("single_slips", out var singleSlips))
            idx.LoadSingleSlips(singleSlips);
        if (root.TryGetProperty("crossings", out var crossings))
            idx.LoadCrossings(crossings);

        foreach (var item in root.GetProperty("platforms").EnumerateArray())
        {
            string marker = item.GetProperty("marker").GetString() ?? "";
            string station = item.GetProperty("station").GetString() ?? "";
            string number = item.GetProperty("number").GetString() ?? "";
            double lengthM = item.GetProperty("length_m").GetDouble();
            var c = item.GetProperty("centre");
            if (!GuidWire.TryParseHex32(c[0].GetString(), out var cRib))
                throw new FormatException("Bad platform centre.");
            var info = new PlatformInfo(marker, station, number, lengthM,
                new RailPosition(cRib, c[1].GetDouble(), (byte)c[2].GetInt32()));
            idx._byMarker[marker] = info;

            double offset = 0;
            foreach (var seg in item.GetProperty("segments").EnumerateArray())
            {
                if (!GuidWire.TryParseHex32(seg.GetProperty("ribbon").GetString(), out var rib))
                    throw new FormatException("Bad segment ribbon.");
                byte dir = (byte)seg.GetProperty("direction").GetInt32();
                var b = seg.GetProperty("bounds");
                double ba = b[0].GetDouble(), bb = b[1].GetDouble();
                var side = seg.GetProperty("side").GetString() == "left" ? PlatformSide.Left : PlatformSide.Right;
                idx._parts[rib] = new SegmentRow(info, ba, bb, dir, side, offset);
                offset += idx._rails[rib].LengthM * (bb - ba);
            }
        }

        return idx;

        static void AddLink(Dictionary<string, List<(Guid, byte)>> map, string node, (Guid, byte) link)
        {
            if (!map.TryGetValue(node, out var list)) map[node] = list = [];
            list.Add(link);
        }
    }

    public bool IsValid(RailPosition p) =>
        _rails.ContainsKey(p.Ribbon) && p.Fraction is >= 0 and <= 1 && p.Direction <= 1;

    public double RailLength(Guid ribbon) => _rails[ribbon].LengthM;

    public bool CoversTurnouts(IReadOnlyDictionary<Guid, byte> states) =>
        _turns.Values.All(t => states.TryGetValue(t.SwitchId, out byte state) && state <= 1) &&
        _slips.Keys.All(id => states.TryGetValue(id, out byte state) && state <= 3) &&
        _singleSlips.Keys.All(id => states.TryGetValue(id, out byte state) && state <= 2) &&
        _crossings.Values.Where(c => c.Switchable).All(c => states.TryGetValue(c.Id, out byte state) && state <= 1);

    public string? UnresolvedFork(RailPosition start, double limit,
        IReadOnlyDictionary<(string Node, Guid InRibbon), Guid> route) =>
        FirstUnresolvedFork(start, limit, route)?.Node;

    public (string Node, Guid Incoming, double DistanceM)? FirstUnresolvedFork(RailPosition start, double limit,
        IReadOnlyDictionary<(string Node, Guid InRibbon), Guid> route)
    {
        if (!IsValid(start) || !double.IsFinite(limit) || limit <= 0) return null;
        foreach (var (ribbon, _, dir, total, span) in Walk(start, limit, route))
        {
            if (total + span >= limit) break;
            var rail = _rails[ribbon];
            string node = dir == 0 ? rail.NodeB : rail.NodeA;
            if (!_portals.Contains(node) && _links[node].Count > 2 && !route.ContainsKey((node, ribbon)))
                return (node, ribbon, total + span);
        }
        return null;
    }

    // Include the approach to the entry signal. Catalogue route junctions start beyond it.
    public HashSet<Guid>? SwitchesAlong(RailPosition start, double metres,
        IReadOnlyDictionary<(string Node, Guid InRibbon), Guid> route)
    {
        if (!IsValid(start) || !double.IsFinite(metres) || metres < 0) return null;
        var result = new HashSet<Guid>();
        foreach (var (ribbon, _, dir, total, span) in Walk(start, metres, route))
        {
            if (total + span >= metres - 1e-8) return result;
            var rail = _rails[ribbon];
            string node = dir == 0 ? rail.NodeB : rail.NodeA;
            if (_turns.TryGetValue(node, out var turn))
            {
                if (!route.ContainsKey((node, ribbon))) return null;
                result.Add(turn.SwitchId);
            }
            else if (_slipNodes.TryGetValue(node, out var slip))
            {
                if (!route.ContainsKey((node, ribbon))) return null;
                result.Add(slip);
            }
            else if (_singleSlipNodes.TryGetValue(node, out var singleSlip))
            {
                if (!route.ContainsKey((node, ribbon))) return null;
                result.Add(singleSlip);
            }
            else if (_crossingNodes.TryGetValue(node, out var crossing))
            {
                if (!route.ContainsKey((node, ribbon))) return null;
                if (crossing.Switchable) result.Add(crossing.Id);
            }
        }
        return null;
    }

    public (string NodeA, string NodeB) RailNodes(Guid ribbon)
    {
        var r = _rails[ribbon];
        return (r.NodeA, r.NodeB);
    }

    public Dictionary<(string Node, Guid InRibbon), Guid> RouteFor(IReadOnlyDictionary<Guid, byte> states)
    {
        var route = new Dictionary<(string, Guid), Guid>();
        foreach (var (node, row) in _turns)
        {
            if (!states.TryGetValue(row.SwitchId, out byte state) || state > 1) continue;
            Guid a = row.Ingoing;
            Guid b = state != 0 ? row.Turnout : row.Outgoing;
            route[(node, a)] = b;
            route[(node, b)] = a;
        }
        ApplyComplexJunctionsToRoute(states, route);
        return route;
    }

    private static PlatformSide Flip(PlatformSide s, bool reverse) =>
        !reverse ? s : (s == PlatformSide.Left ? PlatformSide.Right : PlatformSide.Left);

    public PlatformVisit? At(RailPosition point)
    {
        if (!IsValid(point)) return null;
        if (!_parts.TryGetValue(point.Ribbon, out var part)) return null;
        if (point.Fraction < part.A || point.Fraction > part.B) return null;
        double len = _rails[point.Ribbon].LengthM;
        double along = part.OffsetM + (part.Dir != 0 ? (part.B - point.Fraction) : (point.Fraction - part.A)) * len;
        double remaining = part.Dir != point.Direction ? along : part.Platform.LengthM - along;
        return new PlatformVisit(part.Platform, Flip(part.Side, point.Direction != 0), Math.Max(0, remaining));
    }

    public RailPosition? Advance(RailPosition point, double metres,
        IReadOnlyDictionary<(string Node, Guid InRibbon), Guid>? route = null)
    {
        if (!IsValid(point) || !double.IsFinite(metres)) return null;
        bool reverse = metres < 0;
        var start = new RailPosition(point.Ribbon, point.Fraction, (byte)(point.Direction ^ (reverse ? 1 : 0)));
        double target = Math.Abs(metres);
        foreach (var (r, pos, d, total, span) in Walk(start, target, route))
        {
            if (target <= total + span)
            {
                double t = pos + (1 - 2 * d) * (target - total) / _rails[r].LengthM;
                return new RailPosition(r, Math.Clamp(t, 0.0, 1.0), (byte)(d ^ (reverse ? 1 : 0)));
            }
        }
        return null;
    }

    public PlatformAhead? NextPlatform(RailPosition point, bool reverse = false, double limit = 20000.0,
        IReadOnlyDictionary<(string Node, Guid InRibbon), Guid>? route = null)
    {
        if (!IsValid(point)) return null;
        var here = At(point);
        var start = new RailPosition(point.Ribbon, point.Fraction, (byte)(point.Direction ^ (reverse ? 1 : 0)));
        foreach (var (r, pos, d, total, _) in Walk(start, limit, route))
        {
            if (!_parts.TryGetValue(r, out var part)) continue;
            if (here != null && part.Platform.Marker == here.Platform.Marker) continue;
            double toEntry = d != 0 ? (pos - part.B) : (part.A - pos);
            double dist = total + toEntry * _rails[r].LengthM;
            if (toEntry >= 0 && dist <= limit)
                return new PlatformAhead(part.Platform, dist, Flip(part.Side, d != 0));
        }
        return null;
    }

    internal IEnumerable<(Guid Ribbon, double Pos, byte Dir, double Total, double Span)> Walk(
        RailPosition start, double limit, IReadOnlyDictionary<(string Node, Guid InRibbon), Guid>? route)
    {
        Guid r = start.Ribbon;
        double pos = start.Fraction;
        byte d = start.Direction;
        double total = 0;
        var seen = new HashSet<(Guid, byte)>();
        while (total <= limit && seen.Add((r, d)))
        {
            var row = _rails[r];
            double span = Math.Abs(1 - d - pos) * row.LengthM;
            yield return (r, pos, d, total, span);
            total += span;
            string node = d == 0 ? row.NodeB : row.NodeA;
            if (_portals.Contains(node) || !_links.TryGetValue(node, out var links)) break;
            var exits = links.Where(x => x.Ribbon != r).ToList();
            if (exits.Count > 1 && route != null && route.TryGetValue((node, r), out var chosen))
                exits = exits.Where(x => x.Ribbon == chosen).ToList();
            if (exits.Count != 1) break;
            (r, d) = exits[0];
            pos = d;
        }
    }
}

public sealed record StationObservation(
    double TimeSeconds,
    RailPosition Point,
    PlatformVisit? Here,
    PlatformAhead? Ahead);

/// <summary>One per driver lease. Tracks measured reference end + stop transitions.</summary>
public sealed class StationMonitor(StationIndex index)
{
    public StopTracker Tracker { get; } = new();
    public StationObservation? Latest { get; private set; }

    public StopTracker.StopEvent? Update(double nowSeconds, TrainStatePacket state, RailFixPacket? fix, double fixAgeSeconds)
    {
        Latest = null;
        if (fix != null && fixAgeSeconds is >= 0 and < ProtocolConstants.FixTtlSeconds &&
            index.IsValid(fix.Train.ToRailPosition()) && float.IsFinite(state.Speed) &&
            Math.Abs(state.Pos0 - fix.Distance) <= 400.0)
        {
            var point = index.Advance(fix.Train.ToRailPosition(), state.Pos0 - fix.Distance);
            if (point is { } pt)
            {
                var here = index.At(pt);
                var ahead = index.NextPlatform(pt, reverse: state.Speed < -StopTracker.StopMps);
                Latest = new StationObservation(nowSeconds, pt, here, ahead);
                return Tracker.Update(nowSeconds, state.Speed, here?.Platform.Marker);
            }
        }
        return Tracker.Update(nowSeconds, state.Speed, null, valid: false);
    }
}
