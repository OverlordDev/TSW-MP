using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TswMp.Api;
using TswMp.Core;
using TswMp.Protocol;
using TswMp.Server;

namespace TswMp.Client;

/// <summary>
/// Embedded C# UDP server runner for --serve mode (zero Python required).
/// Runs UdpServerHost + CoreUtilityModule + optional DLL plugins + StationIndex + optional HTTP status.
/// </summary>
public sealed class EmbeddedServerRunner : IAsyncDisposable
{
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _rxTask;
    private readonly Task _tickTask;
    private readonly StatusHttpServer? _http;

    public UdpServerHost Host { get; }
    public int BoundPort { get; }

    private EmbeddedServerRunner(UdpClient udp, UdpServerHost host, StatusHttpServer? http, StatusCache? status,
        Action<string> log, int tickRate)
    {
        _udp = udp;
        Host = host;
        _http = http;
        BoundPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;

        var incoming = new ConcurrentQueue<(byte[] Data, IPEndPoint Remote)>();
        _rxTask = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var res = await _udp.ReceiveAsync(_cts.Token);
                    incoming.Enqueue((res.Buffer, res.RemoteEndPoint));
                }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { if (_cts.IsCancellationRequested) break; }
                catch (ObjectDisposedException) { break; }
            }
        });

        _tickTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1000.0 / tickRate));
            try
            {
                while (await timer.WaitForNextTickAsync(_cts.Token))
                {
                    while (incoming.TryDequeue(out var item))
                        Host.HandleDatagram(item.Data, item.Remote);
                    Host.Tick();
                    status?.Publish(Host);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { log($"server tick error: {ex.Message}"); }
        });
    }

    public static EmbeddedServerRunner Start(ClientOptions options, string storeDir, Action<string> say)
    {
        var serverConfig = new ServerConfig
        {
            Host = options.Bind,
            Port = options.Port,
            MaxPlayers = options.MaxPlayers,
            MinSwitchPeers = options.MinSwitchPeers,
            TrainsStorePath = Path.Combine(storeDir, "server-trains.json"),
            StationsIndexPath = options.ResolveStationsIndexPath(),
            TrackSectionsIndexPath = options.TrackSectionsIndexPath,
            AuthorityShadow = options.AuthorityShadow,
            ServerSignals = options.ServerSignals,
            AutoRouteHops = options.AutoRouteHops,
            ModulesDirectory = options.ModulesDirectory,
            StorageDirectory = options.StorageDirectory,
            RoomPassword = options.RoomPassword,
            StrictAuth = options.StrictAuth,
            HttpStatusPort = options.HttpStatusPort,
            HttpStatusHost = options.HttpStatusHost,
            Verbose = options.Verbose,
        };

        if (serverConfig.AuthorityShadow && options.ShadowConfigPath != null)
            serverConfig.ImportShadowSettings(options.ShadowConfigPath);

        StationIndex? stations = null;
        SignalCatalogue? signalCatalogue = null;
        PassengerGeometry? passengerGeometry = null;
        TrackSectionIndex? trackSections = null;
        if (!string.IsNullOrWhiteSpace(serverConfig.StationsIndexPath) && File.Exists(serverConfig.StationsIndexPath))
        {
            try
            {
                stations = StationIndex.Load(serverConfig.StationsIndexPath);
                say($"stations: loaded {stations.PlatformsByMarker.Count} platforms");
                string? dataDir = Path.GetDirectoryName(Path.GetFullPath(serverConfig.StationsIndexPath));
                if (dataDir != null)
                {
                    string sigPath = Path.Combine(dataDir, "wuppertal-signals.json");
                    if (!File.Exists(sigPath)) sigPath = Path.Combine(dataDir, "wuppertal-signals.json.gz");
                    if (File.Exists(sigPath))
                    {
                        signalCatalogue = SignalCatalogue.Load(sigPath, stations);
                        say($"signals: static catalogue loaded {signalCatalogue.Signals.Count} signals");
                    }
                    string geomPath = Path.Combine(dataDir, "br422-geometry.json");
                    if (File.Exists(geomPath))
                        passengerGeometry = PassengerGeometry.Load(geomPath);
                    string sectionsPath = serverConfig.TrackSectionsIndexPath ??
                        Path.Combine(dataDir, "wuppertal-track-sections.json");
                    if (File.Exists(sectionsPath))
                    {
                        trackSections = TrackSectionIndex.Load(sectionsPath);
                        say($"track sections: loaded {trackSections.RailCount} rails for {trackSections.Package}");
                    }
                }
            }
            catch (Exception ex)
            {
                say($"stations: observer disabled ({ex.Message})");
            }
        }

        IModuleStorageFactory storage = !string.IsNullOrWhiteSpace(serverConfig.StorageDirectory)
            ? new FileModuleStorageFactory(serverConfig.StorageDirectory)
            : new InMemoryModuleStorageFactory();
        var roomManager = new RoomManager(storage);
        roomManager.AddModuleFactory(() => new CoreUtilityModule());
        if (!string.IsNullOrWhiteSpace(serverConfig.ModulesDirectory) && Directory.Exists(serverConfig.ModulesDirectory))
        {
            foreach (var loaded in ModuleLoader.LoadFromDirectory(serverConfig.ModulesDirectory, say))
                roomManager.AddModuleFactory(loaded.Factory);
        }

        var bindAddr = IPAddress.Parse(serverConfig.Host);
        var udp = new UdpClient(new IPEndPoint(bindAddr, serverConfig.Port));
        var host = new UdpServerHost(serverConfig, new SocketUdpTransport(udp), roomManager, stations, say,
            signalCatalogue: signalCatalogue, passengerGeometry: passengerGeometry, trackSectionIndex: trackSections);

        StatusHttpServer? http = null;
        StatusCache? status = null;
        if (serverConfig.HttpStatusPort > 0)
        {
            status = new StatusCache();
            http = new StatusHttpServer(serverConfig.HttpStatusHost, serverConfig.HttpStatusPort,
                status.Read, say);
            http.Start();
            say($"HTTP status listening on http://{serverConfig.HttpStatusHost}:{serverConfig.HttpStatusPort}/api/rooms");
        }

        return new EmbeddedServerRunner(udp, host, http, status, say, serverConfig.TickRate);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _http?.Dispose();
        try { _udp.Close(); } catch { }
        try { await _tickTask; } catch { }
        try { await _rxTask; } catch { }
        Host.Stop();
        _udp.Dispose();
        _cts.Dispose();
    }
}

