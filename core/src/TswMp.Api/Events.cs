namespace TswMp.Api;

public interface IServerEvent { }

public sealed record ServerStarted : IServerEvent;
public sealed record ServerTick(long Number) : IServerEvent;
public sealed record ServerStopping : IServerEvent;

public sealed record PlayerJoined(Player Player) : IServerEvent;
public sealed record PlayerLeft(Player Player, LeaveReason Reason = LeaveReason.Bye) : IServerEvent;
public sealed record PlayerPermissionsChanged(Player Player, IReadOnlySet<string> Permissions) : IServerEvent;
public sealed record PersonUpdated(Player Player, PersonState State) : IServerEvent;
public sealed record ChatReceived(Player Sender, string Text, ChatChannel Channel = ChatChannel.Global) : IServerEvent;
public sealed record CommandInvoked(Player Sender, string Command, string Arguments, bool Executed) : IServerEvent;

public sealed record TrainSpawned(Train Train) : IServerEvent;
public sealed record TrainRelocated(Train Train, RailPosition PreviousSpawn, RailPosition CurrentSpawn) : IServerEvent;
public sealed record TrainRemoved(TrainId TrainId) : IServerEvent;
public sealed record DriverChanged(TrainId TrainId, DriverLease? Previous, DriverLease? Current) : IServerEvent;
public sealed record TrainMoved(Train Train, TrainMotion Motion) : IServerEvent;
public sealed record MotionExpired(TrainId TrainId) : IServerEvent;

public sealed record CabUpdated(Train Train, CabState State, bool Shared) : IServerEvent;
public sealed record PassengerDoorsUpdated(Train Train, DoorSnapshot Doors) : IServerEvent;
public sealed record CabDoorsUpdated(Train Train, DoorSnapshot Doors) : IServerEvent;
public sealed record ExteriorLightsUpdated(Train Train, ExteriorLightState Lights) : IServerEvent;
public sealed record DestinationsUpdated(Train Train, DestinationState Destinations) : IServerEvent;

public sealed record TrainArrivedAtPlatform(Train Train, PlatformInfo Platform, PlatformSide Side) : IServerEvent;
public sealed record TrainDepartedPlatform(Train Train, PlatformInfo Platform) : IServerEvent;

public sealed record SwitchUpdated(SwitchState State) : IServerEvent;
public sealed record GateChanged(SwitchGate Gate) : IServerEvent;
public sealed record GateStatusChanged(SwitchGateStatus Status) : IServerEvent;

public sealed record SignalObserved(SignalState Signal) : IServerEvent;
public sealed record SignalExpired(SignalKey Key) : IServerEvent;
public sealed record SignalViolationDetected(
    Train Train,
    SignalId Signal,
    string SignalName,
    double SpeedMps,
    double OvershootM,
    string Reason) : IServerEvent;

public sealed record EnvironmentChanged(WorldEnvironment Environment) : IServerEvent;

public sealed record RequestCompleted(
    long RequestId,
    string Module,
    WorldRequest Request,
    bool Accepted,
    string Reason) : IServerEvent;
