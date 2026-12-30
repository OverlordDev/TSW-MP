using System.Globalization;
using System.Text.RegularExpressions;
using TswMp.Api;
using TswMp.Protocol;

namespace TswMp.Client;

/// <summary>
/// Mirrors the two cabs of the player's BR 146 on active, unoccupied kinematic copies.
/// Driving controls go from the driver to copies (RunDriverCabAsync). Doors, windows, blinds,
/// lights and wipers are shared by everybody near the train (SharedCabSync).
/// </summary>
public static class CabSync
{
    public const double TtlSeconds = 0.85;
    public const int DoorCount = 4;
    public const int SharedCount = Br146.SharedControlCount;
    public const int ControlCount = Br146.ControlCount;
    public const ushort Missing = ProtocolConstants.CabMissing;

    private static readonly Regex CabReadValuesRegex =
        new(@"\A[0-9]{1,5}(,[0-9]{1,5}){41}\z", RegexOptions.Compiled);

    public static string Formation(uint net) => $"net:{net}|{Br146.ModelClass}";

    public static bool IsValid(ReadOnlySpan<ushort> values)
    {
        if (values.Length != ControlCount) return false;
        bool anyPresent = false;
        for (int i = 0; i < values.Length; i++)
        {
            ushort v = values[i];
            if (v > 10000 && v != Missing) return false;
            if (v != Missing) anyPresent = true;
        }
        return anyPresent;
    }

