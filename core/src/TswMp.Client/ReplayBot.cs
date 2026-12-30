using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TswMp.Api;
using TswMp.Protocol;

namespace TswMp.Client;

/// <summary>
/// Single-PC replay bot: record a train run and play it back (single or multi-train fleet).
/// </summary>
public static class ReplayBot
{
    public const double StillMps = 0.05;
    public const double DefaultSettleSeconds = 15.0;
    public const double DefaultDoneSeconds = 20.0;
    public const double FastMps = 39.0;

    private static readonly byte[] ReplayPingBytes = "replaypp"u8.ToArray();

    public sealed class ReplayOptions
    {
        public string? Room { get; set; }
        public string Mode { get; set; } = "";
        public string File { get; set; } = "";
        public List<string> More { get; } = [];
        public string RoomPassword { get; set; } = "";
        public string Server { get; set; } = "127.0.0.1";
        public string Route { get; set; } = "TrainingCentre";
        public string RunDirectory { get; set; } = ClientOptions.DefaultRunDirectory();
        public double Seconds { get; set; } = 3000.0;
        public double Settle { get; set; } = DefaultSettleSeconds;
        public double Done { get; set; } = DefaultDoneSeconds;
        public double Patience { get; set; } = 60.0;
        public double? LeadIn { get; set; }
        public double Tail { get; set; } = 12.0;

        public IPEndPoint ResolveServer()
        {
            string raw = Server.Trim();
            int port = ClientOptions.DefaultPort;
            int colon = raw.LastIndexOf(':');
            if (colon > 0 && !raw.Contains(']') && int.TryParse(raw[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int p))
            {
                port = p;
                raw = raw[..colon];
            }
            var ip = IPAddress.TryParse(raw, out var parsed)
                ? parsed
                : Dns.GetHostAddresses(raw).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? IPAddress.Loopback;
            return new IPEndPoint(ip, port);
        }

        public static ReplayOptions ParseArgs(string[] args)
        {
            var opts = new ReplayOptions();
            var positional = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {a}");
                switch (a)
                {
                    case "--password": opts.RoomPassword = Next(); break;
                    case "--server": opts.Server = Next(); break;
                    case "--route":
                        opts.Route = Next();
                        if (!WorldSync.Routes.ContainsKey(opts.Route))
                            throw new ArgumentException("Unknown route: " + opts.Route);
                        break;
                    case "--run": opts.RunDirectory = Next(); break;
                    case "--seconds": opts.Seconds = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--settle": opts.Settle = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--done": opts.Done = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--patience": opts.Patience = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--lead-in": opts.LeadIn = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--tail": opts.Tail = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                    default:
                        if (a.StartsWith('-')) throw new ArgumentException("Unknown option: " + a);
                        positional.Add(a);
                        break;
                }
            }
            if (positional.Count < 2)
                throw new ArgumentException("Usage: TswMp.Client replay <record|play|fleet> <file|@active> [more...] [--server IP] [--password PASSWORD] [--route TrainingCentre|Osten]");
            opts.Mode = positional[0];
            if (opts.Mode is not ("record" or "play" or "fleet"))
                throw new ArgumentException("Mode must be record, play, or fleet.");
            opts.File = positional[1];
            for (int i = 2; i < positional.Count; i++) opts.More.Add(positional[i]);
            if (opts.Mode != "fleet" && opts.More.Count > 0)
                throw new ArgumentException("Only fleet accepts multiple recordings.");

            if (opts.File == "@active")
            {
                string routePath = Path.Combine(opts.RunDirectory, "route.txt");
                if (!System.IO.File.Exists(routePath))
                    throw new InvalidOperationException("start play.cmd first");
                opts.Route = System.IO.File.ReadAllText(routePath, Encoding.ASCII).Trim();
                if (!WorldSync.Routes.ContainsKey(opts.Route))
                    throw new InvalidOperationException("unknown route");
                opts.File = Path.Combine(WorldSync.StorageDir(opts.RunDirectory, opts.Route), "bot-run.jsonl");
            }
            return opts;
        }
    }

    public sealed record ReplayRow(double T, string Formation, double Pos0, double Lat, double Lon, float Speed);
    public sealed record RailEndpoint(Guid Ribbon, double Pos, byte Direction);
    public sealed record ReplayMeta(string Train, string Route, string Kind, uint Net, RailEndpoint Start, RailEndpoint End);

    public sealed class BridgeLogReader(string runDir, string route)
    {
        public string RunDirectory { get; } = runDir;
        public string StoreDirectory { get; } = WorldSync.StorageDir(runDir, route);

        public Dictionary<string, string> Placed()
        {
            try
            {
                string path = Path.Combine(StoreDirectory, "trains.json");
                if (!File.Exists(path)) return [];
                using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                if (doc.RootElement.TryGetProperty("local", out var loc))
                    foreach (var p in loc.EnumerateObject())
                        if (p.Value.GetString() is { } v) map[p.Name] = v;
                return map;
            }
            catch { return []; }
        }

