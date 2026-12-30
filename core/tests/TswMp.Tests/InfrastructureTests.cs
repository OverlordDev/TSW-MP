using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Net;
using System.Text;
using SpeedWatch;
using TswMp.Api;
using TswMp.Core;
using TswMp.Protocol;
using TswMp.Server;

internal static class InfrastructureTests
{
    public static void RunAll(Action<string, Action> run, Action<bool, string?> check, Action<Action> throws)
    {
        var a = new PlayerId(1);
        var b = new PlayerId(2);
        var track = new RailPosition(Guid.Parse("0D29429D404ADD67B7736B969A212B25"), 0.5, 0);

        run("BR422 full profile: doors, cab doors, lights, destinations, visuals and expiry", () =>
        {
            var room = new ServerRoom(new RoomInfo("osten", "Osten"));
            int paxEvents = 0, cabDoorEvents = 0, lightEvents = 0, destEvents = 0, cabEvents = 0;
            room.AddModule(new TestMod("br422watch", m =>
            {
                m.On<PassengerDoorsUpdated>((_, _) => paxEvents++);
                m.On<CabDoorsUpdated>((_, _) => cabDoorEvents++);
                m.On<ExteriorLightsUpdated>((_, _) => lightEvents++);
                m.On<DestinationsUpdated>((_, _) => destEvents++);
                m.On<CabUpdated>((_, _) => cabEvents++);
            }));
            room.Start();
            room.Join(a, "Driver");
            var tid = new TrainId(3424803695u);
            check(room.RegisterTrain(tid, Br422.Formation, track), "register br422");
            var lease = room.ClaimDriver(a, tid)!.Value;
            check(room.ReportMotion(lease, new TrainMotion(10, 0, 0, track, new GeoPosition(51.254, 7.149))), "motion");

            var pax = ImmutableArray.CreateRange(Enumerable.Repeat(DoorState.Secured, 24));
            pax = pax.SetItem(3, new DoorState(DoorPosition.Open, DoorPosition.Open, DoorLockState.Unlocked));
            check(room.ReportPassengerDoors(lease, new DoorSnapshot(10, Br422.PassengerDoorProfile, pax)), "pax doors");
            check(room.Trains[tid].PassengerDoors.ReadPassengerDoor(0, Br422DoorSlot.FR)?.IsOpen == true, "door FR open");
            check(room.Trains[tid].PassengerDoors.ReadPassengerDoor(0, Br422DoorSlot.FL)?.IsSecured == true, "door FL secured");

            var cabDoors = ImmutableArray.CreateRange(Enumerable.Repeat(DoorState.Secured, 6));
            cabDoors = cabDoors.SetItem(0, new DoorState(DoorPosition.Open, DoorPosition.Open, DoorLockState.Unlocked));
            check(room.ReportCabDoors(lease, new DoorSnapshot(10, Br422.CabDoorProfile, cabDoors)), "cab doors");
            check(room.Trains[tid].CabDoors.ReadCabDoor(0, Br422CabDoorSlot.Saloon)?.IsOpen == true, "saloon open");

            var lights = new ExteriorLightState(10, Br422.ExteriorLightProfile, [5000, 10000]);
            check(room.ReportExteriorLights(lease, lights), "lights");
            check(room.Trains[tid].ExteriorLights.ReadHeadlights(0) == 0.5 &&
                  room.Trains[tid].ExteriorLights.ReadHeadlights(3) == 1.0, "read headlights");

            var dests = new DestinationState(10, Br422.DestinationProfile, [
                new(7, true, true), new(7, true, true), new(7, true, true), new(7, true, true)
            ]);
            check(room.ReportDestinations(lease, dests), "dests");
            check(room.Trains[tid].Destinations.ReadDestination(2)?.DestinationId == 7, "dest car 2");

            var vis = new CabState(10, ImmutableDictionary<CabField, ushort>.Empty
                .Add(Br422.Field(0, Br422VisualControl.CabLight), 5000)
                .Add(Br422.Field(0, Br422VisualControl.CabLightState), 1));
            check(room.ReportDriverCab(lease, vis), "br422 visuals");
            check(room.Trains[tid].DriverCab.ReadVisual(0, Br422VisualControl.CabLight) == 0.5, "visual knob");
            check(room.Trains[tid].DriverCab.IsCabLightOn(0) == true, "cab light on");

            // Invalid lamp value (> 1) must be rejected
            var badVis = new CabState(11, ImmutableDictionary<CabField, ushort>.Empty
                .Add(Br422.Field(0, Br422VisualControl.CabLightState), 2));
            check(room.ReportMotion(lease, new TrainMotion(11, 0, 0)), "motion 11");
            check(!room.ReportDriverCab(lease, badVis), "reject lamp=2");

            check(paxEvents == 1 && cabDoorEvents == 1 && lightEvents == 1 && destEvents == 1 && cabEvents == 1, "all events");

            // Expiry clears all live driver equipment snapshots
            for (int i = 0; i < 14; i++) room.Advance();
            check(room.Trains[tid] is { Motion: null, DriverCab: null, PassengerDoors: null, CabDoors: null, ExteriorLights: null, Destinations: null }, "expired");
        });

        run("Extended signals, stations, permissions, chat filter, services and timers", () =>
        {
            var svc = new SampleService();
            int filterBlocked = 0, arrivedCount = 0, departedCount = 0, envCount = 0, timerRan = 0, permEvents = 0;
            var room = new ServerRoom(new RoomInfo("osten", "Osten"));
            room.AddModule(new TestMod("infra", m =>
            {
                m.RegisterService(svc);
                m.Command("ping", (s, ctx) =>
                {
                    s.Log.Info("ping called");
                    s.Storage.Set("last", ctx.Sender.Name);
                    s.Schedule(2, srv =>
                    {
                        timerRan++;
                        srv.SendMessage(ctx.Sender.Id, "pong " + srv.Storage.Get("last"));
                    });
                }, permission: null, description: "Ping test", usage: "/ping", "p");
                m.OnChatFilter((_, ctx) =>
                {
                    if (ctx.Text.Contains("spam")) { filterBlocked++; return ChatFilterAction.Suppress; }
                    return ChatFilterAction.Allow;
                });
                m.On<TrainArrivedAtPlatform>((_, _) => arrivedCount++);
                m.On<TrainDepartedPlatform>((_, _) => departedCount++);
                m.On<EnvironmentChanged>((_, _) => envCount++);
                m.On<PlayerPermissionsChanged>((_, _) => permEvents++);
            }));
            room.AddModule(new TestMod("consumer", m =>
            {
                m.On<ServerStarted>((s, _) => check(s.GetService<SampleService>() == svc, "service lookup"));
            }));
            room.Start();
            room.DrainOutput();
            room.Join(a, "Алиса", new PeerId(777), false, "net:1|RVM");

            check(room.GrantPermission(a, "dispatch.signal") && room.HasPermission(a, "dispatch.signal"), "grant");
            check(room.RevokePermission(a, "dispatch.signal") && !room.HasPermission(a, "dispatch.signal"), "revoke");
            check(permEvents == 2, "perm events");

            // Alias /p runs /ping and schedules 2 ticks later
            check(room.Execute(a, "/p") == CommandResult.Executed, "alias /p");
            var logOut = room.DrainOutput();
            check(logOut.OfType<ModuleLogEntry>().Any(l => l.Text == "ping called"), "module log");
            room.Advance();
            check(timerRan == 0, "not yet tick 1");
            room.Advance();
            check(timerRan == 1, "ran tick 2");
            check(room.DrainOutput().OfType<Message>().Single().Text == "pong Алиса", "timer msg + storage");

            // Chat filter suppresses spam
            check(!room.ReceiveChat(a, "buy spam now") && filterBlocked == 1, "spam suppressed");
            check(room.ReceiveChat(a, "привет всем"), "clean chat allowed");

            // Extended signal with Ribbon + RouteIndex + Occupation + AxleCount
            var sigKey = new SignalKey(a, Guid.NewGuid(), Guid.NewGuid());
            check(room.ObserveSignal(sigKey, "Asp_Hp1_C", 1, 0, routeIndex: 0, SignalOccupation.Occupied, axleCount: 4), "ext signal");
            check(room.Signals[sigKey] is { RouteIndex: 0, Occupation: SignalOccupation.Occupied, AxleCount: 4 }, "ext signal fields");
            check(!room.ObserveSignal(sigKey, "Asp_Hp0_C", 2, 0, routeIndex: -1, SignalOccupation.Clear, axleCount: 0), "invalid signal meta");

            // Stations & environment
            var tid = new TrainId(42);
            room.RegisterTrain(tid, Br422.Formation, track);
            var plat = new PlatformInfo("Wuppertal-Barmen Platform 3", "Wuppertal-Barmen", "3", 210, track);
            check(room.ReportStationState(tid, new TrainStationState(track, new PlatformVisit(plat, PlatformSide.Right, 90), null, true)), "station state");
            check(room.NotifyPlatformArrival(tid, plat, PlatformSide.Right), "arrival");
            check(room.NotifyPlatformDeparture(tid, plat), "departure");
            check(arrivedCount == 1 && departedCount == 1, "station events");

            var env = new WorldEnvironment(new WorldTime(180, 18 * 3600 + 35 * 60), new WeatherState(Clouds: 0.8f, Precipitation: 0.5f));
            check(room.SetEnvironment(env) && envCount == 1 && room.Environment == env, "environment");
        });

        run("Scheduled callback rollback on exception", () =>
        {
            int ran = 0;
            var room = new ServerRoom(new RoomInfo("demo", "Osten"));
            room.AddModule(new TestMod("faulty", m =>
            {
                m.Command("boom", (s, _) =>
                {
                    s.Schedule(1, _ => ran++);
                    throw new InvalidOperationException("boom");
                });
            }));
            room.Start();
            room.Join(a, "A");
            check(room.Execute(a, "/boom") == CommandResult.HandlerFailed, "failed");
            room.DrainOutput();
            room.Advance();
            check(ran == 0, "staged schedule rolled back");
        });

        run("Reserved WorldRequests validate cleanly", () =>
        {
            var reqs = new List<PendingRequest>();
            var room = new ServerRoom(new RoomInfo("demo", "Osten"));
            var sigId = new SignalId(Guid.NewGuid(), Guid.NewGuid());
            var tid = new TrainId(55);
            room.AddModule(new TestMod("res", m =>
            {
                m.Command("all", (s, _) =>
                {
                    s.Request(new SetDestination(tid, null, 12, true, true));
                    s.Request(new SetExteriorLights(tid, 0, 5000));
                    s.Request(new SetCabDoor(tid, 0, 0, true, false));
                    s.Request(new SetEnvironment(Weather: new WeatherState(Fog: 0.4f)));
                    s.Request(new SetRouteReservation(sigId, 0, tid));
                    s.Request(new TriggerHorn(tid, 0, 400));
                    s.Request(new KickPlayer(b, "afk"));
                });
            }));
            room.Start();
            room.Join(a, "Admin");
            room.Join(b, "Guest");
            room.RegisterTrain(tid, Br422.Formation, track);
            check(room.Execute(a, "/all") == CommandResult.Executed, "exec reserved");
            reqs.AddRange(room.DrainOutput().OfType<PendingRequest>());
            check(reqs.Count == 7, "all 7 reserved requests queued");
        });

        run("Blake2s RFC 7693 vectors and GuidWire big-endian parity", () =>
        {
            // Python hashlib.blake2s(b'', digest_size=16).hexdigest() -> 69217a3079908094e11121d042354a7c (first 16B of BLAKE2s-128!)
            // Wait: digest_size=16 has parameter block byte 0 = 0x10, distinct from BLAKE2s-256!
            // Verify RFC 7693 BLAKE2s-256("abc") = 508c5e8c327c14e2e1a72ba34eeb452f37458b209ed63a294d999b4c86675982
            Span<byte> h32 = stackalloc byte[32];
            Blake2s.Hash("abc"u8, h32);
            check(Convert.ToHexString(h32) == "508C5E8C327C14E2E1A72BA34EEB452F37458B209ED63A294D999B4C86675982", "BLAKE2s-256 abc");

            var g = Guid.ParseExact("586AB51C42BB0AAEEFDEC6AAEC813600", "N");
            var bytes = GuidWire.ToBigEndianBytes(g);
            check(Convert.ToHexString(bytes) == "586AB51C42BB0AAEEFDEC6AAEC813600", "big-endian guid write");
            check(GuidWire.Read(bytes) == g, "big-endian guid read");
        });

        run("Protocol binary codec round-trips for core and BR 422 packets", () =>
        {
            var hello = new HelloPacket("Вова", "coop-osten", "Osten", "net:3424803695|RVM_WPH_DB_BR422_Cab_Base_C", "pw", 9988776655UL);
            var hp = PacketCodec.Parse(PacketCodec.Build(PType.Hello, PacketCodec.PackHello(hello)));
            var h2 = PacketCodec.UnpackHello(hp.Payload.Span);
            check(h2 == hello, "hello roundtrip");

            var st = new TrainStatePacket(42, 123456, -747.3, 51.254, 7.149, 0.1f, 169.5f, 0f, 100f, 0f, 0f, -14.5f, 0.6f, 0f, -1,
                TrainMotionFlags.Horn | TrainMotionFlags.Headlights);
            var stBytes = PacketCodec.PackTrainState(st);
            check(stBytes.Length == 71 && PacketCodec.UnpackTrainState(stBytes) == st, "state 71B roundtrip");

            var wt = new WireTrain(3424803695u, "br422", track.Ribbon, 0.2897, 0);
            var trPkts = PacketCodec.PackTrains([wt]);
            var trParsed = PacketCodec.UnpackTrains(PacketCodec.Parse(trPkts[0]).Payload.Span);
            check(trParsed.Count == 1 && trParsed[0] == wt, "trains roundtrip");

            var sig = new WireSignal(track.Ribbon, Guid.NewGuid(), "Asp_Hp1_C", 0, 2, 4);
            var sigBytes = PacketCodec.PackSignals(7, [sig]);
            var (sSeq, sRows) = PacketCodec.UnpackSignals(sigBytes);
            check(sSeq == 7 && sRows[sig.Key] == sig, "signals roundtrip");

            var person = new WirePerson(3, 3424803695u, 2, 10.5, -20.0, 95.0, 90f, Pose.Sitting, Gender.Male, "CH_M_White02", "Male_Hair_Buzzcut");
            var p2 = PacketCodec.UnpackPerson(PacketCodec.PackPerson(person));
            check(p2 == person, "person roundtrip");
        });

        run("UdpServerHost end-to-end: 2 players, BR422 relay, slash commands, strict auth, persistence", () =>
        {
            var sent = new List<(byte[] Data, IPEndPoint Dest)>();
            var transport = new CapturingTransport(sent);
            double now = 100.0;
            string tmpDir = Path.Combine(Path.GetTempPath(), "tswmp-test-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(tmpDir);
            try
            {
                var cfg = new ServerConfig
                {
                    TrainsStorePath = Path.Combine(tmpDir, "trains.json"),
                    StorageDirectory = Path.Combine(tmpDir, "storage"),
                    StrictAuth = true,
                    PermissionsByName = new(StringComparer.OrdinalIgnoreCase) { ["Саша"] = ["dispatch.limit"] },
                };
                var rm = new RoomManager(new FileModuleStorageFactory(cfg.StorageDirectory))
                    .AddModuleFactory(() => new CoreUtilityModule())
                    .AddModuleFactory(() => new SpeedWatchModule());
                var host = new UdpServerHost(cfg, transport, rm, clock: () => now);

                var ep1 = new IPEndPoint(IPAddress.Loopback, 50001);
                var ep2 = new IPEndPoint(IPAddress.Loopback, 50002);

                // Strict auth blocks unauthenticated TRAIN_PUT
                var train = new WireTrain(3424803695u, "br422", track.Ribbon, 0.3, 0);
                var putBody = PacketCodec.PackString("coop-osten").Concat(PacketCodec.PackTrain(train)).ToArray();
                host.HandleDatagram(PacketCodec.Build(PType.TrainPut, putBody), ep1);
                check(sent.Any(s => PacketCodec.Parse(s.Data).Type == PType.Error), "strict auth blocks unauth train_put");
                sent.Clear();

                // Both players join
                host.HandleDatagram(PacketCodec.Build(PType.Hello,
                    PacketCodec.PackHello(new("Маша", "coop-osten", "Osten", $"net:{train.Net}|{Br422.ModelClass}", "", 101UL))), ep1);
                var w1 = PacketCodec.Parse(sent.Single(s => s.Dest.Equals(ep1) && PacketCodec.Parse(s.Data).Type == PType.Welcome).Data);
                uint pid1 = BinaryPrimitives.ReadUInt32LittleEndian(w1.Payload.Span[..4]);
                uint tok1 = BinaryPrimitives.ReadUInt32LittleEndian(w1.Payload.Span.Slice(4, 4));

                host.HandleDatagram(PacketCodec.Build(PType.Hello,
                    PacketCodec.PackHello(new("Саша", "coop-osten", "Osten", "spectator|none", "", 202UL))), ep2);
                var w2 = PacketCodec.Parse(sent.Single(s => s.Dest.Equals(ep2) && PacketCodec.Parse(s.Data).Type == PType.Welcome).Data);
                uint pid2 = BinaryPrimitives.ReadUInt32LittleEndian(w2.Payload.Span[..4]);
                uint tok2 = BinaryPrimitives.ReadUInt32LittleEndian(w2.Payload.Span.Slice(4, 4));
                sent.Clear();

                var wrongRoom = PacketCodec.PackString("other").Concat(PacketCodec.PackTrain(train)).ToArray();
                host.HandleDatagram(PacketCodec.Build(PType.TrainPut, wrongRoom), ep1);
                check(host.KeptTrainCount("other") == 0 && sent.Any(s => PacketCodec.Parse(s.Data).Type == PType.Error),
                    "membership is scoped to the joined room");
                sent.Clear();
                var empty = ProtocolConstants.EmptyDigest;
                host.HandleDatagram(ClientCodec.PackSwitchWatch("coop-osten", 202, 1, 0, SwitchGateReason.Wait,
                    empty, empty, empty, new Dictionary<Guid, WireSwitchEntry>()), ep1);
                check(sent.Count == 1 && PacketCodec.Parse(sent[0].Data).Type == PType.Error,
                    "a switch report must match the installation that joined");
                sent.Clear();

                // Authenticated ep1 registers BR 422 train
                host.HandleDatagram(PacketCodec.Build(PType.TrainPut, putBody), ep1);
                check(sent.Any(s => PacketCodec.Parse(s.Data).Type == PType.Trains), "trains reply");
                sent.Clear();

                // Driver sends STATE (30 m/s = 108 km/h) -> claims lease, broadcasts snapshot to ep2
                var st = new TrainStatePacket(1, 1000, 12.5, 51.25, 7.15, 0, 0, 0, 0, 0, 0, 30f, 0.5f, 0, 1, TrainMotionFlags.Headlights);
                host.HandleDatagram(PacketCodec.Build(PType.State, PacketCodec.PackTrainState(st), pid1, tok1), ep1);
                host.Tick();
                check(sent.Any(s => s.Dest.Equals(ep2) && PacketCodec.Parse(s.Data).Type == PType.Snapshot), "snapshot sent");
                sent.Clear();

                // Dispatcher Саша sends /limit 100 via CHAT_SYNC -> SpeedWatch broadcasts limit!
                byte[] MakeChatAsk(ulong q, ulong cur, uint num, string txt)
                {
                    var tb = Encoding.UTF8.GetBytes(txt);
                    var b = new byte[20 + tb.Length];
                    BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(0, 8), q);
                    BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(8, 8), cur);
                    BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16, 4), num);
                    tb.CopyTo(b, 20);
                    return b;
                }
                host.HandleDatagram(PacketCodec.Build(PType.ChatSync, MakeChatAsk(1, 0, 1, "/limit 100"), pid2, tok2), ep2);
                // Poll chat on ep1 until we see SpeedWatch broadcast
                ulong cursor1 = 0;
                var seenTexts = new List<string>();
                for (int i = 0; i < 6; i++)
                {
                    sent.Clear();
                    host.HandleDatagram(PacketCodec.Build(PType.ChatSync, MakeChatAsk((ulong)(10 + i), cursor1, 0, ""), pid1, tok1), ep1);
                    var pagePkt = PacketCodec.Parse(sent.Single().Data);
                    check(pagePkt.Type == PType.ChatPage, "chat page");
                    var ps = pagePkt.Payload.Span;
                    ulong evId = BinaryPrimitives.ReadUInt64LittleEndian(ps.Slice(15, 8));
                    byte kind = ps[27];
                    if (kind == 0) break;
                    cursor1 = evId;
                    var (_, off) = PacketCodec.UnpackString(ps, 28);
                    seenTexts.Add(Encoding.UTF8.GetString(ps[off..]));
                }
                check(seenTexts.Any(t => t.Contains("100")), "SpeedWatch broadcast received in chat");

                // BR 422 destination board relayed to ep2 AND recorded in ServerRoom
                var destPayload = new byte[9 + 12];
                BinaryPrimitives.WriteUInt32LittleEndian(destPayload.AsSpan(0, 4), 1);
                BinaryPrimitives.WriteUInt32LittleEndian(destPayload.AsSpan(4, 4), train.Net);
                destPayload[8] = 1;
                for (int c = 0; c < 4; c++) { destPayload[9 + c * 3] = 9; destPayload[10 + c * 3] = 1; destPayload[11 + c * 3] = 1; }
                sent.Clear();
                host.HandleDatagram(PacketCodec.Build(PType.DestinationReport, destPayload, pid1, tok1), ep1);
                check(sent.Any(s => s.Dest.Equals(ep2) && PacketCodec.Parse(s.Data).Type == PType.DestinationState), "dest relayed");
                var coreRoom = host.RoomManager.Find("coop-osten")!;
                check(coreRoom.Trains[new TrainId(train.Net)].Destinations.ReadDestination(0)?.DestinationId == 9, "dest in core room");

                // Verify persistence wrote trains.json
                check(File.Exists(cfg.TrainsStorePath), "trains.json written");
                host.Stop();
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        });

        run("ModuleLoader discovers SpeedWatch.dll via AssemblyLoadContext", () =>
        {
            string swDir = Path.GetDirectoryName(typeof(SpeedWatchModule).Assembly.Location)!;
            var loaded = ModuleLoader.LoadFromDirectory(swDir);
            var swEntry = loaded.FirstOrDefault(m => m.ModuleType.Name == nameof(SpeedWatchModule));
            check(swEntry != null, "found SpeedWatchModule");
            var instance = swEntry!.Factory();
            check(instance.Name == "SpeedWatch", "instantiated SpeedWatch");
            var room = new ServerRoom(new RoomInfo("dyn", "Osten")).AddModule(instance);
            room.Start();
            room.Join(a, "Driver");
            check(room.Execute(a, "/speed") == CommandResult.Executed, "dynamic module command works");
        });

        run("StopTracker dwell and departure timing", () =>
        {
            var tracker = new StopTracker();
            check(tracker.Update(1.0, 5.0, "P3") == null, "moving");
            check(tracker.Update(1.5, 0.0, "P3") == null, "dwell start");
            check(tracker.Update(2.1, 0.0, "P3") == null, "dwell 0.6s");
            check(tracker.Update(2.7, 0.0, "P3") == null, "dwell 1.2s");
            check(tracker.Update(3.3, 0.0, "P3") == null, "dwell 1.8s");
            var arr = tracker.Update(3.6, 0.0, "P3");
            check(arr is { IsArrival: true, PlatformMarker: "P3" }, "arrived at 2.1s");
            check(tracker.Update(4.0, 2.0, null) == null, "exit start");
            var dep = tracker.Update(4.6, 5.0, null);
            check(dep is { IsArrival: false, PlatformMarker: "P3" }, "departed after 0.6s");
        });
    }

    private sealed class SampleService { }

    private sealed class TestMod(string name, Action<IModuleBuilder> cfg) : IServerModule
    {
        public string Name => name;
        public void Configure(IModuleBuilder builder) => cfg(builder);
    }

    private sealed class CapturingTransport(List<(byte[] Data, IPEndPoint Dest)> sink) : IUdpTransport
    {
        public void Send(byte[] data, IPEndPoint destination) => sink.Add((data, destination));
    }
}