    public static ushort[]? Parse(string? line, string vehicle)
    {
        string prefix = $"cabread: {vehicle} ";
        if (string.IsNullOrEmpty(line)) return null;
        int idx = line.IndexOf(prefix, StringComparison.Ordinal);
        if (idx < 0) return null;
        string data = line[(idx + prefix.Length)..].Trim();
        if (!CabReadValuesRegex.IsMatch(data)) return null;
        var parts = data.Split(',');
        var values = new ushort[ControlCount];
        for (int i = 0; i < ControlCount; i++)
        {
            if (!ushort.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out values[i]))
                return null;
        }
        return IsValid(values) ? values : null;
    }

    public static Dictionary<string, ushort[]>? ParseNearby(string? line)
    {
        if (string.IsNullOrEmpty(line)) return null;
        int idx = line.IndexOf("cabnear: ", StringComparison.Ordinal);
        if (idx < 0) return null;
        var found = new Dictionary<string, ushort[]>(StringComparer.Ordinal);
        string tail = line[(idx + 9)..];
        foreach (string part in tail.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            int slash = part.IndexOf('/');
            if (slash <= 0 || slash + 1 >= part.Length) continue;
            string vehicle = part[..slash];
            string data = part[(slash + 1)..];
            var values = Parse($"cabread: {vehicle} {data}", vehicle);
            if (values != null) found[vehicle] = values;
        }
        return found;
    }

    public static (string Vehicle, Task WorkerTask, ushort[] Values)? FindTarget(
        FleetManager fleet, UdpClientPeer client, uint pid, double now)
    {
        UdpClientPeer.EquipmentFrame<ushort[]>? frame;
        TrainStatePacket? state;
        double changedAt;
        string formation;
        int driversOnNet = 0;

        lock (client.SyncRoot)
        {
            if (!client.Cabs.TryGetValue(pid, out frame)) return null;
            if (now - frame.ReceivedAt >= TtlSeconds) return null;
            if (!client.Changed.TryGetValue(pid, out changedAt) || now - changedAt >= TtlSeconds) return null;
            if (!client.Others.TryGetValue(pid, out state)) return null;
            if (unchecked(state.Seq - frame.Seq) > 24) return null;
            if (!client.Roster.TryGetValue(pid, out var rInfo)) return null;
            formation = rInfo.Formation;
            string netTag = $"net:{frame.Net}";
            foreach (var (_, rForm) in client.Roster.Values)
            {
                if (rForm.Split('|', 2)[0] == netTag) driversOnNet++;
            }
        }

        var world = fleet.World;
        string tag = $"net:{frame.Net}";
        string? vehicle = world.VehicleOf(tag);
        if (string.IsNullOrEmpty(vehicle) || vehicle == fleet.Mine || vehicle == world.Mine) return null;
        if (!world.Trains.TryGetValue(frame.Net, out var train) || train.Formation != Br146.Formation) return null;
        if (formation != Formation(frame.Net) || driversOnNet != 1) return null;

        if (fleet.TryGetWorker(vehicle, out uint owner, out var task) && owner == pid && !task.IsCompleted)
            return (vehicle, task, frame.Values);
        return null;
    }

    public static async Task RunDriverCabAsync(FleetManager fleet, Action<string> say,
        DriveRecorder? recorder = null, CancellationToken ct = default)
    {
        var world = fleet.World;
        var mod = fleet.Mod;
        var link = fleet.Link;
        (UdpClientPeer? Client, string? Session) previous = (null, null);
        ushort[]? sent = null;
        bool sentWaiting = false;
        var applied = new Dictionary<uint, (string Vehicle, Task WorkerTask, ushort[] Values, double At)>();
        var warnings = new Dictionary<uint, string>();
        string? generalWarning = null;

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(200, ct);
            var client = link.Client;
            string? session = world.Session;
            if (client == null || !world.Ready || string.IsNullOrEmpty(session)) continue;

            if (!ReferenceEquals(previous.Client, client) || previous.Session != session)
            {
                previous = (client, session);
                sent = null;
                sentWaiting = false;
                applied.Clear();
                warnings.Clear();
                generalWarning = null;
            }

            try
            {
                string? mine = fleet.Mine;
                if (!string.IsNullOrEmpty(mine) && mine == world.Mine &&
                    link.Hello.Formation.EndsWith("|" + Br146.ModelClass, StringComparison.Ordinal))
                {
                    string tag = world.Tag(mine);
                    if (tag.StartsWith("net:", StringComparison.Ordinal) && world.VehicleOf(tag) == mine &&
                        uint.TryParse(tag.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out uint net) &&
                        link.Hello.Formation == Formation(net))
                    {
                        string? line = await mod.AskAsync($"cabread {mine}", $"cabread: {mine} ", 0.7, ct: ct);
                        var values = Parse(line, mine);
                        if (!ReferenceEquals(client, link.Client) || session != world.Session) continue;

                        if (values != null)
                        {
                            client.SendCab(net, values);
                            if (sent == null || !values.AsSpan().SequenceEqual(sent))
                                recorder?.Note("cab_tx", [net, values]);
                            if (sent == null)
                            {
                                int active = values.Count(v => v != Missing);
                                say($"cab: sending net:{net} controls={active}");
                            }
                            sent = values;
                            sentWaiting = false;
                            world.OwnCab = (mine, values, GameClock.MonotonicSeconds());
                        }
                        else if (!sentWaiting)
                        {
                            sent = null;
                            sentWaiting = true;
                            say("cab: waiting for local driver controls");
                        }
                    }
                }

                uint[] cabPids;
                lock (client.SyncRoot) cabPids = [.. client.Cabs.Keys];
                var activeSet = new HashSet<uint>(cabPids);
                foreach (uint gone in applied.Keys.Where(k => !activeSet.Contains(k)).ToArray())
                    applied.Remove(gone);

                foreach (uint pid in cabPids)
                {
                    if (!ReferenceEquals(client, link.Client) || session != world.Session) break;
                    double now = GameClock.MonotonicSeconds();
                    var found = FindTarget(fleet, client, pid, now);
                    if (found == null) continue;

                    var (vehicle, task, rawValues) = found.Value;
                    ushort[] values = rawValues;
                    if (world.Near.ContainsKey(vehicle))
                    {
                        values = new ushort[ControlCount];
                        Array.Fill(values, Missing, 0, SharedCount);
                        Array.Copy(rawValues, SharedCount, values, SharedCount, ControlCount - SharedCount);
                    }

                    bool hasOld = applied.TryGetValue(pid, out var old);
                    bool sameItem = hasOld && old.Vehicle == vehicle && ReferenceEquals(old.WorkerTask, task) &&
                        old.Values.AsSpan().SequenceEqual(values);
                    if (sameItem && now - old.At < 1.0) continue;

                    string csv = string.Join(',', values);
                    string prefix = $"cabapply: {vehicle} ";
                    string? reply = await mod.AskAsync($"cabapply {vehicle} {csv}", prefix, 0.7, ct: ct);
                    if (!string.IsNullOrEmpty(reply) && reply.Contains(prefix, StringComparison.Ordinal))
                    {
                        string matched = reply.Split("matched=")[^1].Trim();
                        if (!sameItem) recorder?.Note("cab_rx", [pid, values, matched]);
                        int expected = values.Count(v => v != Missing);
                        string warnKey = matched == expected.ToString(CultureInfo.InvariantCulture) ? "ok" : matched;
                        if (!hasOld || warnings.GetValueOrDefault(pid) != warnKey)
                            say($"cab: copy pid={pid} matched={matched}/{expected}");
                        warnings[pid] = warnKey;
                        applied[pid] = (vehicle, task, values, now);
                    }
                    else if (warnings.GetValueOrDefault(pid) != "waiting")
                    {
                        warnings[pid] = "waiting";
                        say($"cab: waiting for active kinematic copy pid={pid}");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or FormatException or InvalidOperationException && !ct.IsCancellationRequested)
            {
                if (generalWarning != ex.Message)
                {
                    generalWarning = ex.Message;
                    say($"cab: sample skipped ({ex.Message})");
                }
            }
        }
    }

    public static Task RunSharedCabAsync(FleetManager fleet, Action<string> say,
        DriveRecorder? recorder = null, CancellationToken ct = default) =>
        new SharedCabSync(fleet, say, recorder).RunAsync(ct);
}

