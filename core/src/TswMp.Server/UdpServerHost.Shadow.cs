using TswMp.Api;
using TswMp.Protocol;

namespace TswMp.Server;

public sealed partial class UdpServerHost
{
    // Survives a room closing and reopening while the host keeps its train registry.
    private readonly HashSet<(string Room, uint Net)> _unlocated = [];

    public ShadowReport? ShadowStatus(string room) => _sessions.GetValueOrDefault(room)?.Shadow?.Latest;

    private static bool IsPresent(WireTrain t) =>
        t.Formation is not (ProtocolConstants.GoneFormation or ProtocolConstants.ClearFormation);

    private void ForgetShadowTrain(string room, uint net)
    {
        _unlocated.Remove((room, net));
        _sessions.GetValueOrDefault(room)?.Shadow?.Cancel(net);
    }

    private (bool Accepted, string Reason) RequestShadowRoute(RoomState room, SetRouteReservation req, PlayerId? sender)
    {
        if (room.Shadow == null) return (false, "shadow mode disabled for this room");
        if (sender is { } player && !room.Core.HasPermission(player, ShadowRouteModule.Permission))
            return (false, "dispatcher permission required");
        if (_signalCatalogue?.GetSignal(req.EntrySignal) is not { TableValid: true } signal ||
            !_signalCatalogue.RoutesFrom(signal).TryGetValue(req.RouteIndex, out var route) || !route.Enabled)
            return (false, "unknown or disabled signal route");
        if (req.ReservedFor is { } id && (!_trains.TryGetValue(room.Code, out var registry) ||
            !registry.TryGetValue(id.Value, out var train) || !IsPresent(train)))
            return (false, "unknown train");
        return room.Shadow.Request(req, _clock());
    }

    private ShadowInput ReadShadowTrain(RoomState room, WireTrain train, double now)
    {
        uint net = train.Net;
        if (_config.ShadowTrainLengthsM == null ||
            !_config.ShadowTrainLengthsM.TryGetValue(train.Formation, out double length) ||
            !double.IsFinite(length) || length is <= 0 or > 10000)
            return new(train, null, "unknown train length");
        if (net == 0 || !room.Core.Trains.TryGetValue(new TrainId(net), out var registered) ||
            registered.Formation != train.Formation)
            return new(train, length, "train registry mismatch");

        var owners = room.Players.Values.Where(p => ParseNetTag(p.Formation) == net).ToArray();
        if (owners.Length == 0)
        {
            if (registered.Lease != null || _unlocated.Contains((room.Code, net)))
                return new(train, length, "no verified parked position");
            return new(train, length, Reference: train.ToRailPosition(), Parked: true);
        }
        var p = owners[0];
        if (owners.Length != 1 || p.Lease == null || registered.Lease != p.Lease || p.SwitchPeer is null or 0 ||
            (p.State.Flags & TrainMotionFlags.OnFoot) != 0)
            return new(train, length, "unknown or conflicting driver");
        var tag = p.Formation.Split('|', 2);
        if (tag.Length != 2 || tag[0] != $"net:{net}" ||
            !(tag[1] == train.Formation || (train.Formation == Br422.Formation && tag[1] == Br422.ModelClass) ||
              (train.Formation == Br146.Formation && tag[1] == Br146.ModelClass)))
            return new(train, length, "driver model mismatch");
        if (p.LastSeq < 0 || now - p.StateAt is < 0 or >= ProtocolConstants.LiveTtlSeconds ||
            registered.Motion?.Sequence != p.State.Seq)
            return new(train, length, "missing or stale motion");
        if (p.RailFix is not { } fix || fix.Train.Net != net || fix.Train.Formation != train.Formation ||
            now - p.FixAt is < 0 or >= ProtocolConstants.FixTtlSeconds || Math.Abs(p.State.Pos0 - fix.Distance) > 400)
            return new(train, length, "missing or stale rail fix");
        bool reverse = p.State.Speed < -StopTracker.StopMps ||
            (Math.Abs(p.State.Speed) <= StopTracker.StopMps && p.State.Reverser < 0);
        return new(train, length, Reference: fix.Train.ToRailPosition(), DeltaM: p.State.Pos0 - fix.Distance,
            DistanceM: p.State.Pos0, SpeedMps: p.State.Speed, Reverse: reverse);
    }

    private void UpdateShadow(RoomState room, AuthorityShadow shadow)
    {
        double now = _clock();
        _trains.TryGetValue(room.Code, out var registry);
        ShadowInput[] trains = [];
        try
        {
            if (registry != null)
                trains = registry.Values.Where(IsPresent).Select(t => ReadShadowTrain(room, t, now)).ToArray();
            string? error = Sample();
            if (error != null) shadow.Hold(now, trains, error);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An observer or layout provider failure must not interrupt the UDP loop.
            shadow.Hold(now, trains, $"shadow observation failed ({ex.GetType().Name})");
        }
        shadow.LogChanges(room.Code, _log);

        string? Sample()
        {
            if (_stations == null || _trackSections?.Package != "Wuppertal" ||
                _signalCatalogue == null || _signalCatalogue.Stations != _stations)
                return "Osten track or signal data unavailable";
            if (room.Players.Values.Any(p => p.Formation != "spectator|none" &&
                (ParseNetTag(p.Formation) is not { } id || registry == null ||
                 !registry.TryGetValue(id, out var entry) || !IsPresent(entry))))
                return "unregistered driver";
            if (!_stationHosts.TryGetValue(room.Code, out var readLayout) || readLayout == null)
                return "no host switch layout";
            var board = Board(room.Code);
            var gate = board.Status(now, PeerSnapshots(room));
            if (!gate.Ready) return $"switch gate: {gate.Result}";
            var sample = readLayout();
            if (sample == null || board.HostLayout == null ||
                !board.HostLayout.AsSpan().SequenceEqual(sample.Value.Layout))
                return "host layout unavailable or changed";

            var states = sample.Value.States;
            if (states.Count == 0 || states.Count > ProtocolConstants.MaxSwitches ||
                states.Any(s => s.Key == Guid.Empty || s.Value > 3) || !_stations.CoversTurnouts(states))
                return "incomplete host layout";
            var digest = PacketCodec.SwitchDigest(states.Select(s =>
                new KeyValuePair<Guid, WireSwitchEntry>(s.Key, new(s.Value, 0))));
            if (!digest.AsSpan().SequenceEqual(sample.Value.Layout))
                return "host layout does not match confirmed states";
            var revisions = states.Keys.ToDictionary(g => g, _ => 0u);
            if (_switches.TryGetValue(room.Code, out var overrides))
                foreach (var (guid, sw) in overrides)
                {
                    if (!states.TryGetValue(guid, out byte state) || sw.Position != state)
                        return "host layout disagrees with server switches";
                    revisions[guid] = sw.Revision;
                }

            shadow.Evaluate(now, trains, _stations, _signalCatalogue, _trackSections, states, revisions,
                _stations.RouteFor(states));
            return null;
        }
    }
}