        public long Size()
        {
            try { return new FileInfo(Path.Combine(RunDirectory, "bridge.log")).Length; }
            catch { return 0; }
        }

        public string Since(long offset)
        {
            try
            {
                string path = Path.Combine(RunDirectory, "bridge.log");
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (offset > fs.Length) return "";
                fs.Seek(offset, SeekOrigin.Begin);
                using var ms = new MemoryStream();
                fs.CopyTo(ms);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
            catch { return ""; }
        }

        public bool PlaceUnknown()
        {
            string said = Since(0);
            int idx = said.LastIndexOf("distance model:", StringComparison.Ordinal);
            if (idx >= 0) said = said[idx..];
            int lost = said.LastIndexOf("cannot tell which track your train is on here", StringComparison.Ordinal);
            int found = said.LastIndexOf("the place of your train is saved again", StringComparison.Ordinal);
            return lost > found;
        }

        public async Task<bool> WaitUntilAsync(uint net, bool present, double seconds, CancellationToken ct)
        {
            string key = net.ToString(CultureInfo.InvariantCulture);
            int steps = (int)(seconds * 5);
            for (int i = 0; i < steps; i++)
            {
                if (Placed().ContainsKey(key) == present) return true;
                await Task.Delay(200, ct);
            }
            return false;
        }
    }

    public static Dictionary<uint, (List<ReplayRow> Rows, ReplayMeta Meta)> ParseFleetRecords(
        IReadOnlyList<string> specs, string route)
    {
        if (specs.Count is < 2 or > 4)
            throw new ArgumentException("fleet needs 2 to 4 NET=recording.jsonl pairs");

        var runs = new Dictionary<uint, (List<ReplayRow>, ReplayMeta)>();
        foreach (string spec in specs)
        {
            int eq = spec.IndexOf('=');
            if (eq <= 0 || eq + 1 >= spec.Length)
                throw new ArgumentException("expected NET=recording.jsonl");
            string numStr = spec[..eq];
            string path = spec[(eq + 1)..];
            if (!uint.TryParse(numStr, NumberStyles.None, CultureInfo.InvariantCulture, out uint net) || runs.ContainsKey(net))
                throw new ArgumentException($"duplicate or invalid train id {numStr}");

            var (rows, meta) = LoadRecording(path);
            if (meta == null || string.IsNullOrEmpty(meta.Kind) || string.IsNullOrEmpty(meta.Train) ||
                meta.Route != route || rows.Count < 2)
                throw new ArgumentException($"{path}: need a complete server train recording for {route}");

            for (int n = 0; n < rows.Count; n++)
            {
                var r = rows[n];
                if (!double.IsFinite(r.Pos0) || !double.IsFinite(r.Lat) || !double.IsFinite(r.Lon) ||
                    !float.IsFinite(r.Speed) || !double.IsFinite(r.T) ||
                    MathF.Abs(r.Speed) > FastMps ||
                    (n > 0 && r.T - rows[n - 1].T is <= 0 or > 0.8))
                    throw new ArgumentException($"{path}: bad position, speed or sample interval at row {n + 1}");
            }
            if (Math.Max(MathF.Abs(rows[0].Speed), MathF.Abs(rows[^1].Speed)) >= StillMps)
                throw new ArgumentException($"{path}: must begin and end at rest");

            runs[net] = (rows, meta);
        }
        return runs;
    }

    public static (List<ReplayRow> Rows, ReplayMeta? Meta) LoadRecording(string path)
    {
        var rows = new List<ReplayRow>();
        ReplayMeta? meta = null;
        foreach (string line in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.TryGetProperty("pos", out var posEl) && posEl.ValueKind == JsonValueKind.Array && posEl.GetArrayLength() == 3)
            {
                rows.Add(new ReplayRow(
                    root.GetProperty("t").GetDouble(),
                    root.GetProperty("formation").GetString() ?? "",
                    posEl[0].GetDouble(),
                    posEl[1].GetDouble(),
                    posEl[2].GetDouble(),
                    (float)root.GetProperty("speed").GetDouble()));
            }
            else if (root.TryGetProperty("train", out var trEl))
            {
                var startEl = root.GetProperty("start");
                var endEl = root.GetProperty("end");
                if (!GuidWire.TryParseHex32(startEl.GetProperty("ribbon").GetString(), out var sRib) ||
                    !GuidWire.TryParseHex32(endEl.GetProperty("ribbon").GetString(), out var eRib))
                    throw new FormatException("bad ribbon GUID in recording metadata");
                meta = new ReplayMeta(
                    trEl.GetString() ?? "",
                    root.TryGetProperty("route", out var rEl) ? rEl.GetString() ?? "TrainingCentre" : "TrainingCentre",
                    root.GetProperty("kind").GetString() ?? "",
                    root.GetProperty("net").GetUInt32(),
                    new RailEndpoint(sRib, startEl.GetProperty("pos").GetDouble(), (byte)startEl.GetProperty("direction").GetInt32()),
                    new RailEndpoint(eRib, endEl.GetProperty("pos").GetDouble(), (byte)endEl.GetProperty("direction").GetInt32()));
            }
        }
        return (rows, meta);
    }

