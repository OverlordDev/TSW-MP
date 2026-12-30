using TswMp.Api;

namespace TswMp.Protocol;

/// <summary>One signal-to-signal hop within a multi-signal server route.</summary>
public sealed class MultiSignalRouteHop
{
    public SignalId EntrySignal { get; }
    public string EntrySignalName { get; }
    public int RouteIndex { get; }
    public SignalId ExitSignal { get; }
    public string ExitSignalName { get; }
    public double DistanceM { get; }
    public Guid[] OrderedSections { get; }
    public IReadOnlyDictionary<Guid, byte> RequiredSwitches { get; }
    public ServerSignalAspect ClearedAspect { get; }

    public bool SignalPassed { get; internal set; }
    public HashSet<Guid> EnteredSections { get; } = [];
    public HashSet<Guid> ReleasedSections { get; } = [];

    public bool IsFullyCleared => OrderedSections.All(s => ReleasedSections.Contains(s));

    public IEnumerable<Guid> ActiveReservedSections =>
        OrderedSections.Where(s => !ReleasedSections.Contains(s));

    public MultiSignalRouteHop(
        SignalId entrySignal,
        string entrySignalName,
        int routeIndex,
        SignalId exitSignal,
        string exitSignalName,
        double distanceM,
        Guid[] orderedSections,
        IReadOnlyDictionary<Guid, byte> requiredSwitches,
        ServerSignalAspect clearedAspect)
    {
        EntrySignal = entrySignal;
        EntrySignalName = entrySignalName;
        RouteIndex = routeIndex;
        ExitSignal = exitSignal;
        ExitSignalName = exitSignalName;
        DistanceM = distanceM;
        OrderedSections = orderedSections;
        RequiredSwitches = requiredSwitches;
        ClearedAspect = clearedAspect;
    }
}

/// <summary>A train's active multi-signal route with sectional tail-clearing release.</summary>
public sealed class ActiveTrainRoute
{
    public uint Net { get; }
    public List<MultiSignalRouteHop> Hops { get; }
    public Guid[] ApproachSections { get; }
    public HashSet<Guid> ApproachEntered { get; } = [];
    public HashSet<Guid> ApproachReleased { get; } = [];
    public IReadOnlyDictionary<Guid, byte> ApproachSwitches { get; }
    public double CreatedAt { get; }

    public bool ApproachCleared => ApproachSections.All(s => ApproachReleased.Contains(s));
    public bool IsComplete => Hops.All(h => h.IsFullyCleared);

    public IEnumerable<Guid> ActiveReservedSections
    {
        get
        {
            foreach (var s in ApproachSections)
                if (!ApproachReleased.Contains(s)) yield return s;
            foreach (var hop in Hops)
                foreach (var s in hop.ActiveReservedSections)
                    yield return s;
        }
    }

    public IEnumerable<KeyValuePair<Guid, byte>> ActiveLockedSwitches
    {
        get
        {
            if (!ApproachCleared)
                foreach (var kv in ApproachSwitches) yield return kv;
            foreach (var hop in Hops)
                if (!hop.IsFullyCleared)
                    foreach (var kv in hop.RequiredSwitches) yield return kv;
        }
    }

    public ActiveTrainRoute(
        uint net,
        List<MultiSignalRouteHop> hops,
        Guid[] approachSections,
        IReadOnlyDictionary<Guid, byte> approachSwitches,
        double createdAt)
    {
        Net = net;
        Hops = hops;
        ApproachSections = approachSections;
        ApproachSwitches = approachSwitches;
        CreatedAt = createdAt;
    }
}

public sealed record InterlockingTrainInput(
    uint Net,
    string DriverName,
    string Formation,
    RailPosition Head,
    double LengthM,
    double SpeedMps,
    bool Reverse,
    bool ActiveDriver);

public sealed record SignalViolationRecord(
    double AtSeconds,
    string Room,
    uint Net,
    string DriverName,
    SignalId Signal,
    string SignalName,
    double SpeedMps,
    double OvershootM,
    string Reason);

/// <summary>
/// Server-owned multi-signal interlocking engine:
/// - Sets multi-signal routes across turnouts, 58 double slips, 11 single slips and 10 crossings
/// - Reserves sections and locks switches until the train's TAIL clears each section
/// - Computes authoritative server signal aspects (Hp0/Hp1/Hp2) pushed to clients
/// - Detects and logs SPAD (passing red server signal) violations without halting movement
/// </summary>
public sealed class InterlockingEngine
{
    public static readonly IReadOnlyDictionary<string, double> DefaultTrainLengthsM =
        new Dictionary<string, double>(StringComparer.Ordinal)
        {
            [Br422.Formation] = 70.61,
            [Br146.Formation] = 18.9,
            ["class66"] = 21.34,
            ["br185x10"] = 170.0,
        };

