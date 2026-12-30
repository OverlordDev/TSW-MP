namespace TswMp.Api;

/// <summary>Intent only. The host must validate and authorize each request independently.</summary>
public abstract record WorldRequest;

public sealed record SpawnTrain(string Formation, RailPosition Position) : WorldRequest;
public sealed record RemoveTrain(TrainId TrainId) : WorldRequest;
public sealed record SetSwitch(Guid Id, byte Position, uint ExpectedRevision) : WorldRequest;
public sealed record SetSignal(Guid Id, string Aspect, Guid Ribbon = default) : WorldRequest
{
    public SignalId Signal => new(Ribbon, Id);
}

public enum DoorSide : byte { Left = 0, Right = 1 }

public sealed record SetPassengerDoors(
    TrainId TrainId,
    byte CarIndex,
    DoorSide Side,
    bool Open,
    bool? Lock = null,
    bool AllCars = false) : WorldRequest;

public sealed record SetCabControl(TrainId TrainId, CabField Field, ushort Value) : WorldRequest;

/// <summary>Reserved requests for BR 422 equipment, environment, horn, interlocking and moderation.</summary>
public sealed record SetDestination(
    TrainId TrainId,
    byte? CarIndex,
    byte DestinationId,
    bool Powered = true,
    bool Enabled = true) : WorldRequest;

public sealed record SetExteriorLights(TrainId TrainId, byte CarIndex, ushort Value) : WorldRequest;

public sealed record SetCabDoor(
    TrainId TrainId,
    byte CarIndex,
    byte Slot,
    bool Open,
    bool? Lock = null) : WorldRequest;

public sealed record SetEnvironment(WorldTime? Time = null, WeatherState? Weather = null) : WorldRequest;

public sealed record SetRouteReservation(SignalId EntrySignal, short RouteIndex, TrainId? ReservedFor) : WorldRequest;

public sealed record TriggerHorn(TrainId TrainId, byte CarIndex = 0, ushort DurationMs = 500) : WorldRequest;

public sealed record KickPlayer(PlayerId PlayerId, string Reason) : WorldRequest;