/// <summary>
/// Tracks one BR 146's shared doors/windows/blinds/lights/wipers in the local game
/// and reconciles local hand movements with server state.
/// </summary>
public sealed class CabDoorsTracker
{
    public const double Settle = 0.6;
    public const double Click = 1.2;
    public const double Turn = 0.5;
    public const double Travel = 2.0;

    private readonly ushort?[] _raw = new ushort?[CabSync.SharedCount];
    private readonly ushort?[] _seen = new ushort?[CabSync.SharedCount];
    private readonly ushort?[] _acted = new ushort?[CabSync.SharedCount];
    private readonly double[] _setAt = new double[CabSync.SharedCount];

    public IReadOnlyList<ushort?> Seen => _seen;

    public CabDoorsTracker(ReadOnlySpan<ushort> values)
    {
        Array.Fill(_setAt, double.NegativeInfinity);
        int len = Math.Min(values.Length, CabSync.SharedCount);
        for (int i = 0; i < len; i++)
        {
            ushort? v = values[i] == CabSync.Missing ? null : values[i];
            _raw[i] = v;
            _seen[i] = i >= CabSync.DoorCount || v is 0 or 10000 ? v : null;
        }
    }

    public Dictionary<byte, ushort> Look(ReadOnlySpan<ushort> values, double now)
    {
        var changes = new Dictionary<byte, ushort>();
        int len = Math.Min(values.Length, CabSync.SharedCount);
        for (int i = 0; i < len; i++)
        {
            ushort v = values[i];
            if (v == CabSync.Missing) continue;
            ushort? old = _raw[i];
            _raw[i] = v;
            double since = now - _setAt[i];

            if (i < CabSync.DoorCount)
            {
                if (!old.HasValue || (v == old.Value && v is not (0 or 10000)))
                    continue;
                ushort going = v == old.Value ? v : v > old.Value ? (ushort)10000 : (ushort)0;
                if (going == _seen[i] || since < (v == old.Value ? Travel : Turn))
                    continue;
                if (_seen[i].HasValue || v != old.Value)
                    changes[(byte)i] = going;
                _seen[i] = going;
            }
            else
            {
                if (since < Settle) continue;
                if (since < Click && old.HasValue && v == old.Value && _seen[i].HasValue && Math.Abs(v - _seen[i]!.Value) > 1)
                    continue;
                ushort? before = _seen[i];
                _seen[i] = v;
                if (before.HasValue && Math.Abs(v - before.Value) > 1)
                    changes[(byte)i] = v;
            }
        }
        return changes;
    }