    private readonly StationIndex _stations;
    private readonly SignalCatalogue _catalogue;
    private readonly TrackSectionIndex _sections;
    private readonly Dictionary<uint, ActiveTrainRoute> _routes = [];
    private readonly Dictionary<uint, HashSet<Guid>> _occupiedByTrain = [];
    private readonly Dictionary<Guid, HashSet<uint>> _sectionOccupants = [];
    private readonly Dictionary<uint, RailPosition> _prevLead = [];
    private readonly Dictionary<(uint Net, SignalId Signal), double> _lastSpadAt = [];
    private const double SpadCooldownSeconds = 10.0;
    private readonly Dictionary<SignalId, ServerSignalAspect> _directives = [];
    private readonly Dictionary<SignalId, ServerSignalAspect> _manualOverrides = [];
    private readonly List<SignalViolationRecord> _violations = [];
    private readonly HashSet<SignalId> _knownControlledSignals = [];

    public IReadOnlyDictionary<uint, ActiveTrainRoute> ActiveRoutes => _routes;
    public IReadOnlyDictionary<SignalId, ServerSignalAspect> Directives => _directives;
    public IReadOnlyDictionary<SignalId, ServerSignalAspect> ManualOverrides => _manualOverrides;
    public IReadOnlyList<SignalViolationRecord> Violations => _violations;
    public uint DirectivesRevision { get; private set; }

    public InterlockingEngine(StationIndex stations, SignalCatalogue catalogue, TrackSectionIndex sections)
    {
        _stations = stations;
        _catalogue = catalogue;
        _sections = sections;
    }

    public static double? ResolveLengthM(string formation, IReadOnlyDictionary<string, double>? overrides = null)
    {
        if (overrides != null && overrides.TryGetValue(formation, out double custom) && double.IsFinite(custom) && custom is > 0 and <= 10_000)
            return custom;
        return DefaultTrainLengthsM.TryGetValue(formation, out double def) ? def : null;
    }

    public IReadOnlySet<Guid> OccupiedSectionsOf(uint net) =>
        _occupiedByTrain.TryGetValue(net, out var set) ? set : EmptyGuidSet;

    private static readonly HashSet<Guid> EmptyGuidSet = [];

    public Dictionary<Guid, byte> LockedSwitches()
    {
        var locked = new Dictionary<Guid, byte>();
        foreach (var route in _routes.Values)
            foreach (var (sw, state) in route.ActiveLockedSwitches)
                locked[sw] = state;
        return locked;
    }

    public Dictionary<Guid, uint> ReservedSectionOwners()
    {
        var map = new Dictionary<Guid, uint>();
        foreach (var (net, route) in _routes)
            foreach (var sec in route.ActiveReservedSections)
                map[sec] = net;
        return map;
    }

    public void CancelRoute(uint net)
    {
        if (_routes.Remove(net))
            RecomputeDirectives(null, null);
    }

    /// <summary>Dispatcher manual override (e.g. /open [id] or /close [id]). Immediately updates server directives.</summary>
    public void SetManualAspect(SignalId signal, ServerSignalAspect aspect)
    {
        _knownControlledSignals.Add(signal);
        _manualOverrides[signal] = aspect;
        RecomputeDirectives(null, null);
    }

    /// <summary>Return a manually overridden signal back to automatic interlocking control.</summary>
    public bool ClearManualAspect(SignalId signal)
    {
        if (!_manualOverrides.Remove(signal)) return false;
        RecomputeDirectives(null, null);
        return true;
    }

    public void ForgetTrain(uint net)
    {
        _routes.Remove(net);
        _prevLead.Remove(net);
        if (_occupiedByTrain.Remove(net, out var oldSecs))
        {
            foreach (var s in oldSecs)
                if (_sectionOccupants.TryGetValue(s, out var set))
                {
                    set.Remove(net);
                    if (set.Count == 0) _sectionOccupants.Remove(s);
                }
        }
        foreach (var key in _lastSpadAt.Keys.Where(k => k.Net == net).ToArray())
            _lastSpadAt.Remove(key);
        RecomputeDirectives(null, null);
    }

