using System.Text.RegularExpressions;
using TswMp.Api;

namespace TswMp.Protocol;

public static class ProtocolConstants
{
    public static ReadOnlySpan<byte> Magic => "TSW7"u8;
    public const byte Version = 2;
    public const int MaxPacket = 1200;
    public const int MaxStr = 64;
    public const int HeaderSize = 8;
    public const int AuthSize = 8;
    public const int StateSize = 71;
    public const int TrainFixedSize = 29; // <I16sdB
    public const int SwitchRowSize = 21;  // <16sBI
    public const int SwitchPartHeaderSize = 12; // <QHH
    public const int MaxSwitches = 2048;
    public const int SwitchBatch = (MaxPacket - HeaderSize - MaxStr - 1 - 8) / SwitchRowSize;
    public const int SwitchesPerPart = (MaxPacket - HeaderSize - SwitchPartHeaderSize) / SwitchRowSize;
    public const int MaxSwitchParts = (MaxSwitches + SwitchesPerPart - 1) / SwitchesPerPart;
    public const int WatchHeaderSize = 73; // <QQQB16s16s16s
    public const int WatchBatch = (MaxPacket - HeaderSize - MaxStr - 1 - WatchHeaderSize) / SwitchRowSize;
    public const int StatusSize = 37; // <QQBBBH16s
    public const int AlignRowSize = 17; // <16sB
    public const int MaxAlign = 3;
    public const double SwitchTtlSeconds = 4.0;
    public const double LiveTtlSeconds = 0.65;
    public const double FixTtlSeconds = 3.0;
    public const double SignalTtlSeconds = 3.0;
    public const int SignalLimit = 16;
    public const int SignalRowSize = 69; // <16s16shbh32s
    public const int SignalSourceSize = 10; // <IIH
    public const int SignalHeaderSize = 5; // <IB
    public const int ChatAskSize = 20; // <QQI
    public const int ChatPageSize = 28; // <QIBBBQIB
    public const int ChatLimit = 180;
    public const int ChatMaxBytes = ChatLimit * 4;
    public const string GoneFormation = "gone";
    public const string ClearFormation = "clear";
    public const ushort CabMissing = 65535;
    public const byte DoorMissing = 255;

    public static readonly byte[] EmptyDigest = new byte[16];
}

public enum PType : byte
{
    Hello = 1,
    Welcome = 2,
    State = 3,
    Snapshot = 4,
    Ping = 5,
    Pong = 6,
    Bye = 7,
    Error = 8,
    PlayerInfo = 9,
    TrainPut = 10,
    TrainList = 11,
    Trains = 12,
    SwitchPut = 13,
    SwitchList = 14,
    Switches = 15,
    SignalReport = 16,
    Signals = 17,
    SwitchWatch = 18,
    SwitchStatus = 19,
    SwitchGate = 20,
    SwitchVerdict = 21,
    RailFix = 22,
    LiveQuery = 23,
    LiveReply = 24,
    ChatSync = 25,
    ChatPage = 26,
    SwitchCompare = 27,
    SwitchPlan = 28,
    CabReport = 29,
    CabState = 30,
    CabTouch = 31,
    CabShared = 32,
    Person = 33,
    PersonAt = 34,
    PassengerReport = 35,
    PassengerState = 36,
    Roster = 37,
    LightReport = 38,
    LightState = 39,
    DestinationReport = 40,
    DestinationState = 41,
    CabDoorReport = 42,
    CabDoorState = 43,
    CabVisualReport = 44,
    CabVisualState = 45,
    SignalDirective = 46,
}

public enum ErrCode : byte
{
    BadPacket = 1,
    BadVersion = 2,
    SessionFull = 3,
    RouteMismatch = 4,
    NotJoined = 5,
    RateLimited = 6,
    BadName = 7,
    SwitchHold = 8,
    AuthorityHold = 9,
}

public enum LiveStatus : byte
{
    Parked = 0,
    Moving = 1,
    Wait = 2,
    Conflict = 3,
    Missing = 4,
    Hold = 5,
}

public enum ChatEventKind : byte
{
    None = 0,
    Text = 1,
    Join = 2,
    Leave = 3,
}

public readonly record struct WirePacket(PType Type, byte Version, uint? PlayerId, uint Token, ReadOnlyMemory<byte> Payload);

public sealed record HelloPacket(string Name, string Session, string Route, string Formation,
    string Password = "", ulong? SwitchPeer = null);

public sealed record TrainStatePacket(
    uint Seq,
    uint TimeMs,
    double Pos0,
    double Pos1,
    double Pos2,
    float Pitch,
    float Yaw,
    float Roll,
    float VelX,
    float VelY,
    float VelZ,
    float Speed,
    float Throttle,
    float Brake,
    sbyte Reverser,
    TrainMotionFlags Flags);

