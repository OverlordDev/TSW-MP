using System.Collections.Immutable;

namespace TswMp.Api;

public readonly record struct PlayerId(uint Value);

/// <summary>Stable peer/installation identifier across cab-switch reconnects (UDP switch_peer).</summary>
public readonly record struct PeerId(ulong Value);

public readonly record struct TrainId(uint Value);

public sealed record RoomInfo(string Name, string Route, int MaxPlayers = 8, int MaxTrains = 64, int TickRate = 20);

public enum Gender : byte { Male = 0, Female = 1 }

public sealed record AvatarAppearance(Gender Gender = Gender.Male, string Head = "", string Hair = "");

public enum Pose : byte { Standing = 0, Sitting = 1 }

/// <summary>World coordinates on foot, vehicle-relative coordinates aboard. Sitting does not grant control.</summary>
public sealed record PersonState(
    uint Sequence,
    TrainId? TrainId,
    byte CarIndex,
    double Xcm,
    double Ycm,
    double Zcm,
    float YawDegrees,
    Pose Pose,
    AvatarAppearance? Appearance = null);

public sealed record Player(
    PlayerId Id,
    string Name,
    PersonState? Person = null,
    PeerId? PeerId = null,
    bool IsSpectator = false,
    string? FormationTag = null);

public enum LeaveReason : byte { Bye = 0, Timeout = 1, Kicked = 2, Reconnecting = 3 }

public enum ChatChannel : byte { Global = 0, Radio = 1, System = 2, Direct = 3 }

/// <summary>Position is a fraction along a track ribbon. Direction is the protocol's 0 or 1.</summary>
public readonly record struct RailPosition(Guid Ribbon, double Fraction, byte Direction);

/// <summary>WGS84 coordinates reported by the driving client, suitable for maps and dispatch views.</summary>
public readonly record struct GeoPosition(double Latitude, double Longitude);

[Flags]
public enum TrainMotionFlags : ushort
{
    None = 0,
    Horn = 1 << 0,
    Headlights = 1 << 1,
    DoorsOpen = 1 << 2,
    Emergency = 1 << 3,
    OnFoot = 1 << 4,
}

/// <summary>Generation changes even if the same player retakes the same train.</summary>
public readonly record struct DriverLease(TrainId TrainId, PlayerId PlayerId, long Generation);

public sealed record TrainMotion(
    uint Sequence,
    double DistanceM,
    double SpeedMps,
    RailPosition? Position = null,
    GeoPosition? Geo = null,
    uint ClientTimeMs = 0,
    TrainMotionFlags Flags = TrainMotionFlags.None,
    float Throttle = 0f,
    float Brake = 0f,
    sbyte Reverser = 0);

/// <summary>Profile-specific field index within one vehicle. Values are 0..10000 (or 0/1 flags). Absent means unknown.</summary>
public readonly record struct CabField(byte CarIndex, byte Profile, byte Index);

public sealed record CabState(uint Revision, ImmutableDictionary<CabField, ushort> Values);

/// <summary>Matches TSW EDoorState (0..2) plus protocol missing sentinel (255).</summary>
public enum DoorPosition : byte { Transitioning = 0, Open = 1, Closed = 2, Missing = 255 }

/// <summary>Matches TSW EDoorLockState (0..3) plus protocol missing sentinel (255).</summary>
public enum DoorLockState : byte { Unlocked = 0, Locked = 1, PendingLock = 2, Unknown = 3, Missing = 255 }

public readonly record struct DoorState(DoorPosition State, DoorPosition Target, DoorLockState Lock)
{
    public static DoorState Missing => new(DoorPosition.Missing, DoorPosition.Missing, DoorLockState.Missing);
    public static DoorState Secured => new(DoorPosition.Closed, DoorPosition.Closed, DoorLockState.Locked);

    public bool IsMissing => State == DoorPosition.Missing && Target == DoorPosition.Missing && Lock == DoorLockState.Missing;
    public bool IsSecured => State == DoorPosition.Closed && Target == DoorPosition.Closed && Lock == DoorLockState.Locked;
    public bool IsOpen => State == DoorPosition.Open || Target == DoorPosition.Open;
}

