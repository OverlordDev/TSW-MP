using System.Collections.Immutable;
using SpeedWatch;
using TswMp.Api;
using TswMp.Core;

Console.OutputEncoding = System.Text.Encoding.UTF8;
var a = new PlayerId(1);
var b = new PlayerId(2);
var id = new TrainId(2466758457u);
var track = new RailPosition(Guid.NewGuid(), .5, 0);
var junction = Guid.NewGuid();
var lamp = new SignalKey(a, Guid.NewGuid());
int passed = 0, failed = 0;

Run("Lifecycle and synchronous callbacks", () =>
{
    var log = new List<string>();
    var room = new ServerRoom(new RoomInfo("demo", "Osten"));
    room.AddModule(new Module("hooks", m =>
    {
        m.On<ServerStarted>((_, _) => log.Add("start"));
        m.On<ServerTick>((s, t) => log.Add($"tick{s.Tick}/{t.Number}"));
        m.On<ServerStopping>((_, _) => log.Add("stop"));
    }));
    Throws(() => room.Advance());
    room.Start();
    Throws(() => room.AddModule(new SpeedWatchModule()));
    room.Advance();
    room.Stop();
    Throws(() => room.Join(a, "A"));
    Check(string.Join(",", log) == "start,tick1/1,stop");
});

Run("Registration is atomic on command collision", () =>
{
    var room = new ServerRoom(new RoomInfo("test", "Osten")).AddModule(new SpeedWatchModule());
    Throws(() => room.AddModule(new Module("other", m =>
    {
        m.Command("ghost", (_, _) => { });
        m.On<PlayerJoined>((s, _) => s.Broadcast("ghost"));
        m.Command("SPEED", (_, _) => { });
    })));
    room.AddModule(new Module("other", _ => { }));
    room.Start();
    Check(room.Join(a, "A") && room.Execute(a, "/ghost") == CommandResult.UnknownCommand);
    Check(room.DrainOutput().Length == 0);
});

Run("Permissions, command arguments and chat are separate", () =>
{
    var room = Create(new SpeedWatchModule());
    Check(room.Execute(a, "/limit 50") == CommandResult.Denied);
    Check(room.Execute(b, "/LIMIT   90") == CommandResult.Executed);
    Check(room.DrainOutput().Single() is Message { Recipient: null } m && m.Text.Contains("90"));
    Check(room.Execute(b, "/limit -5") == CommandResult.Executed);
    Check(room.DrainOutput().Single() is Message error && error.Recipient == b);
    Check(room.Execute(a, "/speed") == CommandResult.Executed);
    Check(room.DrainOutput().Single() is Message unknown && unknown.Text.Contains("Нет данных"));
    Check(room.ReceiveChat(a, "/limit 70") && room.DrainOutput().Length == 0);
    Check(room.Leave(b) && room.Join(b, "guest") && room.Execute(b, "/limit 20") == CommandResult.Denied);
});

Run("Independent rooms and reverse speed, threshold hysteresis", () =>
{
    var one = Create(new SpeedWatchModule());
    var two = Create(new SpeedWatchModule());
    var first = Drive(one);
    var second = Drive(two);
    one.Execute(b, "/limit 100");
    one.DrainOutput();
    Check(one.ReportMotion(first, new(1, -30, -30)) && two.ReportMotion(second, new(1, -30, -30)));
    Check(one.DrainOutput().Single() is Message warning && warning.Recipient == a && warning.Text.Contains("108"));
    Check(two.DrainOutput().Length == 0);
    one.ReportMotion(first, new(2, -31, -27.5));
    one.ReportMotion(first, new(3, -32, -30));
    Check(one.DrainOutput().Length == 0);
    one.ReportMotion(first, new(4, -33, -26));
    one.ReportMotion(first, new(5, -34, -30));
    Check(one.DrainOutput().Single() is Message);
    Check(!two.ReportMotion(first, new(6, 0, 0)));
});