public sealed record WireTrain(uint Net, string Formation, Guid Ribbon, double Pos, byte Direction)
{
    private static readonly Regex FormationRegex =
        new(@"\A(?:[A-Za-z0-9_]{1,32}|/[A-Za-z0-9_/.\-]{1,63})\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public bool IsValid() =>
        FormationRegex.IsMatch(Formation) &&
        double.IsFinite(Pos) && Pos is >= 0.0 and <= 1.0 &&
        Direction <= 1;

    public RailPosition ToRailPosition() => new(Ribbon, Pos, Direction);
}

public readonly record struct WireSwitchEntry(byte Position, uint Revision);

public sealed record WireSwitchStatus(
    SwitchGateReason Result,
    byte Confirmed,
    byte Required,
    ushort LeaseMs = 0,
    byte[]? Issue = null)
{
    public byte[] IssueBytes => Issue is { Length: 16 } ? Issue : ProtocolConstants.EmptyDigest;

    public bool Ready =>
        Result == SwitchGateReason.Applied && Confirmed == Required && Required > 0 && LeaseMs > 0;

    public SwitchGateStatus ToApiStatus()
    {
        var gate = Ready ? SwitchGate.Ready : SwitchGate.Hold;
        Guid? issueId = null;
        if (Issue is { Length: 16 } && !Issue.AsSpan().SequenceEqual(ProtocolConstants.EmptyDigest))
            issueId = GuidWire.Read(Issue);
        return new SwitchGateStatus(gate, Result, Confirmed, Required, LeaseMs, issueId);
    }
}

public sealed record SwitchWatchPacket(
    string Room,
    ulong Node,
    ulong Query,
    ulong Challenge,
    SwitchGateReason Result,
    byte[] Proof,
    byte[] Layout,
    byte[] Issue,
    Dictionary<Guid, WireSwitchEntry> Changes);

public sealed record SwitchComparePacket(SwitchWatchPacket Watch, bool Joining, byte[] States);

public sealed record RailFixPacket(WireTrain Train, uint Seq, double Distance);

public sealed record LiveTrainPacket(uint Net, uint Driver, uint Seq, LiveStatus Status, RailFixPacket? Fix = null);

public sealed record WireSignal(Guid Ribbon, Guid Guid, string Aspect, short Route, sbyte Occupation, short Count)
{
    private static readonly Regex AspectRegex =
        new(@"\A[A-Za-z0-9_]{1,32}\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public SignalId Key => new(Ribbon, Guid);

    public bool IsValid() =>
        Ribbon != Guid.Empty && Guid != Guid.Empty &&
        AspectRegex.IsMatch(Aspect) &&
        Route >= -1 &&
        ((Occupation == -1 && Count == -1) ||
         (Route >= 0 && Occupation is >= 0 and <= 2 && Count >= 0));
}

public sealed record WirePerson(
    uint Seq,
    uint Net,
    byte Car,
    double X,
    double Y,
    double Z,
    float Yaw,
    Pose Pose,
    Gender Gender,
    string Head,
    string Hair,
    string Name = "")
{
    private static readonly Regex PartRegex =
        new(@"\A[A-Za-z0-9_]{0,48}\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public bool IsValid()
    {
        double limit = Net != 0 ? 1e4 : 1e9;
        return (Net != 0 ? Car < 64 : Car == 0) &&
            double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z) &&
            Math.Abs(X) <= limit && Math.Abs(Y) <= limit && Math.Abs(Z) <= limit &&
            float.IsFinite(Yaw) && Math.Abs(Yaw) <= 720f &&
            Enum.IsDefined(Pose) && Enum.IsDefined(Gender) &&
            PartRegex.IsMatch(Head) && PartRegex.IsMatch(Hair);
    }

    public PersonState ToApiState() => new(
        Seq,
        Net == 0 ? null : new TrainId(Net),
        Car,
        X, Y, Z,
        Yaw,
        Pose,
        new AvatarAppearance(Gender, Head, Hair));
}

public sealed record ChatAskPacket(ulong Query, ulong Cursor, uint Number, string Text);

public sealed record ChatPagePacket(
    ulong Query,
    uint Number,
    bool Limited,
    byte Online,
    byte Capacity,
    ulong EventId,
    uint Sender,
    ChatEventKind Kind,
    string Name = "",
    string Text = "");

public sealed record CabTouchPacket(uint Net, uint Number, Dictionary<byte, ushort> Changes);

/// <summary>Authoritative server signal aspect pushed to clients (clients never compute aspects).</summary>
public enum ServerSignalAspect : byte
{
    Hp0 = 0,
    Hp1 = 1,
    Hp2 = 2,
    Vr0 = 3,
    Vr1 = 4,
    Vr2 = 5,
    Sh1 = 6,
}

public static class ServerSignalAspectExtensions
{
    public static string ToUeAspectClass(this ServerSignalAspect aspect) => aspect switch
    {
        ServerSignalAspect.Hp0 => "Asp_Hp0_C",
        ServerSignalAspect.Hp1 => "Asp_Hp1_C",
        ServerSignalAspect.Hp2 => "Asp_Hp2_C",
        ServerSignalAspect.Vr0 => "Asp_Vr0_C",
        ServerSignalAspect.Vr1 => "Asp_Vr1_C",
        ServerSignalAspect.Vr2 => "Asp_Vr2_C",
        ServerSignalAspect.Sh1 => "Asp_Sh1_C",
        _ => "Asp_Hp0_C",
    };

    public static bool IsStop(this ServerSignalAspect aspect) => aspect == ServerSignalAspect.Hp0;
}

public readonly record struct SignalDirectiveEntry(SignalId Signal, ServerSignalAspect Aspect);

public sealed record SignalDirectivePacket(uint Revision, SignalDirectiveEntry[] Signals);
