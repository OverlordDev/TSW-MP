using TswMp.Api;
using TswMp.Protocol;

namespace TswMp.Server;

public sealed record ShadowDoubleSlip(Guid Id, byte State, Guid Incoming, Guid Section,
    double DistanceFromSignalM, DoubleSlipPath[] Alternatives);

public sealed record ShadowTrainDecision(
    uint Net, string Formation, string Decision, string Reason, double? LengthM, Guid[] OccupiedSections,
    string? Signal = null, SignalId? SignalKey = null, double? SignalDistanceM = null,
    double? StopDistanceM = null, int? RouteIndex = null, string Source = "auto",
    string[]? ReservedSections = null, Guid[]? ReservedSwitches = null, ShadowDoubleSlip? UnresolvedSlip = null);

public sealed record ShadowRequest(uint Net, SignalId Signal, int RouteIndex, double ExpiresAt);
public sealed record ShadowReport(double SampleAt, string? HoldReason, ShadowTrainDecision[] Trains,
    ShadowRequest[] Requests);

internal sealed record ShadowInput(WireTrain Train, double? LengthM, string? Error = null,
    RailPosition? Reference = null, double DeltaM = 0, double DistanceM = 0, double SpeedMps = 0,
    bool Parked = false, bool Reverse = false);

/// <summary>One room, one fresh advisory board per sample. No wire, game or live authority access.</summary>
internal sealed class AuthorityShadow
{
    private readonly Dictionary<uint, ShadowRequest> _requests = [];
    private readonly Dictionary<uint, string> _lastLog = [];
    private string? _lastHold;
    public ShadowReport? Latest { get; private set; }

    public void Cancel(uint net) => _requests.Remove(net);

    private void Expire(double now)
    {
        foreach (var req in _requests.Values.ToArray())
            if (now >= req.ExpiresAt) Cancel(req.Net);
    }

    public (bool Accepted, string Reason) Request(SetRouteReservation request, double now)
    {
        Expire(now);
        var existing = _requests.Values.FirstOrDefault(r => r.Signal == request.EntrySignal);
        if (request.ReservedFor is not { } train)
        {
            if (existing == null || existing.RouteIndex != request.RouteIndex)
                return (false, "no matching shadow request");
            Cancel(existing.Net);
            return (true, "shadow request cleared");
        }
        if (existing != null && existing.Net != train.Value)
            return (false, "signal already requested in shadow");
        _requests[train.Value] = new(train.Value, request.EntrySignal, request.RouteIndex,
            now + AuthorityBoard.MaxLeaseSeconds);
        return (true, "shadow request queued for 5s, see status for decision");
    }

    public void Hold(double now, ShadowInput[] trains, string reason)
    {
        Expire(now);
        Latest = new(now, reason, trains.Select(t => Initial(t, t.Error ?? reason)).ToArray(), [.. _requests.Values]);
    }

    private static ShadowTrainDecision Initial(ShadowInput t, string reason) =>
        new(t.Train.Net, t.Train.Formation, "HOLD", reason, t.LengthM, []);

