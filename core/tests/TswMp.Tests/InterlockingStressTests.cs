using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using TswMp.Api;
using TswMp.Client;
using TswMp.Core;
using TswMp.Protocol;
using TswMp.Server;

internal static class InterlockingStressTests
{
    private static readonly string Root = ClientOptions.FindModRoot()!;
    private static string Data(string name) => Path.Combine(Root, "data", $"wuppertal-{name}");
    private static readonly StationIndex Stations = StationIndex.Load(Data("stations.json"));
    private static readonly SignalCatalogue Signals = SignalCatalogue.Load(Data("signals.json"), Stations);
    private static readonly TrackSectionIndex Sections = TrackSectionIndex.Load(Data("track-sections.json"));
    private static readonly Dictionary<Guid, byte> States = ReadSwitches();
    private static readonly Dictionary<(string, Guid), Guid> PathMap = Stations.RouteFor(States);

    private static readonly Guid SlipA = GuidWire.ParseHex32("7E9405204BB14758289C919118018442");
    private static readonly Guid SlipB = GuidWire.ParseHex32("8C4A92A847A2DE28B1809BA3B09EE0C3");

    private static Dictionary<Guid, byte> ReadSwitches()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Data("drive-switches.json")));
        return doc.RootElement.GetProperty("states").EnumerateObject()
            .ToDictionary(p => GuidWire.ParseHex32(p.Name), p => p.Value.GetByte());
    }

    private static CatalogSignal Sig(string name) =>
        Signals.Signals.Values.First(s => s.SignalIdText == name);

    private static RailPosition BeforeSignal(CatalogSignal sig, double metresBack,
        IReadOnlyDictionary<(string, Guid), Guid>? path = null)
    {
        byte dir = (byte)(sig.TowardIncreasing ? 0 : 1);
        var atSig = new RailPosition(sig.Ribbon, sig.Pos, dir);
        return Stations.Advance(atSig, -metresBack, path ?? PathMap)!.Value;
    }

    private static RailPosition AfterSignal(CatalogSignal sig, double metresAhead,
        IReadOnlyDictionary<(string, Guid), Guid>? path = null)
    {
        byte dir = (byte)(sig.TowardIncreasing ? 0 : 1);
        var atSig = new RailPosition(sig.Ribbon, sig.Pos, dir);
        return Stations.Advance(atSig, metresAhead, path ?? PathMap)!.Value;
    }

    public static void RunAll(Action<string, Action> run, Action<bool, string?> check)
    {
        run("Interlocking: multi-signal route across double slips and strict tail-clearing release", () =>
        {
            var engine = new InterlockingEngine(Stations, Signals, Sections);
            var s1 = Sig("86_ZU3");
            var s2 = Sig("84_P15");
            var s3 = Sig("84_212");

            // Place a 70.61 m BR 422 100 m before 86_ZU3
            var start = BeforeSignal(s1, 100);
            engine.Tick(1.0, [new InterlockingTrainInput(1, "Аня", Br422.Formation, start, 70.61, 0, false, true)], States, "osten");

            bool ok = engine.TrySetMultiSignalRoute(1, start, maxHops: 3, States, 1.0, out var route, out var reason);
            check(ok && route != null && route.Hops.Count == 3, $"3-hop route expected: {reason}");
            check(route!.Hops[0].EntrySignal == s1.Key && route.Hops[0].ExitSignal == s2.Key &&
                route.Hops[1].EntrySignal == s2.Key && route.Hops[1].ExitSignal == s3.Key &&
                route.Hops[2].EntrySignal == s3.Key, "exact 3-signal chain 86_ZU3 -> 84_P15 -> 84_212 -> exit");

            // All 3 entry signals must be green/yellow on server; exit signal must be red (Hp0)
            check(!engine.Directives[s1.Key].IsStop() && !engine.Directives[s2.Key].IsStop() &&
                !engine.Directives[s3.Key].IsStop() && engine.Directives[route.Hops[2].ExitSignal].IsStop(),
                "server cleared 3 entry signals and held boundary red");

            // Both double slips are locked by Hop 0
            var locked0 = engine.LockedSwitches();
            check(locked0.ContainsKey(SlipA) && locked0.ContainsKey(SlipB), "SlipA & SlipB locked by route");

            // Drive past 86_ZU3 in 40 m steps (simulating moving train) -> 86_ZU3 drops to RED immediately, zero SPAD!
            double travelled = 0;
            for (int step = 1; step <= 4; step++)
            {
                travelled = step * 40.0; // 40, 80, 120, 160 m (passes 86_ZU3 at 100 m)
                var pos = Stations.Advance(start, travelled, PathMap)!.Value;
                var spads = engine.Tick(1.0 + step * 2.0,
                    [new InterlockingTrainInput(1, "Аня", Br422.Formation, pos, 70.61, 20.0, false, true)], States, "osten");
                check(spads.Count == 0, $"no SPAD on server green at {travelled}m");
            }
            check(route.Hops[0].SignalPassed && engine.Directives[s1.Key] == ServerSignalAspect.Hp0,
                "86_ZU3 dropped back to Hp0 behind nose");
            check(!engine.Directives[s2.Key].IsStop() && !engine.Directives[s3.Key].IsStop(),
                "downstream 84_P15 & 84_212 remain green");

            // Advance nose to 20 m PAST 84_P15 (100 + 885.26 + 20 = 1005.26 m) -> tail is STILL 50.6 m behind 84_P15!
            while (travelled < 960)
            {
                travelled += 80;
                var p = Stations.Advance(start, travelled, PathMap)!.Value;
                check(engine.Tick(20.0 + travelled * 0.05,
                    [new InterlockingTrainInput(1, "Аня", Br422.Formation, p, 70.61, 20.0, false, true)], States, "osten").Count == 0,
                    "no SPAD along Hop 0");
            }
            var nosePastP15 = AfterSignal(s2, 20.0);
            check(engine.Tick(80.0,
                [new InterlockingTrainInput(1, "Аня", Br422.Formation, nosePastP15, 70.61, 20.0, false, true)], States, "osten").Count == 0,
                "crossing 84_P15 on green");
            check(route.Hops[1].SignalPassed && engine.Directives[s2.Key] == ServerSignalAspect.Hp0,
                "84_P15 dropped back to Hp0");
            check(!route.Hops[0].IsFullyCleared, "Hop 0 MUST NOT be fully cleared while 70.61m tail is still inside it");
            check(engine.LockedSwitches().ContainsKey(SlipA) && engine.LockedSwitches().ContainsKey(SlipB),
                "SlipA & SlipB stay locked until Hop 0 clears tail");

            // Advance nose to 95 m PAST 84_P15 -> 70.61 m tail has completely cleared 84_P15 and all 8 sections of Hop 0!
            var tailClearedP15 = AfterSignal(s2, 95.0);
            check(engine.Tick(84.0,
                [new InterlockingTrainInput(1, "Аня", Br422.Formation, tailClearedP15, 70.61, 20.0, false, true)], States, "osten").Count == 0,
                "clearing Hop 0 tail");
            check(route.Hops[0].IsFullyCleared, "Hop 0 completely released after tail cleared 84_P15");
            check(!engine.LockedSwitches().ContainsKey(SlipA) && !engine.LockedSwitches().ContainsKey(SlipB),
                "SlipA & SlipB UNLOCKED once tail cleared Hop 0");
            check(!engine.Directives[s3.Key].IsStop(), "84_212 still green for Hop 2");
        });

        run("Interlocking: head-on & crossing route conflict holds opposing train RED until tail clears", () =>
        {
            // Part A: TRUE HEAD-ON opposing conflict on real Osten single-corridor track!
            // Train 10 (Eastbound BR 422) approaches 86_ZU3 -> 84_P15 (via SlipA & SlipB, ending on 18DA2676).
            // Train 20 (Westbound BR 146, HEAD-ON!) approaches F1575506 -> 84_ZR14 (entering 18DA2676 from the east!).
            // Their approach sections (C396BBDB vs FB663F8A) are 100% disjoint, while their routes collide head-on!
            var sEast = Sig("86_ZU3");
            var sEastExit = Sig("84_P15");
            var sWest = Signals.GetSignal(
                GuidWire.ParseHex32("A8DD45354903A473829FCC8E9ACE1D1E"),
                GuidWire.ParseHex32("F157550644C3EB44DE10F58984D1782F"))!;
            var sOppSlip = Sig("84_ZR14");

            var eastStart = BeforeSignal(sEast, 100);
            var westStart = BeforeSignal(sWest, 100);

            var engine = new InterlockingEngine(Stations, Signals, Sections);
            engine.Tick(1.0,
            [
                new InterlockingTrainInput(10, "Восток", Br422.Formation, eastStart, 70.61, 0, false, true),
                new InterlockingTrainInput(20, "Запад", Br146.Formation, westStart, 18.9, 0, false, true),
            ], States, "osten");

            check(engine.TrySetMultiSignalRoute(10, eastStart, 2, States, 1.0, out var eastRoute, out var r1),
                $"East gets 2-hop route via SlipA/SlipB: {r1}");
            check(!engine.Directives[sEast.Key].IsStop(), "East signal 86_ZU3 is GREEN/YELLOW");

            // Head-on opposing Westbound train MUST BE REJECTED and held Hp0 RED!
            bool westOk = engine.TrySetMultiSignalRoute(20, westStart, 2, States, 1.0, out _, out var westReason);
            check(!westOk && westReason.Contains("block", StringComparison.Ordinal),
                $"West head-on blocked: {westReason}");
            engine.Tick(1.5,
            [
                new InterlockingTrainInput(10, "Восток", Br422.Formation, eastStart, 70.61, 0, false, true),
                new InterlockingTrainInput(20, "Запад", Br146.Formation, westStart, 18.9, 0, false, true),
            ], States, "osten");
            check(engine.Directives[sWest.Key] == ServerSignalAspect.Hp0, "West head-on signal is explicitly Hp0 RED");

            // Even after East enters and parks partway along 86_ZU3 -> 84_P15, West STAYS RED!
            var eastMid = Stations.Advance(eastStart, 450, PathMap)!.Value;
            engine.Tick(10.0,
            [
                new InterlockingTrainInput(10, "Восток", Br422.Formation, eastMid, 70.61, 20, false, true),
                new InterlockingTrainInput(20, "Запад", Br146.Formation, westStart, 18.9, 0, false, true),
            ], States, "osten");
            check(!engine.TrySetMultiSignalRoute(20, westStart, 2, States, 10.0, out _, out var midReason),
                $"West still blocked while East is in shared corridor: {midReason}");

            // Once East leaves the shared corridor (e.g. cleared/shunted off), West head-on route clears automatically!
            engine.ForgetTrain(10);
            engine.Tick(20.0,
            [
                new InterlockingTrainInput(20, "Запад", Br146.Formation, westStart, 18.9, 0, false, true),
            ], States, "osten");
            check(engine.TrySetMultiSignalRoute(20, westStart, 2, States, 20.0, out var westRoute, out var westClearReason),
                $"West clears head-on 2-hop route (into 84_ZR14 -> 86_N3 across SlipB/SlipA) once East vacates: {westClearReason}");
            check(westRoute!.Hops.Count == 2 && !engine.Directives[sWest.Key].IsStop() && !engine.Directives[sOppSlip.Key].IsStop(),
                "both West head-on entry & 84_ZR14 flipped Hp0 -> GREEN/YELLOW");
            Console.WriteLine($"  Head-on Osten pair verified: 86_ZU3 -> 84_P15 <-> F1575506 -> 84_ZR14 -> 86_N3 (across SlipA & SlipB)");

            // Part B: Following & crossing double-slip tail-clearing conflict at 86_ZU3 -> 84_P15 -> 84_212
            // Train 1 takes 86_ZU3 -> 84_P15 -> 84_212 and drives into Hop 0; once C396BBDB behind 86_ZU3 clears,
            // Train 2 pulls up to 86_ZU3 (90 m before 86_ZU3) and MUST stay RED until Train 1's 70.61 m tail clears 84_P15!
            var eng2 = new InterlockingEngine(Stations, Signals, Sections);
            eng2.Tick(1.0,
            [
                new InterlockingTrainInput(1, "Первый", Br422.Formation, eastStart, 70.61, 0, false, true),
            ], States, "osten");
            check(eng2.TrySetMultiSignalRoute(1, eastStart, 2, States, 1.0, out _, out var t1Reason),
                $"Train 1 takes 86_ZU3 -> 84_P15 -> 84_212: {t1Reason}");

            // Drive Train 1 into Hop 0 (past 86_ZU3 so approach C396BBDB is clear), while Train 1 occupies SlipA/SlipB
            for (double d = 100; d <= 900; d += 100)
            {
                var p1 = Stations.Advance(eastStart, d, PathMap)!.Value;
                if (d < 300)
                {
                    eng2.Tick(2.0 + d * 0.05,
                    [
                        new InterlockingTrainInput(1, "Первый", Br422.Formation, p1, 70.61, 20, false, true),
                    ], States, "osten");
                }
                else
                {
                    eng2.Tick(2.0 + d * 0.05,
                    [
                        new InterlockingTrainInput(1, "Первый", Br422.Formation, p1, 70.61, 20, false, true),
                        new InterlockingTrainInput(2, "Второй", Br146.Formation, BeforeSignal(sEast, 90), 18.9, 0, false, true),
                    ], States, "osten");
                }
            }
            check(!eng2.TrySetMultiSignalRoute(2, BeforeSignal(sEast, 90), 1, States, 48.0, out _, out var followReason),
                $"Train 2 blocked while Train 1 is inside 86_ZU3->84_P15: {followReason}");

            // Drive Train 1's nose 20 m PAST 84_P15 -> tail is STILL 50.6 m inside Hop 0 -> Train 2 at 86_ZU3 STILL BLOCKED!
            var noseOnlyPastP15 = AfterSignal(sEastExit, 20);
            eng2.Tick(55.0,
            [
                new InterlockingTrainInput(1, "Первый", Br422.Formation, noseOnlyPastP15, 70.61, 20, false, true),
                new InterlockingTrainInput(2, "Второй", Br146.Formation, BeforeSignal(sEast, 90), 18.9, 0, false, true),
            ], States, "osten");
            check(!eng2.TrySetMultiSignalRoute(2, BeforeSignal(sEast, 90), 1, States, 55.0, out _, out var tailBlockReason),
                $"Train 2 MUST stay RED while Train 1's 70.61m tail is still inside 86_ZU3->84_P15: {tailBlockReason}");

            // Advance Train 1's tail completely past 84_P15 (+95 m) -> SlipA/SlipB unlock & Train 2 immediately clears 86_ZU3->84_P15!
            var pastP15TailClear = AfterSignal(sEastExit, 95);
            eng2.Tick(60.0,
            [
                new InterlockingTrainInput(1, "Первый", Br422.Formation, pastP15TailClear, 70.61, 20, false, true),
                new InterlockingTrainInput(2, "Второй", Br146.Formation, BeforeSignal(sEast, 90), 18.9, 0, false, true),
            ], States, "osten");
            check(eng2.TrySetMultiSignalRoute(2, BeforeSignal(sEast, 90), 1, States, 60.0, out var r2, out var r2Msg),
                $"Train 2 gets 86_ZU3 -> 84_P15 as soon as Train 1's tail clears 84_P15: {r2Msg}");
            check(r2!.Hops.Count == 1 && !eng2.Directives[sEast.Key].IsStop() && eng2.Directives[sEastExit.Key] == ServerSignalAspect.Hp0,
                "86_ZU3 green for Train 2 while 84_P15 stays RED protecting Train 1 ahead!");
        });

        run("Interlocking: SPAD violation logged only (event + HTTP status, motion NOT blocked)", () =>
        {
            double now = 100.0;
            var sent = new List<(WirePacket Pkt, IPEndPoint Ep)>();
            var logs = new List<string>();
            var transport = new RecordingTransport(sent);
            var violations = new List<SignalViolationDetected>();

            var rm = new RoomManager(new InMemoryModuleStorageFactory());
            rm.AddModuleFactory(() => new SpadListenerModule(violations));

            var cfg = new ServerConfig { ClientTimeoutSeconds = 10000 };
            var host = new UdpServerHost(cfg, transport, rm, Stations, logs.Add,
                clock: () => now, signalCatalogue: Signals, trackSectionIndex: Sections);
            host.EnableInterlocking("room", autoRoute: false, autoMaxHops: 2);
            host.PublishInterlockingSwitchLayout("room", States);

            var driverEp = new IPEndPoint(IPAddress.Loopback, 55001);
            var obsEp = new IPEndPoint(IPAddress.Loopback, 55002);
            var sRed = Sig("86_ZU3");
            var before = BeforeSignal(sRed, 25);

            // Register train net:40 and join driver + observer
            host.HandleDatagram(PacketCodec.Build(PType.TrainPut,
                [.. PacketCodec.PackString("room"), .. PacketCodec.PackTrain(new WireTrain(40, "br185x10", before.Ribbon, before.Fraction, before.Direction))]), driverEp);
            host.HandleDatagram(PacketCodec.Build(PType.Hello,
                PacketCodec.PackHello(new("Нарушитель", "room", "Osten", "net:40|BR185", "", 101))), driverEp);
            var wD = ClientCodec.UnpackWelcome(sent.Last(x => x.Pkt.Type == PType.Welcome).Pkt.Payload.Span);
            host.HandleDatagram(PacketCodec.Build(PType.Hello,
                PacketCodec.PackHello(new("Диспетчер", "room", "Osten", "spectator|none", "", 102))), obsEp);

            void Step(uint seq, double dist, float speed, RailPosition pt)
            {
                host.HandleDatagram(PacketCodec.Build(PType.State, PacketCodec.PackTrainState(
                    new(seq, 0, dist, 0, 0, 0, 0, 0, 0, 0, 0, speed, 0, 0, 0, TrainMotionFlags.None)), wD.Pid, wD.Token), driverEp);
                host.HandleDatagram(PacketCodec.Build(PType.RailFix, PacketCodec.PackRailFix(
                    new(new WireTrain(40, "br185x10", pt.Ribbon, pt.Fraction, pt.Direction), seq, dist)), wD.Pid, wD.Token), driverEp);
                host.Tick();
            }

            // Tick 1: 25 m before RED 86_ZU3
            Step(1, 0, 15, before);
            check(host.SignalDirectivesOf("room")![sRed.Key] == ServerSignalAspect.Hp0, "86_ZU3 is RED on server");
            check(host.SignalViolationsOf("room").Count == 0, "no SPAD before signal");

            // Tick 2: drives 40 m forward -> 15 m PAST RED 86_ZU3!
            now += 2.0;
            sent.Clear();
            var past = AfterSignal(sRed, 15);
            Step(2, 40, 20, past);

            check(host.SignalViolationsOf("room").Count == 1, "SPAD recorded");
            var rec = host.SignalViolationsOf("room")[0];
            check(rec.Net == 40 && rec.SignalName == "86_ZU3" && rec.OvershootM > 14.0 && rec.OvershootM < 16.0,
                $"SPAD metadata accurate: {rec}");
            check(violations.Count == 1 && violations[0].SignalName == "86_ZU3" && violations[0].Train.Id == new TrainId(40),
                "TswMp.Api SignalViolationDetected delivered to module");
            check(logs.Any(l => l.Contains("[SPAD room]", StringComparison.Ordinal) && l.Contains("86_ZU3", StringComparison.Ordinal)),
                "SPAD logged");

            // Log-only: ZERO errors sent to driver, observer STILL receives live motion snapshot!
            check(sent.All(x => x.Pkt.Type != PType.Error), "no error or stop forced on SPAD");
            var snaps = sent.Where(x => x.Ep.Equals(obsEp) && x.Pkt.Type == PType.Snapshot).ToArray();
            check(snaps.Length > 0 && ClientCodec.UnpackSnapshots(snaps[^1].Pkt.Payload.Span).Single().State.Pos0 == 40,
                "train motion still broadcast normally (log-only)");

            // Tick 3: keep moving further -> same SPAD is NOT logged twice
            now += 2.0;
            Step(3, 80, 20, AfterSignal(sRed, 55));
            check(host.SignalViolationsOf("room").Count == 1 && violations.Count == 1, "SPAD deduplicated");

            // HTTP status snapshot exposes serverSignals & violations
            string statusJson = JsonSerializer.Serialize(host.BuildStatusSnapshot("room"));
            check(statusJson.Contains("serverSignals", StringComparison.Ordinal) &&
                statusJson.Contains("violations", StringComparison.Ordinal) &&
                statusJson.Contains("86_ZU3", StringComparison.Ordinal),
                "HTTP status JSON exposes server signals & violations");
        });

        run("Stress test: 4 simultaneous trains on real Osten UDP + double slips + conflict + SPAD + 5th late-joiner", () =>
        {
            string tmp = Path.Combine(Path.GetTempPath(), "tswmp-stress4-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                var logs = new ConcurrentQueue<string>();
                var spadEvents = new ConcurrentQueue<SignalViolationDetected>();
                var opts = new ClientOptions
                {
                    Serve = true,
                    Bind = "127.0.0.1",
                    Port = 0,
                    Route = "Osten",
                    RunDirectory = tmp,
                    ServerSignals = true,
                    AutoRouteHops = 3,
                    Kinematic = true,
                };

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                var runner = EmbeddedServerRunner.Start(opts, tmp, m => logs.Enqueue(m));
                try
                {
                    runner.Host.RoomManager.AddModuleFactory(() => new SpadListenerModule(spadEvents));
                    const string room = "coop-osten";
                    // Bind real switch host + confirmed Osten switch layout (all 494 junctions incl. 58 double slips)
                    var digest = PacketCodec.SwitchDigest(States.ToDictionary(p => p.Key, p => new WireSwitchEntry(p.Value, 0)));
                    runner.Host.BindSwitchHost(room, 1001, () => States.Keys.ToArray(), () => (digest, States));
                    runner.Host.PublishInterlockingSwitchLayout(room, States);
                    var ep = new IPEndPoint(IPAddress.Loopback, runner.BoundPort);

                    // Corridor 1 (Train 101, br422, 70.61m): 86_ZU3 -> 84_P15 -> 84_212 (across SlipA & SlipB!)
                    var sig1 = Sig("86_ZU3");
                    var sig1Next = Sig("84_P15");
                    var start1 = BeforeSignal(sig1, 100);

                    // Corridor 2 (Train 102, br146, 18.9m): TRUE HEAD-ON opposing F1575506 -> 84_ZR14 -> 86_N3
                    // Approach section FB663F8A is 100% disjoint from 86_ZU3, while route collides head-on with Train 101!
                    var sig2 = Signals.GetSignal(
                        GuidWire.ParseHex32("A8DD45354903A473829FCC8E9ACE1D1E"),
                        GuidWire.ParseHex32("F157550644C3EB44DE10F58984D1782F"))!;
                    var start2 = BeforeSignal(sig2, 100);

                    // Corridor 3 (Train 103, br422, 70.61m): independent parallel 3-hop main line 138 -> 136 -> 134 -> 86_F!
                    var sig3 = Sig("138");
                    var start3 = BeforeSignal(sig3, 100);

                    // Corridor 4 (Train 104, br185x10, 170m): drives into a HELD-RED corridor (blocked by parked Train 105 ahead of 916 -> triggers SPAD!)
                    var sig4 = Sig("916");
                    var start4 = BeforeSignal(sig4, 30);
                    var blocker5 = AfterSignal(sig4, 220); // Parked car occupying 916 -> 914 section so 916 MUST stay Hp0 RED!

                    void PutTrain(uint net, string form, RailPosition p)
                    {
                        using var u = new UdpClient();
                        byte[] body = [.. PacketCodec.PackString(room), .. PacketCodec.PackTrain(new WireTrain(net, form, p.Ribbon, p.Fraction, p.Direction))];
                        byte[] pkt = PacketCodec.Build(PType.TrainPut, body);
                        u.Send(pkt, pkt.Length, ep);
                    }

                    // Helper to send SwitchWatch from a persistent UDP socket per node so SwitchBoard reaches READY
                    ulong watchQuery = 0;
                    var watchChallenges = new Dictionary<ulong, ulong>();
                    var watchSockets = new Dictionary<ulong, UdpClient>();
                    void ConfirmSwitches(ulong node)
                    {
                        if (!watchSockets.TryGetValue(node, out var u))
                        {
                            u = new UdpClient();
                            u.Client.ReceiveTimeout = 500;
                            watchSockets[node] = u;
                        }
                        var proof = PacketCodec.SwitchDigest(new Dictionary<Guid, WireSwitchEntry>());
                        for (int k = 0; k < 2; k++)
                        {
                            ulong ch = watchChallenges.GetValueOrDefault(node);
                            ulong q = ++watchQuery;
                            byte[] w = ClientCodec.PackSwitchWatch(room, node, q, ch,
                                SwitchGateReason.Applied, proof, digest, ProtocolConstants.EmptyDigest,
                                new Dictionary<Guid, WireSwitchEntry>());
                            u.Send(w, w.Length, ep);
                            for (int r = 0; r < 6; r++)
                            {
                                try
                                {
                                    IPEndPoint? from = null;
                                    var rep = u.Receive(ref from);
                                    var wp = PacketCodec.Parse(rep);
                                    if (wp.Type == PType.SwitchStatus)
                                    {
                                        var st = PacketCodec.UnpackSwitchStatusBody(wp.Payload.Span);
                                        if (st.Query == q) { watchChallenges[node] = st.Challenge; break; }
                                    }
                                    else if (wp.Type == PType.SwitchPlan)
                                    {
                                        var plan = ClientCodec.UnpackSwitchPlan(wp.Payload.Span);
                                        if (plan.Query == q) { watchChallenges[node] = plan.Challenge; break; }
                                    }
                                }
                                catch (SocketException) { break; }
                            }
                            while (u.Available > 0) { IPEndPoint? _ = null; u.Receive(ref _); }
                        }
                    }

                    PutTrain(101, Br422.Formation, start1);
                    PutTrain(102, Br146.Formation, start2);
                    PutTrain(103, Br422.Formation, start3);
                    PutTrain(104, "br185x10", start4);
                    PutTrain(105, Br146.Formation, blocker5); // parked obstacle holding 916 RED

                    check(SpinWait.SpinUntil(() => runner.Host.KeptTrainCount(room) == 5, 2000), "5 trains registered");

                    // Connect 4 real UDP drivers simultaneously!
                    using var p1 = new UdpClientPeer(ep);
                    using var p2 = new UdpClientPeer(ep);
                    using var p3 = new UdpClientPeer(ep);
                    using var p4 = new UdpClientPeer(ep);

                    Task.WhenAll(
                        p1.JoinAsync(new HelloPacket("Водитель1", room, "Osten", $"net:101|{Br422.ModelClass}", "", 1001), 3.0, cts.Token),
                        p2.JoinAsync(new HelloPacket("Водитель2", room, "Osten", $"net:102|{Br146.ModelClass}", "", 1002), 3.0, cts.Token),
                        p3.JoinAsync(new HelloPacket("Водитель3", room, "Osten", $"net:103|{Br422.ModelClass}", "", 1003), 3.0, cts.Token),
                        p4.JoinAsync(new HelloPacket("Нарушитель4", room, "Osten", "net:104|BR185", "", 1004), 3.0, cts.Token)
                    ).GetAwaiter().GetResult();

                    ConfirmSwitches(1001);
                    ConfirmSwitches(1002);
                    ConfirmSwitches(1003);
                    ConfirmSwitches(1004);

                    static void Push(UdpClientPeer peer, uint net, string form, double posM, float speedMps, RailPosition pt)
                    {
                        peer.SendState(new TrainStatePacket(0, 0, posM, 0, 0, 0, 0, 0, 0, 0, 0, speedMps, 0, 0, 0, TrainMotionFlags.None));
                        peer.SendFix(new RailFixPacket(new WireTrain(net, form, pt.Ribbon, pt.Fraction, pt.Direction), peer.Seq, posM));
                    }

                    // Initial positions -> send fresh telemetry ticks while waiting (keeps State inside LiveTtlSeconds = 0.6s!)
                    bool initialSignalsOk = false;
                    for (int warm = 0; warm < 20 && !initialSignalsOk; warm++)
                    {
                        Push(p1, 101, Br422.Formation, 0, 0, start1);
                        Push(p2, 102, Br146.Formation, 0, 0, start2);
                        Push(p3, 103, Br422.Formation, 0, 0, start3);
                        Push(p4, 104, "br185x10", 0, 0, start4);
                        Thread.Sleep(70);
                        lock (p1.SyncRoot)
                        {
                            initialSignalsOk = p1.ServerSignalsRevision > 0 &&
                                p1.ServerSignals.TryGetValue(sig1.Key, out var a1) && !a1.IsStop() &&
                                p1.ServerSignals.TryGetValue(sig2.Key, out var a2) && a2.IsStop() &&
                                p1.ServerSignals.TryGetValue(sig3.Key, out var a3) && !a3.IsStop() &&
                                p1.ServerSignals.TryGetValue(sig4.Key, out var a4) && a4.IsStop();
                        }
                    }
                    string diag;
                    lock (p1.SyncRoot)
                    {
                        diag = $"rev={p1.ServerSignalsRevision} n={p1.ServerSignals.Count} " +
                            $"86_ZU3={p1.ServerSignals.GetValueOrDefault(sig1.Key)} " +
                            $"F1575506={p1.ServerSignals.GetValueOrDefault(sig2.Key)} " +
                            $"138={p1.ServerSignals.GetValueOrDefault(sig3.Key)} " +
                            $"916={p1.ServerSignals.GetValueOrDefault(sig4.Key)}";
                    }
                    check(initialSignalsOk, $"server pushed green for 86_ZU3 & 138 and RED for head-on F1575506 & blocked 916 ({diag})");

                    // Hostile SwitchPut trying to flip locked SlipA while Train 101 holds route MUST be rejected!
                    using (var rogue = new UdpClient())
                    {
                        var bad = new Dictionary<Guid, WireSwitchEntry> { [SlipA] = new(0, 0) };
                        byte[] body = [.. PacketCodec.PackString(room), .. BitConverter.GetBytes(99UL), .. PacketCodec.PackSwitchRows(bad)];
                        byte[] pkt = PacketCodec.Build(PType.SwitchPut, body, p2.Pid, p2.Token);
                        rogue.Send(pkt, pkt.Length, ep);
                    }
                    Thread.Sleep(120);
                    check(runner.Host.InterlockingOf(room)!.LockedSwitches()[SlipA] == States[SlipA],
                        "SlipA stayed locked against external switch throw");

                    // Drive all 4 trains simultaneously in 14 real-time ticks (covering > 1080 m so Train 101's tail clears 84_P15!)
                    UdpClientPeer? lateJoiner = null;
                    try
                    {
                        for (int step = 1; step <= 14; step++)
                        {
                            double d1 = step * 80.0; // 80..1120 m (passes 86_ZU3 at 100 m, passes 84_P15 at 985 m, tail clears at 1056 m!)
                            double d2 = Math.Min(40.0, step * 3.0); // Train 102 waits before its RED head-on signal F1575506
                            double d3 = step * 75.0; // Train 103 runs green through 138 -> 136
                            double d4 = step * 25.0; // Train 104 blows straight past RED 916 at step 2 (50 m > 30 m)!

                            Push(p1, 101, Br422.Formation, d1, 25f, Stations.Advance(start1, d1, PathMap)!.Value);
                            Push(p2, 102, Br146.Formation, d2, d2 < 40.0 ? 2f : 0f, Stations.Advance(start2, d2, PathMap)!.Value);
                            Push(p3, 103, Br422.Formation, d3, 25f, Stations.Advance(start3, d3, PathMap)!.Value);
                            Push(p4, 104, "br185x10", d4, 18f, Stations.Advance(start4, d4, PathMap)!.Value);

                            if (step % 4 == 0)
                            {
                                ConfirmSwitches(1001); ConfirmSwitches(1002); ConfirmSwitches(1003); ConfirmSwitches(1004);
                                if (lateJoiner != null) ConfirmSwitches(1005);
                            }

                            Thread.Sleep(90);

                            // Mid-drive (step 6): connect 5th player (late-joiner) while all 4 trains are moving!
                            if (step == 6)
                            {
                                lateJoiner = new UdpClientPeer(ep);
                                var w5 = lateJoiner.JoinAsync(
                                    new HelloPacket("ПозднийИгрок", room, "Osten", "spectator|none", "", 1005), 3.0, cts.Token)
                                    .GetAwaiter().GetResult();
                                ConfirmSwitches(1005);
                                check(w5.PlayerCount == 5, $"late-joiner saw all 5 players (got {w5.PlayerCount})");
                                check(SpinWait.SpinUntil(() =>
                                {
                                    lock (lateJoiner.SyncRoot)
                                        return lateJoiner.ServerSignalsRevision > 0 && lateJoiner.ServerSignals.Count >= 4;
                                }, 2000), "late-joiner received authoritative server signal directives immediately on join");
                            }
                        }

                        // Verify Train 101's tail cleared 84_P15 -> SlipA & SlipB UNLOCKED while head-on F1575506 STILL stays RED protecting Train 101 on 84_P15->84_212!
                        check(SpinWait.SpinUntil(() =>
                        {
                            var eng = runner.Host.InterlockingOf(room);
                            var dirs = runner.Host.SignalDirectivesOf(room);
                            return eng != null && dirs != null &&
                                !eng.LockedSwitches().ContainsKey(SlipA) &&
                                !eng.LockedSwitches().ContainsKey(SlipB) &&
                                dirs.TryGetValue(sig1Next.Key, out var aNext) && aNext.IsStop() &&
                                dirs.TryGetValue(sig2.Key, out var aHeadOn) && aHeadOn.IsStop();
                        }, 2000), "Train 101's tail released SlipA/SlipB while head-on F1575506 still protected Train 101 on 84_P15->84_212");

                        // Verify Train 104 SPAD on 916 was logged (once) AND Train 104 kept moving on UDP!
                        var viols = runner.Host.SignalViolationsOf(room);
                        check(viols.Any(v => v.Net == 104 && v.SignalName == "916"),
                            $"Train 104 SPAD on 916 logged (count={viols.Count})");
                        check(spadEvents.Any(e => e.Train.Id == new TrainId(104) && e.SignalName == "916"),
                            "SignalViolationDetected fired in live UDP room");
                        check(p4.Errors.Count == 0, "SPAD did not reject or kick Train 104 (log-only)");

                        // Verify late-joiner received live snapshots of all 4 moving trains AND LiveTrainAsync works!
                        check(lateJoiner != null, "late-joiner active");
                        check(SpinWait.SpinUntil(() =>
                        {
                            lock (lateJoiner!.SyncRoot) return lateJoiner.Others.Count == 4;
                        }, 2000), "late-joiner received live UDP snapshots of all 4 moving trains");

                        // Refresh switch quorum + Train 101 telemetry right before LiveQuery so SwitchBoard is READY
                        ConfirmSwitches(1001); ConfirmSwitches(1002); ConfirmSwitches(1003); ConfirmSwitches(1004); ConfirmSwitches(1005);
                        Push(p1, 101, Br422.Formation, 14 * 80.0 + 10.0, 25f, Stations.Advance(start1, 14 * 80.0 + 10.0, PathMap)!.Value);
                        Thread.Sleep(70);

                        var live101 = lateJoiner!.LiveTrainAsync(101, 1.0, cts.Token).GetAwaiter().GetResult();
                        check(live101 != null && live101.Status == LiveStatus.Moving && live101.Fix != null,
                            $"late-joiner LiveQuery(101) returned Moving + RailFix (got {live101?.Status})");

                        // Now remove Train 101 from corridor -> head-on Train 102 automatically clears F1575506 -> 84_ZR14 -> 86_N3 across SlipB/SlipA!
                        PutTrain(101, ProtocolConstants.GoneFormation, start1);
                        bool headOnCleared = false;
                        for (int w = 0; w < 20 && !headOnCleared; w++)
                        {
                            Push(p2, 102, Br146.Formation, 40.0, 0f, Stations.Advance(start2, 40.0, PathMap)!.Value);
                            Push(p3, 103, Br422.Formation, 14 * 75.0, 0f, Stations.Advance(start3, 14 * 75.0, PathMap)!.Value);
                            Push(p4, 104, "br185x10", 14 * 25.0, 0f, Stations.Advance(start4, 14 * 25.0, PathMap)!.Value);
                            Thread.Sleep(70);
                            var dirs = runner.Host.SignalDirectivesOf(room);
                            var eng = runner.Host.InterlockingOf(room);
                            headOnCleared = dirs != null && eng != null &&
                                eng.ActiveRoutes.ContainsKey(102) &&
                                dirs.TryGetValue(sig2.Key, out var a2) && !a2.IsStop();
                        }
                        check(headOnCleared, "head-on Train 102 automatically flipped F1575506 RED -> GREEN once corridor cleared");

                        // Verify late-joiner's client directives mirror the server's latest revision!
                        uint serverRev = runner.Host.InterlockingOf(room)!.DirectivesRevision;
                        check(SpinWait.SpinUntil(() =>
                        {
                            lock (lateJoiner.SyncRoot)
                                return lateJoiner.ServerSignalsRevision == serverRev &&
                                    lateJoiner.ServerSignals.TryGetValue(sig2.Key, out var asp) && !asp.IsStop();
                        }, 2000), "late-joiner signal directives converged to latest server revision");

                        // Verify HTTP StatusCache JSON reflects live 4-train interlocking state
                        var cache = new StatusCache();
                        cache.Publish(runner.Host);
                        string httpJson = JsonSerializer.Serialize(cache.Read(room));
                        check(httpJson.Contains("serverSignals", StringComparison.Ordinal) &&
                            httpJson.Contains("activeRoutes", StringComparison.Ordinal) &&
                            httpJson.Contains("violations", StringComparison.Ordinal) &&
                            httpJson.Contains("916", StringComparison.Ordinal),
                            "HTTP status JSON complete under 4-train load");

                        Console.WriteLine($"  4-train stress PASS: head-on=86_ZU3<->F1575506/84_ZR14, rev={serverRev}, directives={runner.Host.SignalDirectivesOf(room)!.Count}, " +
                            $"routes={runner.Host.InterlockingOf(room)!.ActiveRoutes.Count}, spads={viols.Count}, lateJoinPeers={lateJoiner.Others.Count + 1}");
                    }
                    finally
                    {
                        lateJoiner?.Dispose();
                        foreach (var sock in watchSockets.Values) sock.Dispose();
                    }
                }
                finally
                {
                    runner.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        });

        run("SignalDispatchModule: /open, /close, /sigauto, /signals over real UDP & 3D label formatting", () =>
        {
            // 1. Verify 3D Metrostroi signal nameplate formatting (named + unnamed GUID fallback)
            var sigNamed = Sig("86_ZU3");
            var sigUnnamed = Signals.GetSignal(
                GuidWire.ParseHex32("A8DD45354903A473829FCC8E9ACE1D1E"),
                GuidWire.ParseHex32("F157550644C3EB44DE10F58984D1782F"))!;
            check(SignalReporter.SignalPlateText(sigNamed.Key, "86_ZU3") == "86_ZU3", "named plate text");
            check(SignalReporter.SignalPlateText(sigUnnamed.Key, "-") == "F1575506", "unnamed plate falls back to 8-char GUID");
            var labelMap = new Dictionary<SignalId, string>
            {
                [sigNamed.Key] = "86_ZU3",
                [sigUnnamed.Key] = "-",
            };
            var formatted = SignalReporter.FormatLabelLines(labelMap, text => text == "86_ZU3" ? "a1b2c3d4e5f60001" : "a1b2c3d4e5f60002");
            check(formatted.Count == 2 &&
                formatted.Any(l => l == $"{GuidWire.ToHexUpper(sigNamed.Ribbon)}{GuidWire.ToHexUpper(sigNamed.Guid)} a1b2c3d4e5f60001\n") &&
                formatted.Any(l => l == $"{GuidWire.ToHexUpper(sigUnnamed.Ribbon)}{GuidWire.ToHexUpper(sigUnnamed.Guid)} a1b2c3d4e5f60002\n"),
                "signal-labels.txt lines match signals.lua parser");

            // 2. Real UDP F6 chat /open, /close, /sigauto, /signals -> live PType.SignalDirective push!
            string tmp = Path.Combine(Path.GetTempPath(), "tswmp-dispatch-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                var opts = new ClientOptions
                {
                    Serve = true,
                    Bind = "127.0.0.1",
                    Port = 0,
                    Route = "Osten",
                    RunDirectory = tmp,
                    ServerSignals = false, // Verify /open works on Osten even without --server-signals!
                };
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var runner = EmbeddedServerRunner.Start(opts, tmp, _ => { });
                try
                {
                    const string room = "coop-osten";
                    var ep = new IPEndPoint(IPAddress.Loopback, runner.BoundPort);
                    using var player = new UdpClientPeer(ep);
                    player.JoinAsync(new HelloPacket("Диспетчер", room, "Osten", "spectator|none", "", 2001), 3.0, cts.Token)
                        .GetAwaiter().GetResult();

                    // Drain initial Join chat entry, then run /signals, /open, /close, /sigauto over real UDP ChatSync
                    ulong cursor = 0;
                    uint msgNum = 0;
                    while (true)
                    {
                        var initPage = player.ChatSyncAsync(cursor, 0, "", 1.5, cts.Token).GetAwaiter().GetResult();
                        if (initPage.Kind == ChatEventKind.None) break;
                        cursor = initPage.EventId;
                    }

                    string SendCmd(string cmd)
                    {
                        if (msgNum > 0) Thread.Sleep(700); // WireChatRoom rate limit (0.65s between messages)
                        var page = player.ChatSyncAsync(cursor, ++msgNum, cmd, 1.5, cts.Token).GetAwaiter().GetResult();
                        string reply = page.Text;
                        if (page.Kind != ChatEventKind.None) cursor = page.EventId;
                        for (int i = 0; i < 4; i++)
                        {
                            var more = player.ChatSyncAsync(cursor, 0, "", 1.5, cts.Token).GetAwaiter().GetResult();
                            if (more.Kind == ChatEventKind.None) break;
                            cursor = more.EventId;
                            if (!string.IsNullOrEmpty(more.Text)) reply = more.Text;
                        }
                        return reply;
                    }

                    // /signals with 16 live observed signals MUST NOT overflow 180-char chat limit!
                    var sample16 = Signals.Signals.Values.Take(16)
                        .Select(s => new WireSignal(s.Ribbon, s.Guid, "Asp_Hp0_C", -1, -1, -1))
                        .ToList();
                    player.SendSignals(sample16);
                    Thread.Sleep(120);
                    string repNear = SendCmd("/signals");
                    check(repNear.StartsWith("Рядом: ", StringComparison.Ordinal) && repNear.Length <= 180 &&
                        repNear.Contains("(Hp0)", StringComparison.Ordinal),
                        $"/signals nearby reply valid & <=180 chars: {repNear}");

                    // /signals 86_ZU -> finds 86_ZU3
                    string rep0 = SendCmd("/signals 86_ZU");
                    check(rep0.Contains("86_ZU3", StringComparison.Ordinal), $"/signals reply: {rep0}");

                    // /open 86_ZU3 -> server pushes Hp1 over UDP!
                    string rep1 = SendCmd("/open 86_ZU3");
                    check(rep1.Contains("86_ZU3", StringComparison.Ordinal) && rep1.Contains("Hp1", StringComparison.Ordinal),
                        $"/open broadcast: {rep1}");
                    check(SpinWait.SpinUntil(() =>
                    {
                        lock (player.SyncRoot)
                            return player.ServerSignals.TryGetValue(sigNamed.Key, out var a) && a == ServerSignalAspect.Hp1;
                    }, 2000), "client received Hp1 directive from /open 86_ZU3");

                    // /open 86_ZU3 hp2 -> server pushes Hp2 over UDP!
                    SendCmd("/open 86_ZU3 hp2");
                    check(SpinWait.SpinUntil(() =>
                    {
                        lock (player.SyncRoot)
                            return player.ServerSignals.TryGetValue(sigNamed.Key, out var a) && a == ServerSignalAspect.Hp2;
                    }, 2000), "client received Hp2 directive from /open 86_ZU3 hp2");

                    // /open F1575506 sh1 (unnamed signal by 8-char GUID prefix!) -> server pushes Sh1!
                    SendCmd("/open F1575506 sh1");
                    check(SpinWait.SpinUntil(() =>
                    {
                        lock (player.SyncRoot)
                            return player.ServerSignals.TryGetValue(sigUnnamed.Key, out var a) && a == ServerSignalAspect.Sh1;
                    }, 2000), "client received Sh1 directive from /open F1575506 sh1");

                    // /close 86_ZU3 -> server pushes Hp0 RED!
                    SendCmd("/close 86_ZU3");
                    check(SpinWait.SpinUntil(() =>
                    {
                        lock (player.SyncRoot)
                            return player.ServerSignals.TryGetValue(sigNamed.Key, out var a) && a == ServerSignalAspect.Hp0;
                    }, 2000), "client received Hp0 directive from /close 86_ZU3");

                    // /sigauto 86_ZU3 -> removes manual override
                    SendCmd("/sigauto 86_ZU3");
                    check(runner.Host.InterlockingOf(room)!.ManualOverrides.ContainsKey(sigNamed.Key) == false,
                        "/sigauto cleared manual override");
                }
                finally
                {
                    runner.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }

            // 3. Passing a manually /open-ed signal drops it back to Hp0 without triggering a false SPAD!
            var eng = new InterlockingEngine(Stations, Signals, Sections);
            eng.SetManualAspect(sigNamed.Key, ServerSignalAspect.Hp1);
            var before = BeforeSignal(sigNamed, 25);
            var after = AfterSignal(sigNamed, 15);
            check(eng.Tick(1.0, [new InterlockingTrainInput(50, "Машинист", Br422.Formation, before, 70.61, 15, false, true)], States, "osten").Count == 0,
                "approaching manually opened 86_ZU3");
            check(eng.Directives[sigNamed.Key] == ServerSignalAspect.Hp1, "86_ZU3 stays Hp1 on approach");
            check(eng.Tick(3.0, [new InterlockingTrainInput(50, "Машинист", Br422.Formation, after, 70.61, 15, false, true)], States, "osten").Count == 0,
                "passing manually opened 86_ZU3 does NOT log a SPAD");
            check(eng.Directives[sigNamed.Key] == ServerSignalAspect.Hp0 && !eng.ManualOverrides.ContainsKey(sigNamed.Key),
                "86_ZU3 automatically dropped back to Hp0 behind train nose");

            // 4. Passing a manually /close-d signal MUST trigger SPAD even if auto-route previously reserved a hop!
            var eng2 = new InterlockingEngine(Stations, Signals, Sections);
            check(eng2.Tick(1.0, [new InterlockingTrainInput(51, "Машинист", Br422.Formation, before, 70.61, 15, false, true)], States, "osten", autoRoute: true, autoMaxHops: 2).Count == 0,
                "auto-route reserves 86_ZU3");
            check(eng2.Directives[sigNamed.Key] is ServerSignalAspect.Hp1 or ServerSignalAspect.Hp2, "auto-route opened 86_ZU3");
            eng2.SetManualAspect(sigNamed.Key, ServerSignalAspect.Hp0);
            check(eng2.Directives[sigNamed.Key] == ServerSignalAspect.Hp0, "/close forced 86_ZU3 to Hp0 RED");
            var spads = eng2.Tick(3.0, [new InterlockingTrainInput(51, "Машинист", Br422.Formation, after, 70.61, 15, false, true)], States, "osten", autoRoute: true, autoMaxHops: 2);
            check(spads.Count == 1 && spads[0].Signal == sigNamed.Key,
                "passing /close-d RED signal triggers SPAD even with active auto-route hop");
        });
    }

    private sealed class RecordingTransport(List<(WirePacket, IPEndPoint)> sent) : IUdpTransport
    {
        public void Send(byte[] data, IPEndPoint destination) => sent.Add((PacketCodec.Parse(data), destination));
    }

    private sealed class SpadListenerModule : IServerModule
    {
        private readonly Action<SignalViolationDetected> _onSpad;
        public string Name => "spad-listener";

        public SpadListenerModule(List<SignalViolationDetected> sink) => _onSpad = sink.Add;
        public SpadListenerModule(ConcurrentQueue<SignalViolationDetected> sink) => _onSpad = sink.Enqueue;

        public void Configure(IModuleBuilder builder) =>
            builder.On<SignalViolationDetected>((_, e) => _onSpad(e));
    }
}

internal static class SignalCodecTests
{
    public static void RunAll(Action<string, Action> run, Action<bool, string?> check)
    {
        run("Interlocking: PType.SignalDirective chunked codec & SignalReporter sigset formatting", () =>
        {
            var entries = new SignalDirectiveEntry[80];
            var aspects = new[]
            {
                ServerSignalAspect.Hp0, ServerSignalAspect.Hp1, ServerSignalAspect.Hp2,
                ServerSignalAspect.Vr0, ServerSignalAspect.Vr1, ServerSignalAspect.Vr2,
                ServerSignalAspect.Sh1
            };
            for (int i = 0; i < entries.Length; i++)
                entries[i] = new SignalDirectiveEntry(new SignalId(Guid.NewGuid(), Guid.NewGuid()), aspects[i % aspects.Length]);

            var chunks = PacketCodec.PackSignalDirectives(42, entries, 7, 999);
            check(chunks.Count == 3, $"80 entries split into 3 datagrams (got {chunks.Count})");

            var reassembled = new List<SignalDirectiveEntry>();
            for (int i = 0; i < chunks.Count; i++)
            {
                var wp = PacketCodec.Parse(chunks[i]);
                check(wp.Type == PType.SignalDirective && wp.PlayerId == 7 && wp.Token == 999, "header intact");
                var pkt = PacketCodec.UnpackSignalDirectives(wp.Payload.Span);
                check(pkt.Revision == 42 && pkt.PartIndex == i && pkt.PartTotal == 3, $"chunk {i} metadata");
                reassembled.AddRange(pkt.Entries);
            }
            check(reassembled.Count == entries.Length, "all 80 directives recovered");
            for (int i = 0; i < entries.Length; i++)
                check(reassembled[i] == entries[i], $"entry {i} exact round-trip");

            var map = new Dictionary<SignalId, ServerSignalAspect>
            {
                [entries[0].Signal] = ServerSignalAspect.Hp0,
                [entries[1].Signal] = ServerSignalAspect.Hp1,
                [entries[2].Signal] = ServerSignalAspect.Hp2,
            };
            string cmd = SignalReporter.BuildSigSetCommand("sess1", map);
            check(cmd.StartsWith("sigset sess1 ", StringComparison.Ordinal) &&
                cmd.Contains("/Asp_Hp0_C", StringComparison.Ordinal) &&
                cmd.Contains("/Asp_Hp1_C", StringComparison.Ordinal) &&
                cmd.Contains("/Asp_Hp2_C", StringComparison.Ordinal),
                $"sigset command format: {cmd}");
        });
    }
}