    public Dictionary<byte, ushort> Wanted(ReadOnlySpan<ushort> values, IReadOnlyDictionary<byte, ushort> mine)
    {
        var want = new Dictionary<byte, ushort>();
        int len = Math.Min(values.Length, CabSync.SharedCount);
        for (int i = 0; i < len; i++)
        {
            ushort v = values[i];
            if (v == CabSync.Missing || v == _acted[i] || mine.ContainsKey((byte)i) || !_seen[i].HasValue)
                continue;
            if (Math.Abs(v - _seen[i]!.Value) <= 1)
                _acted[i] = v;
            else
                want[(byte)i] = v;
        }
        return want;
    }

    public void Done(IReadOnlyDictionary<byte, ushort> want, double now)
    {
        foreach (var (idx, val) in want)
        {
            _seen[idx] = val;
            _acted[idx] = val;
            _setAt[idx] = now;
        }
    }
}

/// <summary>Shared BR 146 doors/windows/lights/wipers coordinator.</summary>
public sealed class SharedCabSync
{
    public const double HoldSeconds = 2.0;

    private readonly FleetManager _fleet;
    private readonly Action<string> _say;
    private readonly DriveRecorder? _recorder;
    private readonly WorldSync _world;
    private readonly IModMailbox _mod;
    private readonly ConnectionLink _link;

    private UdpClientPeer? _client;
    private string? _session;
    private uint _number;
    private readonly Dictionary<uint, (uint Number, Dictionary<byte, ushort> Changes)> _pending = [];
    private readonly Dictionary<uint, double> _asked = [];
    private readonly Dictionary<uint, double> _retry = [];
    private readonly Dictionary<object, string> _warned = [];
    private readonly Dictionary<uint, uint?> _drivers = [];
    private readonly Dictionary<uint, double> _hold = [];
    private double _peekAt = double.NegativeInfinity;
    private int _missed;

    public SharedCabSync(FleetManager fleet, Action<string> say, DriveRecorder? recorder = null)
    {
        _fleet = fleet;
        _say = say;
        _recorder = recorder;
        _world = fleet.World;
        _mod = fleet.Mod;
        _link = fleet.Link;
    }

    private Dictionary<uint, string> Br146Trains()
    {
        var map = new Dictionary<uint, string>();
        foreach (var (net, vehicle) in _world.Local)
        {
            if (_world.Trains.TryGetValue(net, out var tr) && tr.Formation == Br146.Formation)
                map[net] = vehicle;
        }
        return map;
    }

    private bool IsCurrent(UdpClientPeer client) =>
        ReferenceEquals(client, _link.Client) && _session == _world.Session;

    private void Connect(UdpClientPeer client)
    {
        _client = client;
        _session = _world.Session;
        _number = 0;
        _peekAt = double.NegativeInfinity;
        _world.Near = new Dictionary<string, ushort[]>(StringComparer.Ordinal);
        _asked.Clear();
        _retry.Clear();
        _warned.Clear();
        foreach (var net in _pending.Keys.ToArray())
        {
            _number++;
            _pending[net] = (_number, _pending[net].Changes);
        }
        var localValues = new HashSet<string>(_world.Local.Values, StringComparer.Ordinal);
        foreach (string v in _world.Doors.Keys.Where(k => !localValues.Contains(k)).ToArray())
            _world.Doors.Remove(v);
    }

    private void Warn(object about, string text, string? reply)
    {
        string why = (reply ?? "no answer").Split(" error: ")[^1].Trim();
        if (why.Length > 90) why = why[^90..];
        if (_warned.GetValueOrDefault(about) != why)
        {
            _warned[about] = why;
            _say($"doors: {text} ({why})");
        }
    }