Run("Driver handover, disconnect and stale lease", () =>
{
    var room = Create();
    var lease = Drive(room);
    Check(room.RegisterTrain(new TrainId(7), "br422", track));
    Check(room.ClaimDriver(a, new TrainId(7)) == null && room.ClaimDriver(b, id) == null);
    Check(room.ReportMotion(lease, new(10, 100, 10)) && !room.UnregisterTrain(id));
    Check(room.Leave(a) && room.Trains[id].Motion == null && room.Trains[id].Driver == null);
    Check(room.Join(a, "Again"));
    var next = room.ClaimDriver(a, id)!.Value;
    Check(next != lease && !room.ReleaseDriver(lease) && !room.ReportMotion(lease, new(11, 110, 10)));
    Check(room.ReportMotion(next, new(0, 0, 0)));
});

Run("Motion range, old frames, wrap and half-range", () =>
{
    var room = Create();
    var lease = Drive(room);
    Check(room.ReportMotion(lease, new(uint.MaxValue, 0, 0)));
    Check(room.ReportMotion(lease, new(0, 1, -12)));
    Check(!room.ReportMotion(lease, new(0, 2, 1)) && !room.ReportMotion(lease, new(uint.MaxValue, 3, 1)));
    Check(!room.ReportMotion(lease, new(0x80000000, 1, 1)));
    Check(!room.ReportMotion(lease, new(1, double.NaN, 10)));
    Check(!room.ReportMotion(lease, new(1, 0, double.NaN)));
    Check(!room.ReportMotion(lease, new(1, 0, 121)));
    Check(!room.ReportMotion(lease, new(1, 0, 12, track with { Fraction = double.NaN })));
    Check(room.Trains[id].Motion?.DistanceM == 1);
});

Run("Missing motion stops live readings without forgetting sequences", () =>
{
    var room = Create(new SpeedWatchModule());
    var lease = Drive(room);
    var cab = new CabState(10, ImmutableDictionary<CabField, ushort>.Empty.Add(new(0, 1, 31), 5000));
    Check(room.ReportMotion(lease, new(10, 90, 25)) && room.ReportDriverCab(lease, cab));
    for (int i = 0; i < 12; i++) room.Advance();
    Check(room.Trains[id].Motion != null);
    room.Advance();
    Check(room.Trains[id] is { Motion: null, DriverCab: null, Lease: not null });
    Check(room.Execute(a, "/speed") == CommandResult.Executed);
    Check(room.DrainOutput().Single() is Message m && m.Text.Contains("Нет данных"));
    Check(!room.ReportMotion(lease, new(9, 88, 24)) && !room.ReportDriverCab(lease, cab));
    Check(room.ReportMotion(lease, new(11, 92, 25)) && !room.ReportDriverCab(lease, cab));
    Check(room.ReportDriverCab(lease, cab with { Revision = 11 }));
});

Run("Driver and shared cab stay independent", () =>
{
    var room = Create();
    var lease = Drive(room);
    CabState Cab(uint rev, byte index, ushort value) =>
        new(rev, ImmutableDictionary<CabField, ushort>.Empty.Add(new(0, 1, index), value));
    Check(room.ObserveSharedCab(id, Cab(1, 29, 10000)));
    Check(!room.ObserveSharedCab(id, Cab(1, 29, 5000)) && !room.ObserveSharedCab(id, Cab(2, 30, 0)));
    Check(!room.ReportDriverCab(lease, Cab(20, 41, 22)));
    Check(room.ReportMotion(lease, new(20, 0, 0)));
    Check(!room.ReportDriverCab(lease, Cab(9, 30, 0)) && !room.ReportDriverCab(lease, Cab(21, 30, 0)));
    Check(!room.ReportDriverCab(lease, Cab(20, 42, 0)) && !room.ReportDriverCab(lease, Cab(20, 30, 65535)));
    Check(room.ReportDriverCab(lease, Cab(20, 41, 5000)) && room.ReleaseDriver(lease));
    Check(room.Trains[id].DriverCab == null && room.Trains[id].SharedCab?.Revision == 1);
    Check(!room.ReportDriverCab(lease, Cab(20, 41, 5000)));
});