    /// <summary>
    /// Reserve a route of 1..maxHops consecutive signals ahead of <paramref name="lead"/> along confirmed switches.
    /// Stops extending if a downstream hop is occupied, reserved, or has a conflicting switch lock (leaving its signal RED).
    /// </summary>
    public bool TrySetMultiSignalRoute(
        uint net,
        RailPosition lead,
        int maxHops,
        IReadOnlyDictionary<Guid, byte> switchStates,
        double now,
        out ActiveTrainRoute? route,
        out string reason,
        IReadOnlyList<int>? explicitRouteIndices = null)
    {
        route = null;
        if (net == 0 || maxHops is < 1 or > 12 || !_stations.IsValid(lead))
        {
            reason = "invalid route request";
            return false;
        }

        var path = _stations.RouteFor(switchStates);
        var firstAhead = _catalogue.NextSignal(lead, path);
        if (firstAhead == null)
        {
            reason = "no confirmed signal ahead";
            return false;
        }

        var sig = firstAhead.Signal;
        if (!sig.TableValid || sig.TowardIncreasing == sig.TowardDecreasing)
        {
            reason = "invalid entry signal";
            return false;
        }

        // Approach sections & switches between train lead and first signal
        var entryPos = new RailPosition(sig.Ribbon, sig.Pos, (byte)(sig.TowardIncreasing ? 0 : 1));
        var approachSet = firstAhead.DistanceM > 0.05
            ? _sections.SectionsUnderTrain(_stations, entryPos, firstAhead.DistanceM, path)
            : _sections.SectionsAt(lead);
        var approachSwSet = _stations.SwitchesAlong(lead, firstAhead.DistanceM, path);
        if (approachSet == null || approachSwSet == null)
        {
            reason = "approach geometry unknown";
            return false;
        }

        var otherReservedSections = new HashSet<Guid>();
        var otherLockedSwitches = new Dictionary<Guid, byte>();
        foreach (var (otherNet, otherRoute) in _routes)
        {
            if (otherNet == net) continue;
            foreach (var s in otherRoute.ActiveReservedSections) otherReservedSections.Add(s);
            foreach (var (sw, st) in otherRoute.ActiveLockedSwitches) otherLockedSwitches[sw] = st;
        }

        bool IsSectionBlocked(Guid sec) =>
            otherReservedSections.Contains(sec) ||
            (_sectionOccupants.TryGetValue(sec, out var occs) && occs.Any(o => o != net));

        bool IsSwitchConflicting(Guid sw, byte wanted) =>
            otherLockedSwitches.TryGetValue(sw, out byte otherState) && otherState != wanted;

        var approachSwitches = new Dictionary<Guid, byte>();
        foreach (var sw in approachSwSet)
        {
            if (!switchStates.TryGetValue(sw, out byte st))
            {
                reason = "approach switch state unknown";
                return false;
            }
            if (IsSwitchConflicting(sw, st))
            {
                reason = "approach switch locked by another route";
                return false;
            }
            approachSwitches[sw] = st;
        }

        foreach (var sec in approachSet)
        {
            if (IsSectionBlocked(sec))
            {
                reason = "approach block occupied or reserved";
                return false;
            }
        }

        var hops = new List<MultiSignalRouteHop>(maxHops);
        var localSections = new HashSet<Guid>(approachSet);
        var localSwitches = new Dictionary<Guid, byte>(approachSwitches);
        var visitedSignals = new HashSet<SignalId>();

        CatalogSignal? currentSignal = sig;
        for (int h = 0; h < maxHops && currentSignal != null; h++)
        {
            if (!visitedSignals.Add(currentSignal.Key)) break;
            if (!currentSignal.TableValid || currentSignal.TowardIncreasing == currentSignal.TowardDecreasing)
            {
                if (h == 0) { reason = "entry signal invalid"; return false; }
                break;
            }

            var matches = _catalogue.CompatibleRoutes(currentSignal, switchStates, path);
            if (explicitRouteIndices != null && h < explicitRouteIndices.Count)
                matches.RemoveAll(m => m.Route.Index != explicitRouteIndices[h]);
            else if (matches.Count > 1)
            {
                var mainOnly = matches.Where(m => m.Route.RouteClass.Equals("Main", StringComparison.OrdinalIgnoreCase)).ToList();
                if (mainOnly.Count == 1) matches = mainOnly;
            }

            if (matches.Count != 1)
            {
                if (h == 0)
                {
                    reason = matches.Count == 0 ? "no compatible route" : "ambiguous route";
                    return false;
                }
                break;
            }

            var (cand, reqSw) = matches[0];
            if (cand.Sections.Length == 0 || !cand.NextSignal.HasValue || !cand.NextRibbon.HasValue)
            {
                if (h == 0) { reason = "route sections or exit missing"; return false; }
                break;
            }

            var orderedSecs = new List<Guid>(cand.Sections.Length);
            bool secValid = true;
            foreach (string rawSec in cand.Sections)
            {
                if (!GuidWire.TryParseHex32(rawSec, out var secGuid) || !_sections.ContainsSection(secGuid))
                {
                    secValid = false;
                    break;
                }
                if (!orderedSecs.Contains(secGuid)) orderedSecs.Add(secGuid);
            }
            if (!secValid || orderedSecs.Count == 0)
            {
                if (h == 0) { reason = "route section geometry unknown"; return false; }
                break;
            }

            // Also include any junctions walked along this hop
            var hopStart = new RailPosition(currentSignal.Ribbon, currentSignal.Pos, (byte)(currentSignal.TowardIncreasing ? 0 : 1));
            var hopWalkSwitches = _stations.SwitchesAlong(hopStart, cand.DistanceM, path);
            var hopSwitches = new Dictionary<Guid, byte>(reqSw);
            if (hopWalkSwitches != null)
            {
                foreach (var sw in hopWalkSwitches)
                    if (switchStates.TryGetValue(sw, out byte st)) hopSwitches[sw] = st;
            }

            // Check block & switch conflicts against other trains (and internal switch self-consistency)
            string? hopBlockReason = null;
            foreach (var sec in orderedSecs)
            {
                if (IsSectionBlocked(sec))
                {
                    hopBlockReason = otherReservedSections.Contains(sec) ? "block reserved" : "block occupied";
                    break;
                }
            }
            if (hopBlockReason == null)
            {
                foreach (var (sw, st) in hopSwitches)
                {
                    if (IsSwitchConflicting(sw, st) || (localSwitches.TryGetValue(sw, out byte ownSt) && ownSt != st))
                    {
                        hopBlockReason = "switch locked by another route";
                        break;
                    }
                }
            }
            if (hopBlockReason != null)
            {
                if (h == 0) { reason = hopBlockReason; return false; }
                break; // Keep downstream signal RED, grant up to this boundary!
            }

            var exitKey = new SignalId(cand.NextRibbon.Value, cand.NextSignal.Value);
            var exitSignal = _catalogue.GetSignal(exitKey);
            string exitName = exitSignal?.SignalIdText ?? GuidWire.ToHexUpper(exitKey.Id)[..8];

            // Aspect selection: Hp2 (Green+Yellow) if any turnout/slip in the hop is diverging, else Hp1 (Green)
            bool diverging = hopSwitches.Any(kv => _stations.IsDivergingJunction(kv.Key, kv.Value));
            var aspect = diverging ? ServerSignalAspect.Hp2 : ServerSignalAspect.Hp1;

            hops.Add(new MultiSignalRouteHop(
                currentSignal.Key,
                currentSignal.SignalIdText,
                cand.Index,
                exitKey,
                exitName,
                cand.DistanceM,
                [.. orderedSecs],
                hopSwitches,
                aspect));

            foreach (var sec in orderedSecs) localSections.Add(sec);
            foreach (var (sw, st) in hopSwitches) localSwitches[sw] = st;

            _knownControlledSignals.Add(currentSignal.Key);
            _knownControlledSignals.Add(exitKey);

            currentSignal = exitSignal;
        }

        if (hops.Count == 0)
        {
            reason = "no grantable hop";
            return false;
        }

        route = new ActiveTrainRoute(net, hops, [.. approachSet], approachSwitches, now);
        _routes[net] = route;
        // Mark any sections the train already occupies as Entered immediately
        if (_occupiedByTrain.TryGetValue(net, out var curOcc))
        {
            foreach (var s in route.ApproachSections)
                if (curOcc.Contains(s)) route.ApproachEntered.Add(s);
            foreach (var hop in route.Hops)
                foreach (var s in hop.OrderedSections)
                    if (curOcc.Contains(s)) hop.EnteredSections.Add(s);
        }

        RecomputeDirectives(switchStates, path);
        reason = $"reserved {hops.Count} hop(s): {hops[0].EntrySignalName} -> {hops[^1].ExitSignalName}";
        return true;
    }

