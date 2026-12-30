using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TswMp.Api;
using TswMp.Protocol;

namespace TswMp.Client;

/// <summary>Fixed order matching passenger.lua.</summary>
public enum Br422StreamKind
{
    CabDoors = 0,
    CabVisual = 1,
    Lights = 2,
    Destination = 3,
    Passenger = 4,
}

public sealed class Br422Sample
{
    public byte[]? Bytes { get; }
    public ushort[]? UShorts { get; }

    public Br422Sample(byte[] bytes) => Bytes = bytes;
    public Br422Sample(ushort[] ushorts) => UShorts = ushorts;

    public bool ValueEquals(Br422Sample? other)
    {
        if (other == null) return false;
        if (Bytes != null && other.Bytes != null) return Bytes.AsSpan().SequenceEqual(other.Bytes);
        if (UShorts != null && other.UShorts != null) return UShorts.AsSpan().SequenceEqual(other.UShorts);
        return false;
    }

    public object RawArray => (object?)Bytes ?? UShorts!;
}

/// <summary>
/// Synchronizes real BR 422 cab doors, cab visuals, exterior lights, destination boards and passenger doors.
/// </summary>
public static class Br422Sync
{
    public const double TtlSeconds = 0.85;
    public const byte DoorMissing = ProtocolConstants.DoorMissing;
    public const ushort VisualMissing = ProtocolConstants.CabMissing;

    public static readonly Br422StreamKind[] AllStreams =
    [
        Br422StreamKind.CabDoors,
        Br422StreamKind.CabVisual,
        Br422StreamKind.Lights,
        Br422StreamKind.Destination,
        Br422StreamKind.Passenger,
    ];

    public static readonly byte[] SecuredPassengerDoors = BuildSecured();

    private static readonly Regex PaxRegex = new(@"\A(?:[012][012][0123]|---){24}\z", RegexOptions.Compiled);
    private static readonly Regex LightsRegex = new(@"\A[0-9]{1,5},[0-9]{1,5}\z", RegexOptions.Compiled);
    private static readonly Regex DestRegex = new(@"\A(?:[0-9]{2}[01]{2}){4}\z", RegexOptions.Compiled);
    private static readonly Regex CabDoorsRegex = new(@"\A(?:[012][012][0123]){6}\z", RegexOptions.Compiled);
    private static readonly Regex VisualRegex = new(@"\A(?:[0-9]{1,5},){23}[0-9]{1,5}\z", RegexOptions.Compiled);

    public sealed record StreamSpec(string Key, string Label, string EventName, int Count, double RefreshSeconds);

    public static readonly Dictionary<Br422StreamKind, StreamSpec> Specs = new()
    {
        [Br422StreamKind.CabDoors] = new("cabdoor", "BR 422 cab doors", "cabdoor", 6, 0.75),
        [Br422StreamKind.CabVisual] = new("visual", "BR 422 cab visuals", "cabvisual", Br422.VisualSlotCount, 0.95),
        [Br422StreamKind.Lights] = new("light", "BR 422 lights", "light", 2, 0.40),
        [Br422StreamKind.Destination] = new("dest", "BR 422 boards", "destination", 4, 1.50),
        [Br422StreamKind.Passenger] = new("pax", "passenger doors", "passenger", 24, 0.40),
    };

    private static byte[] BuildSecured()
    {
        var arr = new byte[Br422.PassengerDoorCount * 3];
        for (int i = 0; i < arr.Length; i += 3)
        {
            arr[i] = 2;
            arr[i + 1] = 2;
            arr[i + 2] = 1;
        }
        return arr;
    }

    public static string Formation(uint net) => $"net:{net}|{Br422.ModelClass}";

    public static bool IsValidPassenger(ReadOnlySpan<byte> v)
    {
        if (v.Length != Br422.PassengerDoorCount * 3) return false;
        bool anyPresent = false;
        for (int i = 0; i < v.Length; i += 3)
        {
            byte st = v[i], tgt = v[i + 1], lk = v[i + 2];
            if (st == DoorMissing || tgt == DoorMissing || lk == DoorMissing)
            {
                if (!(st == DoorMissing && tgt == DoorMissing && lk == DoorMissing)) return false;
                continue;
            }
            if (st > 2 || tgt > 2 || lk > 3) return false;
            anyPresent = true;
        }
        return anyPresent;
    }

