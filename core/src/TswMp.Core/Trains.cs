using TswMp.Api;

namespace TswMp.Core;

public sealed partial class ServerRoom
{
    private static long _leaseNumber;
    // Keep the last accepted sequence even when a stale sample is no longer visible.
    private readonly Dictionary<TrainId, (uint Sequence, long Until)> _lastMotion = [];
    private readonly Dictionary<TrainId, uint> _lastCab = [];

    private void ExpireMotion()
    {
        foreach (var (id, stamp) in _lastMotion)
        {
            if (stamp.Until > Tick || _trains[id].Motion == null) continue;
            _trains[id] = _trains[id] with { Motion = null, DriverCab = null };
            Publish(new MotionExpired(id));
        }
    }

    public bool RegisterTrain(TrainId id, string formation, RailPosition spawn)
    {
        Require();
        if (id.Value == 0 || _trains.Count >= Room.MaxTrains ||
            !Validation.Formation(formation) || !Validation.Rail(spawn)) return false;
        var train = new Train(id, formation, spawn);
        if (!_trains.TryAdd(id, train)) return false;
        Publish(new TrainSpawned(train));
        return true;
    }

    public bool UnregisterTrain(TrainId id)
    {
        Require();
        if (!_trains.TryGetValue(id, out var train) || train.Driver != null ||
            _players.Values.Any(p => p.Person?.TrainId == id)) return false;
        _trains.Remove(id);
        Publish(new TrainRemoved(id));
        return true;
    }

    public DriverLease? ClaimDriver(PlayerId player, TrainId id)
    {
        Require();
        if (!_players.ContainsKey(player) || !_trains.TryGetValue(id, out var train) ||
            train.Driver != null || _trains.Values.Any(t => t.Driver == player)) return null;

        var lease = new DriverLease(id, player, Interlocked.Increment(ref _leaseNumber));
        _trains[id] = train with { Lease = lease };
        Publish(new DriverChanged(id, null, lease));
        return lease;
    }

    public bool ReleaseDriver(DriverLease lease)
    {
        Require();
        if (!_trains.TryGetValue(lease.TrainId, out var train) || train.Lease != lease) return false;
        // Motion and cab are live measurements tied to this driver, not a parked rail fix.
        _lastMotion.Remove(train.Id);
        _lastCab.Remove(train.Id);
        _trains[train.Id] = train with { Lease = null, Motion = null, DriverCab = null };
        Publish(new DriverChanged(train.Id, lease, null));
        return true;
    }

    public bool ReportMotion(DriverLease lease, TrainMotion motion)
    {
        Require();
        if (!_trains.TryGetValue(lease.TrainId, out var train) || train.Lease != lease ||
            !double.IsFinite(motion.DistanceM) || !(Math.Abs(motion.SpeedMps) <= 120) ||
            (motion.Position is { } pos && !Validation.Rail(pos)) ||
            (_lastMotion.TryGetValue(train.Id, out var last) && !Validation.Newer(motion.Sequence, last.Sequence)))
            return false;
        _lastMotion[train.Id] = (motion.Sequence, Tick + (Room.TickRate * 650 + 999) / 1000);
        train = train with { Motion = motion };
        _trains[train.Id] = train;
        Publish(new TrainMoved(train, motion));
        return true;
    }

    public bool ReportDriverCab(DriverLease lease, CabState state)
    {
        Require();
        return _trains.TryGetValue(lease.TrainId, out var train) && train.Lease == lease &&
            train.Motion is { } motion && unchecked(motion.Sequence - state.Revision) <= 10 &&
            (!_lastCab.TryGetValue(train.Id, out uint previous) || Validation.Newer(state.Revision, previous)) &&
            ApplyCab(train, state, shared: false);
    }

    /// <summary>Full, already merged shared snapshot from a trusted host, never raw touches.</summary>
    public bool ObserveSharedCab(TrainId id, CabState state)
    {
        Require();
        return _trains.TryGetValue(id, out var train) && ApplyCab(train, state, shared: true);
    }

    private bool ApplyCab(Train train, CabState state, bool shared)
    {
        if ((shared && train.SharedCab is { } old && !Validation.Newer(state.Revision, old.Revision)) ||
            state.Values is not { Count: > 0 } ||
            state.Values.Any(p => !Validation.KnownField(train.Formation, p.Key, shared) || p.Value > 10000))
            return false;
        if (!shared) _lastCab[train.Id] = state.Revision;
        train = shared ? train with { SharedCab = state } : train with { DriverCab = state };
        _trains[train.Id] = train;
        Publish(new CabUpdated(train, state, shared));
        return true;
    }

    public bool ReportPerson(PlayerId id, PersonState state)
    {
        Require();
        double bound = state.TrainId == null ? 1e9 : 1e4;
        if (!_players.TryGetValue(id, out var player) ||
            (player.Person is { } last && !Validation.Newer(state.Sequence, last.Sequence)) ||
            (state.TrainId is { } train ? !_trains.ContainsKey(train) || state.CarIndex >= 64 : state.CarIndex != 0) ||
            !(Math.Abs(state.Xcm) <= bound && Math.Abs(state.Ycm) <= bound &&
              Math.Abs(state.Zcm) <= bound && Math.Abs(state.YawDegrees) <= 720) || !Enum.IsDefined(state.Pose))
            return false;
        player = player with { Person = state };
        _players[id] = player;
        Publish(new PersonUpdated(player, state));
        return true;
    }
}
