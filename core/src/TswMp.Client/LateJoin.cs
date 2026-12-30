using System.Globalization;
using System.Text.RegularExpressions;
using TswMp.Protocol;

namespace TswMp.Client;

/// <summary>Moving late-join alignment.</summary>
public static class LateJoin
{
    public static readonly HashSet<string> Models = new(StringComparer.Ordinal) { "br146", "class66", "br422", "br185x10" };
    public const double LeadSeconds = 2.20;
    public const double MaxGapM = 12.0;
    public const double MaxWalkM = 5000.0;

    private static readonly Regex RailFixRegex =
        new(@"rail: ribbon=([A-F0-9]{32}) pos=([\d.]+) dir=([01]) ms=([\d.]+)", RegexOptions.Compiled);
    private static readonly Regex ShiftRegex =
        new(@"shift: ribbon=([0-9A-F]{32}) pos=([\d.]+) flip=([01])", RegexOptions.Compiled);
    private static readonly Regex AlignRegex =
        new(@"rail: along=(-?[\d.]+) off=([\d.]+) v=(-?[\d.]+) ms=([\d.]+)", RegexOptions.Compiled);

    public static double? Interpolate(IReadOnlyList<(double AtSeconds, double DistanceM)> samples, double atSeconds)
    {
        for (int i = 0; i + 1 < samples.Count; i++)
        {
            var (left, d0) = samples[i];
            var (right, d1) = samples[i + 1];
            if (left <= atSeconds && atSeconds <= right && right - left is > 0 and <= 0.45)
                return d0 + (d1 - d0) * (atSeconds - left) / (right - left);
        }
        return null;
    }

    public static async Task PublishAsync(WorldSync world, ConnectionLink link, string vehicle, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(1000, ct);
            var client = link.Client;
            string tag = world.Tag(vehicle);
            if (client == null || !tag.StartsWith("net:", StringComparison.Ordinal) || !world.Ready || vehicle != world.Mine)
                continue;
            uint net = uint.Parse(tag.AsSpan(4), CultureInfo.InvariantCulture);
            if (!world.Trains.TryGetValue(net, out var t) || !Models.Contains(t.Formation) ||
                !world.Base.TryGetValue(net, out double ahead) || client.SnapshotSamples().Count == 0)
                continue;

            try
            {
                string cmd = FormattableString.Invariant(
                    $"rail fix {vehicle} {GuidWire.ToHexUpper(t.Ribbon)} {t.Pos:F9} {t.Direction} {ahead:F3}");
                string? line = await world.Mod.AskAsync(cmd, "rail: ", ct: ct);
                var m = RailFixRegex.Match(line ?? "");
                if (!m.Success || !GuidWire.TryParseHex32(m.Groups[1].Value, out var ribbon))
                {
                    world.Note(("fix", net), $"net:{net} waiting for a precise track address for late arrivals");
                    continue;
                }
                var point = new WireTrain(net, t.Formation, ribbon,
                    double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                    (byte)int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture));
                double stampSec = double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) / 1000.0;

                for (int i = 0; i < 20; i++)
                {
                    var snaps = client.SnapshotSamples();
                    if (snaps.Count > 0 && snaps[^1].AtSeconds >= stampSec) break;
                    await Task.Delay(20, ct);
                }
                double? d = Interpolate(client.SnapshotSamples(), stampSec);
                if (!d.HasValue || !ReferenceEquals(client, link.Client) || !point.IsValid() ||
                    world.Mine != vehicle || world.Local.GetValueOrDefault(net) != vehicle ||
                    world.Trains.GetValueOrDefault(net, t).Formation != t.Formation)
                    continue;

