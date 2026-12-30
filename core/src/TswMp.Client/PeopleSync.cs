using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TswMp.Api;
using TswMp.Protocol;
using TswMp.Server;

namespace TswMp.Client;

/// <summary>
/// Player avatars on foot and inside trains via run/people-me.txt and run/people.txt (10 Hz).
/// </summary>
public static class PeopleSync
{
    public const double PeriodSeconds = 0.1;
    public const double FreshSeconds = 2.0;

    public sealed record LocalReading(
        uint Seq,
        string? Vehicle,
        double InX, double InY, double InZ, float InYaw,
        double OutX, double OutY, double OutZ, float OutYaw,
        Pose Pose,
        Gender Gender,
        string Head,
        string Hair);

    public static LocalReading? Parse(string text)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length != 15 || words[^1] != "end") return null;
        if (!uint.TryParse(words[0], NumberStyles.None, CultureInfo.InvariantCulture, out uint seq)) return null;
        if (!int.TryParse(words[10], NumberStyles.Integer, CultureInfo.InvariantCulture, out int poseRaw)) return null;
        if (!int.TryParse(words[11], NumberStyles.Integer, CultureInfo.InvariantCulture, out int genderRaw)) return null;
        if (!Enum.IsDefined((Pose)poseRaw) || !Enum.IsDefined((Gender)genderRaw)) return null;

        var vals = new double[8];
        for (int i = 0; i < 8; i++)
        {
            if (!double.TryParse(words[2 + i], NumberStyles.Float, CultureInfo.InvariantCulture, out vals[i]) ||
                !double.IsFinite(vals[i]))
                return null;
        }
        string? vehicle = words[1] == "-" ? null : words[1];
        string head = words[12] == "-" ? "" : words[12];
        string hair = words[13] == "-" ? "" : words[13];
        return new LocalReading(
            seq, vehicle,
            vals[0], vals[1], vals[2], (float)vals[3],
            vals[4], vals[5], vals[6], (float)vals[7],
            (Pose)poseRaw, (Gender)genderRaw, head, hair);
    }

    public static (uint Net, byte Car) Carriage(string? vehicle, WorldSync world)
    {
        string tag = string.IsNullOrEmpty(vehicle) ? "" : world.Tag(vehicle);
        if (!tag.StartsWith("net:", StringComparison.Ordinal) ||
            !uint.TryParse(tag.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out uint net))
            return (0, 0);
        if (world.Local.GetValueOrDefault(net) == vehicle) return (net, 0);
        if (world.Members.TryGetValue(net, out var cars))
        {
            int idx = Array.IndexOf(cars, vehicle);
            if (idx >= 0 && idx < 64) return (net, (byte)idx);
        }
        return (0, 0);
    }

    public static string? VehicleAt(WirePerson p, WorldSync world)
    {
        string? front = world.VehicleOf($"net:{p.Net}");
        if (string.IsNullOrEmpty(front) || p.Car == 0) return front;
        if (world.Members.TryGetValue(p.Net, out var cars) && p.Car < cars.Length && cars[0] == front)
            return cars[p.Car];
        return null;
    }

    public static WirePerson? BuildPerson(LocalReading mine, WorldSync world)
    {
        var (net, car) = Carriage(mine.Vehicle, world);
        double x = net != 0 ? mine.InX : mine.OutX;
        double y = net != 0 ? mine.InY : mine.OutY;
        double z = net != 0 ? mine.InZ : mine.OutZ;
        float yaw = net != 0 ? mine.InYaw : mine.OutYaw;
        var person = new WirePerson(mine.Seq, net, car, x, y, z, yaw, mine.Pose, mine.Gender, mine.Head, mine.Hair);
        return person.IsValid() ? person : null;
    }

    public static List<string> FormatLines(
        IReadOnlyDictionary<uint, (double At, WirePerson Person)> known,
        WorldSync world,
        double now,
        Func<string, string>? plateKey = null)
    {
        plateKey ??= _ => "-";
        var outLines = new List<string>(known.Count);
        foreach (var (who, (when, p)) in known.OrderBy(kv => kv.Key))
        {
            string? vehicle = p.Net != 0 ? VehicleAt(p, world) : "-";
            if (now - when < FreshSeconds && !string.IsNullOrEmpty(vehicle))
            {
                string head = string.IsNullOrEmpty(p.Head) ? "-" : p.Head;
                string hair = string.IsNullOrEmpty(p.Hair) ? "-" : p.Hair;
                outLines.Add(FormattableString.Invariant(
                    $"{who} {p.Seq} {vehicle} {p.X:F1} {p.Y:F1} {p.Z:F1} {p.Yaw:F1} {(int)p.Pose} {(int)p.Gender} {head} {hair} {plateKey(p.Name)}\n"));
            }
        }
        return outLines;
    }

    public static async Task RunAsync(ConnectionLink link, string runFolder, WorldSync world, Action<string> say,
        string? painterExe = null, CancellationToken ct = default)
    {
        using var plates = new NamePlates(Path.Combine(runFolder, "names"), say, painterExe);
        await ExchangeAsync(link, runFolder, world, say, plates, ct);
    }

    public static async Task ExchangeAsync(ConnectionLink link, string runFolder, WorldSync world, Action<string> say,
        NamePlates plates, CancellationToken ct = default)
    {
        uint? last = null;
        var told = new HashSet<uint>();
        string? problem = null;
        var known = world.People;
        bool lost = false;

        string mePath = Path.Combine(runFolder, "people-me.txt");
        string outPath = Path.Combine(runFolder, "people.txt");

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(PeriodSeconds), ct);
            var client = link.Client;
            double now = GameClock.MonotonicSeconds();
            try
            {
                if (client != null)
                {
                    LocalReading? mine = null;
                    try
                    {
                        if (File.Exists(mePath))
                            mine = Parse(File.ReadAllText(mePath, Encoding.ASCII));
                    }
                    catch (IOException) { }

                    if (mine != null && last.HasValue && mine.Seq != last.Value)
                    {
                        var toldMe = BuildPerson(mine, world);
                        if (toldMe != null) client.SendPerson(toldMe);
                        bool isLost = toldMe == null;
                        if (lost != isLost)
                        {
                            lost = isLost;
                            say(lost
                                ? $"people: my place makes no sense, others do not see me: {mine.Vehicle ?? "-"}"
                                : "people: my place is known again");
                        }
                    }
                    if (mine != null) last = mine.Seq;

                    lock (client.SyncRoot)
                    {
                        foreach (var (who, news) in client.People)
                        {
                            if (!known.TryGetValue(who, out var existing) || news.ReceivedAt > existing.At)
                                known[who] = (news.ReceivedAt, news.Person);
                        }
                    }
                }

                foreach (uint gone in known.Where(kv => now - kv.Value.At > FreshSeconds).Select(kv => kv.Key).ToArray())
                    known.Remove(gone);

                foreach (uint who in known.Keys)
                {
                    if (!told.Contains(who))
                    {
                        string suffix = !string.IsNullOrEmpty(known[who].Person.Name) ? $" ({known[who].Person.Name})" : "";
                        say($"people: {who} is with you{suffix}");
                    }
                }
                foreach (uint who in told)
                {
                    if (!known.ContainsKey(who))
                        say($"people: {who} is out of sight");
                }
                told = [.. known.Keys];

                long stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 100;
                var sb = new StringBuilder();
                sb.Append(stamp.ToString(CultureInfo.InvariantCulture)).Append('\n');
                foreach (string l in FormatLines(known, world, now, plates.Key)) sb.Append(l);
                sb.Append("end\n");
                File.WriteAllText(outPath, sb.ToString(), Encoding.ASCII);
                problem = null;
            }
            catch (Exception ex) when (ex is IOException or FormatException && !ct.IsCancellationRequested)
            {
                if (ex.Message != problem)
                {
                    problem = ex.Message;
                    say($"people: skipped ({ex.Message})");
                }
            }
        }
    }

    /// <summary>Renders Cyrillic/Unicode player nameplates via TSWChat.exe --nick, caching PNGs by SHA-256 prefix.</summary>
    public sealed class NamePlates : IDisposable
    {
        private readonly string _folder;
        private readonly Action<string> _say;
        private readonly string? _painter;
        private readonly CancellationTokenSource _cts = new();
        private readonly HashSet<string> _ready = new(StringComparer.Ordinal);
        private readonly HashSet<string> _started = new(StringComparer.Ordinal);
        private readonly object _gate = new();

        public NamePlates(string folder, Action<string> say, string? painter = null)
        {
            _folder = folder;
            _say = say;
            _painter = painter;
        }

        public string Key(string? rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName)) return "-";
            string cleaned = WireChatRoom.DisplayName(rawName);
            if (string.IsNullOrEmpty(cleaned)) return "-";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(cleaned));
            string key = Convert.ToHexString(hash).ToLowerInvariant()[..24];
            lock (_gate)
            {
                if (_ready.Contains(key)) return key;
                if (_started.Add(key))
                    _ = Task.Run(() => PaintAsync(key, cleaned, _cts.Token));
                return "-";
            }
        }

        private async Task PaintAsync(string key, string name, CancellationToken ct)
        {
            string done = Path.Combine(_folder, $"{key}.png");
            string part = Path.Combine(_folder, $"{key}.part");
            try
            {
                if (!File.Exists(done))
                {
                    if (string.IsNullOrEmpty(_painter) || !File.Exists(_painter)) return;
                    Directory.CreateDirectory(_folder);
                    string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(name));
                    using var proc = new Process
                    {
                        StartInfo = new ProcessStartInfo
                        {
                            FileName = _painter,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                        },
                    };
                    proc.StartInfo.ArgumentList.Add("--nick");
                    proc.StartInfo.ArgumentList.Add(part);
                    proc.StartInfo.ArgumentList.Add(b64);
                    proc.Start();
                    using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    tCts.CancelAfter(TimeSpan.FromSeconds(15));
                    try
                    {
                        await proc.WaitForExitAsync(tCts.Token);
                    }
                    finally
                    {
                        if (!proc.HasExited)
                            try { proc.Kill(entireProcessTree: true); } catch { }
                    }
                    if (proc.ExitCode != 0 || !File.Exists(part))
                        throw new IOException($"code {proc.ExitCode}");
                    byte[] header = new byte[4];
                    using (var fs = File.OpenRead(part))
                        if (fs.Read(header, 0, 4) != 4 || header[0] != 0x89 || header[1] != (byte)'P' || header[2] != (byte)'N' || header[3] != (byte)'G')
                            throw new IOException("not a PNG");
                    File.Move(part, done, overwrite: true);
                }
                lock (_gate) _ready.Add(key);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _say($"people: no name over a player ({ex.Message})");
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _cts.Dispose();
        }
    }
}
