namespace TswMp.Api;

[Flags]
public enum TrainCapabilities : uint
{
    None = 0,
    DriverCab = 1 << 0,
    SharedCab = 1 << 1,
    PassengerDoors = 1 << 2,
    CabDoors = 1 << 3,
    ExteriorLights = 1 << 4,
    Destinations = 1 << 5,
}

/// <summary>Describes telemetry profiles and validation bounds for one train formation.</summary>
public interface ITrainProfile
{
    string Formation { get; }
    string ModelClass { get; }
    byte CarCount { get; }
    TrainCapabilities Capabilities { get; }

    bool SupportsCabField(CabField field, bool shared) => false;
    bool IsValidCabValue(CabField field, ushort value) => value <= 10000;
    bool SupportsPassengerDoors(byte profile, int doorCount) => false;
    bool SupportsCabDoors(byte profile, int doorCount) => false;
    bool SupportsExteriorLights(byte profile, int count) => false;
    bool SupportsDestinations(byte profile, int carCount) => false;
}

/// <summary>Minimal profile for formations without detailed cab/door bindings yet (e.g. freight consists).</summary>
public sealed class BasicTrainProfile(string formation, string modelClass, byte carCount) : ITrainProfile
{
    public string Formation { get; } = formation;
    public string ModelClass { get; } = modelClass;
    public byte CarCount { get; } = carCount;
    public TrainCapabilities Capabilities => TrainCapabilities.None;
}
