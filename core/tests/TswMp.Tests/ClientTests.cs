using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SpeedWatch;
using TswMp.Api;
using TswMp.Client;
using TswMp.Core;
using TswMp.Protocol;
using TswMp.Server;

internal static partial class ClientTests
{
    public static void RunAll(Action<string, Action> run, Action<bool, string?> check)
    {
        run("World: joined socket, add, switch readback, rejoin and removal under strict auth",
            () => CheckWorldAsync(check).GetAwaiter().GetResult());
        run("World: concurrent train bindings, saves and follower lookups", () => CheckConcurrentWorld(check));
        run("Replay: password-protected train placement and cleanup",
            () => CheckReplayAsync(check).GetAwaiter().GetResult());
        run("Client: GeoProjection WGS84 Zone 32N, distance and axes", () =>
        {
            var tcSpawn = (51.11733712108, 6.22391471067);
            var osten = (51.2562, 7.1508);
            var farAway = (40.0, -74.0);

            check(GeoProjection.IsTrainingArea(tcSpawn), "TC area");
            check(GeoProjection.IsSurveyed(tcSpawn) && GeoProjection.IsSurveyed(osten), "surveyed areas");
            check(!GeoProjection.IsSurveyed(farAway), "unsurveyed area");

            var initAxis = GeoProjection.InitialAxis("E006B2E642D2A39979B223AED16FCAA4", tcSpawn);
            check(initAxis.HasValue && Math.Abs(initAxis.Value.X - Math.Cos(0.06116)) < 1e-6, "initial axis at spawn");
            check(GeoProjection.InitialAxis("UNKNOWN", tcSpawn) == null, "unknown vehicle has no initial axis");
            check(GeoProjection.InitialAxis("E006B2E642D2A39979B223AED16FCAA4", (tcSpawn.Item1 + 0.001, tcSpawn.Item2)) == null,
                "far sideways returns null");

            double dNorth = GeoProjection.Distance(osten, (osten.Item1 + 0.001, osten.Item2));
            check(dNorth is > 110.5 and < 112.0, $"expected ~111.2m got {dNorth}");

            var parsedAxis = GeoProjection.Axis("copy V1 follow: started (kinematic) fwd=0.998,-0.063", osten);
            check(parsedAxis.HasValue && Math.Abs(double.Hypot(parsedAxis.Value.X, parsedAxis.Value.Y) - 1.0) < 1e-6, "unit axis");
            check(GeoProjection.Axis("copy V1 follow: started fwd=0.1,0.1", osten) == null, "reject non-unit fwd");
            check(GeoProjection.Axis("copy V1 follow: started fwd=1.0,0.0", farAway) == null, "reject unsurveyed axis");
        });

        run("Client: ModMailbox atomic IPC, echo/reply matching and guard", () =>
        {
            string tmp = Path.Combine(Path.GetTempPath(), "tswmp-mailbox-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                var mod = new ModMailbox(tmp);
                check(mod.WriteFile("target-V1.txt", "1 0.000 0.000 100.0\n"), "target write");
                check(File.ReadAllText(Path.Combine(tmp, "target-V1.txt")).StartsWith("1 0.000"), "target content");

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                long seenNum = 0;
                var fakeLua = Task.Run(async () =>
                {
                    string cmdFile = Path.Combine(tmp, "cmd.txt");
                    string logFile = Path.Combine(tmp, "mod.log");
                    while (!cts.IsCancellationRequested)
                    {
                        if (File.Exists(cmdFile))
                        {
                            try
                            {
                                string text = File.ReadAllText(cmdFile).Trim();
                                var parts = text.Split(' ', 2);
                                if (parts.Length == 2 && long.TryParse(parts[0], out long num) && num > seenNum)
                                {
                                    seenNum = num;
                                    string cmd = parts[1];
                                    string reply = cmd.StartsWith("bad")
                                        ? "12:00:00 bad error: invalid command\n"
                                        : $"12:00:00 kinfo: id=ABC class={Br146.ModelClass}\n";
                                    File.AppendAllText(logFile, $"12:00:00 > {num} {cmd}\n{reply}", Encoding.UTF8);
                                }
                            }
                            catch (IOException) { }
                        }
                        await Task.Delay(10, cts.Token);
                    }
                }, cts.Token);

                string? okReply = mod.AskAsync("kinfo ABC", "kinfo: ", 2.0, ct: cts.Token).GetAwaiter().GetResult();
                check(okReply != null && okReply.Contains($"class={Br146.ModelClass}"), "kinfo reply");

                string? errReply = mod.AskAsync("bad cmd", "bad: ", 2.0, ct: cts.Token).GetAwaiter().GetResult();
                check(errReply != null && errReply.Contains("error: invalid command"), "error reply");

                long beforeGuarded = seenNum;
                string? guarded = mod.AskAsync("kinfo SKIP", "kinfo: ", 1.0, guard: () => false, ct: cts.Token).GetAwaiter().GetResult();
                check(guarded == null && seenNum == beforeGuarded, "guard cancelled before writing cmd.txt");

                cts.Cancel();
                try { fakeLua.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        });

        run("Client: CabSync parsing and CabDoorsTracker state machine", () =>
        {
            var vals = new ushort[CabSync.ControlCount];
            Array.Fill(vals, CabSync.Missing);
            vals[0] = 0;      // CabDoor_FL closed
            vals[12] = 5000;  // HeadlightBrightness_F
            vals[32] = 7500;  // Throttle_F
            string csv = string.Join(',', vals);

            var parsed = CabSync.Parse($"12:00:00 cabread: VEH1 {csv}", "VEH1");
            check(parsed != null && parsed[12] == 5000 && parsed[32] == 7500, "cabread parse");
            check(CabSync.Parse($"12:00:00 cabread: OTHER {csv}", "VEH1") == null, "wrong vehicle rejected");

            var near = CabSync.ParseNearby($"12:00:00 cabnear: VEH1/{csv} VEH2/{csv}");
            check(near != null && near.Count == 2 && near["VEH2"][12] == 5000, "cabnear parse");

            var doors = new CabDoorsTracker(vals);
            // Local hand starts opening CabDoor_FL (0 -> 450) and changes headlight (5000 -> 8000)
            var next = (ushort[])vals.Clone();
            next[0] = 450;
            next[12] = 8000;
            var changed = doors.Look(next, now: 10.0);
            check(changed.Count == 2 && changed[0] == 10000 && changed[12] == 8000, "door open & light change detected");

            // Server sends headlight=2500 and door1=10000, while user is actively changing control 12
            var srv = new ushort[CabSync.SharedCount];
            Array.Fill(srv, CabSync.Missing);
            srv[0] = 10000; // already matches seen
            srv[12] = 2500; // conflicts with local pending mine[12]
            srv[13] = 9000; // unseen locally (seen[13] is null) -> ignored
            var want1 = doors.Wanted(srv, new Dictionary<byte, ushort> { [12] = 8000 });
            check(want1.Count == 0, "pending mine suppresses server overwrite");

            var want2 = doors.Wanted(srv, new Dictionary<byte, ushort>());
            check(want2.Count == 1 && want2[12] == 2500, "server value applied once pending cleared");

            doors.Done(want2, now: 10.2);
            // During Settle (<0.6s), bounce back to 8000 must be ignored
            var bounce = (ushort[])next.Clone();
            bounce[12] = 8000;
            check(!doors.Look(bounce, now: 10.5).ContainsKey(12), "settle suppresses bounce");
            // After Click (>1.2s), local change counts again
            check(doors.Look(bounce, now: 12.0).TryGetValue(12, out ushort afterSettle) && afterSettle == 8000, "after click accepted");
        });

        run("Client: Br422Sync parsing, packing, sections and match counting", () =>
        {
            string cabDoorStr = "221221221221221221"; // 6 closed locked doors
            var cd = Br422Sync.ParseCabDoors($"cabdoorread: V1 {cabDoorStr}", "V1");
            check(cd != null && cd.Length == 18 && cd[0] == 2 && cd[2] == 1, "cabdoors parse");

            var visArr = new ushort[Br422.VisualSlotCount];
            Array.Fill(visArr, Br422Sync.VisualMissing);
            visArr[0] = 5000;
            visArr[22] = 1; // bCabLight car 0
            visArr[23] = 0; // bCabLight car 3
            string visStr = string.Join(',', visArr);
            var vis = Br422Sync.ParseVisual($"visualread: V1 {visStr}", "V1");
            check(vis != null && vis[0] == 5000 && vis[22] == 1 && vis[23] == 0, "visual parse");

            var lt = Br422Sync.ParseLights("lightread: V1 10000,0", "V1");
            check(lt != null && lt[0] == 10000 && lt[1] == 0, "lights parse");

            string dstStr = "0411041104110411";
            var dst = Br422Sync.ParseDestination($"destread: V1 {dstStr}", "V1");
            check(dst != null && dst[0] == 4 && dst[1] == 1 && dst[2] == 1, "destination parse");

            string paxStr = "110" + string.Concat(Enumerable.Repeat("221", 22)) + "---";
            var pax = Br422Sync.ParsePassenger($"paxread: V1 {paxStr}", "V1");
            check(pax != null && pax[0] == 1 && pax[2] == 0 && pax[69] == 255, "passenger parse");

            // Round-trip PackValues
            check(Br422Sync.PackValues(Br422StreamKind.Destination, new Br422Sample(dst!)) == dstStr, "pack dest");
            check(Br422Sync.PackValues(Br422StreamKind.Passenger, new Br422Sample(pax!)) == paxStr, "pack pax");
            check(Br422Sync.PackValues(Br422StreamKind.Lights, new Br422Sample(lt!)) == "10000,0", "pack lights");

            // Batched ParseSections with omitted passenger stream '-'
            string reply = $"12:00:00 brread: V1 {cabDoorStr} {visStr} 10000,0 {dstStr} -";
            var secs = Br422Sync.ParseSections(reply, "brread: V1 ", Br422Sync.AllStreams);
            check(secs.Count == 4 && !secs.ContainsKey(Br422StreamKind.Passenger), "batched sections");

            // CountMatches tolerance for visual inputs vs exact bCabLight
            var visRecv = (ushort[])visArr.Clone();
            visRecv[0] = 5001; // within tolerance 1
            visRecv[22] = 0;   // exact lamp mismatch
            int matched = Br422Sync.CountMatches(Br422StreamKind.CabVisual, new Br422Sample(visArr), new Br422Sample(visRecv));
            check(matched == 2, $"expected 2 matched (slot 0 + slot 23), got {matched}");
        });

        run("Client: PeopleSync parsing, carriage mapping and line formatting", () =>
        {
            string tmp = Path.Combine(Path.GetTempPath(), "tswmp-people-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                var mod = new MockModMailbox(tmp);
                var world = new WorldSync(new IPEndPoint(IPAddress.Loopback, 27777), mod, _ => { }, "coop-osten", "Osten");
                var ribbon = Guid.NewGuid();
                world.Trains[42] = new WireTrain(42, "br422", ribbon, 0.5, 0);
                world.Bind(42, ["CAR0", "CAR1", "CAR2", "CAR3"]);

                var reading = PeopleSync.Parse("15 CAR2 12.5 -4.0 80.0 90.5 1000.0 2000.0 300.0 45.0 1 1 HeadA HairB end");
                check(reading != null && reading.Seq == 15 && reading.Vehicle == "CAR2" && reading.Pose == Pose.Sitting && reading.Gender == Gender.Female, "parse reading");
                check(PeopleSync.Parse("15 CAR2 12.5 -4.0 80.0 90.5 1000.0 2000.0 300.0 45.0 1 2 HeadA HairB end") == null, "reject invalid gender 2");

                var (net, car) = PeopleSync.Carriage("CAR2", world);
                check(net == 42 && car == 2, "carriage index");

                var person = PeopleSync.BuildPerson(reading!, world);
                check(person != null && person.Net == 42 && person.Car == 2 && Math.Abs(person.X - 12.5) < 1e-6, "inside train coords");
                check(PeopleSync.VehicleAt(person!, world) == "CAR2", "vehicle_at reverse lookup");

                var onFoot = PeopleSync.Parse("16 - 0 0 0 0 1234.5 5678.9 100.0 180.0 0 1 - - end");
                var footPerson = PeopleSync.BuildPerson(onFoot!, world);
                check(footPerson != null && footPerson.Net == 0 && Math.Abs(footPerson.X - 1234.5) < 1e-6, "on-foot ground coords");

                var known = new Dictionary<uint, (double, WirePerson)>
                {
                    [7] = (100.0, person! with { Name = "Иван" }),
                };
                var formatted = PeopleSync.FormatLines(known, world, now: 100.5, _ => "deadbeef0011223344556677");
                check(formatted.Count == 1 && formatted[0].StartsWith("7 15 CAR2 12.5 -4.0 80.0 90.5 1 1 HeadA HairB deadbeef"),
                    "people.txt format: " + (formatted.FirstOrDefault() ?? ""));
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        });

        run("Client: ChatHudBridge train labels, formatting and queue cap", () =>
        {
            check(ChatHudBridge.TrainLabel($"net:1|{Br422.ModelClass}") == "BR 422", "BR 422 label");
            check(ChatHudBridge.TrainLabel("net:2|RVM_TTC_BR146_2_C") == "BR 146", "BR 146 label");
            check(ChatHudBridge.TrainLabel("net:2|RVM_BR146.2_C") == "BR 146.2", "BR 146.2 label");
            check(ChatHudBridge.TrainLabel("net:3|Class66_C") == "Class 66", "Class 66 label");
            check(ChatHudBridge.TrainLabel("net:4|SD40-2_C") == "SD40-2", "SD40-2 label");
            check(ChatHudBridge.TrainLabel("spectator|none") == "", "spectator blank");

            string tmp = Path.Combine(Path.GetTempPath(), "tswmp-chat-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                var mod = new MockModMailbox(tmp);
                var world = new WorldSync(new IPEndPoint(IPAddress.Loopback, 27777), mod, _ => { }, "coop-osten", "Osten");
                var emitted = new List<string>();
                var conv = new ChatConversation(world, parts => emitted.Add(string.Join('|', parts)), "Тестер");

                conv.Submit("/r");
                check(emitted.Last().StartsWith("N|warn|"), "empty /r rejected");
                conv.Submit("line1\nline2");
                check(emitted.Last().StartsWith("N|warn|"), "multiline rejected");
                conv.Submit("hello offline");
                check(emitted.Last().StartsWith("N|warn|"), "offline rejected");

                // Test display of M, A (/me), R (/r), J (join)
                using var dummyPeer = new UdpClientPeer(new IPEndPoint(IPAddress.Loopback, 27777));
                lock (dummyPeer.SyncRoot)
                    dummyPeer.Roster[5] = ("Борис", $"net:1|{Br422.ModelClass}");

                conv.Display(dummyPeer, new ChatPagePacket(1, 0, false, 2, 8, 1, 5, ChatEventKind.Text, "Борис", "/me машет"));
                check(emitted.Any(e => e.StartsWith("S|2|8|")), "status emitted");
                check(emitted.Last().StartsWith("A|5|"), "/me emits A");

                conv.Display(dummyPeer, new ChatPagePacket(2, 0, false, 2, 8, 2, 5, ChatEventKind.Text, "Борис", "/r отправляюсь"));
                check(emitted.Last().StartsWith("R|5|") && emitted.Last().EndsWith("|" + ChatHudBridge.Encode("BR 422")), "/r emits R with train label");

                conv.Display(dummyPeer, new ChatPagePacket(3, 0, false, 2, 8, 3, 5, ChatEventKind.Join, "Борис", ""));
                check(emitted.Last().EndsWith("|1"), "join emits J with 1");

                // System / server module replies (sender = uint.MaxValue) must render as info/warn notices, never overflow
                conv.Display(dummyPeer, new ChatPagePacket(4, 0, false, 2, 8, 4, WireChatRoom.SystemSenderId, ChatEventKind.Text, "SignalDispatch", "Рядом: 134(Hp1)"));
                check(emitted.Last() == "N|info|" + ChatHudBridge.Encode("Рядом: 134(Hp1)"), "system reply emits N|info");
                conv.Display(dummyPeer, new ChatPagePacket(5, 0, false, 2, 8, 5, WireChatRoom.SystemSenderId, ChatEventKind.Text, "SignalDispatch", "[SPAD] Поезд net:1 проехал красный 134"));
                check(emitted.Last() == "N|warn|" + ChatHudBridge.Encode("[SPAD] Поезд net:1 проехал красный 134"), "SPAD system alert emits N|warn");
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        });

        run("Client: LateJoin.Interpolate and SignalReporter parsing/diff", () =>
        {
            var samples = new List<(double, double)> { (10.0, 100.0), (10.2, 104.0), (11.0, 120.0) };
            var mid = LateJoin.Interpolate(samples, 10.1);
            check(mid.HasValue && Math.Abs(mid.Value - 102.0) < 1e-6, "linear interpolation");
            check(LateJoin.Interpolate(samples, 10.5) == null, "gap > 0.45s rejected");
            check(LateJoin.Interpolate(samples, 9.9) == null, "out of range rejected");

            string r1 = GuidWire.ToHexUpper(Guid.NewGuid());
            string g1 = GuidWire.ToHexUpper(Guid.NewGuid());
            var (rows, names) = SignalReporter.ParseSignals($"signals: {r1}/{g1}/Clear/1/0/0/P1 -");
            check(rows.Count == 1 && rows[0].Aspect == "Clear" && names[rows[0].Key] == "P1", "parse signals");

            var ours = new Dictionary<SignalId, WireSignal> { [rows[0].Key] = rows[0] };
            var theirs = new Dictionary<SignalId, WireSignal> { [rows[0].Key] = rows[0] with { Aspect = "Stop" } };
            var (shared, diff) = SignalReporter.SignalDifference(ours, theirs);
            check(shared == 1 && diff.Count == 1 && diff[0] == rows[0].Key, "signal diff detected");
        });

        run("Client: DriveRecorder and DriveComparator JSONL round-trip", () =>
        {
            string tmp = Path.Combine(Path.GetTempPath(), "tswmp-drive-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                using var rec = new DriveRecorder();
                string? path = rec.Start(tmp, _ => { }, "guest", "Иван", "Osten", "coop-osten", 0);
                check(path != null && File.Exists(path), "recording file created");
                rec.Note("rtt", [12.0], atMs: 1000.0);
                rec.Note("rx", [2u, 1u, 990.0, 0.0, 51.25620, 7.15080, 0.0], atMs: 1000.0);
                rec.Note("rx", [2u, 2u, 1090.0, 0.0, 51.25620, 7.15080, 0.0], atMs: 1100.0);
                rec.Note("copy", [2u, "net:1", "V1", 51.25620, 7.15080, 0.0, 0.0], atMs: 1050.0);
                rec.Note("say", ["12:00:00 connected to the server"], atMs: 1060.0);
                rec.Stop();

                var loaded = DriveComparator.Load(path!);
                var samples = DriveComparator.Compare(loaded);
                check(samples.Count == 1 && Math.Abs(samples[0].AlongM) < 0.01, "drive sample matched within 1 cm");
                var sw = new StringWriter();
                int code = DriveComparator.RunCli([path!], sw);
                check(code == 0 && sw.ToString().Contains("RESULT: within the limits"), "comparator CLI passed");
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        });

        run("Client: End-to-end loopback (TswMp.Client + FleetManager <-> Embedded C# UdpServerHost)", () =>
        {
            string tmp = Path.Combine(Path.GetTempPath(), "tswmp-e2e-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                var logs = new ConcurrentQueue<string>();
                var opts = new ClientOptions
                {
                    Serve = true,
                    Bind = "127.0.0.1",
                    Port = 0, // ephemeral OS port
                    Route = "Osten",
                    RunDirectory = tmp,
                    Kinematic = true,
                };

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var runner = EmbeddedServerRunner.Start(opts, tmp, m => logs.Enqueue(m));
                try
                {
                    // Also add SpeedWatch module to verify custom modules work in embedded --serve mode
                    runner.Host.RoomManager.AddModuleFactory(() => new SpeedWatchModule());
                    var ep = new IPEndPoint(IPAddress.Loopback, runner.BoundPort);

                    // 1. Register a BR 422 train on the server via TrainPut
                    var ribbon = Guid.NewGuid();
                    var wireTrain = new WireTrain(101, Br422.Formation, ribbon, 0.25, 0);
                    using (var setupUdp = new UdpClient())
                    {
                        var putBody = PacketCodec.PackString("coop-osten").Concat(PacketCodec.PackTrain(wireTrain)).ToArray();
                        var putPkt = PacketCodec.Build(PType.TrainPut, putBody);
                        setupUdp.Send(putPkt, putPkt.Length, ep);
                    }
                    Thread.Sleep(120);
                    check(runner.Host.KeptTrainCount("coop-osten") == 1, "server stored train net:101");

                    // 2. Connect Driver A and Observer B (both real UdpClientPeer)
                    string formA = Br422Sync.Formation(101);
                    using var driverA = new UdpClientPeer(ep);
                    var welcomeA = driverA.JoinAsync(new HelloPacket("Аня", "coop-osten", "Osten", formA, "", 1111), 2.0, cts.Token).GetAwaiter().GetResult();
                    check(welcomeA.PlayerCount == 1 && driverA.Pid > 0, "driver A joined");

                    var modB = new MockModMailbox(tmp);
                    string vehB = "42200000000000000000000000000001";
                    modB.OnCommand = cmd =>
                    {
                        if (cmd.StartsWith($"kinfo {vehB}")) return $"12:00:00 kinfo: id={vehB} class={Br422.ModelClass}";
                        if (cmd.StartsWith($"kadd {vehB}")) return $"12:00:00 copy {vehB} follow: started (kinematic) fwd=1.0,0.0";
                        if (cmd.StartsWith($"kdrop {vehB}")) return $"12:00:00 kdrop: done {vehB}";
                        return null;
                    };

                    var pos = (51.25620, 7.15080);
                    var apiB = new MockTelemetryApi(pos, 0.0);
                    var worldB = new WorldSync(ep, modB, _ => { }, "coop-osten", "Osten");
                    worldB.Trains[101] = wireTrain;
                    worldB.Bind(101, [vehB, "42200000000000000000000000000002", "42200000000000000000000000000003", "42200000000000000000000000000004"]);

                    var helloB = new HelloPacket("Борис", "coop-osten", "Osten", "spectator|none", "", 2222);
                    var linkB = new ConnectionLink(ep, helloB, _ => { });
                    worldB.Link = linkB;
                    var linkTask = Task.Run(() => linkB.KeepAsync(cts.Token));

                    // Wait for linkB to connect
                    SpinWait.SpinUntil(() => linkB.Client != null, 3000);
                    var peerB = linkB.Client ?? throw new Exception("observer B did not join");
                    check(peerB.Pid > 0, "observer B joined");

                    // 3. Start FleetManager on B
                    var fleetB = new FleetManager(linkB, modB, apiB, null, opts, worldB, m => logs.Enqueue(m));
                    var fleetCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                    var fleetTask = Task.Run(() => fleetB.RunAsync(fleetCts.Token));

                    // 4. Driver A sends 3 motion frames + BR 422 lights + person + chat
                    for (int i = 0; i < 3; i++)
                    {
                        driverA.SendState(new TrainStatePacket(0, 0, i * 0.01, pos.Item1, pos.Item2,
                            0, 0, 0, 0, 0, 0, 0.0f, 0, 0, 0, TrainMotionFlags.None), GameClock.MonotonicSeconds());
                        Thread.Sleep(70);
                    }
                    driverA.SendLights(101, 10000, 2500);
                    driverA.SendDestinations(101, [5, 1, 1, 5, 1, 1, 5, 1, 1, 5, 1, 1]);
                    driverA.SendPerson(new WirePerson(1, 101, 0, 10, 20, 30, 90f, Pose.Sitting, Gender.Female, "Head1", "Hair1"));

                    // Wait for FleetManager to arm kadd and write target-<vehB>.txt
                    bool armedAndFed = SpinWait.SpinUntil(() =>
                        modB.WrittenFiles.ContainsKey($"target-{vehB}.txt") &&
                        modB.CommandsSent.Any(c => c.StartsWith($"kadd {vehB}")), 3500);
                    check(armedAndFed, "FleetManager armed kadd and wrote target file");

                    // Check BR 422 equipment & person arrived on peerB
                    bool eqArrived = SpinWait.SpinUntil(() =>
                    {
                        lock (peerB.SyncRoot)
                            return peerB.Lights.TryGetValue(driverA.Pid, out var lt) && lt.Values[0] == 10000 &&
                                   peerB.Destinations.TryGetValue(driverA.Pid, out var ds) && ds.Values[0] == 5 &&
                                   peerB.People.Count > 0;
                    }, 2000);
                    check(eqArrived, "BR 422 lights, destinations and person synced to peer B");

                    // 5. Chat broadcast + slash command (/help)
                    var pageSend = driverA.ChatSyncAsync(0, 1, "Привет от C# клиента!", ct: cts.Token).GetAwaiter().GetResult();
                    check(pageSend.Online == 2, "chat online count == 2");

                    ChatPagePacket? receivedMsg = null;
                    ulong cursorB = 0;
                    for (int i = 0; i < 6; i++)
                    {
                        var p = peerB.ChatSyncAsync(cursorB, ct: cts.Token).GetAwaiter().GetResult();
                        cursorB = p.EventId;
                        if (p.Kind == ChatEventKind.Text && p.Text == "Привет от C# клиента!") { receivedMsg = p; break; }
                    }
                    check(receivedMsg != null && receivedMsg.Name == "Аня", "peer B received Cyrillic chat");

                    // Advance driver A past prior events and wait out chat rate limit (0.65s) before /help
                    ulong cursorA = pageSend.EventId;
                    for (int i = 0; i < 4; i++)
                    {
                        var drain = driverA.ChatSyncAsync(cursorA, ct: cts.Token).GetAwaiter().GetResult();
                        cursorA = drain.EventId;
                        if (drain.Kind == ChatEventKind.None) break;
                    }
                    Thread.Sleep(700);
                    var helpResp = driverA.ChatSyncAsync(cursorA, 2, "/help", ct: cts.Token).GetAwaiter().GetResult();
                    check(helpResp.Kind == ChatEventKind.Text && helpResp.Sender == WireChatRoom.SystemSenderId &&
                          helpResp.Text.Contains("/speed"), "slash /help returned SpeedWatch command privately");
                    // Peer B must not receive A's private /help reply
                    var afterHelpB = peerB.ChatSyncAsync(cursorB, ct: cts.Token).GetAwaiter().GetResult();
                    check(afterHelpB.Kind == ChatEventKind.None, "private /help reply not leaked to peer B");

                    // 6. Shut down fleet and verify clean kdrop was issued
                    fleetCts.Cancel();
                    try { fleetTask.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
                    check(modB.CommandsSent.Any(c => c.StartsWith($"kdrop {vehB}")), "clean kdrop sent on shutdown");

                    cts.Cancel();
                    try { linkTask.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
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
    }

    private sealed class MockModMailbox(string runDir) : IModMailbox
    {
        public string RunDirectory { get; } = runDir;
        public ConcurrentDictionary<string, string> WrittenFiles { get; } = new(StringComparer.Ordinal);
        public ConcurrentQueue<string> CommandsSent { get; } = new();
        public Func<string, string?>? OnCommand { get; set; }

        public long LogSize() => 0;
        public string ReadLogSince(long offset) => "";

        public bool WriteFile(string name, string text)
        {
            WrittenFiles[name] = text;
            return true;
        }

        public Task<string?> AskAsync(string command, string expect, double timeoutSeconds = 3.0,
            Func<bool>? guard = null, CancellationToken ct = default)
        {
            if (guard != null && !guard()) return Task.FromResult<string?>(null);
            CommandsSent.Enqueue(command);
            return Task.FromResult(OnCommand?.Invoke(command));
        }
    }

    private sealed class MockTelemetryApi((double Lat, double Lon) pos, double vel) : IGameTelemetryApi
    {
        public bool HasApiKey() => true;
        public Task<(double Lat, double Lon)?> PositionAsync(string vehicle, CancellationToken ct = default) => Task.FromResult<(double, double)?>(pos);
        public Task<double?> VelocityAsync(string vehicle, CancellationToken ct = default) => Task.FromResult<double?>(vel);
        public Task<((double Lat, double Lon)? Pos, double? Velocity, double PositionAtSeconds)> ReadAsync(string vehicle, CancellationToken ct = default) =>
            Task.FromResult<((double, double)?, double?, double)>((pos, vel, GameClock.MonotonicSeconds()));
    }
}