    private void Send(UdpClientPeer client, uint net, string vehicle, double now)
    {
        var (number, changes) = _pending.TryGetValue(net, out var p)
            ? p
            : (0u, new Dictionary<byte, ushort>());

        (uint Revision, uint Taken, ushort[] Values)? got;
        lock (client.SyncRoot)
            got = client.Loose.TryGetValue(net, out var l) ? l : null;

        if (number == 0 && got != null && _world.Doors.TryGetValue(vehicle, out var doors) && _world.Near.ContainsKey(vehicle))
        {
            var fill = new Dictionary<byte, ushort>();
            for (int i = 0; i < CabSync.SharedCount; i++)
            {
                if (doors.Seen[i].HasValue && got.Value.Values[i] == CabSync.Missing)
                    fill[(byte)i] = doors.Seen[i]!.Value;
            }
            changes = fill;
        }
        client.SendTouch(net, number, changes);
        _asked[net] = now;
    }

    private async Task<HashSet<string>?> ReadAsync(UdpClientPeer client, double now, CancellationToken ct)
    {
        var own = _world.OwnCab;
        var mine = new Dictionary<string, ushort[]>(StringComparer.Ordinal);
        if (own.HasValue && own.Value.Vehicle == _fleet.Mine && now - own.Value.At < 1.5)
            mine[own.Value.Vehicle] = own.Value.Values;

        var others = new HashSet<string>(Br146Trains().Values, StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(_fleet.Mine)) others.Remove(_fleet.Mine);

        double peekInterval = !string.IsNullOrEmpty(_fleet.Mine) ? 1.0 : 0.25;
        if (others.Count > 0 && now - _peekAt >= peekInterval)
        {
            _peekAt = now;
            string? line = await _mod.AskAsync("cabnear", "cabnear: ", 0.7, ct: ct);
            var near = CabSync.ParseNearby(line);
            if (!IsCurrent(client)) return null;

            if (near == null)
            {
                _peekAt = GameClock.MonotonicSeconds() + 1.75;
                Warn("near", "cannot be read here", line);
                _missed++;
                if (_missed < 3) return [.. mine.Keys];
            }
            else
            {
                _warned.Remove("near");
                _missed = 0;
            }

            var merged = new Dictionary<string, ushort[]>(StringComparer.Ordinal);
            if (near != null) foreach (var (k, v) in near) merged[k] = v;
            foreach (var (k, v) in mine) merged[k] = v;
            _world.Near = merged;

            var fresh = new HashSet<string>(merged.Keys, StringComparer.Ordinal);
            fresh.UnionWith(others);
            fresh.UnionWith(mine.Keys);
            return fresh;
        }

        if (mine.Count > 0)
        {
            var merged = new Dictionary<string, ushort[]>(StringComparer.Ordinal);
            foreach (var (k, v) in _world.Near) if (others.Contains(k)) merged[k] = v;
            foreach (var (k, v) in mine) merged[k] = v;
            _world.Near = merged;
        }
        else if (others.Count == 0)
        {
            _world.Near = new Dictionary<string, ushort[]>(StringComparer.Ordinal);
        }
        return [.. mine.Keys];
    }

    public async Task StepAsync(double now, CancellationToken ct)
    {
        var client = _link.Client;
        if (client == null || !_world.Ready || string.IsNullOrEmpty(_world.Session)) return;
        if (!ReferenceEquals(client, _client) || _session != _world.Session) Connect(client);

        var fresh = await ReadAsync(client, now, ct);
        if (fresh == null) return;

        var trains = Br146Trains();
        foreach (uint gone in _pending.Keys.Where(k => !trains.ContainsKey(k)).ToArray())
            _pending.Remove(gone);

        now = GameClock.MonotonicSeconds();
        foreach (var (net, vehicle) in trains)
        {
            uint? driver = null;
            string netTag = $"net:{net}";
            lock (client.SyncRoot)
            {
                foreach (var (pid, (_, form)) in client.Roster)
                {
                    if (form.Split('|', 2)[0] == netTag) { driver = pid; break; }
                }
            }
            if (!_drivers.TryGetValue(net, out var prevDriver) || prevDriver != driver)
            {
                _drivers[net] = driver;
                _hold[net] = now + HoldSeconds;
            }
            if (fresh.Contains(vehicle))
                Look(client, net, vehicle, now);
        }

        foreach (var (net, vehicle) in trains)
        {
            if (_world.Near.ContainsKey(vehicle) && now >= _retry.GetValueOrDefault(net, double.NegativeInfinity))
            {
                await TakeAsync(client, net, vehicle, now, ct);
                if (!IsCurrent(client)) return;
            }
            double sendPeriod = _pending.ContainsKey(net) ? 0.25 : 1.0;
            if (now - _asked.GetValueOrDefault(net, double.NegativeInfinity) >= sendPeriod)
                Send(client, net, vehicle, now);
        }
    }

