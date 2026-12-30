namespace TswMp.Api;

/// <summary>Visual cab controls for WPH BR 422 (profile 2).</summary>
public enum Br422VisualControl : byte
{
    Blind = 0,
    CabDoorBlind = 1,
    CabWindowBlind = 2,
    CabLight = 3,
    CabSpotLight = 4,
    CabSpotLightDimmer = 5,
    GaugeLightsDimmer = 6,
    PassengerLights = 7,
    Window_L = 8,
    Window_R = 9,
    Wiper = 10,
    /// <summary>Actual lamp boolean state (bCabLight, 0 or 1), needed for spring-return switches.</summary>
    CabLightState = 11,
}

/// <summary>Passenger door slot per BR 422 car, in the order of the wire protocol.</summary>
public enum Br422DoorSlot : byte
{
    FL = 0,
    ML = 1,
    BL = 2,
    FR = 3,
    MR = 4,
    BR = 5,
}

/// <summary>Cab door slot per BR 422 driving cab (car 0 and car 3).</summary>
public enum Br422CabDoorSlot : byte
{
    Saloon = 0,
    Left = 1,
    Right = 2,
}

public static class Br422
{
    public const string Formation = "br422";
    public const string ModelClass = "RVM_WPH_DB_BR422_Cab_Base_C";
    public const byte CarCount = 4;
    public const byte VisualProfile = 2;
    public const byte PassengerDoorProfile = 1;
    public const byte CabDoorProfile = 1;
    public const byte ExteriorLightProfile = 1;
    public const byte DestinationProfile = 1;

    public const int PassengerDoorCount = 24;
    public const int CabDoorCount = 6;
    public const int ExteriorLightCount = 2;
    public const int VisualInputCount = 22;
    public const int VisualSlotCount = 24;
    public const byte MaxDestinationId = 31;

    public static ITrainProfile TrainProfile { get; } = new Br422TrainProfile();

    public static CabField Field(byte carIndex, Br422VisualControl control)
    {
        if (carIndex is not (0 or 3)) throw new ArgumentOutOfRangeException(nameof(carIndex), "BR 422 cabs are car 0 and car 3.");
        if (!Enum.IsDefined(control)) throw new ArgumentOutOfRangeException(nameof(control));
        return new CabField(carIndex, VisualProfile, (byte)control);
    }

    public static bool SupportsCabField(CabField field, bool shared) =>
        !shared && field.Profile == VisualProfile && field.CarIndex is 0 or 3 &&
        field.Index <= (byte)Br422VisualControl.CabLightState;

    public static bool IsValidCabValue(CabField field, ushort value) =>
        field.Index == (byte)Br422VisualControl.CabLightState ? value <= 1 : value <= 10000;

    public static double? ReadVisual(this CabState? snapshot, byte carIndex, Br422VisualControl control)
    {
        if (control == Br422VisualControl.CabLightState)
            throw new ArgumentException("Use IsCabLightOn for CabLightState.", nameof(control));
        return snapshot != null && snapshot.Values.TryGetValue(Field(carIndex, control), out var raw)
            ? raw / 10000.0
            : null;
    }

    public static bool? IsCabLightOn(this CabState? snapshot, byte carIndex) =>
        snapshot != null && snapshot.Values.TryGetValue(Field(carIndex, Br422VisualControl.CabLightState), out var raw)
            ? raw != 0
            : null;

    public static DoorState? ReadPassengerDoor(this DoorSnapshot? snapshot, byte carIndex, Br422DoorSlot slot)
    {
        if (carIndex >= CarCount || !Enum.IsDefined(slot)) return null;
        int idx = carIndex * 6 + (int)slot;
        return snapshot != null && idx < snapshot.Doors.Length ? snapshot.Doors[idx] : null;
    }

    public static DoorState? ReadCabDoor(this DoorSnapshot? snapshot, byte carIndex, Br422CabDoorSlot slot)
    {
        if (carIndex is not (0 or 3) || !Enum.IsDefined(slot)) return null;
        int idx = (carIndex == 0 ? 0 : 3) + (int)slot;
        return snapshot != null && idx < snapshot.Doors.Length ? snapshot.Doors[idx] : null;
    }

    public static double? ReadHeadlights(this ExteriorLightState? lights, byte carIndex)
    {
        if (carIndex is not (0 or 3)) return null;
        int idx = carIndex == 0 ? 0 : 1;
        return lights != null && idx < lights.Values.Length ? lights.Values[idx] / 10000.0 : null;
    }

    public static CarDestination? ReadDestination(this DestinationState? destinations, byte carIndex) =>
        destinations != null && carIndex < destinations.Cars.Length ? destinations.Cars[carIndex] : null;

    private sealed class Br422TrainProfile : ITrainProfile
    {
        public string Formation => Br422.Formation;
        public string ModelClass => Br422.ModelClass;
        public byte CarCount => Br422.CarCount;

        public TrainCapabilities Capabilities =>
            TrainCapabilities.DriverCab | TrainCapabilities.PassengerDoors |
            TrainCapabilities.CabDoors | TrainCapabilities.ExteriorLights | TrainCapabilities.Destinations;

        public bool SupportsCabField(CabField field, bool shared) => Br422.SupportsCabField(field, shared);
        public bool IsValidCabValue(CabField field, ushort value) => Br422.IsValidCabValue(field, value);
        public bool SupportsPassengerDoors(byte profile, int doorCount) => profile == PassengerDoorProfile && doorCount == PassengerDoorCount;
        public bool SupportsCabDoors(byte profile, int doorCount) => profile == CabDoorProfile && doorCount == CabDoorCount;
        public bool SupportsExteriorLights(byte profile, int count) => profile == ExteriorLightProfile && count == ExteriorLightCount;
        public bool SupportsDestinations(byte profile, int carCount) => profile == DestinationProfile && carCount == CarCount;
    }
}
