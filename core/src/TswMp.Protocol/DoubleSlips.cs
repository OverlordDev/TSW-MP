using System.Text.Json;

namespace TswMp.Protocol;

/// <summary>One reversible physical path indexed by UE4 EDoubleSlipState / ESingleSlipState.</summary>
public sealed record DoubleSlipPath(Guid Ingoing, Guid First, Guid? Second, Guid Outgoing)
{
    internal IEnumerable<Guid> Rails()
    {
        yield return Ingoing;
        yield return First;
        if (Second.HasValue) yield return Second.Value;
        yield return Outgoing;
    }
}

public sealed record DoubleSlip(Guid Id, Guid Section, IReadOnlyList<DoubleSlipPath> Paths);

public sealed record SingleSlip(Guid Id, Guid Section, IReadOnlyList<DoubleSlipPath> Paths);

public sealed record TrackCrossing(
    Guid Id,
    bool Switchable,
    string CenterNode,
    Guid Ingoing1,
    Guid Outgoing1,
    Guid Ingoing2,
    Guid Outgoing2);

public sealed partial class StationIndex
{
    private readonly Dictionary<Guid, DoubleSlip> _slips = [];
    private readonly Dictionary<string, Guid> _slipNodes = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, SingleSlip> _singleSlips = [];
    private readonly Dictionary<string, Guid> _singleSlipNodes = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, TrackCrossing> _crossings = [];
    private readonly Dictionary<string, TrackCrossing> _crossingNodes = new(StringComparer.Ordinal);

    public IEnumerable<DoubleSlip> DoubleSlips => _slips.Values;
    public IEnumerable<SingleSlip> SingleSlips => _singleSlips.Values;
    public IEnumerable<TrackCrossing> Crossings => _crossings.Values;

    public DoubleSlip? DoubleSlipAt(string node) =>
        _slipNodes.TryGetValue(node, out var id) ? _slips[id] : null;

    public SingleSlip? SingleSlipAt(string node) =>
        _singleSlipNodes.TryGetValue(node, out var id) ? _singleSlips[id] : null;

    public TrackCrossing? CrossingAt(string node) =>
        _crossingNodes.TryGetValue(node, out var c) ? c : null;

    /// <summary>True when this junction's state takes a diverging/slipping path (Hp2 speed reduction).</summary>
    public bool IsDivergingJunction(Guid junctionId, byte state)
    {
        if (_slips.ContainsKey(junctionId)) return state >= 2;
        if (_singleSlips.ContainsKey(junctionId)) return state == 2;
        if (_crossings.ContainsKey(junctionId)) return false;
        return state != 0; // simple turnout: 0=straight, 1=turnout
    }

    private void LoadDoubleSlips(JsonElement slips)
    {
        var simple = _turns.Values.Select(t => t.SwitchId).ToHashSet();
        foreach (var row in slips.EnumerateObject())
        {
            var id = GuidWire.ParseHex32(row.Name);
            var v = row.Value;
            var rails = new HashSet<Guid>();
            Guid Read(string key)
            {
                if (!v.TryGetProperty(key, out var value) || !GuidWire.TryParseHex32(value.GetString(), out var g) ||
                    g == Guid.Empty || (key != "section" && (!_rails.ContainsKey(g) || !rails.Add(g))))
                    throw new FormatException($"Bad double slip {id:N} field {key}.");
                return g;
            }

            var i1 = Read("Ingoing1"); var i2 = Read("Ingoing2");
            var o1 = Read("Outgoing1"); var o2 = Read("Outgoing2");
            var c1 = Read("Crossing1"); var c2 = Read("Crossing2");
            var c3 = Read("Crossing3"); var c4 = Read("Crossing4");
            var s1 = Read("Slipping1"); var s2 = Read("Slipping2");
            var section = Read("section");
            if (id == Guid.Empty || simple.Contains(id) || _slips.ContainsKey(id) ||
                v.EnumerateObject().Count() != 11)
                throw new FormatException($"Invalid double slip {id:N}.");

            void Register(params Guid[] expected)
            {
                var rail = _rails[expected[0]];
                bool Matches(string node) => _links[node].Count == expected.Length &&
                    _links[node].Select(link => link.Ribbon).ToHashSet().SetEquals(expected);
                bool atA = Matches(rail.NodeA);
                string node = atA ? rail.NodeA : rail.NodeB;
                if (atA == Matches(rail.NodeB) || _turns.ContainsKey(node) || _portals.Contains(node) ||
                    !_slipNodes.TryAdd(node, id))
                    throw new FormatException($"Invalid double slip connections {id:N}.");
            }
            Register(c1, c2, c3, c4);
            Register(i1, c1, s1);
            Register(i2, c2, s2);
            Register(o1, c3, s2);
            Register(o2, c4, s1);
            // Order matches UE4 EDoubleSlipState:
            // 0 = CrossingState1 (In1<->Out1), 1 = CrossingState2 (In2<->Out2),
            // 2 = SlippingState1 (In1<->Out2), 3 = SlippingState2 (In2<->Out1)
            _slips.Add(id, new(id, section, Array.AsReadOnly<DoubleSlipPath>([
                new(i1, c1, c3, o1), new(i2, c2, c4, o2),
                new(i1, s1, null, o2), new(i2, s2, null, o1)
            ])));
        }
    }

