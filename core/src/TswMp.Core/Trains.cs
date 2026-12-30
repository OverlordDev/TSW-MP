using TswMp.Api;

namespace TswMp.Core;

public sealed partial class ServerRoom
{
    private static long _leaseNumber;
    // Keep the last accepted sequence even when a stale sample is no longer visible.
    private readonly Dictionary<TrainId, (uint Sequence, long Until)> _lastMotion = [];
    private readonly Dictionary<TrainId, uint> _lastCab = [];
    private readonly Dictionary<TrainId, uint> _lastPassengerDoors = [];
    private readonly Dictionary<TrainId, uint> _lastCabDoors = [];
    private readonly Dictionary<TrainId, uint> _lastExteriorLights = [];
    private readonly Dictionary<TrainId, uint> _lastDestinations = [];

    private void ExpireMotion()
    {
        foreach (var (id, stamp) in _lastMotion)
        {
            if (stamp.Until > Tick || _trains[id].Motion == null) continue;
            _trains[id] = _trains[id] with
            {
                Motion = null,
                DriverCab = null,
                PassengerDoors = null,
                CabDoors = null,
                ExteriorLights = null,
                Destinations = null,
            };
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

    public bool RelocateTrain(TrainId id, RailPosition spawn)
    {
        Require();
        if (!_trains.TryGetValue(id, out var train) || !Validation.Rail(spawn)) return false;
        if (train.Spawn == spawn) return true;
        var previous = train.Spawn;
        train = train with { Spawn = spawn };
        _trains[id] = train;
        Publish(new TrainRelocated(train, previous, spawn));
        return true;
    }

    public bool UnregisterTrain(TrainId id)
    {
        Require();
        if (!_trains.TryGetValue(id, out var train) || train.Driver != null ||
            _players.Values.Any(p => p.Person?.TrainId == id)) return false;
        _trains.Remove(id);
        _lastMotion.Remove(id);
        _lastCab.Remove(id);
        _lastPassengerDoors.Remove(id);
        _lastCabDoors.Remove(id);
        _lastExteriorLights.Remove(id);
        _lastDestinations.Remove(id);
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
        // Motion and live cab/equipment readings belong to this driver session, not a parked fix.
        _lastMotion.Remove(train.Id);
        _lastCab.Remove(train.Id);
        _lastPassengerDoors.Remove(train.Id);
        _lastCabDoors.Remove(train.Id);
        _lastExteriorLights.Remove(train.Id);
        _lastDestinations.Remove(train.Id);
        _trains[train.Id] = train with
        {
            Lease = null,
            Motion = null,
            DriverCab = null,
            PassengerDoors = null,
            CabDoors = null,
            ExteriorLights = null,
            Destinations = null,
            Station = null,
        };
        Publish(new DriverChanged(train.Id, lease, null));
        return true;
    }

    public bool ReportMotion(DriverLease lease, TrainMotion motion)
    {
        Require();
        if (!_trains.TryGetValue(lease.TrainId, out var train) || train.Lease != lease ||
            !double.IsFinite(motion.DistanceM) || !(Math.Abs(motion.SpeedMps) <= 120) ||
            !float.IsFinite(motion.Throttle) || !float.IsFinite(motion.Brake) ||
            motion.Reverser is < -1 or > 1 ||
            (motion.Position is { } pos && !Validation.Rail(pos)) ||
            (motion.Geo is { } geo && !Validation.Geo(geo)) ||
            (_lastMotion.TryGetValue(train.Id, out var last) && !Validation.Newer(motion.Sequence, last.Sequence)))
            return false;
        _lastMotion[train.Id] = (motion.Sequence, Tick + (Room.TickRate * 650 + 999) / 1000);
        train = train with { Motion = motion };
        _trains[train.Id] = train;
        Publish(new TrainMoved(train, motion));
        return true;
    }

    private bool CheckDriverStream(DriverLease lease, uint sequence, Dictionary<TrainId, uint> lastMap, out Train train)
    {
        train = null!;
        return _trains.TryGetValue(lease.TrainId, out train!) &&
            train.Lease == lease &&
            train.Motion is { } motion &&
            unchecked(motion.Sequence - sequence) <= 10 &&
            (!lastMap.TryGetValue(train.Id, out uint previous) || Validation.Newer(sequence, previous));
    }

    public bool ReportDriverCab(DriverLease lease, CabState state)
    {
        Require();
        return CheckDriverStream(lease, state.Revision, _lastCab, out var train) &&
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
            state.Values.Any(p => !Validation.KnownField(_profiles, train.Formation, p.Key, p.Value, shared)))
            return false;
        if (!shared) _lastCab[train.Id] = state.Revision;
        train = shared ? train with { SharedCab = state } : train with { DriverCab = state };
        _trains[train.Id] = train;
        Publish(new CabUpdated(train, state, shared));
        return true;
    }

    public bool ReportPassengerDoors(DriverLease lease, DoorSnapshot doors)
    {
        Require();
        if (!CheckDriverStream(lease, doors.Sequence, _lastPassengerDoors, out var train) ||
            !Validation.DoorSnapshot(_profiles, train.Formation, doors, cabDoors: false))
            return false;
        _lastPassengerDoors[train.Id] = doors.Sequence;
        train = train with { PassengerDoors = doors };
        _trains[train.Id] = train;
        Publish(new PassengerDoorsUpdated(train, doors));
        return true;
    }

    public bool ReportCabDoors(DriverLease lease, DoorSnapshot doors)
    {
        Require();
        if (!CheckDriverStream(lease, doors.Sequence, _lastCabDoors, out var train) ||
            !Validation.DoorSnapshot(_profiles, train.Formation, doors, cabDoors: true))
            return false;
        _lastCabDoors[train.Id] = doors.Sequence;
        train = train with { CabDoors = doors };
        _trains[train.Id] = train;
        Publish(new CabDoorsUpdated(train, doors));
        return true;
    }

    public bool ReportExteriorLights(DriverLease lease, ExteriorLightState lights)
    {
        Require();
        if (!CheckDriverStream(lease, lights.Sequence, _lastExteriorLights, out var train) ||
            !Validation.ExteriorLights(_profiles, train.Formation, lights))
            return false;
        _lastExteriorLights[train.Id] = lights.Sequence;
        train = train with { ExteriorLights = lights };
        _trains[train.Id] = train;
        Publish(new ExteriorLightsUpdated(train, lights));
        return true;
    }

    public bool ReportDestinations(DriverLease lease, DestinationState destinations)
    {
        Require();
        if (!CheckDriverStream(lease, destinations.Sequence, _lastDestinations, out var train) ||
            !Validation.Destinations(_profiles, train.Formation, destinations))
            return false;
        _lastDestinations[train.Id] = destinations.Sequence;
        train = train with { Destinations = destinations };
        _trains[train.Id] = train;
        Publish(new DestinationsUpdated(train, destinations));
        return true;
    }

    public bool ReportStationState(TrainId id, TrainStationState? station)
    {
        Require();
        if (!_trains.TryGetValue(id, out var train)) return false;
        if (station != null && !Validation.Rail(station.Point)) return false;
        _trains[id] = train with { Station = station };
        return true;
    }

    public bool NotifyPlatformArrival(TrainId id, PlatformInfo platform, PlatformSide side)
    {
        Require();
        if (!_trains.TryGetValue(id, out var train) || !Enum.IsDefined(side) ||
            !Validation.Rail(platform.Centre)) return false;
        Publish(new TrainArrivedAtPlatform(train, platform, side));
        return true;
    }

    public bool NotifyPlatformDeparture(TrainId id, PlatformInfo platform)
    {
        Require();
        if (!_trains.TryGetValue(id, out var train) || !Validation.Rail(platform.Centre)) return false;
        Publish(new TrainDepartedPlatform(train, platform));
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
              Math.Abs(state.Zcm) <= bound && Math.Abs(state.YawDegrees) <= 720) ||
            !Enum.IsDefined(state.Pose) || !Validation.Avatar(state.Appearance))
            return false;
        player = player with { Person = state };
        _players[id] = player;
        Publish(new PersonUpdated(player, state));
        return true;
    }
}