    /// <summary>
    /// Extend an existing active route forward from its last exit signal until it has
    /// <paramref name="targetUnpassedHops"/> unpassed hops ahead (or hits a conflict/blocked hop).
    /// </summary>
    public bool TryExtendRoute(
        uint net,
        int targetUnpassedHops,
        IReadOnlyDictionary<Guid, byte> switchStates)
    {
        if (!_routes.TryGetValue(net, out var route) || route.Hops.Count == 0 || targetUnpassedHops is < 1 or > 12)
            return false;

        int unpassed = route.Hops.Count(h => !h.SignalPassed);
        if (unpassed >= targetUnpassedHops)
            return false;

        var path = _stations.RouteFor(switchStates);
        var otherReservedSections = new HashSet<Guid>();
        var otherLockedSwitches = new Dictionary<Guid, byte>();
        foreach (var (otherNet, otherRoute) in _routes)
        {
            if (otherNet == net) continue;
            foreach (var s in otherRoute.ActiveReservedSections) otherReservedSections.Add(s);
            foreach (var (sw, st) in otherRoute.ActiveLockedSwitches) otherLockedSwitches[sw] = st;
        }

        bool IsSectionBlocked(Guid sec) =>
            otherReservedSections.Contains(sec) ||
            (_sectionOccupants.TryGetValue(sec, out var occs) && occs.Any(o => o != net));

        bool IsSwitchConflicting(Guid sw, byte wanted) =>
            otherLockedSwitches.TryGetValue(sw, out byte otherState) && otherState != wanted;

        var localSwitches = new Dictionary<Guid, byte>();
        foreach (var (sw, st) in route.ActiveLockedSwitches) localSwitches[sw] = st;
        var visitedSignals = new HashSet<SignalId>(route.Hops.Select(h => h.EntrySignal));

        CatalogSignal? currentSignal = _catalogue.GetSignal(route.Hops[^1].ExitSignal);
        int added = 0;

        while (unpassed < targetUnpassedHops && currentSignal != null)
        {
            if (!visitedSignals.Add(currentSignal.Key)) break;
            if (!currentSignal.TableValid || currentSignal.TowardIncreasing == currentSignal.TowardDecreasing) break;

            var matches = _catalogue.CompatibleRoutes(currentSignal, switchStates, path);
            if (matches.Count > 1)
            {
                var mainOnly = matches.Where(m => m.Route.RouteClass.Equals("Main", StringComparison.OrdinalIgnoreCase)).ToList();
                if (mainOnly.Count == 1) matches = mainOnly;
            }
            if (matches.Count != 1) break;

            var (cand, reqSw) = matches[0];
            if (cand.Sections.Length == 0 || !cand.NextSignal.HasValue || !cand.NextRibbon.HasValue) break;

            var orderedSecs = new List<Guid>(cand.Sections.Length);
            bool secValid = true;
            foreach (string rawSec in cand.Sections)
            {
                if (!GuidWire.TryParseHex32(rawSec, out var secGuid) || !_sections.ContainsSection(secGuid))
                {
                    secValid = false;
                    break;
                }
                if (!orderedSecs.Contains(secGuid)) orderedSecs.Add(secGuid);
            }
            if (!secValid || orderedSecs.Count == 0) break;

            var hopStart = new RailPosition(currentSignal.Ribbon, currentSignal.Pos, (byte)(currentSignal.TowardIncreasing ? 0 : 1));
            var hopWalkSwitches = _stations.SwitchesAlong(hopStart, cand.DistanceM, path);
            var hopSwitches = new Dictionary<Guid, byte>(reqSw);
            if (hopWalkSwitches != null)
            {
                foreach (var sw in hopWalkSwitches)
                    if (switchStates.TryGetValue(sw, out byte st)) hopSwitches[sw] = st;
            }

            if (orderedSecs.Any(IsSectionBlocked)) break;
            if (hopSwitches.Any(kv => IsSwitchConflicting(kv.Key, kv.Value) ||
                (localSwitches.TryGetValue(kv.Key, out byte ownSt) && ownSt != kv.Value)))
                break;

            var exitKey = new SignalId(cand.NextRibbon.Value, cand.NextSignal.Value);
            var exitSignal = _catalogue.GetSignal(exitKey);
            string exitName = exitSignal?.SignalIdText ?? GuidWire.ToHexUpper(exitKey.Id)[..8];
            bool diverging = hopSwitches.Any(kv => _stations.IsDivergingJunction(kv.Key, kv.Value));
            var aspect = diverging ? ServerSignalAspect.Hp2 : ServerSignalAspect.Hp1;

            var hop = new MultiSignalRouteHop(
                currentSignal.Key,
                currentSignal.SignalIdText,
                cand.Index,
                exitKey,
                exitName,
                cand.DistanceM,
                [.. orderedSecs],
                hopSwitches,
                aspect);

            if (_occupiedByTrain.TryGetValue(net, out var curOcc))
                foreach (var s in hop.OrderedSections)
                    if (curOcc.Contains(s)) hop.EnteredSections.Add(s);

            route.Hops.Add(hop);
            foreach (var (sw, st) in hopSwitches) localSwitches[sw] = st;
            _knownControlledSignals.Add(currentSignal.Key);
            _knownControlledSignals.Add(exitKey);

            added++;
            unpassed++;
            currentSignal = exitSignal;
        }

        if (added > 0)
            RecomputeDirectives(switchStates, path);
        return added > 0;
    }