    private void LoadSingleSlips(JsonElement slips)
    {
        var simple = _turns.Values.Select(t => t.SwitchId).ToHashSet();
        foreach (var row in slips.EnumerateObject())
        {
            var id = GuidWire.ParseHex32(row.Name);
            var v = row.Value;
            var rails = new HashSet<Guid>();
            Guid Read(string key)
            {
                if (!v.TryGetProperty(key, out var value) || !GuidWire.TryParseHex32(value.GetString(), out var g) ||
                    g == Guid.Empty || (key != "section" && (!_rails.ContainsKey(g) || !rails.Add(g))))
                    throw new FormatException($"Bad single slip {id:N} field {key}.");
                return g;
            }

            var i1 = Read("Ingoing1"); var i2 = Read("Ingoing2");
            var o1 = Read("Outgoing1"); var o2 = Read("Outgoing2");
            var c1 = Read("Crossing1"); var c2 = Read("Crossing2");
            var s1 = Read("Slipping");
            var section = Read("section");
            if (id == Guid.Empty || simple.Contains(id) || _slips.ContainsKey(id) || _singleSlips.ContainsKey(id))
                throw new FormatException($"Invalid single slip {id:N}.");

            void Register(params Guid[] expected)
            {
                var rail = _rails[expected[0]];
                bool Matches(string node) => _links[node].Count == expected.Length &&
                    _links[node].Select(link => link.Ribbon).ToHashSet().SetEquals(expected);
                bool atA = Matches(rail.NodeA);
                string node = atA ? rail.NodeA : rail.NodeB;
                if (atA == Matches(rail.NodeB) || _turns.ContainsKey(node) || _portals.Contains(node) ||
                    _slipNodes.ContainsKey(node) || !_singleSlipNodes.TryAdd(node, id))
                    throw new FormatException($"Invalid single slip connections {id:N}.");
            }
            Register(c1, c2, i2, o1);
            Register(i1, c1, s1);
            Register(o2, c2, s1);
            // Order matches UE4 ESingleSlipState:
            // 0 = CrossingState1 (In1<->Out1), 1 = CrossingState2 (In2<->Out2), 2 = SlippingState1 (In1<->Out2)
            _singleSlips.Add(id, new(id, section, Array.AsReadOnly<DoubleSlipPath>([
                new(i1, c1, null, o1), new(i2, c2, null, o2), new(i1, s1, null, o2)
            ])));
        }
    }

