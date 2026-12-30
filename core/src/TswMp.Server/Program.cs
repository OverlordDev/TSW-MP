using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TswMp.Core;
using TswMp.Protocol;
using TswMp.Server;

Console.OutputEncoding = Encoding.UTF8;

ServerConfig config;
try
{
    config = ServerConfig.ParseArgs(args);
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine("Usage: TswMp.Server [--config server.json] [--host 0.0.0.0] [--port 27777] [--max-players 8] [--trains path] [--stations path] [--signals path] [--track-sections path] [--authority-shadow] [--server-signals] [--auto-route-hops N] [--modules dir] [--storage dir] [--http-port 8080] [-v]");
    return 2;
}

void Log(string text) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {text}");

StationIndex? stations = null;
SignalCatalogue? signalCatalogue = null;
PassengerGeometry? passengerGeometry = null;
TrackSectionIndex? trackSections = null;
if (!string.IsNullOrWhiteSpace(config.StationsIndexPath))
{
    stations = StationIndex.Load(config.StationsIndexPath);
    Log($"stations: loaded {stations.PlatformsByMarker.Count} platforms from {config.StationsIndexPath}");
    string? stationDir = Path.GetDirectoryName(Path.GetFullPath(config.StationsIndexPath));
    string? sigPath = config.SignalsCataloguePath ?? (stationDir != null ? Path.Combine(stationDir, "wuppertal-signals.json") : null);
    if (config.SignalsCataloguePath == null && stationDir != null && !File.Exists(sigPath))
        sigPath = Path.Combine(stationDir, "wuppertal-signals.json.gz");
    if (!string.IsNullOrWhiteSpace(sigPath) && File.Exists(sigPath))
    {
        signalCatalogue = SignalCatalogue.Load(sigPath, stations);
        Log($"signals: static catalogue loaded {signalCatalogue.Signals.Count} signals");
    }
    string? geomPath = stationDir != null ? Path.Combine(stationDir, "br422-geometry.json") : null;
    if (!string.IsNullOrWhiteSpace(geomPath) && File.Exists(geomPath))
    {
        passengerGeometry = PassengerGeometry.Load(geomPath);
        Log("stations: loaded BR 422 platform geometry");
    }
}
string? stationDirForSections = !string.IsNullOrWhiteSpace(config.StationsIndexPath)
    ? Path.GetDirectoryName(Path.GetFullPath(config.StationsIndexPath))
    : null;
string? sectionsPath = config.TrackSectionsIndexPath ?? (stationDirForSections != null
    ? Path.Combine(stationDirForSections, "wuppertal-track-sections.json")
    : null);
if (!string.IsNullOrWhiteSpace(sectionsPath) && File.Exists(sectionsPath))
{
    try
    {
        trackSections = TrackSectionIndex.Load(sectionsPath);
        Log($"track sections: loaded {trackSections.RailCount} rails for {trackSections.Package}");
    }
    catch (Exception ex)
    {
        Log($"track sections: index unavailable ({ex.Message})");
    }
}

IModuleStorageFactory storage = !string.IsNullOrWhiteSpace(config.StorageDirectory)
    ? new FileModuleStorageFactory(config.StorageDirectory)
    : new InMemoryModuleStorageFactory();
var roomManager = new RoomManager(storage);
if (config.EnableBuiltInHelp)
    roomManager.AddModuleFactory(() => new CoreUtilityModule());

if (!string.IsNullOrWhiteSpace(config.ModulesDirectory))
{
    foreach (var loaded in ModuleLoader.LoadFromDirectory(config.ModulesDirectory, Log))
        roomManager.AddModuleFactory(loaded.Factory);
}

var bindAddress = IPAddress.Parse(config.Host);
using var udp = new UdpClient(new IPEndPoint(bindAddress, config.Port));
var host = new UdpServerHost(config, new SocketUdpTransport(udp), roomManager, stations, Log,
    signalCatalogue: signalCatalogue, passengerGeometry: passengerGeometry, trackSectionIndex: trackSections);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

// Single-threaded serial execution: UDP receiver pushes into queue, tick loop drains & advances.
var incoming = new ConcurrentQueue<(byte[] Data, IPEndPoint Remote)>();
var rxTask = Task.Run(async () =>
{
    while (!cts.IsCancellationRequested)
    {
        try
        {
            var result = await udp.ReceiveAsync(cts.Token);
            incoming.Enqueue((result.Buffer, result.RemoteEndPoint));
        }
        catch (OperationCanceledException) { break; }
        catch (SocketException) { if (cts.IsCancellationRequested) break; }
    }
});

// Optional read-only HTTP status server (atomic reference swap updated on serial tick thread).
var statusCache = new StatusCache();
StatusHttpServer? http = null;
if (config.HttpStatusPort > 0)
{
    http = new StatusHttpServer(config.HttpStatusHost, config.HttpStatusPort, statusCache.Read, Log);
    http.Start();
    Log($"HTTP status listening on http://{config.HttpStatusHost}:{config.HttpStatusPort}/api/rooms");
}

Log($"TSW:MP C# server on udp://{config.Host}:{config.Port} (tick {config.TickRate} Hz)");
using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1000.0 / config.TickRate));
try
{
    while (await timer.WaitForNextTickAsync(cts.Token))
    {
        while (incoming.TryDequeue(out var item))
            host.HandleDatagram(item.Data, item.Remote);
        host.Tick();
        if (http != null) statusCache.Publish(host);
    }
}
catch (OperationCanceledException) { }
finally
{
    http?.Dispose();
    host.Stop();
    try { udp.Close(); } catch { }
    await rxTask;
    Log("server stopped");
}
return 0;