    public static bool IsValidLights(ReadOnlySpan<ushort> v) =>
        v.Length == Br422.ExteriorLightCount && v[0] <= 10000 && v[1] <= 10000;

    public static bool IsValidDestination(ReadOnlySpan<byte> v)
    {
        if (v.Length != Br422.CarCount * 3) return false;
        for (int i = 0; i < v.Length; i += 3)
            if (v[i] > Br422.MaxDestinationId || v[i + 1] > 1 || v[i + 2] > 1) return false;
        return true;
    }

    public static bool IsValidCabDoors(ReadOnlySpan<byte> v)
    {
        if (v.Length != Br422.CabDoorCount * 3) return false;
        for (int i = 0; i < v.Length; i += 3)
            if (v[i] > 2 || v[i + 1] > 2 || v[i + 2] > 3) return false;
        return true;
    }

    public static bool IsValidVisual(ReadOnlySpan<ushort> v)
    {
        if (v.Length != Br422.VisualSlotCount) return false;
        bool anyInput = false;
        for (int i = 0; i < Br422.VisualInputCount; i++)
        {
            if (v[i] > 10000 && v[i] != VisualMissing) return false;
            if (v[i] != VisualMissing) anyInput = true;
        }
        for (int i = Br422.VisualInputCount; i < Br422.VisualSlotCount; i++)
            if (v[i] is not (0 or 1 or VisualMissing)) return false;
        return anyInput;
    }

    public static byte[]? ParsePassenger(string? line, string vehicle)
    {
        string? data = ExtractPayload(line, $"paxread: {vehicle} ");
        if (data == null || !PaxRegex.IsMatch(data)) return null;
        var res = new byte[Br422.PassengerDoorCount * 3];
        for (int i = 0; i < 72; i += 3)
        {
            if (data[i] == '-')
            {
                res[i] = res[i + 1] = res[i + 2] = DoorMissing;
            }
            else
            {
                res[i] = (byte)(data[i] - '0');
                res[i + 1] = (byte)(data[i + 1] - '0');
                res[i + 2] = (byte)(data[i + 2] - '0');
            }
        }
        return IsValidPassenger(res) ? res : null;
    }