    public static void WriteRecording(string path, IReadOnlyList<ReplayRow> rows, ReplayMeta meta)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string tmp = path + ".tmp";
        var sb = new StringBuilder();
        foreach (var r in rows)
        {
            sb.AppendLine(JsonSerializer.Serialize(new
            {
                t = r.T,
                formation = r.Formation,
                pos = new[] { r.Pos0, r.Lat, r.Lon },
                speed = r.Speed,
            }));
        }
        sb.AppendLine(JsonSerializer.Serialize(new
        {
            train = meta.Train,
            route = meta.Route,
            kind = meta.Kind,
            net = meta.Net,
            start = new { ribbon = GuidWire.ToHexUpper(meta.Start.Ribbon), pos = meta.Start.Pos, direction = meta.Start.Direction },
            end = new { ribbon = GuidWire.ToHexUpper(meta.End.Ribbon), pos = meta.End.Pos, direction = meta.End.Direction },
        }));
        File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    public static async Task<int> RunCliAsync(string[] args, CancellationToken ct = default)
    {
        ReplayOptions opts;
        try { opts = ReplayOptions.ParseArgs(args); }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

        Directory.CreateDirectory(opts.RunDirectory);
        string botLog = Path.Combine(opts.RunDirectory, "bot.log");
        object logGate = new();
        void Say(string text)
        {
            string line = $"{DateTime.Now:HH:mm:ss} {text}";
            lock (logGate)
            {
                Console.WriteLine(line);
                try { File.AppendAllText(botLog, line + Environment.NewLine, Encoding.UTF8); } catch { }
            }
        }

        using var api = new GameHttpApi();
        try
        {
            switch (opts.Mode)
            {
                case "record": await RecordAsync(opts, Say, ct); break;
                case "play": await PlayAsync(opts, api, Say, ct); break;
                case "fleet": await PlayFleetAsync(opts, api, Say, ct); break;
            }
            return 0;
        }
        catch (OperationCanceledException) { return 0; }
        catch (FileNotFoundException)
        {
            Say("nothing recorded yet: start tools\\bot.cmd record first");
            return 1;
        }
        catch (Exception ex)
        {
            Say(ex.Message);
            return 1;
        }
    }

    private static async Task<UdpClientPeer> JoinReplayAsync(ReplayOptions opts, string formation, Action<string> say, CancellationToken ct)
    {
        var ep = opts.ResolveServer();
        double end = GameClock.MonotonicSeconds() + 15.0;
        bool told = false;
        while (!ct.IsCancellationRequested)
        {
            var peer = new UdpClientPeer(ep);
            try
            {
                await peer.JoinAsync(new HelloPacket("replay", opts.Room ?? WorldSync.RoomFor(opts.Route), opts.Route, formation, opts.RoomPassword, 0), 2.0, ct);
                return peer;
            }
            catch (TimeoutException)
            {
                bool full;
                string errText;
                lock (peer.SyncRoot)
                {
                    full = peer.Errors.Any(e => e.Code == ErrCode.SessionFull);
                    errText = peer.Errors.Count > 0 ? peer.Errors[^1].ToString() : "no answer: is play.cmd running?";
                }
                peer.Dispose();
                if (!full || GameClock.MonotonicSeconds() > end)
                    throw new InvalidOperationException(full ? "the server is full: is a friend connected?" : $"the server did not accept us: {errText}");
                if (!told) { say("the server is full, waiting a moment"); told = true; }
                await Task.Delay(1000, ct);
            }
            catch
            {
                peer.Dispose();
                throw;
            }
        }
        throw new OperationCanceledException(ct);
    }

