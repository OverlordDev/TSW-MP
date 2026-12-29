using System.Collections.Immutable;

namespace TswMp.Api;

public readonly record struct PlayerId(uint Value);
public readonly record struct TrainId(uint Value);
public sealed record RoomInfo(string Name, string Route, int MaxPlayers = 8, int MaxTrains = 64, int TickRate = 20);

public sealed record Player(PlayerId Id, string Name, PersonState? Person = null);
public enum Pose { Standing, Sitting }
/// <summary>World coordinates on foot, vehicle-relative coordinates aboard. Sitting does not grant control.</summary>
public sealed record PersonState(uint Sequence, TrainId? TrainId, byte CarIndex,
    double Xcm, double Ycm, double Zcm, float YawDegrees, Pose Pose);

/// <summary>Position is a fraction along a track ribbon. Direction is the protocol's 0 or 1.</summary>
public readonly record struct RailPosition(Guid Ribbon, double Fraction, byte Direction);

/// <summary>Generation changes even if the same player retakes the same train.</summary>
public readonly record struct DriverLease(TrainId TrainId, PlayerId PlayerId, long Generation);
public sealed record TrainMotion(uint Sequence, double DistanceM, double SpeedMps, RailPosition? Position = null);

/// <summary>Profile-specific field index within one vehicle. Values are 0..10000. Absent means unknown.</summary>
public readonly record struct CabField(byte CarIndex, byte Profile, byte Index);
public sealed record CabState(uint Revision, ImmutableDictionary<CabField, ushort> Values);

public sealed record Train(TrainId Id, string Formation, RailPosition Spawn, DriverLease? Lease = null,
    TrainMotion? Motion = null, CabState? DriverCab = null, CabState? SharedCab = null)
{
    public PlayerId? Driver => Lease?.PlayerId;
}

public enum SwitchGate { Unknown, Hold, Ready }
public sealed record SwitchState(Guid Id, byte Position, uint Revision);
public readonly record struct SignalKey(PlayerId Observer, Guid Id);
public sealed record SignalState(SignalKey Key, string Aspect, uint Sequence, long ExpiresAtTick);