    /// <summary>
    /// Advance all train footprints, release tail-cleared sections/switches, detect SPAD violations (log-only),
    /// and recompute authoritative server signal aspects.
    /// </summary>
    public List<SignalViolationRecord> Tick(
        double now,
        IReadOnlyList<InterlockingTrainInput> trains,
        IReadOnlyDictionary<Guid, byte> switchStates,
        string roomName,
        bool autoRoute = false,
        int autoMaxHops = 2)
    {
        var path = _stations.RouteFor(switchStates);
        var newViolations = new List<SignalViolationRecord>();

        // 1. Snapshot server signal aspects BEFORE moving trains this tick (needed for accurate SPAD detection)
        var aspectsBefore = new Dictionary<SignalId, ServerSignalAspect>(_directives);

        // 2. Revoke any hop whose locked switches changed externally
        foreach (var (net, route) in _routes.ToArray())
        {
            if (!route.ApproachCleared && route.ApproachSwitches.Any(kv => !switchStates.TryGetValue(kv.Key, out byte cur) || cur != kv.Value))
            {
                _routes.Remove(net);
                continue;
            }
            for (int i = 0; i < route.Hops.Count; i++)
            {
                var hop = route.Hops[i];
                if (!hop.IsFullyCleared && hop.RequiredSwitches.Any(kv => !switchStates.TryGetValue(kv.Key, out byte cur) || cur != kv.Value))
                {
                    // Truncate this hop and all downstream hops
                    route.Hops.RemoveRange(i, route.Hops.Count - i);
                    break;
                }
            }
            if (route.Hops.Count == 0) _routes.Remove(net);
        }

        // 3. Recompute exact nose-to-tail section occupancy for all present trains
        _occupiedByTrain.Clear();
        _sectionOccupants.Clear();
        var activeNets = new HashSet<uint>();
        var leads = new Dictionary<uint, RailPosition>();

        foreach (var t in trains)
        {
            activeNets.Add(t.Net);
            var covered = _sections.SectionsUnderTrain(_stations, t.Head, t.LengthM, path);
            if (covered == null) continue;
            var set = new HashSet<Guid>(covered);
            _occupiedByTrain[t.Net] = set;
            foreach (var sec in set)
            {
                if (!_sectionOccupants.TryGetValue(sec, out var occs)) _sectionOccupants[sec] = occs = [];
                occs.Add(t.Net);
            }

            var lead = t.Head;
            if (t.Reverse)
            {
                var tail = _stations.Advance(t.Head, -t.LengthM, path);
                if (tail is { } tailPt)
                    lead = tailPt with { Direction = (byte)(tailPt.Direction ^ 1) };
            }
            leads[t.Net] = lead;
        }

        // Forget trains that disappeared from registry
        foreach (var gone in _prevLead.Keys.Where(k => !activeNets.Contains(k)).ToArray())
            _prevLead.Remove(gone);
        foreach (var gone in _routes.Keys.Where(k => !activeNets.Contains(k)).ToArray())
            _routes.Remove(gone);

        // 4. Detect crossed signals (marks granted hops passed AND logs SPAD for red signals!)
        foreach (var t in trains)
        {
            if (!leads.TryGetValue(t.Net, out var lead)) continue;
            if (_prevLead.TryGetValue(t.Net, out var prevLead))
            {
                var crossed = FindCrossedSignals(prevLead, lead, path);
                foreach (var (sig, overshootM) in crossed)
                {
                    _knownControlledSignals.Add(sig.Key);

                    // Check if this train holds an unpassed granted hop for this exact signal
                    MultiSignalRouteHop? matchedHop = null;
                    if (_routes.TryGetValue(t.Net, out var trainRoute))
                    {
                        matchedHop = trainRoute.Hops.FirstOrDefault(h => h.EntrySignal == sig.Key && !h.SignalPassed);
                    }

                    var priorAspect = aspectsBefore.GetValueOrDefault(sig.Key, ServerSignalAspect.Hp0);
                    if (matchedHop != null && !priorAspect.IsStop())
                    {
                        // Legitimate passage on server green/yellow -> drop signal back to Hp0 behind nose!
                        matchedHop.SignalPassed = true;
                        if (_manualOverrides.TryGetValue(sig.Key, out var manAsp) && !manAsp.IsStop())
                            _manualOverrides.Remove(sig.Key);
                    }
                    else
                    {
                        if (matchedHop != null) matchedHop.SignalPassed = true;
                        // Passing a manually opened signal drops it back to Hp0 behind the train without SPAD
                        if (_manualOverrides.TryGetValue(sig.Key, out var manAsp) && !manAsp.IsStop())
                        {
                            _manualOverrides.Remove(sig.Key);
                        }
                        else if (priorAspect.IsStop())
                        {
                            // SPAD: train crossed a signal that was RED (Hp0) on the server (including /close overrides)!
                            var key = (t.Net, sig.Key);
                            if (!_lastSpadAt.TryGetValue(key, out double prevAt) || now - prevAt >= SpadCooldownSeconds)
                            {
                                _lastSpadAt[key] = now;
                                var violation = new SignalViolationRecord(
                                    now, roomName, t.Net, t.DriverName, sig.Key,
                                    string.IsNullOrEmpty(sig.SignalIdText) ? GuidWire.ToHexUpper(sig.Guid)[..8] : sig.SignalIdText,
                                    t.SpeedMps, overshootM, "passed red server signal (Hp0)");
                                _violations.Add(violation);
                                newViolations.Add(violation);
                            }
                        }
                    }
                }
            }
            _prevLead[t.Net] = lead;
        }

        // 5. Tail-clearing sectional release for every active route
        foreach (var (net, route) in _routes.ToArray())
        {
            var occupied = _occupiedByTrain.GetValueOrDefault(net) ?? EmptyGuidSet;

            // Update approach sections
            foreach (var sec in route.ApproachSections)
            {
                if (occupied.Contains(sec)) route.ApproachEntered.Add(sec);
                else if (route.ApproachEntered.Contains(sec)) route.ApproachReleased.Add(sec);
            }
            // If train already passed hop 0 entry signal and is no longer occupying an approach section, release it
            if (route.Hops.Count > 0 && route.Hops[0].SignalPassed)
            {
                foreach (var sec in route.ApproachSections)
                    if (!occupied.Contains(sec)) { route.ApproachEntered.Add(sec); route.ApproachReleased.Add(sec); }
            }

            // Update each hop's ordered sections (strict tail clearing!)
            for (int h = 0; h < route.Hops.Count; h++)
            {
                var hop = route.Hops[h];
                int highestEntered = -1;
                for (int i = 0; i < hop.OrderedSections.Length; i++)
                {
                    var sec = hop.OrderedSections[i];
                    if (occupied.Contains(sec))
                    {
                        // Only infer SignalPassed from occupancy on sections strictly past the entry signal (i >= 1)
                        // because i == 0 can be shared with the entry signal's boundary before the nose crosses it.
                        if (i >= 1 && !hop.SignalPassed) hop.SignalPassed = true;
                        if (hop.SignalPassed)
                        {
                            hop.EnteredSections.Add(sec);
                            highestEntered = i;
                        }
                    }
                    else if (hop.SignalPassed && hop.EnteredSections.Contains(sec))
                    {
                        // Tail has completely left this section!
                        hop.ReleasedSections.Add(sec);
                    }
                }
                // Handle fast trains stepping across a very short intermediate section in a single tick
                if (hop.SignalPassed && highestEntered > 0)
                {
                    for (int i = 0; i < highestEntered; i++)
                    {
                        var earlier = hop.OrderedSections[i];
                        if (!occupied.Contains(earlier))
                        {
                            hop.EnteredSections.Add(earlier);
                            hop.ReleasedSections.Add(earlier);
                        }
                    }
                }
                // If a downstream hop has already been entered, any unoccupied section in earlier hops is cleared by tail
                if (h > 0 && hop.SignalPassed)
                {
                    for (int prev = 0; prev < h; prev++)
                    {
                        var prevHop = route.Hops[prev];
                        prevHop.SignalPassed = true;
                        foreach (var sec in prevHop.OrderedSections)
                            if (!occupied.Contains(sec))
                            {
                                prevHop.EnteredSections.Add(sec);
                                prevHop.ReleasedSections.Add(sec);
                            }
                    }
                }
            }

            if (route.IsComplete)
                _routes.Remove(net);
        }

        // 6. Optional auto-routing (and rolling lookahead extension) for active drivers
        if (autoRoute)
        {
            foreach (var t in trains.OrderBy(x => x.Net))
            {
                if (!t.ActiveDriver || !leads.TryGetValue(t.Net, out var lead)) continue;
                if (_routes.ContainsKey(t.Net))
                    TryExtendRoute(t.Net, autoMaxHops, switchStates);
                else
                    TrySetMultiSignalRoute(t.Net, lead, autoMaxHops, switchStates, now, out _, out _);
            }
        }

        // Also register nearest signal ahead of every active train so server explicitly publishes Hp0 when blocked!
        foreach (var t in trains)
        {
            if (leads.TryGetValue(t.Net, out var lead))
            {
                var ahead = _catalogue.NextSignal(lead, path);
                if (ahead != null) _knownControlledSignals.Add(ahead.Signal.Key);
            }
        }

        // 7. Recompute authoritative server signal aspects
        RecomputeDirectives(switchStates, path);
        return newViolations;
    }

