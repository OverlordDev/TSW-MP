using System.Globalization;
using System.Net;
using System.Text.Json;
using TswMp.Api;
using TswMp.Client;
using TswMp.Core;
using TswMp.Protocol;
using TswMp.Server;

internal static partial class ShadowTests
{
    private static readonly string Root = ClientOptions.FindModRoot()!;
    private static string Data(string name) => Path.Combine(Root, "data", $"wuppertal-{name}");
    private static readonly StationIndex Stations = StationIndex.Load(Data("stations.json"));
    private static readonly SignalCatalogue Signals = SignalCatalogue.Load(Data("signals.json"), Stations);
    private static readonly TrackSectionIndex Sections = TrackSectionIndex.Load(Data("track-sections.json"));
    private static readonly Dictionary<Guid, byte> States = ReadSwitches();
    private static readonly Dictionary<(string, Guid), Guid> PathMap = Stations.RouteFor(States);
    private static readonly RailPosition Origin = new(GuidWire.ParseHex32("E95BB462453832B2BFD6A3AEC595507B"), .427211, 0);
    private static RailPosition At(double metres) => Stations.Advance(Origin, metres, PathMap)!.Value;
    private static readonly IPEndPoint Driver = new(IPAddress.Loopback, 51021);
    private static readonly IPEndPoint Observer = new(IPAddress.Loopback, 51022);