Run("BR146 named controls and unknown values", () =>
{
    var controls = Enum.GetValues<Br146Control>();
    Check(controls.Length == 42 && controls.Count(c => Br146.Supports(c.Field(), shared: true)) == 30);
    var state = new CabState(9, ImmutableDictionary<CabField, ushort>.Empty.Add(new(0, 1, 15), 454));
    Check(state.Read(Br146Control.SignalLights_B) == 0.0454);
    Check(state.Read(Br146Control.CabDoor_FL) == null);
    Check(!Br146.Supports(Br146Control.Reverser_F.Field(), shared: true));
});

Run("A seated passenger is not the driver", () =>
{
    var room = Create();
    var person = new PersonState(1, id, 1, 20, 30, 40, 0, Pose.Sitting);
    Check(!room.ReportPerson(a, person));
    Check(room.RegisterTrain(id, "br422", track) && room.ReportPerson(a, person));
    Check(room.Trains[id].Driver == null && !room.UnregisterTrain(id));
    Check(!room.ReportPerson(a, person with { Sequence = 2, Xcm = double.PositiveInfinity }));
    Check(room.ReportPerson(a, person with { Sequence = 2, TrainId = null, CarIndex = 0 }));
    Check(room.UnregisterTrain(id));
});

Run("Signal reports expire independently and clear on leave", () =>
{
    var room = Create();
    var other = lamp with { Observer = b };
    Check(!room.ObserveSignal(lamp, "Clear", 1, 60));
    Check(room.ObserveSignal(lamp, "Stop", 10, 59) && room.ObserveSignal(other, "Clear", 1));
    Check(!room.ObserveSignal(lamp, "Clear", 9));
    room.Advance();
    Check(!room.Signals.ContainsKey(lamp) && room.Signals[other].Aspect == "Clear");
    Check(room.Leave(b) && room.Signals.Count == 0);
});

Run("World request is not a switch observation or READY", () =>
{
    var room = Create(new Module("dispatch", m =>
    {
        m.Command("set", (s, _) => s.Request(new SetSwitch(junction, 2, 1)), "dispatch.limit");
        m.On<RequestCompleted>((s, e) => s.Broadcast(e.Accepted ? "yes" : "no"));
    }));
    Check(room.ObserveSwitch(new(junction, 1, 1)));
    room.SetGate(SwitchGate.Ready);
    Check(room.Execute(b, "/set") == CommandResult.Executed);
    var pending = (PendingRequest)room.DrainOutput().Single();
    Check(room.CompleteRequest(pending.Id, true) && !room.CompleteRequest(pending.Id, false));
    Check(room.DrainOutput().Single() is Message { Text: "yes" });
    Check(room.Switches[junction].Position == 1 && room.Gate == SwitchGate.Ready);
    Check(room.ObserveSwitch(new(junction, 2, 2)) && room.Gate == SwitchGate.Hold);
    Check(!room.ObserveSwitch(new(junction, 1, 1)));
    Check(room.Execute(b, "/set") == CommandResult.HandlerFailed && room.DrainOutput().Single() is ModuleFault);
});

Run("Request timeout, cancellation and one final result", () =>
{
    var outcomes = new List<RequestCompleted>();
    var room = Create(new Module("test", m =>
    {
        m.Command("ask", (s, _) => s.Request(new SetSignal(lamp.Id, "Stop")));
        m.On<RequestCompleted>((_, e) => outcomes.Add(e));
    }));
    room.Execute(a, "/ask");
    for (int i = 0; i < 100; i++) room.Advance();
    Check(outcomes.Single() is { Accepted: false, Reason: "timeout" });
    Check(!room.CompleteRequest(outcomes[0].RequestId, true) && room.DrainOutput().Length == 0);
    room.Execute(b, "/ask");
    room.Stop();
    Check(outcomes.Count == 2 && !outcomes[1].Accepted && room.DrainOutput().Length == 0);
});

Run("A command request belongs to the session that issued it", () =>
{
    var room = Create(new Module("dispatcher", m =>
        m.Command("ask", (s, _) => s.Request(new SetSignal(lamp.Id, "Stop")), "dispatch.limit")));
    Check(room.Execute(b, "/ask") == CommandResult.Executed);
    var request = (PendingRequest)room.DrainOutput().Single();
    Check(request.CommandSender == b);
    Check(room.Execute(b, "/ask") == CommandResult.Executed);
    Check(room.Leave(b) && room.Join(b, "guest"));
    Check(!room.CompleteRequest(request.Id, true) && room.DrainOutput().Length == 0);
});