    public void Evaluate(double now, ShadowInput[] trains, StationIndex stations, SignalCatalogue catalogue,
        TrackSectionIndex sections, IReadOnlyDictionary<Guid, byte> states,
        IReadOnlyDictionary<Guid, uint> revisions, IReadOnlyDictionary<(string Node, Guid InRibbon), Guid> path)
    {
        Expire(now);
        var decisions = new Dictionary<uint, ShadowTrainDecision>();
        var origins = new Dictionary<uint, RailPosition>();
        var occupancy = new Dictionary<string, uint?>(StringComparer.Ordinal);
        string? global = null;
        foreach (var t in trains)
        {
            uint net = t.Train.Net;
            string? error = t.Error;
            RailPosition? head = error == null && t.Reference is { } reference
                ? stations.Advance(reference, t.DeltaM, path) : null;
            var covered = head is { } headPoint && t.LengthM is { } length
                ? sections.SectionsUnderTrain(stations, headPoint, length, path) : null;
            if (covered == null)
            {
                error ??= "incomplete train geometry or turnout path";
                global ??= $"net:{net} {error}";
                decisions[net] = Initial(t, error);
                continue;
            }
            foreach (var section in covered)
            {
                string key = GuidWire.ToHexUpper(section);
                if (!occupancy.TryAdd(key, net))
                    global ??= $"section occupied by multiple trains: {key}";
            }
            // The RailFix end stays fixed when backing up. The other end now leads.
            var lead = head!.Value;
            if (t.Reverse)
            {
                var tail = stations.Advance(lead, -t.LengthM!.Value, path)!.Value;
                lead = tail with { Direction = (byte)(tail.Direction ^ 1) };
            }
            origins[net] = lead;
            decisions[net] = Initial(t, t.Parked ? "parked" : "pending") with { OccupiedSections = [.. covered] };
        }

        // Never infer free space from a partial train registry. Rebuild each sample so
        // old grants cannot survive a failed observation, a layout change or a departure.
        var board = new AuthorityBoard();
        foreach (var t in trains.OrderByDescending(t => _requests.ContainsKey(t.Train.Net)).ThenBy(t => t.Train.Net))
        {
            uint net = t.Train.Net;
            if (!origins.TryGetValue(net, out var lead)) continue;
            var row = decisions[net];
            if (global != null) { decisions[net] = row with { Reason = global }; continue; }
            if (t.Parked) continue;
            var request = _requests.GetValueOrDefault(net);
            var ahead = catalogue.NextSignal(lead, path);
            if (ahead == null)
            {
                decisions[net] = row with { Reason = "no confirmed signal ahead" };
                continue;
            }
            var signal = ahead.Signal;
            double stop = ahead.DistanceM - AuthorityBoard.BrakingMargin(t.SpeedMps);
            row = row with
            {
                Signal = signal.SignalIdText, SignalKey = signal.Key, SignalDistanceM = ahead.DistanceM,
                StopDistanceM = Math.Max(0, stop), Source = request == null ? "auto" : "dispatcher",
                RouteIndex = request?.RouteIndex,
            };
            ShadowTrainDecision Reject(string why) => row with { Reason = why };
            if (!signal.TableValid || signal.TowardIncreasing == signal.TowardDecreasing)
                decisions[net] = Reject("invalid signal table or direction");
            else if (request != null && request.Signal != signal.Key)
                decisions[net] = Reject("requested signal is not next");
            else if (_requests.Values.Any(r => r.Signal == signal.Key && r.Net != net))
                decisions[net] = Reject("signal requested for another train");
            else if (stop <= 0)
                decisions[net] = Reject("inside signal braking margin");
            else
            {
                var matches = catalogue.CompatibleRoutes(signal, states, path);
                if (request != null) matches.RemoveAll(r => r.Route.Index != request.RouteIndex);
                if (matches.Count != 1)
                {
                    if (matches.Count != 0) decisions[net] = Reject("ambiguous route");
                    else if (request != null) decisions[net] = Reject("requested route incompatible");
                    else
                    {
                        string reason = ExplainMissingRoute(catalogue, signal, path, states, out var slip);
                        decisions[net] = Reject(reason) with { UnresolvedSlip = slip };
                    }
                    continue;
                }

                var (route, required) = matches[0];
                row = row with { RouteIndex = route.Index };
                var end = new RailPosition(signal.Ribbon, signal.Pos, (byte)(signal.TowardIncreasing ? 0 : 1));
                var approach = sections.SectionsUnderTrain(stations, end, ahead.DistanceM, path);
                var switches = stations.SwitchesAlong(lead, ahead.DistanceM, path);
                if (approach == null || switches == null || route.Sections.Length == 0 ||
                    route.Sections.Any(s => !GuidWire.TryParseHex32(s, out var id) || !sections.ContainsSection(id)))
                {
                    decisions[net] = Reject("route or approach geometry unknown");
                    continue;
                }

                var blocks = new HashSet<string>(route.Sections, StringComparer.Ordinal);
                blocks.UnionWith(approach.Select(GuidWire.ToHexUpper));
                foreach (var id in switches) required[id] = states[id];
                foreach (var block in blocks) occupancy.TryAdd(block, null);
                int direction = t.Reverse ? -1 : 1;
                var result = board.Grant(net, signal.Key, route.Index, t.DistanceM, t.DistanceM + direction * stop,
                    direction, blocks, required, states, revisions, occupancy, now, now);
                decisions[net] = result.Decision == AuthorityDecision.Allow
                    ? row with { Decision = "ALLOW", Reason = "approach only", ReservedSections = [.. blocks],
                        ReservedSwitches = [.. required.Keys] }
                    : Reject(result.Reason);
            }
        }
        Latest = new(now, global, [.. decisions.Values], [.. _requests.Values]);
    }

    private static string ExplainMissingRoute(SignalCatalogue catalogue, CatalogSignal signal,
        IReadOnlyDictionary<(string Node, Guid InRibbon), Guid> path, IReadOnlyDictionary<Guid, byte> states,
        out ShadowDoubleSlip? unresolved)
    {
        unresolved = null;
        var start = new RailPosition(signal.Ribbon, signal.Pos, (byte)(signal.TowardIncreasing ? 0 : 1));
        var next = catalogue.NextSignal(start, path, minDistance: 0.02);
        if (next == null)
        {
            if (catalogue.Stations.FirstUnresolvedFork(start, 10_000, path) is not { } fork)
                return "exit signal unknown";
            if (catalogue.Stations.DoubleSlipAt(fork.Node) is { } slip && states.TryGetValue(slip.Id, out var state))
                unresolved = new(slip.Id, state, fork.Incoming, slip.Section, fork.DistanceM,
                    slip.Paths.Where(p => p.Ingoing == fork.Incoming || p.Outgoing == fork.Incoming ||
                        p.First == fork.Incoming || p.Second == fork.Incoming).ToArray());
            return $"unresolved exit junction {fork.Node}";
        }
        var routes = catalogue.RoutesFrom(signal).Values.Where(r =>
            r.NextSignal == next.Signal.Guid && r.NextRibbon == next.Signal.Ribbon &&
            Math.Abs(next.DistanceM - r.DistanceM) <= 10).ToArray();
        if (routes.Length > 0 && routes.All(r => !r.Enabled)) return "matching exit route disabled";
        return "no compatible route";
    }

    public void LogChanges(string room, Action<string> log)
    {
        if (Latest is not { } report) return;
        if (_lastHold != report.HoldReason)
        {
            log($"[shadow {room}] {report.HoldReason ?? "world sample available"}");
            _lastHold = report.HoldReason;
        }
        foreach (var net in _lastLog.Keys.ToArray())
            if (!report.Trains.Any(t => t.Net == net)) _lastLog.Remove(net);
        foreach (var decision in report.Trains)
        {
            string key = $"{decision.Decision} {decision.Reason} signal={decision.Signal} route={decision.RouteIndex} {decision.Source}";
            if (decision.UnresolvedSlip is { } slip)
                key += $" double_slip={slip.Id:N} state={slip.State} incoming={slip.Incoming:N} after_signal_m={slip.DistanceFromSignalM:F2}";
            if (_lastLog.GetValueOrDefault(decision.Net) == key) continue;
            _lastLog[decision.Net] = key;
            log($"[shadow {room}] net:{decision.Net} {key} stop_m={decision.StopDistanceM:F1}");
        }
    }
}
