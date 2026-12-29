namespace TswMp.Api;

public interface IServerEvent { }
public sealed record ServerStarted : IServerEvent;
public sealed record ServerTick(long Number) : IServerEvent;
public sealed record ServerStopping : IServerEvent;
public sealed record PlayerJoined(Player Player) : IServerEvent;
public sealed record PlayerLeft(Player Player) : IServerEvent;
public sealed record PersonUpdated(Player Player, PersonState State) : IServerEvent;
public sealed record ChatReceived(Player Sender, string Text) : IServerEvent;

public sealed record TrainSpawned(Train Train) : IServerEvent;
public sealed record TrainRemoved(TrainId TrainId) : IServerEvent;
public sealed record DriverChanged(TrainId TrainId, DriverLease? Previous, DriverLease? Current) : IServerEvent;
public sealed record TrainMoved(Train Train, TrainMotion Motion) : IServerEvent;
public sealed record MotionExpired(TrainId TrainId) : IServerEvent;
public sealed record CabUpdated(Train Train, CabState State, bool Shared) : IServerEvent;
public sealed record SwitchUpdated(SwitchState State) : IServerEvent;
public sealed record GateChanged(SwitchGate Gate) : IServerEvent;
public sealed record SignalObserved(SignalState Signal) : IServerEvent;
public sealed record SignalExpired(SignalKey Key) : IServerEvent;
public sealed record RequestCompleted(long RequestId, string Module, WorldRequest Request,
    bool Accepted, string Reason) : IServerEvent;