Run("Fault isolation and callback scope", () =>
{
    IServer? captured = null;
    var room = Create(new Module("bad", m => m.On<ChatReceived>((s, _) =>
    {
        captured = s;
        s.Broadcast("partial");
        s.Request(new SetSignal(lamp.Id, "Stop"));
        throw new Exception("test");
    })), new Module("good", m => m.On<ChatReceived>((s, e) => s.SendMessage(e.Sender.Id, e.Text))));
    Check(room.ReceiveChat(a, "Привет"));
    Check(room.DrainOutput() is [ModuleFault { Module: "bad" }, Message { Text: "Привет" }]);
    Throws(() => captured!.Broadcast("late"));
});

Run("Validation, capacity and Unicode", () =>
{
    var room = new ServerRoom(new RoomInfo("test", "Osten", 1, 1));
    room.Start();
    Check(!room.Join(default, "A") && room.Join(a, "Игрок") && !room.Join(b, "Other"));
    Check(!room.ReceiveChat(a, "a\nb") && !room.ReceiveChat(a, "a\u202Eb"));
    Check(room.ReceiveChat(a, string.Concat(Enumerable.Repeat("🚆", 180))) && !room.ReceiveChat(a, new string('Я', 181)));
    Check(!room.RegisterTrain(id, "gone", track) && !room.RegisterTrain(id, "a b", track));
    Check(room.RegisterTrain(id, "br146", track) && !room.RegisterTrain(new(7), "br422", track));
});

InfrastructureTests.RunAll(Run, (ok, msg) => { if (!ok) throw new Exception(msg ?? "failed"); }, Throws);
ClientTests.RunAll(Run, (ok, msg) => { if (!ok) throw new Exception(msg ?? "failed"); });
AuthorityAndSignalTests.RunAll(Run, (ok, msg) => { if (!ok) throw new Exception(msg ?? "failed"); });
SignalCodecTests.RunAll(Run, Check);

// Keep generated game data outside Git. Never initialize the real-route
// suites before the preflight, even when running the test DLL directly.
var root = TswMp.Client.ClientOptions.FindModRoot();
string[] ostenFiles = ["wuppertal-stations.json", "wuppertal-signals.json",
    "wuppertal-track-sections.json", "wuppertal-drive-switches.json", "br422-geometry.json"];
var missing = ostenFiles.Where(f => root == null || !File.Exists(Path.Combine(root, "data", f))).ToArray();
if (missing.Length == 0)
{
    AuthorityAndSignalTests.RunOsten(Run, Check);
    ShadowTests.RunAll(Run, Check);
    InterlockingStressTests.RunAll(Run, Check);
}
else
{
    string why = $"Osten integration suites require mod/data: {string.Join(", ", missing)}";
    if (args.Contains("--require-osten"))
        Run("Osten fixtures", () => throw new FileNotFoundException(why));
    else
        Console.WriteLine("SKIP " + why);
}

Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

ServerRoom Create(params IServerModule[] modules)
{
    var room = new ServerRoom(new RoomInfo("demo", "Osten"));
    foreach (var m in modules) room.AddModule(m);
    room.Start();
    Check(room.Join(a, "Аня") && room.Join(b, "Борис", "dispatch.limit"));
    return room;
}

DriverLease Drive(ServerRoom room)
{
    Check(room.RegisterTrain(id, "br146", track));
    return room.ClaimDriver(a, id) ?? throw new Exception("Claim failed");
}

void Run(string title, Action test)
{
    try { test(); Console.WriteLine($"PASS {title}"); passed++; }
    catch (Exception e) { Console.Error.WriteLine($"FAIL {title} {e}"); failed++; }
}

static void Check(bool ok, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(ok))] string? expression = null)
{
    if (!ok) throw new Exception(expression);
}

static void Throws(Action test)
{
    try { test(); }
    catch (InvalidOperationException) { return; }
    throw new Exception("Expected InvalidOperationException");
}

sealed class Module(string name, Action<IModuleBuilder> register) : IServerModule
{
    public string Name => name;
    public void Configure(IModuleBuilder builder) => register(builder);
}