    private List<(CatalogSignal Signal, double OvershootM)> FindCrossedSignals(
        RailPosition prevLead,
        RailPosition currentLead,
        IReadOnlyDictionary<(string Node, Guid InRibbon), Guid> path)
    {
        var crossed = new List<(CatalogSignal, double)>();
        if (prevLead == currentLead || !_stations.IsValid(prevLead) || !_stations.IsValid(currentLead))
            return crossed;

        // Walk forward from prevLead up to 250 m along confirmed path looking for currentLead
        const double maxStepM = 250.0;
        double? distMoved = null;
        foreach (var (ribbon, pos, dir, total, span) in _stations.Walk(prevLead, maxStepM, path))
        {
            if (ribbon == currentLead.Ribbon && dir == currentLead.Direction)
            {
                double delta = dir == 0 ? (currentLead.Fraction - pos) : (pos - currentLead.Fraction);
                if (delta >= -1e-6)
                {
                    distMoved = total + Math.Max(0.0, delta) * _stations.RailLength(ribbon);
                    break;
                }
            }
        }

        if (distMoved is not { } moved || moved <= 1e-4 || moved > maxStepM)
            return crossed;

        double searchFrom = 1e-5;
        while (searchFrom < moved)
        {
            var next = _catalogue.NextSignal(prevLead, path, limit: moved, minDistance: searchFrom);
            if (next == null) break;
            if (next.DistanceM <= moved + 1e-5)
            {
                double overshoot = Math.Max(0.0, moved - next.DistanceM);
                crossed.Add((next.Signal, overshoot));
                searchFrom = next.DistanceM + 0.05;
            }
            else break;
        }
        return crossed;
    }