    private static Dictionary<Guid, byte> ReadSwitches()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Data("drive-switches.json")));
        return doc.RootElement.GetProperty("states").EnumerateObject()
            .ToDictionary(p => GuidWire.ParseHex32(p.Name), p => p.Value.GetByte());
    }

    private sealed class Scenario : IUdpTransport
    {
        public double Now = 100;
        public readonly UdpServerHost Host;
        public readonly List<(WirePacket Packet, IPEndPoint Endpoint)> Sent = [];
        public readonly List<string> Logs = [];
        public readonly Dictionary<Guid, byte> Layout = new(States);
        private readonly byte[] _digest = PacketCodec.SwitchDigest(States.ToDictionary(p => p.Key, p => new WireSwitchEntry(p.Value, 0)));
        private readonly string _formation;
        private readonly (uint Pid, uint Token) _driver;
        private ulong _query;
        private ulong _challenge;
        private uint _sequence;
        public ServerRoom Room => Host.RoomManager.Find("room")!;
        public ShadowReport Report => Host.ShadowStatus("room")!;
        public ShadowTrainDecision Verdict => Report.Trains.Single(x => x.Net == 17);
        public void Send(byte[] data, IPEndPoint destination) => Sent.Add((PacketCodec.Parse(data), destination));

        public Scenario(bool enabled = true, bool bind = true, bool observe = false,
            string formation = "br422", RailPosition? initial = null, SignalCatalogue? signals = null)
        {
            _formation = formation;
            var config = new ServerConfig { AuthorityShadow = enabled, ClientTimeoutSeconds = 10000 };
            if (formation == "br146") config.ShadowTrainLengthsM[formation] = 20;
            Host = new UdpServerHost(config, this, stations: Stations, signalCatalogue: signals ?? Signals,
                trackSectionIndex: Sections, clock: () => Now, log: Logs.Add);
            if (bind) Host.BindSwitchHost("room", 101, () => Layout.Keys.ToArray(), () => (_digest, Layout));
            Put(17, initial ?? At(250), formation);
            _driver = Join(Driver, $"net:17|{(formation == "br422" ? Br422.ModelClass : Br146.ModelClass)}", 101);
            if (observe) Join(Observer, "spectator|none", 101);
            if (bind) { Watch(); Watch(); }
        }

        public (uint, uint) Join(IPEndPoint ep, string tag, ulong node)
        {
            Host.HandleDatagram(PacketCodec.Build(PType.Hello,
                PacketCodec.PackHello(new("user" + ep.Port, "room", "Osten", tag, "", node))), ep);
            var reply = Sent.Last(s => s.Packet.Type == PType.Welcome && s.Endpoint.Equals(ep));
            var w = ClientCodec.UnpackWelcome(reply.Packet.Payload.Span);
            return (w.Pid, w.Token);
        }

        private static WireTrain Train(uint net, RailPosition p, string form) =>
            new(net, form, p.Ribbon, p.Fraction, p.Direction);

        public void Put(uint net, RailPosition p, string form = "br422") =>
            Host.HandleDatagram(PacketCodec.Build(PType.TrainPut,
                [.. PacketCodec.PackString("room"), .. PacketCodec.PackTrain(Train(net, p, form))]), Driver);

        public void Watch(ulong node = 101)
        {
            var proof = PacketCodec.SwitchDigest(new Dictionary<Guid, WireSwitchEntry>());
            Host.HandleDatagram(ClientCodec.PackSwitchWatch("room", node, ++_query, _challenge,
                SwitchGateReason.Applied, proof, _digest, ProtocolConstants.EmptyDigest,
                new Dictionary<Guid, WireSwitchEntry>()), Driver);
            _challenge = PacketCodec.UnpackSwitchStatusBody(Sent.Last(s => s.Packet.Type == PType.SwitchStatus)
                .Packet.Payload.Span).Challenge;
        }

        public void DriverPacket(PType type, byte[] body) =>
            Host.HandleDatagram(PacketCodec.Build(type, body, _driver.Pid, _driver.Token), Driver);

        public void Move(double position, float speed, RailPosition? reference = null, double? fixDistance = null)
        {
            DriverPacket(PType.State, PacketCodec.PackTrainState(
                new(++_sequence, 0, position, 0, 0, 0, 0, 0, 0, 0, 0, speed, 0, 0, 0, TrainMotionFlags.None)));
            if (reference is { } point)
                DriverPacket(PType.RailFix, PacketCodec.PackRailFix(new(Train(17, point, _formation), _sequence, fixDistance ?? position)));
            Host.Tick();
        }
    }

    public static void RunAll(Action<string, Action> run, Action<bool, string?> check)
    {
        RunDoubleSlips(run, check);
        run("Shadow: opt-in only, no host layout means HOLD without blocking UDP", () =>
        {
            check(!ServerConfig.ParseArgs([]).AuthorityShadow && !ClientOptions.ParseArgs([]).AuthorityShadow &&
                ServerConfig.ParseArgs(["--authority-shadow"]).AuthorityShadow &&
                ClientOptions.ParseArgs(["--serve", "--authority-shadow"]).AuthorityShadow, "opt-in CLI");
            var off = new Scenario(enabled: false);
            off.Move(10, 5, At(250));
            check(off.Host.ShadowStatus("room") == null && off.Host.Authorities.Count == 0, "disabled by default");
            var s = new Scenario(bind: false, observe: true);
            s.Move(25, 10, At(250));
            s.Sent.Clear();
            s.Move(26, 10);
            check(s.Verdict.Decision == "HOLD" && s.Report.HoldReason == "no host switch layout", "no host");
            check(s.Sent.All(x => x.Packet.Type != PType.Error) && s.Host.Authorities.Count == 0, "no real HOLD");
            var snap = s.Sent.Last(x => x.Endpoint.Equals(Observer) && x.Packet.Type == PType.Snapshot);
            check(ClientCodec.UnpackSnapshots(snap.Packet.Payload.Span).Single().State.Pos0 == 26, "observer gets updated position");
        });

        run("Shadow: F_354 approach, no log spam, no real switch lock", () =>
        {
            var s = new Scenario();
            s.Move(10, 0, At(250));
            var d = s.Verdict;
            check(d is { Decision: "ALLOW", Signal: "F_354", RouteIndex: 4 } &&
                Math.Abs(d.StopDistanceM!.Value - 842.2) < 0.3, $"F_354 decision {d}");
            check(d.ReservedSections!.Length >= 5 && d.ReservedSwitches!.Length >= 1, "approach and exit protected");
            int logged = s.Logs.Count;
            s.Move(11, 1);
            check(s.Logs.Count == logged && s.Verdict.SignalDistanceM < d.SignalDistanceM, "distance updates quietly");
            string status = JsonSerializer.Serialize(s.Host.BuildStatusSnapshot("room"));
            check(status.Contains("authorityShadow") && status.Contains("F_354") && !status.Contains("Token"), "safe status");
            Guid id = GuidWire.ParseHex32("EC894FB748F410E936D44CB97DA7E8E7");
            byte changed = (byte)(1 - States[id]);
            var changes = new Dictionary<Guid, WireSwitchEntry> { [id] = new(changed, 0) };
            s.Host.HandleDatagram(PacketCodec.Build(PType.SwitchPut,
                [.. PacketCodec.PackString("room"), .. BitConverter.GetBytes(7UL), .. PacketCodec.PackSwitchRows(changes)]), Driver);
            s.Host.Tick();
            check(s.Room.Switches[id].Position == changed && s.Host.Authorities.Count == 0, "switch accepted");
            check(s.Verdict.Decision == "HOLD" && s.Verdict.ReservedSections == null, "no leftover grants");
        });

        run("Shadow: no silent green on stale positions, mismatched layout or owner disconnect", () =>
        {
            var s = new Scenario(observe: true);
            s.Move(100, 10, At(250));
            s.Now += .7;
            s.Host.Tick();
            check(s.Verdict.Reason.Contains("stale motion"), "state expired");
            s.Now += 2.4;
            s.Move(108, 15);
            check(s.Verdict.Reason.Contains("stale rail fix"), "fix expired");
            s.Move(109, 5, At(259));
            check(s.Verdict.Decision == "ALLOW", "new fix");
            var id = s.Layout.Keys.First();
            s.Layout[id] ^= 1;
            s.Host.Tick();
            check(s.Verdict.Decision == "HOLD" && s.Report.HoldReason!.Contains("confirmed states"), "bad digest");
            s.Layout.Remove(id);
            s.Host.Tick();
            check(s.Verdict.Decision == "HOLD", "partial layout");
            s.Layout[id] = States[id];
            s.Now += 1;
            s.Move(115, 5, At(265));
            check(s.Verdict.Reason.Contains("Stale"), "expired switch gate");
            s.Watch(); s.Watch();
            s.DriverPacket(PType.Bye, []);
            s.Host.Tick();
            check(s.Verdict.Reason == "no verified parked position" && s.Verdict.OccupiedSections.Length == 0,
                "no snap to spawn after disconnect");
        });

        run("Shadow: occupied route, split tail, unknown length, conflicting drivers and removal", () =>
        {
            var s = new Scenario();
            s.Put(18, At(1162));
            s.Move(0, 0, At(250));
            check(s.Report.Trains.Single(t => t.Net == 18).OccupiedSections.Length >= 2, "tail spans F_354");
            check(s.Verdict.Decision == "HOLD" && s.Verdict.Reason.Contains("occupied"), $"occupied {s.Verdict}");
            s.Put(18, At(1162), ProtocolConstants.GoneFormation);
            s.Put(19, At(1182), "unknown");
            s.Host.Tick();
            check(s.Verdict.Decision == "HOLD" && s.Verdict.Reason.Contains("unknown train length"), "unknown blocks grant");
            s.Put(19, At(1182), ProtocolConstants.GoneFormation);
            s.Host.Tick();
            check(s.Verdict.Decision == "ALLOW" && s.Report.Trains.Length == 1, "gone ignored");
            s.Join(Observer, "net:17|br422", 101);
            s.Host.Tick();
            check(s.Verdict.Reason.Contains("conflicting driver"), "two owners");
        });

        run("Shadow: two confirmed drivers cannot reserve a shared section twice", () =>
        {
            // Two independent approaches to synthetic signals sharing a conflicting route section.
            var points = Stations.PlatformsByMarker.Values.Select(p => p.Centre)
                .Where(p => Stations.RailLength(p.Ribbon) > 200).Select(p => p with { Fraction = .40, Direction = 0 })
                .DistinctBy(p => p.Ribbon).ToArray();
            var chosen = new List<RailPosition>();
            var blocks = new HashSet<Guid>();
            foreach (var point in points)
            {
                var footprint = Sections.SectionsUnderTrain(Stations, Stations.Advance(point, 60)!.Value, 130);
                if (footprint == null || footprint.Overlaps(blocks)) continue;
                chosen.Add(point);
                blocks.UnionWith(footprint);
                if (chosen.Count == 2) break;
            }
            check(chosen.Count == 2, "two independent platforms");
            var signals = new Dictionary<SignalId, CatalogSignal>();
            var routes = new Dictionary<Guid, Dictionary<int, SignalRoute>>();
            string shared = "C51976E347729257AB6DF79D6419AA08";
            check(!blocks.Contains(GuidWire.ParseHex32(shared)), "conflicting section is outside both footprints");
            foreach (var p in chosen)
            {
                CatalogSignal Add(string name, double offset)
                {
                    var sig = new CatalogSignal(Guid.NewGuid(), p.Ribbon, name, Stations.Advance(p, offset)!.Value.Fraction, true, false, true);
                    signals.Add(sig.Key, sig);
                    return sig;
                }
                var entry = Add("IN" + routes.Count, 60);
                var exit = Add("OUT" + routes.Count, 90);
                routes.Add(entry.Guid, new() { [1] = new(1, true, "Main", exit.Guid, exit.Ribbon, 30, [shared], []) });
            }
            var s = new Scenario(initial: chosen[0], signals: new SignalCatalogue(Stations, signals, routes));
            s.Put(18, chosen[1]);
            var (pid, token) = s.Join(Observer, "net:18|br422", 102);
            s.Watch(102); s.Watch(102);
            var second = chosen[1];
            s.Host.HandleDatagram(PacketCodec.Build(PType.State, PacketCodec.PackTrainState(
                new(1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, TrainMotionFlags.None)), pid, token), Observer);
            s.Host.HandleDatagram(PacketCodec.Build(PType.RailFix, PacketCodec.PackRailFix(new(
                new WireTrain(18, "br422", second.Ribbon, second.Fraction, 0), 1, 0)), pid, token), Observer);
            s.Move(0, 0, chosen[0]);
            var other = s.Report.Trains.Single(t => t.Net == 18);
            check(s.Verdict.Decision == "ALLOW" && other.Reason == "block reserved", $"conflict {s.Verdict} / {other}");
            s.Room.GrantPermission(new PlayerId(pid), "dispatch.shadow");
            s.Host.HandleDatagram(PacketCodec.Build(PType.ChatSync,
                ClientCodec.PackChatAsk(1, 0, 1, "/shadowroute IN1 1 18"), pid, token), Observer);
            s.Host.Tick();
            check(s.Verdict.Reason == "block reserved" && s.Report.Trains.Single(t => t.Net == 18).Decision == "ALLOW",
                "private dispatch request takes priority in shadow");
            check(s.Host.Authorities.Count == 0, "no live grants");
        });

        run("Shadow: trial config, read-only status and failure isolation", () =>
        {
            string file = Path.GetTempFileName();
            try
            {
                File.WriteAllText(file, """
                    {"ShadowTrainLengthsM":{"br422":69.5},"Port":1,"DefaultPermissions":["admin.kick"],
                     "PermissionsByPeer":{"101":["dispatch.shadow","admin.train"]}}
                    """);
                var options = ClientOptions.ParseArgs(["--serve", "--route", "Osten", "--authority-shadow", "--shadow-config", file]);
                var cfg = new ServerConfig();
                cfg.ImportShadowSettings(options.ShadowConfigPath!);
                check(cfg.ShadowTrainLengthsM["br422"] == 69.5 && cfg.Port == 27777 &&
                    cfg.ResolvePermissions("guest", 101).SequenceEqual(["dispatch.shadow"]) &&
                    cfg.ResolvePermissions("guest", 102).Length == 0, "only explicit shadow settings");
            }
            finally { File.Delete(file); }
            var s = new Scenario(observe: true);
            s.Move(0, 0, At(250));
            var cache = new StatusCache();
            cache.Publish(s.Host);
            s.Host.BindSwitchHost("room", 101, () => s.Layout.Keys.ToArray(), () => throw new IOException());
            s.Move(10, 10);
            check(s.Verdict.Reason.Contains("IOException") && s.Verdict.Decision == "HOLD", "provider failure isolated");
            check(JsonSerializer.Serialize(cache.Read("room")).Contains("ALLOW"), "prior snapshot stable");
            cache.Publish(s.Host);
            check(JsonSerializer.Serialize(cache.Read(null)).Contains("IOException") &&
                JsonSerializer.Serialize(cache.Read("other")) == "[]", "new snapshot published");
            check(s.Sent.All(x => x.Packet.Type != PType.Error), "no UDP impact");
        });

        run("Shadow: braking margin and reverse travel use the leading end", () =>
        {
            var s = new Scenario();
            s.Move(20, 40, At(250));
            check(s.Verdict is { Decision: "HOLD", StopDistanceM: 0, Signal: "F_354" }, "too fast");
            var point = At(1000);
            s.Move(30, -5, point);
            var tail = At(930);
            var expected = Signals.NextSignal(tail with { Direction = (byte)(tail.Direction ^ 1) }, PathMap);
            check(expected != null && s.Verdict.SignalKey == expected.Signal.Key &&
                Math.Abs(s.Verdict.SignalDistanceM!.Value - expected.DistanceM) < .01, $"reverse {s.Verdict}");
        });

        run("Shadow: dispatcher permission, route mismatch, cancellation and timeout", () =>
        {
            var s = new Scenario();
            s.Move(0, 0, At(250));
            var player = s.Room.Players.Keys.Single();
            CommandResult Command(string args) => s.Room.Execute(player, "/shadowroute " + args);
            check(Command("F_354 4 17") == CommandResult.Denied, "no permission");
            s.Room.GrantPermission(player, "dispatch.shadow");
            check(Command("F_354 0 17") == CommandResult.Executed, "dispatch command");
            s.Host.Tick();
            check(s.Report.Requests.Length == 1 && s.Verdict is { Decision: "HOLD", Source: "dispatcher" }, "incompatible route");
            Command("F_354 0 clear");
            s.Host.Tick();
            check(s.Report.Requests.Length == 0 && s.Verdict.Decision == "ALLOW", "cleared");
            Command("F_354 4 17");
            s.Host.Tick();
            check(s.Verdict is { Source: "dispatcher", Decision: "ALLOW" } && s.Host.Authorities.Count == 0, "shadow only");
            s.Now += 5.1;
            s.Watch(); s.Watch();
            s.Move(0, 0, At(250));
            check(s.Report.Requests.Length == 0 && s.Verdict.Source == "auto", "request expired");
        });
    }
}