public sealed record DoorSnapshot(uint Sequence, byte Profile, ImmutableArray<DoorState> Doors);

public sealed record ExteriorLightState(uint Sequence, byte Profile, ImmutableArray<ushort> Values);

public readonly record struct CarDestination(byte DestinationId, bool Powered, bool Enabled);

public sealed record DestinationState(uint Sequence, byte Profile, ImmutableArray<CarDestination> Cars);

public enum PlatformSide : byte { Left = 0, Right = 1 }

public sealed record PlatformInfo(string Marker, string Station, string Number, double LengthM, RailPosition Centre);

public sealed record PlatformVisit(PlatformInfo Platform, PlatformSide Side, double RemainingM);

public sealed record PlatformAhead(PlatformInfo Platform, double DistanceM, PlatformSide Side);

public sealed record TrainStationState(
    RailPosition Point,
    PlatformVisit? Current,
    PlatformAhead? Ahead,
    bool StoppedAtPlatform);

public sealed record Train(
    TrainId Id,
    string Formation,
    RailPosition Spawn,
    DriverLease? Lease = null,
    TrainMotion? Motion = null,
    CabState? DriverCab = null,
    CabState? SharedCab = null,
    DoorSnapshot? PassengerDoors = null,
    DoorSnapshot? CabDoors = null,
    ExteriorLightState? ExteriorLights = null,
    DestinationState? Destinations = null,
    TrainStationState? Station = null)
{
    public PlayerId? Driver => Lease?.PlayerId;
}

public enum SwitchGate : byte { Unknown = 0, Hold = 1, Ready = 2 }

/// <summary>Matches wire protocol SwitchResult (0..8).</summary>
public enum SwitchGateReason : byte
{
    Wait = 0,
    Applied = 1,
    Blocked = 2,
    Unknown = 3,
    Stale = 4,
    Mismatch = 5,
    Missing = 6,
    Legacy = 7,
    Duplicate = 8,
}

public sealed record SwitchGateStatus(
    SwitchGate Gate,
    SwitchGateReason Reason,
    byte ConfirmedPeers,
    byte RequiredPeers,
    ushort LeaseMs = 0,
    Guid? IssueSwitchId = null);

public sealed record SwitchState(Guid Id, byte Position, uint Revision);

/// <summary>Canonical track signal identifier: ribbon GUID + signal property GUID.</summary>
public readonly record struct SignalId(Guid Ribbon, Guid Id);

public enum SignalOccupation : sbyte { Unknown = -1, Clear = 0, ClearCallOn = 1, Occupied = 2 }

public readonly record struct SignalKey(PlayerId Observer, Guid Ribbon, Guid Id)
{
    public SignalKey(PlayerId observer, Guid id) : this(observer, Guid.Empty, id) { }
    public SignalId Signal => new(Ribbon, Id);
}

public sealed record SignalState(
    SignalKey Key,
    string Aspect,
    uint Sequence,
    long ExpiresAtTick,
    short RouteIndex = -1,
    SignalOccupation Occupation = SignalOccupation.Unknown,
    short AxleCount = -1);

/// <summary>Reserved world time model for upcoming time-of-day sync.</summary>
public sealed record WorldTime(int DayOfYear, double TimeOfDaySeconds, float TimeScale = 1f);

/// <summary>Reserved weather model matching TSW7 weather parameters.</summary>
public sealed record WeatherState(
    float Clouds = 0f,
    float Precipitation = 0f,
    float Fog = 0f,
    float Wetness = 0f,
    float Snow = 0f,
    float WindStrength = 0f,
    float WindDirection = 0f,
    float TemperatureC = 15f,
    string? Preset = null);

public sealed record WorldEnvironment(WorldTime Time, WeatherState Weather);
