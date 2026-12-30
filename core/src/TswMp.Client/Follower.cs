using System.Globalization;
using System.Text;
using TswMp.Protocol;

namespace TswMp.Client;

/// <summary>
/// Manages one remote train copy in the local game (kadd/follow, target-*.txt feeding,
/// health/drift/wrong-track supervision, and safe kdrop release).
/// </summary>
public sealed class Follower
{
    public const double SameSpotM = 5.0;
    public const double SideM = 3.0;
    public const double LostM = 35.0;

    private sealed class HaltState
    {
        public uint Pid;
        public (double Lat, double Lon)? Where;
        public double CheckedAt;
    }

    private readonly ConnectionLink _link;
    private readonly IModMailbox _mod;
    private readonly IGameTelemetryApi _telemetry;
    private readonly string? _mine;
    private readonly ClientOptions _options;
    private readonly WorldSync _world;
    private readonly Action<string> _say;
    private readonly DriveRecorder? _recorder;

    private bool _kinematic;
    private string? _tag;
    private string? _vehicle;
    private string _filename = "target.txt";
    private (UdpClientPeer Client, uint Pid)? _armed;
    private HaltState? _halted;
    private double _retryAt;
    private string? _warned;
    private Task? _checking;
    private bool _requested;
    private double _base;
    private double _shift;
    private uint? _fed;
    private long _offset;
    private (double Lat, double Lon)? _anchor;
    private (double Lat, double Lon)? _last;
    private double? _still;
    private double? _stuck;
    private bool _reportedStop;
    private double? _movedBy;
    private (double X, double Y)? _heading;

    public Follower(
        ConnectionLink link,
        IModMailbox mod,
        IGameTelemetryApi telemetry,
        string? mine,
        ClientOptions options,
        WorldSync world,
        Action<string> say,
        DriveRecorder? recorder = null)
    {
        _link = link;
        _mod = mod;
        _telemetry = telemetry;
        _mine = mine;
        _options = options;
        _world = world;
        _say = say;
        _recorder = recorder;
        _kinematic = options.Kinematic == true;
    }

    private void Report(string text) => _say(_tag != null ? $"[{_tag}] {text}" : text);

    private void Warn(string text)
    {
        if (text != _warned)
        {
            Report(text);
            _warned = text;
        }
    }