    private void RecomputeDirectives(
        IReadOnlyDictionary<Guid, byte>? switchStates,
        IReadOnlyDictionary<(string Node, Guid InRibbon), Guid>? path)
    {
        var next = new Dictionary<SignalId, ServerSignalAspect>();
        foreach (var sigKey in _knownControlledSignals)
            next[sigKey] = ServerSignalAspect.Hp0;

        foreach (var (net, route) in _routes)
        {
            foreach (var hop in route.Hops)
            {
                next[hop.ExitSignal] = next.GetValueOrDefault(hop.ExitSignal, ServerSignalAspect.Hp0);
                if (hop.SignalPassed || hop.IsFullyCleared)
                {
                    next[hop.EntrySignal] = ServerSignalAspect.Hp0;
                    continue;
                }
                // Ensure no OTHER train is occupying any section of this hop
                bool clearOfOthers = hop.OrderedSections.All(sec =>
                    !_sectionOccupants.TryGetValue(sec, out var occs) || occs.All(o => o == net));
                bool switchesOk = switchStates == null || hop.RequiredSwitches.All(kv =>
                    switchStates.TryGetValue(kv.Key, out byte cur) && cur == kv.Value);
                next[hop.EntrySignal] = clearOfOthers && switchesOk ? hop.ClearedAspect : ServerSignalAspect.Hp0;
            }
        }

        // Manual dispatcher overrides (/open, /close) take precedence over automatic calculation
        foreach (var (sigKey, manualAspect) in _manualOverrides)
            next[sigKey] = manualAspect;

        bool changed = next.Count != _directives.Count ||
            next.Any(kv => !_directives.TryGetValue(kv.Key, out var old) || old != kv.Value);
        if (changed)
        {
            _directives.Clear();
            foreach (var (k, v) in next) _directives[k] = v;
            DirectivesRevision = unchecked(DirectivesRevision + 1);
            if (DirectivesRevision == 0) DirectivesRevision = 1;
        }
    }

    public SignalDirectiveEntry[] BuildDirectiveSnapshot() =>
        _directives
            .OrderBy(kv => kv.Key.Ribbon)
            .ThenBy(kv => kv.Key.Id)
            .Select(kv => new SignalDirectiveEntry(kv.Key, kv.Value))
            .ToArray();
}