    private void LoadCrossings(JsonElement crossings)
    {
        foreach (var row in crossings.EnumerateObject())
        {
            var id = GuidWire.ParseHex32(row.Name);
            var v = row.Value;
            bool switchable = v.GetProperty("switchable").GetBoolean();
            var i1 = GuidWire.ParseHex32(v.GetProperty("Ingoing1").GetString()!);
            var o1 = GuidWire.ParseHex32(v.GetProperty("Outgoing1").GetString()!);
            var i2 = GuidWire.ParseHex32(v.GetProperty("Ingoing2").GetString()!);
            var o2 = GuidWire.ParseHex32(v.GetProperty("Outgoing2").GetString()!);
            var expected = new HashSet<Guid> { i1, o1, i2, o2 };
            if (expected.Count != 4 || expected.Any(g => !_rails.ContainsKey(g)))
                throw new FormatException($"Bad crossing {id:N}.");
            var r1 = _rails[i1];
            bool Matches(string node) => _links[node].Count == 4 &&
                _links[node].Select(link => link.Ribbon).ToHashSet().SetEquals(expected);
            string center = Matches(r1.NodeA) ? r1.NodeA : Matches(r1.NodeB) ? r1.NodeB
                : throw new FormatException($"Bad crossing center {id:N}.");
            var crossing = new TrackCrossing(id, switchable, center, i1, o1, i2, o2);
            _crossings.Add(id, crossing);
            _crossingNodes.Add(center, crossing);
        }
    }

    private void AddPathEdges(Dictionary<(string Node, Guid InRibbon), Guid> route, DoubleSlipPath path)
    {
        Guid prior = path.Ingoing;
        foreach (var next in path.Rails().Skip(1))
        {
            var a = _rails[prior];
            var b = _rails[next];
            string node = a.NodeA == b.NodeA || a.NodeA == b.NodeB ? a.NodeA : a.NodeB;
            route[(node, prior)] = next;
            route[(node, next)] = prior;
            prior = next;
        }
    }

    private void ApplyComplexJunctionsToRoute(
        IReadOnlyDictionary<Guid, byte> states,
        Dictionary<(string Node, Guid InRibbon), Guid> route)
    {
        foreach (var (id, slip) in _slips)
        {
            if (!states.TryGetValue(id, out byte state) || state >= slip.Paths.Count) continue;
            AddPathEdges(route, slip.Paths[state]);
        }
        foreach (var (id, slip) in _singleSlips)
        {
            if (!states.TryGetValue(id, out byte state) || state >= slip.Paths.Count) continue;
            AddPathEdges(route, slip.Paths[state]);
        }
        foreach (var (_, crossing) in _crossings)
        {
            if (!crossing.Switchable)
            {
                route[(crossing.CenterNode, crossing.Ingoing1)] = crossing.Outgoing1;
                route[(crossing.CenterNode, crossing.Outgoing1)] = crossing.Ingoing1;
                route[(crossing.CenterNode, crossing.Ingoing2)] = crossing.Outgoing2;
                route[(crossing.CenterNode, crossing.Outgoing2)] = crossing.Ingoing2;
            }
            else if (states.TryGetValue(crossing.Id, out byte state) && state <= 1)
            {
                Guid a = state == 0 ? crossing.Ingoing1 : crossing.Ingoing2;
                Guid b = state == 0 ? crossing.Outgoing1 : crossing.Outgoing2;
                route[(crossing.CenterNode, a)] = b;
                route[(crossing.CenterNode, b)] = a;
            }
        }
    }

    /// <summary>
    /// What-if helper: override selected double slips by internal ribbon while keeping all other
    /// switches from <paramref name="states"/>.
    /// </summary>
    public Dictionary<(string Node, Guid InRibbon), Guid> PreviewDoubleSlips(
        IReadOnlyDictionary<Guid, byte> states, IReadOnlyDictionary<Guid, Guid> via)
    {
        // Build base route with simple turnouts + single slips + crossings + non-overridden double slips
        var baseStates = new Dictionary<Guid, byte>(states);
        foreach (var id in via.Keys) baseStates.Remove(id);
        var route = RouteFor(baseStates);
        foreach (var (id, ribbon) in via)
        {
            if (!_slips.TryGetValue(id, out var slip) || !states.TryGetValue(id, out byte state) || state > 3 ||
                slip.Paths.SingleOrDefault(p => p.First == ribbon || p.Second == ribbon) is not { } path)
                throw new ArgumentException("Expected a known double slip, state and internal ribbon.", nameof(via));
            AddPathEdges(route, path);
        }
        return route;
    }
}