    public async Task RunAsync(UdpClientPeer client, uint pid, string vehicle, CancellationToken ct)
    {
        double nextCheck = 0.0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? rosterForm;
                double changedAt;
                TrainStatePacket? currentState;
                lock (client.SyncRoot)
                {
                    if (!ReferenceEquals(client, _link.Client) ||
                        !client.Roster.TryGetValue(pid, out var rInfo) ||
                        !client.Others.TryGetValue(pid, out currentState))
                        break;
                    rosterForm = rInfo.Formation;
                    changedAt = client.Changed.GetValueOrDefault(pid, double.NegativeInfinity);
                }

                if (_checking != null && _checking.IsCompleted)
                {
                    await _checking;
                    _checking = null;
                }

                if (_halted != null)
                {
                    if (_checking != null || !await ReleasedAsync(pid, ct))
                    {
                        await Task.Delay(200, ct);
                        continue;
                    }
                }

                if (_armed == null)
                {
                    string tag = rosterForm.Split('|', 2)[0];
                    if (_world.VehicleOf(tag) != vehicle) return;
                    if (GameClock.MonotonicSeconds() - changedAt < 1.0)
                        await ArmAsync(client, pid, ct);
                    await Task.Delay(50, ct);
                    continue;
                }

                if (_world.VehicleOf(_tag!) != vehicle || _vehicle != vehicle || !ReferenceEquals(client, _link.Client))
                    return;

                bool stillPresent;
                lock (client.SyncRoot)
                {
                    stillPresent = client.Others.TryGetValue(pid, out currentState);
                }
                if (!stillPresent || currentState == null) return;

                Feed(client, pid);
                if (GameClock.MonotonicSeconds() >= nextCheck && _checking == null)
                {
                    nextCheck = GameClock.MonotonicSeconds() + 0.2;
                    var capturedState = currentState;
                    _checking = CheckAsync(capturedState, ct);
                }
                await Task.Delay(_kinematic ? 20 : 50, ct);
            }
        }
        finally
        {
            await ReleaseAsync();
        }
    }

    private async Task ReleaseAsync()
    {
        if (_checking != null)
        {
            try { await _checking; } catch { }
            _checking = null;
        }
        if (_requested)
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            try { await StopAsync(stopCts.Token); } catch { }
            Report("driver has left or train changed, the copy is let go");
        }
    }

    private async Task<bool> StopAsync(CancellationToken ct)
    {
        if (_kinematic)
        {
            string? reply = await _mod.AskAsync($"kdrop {_vehicle}", $"kdrop: done {_vehicle}", ct: ct);
            if (string.IsNullOrEmpty(reply) || reply.Contains(" error: ", StringComparison.Ordinal))
            {
                Warn("no confirmation of kdrop, waiting for Lua timeout");
                return false;
            }
            try
            {
                string path = Path.Combine(_mod.RunDirectory, _filename);
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }
        else
        {
            await _mod.AskAsync("stop", "stop: done", ct: ct);
        }
        _requested = false;
        return true;
    }

    private void Feed(UdpClientPeer client, uint pid)
    {
        TrainStatePacket? state;
        double stampMs;
        lock (client.SyncRoot)
        {
            if (!client.Others.TryGetValue(pid, out state)) return;
            stampMs = client.Stamps.GetValueOrDefault(pid);
        }
        if (_fed.HasValue && state.Seq == _fed.Value) return;

        double dist = state.Pos0 - _base + _shift;
        string line = _kinematic
            ? FormattableString.Invariant($"{state.Seq} {dist:F3} {state.Speed:F3} {stampMs:F1}\n")
            : FormattableString.Invariant($"{state.Seq} {dist:F3} {state.Speed:F3}\n");

        if (_mod.WriteFile(_filename, line))
            _fed = state.Seq;
    }

    private async Task ArmAsync(UdpClientPeer client, uint pid, CancellationToken ct)
    {
        if (GameClock.MonotonicSeconds() < _retryAt) return;
        _retryAt = GameClock.MonotonicSeconds() + 3.0;
        _armed = null;

        (string Name, string Formation) info;
        lock (client.SyncRoot)
        {
            if (!client.Roster.TryGetValue(pid, out info)) return;
        }

        var parts = info.Formation.Split('|', 2);
        string tag = parts[0];
        string kind = parts.Length > 1 ? parts[1] : "";
        string? vehicle = _world.VehicleOf(tag);
        if (string.IsNullOrEmpty(vehicle))
        {
            Warn("your friend's train has not appeared in your game yet");
            return;
        }
        if (vehicle == _mine)
        {
            Warn("your friend is on the same loco as you: take different ones");
            return;
        }

        _tag = tag;
        _kinematic = _options.Kinematic ?? tag.StartsWith("net:", StringComparison.Ordinal);
        if (vehicle.Length > 32 || !vehicle.All(c => char.IsAsciiLetterOrDigit(c)))
        {
            Warn("invalid local vehicle id");
            return;
        }
        _vehicle = vehicle;
        _filename = _kinematic ? $"target-{vehicle}.txt" : "target.txt";

        if (_kinematic && File.Exists(Path.Combine(_mod.RunDirectory, _filename)))
        {
            if (!await StopAsync(ct)) return;
        }

        string lookup = _kinematic ? "kinfo" : "select";
        string? line = await _mod.AskAsync($"{lookup} {vehicle}", lookup + ": ", ct: ct);
        if (line == null)
        {
            Warn("the mod does not answer: start the game with play.cmd and load the level");
            return;
        }
        if (line.Contains(" error: ", StringComparison.Ordinal))
        {
            Warn("mod: " + line.Split(" error: ")[1]);
            return;
        }
        int clsIdx = line.LastIndexOf("class=", StringComparison.Ordinal);
        string actualClass = clsIdx >= 0 ? line[(clsIdx + 6)..].Trim() : "";
        if (string.IsNullOrEmpty(kind) || !actualClass.StartsWith(kind, StringComparison.Ordinal))
        {
            Warn($"your game has a different vehicle under that id, not {kind}");
            return;
        }

        var here = await _telemetry.PositionAsync(vehicle, ct);
        TrainStatePacket? state;
        lock (client.SyncRoot) client.Others.TryGetValue(pid, out state);
        if (!here.HasValue || state == null)
        {
            Warn("cannot read the position of your copy");
            return;
        }

        double gap = GeoProjection.Distance(here.Value, (state.Pos1, state.Pos2));
        double? liveBase = null;
        uint net = 0;
        bool isNet = tag.StartsWith("net:", StringComparison.Ordinal) &&
            uint.TryParse(tag.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out net);

        if (_kinematic && _world.ClockMs != null && isNet &&
            (gap > SameSpotM || MathF.Abs(state.Speed) >= 0.05f || _world.IsArriving(net)))
        {
            liveBase = await LateJoin.AlignAsync(_world, client, net, pid, vehicle, here.Value, ct);
            if (!liveBase.HasValue)
            {
                _retryAt = GameClock.MonotonicSeconds() + 0.4;
                Warn("waiting for matching live position, direction and switches");
                return;
            }
            lock (client.SyncRoot) client.Others.TryGetValue(pid, out state);
            if (state == null || MathF.Abs(state.Speed) > _options.MaxSpeed - 0.1)
            {
                Warn("moving join exceeds speed limit");
                return;
            }
        }
        else if (gap > SameSpotM)
        {
            Warn(FormattableString.Invariant(
                $"your copy of the friend's loco is {gap:F0} m away from the friend's: restart the level on both PCs"));
            return;
        }

        bool rosterValid;
        lock (client.SyncRoot)
            rosterValid = client.Roster.TryGetValue(pid, out var curInfo) && curInfo == info;
        if (_world.VehicleOf(tag) != vehicle || !ReferenceEquals(_link.Client, client) || !rosterValid)
        {
            Warn("the server train changed while it was being selected");
            return;
        }

        _base = liveBase ?? state.Pos0;
        _shift = 0.0;
        _fed = null;
        Feed(client, pid);
        if (!_fed.HasValue)
        {
            Warn("could not write initial target");
            return;
        }

        double speed = _options.MaxSpeed;
        double length = _options.MaxDistance;
        if (!_kinematic)
        {
            speed = Math.Min(speed, 10.0);
            length = Math.Min(length, 2000.0);
        }
        string limits = FormattableString.Invariant($"{speed} {length}");
        string command = _kinematic
            ? $"kadd {vehicle} 3600 {limits}"
            : FormattableString.Invariant($"follow 3600 {_options.Gain} {limits}");
        if (liveBase.HasValue)
            command += $" {_fed.Value}";

        string expect = _kinematic ? $"copy {vehicle} follow: started (kinematic)" : "follow: started";
        _requested = true;
        _offset = _mod.LogSize();
        line = await _mod.AskAsync(command, expect, ct: ct);
        if (line != null && line.Contains("auto physics was on", StringComparison.Ordinal))
            line = await _mod.AskAsync(command, expect, ct: ct);

        if (string.IsNullOrEmpty(line) || line.Contains(" error: ", StringComparison.Ordinal))
        {
            if (!string.IsNullOrEmpty(line)) _requested = false;
            else await StopAsync(ct);
            string why = !string.IsNullOrEmpty(line) && line.Contains(" error: ", StringComparison.Ordinal)
                ? line.Split(" error: ")[1]
                : "no answer from the mod";
            Warn("cannot follow: " + why);
            return;
        }

        if (liveBase.HasValue)
        {
            _world.FinishArrival(net);
            Report(FormattableString.Invariant($"joined moving train at {state.Speed * 3.6:+0.0;-0.0;+0.0} km/h"));
        }

        _armed = (client, pid);
        _anchor = _last = null;
        _still = _stuck = null;
        _reportedStop = false;
        _movedBy = null;
        _heading = _kinematic
            ? GeoProjection.Axis(line, here.Value) ?? (gap <= 0.5 ? GeoProjection.InitialAxis(vehicle, here.Value) : null)
            : null;
        _warned = null;
        string mode = _kinematic ? "kinematic" : "effort";
        Report($"following your friend's {kind} ({mode}, {tag} -> {vehicle}) pid={pid}");
    }

    private async Task HaltAsync(string why, CancellationToken ct)
    {
        uint pid = _armed?.Pid ?? 0;
        _armed = null;
        _halted = new HaltState { Pid = pid, Where = null, CheckedAt = GameClock.MonotonicSeconds() };
        await StopAsync(ct);
        _halted.Where = _vehicle != null ? await _telemetry.PositionAsync(_vehicle, ct) : null;
        Report($"STOPPED: {why}. Restart the level on both PCs, following resumes by itself.");
    }

    private async Task<bool> ReleasedAsync(uint pid, CancellationToken ct)
    {
        var halted = _halted!;
        bool over = pid != halted.Pid;
        if (!over && GameClock.MonotonicSeconds() - halted.CheckedAt > 1.0)
        {
            halted.CheckedAt = GameClock.MonotonicSeconds();
            var here = _vehicle != null ? await _telemetry.PositionAsync(_vehicle, ct) : null;
            over = here.HasValue && halted.Where.HasValue && GeoProjection.Distance(here.Value, halted.Where.Value) > 5.0;
        }
        if (over)
        {
            _halted = null;
            _warned = null;
        }
        return over;
    }

    private async Task CheckAsync(TrainStatePacket state, CancellationToken ct)
    {
        string rawLog = _mod.ReadLogSince(_offset);
        int lastNl = rawLog.LastIndexOf('\n');
        string log = lastNl >= 0 ? rawLog[..(lastNl + 1)] : "";
        _offset += Encoding.UTF8.GetByteCount(log);

        if (_kinematic && log.Length > 0)
        {
            string copyTag = $"copy {_vehicle} follow: ";
            log = string.Join('\n', log.Split('\n').Where(l =>
                l.Contains(copyTag, StringComparison.Ordinal) || l.Contains("loaded Lua", StringComparison.Ordinal)));
        }

        if (log.Contains("follow: stopped (native: formation changed)", StringComparison.Ordinal))
        {
            await HaltAsync("the consist changed during kinematic follow", ct);
            return;
        }
        if (log.Contains("follow: stopped (native: WPH set changed)", StringComparison.Ordinal))
        {
            await HaltAsync("a WPH vehicle changed mode or position within the consist", ct);
            return;
        }
        if (log.Contains("follow: stopped (limit)", StringComparison.Ordinal))
        {
            await HaltAsync("the copy reached the speed or distance limit", ct);
            return;
        }
        if (log.Contains("follow: stopped", StringComparison.Ordinal) ||
            log.Contains("follow: target disappeared", StringComparison.Ordinal) ||
            log.Contains("loaded Lua", StringComparison.Ordinal))
        {
            Report("controller lost, waiting for alignment");
            _armed = null;
            return;
        }

        var (here, vOpt, at) = await _telemetry.ReadAsync(_vehicle!, ct);
        if (!here.HasValue || !vOpt.HasValue) return;
        double v = vOpt.Value;

        _recorder?.Note("copy",
            [_armed?.Pid, _tag, _vehicle, here.Value.Lat, here.Value.Lon, v, Math.Round(_shift, 4)],
            at * 1000.0);

        if (_armed is { } armed)
        {
            lock (armed.Client.SyncRoot)
            {
                if (!armed.Client.Others.TryGetValue(armed.Pid, out var fresh) ||
                    GameClock.MonotonicSeconds() - armed.Client.Changed.GetValueOrDefault(armed.Pid, double.NegativeInfinity) > 0.8)
                    return;
                state = fresh;
            }
        }

        double now = GameClock.MonotonicSeconds();
        var there = (state.Pos1, state.Pos2);
        double distApart = GeoProjection.Distance(here.Value, there);
        if (distApart > LostM)
        {
            await HaltAsync(FormattableString.Invariant($"the copy is {distApart:F0} m away"), ct);
            return;
        }

        if (Math.Abs(v) > 0.5 && _last.HasValue && GeoProjection.Distance(here.Value, _last.Value) < 0.02)
        {
            _stuck ??= now;
            if (now - _stuck.Value > 1.5)
            {
                await HaltAsync("the copy has speed but does not move (buffers?)", ct);
                return;
            }
        }
        else
        {
            _stuck = null;
        }
        _last = here.Value;

        if (Math.Abs(v) > 0.2)
        {
            if (!_anchor.HasValue)
            {
                _anchor = here.Value;
            }
            else if (GeoProjection.Distance(_anchor.Value, here.Value) > 1.0)
            {
                var (east, north) = GeoProjection.Flat(_anchor.Value, here.Value);
                double len = Math.CopySign(Math.Sqrt(east * east + north * north), v);
                if (len != 0.0)
                {
                    _heading = (east / len, north / len);
                    _anchor = here.Value;
                }
            }
        }
        else
        {
            _anchor = null;
        }

        if (MathF.Abs(state.Speed) > 0.05f) _movedBy = null;

        if (!_heading.HasValue || Math.Abs(v) > 0.05 || MathF.Abs(state.Speed) > 0.05f)
        {
            _still = null;
            _reportedStop = false;
            return;
        }

        _still ??= now;
        if (now - _still.Value < 2.0) return;
        _still = now;

        var (dEast, dNorth) = GeoProjection.Flat(here.Value, there);
        var (hx, hy) = _heading.Value;
        double along = dEast * hx + dNorth * hy;
        double side = Math.Abs(dEast * hy - dNorth * hx);
        if (side > SideM)
        {
            await HaltAsync(FormattableString.Invariant($"your copy is {side:F0} m to the side: it is on another track"), ct);
            return;
        }

        if (_movedBy.HasValue && Math.Abs(along) > Math.Abs(_movedBy.Value) + 0.3)
        {
            Report(FormattableString.Invariant($"the correction made it worse ({along:+0.00;-0.00;+0.00} m), taking it back"));
            _shift -= _movedBy.Value;
            _fed = null;
            _heading = null;
            _movedBy = null;
            return;
        }

        bool fine = _kinematic && GeoProjection.IsSurveyed(here.Value) && GeoProjection.IsSurveyed(there) && side < 0.05;
        if (fine && !_reportedStop)
        {
            Report(FormattableString.Invariant(
                $"at rest before correction: along={along:+0.0000;-0.0000;+0.0000} m side={side:F4} m travel={state.Pos0 - _base:+0.0000;-0.0000;+0.0000} m shift={_shift:+0.0000;-0.0000;+0.0000} m"));
            _reportedStop = true;
        }

        double threshold = fine ? 0.015 : 0.4;
        if (Math.Abs(along) > threshold && Math.Abs(_shift + along) < 10.0)
        {
            _shift += along;
            _fed = null;
            _movedBy = along;
            Report(FormattableString.Invariant(
                $"correcting the copy by {along:+0.0000;-0.0000;+0.0000} m at rest, lateral gap {side:F4} m"));
        }
    }
}