    private void Look(UdpClientPeer client, uint net, string vehicle, double now)
    {
        if (!_world.Near.TryGetValue(vehicle, out var values))
        {
            _world.Doors.Remove(vehicle);
            return;
        }
        if (!_world.Doors.TryGetValue(vehicle, out var doors) ||
            (vehicle != _fleet.Mine && now < _hold.GetValueOrDefault(net, double.NegativeInfinity)))
        {
            _world.Doors[vehicle] = new CabDoorsTracker(values);
            return;
        }
        var changes = doors.Look(values, now);
        if (changes.Count > 0)
        {
            _number++;
            var merged = _pending.TryGetValue(net, out var prev)
                ? new Dictionary<byte, ushort>(prev.Changes)
                : new Dictionary<byte, ushort>();
            foreach (var (k, v) in changes) merged[k] = v;
            _pending[net] = (_number, merged);
            _recorder?.Note("door_tx", [net, changes]);
            Send(client, net, vehicle, now);
        }
    }

    private async Task TakeAsync(UdpClientPeer client, uint net, string vehicle, double now, CancellationToken ct)
    {
        (uint Revision, uint Taken, ushort[] Values)? got;
        lock (client.SyncRoot)
            got = client.Loose.TryGetValue(net, out var l) ? l : null;
        if (got == null || !_world.Doors.TryGetValue(vehicle, out var doors)) return;

        var (number, mine) = _pending.TryGetValue(net, out var p)
            ? p
            : (0u, new Dictionary<byte, ushort>());
        if (number != 0 && got.Value.Taken >= number)
        {
            _pending.Remove(net);
            mine = [];
        }

        var want = doors.Wanted(got.Value.Values, mine);
        if (want.Count == 0) return;

        string prefix = $"cabset: {vehicle} ";
        var parts = new string[CabSync.SharedCount];
        for (int i = 0; i < CabSync.SharedCount; i++)
            parts[i] = want.TryGetValue((byte)i, out ushort w) ? w.ToString(CultureInfo.InvariantCulture) : CabSync.Missing.ToString(CultureInfo.InvariantCulture);
        string csv = string.Join(',', parts);
        string? reply = await _mod.AskAsync($"cabset {vehicle} {csv}", prefix, 0.7, ct: ct);
        if (string.IsNullOrEmpty(reply) || !reply.Contains(prefix, StringComparison.Ordinal))
        {
            _retry[net] = now + 1.0;
            Warn(net, $"net:{net} not changed here yet", reply);
            return;
        }
        _warned.Remove(net);
        doors.Done(want, GameClock.MonotonicSeconds());
        string tail = reply[(reply.IndexOf(prefix, StringComparison.Ordinal) + prefix.Length)..].Trim();
        _recorder?.Note("door_rx", [net, want, tail]);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        string? problem = null;
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(100, ct);
            try
            {
                await StepAsync(GameClock.MonotonicSeconds(), ct);
                problem = null;
            }
            catch (Exception ex) when (ex is IOException or FormatException or InvalidOperationException && !ct.IsCancellationRequested)
            {
                if (ex.Message != problem)
                {
                    problem = ex.Message;
                    _say($"doors: skipped ({ex.Message})");
                }
            }
        }
    }
}