                client.SendFix(new RailFixPacket(point, client.Seq, d.Value));
                world.ClearNote(("fix", net));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                world.Note(("fix", net), $"net:{net} rail fix unavailable: {ex.Message}");
            }
        }
    }

    public static (TrainStatePacket State, double Age)? Sample(UdpClientPeer client, LiveTrainPacket report, Func<double> clockMs)
    {
        uint pid = report.Driver;
        TrainStatePacket? state;
        double changedAt, stampMs;
        string formation;
        lock (client.SyncRoot)
        {
            if (!client.Others.TryGetValue(pid, out state) ||
                !client.Roster.TryGetValue(pid, out var rInfo) ||
                !client.Changed.TryGetValue(pid, out changedAt) ||
                !client.Stamps.TryGetValue(pid, out stampMs))
                return null;
            formation = rInfo.Formation;
        }
        if (formation.Split('|', 2)[0] != $"net:{report.Net}" ||
            unchecked(state.Seq - report.Seq) >= 0x80000000u ||
            GameClock.MonotonicSeconds() - changedAt > 0.45)
            return null;

        double age = (clockMs() - stampMs) / 1000.0;
        if (age is < -0.05 or > 0.35 || MathF.Abs(state.Speed) > 40.9f) return null;
        if (report.Status == LiveStatus.Parked)
        {
            if (MathF.Abs(state.Speed) >= 0.05f) return null;
        }
        else if (report.Fix == null || !(Math.Abs(state.Pos0 - report.Fix.Distance) < MaxWalkM))
        {
            return null;
        }
        return (state, Math.Max(age, 0.0));
    }

    public static async Task<LiveTrainPacket?> LookupAsync(WorldSync world, WireTrain train, uint? expectedDriver = null, CancellationToken ct = default)
    {
        var client = world.Link?.Client;
        if (client == null || world.ClockMs == null) return null;
        var report = await client.LiveTrainAsync(train.Net, ct: ct);
        if (report == null || report.Net != train.Net || world.Link == null || !ReferenceEquals(world.Link.Client, client))
            return null;
        if (report.Status == LiveStatus.Parked && !expectedDriver.HasValue) return report;
        bool parked = report.Status == LiveStatus.Parked && expectedDriver.HasValue && world.Tickets.ContainsKey(train.Net);
        if (!world.Switches.Ready || !Models.Contains(train.Formation) ||
            (!parked && (report.Status != LiveStatus.Moving || report.Fix == null || report.Fix.Train.Formation != train.Formation)) ||
            (expectedDriver.HasValue && expectedDriver.Value != report.Driver))
        {
            world.Note(("join", train.Net), $"net:{train.Net} waiting for live track data ({report.Status})");
            return null;
        }
        for (int i = 0; i < 10; i++)
        {
            if (world.Link == null || !ReferenceEquals(world.Link.Client, client)) return null;
            if (Sample(client, report, world.ClockMs) != null) return report;
            await Task.Delay(25, ct);
        }
        return null;
    }

    public static async Task<(WireTrain Train, bool Moving)?> SpawnPointAsync(WorldSync world, WireTrain train, CancellationToken ct)
    {
        var client = world.Link?.Client;
        if (client == null || world.ClockMs == null) return null;
        var report = await LookupAsync(world, train, null, ct);
        if (report == null) return null;
        if (report.Status == LiveStatus.Parked) return (train, false);
        var point = report.Fix!.Train;
        var reading = Sample(client, report, world.ClockMs);
        if (reading == null) return null;
        var (st, age) = reading.Value;
        double travel = st.Pos0 - report.Fix.Distance + st.Speed * (age + LeadSeconds);
        double step = point.Direction != 0 ? -travel : travel;
        string? line = await world.Mod.AskAsync(
            FormattableString.Invariant($"shift {GuidWire.ToHexUpper(point.Ribbon)} {point.Pos:F9} {step:F3}"), "shift: ", ct: ct);
        var m = ShiftRegex.Match(line ?? "");
        if (!m.Success || !GuidWire.TryParseHex32(m.Groups[1].Value, out var rib) ||
            world.Link == null || !ReferenceEquals(world.Link.Client, client) || !world.Switches.Ready)
            return null;
        if (Sample(client, report, world.ClockMs) == null) return null;
        var target = new WireTrain(train.Net, train.Formation, rib,
            double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
            (byte)(point.Direction ^ int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture)));
        if (!target.IsValid() || target.Ribbon == Guid.Empty) return null;
        return (target, true);
    }

    public static async Task<double?> AlignAsync(WorldSync world, UdpClientPeer client, uint net, uint pid, string vehicle,
        (double Lat, double Lon) here, CancellationToken ct)
    {
        if (world.ClockMs == null || !world.Trains.TryGetValue(net, out var train) ||
            !world.Base.TryGetValue(net, out double ahead) || !(Math.Abs(ahead) <= 25.0))
            return null;
        var report = await LookupAsync(world, train, pid, ct);
        if (report == null || world.Link == null || !ReferenceEquals(world.Link.Client, client)) return null;

        double checkedAt = GameClock.MonotonicSeconds();
        double hereMs = world.ClockMs();
        bool parked = report.Status == LiveStatus.Parked;
        var origin = parked ? train : report.Fix!.Train;
        string? line = await world.Mod.AskAsync(
            FormattableString.Invariant($"rail align {vehicle} {GuidWire.ToHexUpper(origin.Ribbon)} {origin.Pos:F9} {origin.Direction}"),
            "rail: ", ct: ct);
        var m = AlignRegex.Match(line ?? "");
        if (!m.Success) return null;
        double along = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        double off = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        double localV = double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        double measured = double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
        if (!(off < 0.35)) return null;

        if (parked)
        {
            var reading = Sample(client, report, world.ClockMs);
            double ageSec = (world.ClockMs() - measured) / 1000.0;
            if (reading == null || !world.Switches.Ready || world.Link == null || !ReferenceEquals(world.Link.Client, client) ||
                world.Local.GetValueOrDefault(net) != vehicle || world.Trains.GetValueOrDefault(net) != train ||
                !world.Tickets.ContainsKey(net) || ageSec is < -0.02 or >= 0.45 ||
                Math.Abs(localV) >= 0.02 || Math.Abs(along - ahead) > 0.35 ||
                !(GeoProjection.Distance(here, (reading.Value.State.Pos1, reading.Value.State.Pos2)) <= 0.25))
                return null;
            return reading.Value.State.Pos0;
        }

        double baseDist = report.Fix!.Distance + along - ahead;
        double predictedHere = baseDist + localV * (hereMs - measured) / 1000.0;
        for (int i = 0; i < 115; i++)
        {
            var reading = Sample(client, report, world.ClockMs);
            if (reading == null || !world.Switches.Ready || world.Link == null || !ReferenceEquals(world.Link.Client, client) ||
                world.Local.GetValueOrDefault(net) != vehicle || world.Trains.GetValueOrDefault(net, train).Formation != train.Formation)
                return null;
            var (state, age) = reading.Value;
            double duration = (world.ClockMs() - measured) / 1000.0;
            if (duration is < -0.02 or >= 2.4 || !double.IsFinite(baseDist) || !(Math.Abs(localV) <= 41.0))
                return null;
            double current = baseDist + localV * duration;
            double raw = state.Pos0 - current;
            double gap = raw + state.Speed * age;
            if (Math.Abs(localV) < 0.1 && gap * state.Speed < 0 && Math.Abs(gap) > Math.Max(0.15, Math.Abs(state.Speed) * 0.10))
            {
                await Task.Delay(20, ct);
                continue;
            }
            if (GameClock.MonotonicSeconds() - checkedAt > 0.55)
            {
                report = await LookupAsync(world, train, pid, ct);
                if (report == null || world.Link == null || !ReferenceEquals(world.Link.Client, client)) return null;
                checkedAt = GameClock.MonotonicSeconds();
                continue;
            }
            double geoDist = GeoProjection.Distance(here, (state.Pos1, state.Pos2));
            if (!(Math.Abs(geoDist - Math.Abs(state.Pos0 - predictedHere)) <= 2.5)) return null;
            if (Math.Abs(gap) > MaxGapM - 2.0 || Math.Abs(raw) > 25.0)
            {
                if (Math.Abs(localV) < 0.02 && Math.Abs(gap) > MaxGapM && gap * state.Speed >= 0 && world.Tickets.ContainsKey(net))
                    await world.ReplaceDistantAsync(net, vehicle, ct);
                return null;
            }
            return current;
        }
        return null;
    }
}