    public static ushort[]? ParseLights(string? line, string vehicle)
    {
        string? data = ExtractPayload(line, $"lightread: {vehicle} ");
        if (data == null || !LightsRegex.IsMatch(data)) return null;
        var parts = data.Split(',');
        if (!ushort.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out ushort f) ||
            !ushort.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out ushort r))
            return null;
        ushort[] vals = [f, r];
        return IsValidLights(vals) ? vals : null;
    }

    public static byte[]? ParseDestination(string? line, string vehicle)
    {
        string? data = ExtractPayload(line, $"destread: {vehicle} ");
        if (data == null || !DestRegex.IsMatch(data)) return null;
        var res = new byte[12];
        for (int c = 0; c < 4; c++)
        {
            int s = c * 4;
            res[c * 3] = byte.Parse(data.AsSpan(s, 2), NumberStyles.None, CultureInfo.InvariantCulture);
            res[c * 3 + 1] = (byte)(data[s + 2] - '0');
            res[c * 3 + 2] = (byte)(data[s + 3] - '0');
        }
        return IsValidDestination(res) ? res : null;
    }

    public static byte[]? ParseCabDoors(string? line, string vehicle)
    {
        string? data = ExtractPayload(line, $"cabdoorread: {vehicle} ");
        if (data == null || !CabDoorsRegex.IsMatch(data)) return null;
        var res = new byte[18];
        for (int i = 0; i < 18; i++) res[i] = (byte)(data[i] - '0');
        return IsValidCabDoors(res) ? res : null;
    }

    public static ushort[]? ParseVisual(string? line, string vehicle)
    {
        string? data = ExtractPayload(line, $"visualread: {vehicle} ");
        if (data == null || !VisualRegex.IsMatch(data)) return null;
        var parts = data.Split(',');
        var res = new ushort[Br422.VisualSlotCount];
        for (int i = 0; i < res.Length; i++)
        {
            if (!ushort.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out res[i]))
                return null;
        }
        return IsValidVisual(res) ? res : null;
    }

    public static Br422Sample? ParseStream(Br422StreamKind kind, string? line, string vehicle) => kind switch
    {
        Br422StreamKind.CabDoors => ParseCabDoors(line, vehicle) is { } cd ? new Br422Sample(cd) : null,
        Br422StreamKind.CabVisual => ParseVisual(line, vehicle) is { } vis ? new Br422Sample(vis) : null,
        Br422StreamKind.Lights => ParseLights(line, vehicle) is { } lt ? new Br422Sample(lt) : null,
        Br422StreamKind.Destination => ParseDestination(line, vehicle) is { } dst ? new Br422Sample(dst) : null,
        Br422StreamKind.Passenger => ParsePassenger(line, vehicle) is { } pax ? new Br422Sample(pax) : null,
        _ => null,
    };

    public static string PackValues(Br422StreamKind kind, Br422Sample sample)
    {
        switch (kind)
        {
            case Br422StreamKind.Destination:
                {
                    var v = sample.Bytes!;
                    var sb = new StringBuilder(16);
                    for (int i = 0; i < 12; i += 3)
                        sb.Append(FormattableString.Invariant($"{v[i]:00}{v[i + 1]}{v[i + 2]}"));
                    return sb.ToString();
                }
            case Br422StreamKind.Lights:
            case Br422StreamKind.CabVisual:
                return string.Join(',', sample.UShorts!);
            default:
                {
                    var v = sample.Bytes!;
                    var chars = new char[v.Length];
                    for (int i = 0; i < v.Length; i++)
                        chars[i] = v[i] == DoorMissing ? '-' : (char)('0' + v[i]);
                    return new string(chars);
                }
        }
    }

    public static Dictionary<Br422StreamKind, Br422Sample?> ParseSections(
        string? reply, string prefix, IReadOnlyList<Br422StreamKind> layout)
    {
        var result = new Dictionary<Br422StreamKind, Br422Sample?>();
        if (string.IsNullOrEmpty(reply)) return result;
        int idx = reply.IndexOf(prefix, StringComparison.Ordinal);
        if (idx < 0) return result;
        var prefixParts = prefix.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (prefixParts.Length < 2) return result;
        string vehicle = prefixParts[1];
        var fields = reply[(idx + prefix.Length)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != layout.Count) return result;

        for (int i = 0; i < layout.Count; i++)
        {
            if (fields[i] == "-") continue;
            var kind = layout[i];
            var spec = Specs[kind];
            result[kind] = ParseStream(kind, $"{spec.Key}read: {vehicle} {fields[i]}", vehicle);
        }
        return result;
    }

    public static int CountMatches(Br422StreamKind kind, Br422Sample wanted, Br422Sample received)
    {
        if (kind is Br422StreamKind.Lights or Br422StreamKind.CabVisual)
        {
            var a = wanted.UShorts!;
            var b = received.UShorts!;
            int n = Math.Min(a.Length, b.Length);
            int count = 0;
            for (int i = 0; i < n; i++)
            {
                if (a[i] == VisualMissing) continue;
                bool ok = i >= Br422.VisualInputCount ? a[i] == b[i] : Math.Abs(a[i] - b[i]) <= 1;
                if (ok) count++;
            }
            return count;
        }
        else
        {
            var a = wanted.Bytes!;
            var b = received.Bytes!;
            int count = 0;
            for (int i = 0; i + 2 < a.Length && i + 2 < b.Length; i += 3)
            {
                if (a[i] != DoorMissing && a[i] == b[i] && a[i + 1] == b[i + 1] && a[i + 2] == b[i + 2])
                    count++;
            }
            return count;
        }
    }

    public static (string Vehicle, uint Net, string[] Members)? FindSource(FleetManager fleet)
    {
        var world = fleet.World;
        string? mine = fleet.Mine;
        if (string.IsNullOrEmpty(mine) || mine != world.Mine) return null;
        string tag = world.Tag(mine);
        if (!tag.StartsWith("net:", StringComparison.Ordinal) ||
            !uint.TryParse(tag.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out uint net))
            return null;
        if (!world.Trains.TryGetValue(net, out var train) || train.Formation != Br422.Formation) return null;
        if (world.VehicleOf(tag) != mine) return null;
        if (!world.Members.TryGetValue(net, out var members) || members.Length != 4 ||
            members.Distinct().Count() != 4 || members[0] != mine)
            return null;
        if (fleet.Link.Hello.Formation != Formation(net)) return null;
        return (mine, net, members);
    }

    public sealed record TargetMatch(string Vehicle, Task WorkerTask, uint Net, Br422Sample Sample, double FrameReceivedAt, double ChangedAt)
    {
        public bool SameAs(TargetMatch? other) =>
            other != null && Vehicle == other.Vehicle && ReferenceEquals(WorkerTask, other.WorkerTask) &&
            Net == other.Net && Sample.ValueEquals(other.Sample);
    }

    public static TargetMatch? FindTarget(FleetManager fleet, UdpClientPeer client, uint pid, double now, Br422StreamKind kind)
    {
        double receivedAt;
        uint seq, net;
        Br422Sample sample;
        TrainStatePacket? state;
        double changedAt;
        string formation;
        int driversOnNet = 0;

        lock (client.SyncRoot)
        {
            if (!TryGetFrameLocked(client, pid, kind, out receivedAt, out seq, out net, out sample!)) return null;
            if (now - receivedAt >= TtlSeconds) return null;
            if (!client.Changed.TryGetValue(pid, out changedAt) || now - changedAt >= TtlSeconds) return null;
            if (!client.Others.TryGetValue(pid, out state)) return null;
            if (unchecked(state.Seq - seq) > 12) return null;
            if ((state.Flags & TrainMotionFlags.OnFoot) != 0) return null;
            if (kind == Br422StreamKind.Passenger && MathF.Abs(state.Speed) >= 0.02f &&
                !sample.Bytes!.AsSpan().SequenceEqual(SecuredPassengerDoors))
                return null;
            if (!client.Roster.TryGetValue(pid, out var rInfo)) return null;
            formation = rInfo.Formation;
            if (formation != Formation(net)) return null;
            string netTag = $"net:{net}";
            foreach (var (_, rForm) in client.Roster.Values)
                if (rForm.Split('|', 2)[0] == netTag) driversOnNet++;
            if (driversOnNet != 1) return null;
        }

        var world = fleet.World;
        string tag = $"net:{net}";
        string? vehicle = world.VehicleOf(tag);
        if (!world.Trains.TryGetValue(net, out var train) || train.Formation != Br422.Formation || string.IsNullOrEmpty(vehicle))
            return null;
        if (!world.Members.TryGetValue(net, out var members) || members.Length != 4 ||
            members.Distinct().Count() != 4 || members[0] != vehicle)
            return null;
        if ((fleet.Mine != null && members.Contains(fleet.Mine)) ||
            (world.Mine != null && members.Contains(world.Mine)))
            return null;
        if (fleet.TryGetWorker(vehicle, out uint owner, out var task) && owner == pid && !task.IsCompleted)
            return new TargetMatch(vehicle, task, net, sample, receivedAt, changedAt);
        return null;
    }

    private static bool TryGetFrameLocked(UdpClientPeer client, uint pid, Br422StreamKind kind,
        out double receivedAt, out uint seq, out uint net, out Br422Sample? sample)
    {
        receivedAt = 0; seq = 0; net = 0; sample = null;
        switch (kind)
        {
            case Br422StreamKind.CabDoors:
                if (!client.CabDoors.TryGetValue(pid, out var cd)) return false;
                (receivedAt, seq, net, sample) = (cd.ReceivedAt, cd.Seq, cd.Net, new Br422Sample(cd.Values));
                return true;
            case Br422StreamKind.CabVisual:
                if (!client.CabVisuals.TryGetValue(pid, out var vis)) return false;
                (receivedAt, seq, net, sample) = (vis.ReceivedAt, vis.Seq, vis.Net, new Br422Sample(vis.Values));
                return true;
            case Br422StreamKind.Lights:
                if (!client.Lights.TryGetValue(pid, out var lt)) return false;
                (receivedAt, seq, net, sample) = (lt.ReceivedAt, lt.Seq, lt.Net, new Br422Sample(lt.Values));
                return true;
            case Br422StreamKind.Destination:
                if (!client.Destinations.TryGetValue(pid, out var dst)) return false;
                (receivedAt, seq, net, sample) = (dst.ReceivedAt, dst.Seq, dst.Net, new Br422Sample(dst.Values));
                return true;
            case Br422StreamKind.Passenger:
                if (!client.Passengers.TryGetValue(pid, out var pax)) return false;
                (receivedAt, seq, net, sample) = (pax.ReceivedAt, pax.Seq, pax.Net, new Br422Sample(pax.Values));
                return true;
            default:
                return false;
        }
    }

    private static void SendStream(UdpClientPeer client, Br422StreamKind kind, uint net, Br422Sample sample)
    {
        switch (kind)
        {
            case Br422StreamKind.CabDoors: client.SendCabDoors(net, sample.Bytes!); break;
            case Br422StreamKind.CabVisual: client.SendCabVisuals(net, sample.UShorts!); break;
            case Br422StreamKind.Lights: client.SendLights(net, sample.UShorts![0], sample.UShorts![1]); break;
            case Br422StreamKind.Destination: client.SendDestinations(net, sample.Bytes!); break;
            case Br422StreamKind.Passenger: client.SendPassenger(net, sample.Bytes!); break;
        }
    }

    public static async Task RunAsync(FleetManager fleet, Action<string> say,
        IReadOnlyList<Br422StreamKind> enabled, DriveRecorder? recorder = null,
        bool? forceBatch = null, CancellationToken ct = default)
    {
        if (enabled.Count == 0) return;
        bool batch = forceBatch ?? (enabled.Count > 1 || enabled[0] is Br422StreamKind.CabDoors or Br422StreamKind.CabVisual);
        Br422StreamKind[] layout = batch ? AllStreams : [enabled[0]];
        var enabledSet = new HashSet<Br422StreamKind>(enabled);
        string mask = string.Concat(layout.Select(p => enabledSet.Contains(p) ? '1' : '0'));
        string command = batch ? "br" : Specs[enabled[0]].Key;
        int intervalMs = batch ? 140 : (enabled[0] == Br422StreamKind.Destination ? 350 : 200);

        var world = fleet.World;
        var mod = fleet.Mod;
        var link = fleet.Link;
        (UdpClientPeer? Client, string? Session) previous = (null, null);
        var sent = new Dictionary<Br422StreamKind, (uint Net, Br422Sample Sample)?>();
        var applied = new Dictionary<(uint Pid, Br422StreamKind Kind), (TargetMatch Match, double At)>();
        var warned = new Dictionary<(uint Pid, Br422StreamKind Kind), string?>();
        string? generalWarn = null;

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(intervalMs, ct);
            var client = link.Client;
            string? session = world.Session;
            if (client == null || !world.Ready || string.IsNullOrEmpty(session) || world.ClockMs == null)
                continue;

            if (!ReferenceEquals(previous.Client, client) || previous.Session != session)
            {
                previous = (client, session);
                sent.Clear();
                applied.Clear();
                warned.Clear();
                generalWarn = null;
            }

            bool Connected() => ReferenceEquals(client, link.Client) && session == world.Session && world.Ready;

            try
            {
                var local = FindSource(fleet);
                if (local != null)
                {
                    var (mine, net, members) = local.Value;
                    string prefix = $"{command}read: {mine} ";
                    string suffix = batch ? " " + mask : "";
                    string? line = await mod.AskAsync($"{command}read {mine}{suffix}", prefix, 0.7, ct: ct);
                    var currentLocal = FindSource(fleet);
                    if (!Connected() || currentLocal == null || currentLocal.Value.Vehicle != mine ||
                        currentLocal.Value.Net != net || !currentLocal.Value.Members.SequenceEqual(members))
                        continue;

                    var samples = ParseSections(line, prefix, layout);
                    foreach (var p in enabled)
                    {
                        var spec = Specs[p];
                        if (!samples.TryGetValue(p, out var sample) || sample == null)
                        {
                            if (!sent.TryGetValue(p, out var prevVal) || prevVal != null)
                            {
                                sent[p] = null;
                                say($"{spec.Label}: waiting for BR 422 controls");
                            }
                            continue;
                        }
                        SendStream(client, p, net, sample);
                        bool hadPrev = sent.TryGetValue(p, out var oldSent) && oldSent != null;
                        if (!hadPrev || oldSent!.Value.Net != net || !oldSent.Value.Sample.ValueEquals(sample))
                            recorder?.Note(spec.EventName + "_tx", [net, sample.RawArray]);
                        if (!hadPrev)
                            say($"{spec.Label}: sending net:{net}");
                        sent[p] = (net, sample);
                    }
                }
                else
                {
                    sent.Clear();
                }

                var peers = new SortedSet<uint>();
                lock (client.SyncRoot)
                {
                    foreach (var p in enabled)
                    {
                        IEnumerable<uint> keys = p switch
                        {
                            Br422StreamKind.CabDoors => client.CabDoors.Keys,
                            Br422StreamKind.CabVisual => client.CabVisuals.Keys,
                            Br422StreamKind.Lights => client.Lights.Keys,
                            Br422StreamKind.Destination => client.Destinations.Keys,
                            Br422StreamKind.Passenger => client.Passengers.Keys,
                            _ => [],
                        };
                        foreach (uint pid in keys)
                            if (client.Roster.ContainsKey(pid)) peers.Add(pid);
                    }
                }

                foreach (var key in applied.Keys.Where(k => !peers.Contains(k.Pid)).ToArray())
                {
                    applied.Remove(key);
                    warned.Remove(key);
                }

                foreach (uint pid in peers)
                {
                    if (!Connected()) break;
                    double now = GameClock.MonotonicSeconds();
                    var due = new Dictionary<Br422StreamKind, TargetMatch>();
                    double expires = double.PositiveInfinity;

                    foreach (var p in enabled)
                    {
                        var item = FindTarget(fleet, client, pid, now, p);
                        if (item == null) continue;
                        if (applied.TryGetValue((pid, p), out var prev) &&
                            prev.Match.SameAs(item) && now - prev.At < Specs[p].RefreshSeconds)
                            continue;
                        due[p] = item;
                        expires = Math.Min(expires, Math.Min(item.FrameReceivedAt, item.ChangedAt) + TtlSeconds);
                    }
                    if (due.Count == 0) continue;

                    var first = due.Values.First();
                    if (due.Values.Any(x => x.Vehicle != first.Vehicle || !ReferenceEquals(x.WorkerTask, first.WorkerTask) || x.Net != first.Net))
                        continue;

                    double deadlineMs = world.ClockMs() + (expires - now) * 1000.0;
                    string packed = string.Join(' ', layout.Select(p => due.TryGetValue(p, out var m) ? PackValues(p, m.Sample) : "-"));
                    string prefix = $"{command}apply: {first.Vehicle} ";
                    string args = batch
                        ? FormattableString.Invariant($"{deadlineMs:F2} {packed}")
                        : FormattableString.Invariant($"{packed} {deadlineMs:F2}");

                    bool Guard()
                    {
                        double at = GameClock.MonotonicSeconds();
                        return Connected() && at < expires &&
                            due.All(kv => FindTarget(fleet, client, pid, at, kv.Key) is { } cur && cur.SameAs(kv.Value));
                    }

                    string? reply = await mod.AskAsync($"{command}apply {first.Vehicle} {args}", prefix, 0.9, Guard, ct);
                    var results = ParseSections(reply, prefix, layout);
                    foreach (var (p, item) in due)
                    {
                        var spec = Specs[p];
                        var key = (pid, p);
                        if (!results.TryGetValue(p, out var res) || res == null)
                        {
                            if (!warned.TryGetValue(key, out var prevWarn) || prevWarn != reply)
                            {
                                warned[key] = reply;
                                string why = (reply ?? "no answer").Split(" error: ")[^1].Trim();
                                if (why.Length > 80) why = why[^80..];
                                if (!string.IsNullOrEmpty(reply) && reply.Contains(prefix, StringComparison.Ordinal))
                                    why = "section unavailable";
                                say($"{spec.Label}: copy net:{first.Net} waiting ({why})");
                            }
                            continue;
                        }

                        int matched = CountMatches(p, item.Sample, res);
                        string matchKey = "m:" + matched.ToString(CultureInfo.InvariantCulture);
                        bool itemChanged = !applied.TryGetValue(key, out var oldApplied) || !oldApplied.Match.SameAs(item);
                        if (itemChanged || warned.GetValueOrDefault(key) != matchKey)
                            recorder?.Note(spec.EventName + "_rx", [first.Net, item.Sample.RawArray, res.RawArray]);
                        if (warned.GetValueOrDefault(key) != matchKey)
                        {
                            say($"{spec.Label}: copy net:{first.Net} matched={matched}/{spec.Count}");
                            warned[key] = matchKey;
                        }
                        if (p is Br422StreamKind.Destination or Br422StreamKind.CabDoors && matched != spec.Count)
                            applied.Remove(key);
                        else
                            applied[key] = (item, now);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or FormatException or InvalidOperationException && !ct.IsCancellationRequested)
            {
                if (generalWarn != ex.Message)
                {
                    generalWarn = ex.Message;
                    say($"BR 422: skipped ({ex.Message})");
                }
            }
        }
    }

    private static string? ExtractPayload(string? line, string prefix)
    {
        if (string.IsNullOrEmpty(line)) return null;
        int idx = line.IndexOf(prefix, StringComparison.Ordinal);
        return idx < 0 ? null : line[(idx + prefix.Length)..].Trim();
    }
}
