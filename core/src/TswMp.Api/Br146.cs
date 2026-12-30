namespace TswMp.Api;

/// <summary>Profile 1 indices match the field order of the wire protocol. F/B are the vehicle ends.</summary>
public enum Br146Control : byte
{
    CabDoor_FL = 0,
    CabDoor_FR = 1,
    CabDoor_BL = 2,
    CabDoor_BR = 3,
    Window_FL = 4,
    Window_FR = 5,
    Window_BL = 6,
    Window_BR = 7,
    Blind_FL = 8,
    Blind_FR = 9,
    Blind_BL = 10,
    Blind_BR = 11,
    HeadlightBrightness_F = 12,
    HeadlightBrightness_B = 13,
    SignalLights_F = 14,
    SignalLights_B = 15,
    HighBeamLight_F = 16,
    HighBeamLight_B = 17,
    CabLights_F = 18,
    CabLights_B = 19,
    InstrumentLights_F = 20,
    InstrumentLights_B = 21,
    ConsoleLights_F = 22,
    ConsoleLights_B = 23,
    ConsoleLightsDimmer_F = 24,
    ConsoleLightsDimmer_B = 25,
    PassengerLights_F = 26,
    PassengerLights_B = 27,
    WiperSwitch_F = 28,
    WiperSwitch_B = 29,
    Reverser_F = 30,
    Reverser_B = 31,
    Throttle_F = 32,
    Throttle_B = 33,
    TrainBrake_F = 34,
    TrainBrake_B = 35,
    DynamicBrake_F = 36,
    DynamicBrake_B = 37,
    DirectBrake_F = 38,
    DirectBrake_B = 39,
    AFB_Speed_F = 40,
    AFB_Speed_B = 41,
}

public static class Br146
{
    public const string Formation = "br146";
    public const string ModelClass = "RVM_TTC_BR146_C";
    public const byte Profile = 1;
    public const int ControlCount = 42;
    public const int SharedControlCount = 30;

    public static ITrainProfile TrainProfile { get; } = new Br146TrainProfile();

    public static CabField Field(this Br146Control control)
    {
        if (!Enum.IsDefined(control)) throw new ArgumentOutOfRangeException(nameof(control));
        return new CabField(0, Profile, (byte)control);
    }

    public static bool Supports(CabField field, bool shared) =>
        field.CarIndex == 0 && field.Profile == Profile && field.Index <= (byte)Br146Control.AFB_Speed_B &&
        (!shared || field.Index < (byte)Br146Control.Reverser_F);

    /// <summary>Read one snapshot. Missing values are unknown, never assumed to be zero.</summary>
    public static double? Read(this CabState? snapshot, Br146Control control) =>
        snapshot != null && snapshot.Values.TryGetValue(control.Field(), out var raw) ? raw / 10000.0 : null;

    private sealed class Br146TrainProfile : ITrainProfile
    {
        public string Formation => Br146.Formation;
        public string ModelClass => Br146.ModelClass;
        public byte CarCount => 1;
        public TrainCapabilities Capabilities => TrainCapabilities.DriverCab | TrainCapabilities.SharedCab;
        public bool SupportsCabField(CabField field, bool shared) => Supports(field, shared);
    }
}
