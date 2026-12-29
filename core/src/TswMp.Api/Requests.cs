namespace TswMp.Api;

/// <summary>Intent only. The host must validate and authorize each request independently.</summary>
public abstract record WorldRequest;
public sealed record SpawnTrain(string Formation, RailPosition Position) : WorldRequest;
public sealed record RemoveTrain(TrainId TrainId) : WorldRequest;
public sealed record SetSwitch(Guid Id, byte Position, uint ExpectedRevision) : WorldRequest;
public sealed record SetSignal(Guid Id, string Aspect) : WorldRequest;
public enum DoorSide { Left, Right }
public sealed record SetPassengerDoors(TrainId TrainId, byte CarIndex, DoorSide Side, bool Open) : WorldRequest;
public sealed record SetCabControl(TrainId TrainId, CabField Field, ushort Value) : WorldRequest;
