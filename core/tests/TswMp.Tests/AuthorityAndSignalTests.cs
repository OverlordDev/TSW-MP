using System.Net;
using System.Text.Json;
using TswMp.Api;
using TswMp.Client;
using TswMp.Core;
using TswMp.Protocol;
using TswMp.Server;

internal static class AuthorityAndSignalTests
{
    private static readonly SignalId TestSignal = new(
        GuidWire.ParseHex32(new string('A', 32)),
        GuidWire.ParseHex32(new string('B', 32)));
    private static readonly Guid TestSwitch = GuidWire.ParseHex32(new string('C', 32));

    public static void RunAll(Action<string, Action> run, Action<bool, string?> check)
    {
        run("AuthorityBoard: fail-closed, stop boundary, conflicts, reverse and expiry", () =>
        {
            var board = new AuthorityBoard();
            var states = new Dictionary<Guid, byte> { [TestSwitch] = 1 };
            var revs = new Dictionary<Guid, uint> { [TestSwitch] = 7 };
            var free = new Dictionary<string, uint?> { ["block-a"] = null };

            check(board.Aspect(TestSignal, 10.0) == "Asp_Hp0_C", "red before grant");
            check(board.Check(17, 120.0, 10.1, states, revs, free, 10.1).Decision == AuthorityDecision.Hold, "hold before grant");

            var g1 = board.Grant(17, TestSignal, 0, 100.0, 200.0, 1, ["block-a"], states, states, revs, free, 10.0, 10.0);
            check(g1.Decision == AuthorityDecision.Allow, "grant allowed");
            check(board.Aspect(TestSignal, 10.1, states, revs, free, 10.1) == "Asp_Hp1_C", "green with valid grant");
            check(board.Check(17, 199.999, 10.1, states, revs, free, 10.1).Decision == AuthorityDecision.Allow, "inside boundary");
            var crossed = board.Check(17, 200.001, 10.1, states, revs, free, 10.1);
            check(crossed.Decision == AuthorityDecision.Violation && crossed.Reason == "passed server stop boundary", "stop violation");

            // Fail-closed checks: switch changed, rev changed, block occupied, stale snapshot
            check(board.Check(17, 150.0, 10.1, new Dictionary<Guid, byte> { [TestSwitch] = 0 }, revs, free, 10.1).Decision == AuthorityDecision.Hold, "switch mismatch");
            check(board.Check(17, 150.0, 10.1, states, new Dictionary<Guid, uint> { [TestSwitch] = 8 }, free, 10.1).Decision == AuthorityDecision.Hold, "rev mismatch");
            check(board.Check(17, 150.0, 10.1, states, revs, new Dictionary<string, uint?> { ["block-a"] = 18 }, 10.1).Decision == AuthorityDecision.Hold, "block occupied");
            check(board.Check(17, 150.0, 10.1, states, revs, free, 8.9).Decision == AuthorityDecision.Hold, "stale snapshot");

            // Conflicting block & switch reservations
            var conflictBlock = board.Grant(18, TestSignal, 0, 100.0, 200.0, 1, ["block-a"],
                new Dictionary<Guid, byte>(), states, revs, free, 10.0, 10.0);
            check(conflictBlock.Decision == AuthorityDecision.Hold && conflictBlock.Reason == "block reserved", "block reserved");

            var freeB = new Dictionary<string, uint?> { ["block-b"] = null };
            var conflictSw = board.Grant(18, TestSignal, 0, 100.0, 200.0, 1, ["block-b"],
                states, states, revs, freeB, 10.0, 10.0);
            check(conflictSw.Decision == AuthorityDecision.Hold && conflictSw.Reason == "switch locked by another route", "switch locked");
            check(board.LockedSwitches(10.1)[TestSwitch] == 1, "locked switches map");

            // Reverse grant + expiry
            var revBoard = new AuthorityBoard();
            check(revBoard.Grant(17, TestSignal, 0, 300.0, 200.0, -1, ["block-a"], states, states, revs, free, 10.0, 10.0).Decision == AuthorityDecision.Allow, "reverse grant");
            check(revBoard.Check(17, 250.0, 10.1, states, revs, free, 10.1).Decision == AuthorityDecision.Allow, "reverse inside");
            check(revBoard.Check(17, 199.0, 10.1, states, revs, free, 10.1).Decision == AuthorityDecision.Violation, "reverse past stop");
            check(revBoard.Check(17, 250.0, 12.0, states, revs, free, 12.0).Decision == AuthorityDecision.Hold, "expired grant");
            check(revBoard.Aspect(TestSignal, 12.0) == "Asp_Hp0_C", "expired returns red");
            check(revBoard.Grant(17, TestSignal, 0, 100.0, 200.0, 1, ["block-a"], states, states, revs, free, 10.0, 10.0, enabled: false).Decision == AuthorityDecision.Hold, "disabled rejected");
        });

        run("UdpServerHost: authority blocks movement past stop boundary and ignores client green", () =>
        {
            double now = 100.0;
            var sent = new List<(byte[] Data, IPEndPoint Dest)>();
            var host = new UdpServerHost(
                new ServerConfig { MaxPlayers = 8 },
                new RecordingTransport(sent),
                clock: () => now);

            var board = host.EnableAuthority("room");
            var driverEp = new IPEndPoint(IPAddress.Loopback, 51001);
            var obsEp = new IPEndPoint(IPAddress.Loopback, 51002);

            // Register train net:17
            var train = new WireTrain(17, "train", GuidWire.ParseHex32(new string('A', 32)), 0.5, 0);
            host.HandleDatagram(PacketCodec.Build(PType.TrainPut,
                PacketCodec.PackString("room").Concat(PacketCodec.PackTrain(train)).ToArray()), driverEp);

            // Join driver and observer
            host.HandleDatagram(PacketCodec.Build(PType.Hello, PacketCodec.PackHello(new("driver", "room", "Osten", "net:17|train", "", 101))), driverEp);
            host.HandleDatagram(PacketCodec.Build(PType.Hello, PacketCodec.PackHello(new("observer", "room", "Osten", "spectator|none", "", 102))), obsEp);
            var wDrv = ClientCodec.UnpackWelcome(PacketCodec.Parse(sent.First(s => s.Dest.Equals(driverEp) && PacketCodec.Parse(s.Data).Type == PType.Welcome).Data).Payload.Span);

            // Client reports green signal -> still MUST fail closed (no snapshot/grant)
            var sigRow = new WireSignal(TestSignal.Ribbon, TestSignal.Id, "Asp_Hp1_C", 0, 0, 0);
            host.HandleDatagram(PacketCodec.Build(PType.SignalReport, PacketCodec.PackSignals(1, [sigRow]), wDrv.Pid, wDrv.Token), driverEp);
            sent.Clear();
            host.HandleDatagram(PacketCodec.Build(PType.State,
                PacketCodec.PackTrainState(new(1, 1000, 150.0, 51.0, 7.0, 0, 0, 0, 0, 0, 0, 5.0f, 0, 0, 0, TrainMotionFlags.None)),
                wDrv.Pid, wDrv.Token), driverEp);
            var holdErr = sent.Where(s => s.Dest.Equals(driverEp)).Select(s => PacketCodec.Parse(s.Data)).LastOrDefault(p => p.Type == PType.Error);
            check(holdErr.Type == PType.Error && ClientCodec.UnpackError(holdErr.Payload.Span).Code == ErrCode.AuthorityHold,
                "client green cannot grant authority");

            // Publish snapshot + grant [100..200]
            var swStates = new Dictionary<Guid, byte> { [TestSwitch] = 1 };
            var swRevs = new Dictionary<Guid, uint> { [TestSwitch] = 7 };
            var blocks = new Dictionary<string, uint?> { ["block-a"] = null };
            host.PublishAuthoritySnapshot("room", swStates, swRevs, blocks, now);
            check(board.Grant(17, TestSignal, 0, 100.0, 200.0, 1, ["block-a"], swStates, swStates, swRevs, blocks, now, now).Decision == AuthorityDecision.Allow,
                "board granted");

            // Inside boundary -> accepted and broadcast on Tick
            sent.Clear();
            host.HandleDatagram(PacketCodec.Build(PType.State,
                PacketCodec.PackTrainState(new(2, 1100, 150.0, 51.0, 7.0, 0, 0, 0, 0, 0, 0, 5.0f, 0, 0, 0, TrainMotionFlags.None)),
                wDrv.Pid, wDrv.Token), driverEp);
            host.Tick();
            var snap1 = sent.Where(s => s.Dest.Equals(obsEp)).Select(s => PacketCodec.Parse(s.Data)).LastOrDefault(p => p.Type == PType.Snapshot);
            check(snap1.Type == PType.Snapshot && ClientCodec.UnpackSnapshots(snap1.Payload.Span)[0].State.Pos0 == 150.0,
                "inside boundary broadcast");

            // Past stop boundary (200.1) -> rejected with AuthorityHold and NOT broadcast
            sent.Clear();
            host.HandleDatagram(PacketCodec.Build(PType.State,
                PacketCodec.PackTrainState(new(3, 1200, 200.1, 51.0, 7.0, 0, 0, 0, 0, 0, 0, 5.0f, 0, 0, 0, TrainMotionFlags.None)),
                wDrv.Pid, wDrv.Token), driverEp);
            var violErr = sent.Where(s => s.Dest.Equals(driverEp)).Select(s => PacketCodec.Parse(s.Data)).LastOrDefault(p => p.Type == PType.Error);
            check(violErr.Type == PType.Error && ClientCodec.UnpackError(violErr.Payload.Span) == (ErrCode.AuthorityHold, "passed server stop boundary"),
                "stop boundary violation error");
            host.Tick();
            var snap2 = sent.Where(s => s.Dest.Equals(obsEp)).Select(s => PacketCodec.Parse(s.Data)).LastOrDefault(p => p.Type == PType.Snapshot);
            check(snap2.Type == PType.Snapshot && ClientCodec.UnpackSnapshots(snap2.Payload.Span)[0].State.Pos0 == 150.0,
                "observer still sees 150.0, never 200.1");
        });

        run("ReplayBot: recording round-trip and fleet validation", () =>
        {
            string tmp = Path.Combine(Path.GetTempPath(), "tswmp-replay-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                string f1 = Path.Combine(tmp, "one.jsonl");
                string f2 = Path.Combine(tmp, "two.jsonl");
                var r1 = Guid.NewGuid();
                var r2 = Guid.NewGuid();
                var rows1 = new List<ReplayBot.ReplayRow>
                {
                    new(0.0, "net:7|RVM_TTC_BR146_C", 0.0, 51.256, 7.150, 0.0f),
                    new(0.2, "net:7|RVM_TTC_BR146_C", 1.5, 51.25601, 7.150, 7.5f),
                    new(0.4, "net:7|RVM_TTC_BR146_C", 2.0, 51.25602, 7.150, 0.0f),
                };
                var meta1 = new ReplayBot.ReplayMeta("br146", "Osten", "RVM_TTC_BR146_C", 7,
                    new(r1, 0.1, 0), new(r1, 0.2, 0));
                var meta2 = new ReplayBot.ReplayMeta("br422", "Osten", Br422.ModelClass, 9,
                    new(r2, 0.3, 1), new(r2, 0.4, 1));
                ReplayBot.WriteRecording(f1, rows1, meta1);
                ReplayBot.WriteRecording(f2, rows1, meta2);

                var (loadedRows, loadedMeta) = ReplayBot.LoadRecording(f1);
                check(loadedRows.Count == 3 && loadedMeta != null && loadedMeta.Net == 7 && loadedMeta.Route == "Osten",
                    "recording round-trip");

                var fleet = ReplayBot.ParseFleetRecords([$"7={f1}", $"9={f2}"], "Osten");
                check(fleet.Count == 2 && fleet[7].Meta.Train == "br146" && fleet[9].Meta.Train == "br422",
                    "valid 2-train fleet parsed");

                bool rejectedSingle = false;
                try { ReplayBot.ParseFleetRecords([$"7={f1}"], "Osten"); }
                catch (ArgumentException) { rejectedSingle = true; }
                check(rejectedSingle, "fleet requires at least 2 trains");

                bool rejectedRoute = false;
                try { ReplayBot.ParseFleetRecords([$"7={f1}", $"9={f2}"], "TrainingCentre"); }
                catch (ArgumentException) { rejectedRoute = true; }
                check(rejectedRoute, "wrong route rejected");
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        });
    }

    public static void RunOsten(Action<string, Action> run, Action<bool, string?> check)
    {
        run("SignalCatalogue + PassengerGeometry + GrantAuthority on real Osten data", () =>
        {
            string? mod = ClientOptions.FindModRoot();
            check(mod != null, "mod folder found");
            string dataDir = Path.Combine(mod!, "data");
            string stationsPath = Path.Combine(dataDir, "wuppertal-stations.json");
            string signalsPath = Path.Combine(dataDir, "wuppertal-signals.json");
            string switchesPath = Path.Combine(dataDir, "wuppertal-drive-switches.json");
            string geomPath = Path.Combine(dataDir, "br422-geometry.json");
            check(File.Exists(stationsPath) && File.Exists(signalsPath) && File.Exists(switchesPath) && File.Exists(geomPath),
                "Osten data files present");

            var stations = StationIndex.Load(stationsPath);
            var catalogue = SignalCatalogue.Load(signalsPath, stations);
            var geom = PassengerGeometry.Load(geomPath);

            // Parse drive switches fixture
            var switchStates = new Dictionary<Guid, byte>();
            using (var swDoc = JsonDocument.Parse(File.ReadAllText(switchesPath)))
            {
                foreach (var prop in swDoc.RootElement.GetProperty("states").EnumerateObject())
                    if (GuidWire.TryParseHex32(prop.Name, out var g))
                        switchStates[g] = (byte)prop.Value.GetInt32();
            }

            // 1. Known Osten signals in order
            var origin = new RailPosition(GuidWire.ParseHex32("E95BB462453832B2BFD6A3AEC595507B"), 0.427211, 0);
            var first = catalogue.NextSignal(origin, limit: 3000.0);
            check(first != null && first.Signal.SignalIdText == "146" && Math.Abs(first.DistanceM - 230.9) <= 0.2,
                $"expected signal 146 @ 230.9m, got {first?.Signal.SignalIdText} @ {first?.DistanceM}");

            var turnoutPath = stations.RouteFor(switchStates);
            var afterFirst = stations.Advance(origin, 250.0, turnoutPath)!.Value;
            var second = catalogue.NextSignal(afterFirst, turnoutPath, 3000.0);
            check(second != null && second.Signal.SignalIdText == "F_354" && Math.Abs(second.DistanceM - 892.2) <= 0.3,
                $"expected F_354 @ 892.2m, got {second?.Signal.SignalIdText} @ {second?.DistanceM}");

            // 2. Unknown fork terminates walk cleanly
            var forkPt = new RailPosition(GuidWire.ParseHex32("BB8DA68746CCED1D05265BA35BA6F88B"), 0.999, 0);
            check(catalogue.NextSignal(forkPt, limit: 100.0) == null, "unknown fork returns null");

            // 3. CompatibleRoutes on F_354 selects ONLY route 4 to P_303
            var sigF354 = catalogue.GetSignal(
                GuidWire.ParseHex32("3A97EF1141DC265746DFF5985F3A75E3"),
                GuidWire.ParseHex32("C10945464A7F8BF58DF78EA3C9BAB157"))!;
            var matches = catalogue.CompatibleRoutes(sigF354, switchStates);
            check(matches.Count == 1 && matches[0].Route.Index == 4 &&
                  matches[0].Route.NextSignal == GuidWire.ParseHex32("5F7C52F74F8E26254AC5B29F449C0F86"),
                "confirmed turnouts select route 4 to P_303");

            // 4. UdpServerHost.GrantAuthority derives exact stop boundary and rejects bad routes/speeds
            double now = 500.0;
            var srv = new UdpServerHost(new ServerConfig(), new RecordingTransport([]),
                stations: stations, clock: () => now, signalCatalogue: catalogue, passengerGeometry: geom);
            var board = srv.EnableAuthority("room");
            var route4 = matches[0].Route;
            var revs = route4.Junctions.ToDictionary(g => g, _ => 4u);
            var occ = route4.Sections.ToDictionary(s => s, _ => (uint?)null, StringComparer.Ordinal);
            srv.PublishAuthoritySnapshot("room", switchStates, revs, occ, now);

            check(srv.GrantAuthority("room", 18, sigF354.Key, 0, afterFirst, 100.0, 0.0, 1).Decision == AuthorityDecision.Hold,
                "incompatible route 0 rejected");
            var okGrant = srv.GrantAuthority("room", 17, sigF354.Key, 4, afterFirst, 100.0, 0.0, 1);
            check(okGrant.Decision == AuthorityDecision.Allow, "route 4 granted");
            check(Math.Abs(board.Grants[17].StopM - (100.0 + 892.2 - 50.0)) <= 0.3, "derived braking margin stop boundary");
            check(board.Aspect(sigF354.Key, now + 0.1, switchStates, revs, occ, now) == "Asp_Hp1_C", "signal shows green");
            check(srv.GrantAuthority("room", 18, sigF354.Key, 4, afterFirst, 100.0, 55.0, 1).Decision == AuthorityDecision.Hold,
                "too fast rejected");
            check(srv.GrantAuthority("room", 18, sigF354.Key, 4, afterFirst, 100.0, 0.0, 0).Decision == AuthorityDecision.Hold,
                "invalid travel sign rejected");

            // 5. PassengerGeometry positions on a real Wuppertal platform
            var samplePlat = stations.PlatformsByMarker.Values.First();
            var cars = geom.Positions(stations, samplePlat.Centre);
            check(cars.Length == 4 && cars[0].Number == 1 && cars[3].Number == 4, "4 BR 422 cars computed");
        });

        run("TrackSectionIndex: real Wuppertal split lookup is conservative at boundaries", () =>
        {
            string? mod = ClientOptions.FindModRoot();
            check(mod != null, "mod folder found");
            string path = Path.Combine(mod!, "data", "wuppertal-track-sections.json");
            check(File.Exists(path), "exported Wuppertal section data present");
            var index = TrackSectionIndex.Load(path);
            check(index.Package == "Wuppertal" && index.RailCount == 5502, "complete Wuppertal rail map loaded");

            Guid ribbon = GuidWire.ParseHex32("3A97EF1141DC265746DFF5985F3A75E3");
            Guid before = GuidWire.ParseHex32("5738C3884429E460C881D28B5090A9A8");
            Guid after = GuidWire.ParseHex32("C51976E347729257AB6DF79D6419AA08");
            double split = 0.10784372687339783;
            var boundary = index.SectionsAt(new RailPosition(ribbon, split, 0));
            check(boundary != null && boundary.Count == 2 && boundary.Contains(before) && boundary.Contains(after),
                "F_354 lies on split and conservatively maps both adjacent sections");
            var inside = index.SectionsAt(new RailPosition(ribbon, split + 1e-5, 0));
            check(inside != null && inside.Count == 1 && inside.Contains(after), "point past split maps to next section only");
            check(index.SectionsAt(new RailPosition(Guid.Empty, split, 0)) == null, "unknown rail fails closed");
            check(index.SectionsAt(new RailPosition(ribbon, double.NaN, 0)) == null, "invalid position fails closed");

            var stations = StationIndex.Load(Path.Combine(mod!, "data", "wuppertal-stations.json"));
            double twentyMetres = 20.0 / stations.RailLength(ribbon);
            var trainSections = index.SectionsUnderTrain(stations,
                new RailPosition(ribbon, split + twentyMetres, 0), 40.0);
            check(trainSections != null && trainSections.Contains(before) && trainSections.Contains(after),
                "known 40m consist crossing split occupies both sections");
            check(index.SectionsUnderTrain(stations,
                new RailPosition(ribbon, split + twentyMetres, 0), 20_000.0) == null,
                "uncovered or out-of-range train length fails closed");
        });
    }

    private sealed class RecordingTransport(List<(byte[] Data, IPEndPoint Dest)> sent) : IUdpTransport
    {
        public void Send(byte[] data, IPEndPoint destination) => sent.Add((data, destination));
    }
}