/// <summary>
/// Full TSW7 co-op bridge orchestrator: own-loco telemetry sender, seat watcher, session supervisor,
/// and optional embedded C# server host.
/// </summary>
public static class BridgeSession
{
    public static async Task SendOwnLocoAsync(
        ConnectionLink link,
        IGameTelemetryApi api,
        string vehicle,
        WorldSync? world,
        Action<string> say,
        CancellationToken ct)
    {
        double travelled = 0.0;
        (double Lat, double Lon)? last = null;
        double then = 0.0;
        double speed = 0.0;

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(100, ct);
            var (here, vOpt, at) = await api.ReadAsync(vehicle, ct);
            if (!here.HasValue || !vOpt.HasValue) continue;
            double v = vOpt.Value;

            if (last.HasValue)
            {
                double step = GeoProjection.Distance(last.Value, here.Value);
                double maxStep = 5.0 + 1.5 * Math.Max(Math.Abs(v), Math.Abs(speed)) * Math.Min(Math.Max(0.0, at - then), 1.5);
                if (step > maxStep)
                {
                    say("your loco jumped (level restarted?), starting over");
                    travelled = 0.0;
                    link.Restart();
                }
                else if (Math.Abs(v) > 0.05)
                {
                    travelled += Math.CopySign(step, v);
                }
                else if (GeoProjection.IsSurveyed(here.Value))
                {
                    double way = Math.Abs(speed) > 0.05 ? speed : v;
                    if (Math.Abs(way) > 0.0002)
                        travelled += Math.CopySign(step, way);
                }
            }

            if (world != null && Math.Abs(v) > 0.05 && Math.Abs(speed) <= 0.05 && !world.Switches.Ready)
                say("WARNING: departing without switch confirmation, check the route in both games");

            last = here.Value;
            then = at;
            speed = v;

            var client = link.Client;
            if (client != null)
            {
                var st = new TrainStatePacket(0, 0, travelled, here.Value.Lat, here.Value.Lon,
                    0, 0, 0, 0, 0, 0, (float)v, 0, 0, 0, TrainMotionFlags.None);
                client.SendState(st, at);
            }
        }
    }

    public static async Task<(string? Vehicle, string? Kind)> OwnLocoAsync(
        IModMailbox mod,
        string wanted,
        bool allowWalking,
        Action<string> say,
        CancellationToken ct)
    {
        string? complaint = null;
        while (!ct.IsCancellationRequested)
        {
            string? line;
            string why;
            if (wanted == "me")
            {
                line = await mod.AskAsync("me", "me: ", ct: ct);
                why = line == null
                    ? "the mod does not answer: start the game with play.cmd and load the level"
                    : "sit down in your loco";
            }
            else
            {
                line = await mod.AskAsync($"select {wanted}", "select: ", ct: ct);
                why = "cannot find that vehicle: is the level loaded?";
            }

            if (!string.IsNullOrEmpty(line))
            {
                int idIdx = line.IndexOf("id=", StringComparison.Ordinal);
                if (idIdx >= 0)
                {
                    string tail = line[(idIdx + 3)..];
                    int clsIdx = tail.IndexOf(" class=", StringComparison.Ordinal);
                    if (clsIdx > 0)
                        return (tail[..clsIdx].Trim(), tail[(clsIdx + 7)..].Trim());
                }
                if (allowWalking && wanted == "me" && line.Contains("me: none", StringComparison.Ordinal))
                    return (null, null);
            }

            if (why != complaint)
            {
                say(why);
                complaint = why;
            }
            await Task.Delay(2000, ct);
        }
        return (null, null);
    }

    public static async Task WatchSeatAsync(
        IModMailbox mod,
        string? mine,
        WorldSync world,
        string? tag,
        bool walking,
        Action<string> say,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(3000, ct);
            string? lvl = await world.LevelAsync(ct);
            if (lvl != null && lvl != world.ExpectedLevel)
            {
                say("left the selected route, releasing the copy");
                return;
            }
            if (mine == null && !walking) continue;

            string? line = await mod.AskAsync("me", "me: ", ct: ct);
            if (string.IsNullOrEmpty(line) || !line.Contains("id=", StringComparison.Ordinal))
            {
                if (mine != null && line != null && line.Contains("me: none", StringComparison.Ordinal))
                {
                    say("left the driving seat, reconnecting on foot");
                    return;
                }
                continue;
            }
            int idIdx = line.IndexOf("id=", StringComparison.Ordinal);
            string seat = line[(idIdx + 3)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
            if (world.Reference(seat) == world.Mine && world.Tag(seat) == tag)
            {
                if (seat != mine)
                {
                    mine = seat;
                    say("changed cab, keeping the same train");
                }
                continue;
            }
            say("train or binding changed, starting over");
            return;
        }
    }

    public static async Task RunSessionAsync(
        ClientOptions options,
        IModMailbox mod,
        IGameTelemetryApi api,
        IPEndPoint address,
        WorldSync world,
        Action<string> say,
        DriveRecorder? recorder,
        CancellationToken ct)
    {
        if (await world.LevelAsync(ct) != world.ExpectedLevel)
        {
            say($"waiting for {world.ExpectedLevel} (Free Roam)");
            while (!ct.IsCancellationRequested && await world.LevelAsync(ct) != world.ExpectedLevel)
                await Task.Delay(2000, ct);
        }
        if (ct.IsCancellationRequested) return;

        var (mine, kind) = options.Spectate
            ? (null, null)
            : await OwnLocoAsync(mod, options.Drive, allowWalking: true, say, ct);
        bool walking = mine == null && !options.Spectate;

        string? curLevel = await world.LevelAsync(ct);
        if (curLevel != null && curLevel != world.ExpectedLevel) return;

        string? seat = mine;
        if (seat != null && world.Reference(seat) != seat)
        {
            mine = world.Reference(seat);
            string? line = await mod.AskAsync($"kinfo {mine}", $"kinfo: id={mine} class=", ct: ct);
            if (string.IsNullOrEmpty(line) || !line.Contains(" class=", StringComparison.Ordinal))
            {
                say("waiting for the reference car of this train");
                await Task.Delay(1000, ct);
                return;
            }
            kind = line.Split(" class=", 2)[1].Trim();
        }

        world.Mine = mine;
        if (mine != null) world.ClaimVehicle(mine);

        if (walking) say("connected on foot, watching trains until you sit down");
        else say(mine == null ? "spectator" : $"your loco: {kind} {mine}");

        string? tag = mine != null ? world.Tag(mine) : null;
        string formation = mine == null ? "spectator|none" : $"{tag}|{kind}";
        string nick = options.ResolveNickname();

        var hello = new HelloPacket(nick, world.Room, options.Route, formation, options.RoomPassword, world.Switches.Node);
        var link = new ConnectionLink(address, hello, say, recorder);
        world.Link = link;
        var fleet = new FleetManager(link, mod, api, mine, options, world, say, recorder);

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sct = sessionCts.Token;
        var tasks = new List<Task>
        {
            link.KeepAsync(sct),
            fleet.RunAsync(sct),
        };

        if (world.Route == "Osten")
        {
            tasks.Add(SignalReporter.RunAsync(link, mod, world, say, sct,
                runFolder: options.RunDirectory,
                painterExe: options.ResolveHudExePath(),
                showLabels: !options.NoSignalLabels));
            var equipment = new List<Br422StreamKind>();
            if (options.Kinematic != false && !options.NoCab)
            {
                tasks.Add(CabSync.RunDriverCabAsync(fleet, say, recorder, sct));
                tasks.Add(CabSync.RunSharedCabAsync(fleet, say, recorder, sct));
                equipment.Add(Br422StreamKind.CabDoors);
                equipment.Add(Br422StreamKind.CabVisual);
                equipment.Add(Br422StreamKind.Lights);
                equipment.Add(Br422StreamKind.Destination);
            }
            if (options.PassengerDoors)
                equipment.Add(Br422StreamKind.Passenger);
            if (equipment.Count > 0 && world.ClockMs != null)
                tasks.Add(Br422Sync.RunAsync(fleet, say, equipment, recorder, ct: sct));
            if (options.Kinematic != false && !options.NoPeople && !string.IsNullOrWhiteSpace(options.RunDirectory))
                tasks.Add(PeopleSync.RunAsync(link, options.RunDirectory, world, say, options.ResolveHudExePath(), sct));
        }

        if (mine != null)
        {
            tasks.Add(SendOwnLocoAsync(link, api, mine, world, say, sct));
            if (world.ClockMs != null && tag != null && tag.StartsWith("net:", StringComparison.Ordinal))
                tasks.Add(LateJoin.PublishAsync(world, link, mine, sct));
        }

        if (options.Drive == "me" || mine == null)
            tasks.Add(WatchSeatAsync(mod, seat, world, tag, walking, say, sct));

        try
        {
            var finished = await Task.WhenAny(tasks);
            sessionCts.Cancel();
            try { await finished; } catch (OperationCanceledException) { }
        }
        finally
        {
            sessionCts.Cancel();
            try { await Task.WhenAll(tasks); } catch { }
            world.Mine = null;
            world.Link = null;
        }
    }

    public static async Task RunBridgeAsync(
        ClientOptions options,
        Action<string> say,
        IModMailbox? modOverride = null,
        IGameTelemetryApi? apiOverride = null,
        CancellationToken ct = default)
    {
        var (hostName, port) = options.ResolveServerEndpoint();
        Directory.CreateDirectory(options.RunDirectory);
        string storeDir = WorldSync.StorageDir(options.RunDirectory, options.Route);
        Directory.CreateDirectory(storeDir);
        string room = WorldSync.RoomFor(options.Route);

        EmbeddedServerRunner? embeddedServer = null;
        using var recorder = new DriveRecorder();
        GameHttpApi? ownedApi = null;
        IGameTelemetryApi api = apiOverride ?? (ownedApi = new GameHttpApi(options.ApiPort, options.ApiKey));
        IModMailbox mod = modOverride ?? new ModMailbox(options.RunDirectory);

        Task? worldTask = null;
        Task? hudTask = null;
        using var bgCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            if (options.Serve)
            {
                embeddedServer = EmbeddedServerRunner.Start(options, storeDir, say);
                port = embeddedServer.BoundPort;
                int kept = embeddedServer.Host.KeptTrainCount(room);
                if (kept > 0)
                    say($"trains kept from last time: {kept} (train.cmd remove all takes them away)");
                say($"server is listening on port {port}; give your friend the IP address of this PC");
                if (options.Route == "Osten")
                    say($"switches: waiting for at least {options.MinSwitchPeers} game(s) before replay departure");
            }

            var resolvedIp = ResolveHostAddress(hostName);
            var serverEndpoint = new IPEndPoint(resolvedIp, port);

            File.WriteAllText(Path.Combine(options.RunDirectory, "route.txt"), options.Route, Encoding.ASCII);
            say($"distance model: {options.Route} grid v1, room={room}");

            var world = new WorldSync(serverEndpoint, mod, say, room, options.Route);
            world.RememberPeer();
            if (embeddedServer != null && options.Route == "Osten")
                embeddedServer.Host.BindSwitchHost(room, world.Switches.Node, () => world.Switches.Ids,
                    () => world.Ready ? world.Switches.ConfirmedLayout : null);
            if (options.Route == "Osten" && options.Kinematic != false)
                world.ClockMs = GameClock.NowMs;

            if (options.Record)
            {
                string? driveFile = recorder.Start(
                    Path.Combine(storeDir, "drives"), say,
                    options.Serve ? "host" : "guest",
                    options.ResolveNickname(), options.Route, room, mod.LogSize());
                if (driveFile != null) say($"recording this drive: {driveFile}");
            }

            while (!ct.IsCancellationRequested && !api.HasApiKey())
            {
                say("waiting for the game to start");
                await Task.Delay(5000, ct);
            }
            if (ct.IsCancellationRequested) return;

            worldTask = Task.Run(() => world.RunAsync(bgCts.Token), bgCts.Token);

            if (OperatingSystem.IsWindows() && !options.NoChat)
            {
                string hudExe = options.ResolveHudExePath();
                if (File.Exists(hudExe))
                    hudTask = Task.Run(() => ChatHudBridge.RunAsync(world, options.ResolveNickname(), say, hudExe, bgCts.Token), bgCts.Token);
            }

            while (!ct.IsCancellationRequested)
                await RunSessionAsync(options, mod, api, serverEndpoint, world, say, recorder, ct);
        }
        finally
        {
            bgCts.Cancel();
            if (hudTask != null) try { await hudTask; } catch { }
            if (worldTask != null) try { await worldTask; } catch { }
            if (embeddedServer != null) await embeddedServer.DisposeAsync();
            ownedApi?.Dispose();
        }
    }

    private static IPAddress ResolveHostAddress(string host)
    {
        if (IPAddress.TryParse(host, out var ip)) return ip;
        var addrs = Dns.GetHostAddresses(host);
        return addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
            ?? addrs.FirstOrDefault()
            ?? IPAddress.Loopback;
    }
}