    private static async Task<Dictionary<uint, WireTrain>> FetchServerTrainsAsync(IPEndPoint ep, string route, CancellationToken ct)
    {
        using var udp = new UdpClient();
        udp.Connect(ep);
        var req = PacketCodec.Build(PType.TrainList, PacketCodec.PackString(WorldSync.RoomFor(route)));
        var found = new Dictionary<uint, WireTrain>();
        for (int i = 0; i < 10 && !ct.IsCancellationRequested; i++)
        {
            await udp.SendAsync(req, ct);
            double until = GameClock.MonotonicSeconds() + 0.2;
            while (GameClock.MonotonicSeconds() < until)
            {
                try
                {
                    using var rxCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    rxCts.CancelAfter(Math.Max(10, (int)((until - GameClock.MonotonicSeconds()) * 1000)));
                    var res = await udp.ReceiveAsync(rxCts.Token);
                    var pkt = PacketCodec.Parse(res.Buffer);
                    if (pkt.Version == ProtocolConstants.Version && pkt.Type == PType.Trains)
                    {
                        foreach (var tr in PacketCodec.UnpackTrains(pkt.Payload.Span))
                            if (tr.IsValid()) found[tr.Net] = tr;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { break; }
                catch (FormatException) { }
            }
            if (found.Count > 0) break;
        }
        return found;
    }

    public static async Task TellServerTrainAsync(ReplayOptions opts, WireTrain train, CancellationToken ct)
    {
        // Placement and cleanup happen outside the virtual driver's lifetime.
        // Join briefly on the socket used for the write, even for an empty room.
        using var peer = await JoinReplayAsync(opts, "spectator|none", _ => { }, ct);
        try
        {
            var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            peer.WorldPacket += (_, packet) =>
            {
                if (packet.Type == PType.Trains && PacketCodec.UnpackTrains(packet.Payload.Span).Contains(train))
                    ack.TrySetResult();
            };
            var room = PacketCodec.PackString(opts.Room ?? WorldSync.RoomFor(opts.Route));
            var pkt = PacketCodec.Build(PType.TrainPut, room.Concat(PacketCodec.PackTrain(train)).ToArray());
            for (int i = 0; i < 8; i++)
            {
                ct.ThrowIfCancellationRequested();
                peer.SendRaw(pkt);
                try
                {
                    await ack.Task.WaitAsync(TimeSpan.FromMilliseconds(250), ct);
                    return;
                }
                catch (TimeoutException) { }
            }
            throw new InvalidOperationException("the server did not confirm train placement");
        }
        finally { peer.Bye(); }
    }

    private static async Task RequireSwitchesAsync(string route, IReadOnlyList<UdpClientPeer> peers, Action<string> say, CancellationToken ct)
    {
        if (route != "Osten") return;
        var results = await Task.WhenAll(peers.Select(p => p.CheckSwitchesAsync(ct: ct)));
        foreach (var r in results)
        {
            if (!r.Ready)
                throw new InvalidOperationException($"no replay departure: switches HOLD {r.Result} {r.Confirmed}/{r.Required}");
        }
        say($"switches: READY {results[0].Confirmed}/{results[0].Required} before departure");
    }

    private static async Task RecordAsync(ReplayOptions opts, Action<string> say, CancellationToken ct)
    {
        using var peer = await JoinReplayAsync(opts, "recorder|none", say, ct);
        say("waiting for your train: sit in it");
        double start = GameClock.MonotonicSeconds();
        double end = start + opts.Seconds;
        double beat = 0;
        uint? seen = null;
        int count = 0;
        StreamWriter? rawOut = null;

        try
        {
            while (GameClock.MonotonicSeconds() < end && !ct.IsCancellationRequested)
            {
                await Task.Delay(20, ct);
                if (GameClock.MonotonicSeconds() - beat > 1.0)
                {
                    beat = GameClock.MonotonicSeconds();
                    peer.SendPing(ReplayPingBytes);
                }

                List<(uint Pid, TrainStatePacket State, string Formation)> snap = [];
                lock (peer.SyncRoot)
                {
                    if (peer.Others.Count > 1)
                        throw new InvalidOperationException("record with just one active driver");
                    foreach (var (pid, st) in peer.Others)
                        if (peer.Roster.TryGetValue(pid, out var rInfo))
                            snap.Add((pid, st, rInfo.Formation));
                }

                foreach (var (pid, st, formation) in snap)
                {
                    if (seen == st.Seq) continue;
                    if (rawOut == null && formation.StartsWith("net:", StringComparison.Ordinal))
                    {
                        await RecordServerTrainAsync(opts, peer, pid, formation, say, ct);
                        return;
                    }
                    if (rawOut == null)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(opts.File))!);
                        rawOut = new StreamWriter(opts.File, append: false, new UTF8Encoding(false)) { AutoFlush = true };
                        say("recording: drive now, Ctrl+C when finished");
                    }
                    seen = st.Seq;
                    count++;
                    rawOut.WriteLine(JsonSerializer.Serialize(new
                    {
                        t = Math.Round(GameClock.MonotonicSeconds() - start, 3),
                        formation,
                        pos = new[] { st.Pos0, st.Pos1, st.Pos2 },
                        speed = st.Speed,
                    }));
                }
            }
        }
        finally
        {
            peer.Bye();
            if (rawOut != null)
            {
                rawOut.Dispose();
                say($"saved {count} states to {opts.File}");
            }
        }
    }

    private static async Task RecordServerTrainAsync(
        ReplayOptions opts, UdpClientPeer peer, uint pid, string formation, Action<string> say, CancellationToken ct)
    {
        var ep = opts.ResolveServer();
        var bridge = new BridgeLogReader(opts.RunDirectory, opts.Route);
        var parts = formation.Split('|', 2);
        uint net = uint.Parse(parts[0].AsSpan(4), CultureInfo.InvariantCulture);
        string kind = parts.Length > 1 ? parts[1] : "";

        uint? seen = null;
        double beat = 0;
        double began = GameClock.MonotonicSeconds();

        async Task<TrainStatePacket?> NextStateAsync()
        {
            while (GameClock.MonotonicSeconds() - began < opts.Seconds && !ct.IsCancellationRequested)
            {
                await Task.Delay(20, ct);
                if (GameClock.MonotonicSeconds() - beat > 1.0)
                {
                    beat = GameClock.MonotonicSeconds();
                    peer.SendPing(ReplayPingBytes);
                }
                lock (peer.SyncRoot)
                {
                    if (!peer.Roster.TryGetValue(pid, out var rInfo) || rInfo.Formation != formation)
                        throw new InvalidOperationException("the link started over (another train? level restarted?): record again");
                    if (peer.Others.TryGetValue(pid, out var st) && seen != st.Seq)
                    {
                        seen = st.Seq;
                        return st;
                    }
                }
            }
            return null;
        }

        say("stand still for a moment");
        double? stillSince = null;
        while (await NextStateAsync() is { } st)
        {
            double now = GameClock.MonotonicSeconds();
            stillSince = MathF.Abs(st.Speed) < StillMps ? (stillSince ?? now) : null;
            if (stillSince.HasValue && now - stillSince.Value >= opts.Settle) break;
        }

        var trains = await FetchServerTrainsAsync(ep, opts.Route, ct);
        if (!trains.TryGetValue(net, out var startTrain) || startTrain.Formation == ProtocolConstants.GoneFormation)
            throw new InvalidOperationException("the server does not have this train");
        if (bridge.PlaceUnknown())
            throw new InvalidOperationException("the server does not know where your train is (a switch?): nothing recorded, roll on a little, stop and start the recording again");

        say(FormattableString.Invariant($"DRIVE now, up to 140 km/h. Then stop and stand for {opts.Done:F0} s: it saves by itself"));
        var rows = new List<ReplayRow>();
        var moving = new List<(int Index, double At)>();
        uint? t0 = null;

        while (await NextStateAsync() is { } st)
        {
            double now = GameClock.MonotonicSeconds();
            t0 ??= st.TimeMs;
            int deltaMs = unchecked((int)(st.TimeMs - t0.Value));
            double t = deltaMs / 1000.0;
            if (rows.Count > 0 && t <= rows[^1].T) continue;
            rows.Add(new ReplayRow(t, formation, st.Pos0, st.Pos1, st.Pos2, st.Speed));
            if (MathF.Abs(st.Speed) >= StillMps) moving.Add((rows.Count - 1, now));
            if (moving.Count > 0 && now - moving[^1].At >= opts.Done) break;
        }

        if (moving.Count == 0)
            throw new InvalidOperationException("the train did not move: nothing saved");
        if (GameClock.MonotonicSeconds() - moving[^1].At < opts.Done)
            throw new InvalidOperationException($"the {opts.Seconds:F0} s of a recording are over and you had not stopped: nothing saved");

        var endTrains = await FetchServerTrainsAsync(ep, opts.Route, ct);
        if (!endTrains.TryGetValue(net, out var endTrain) || endTrain.Formation == ProtocolConstants.GoneFormation)
            throw new InvalidOperationException("the train is gone from the server: nothing saved");

        int lo = Math.Max(0, moving[0].Index - 10);
        int hi = Math.Min(rows.Count, moving[^1].Index + 11);
        var trimmed = rows.GetRange(lo, hi - lo);
        var meta = new ReplayMeta(startTrain.Formation, opts.Route, kind, net,
            new RailEndpoint(startTrain.Ribbon, startTrain.Pos, startTrain.Direction),
            new RailEndpoint(endTrain.Ribbon, endTrain.Pos, endTrain.Direction));

        string spare = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(opts.File))!, "bot-drive-raw.jsonl");
        WriteRecording(spare, trimmed, meta);

        if (meta.Start == meta.End && GeoProjection.Distance((trimmed[0].Lat, trimmed[0].Lon), (trimmed[^1].Lat, trimmed[^1].Lon)) > 5.0)
            throw new InvalidOperationException($"the server still has the train at the start: not saved, the drive is kept in {Path.GetFileName(spare)}");
        if (bridge.PlaceUnknown())
            throw new InvalidOperationException($"the server does not know where you stopped (a switch?): not saved, the drive is kept in {Path.GetFileName(spare)}");

        WriteRecording(opts.File, trimmed, meta);
        float top = trimmed.Max(r => MathF.Abs(r.Speed));
        if (top > FastMps)
            say($"you reached {top * 3.6:F0} km/h: the copy keeps up to 140, record a slower run");
        say($"saved: {trimmed[^1].T - trimmed[0].T:F0} s, {Math.Abs(trimmed[^1].Pos0 - trimmed[0].Pos0):F0} m. Stand up and start tools\\bot.cmd play");
    }

    private static async Task PlayAsync(ReplayOptions opts, IGameTelemetryApi api, Action<string> say, CancellationToken ct)
    {
        var (rows, meta) = LoadRecording(opts.File);
        if (rows.Count == 0) throw new InvalidOperationException("empty recording");
        if (meta != null)
        {
            if (meta.Route != opts.Route)
                throw new InvalidOperationException("recorded on another map, no trains changed");
            await PlayServerTrainAsync(opts, rows, meta, api, say, ct);
            return;
        }
        string formation = rows[0].Formation;
        opts.LeadIn ??= 10.0;
        await DriveAsync(opts, rows, formation.Split('|', 2)[0], formation, null, api, say, ct);
    }

    private static async Task PlayServerTrainAsync(
        ReplayOptions opts, List<ReplayRow> rows, ReplayMeta meta, IGameTelemetryApi api, Action<string> say, CancellationToken ct)
    {
        var ep = opts.ResolveServer();
        var bridge = new BridgeLogReader(opts.RunDirectory, opts.Route);
        string notePath = Path.Combine(bridge.StoreDirectory, "bot.json");
        uint? left = null;
        try
        {
            if (File.Exists(notePath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(notePath));
                left = doc.RootElement.GetProperty("net").GetUInt32();
            }
        }
        catch { }

        var trains = await FetchServerTrainsAsync(ep, opts.Route, ct);
        if (left.HasValue && trains.TryGetValue(left.Value, out var lt) && lt.Formation != ProtocolConstants.GoneFormation)
        {
            await TellServerTrainAsync(opts, GoneTrain(left.Value), ct);
            await bridge.WaitUntilAsync(left.Value, false, 30.0, ct);
        }

        var mine = trains.Where(kv => kv.Value.Formation == meta.Train && kv.Key != left &&
                (kv.Key == meta.Net || (kv.Value.Ribbon == meta.End.Ribbon && Math.Abs(kv.Value.Pos - meta.End.Pos) < 0.001)))
            .Select(kv => kv.Key).ToList();

        uint? net = null;
        bool done = false;
        try
        {
            foreach (uint old in mine)
            {
                say("taking your train off the end of the run (stand up, if you are still in the seat)");
                await TellServerTrainAsync(opts, GoneTrain(old), ct);
                if (!await bridge.WaitUntilAsync(old, false, opts.Patience, ct))
                    throw new InvalidOperationException("your train could not be removed: stand up, check that play.cmd runs");
            }

            net = RandomU32();
            Directory.CreateDirectory(bridge.StoreDirectory);
            File.WriteAllText(notePath, JsonSerializer.Serialize(new { net = net.Value }));
            await TellServerTrainAsync(opts, new WireTrain(net.Value, meta.Train, meta.Start.Ribbon, meta.Start.Pos, meta.Start.Direction), ct);
            say("putting it at the start");
            if (!await bridge.WaitUntilAsync(net.Value, true, opts.Patience, ct))
                throw new InvalidOperationException("it did not appear at the start: is something standing within 30 m of it?");

            string veh = bridge.Placed()[net.Value.ToString(CultureInfo.InvariantCulture)];
            await DriveAsync(opts, rows, veh, $"net:{net.Value}|{meta.Kind}", bridge, api, say, ct);
            await TellServerTrainAsync(opts, new WireTrain(net.Value, meta.Train, meta.End.Ribbon, meta.End.Pos, meta.End.Direction), ct);
            done = true;
            say("done: the train stays at the end of the run");
        }
        finally
        {
            if (!done)
            {
                using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                if (net.HasValue)
                    try { await TellServerTrainAsync(opts, GoneTrain(net.Value), cleanupCts.Token); } catch { }
                net = RandomU32();
                try { await TellServerTrainAsync(opts, new WireTrain(net.Value, meta.Train, meta.End.Ribbon, meta.End.Pos, meta.End.Direction), cleanupCts.Token); } catch { }
                say("your train goes back to the end of the run");
            }
            WriteRecording(opts.File, rows, meta with { Net = net ?? meta.Net });
            try { if (File.Exists(notePath)) File.Delete(notePath); } catch { }
        }
    }

    private static async Task DriveAsync(
        ReplayOptions opts, List<ReplayRow> rows, string vehicle, string formation,
        BridgeLogReader? bridge, IGameTelemetryApi api, Action<string> say, CancellationToken ct)
    {
        long offset = bridge?.Size() ?? 0;
        using var peer = await JoinReplayAsync(opts, formation, say, ct);
        bool moving = false;
        var errors = new List<double>();
        double? finalErr = null;
        double startClock = 0;

        (double Lat, double Lon) FriendAt(double t)
        {
            int lo = 0, hi = rows.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (rows[mid].T <= t) lo = mid + 1;
                else hi = mid;
            }
            int i = Math.Clamp(lo, 1, rows.Count - 1);
            var a = rows[i - 1];
            var b = rows[i];
            double part = Math.Clamp((t - a.T) / Math.Max(b.T - a.T, 1e-3), 0.0, 1.0);
            return (a.Lat + (b.Lat - a.Lat) * part, a.Lon + (b.Lon - a.Lon) * part);
        }

        async Task MeasureAsync(ReplayRow row)
        {
            var here = await api.PositionAsync(vehicle, ct);
            double when = GameClock.MonotonicSeconds();
            if (here.HasValue)
            {
                var target = moving ? FriendAt(rows[0].T + when - startClock) : (row.Lat, row.Lon);
                finalErr = GeoProjection.Distance(here.Value, target);
                if (moving) errors.Add(finalErr.Value);
            }
        }

        async Task HoldAsync(ReplayRow row, double seconds)
        {
            int steps = Math.Max(1, (int)(seconds * 10));
            for (int i = 0; i < steps; i++)
            {
                peer.SendState(new TrainStatePacket(0, 0, row.Pos0, row.Lat, row.Lon, 0, 0, 0, 0, 0, 0, 0f, 0, 0, 0, TrainMotionFlags.None));
                peer.SendPing(ReplayPingBytes);
                await Task.Delay(100, ct);
            }
        }

        string label = $"[{formation.Split('|', 2)[0]}]";
        void CheckStopped()
        {
            if (bridge == null) return;
            foreach (string line in bridge.Since(offset).Split('\n'))
                if (line.Contains("STOPPED", StringComparison.Ordinal) && line.Contains(label, StringComparison.Ordinal))
                    throw new InvalidOperationException("the link stopped the copy: " + line.Trim());
        }

        try
        {
            say("standing at the recorded start, the bridge should begin following");
            if (!opts.LeadIn.HasValue && bridge != null)
            {
                double waited = GameClock.MonotonicSeconds() + opts.Patience;
                while (!bridge.Since(offset).Contains($"{label} following your friend's", StringComparison.Ordinal))
                {
                    CheckStopped();
                    if (GameClock.MonotonicSeconds() > waited)
                    {
                        var lines = bridge.Since(offset).Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                        string lastSaid = lines.Length > 0 ? $"It says: {lines[^1].Trim()}" : "It says nothing: is play.cmd running?";
                        throw new InvalidOperationException("the link does not follow. Sit in any train once, stand up and try again. " + lastSaid);
                    }
                    await HoldAsync(rows[0], 0.5);
                }
                await HoldAsync(rows[0], 2.0);
            }
            else
            {
                await HoldAsync(rows[0], opts.LeadIn ?? 10.0);
            }

            await RequireSwitchesAsync(opts.Route, [peer], say, ct);
            say("playing: watch");
            moving = true;
            startClock = GameClock.MonotonicSeconds();
            Task? measured = null;

            foreach (var row in rows)
            {
                double due = startClock + row.T - rows[0].T;
                double sleepSec = due - GameClock.MonotonicSeconds() - 0.016;
                if (sleepSec > 0) await Task.Delay(TimeSpan.FromSeconds(sleepSec), ct);
                while (GameClock.MonotonicSeconds() < due) { }

                bool switchHold;
                lock (peer.SyncRoot) switchHold = peer.Errors.Any(e => e.Code == ErrCode.SwitchHold);
                if (switchHold)
                    throw new InvalidOperationException("server cancelled replay departure: switch state changed");

                peer.SendState(new TrainStatePacket(0, 0, row.Pos0, row.Lat, row.Lon, 0, 0, 0, 0, 0, 0, row.Speed, 0, 0, 0, TrainMotionFlags.None));
                if (measured == null || measured.IsCompleted)
                {
                    CheckStopped();
                    peer.SendPing(ReplayPingBytes);
                    measured = MeasureAsync(row);
                }
            }

            moving = false;
            say("standing at the recorded end");
            for (int i = 0; i < (int)opts.Tail; i++)
            {
                await HoldAsync(rows[^1], 1.0);
                await MeasureAsync(rows[^1]);
            }
            CheckStopped();
        }
        finally
        {
            peer.Bye();
        }

        string worst = errors.Count > 0 ? FormattableString.Invariant($"{errors.Max():F2} m") : "n/a";
        say(finalErr.HasValue
            ? FormattableString.Invariant($"moving: max error {worst}; final error {finalErr.Value:F2} m")
            : "could not read the copy position");
    }

    private static async Task PlayFleetAsync(ReplayOptions opts, IGameTelemetryApi api, Action<string> say, CancellationToken ct)
    {
        var specs = new List<string> { opts.File };
        specs.AddRange(opts.More);
        var runs = ParseFleetRecords(specs, opts.Route);

        var ep = opts.ResolveServer();
        var bridge = new BridgeLogReader(opts.RunDirectory, opts.Route);
        var placed = bridge.Placed();
        var trains = await FetchServerTrainsAsync(ep, opts.Route, ct);
        var vehicles = new Dictionary<uint, string>();

        foreach (var (net, (rows, meta)) in runs)
        {
            string key = net.ToString(CultureInfo.InvariantCulture);
            if (!placed.TryGetValue(key, out var veh) || vehicles.ContainsValue(veh) ||
                !trains.TryGetValue(net, out var srvTr) || srvTr.Formation != meta.Train)
                throw new InvalidOperationException($"net:{net} missing, duplicated or wrong formation");

            var (here, spd, _) = await api.ReadAsync(veh, ct);
            if (!here.HasValue || !spd.HasValue || Math.Abs(spd.Value) >= StillMps ||
                GeoProjection.Distance(here.Value, (rows[0].Lat, rows[0].Lon)) > 1.0)
                throw new InvalidOperationException($"net:{net} must be stationary within 1 m of its recorded start");
            vehicles[net] = veh;
        }

        var peers = new Dictionary<uint, UdpClientPeer>();
        var indices = runs.Keys.ToDictionary(k => k, _ => 0);
        long mark = bridge.Size();
        var confirmed = new HashSet<uint>();

        try
        {
            foreach (var (net, (_, meta)) in runs)
                peers[net] = await JoinReplayAsync(opts, $"net:{net}|{meta.Kind}", say, ct);

            double began = GameClock.MonotonicSeconds();
            double? start = null;
            bool checkedSwitches = false;
            double longest = runs.Values.Max(r => r.Rows[^1].T - r.Rows[0].T);
            double checkAt = 0;

            while (!ct.IsCancellationRequested)
            {
                double now = GameClock.MonotonicSeconds();
                if (now >= checkAt)
                {
                    checkAt = now + 0.25;
                    string chunk = bridge.Since(mark);
                    int nl = chunk.LastIndexOf('\n');
                    string log = nl >= 0 ? chunk[..(nl + 1)] : "";
                    mark += Encoding.UTF8.GetByteCount(log);
                    var lines = log.Split('\n');

                    foreach (var (net, peer) in peers)
                    {
                        bool hasOtherDriver, switchHold, hasErr;
                        lock (peer.SyncRoot)
                        {
                            hasOtherDriver = peer.Roster.Values.Any(v => v.Formation.Split('|', 2)[0] == $"net:{net}");
                            switchHold = peer.Errors.Any(e => e.Code == ErrCode.SwitchHold);
                            hasErr = peer.Errors.Count > 0;
                        }
                        if (hasOtherDriver) throw new InvalidOperationException($"net:{net} already has a driver");
                        if (switchHold) throw new InvalidOperationException($"net:{net} departure cancelled: switches not confirmed");
                        if (hasErr || now - peer.HeardAt > 3.0) throw new InvalidOperationException($"net:{net} lost server connection");

                        string tag = $"[net:{net}]";
                        if (lines.Any(l => l.Contains($"{tag} following your friend's", StringComparison.Ordinal) &&
                                           l.TrimEnd().EndsWith($"pid={peer.Pid}", StringComparison.Ordinal)))
                            confirmed.Add(net);
                        if (log.Contains($"{tag} STOPPED", StringComparison.Ordinal) ||
                            log.Contains($"{tag} driver has left", StringComparison.Ordinal) ||
                            log.Contains($"{tag} cannot follow", StringComparison.Ordinal) ||
                            log.Contains($"{tag} controller lost", StringComparison.Ordinal) ||
                            log.Contains("reconnecting", StringComparison.Ordinal))
                            throw new InvalidOperationException($"net:{net} lost its controller, ending test");
                        peer.SendPing(ReplayPingBytes);
                    }

                    if (!start.HasValue)
                    {
                        if (confirmed.Count == runs.Count)
                        {
                            start = now + 1.0;
                            say($"{runs.Count} copies ready, simultaneous playback");
                        }
                        else if (now - began > opts.Patience)
                        {
                            throw new InvalidOperationException("not all fleet controllers ready, no departure");
                        }
                    }
                }

                if (start.HasValue && now >= start.Value && !checkedSwitches)
                {
                    await RequireSwitchesAsync(opts.Route, [.. peers.Values], say, ct);
                    checkedSwitches = true;
                    start = now = GameClock.MonotonicSeconds();
                }

                double elapsed = start.HasValue ? now - start.Value : -1.0;
                foreach (var (net, (rows, _)) in runs)
                {
                    int idx = indices[net];
                    while (idx + 1 < rows.Count && rows[idx + 1].T - rows[0].T <= elapsed) idx++;
                    bool hold = elapsed < 0 || idx == rows.Count - 1;
                    if (!hold && idx == indices[net]) continue;
                    indices[net] = idx;
                    var row = rows[idx];
                    double at = hold ? now : start!.Value + row.T - rows[0].T;
                    peers[net].SendState(new TrainStatePacket(0, 0, row.Pos0, row.Lat, row.Lon,
                        0, 0, 0, 0, 0, 0, hold ? 0f : row.Speed, 0, 0, 0, TrainMotionFlags.None), at);
                }

                if (elapsed > longest + Math.Max(3.0, opts.Tail)) break;
                await Task.Delay(35, ct);
            }

            foreach (var (net, (rows, _)) in runs)
            {
                var here = await api.PositionAsync(vehicles[net], ct);
                if (here.HasValue)
                {
                    double gap = GeoProjection.Distance(here.Value, (rows[^1].Lat, rows[^1].Lon));
                    say(FormattableString.Invariant($"net:{net} final error {gap:F3} m"));
                }
                else
                {
                    say($"net:{net} telemetry unavailable");
                }
            }
        }
        finally
        {
            foreach (var peer in peers.Values)
            {
                peer.Bye();
                peer.Dispose();
            }
        }
    }

    private static WireTrain GoneTrain(uint net) => new(net, ProtocolConstants.GoneFormation, Guid.Empty, 0.0, 0);

    private static uint RandomU32()
    {
        Span<byte> buf = stackalloc byte[4];
        RandomNumberGenerator.Fill(buf);
        uint v = BitConverter.ToUInt32(buf);
        return v == 0 ? 1u : v;
    }
}
