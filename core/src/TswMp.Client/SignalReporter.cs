using System.Globalization;
using System.Text;
using TswMp.Api;
using TswMp.Protocol;

namespace TswMp.Client;

/// <summary>
/// Signal observation &amp; cross-peer comparison on Osten.
/// </summary>
public static class SignalReporter
{
    public static (List<WireSignal> Rows, Dictionary<SignalId, string> Names) ParseSignals(string? line)
    {
        if (string.IsNullOrEmpty(line)) throw new FormatException("no signal sample");
        int idx = line.IndexOf("signals: ", StringComparison.Ordinal);
        if (idx < 0) throw new FormatException("no signal sample");

        var rows = new List<WireSignal>();
        var names = new Dictionary<SignalId, string>();
        string tail = line[(idx + 9)..];

        foreach (string record in tail.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (record == "-") continue;
            var parts = record.Split('/');
            if (parts.Length != 7) throw new FormatException("malformed signal record");
            if (!GuidWire.TryParseHex32(parts[0], out var ribbon) || !GuidWire.TryParseHex32(parts[1], out var guid))
                continue;
            string aspect = parts[2];
            short route = short.Parse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture);
            sbyte occ = sbyte.Parse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture);
            short total = short.Parse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture);
            string label = parts[6];

            var row = new WireSignal(ribbon, guid, aspect, route, occ, total);
            if (row.IsValid() && names.TryAdd(row.Key, label))
                rows.Add(row);
        }
        return (rows, names);
    }

    public static (int SharedCount, List<SignalId> DifferentKeys) SignalDifference(
        IReadOnlyDictionary<SignalId, WireSignal> ours,
        IReadOnlyDictionary<SignalId, WireSignal> theirs)
    {
        int shared = 0;
        var diff = new List<SignalId>();
        foreach (var (key, local) in ours)
        {
            if (!theirs.TryGetValue(key, out var remote)) continue;
            shared++;
            if (local != remote) diff.Add(key);
        }
        diff.Sort((a, b) =>
        {
            int c = GuidWire.CompareCanonical(a.Ribbon, b.Ribbon);
            return c != 0 ? c : GuidWire.CompareCanonical(a.Id, b.Id);
        });
        return (shared, diff);
    }

    public sealed class SignalComparison
    {
        private Dictionary<uint, HashSet<SignalId>> _shared = [];
        private Dictionary<(uint Pid, SignalId Key), (string Name, string Details)> _differences = [];

        public void Update(UdpClientPeer? client, IReadOnlyDictionary<SignalId, string> labels, Action<string> say)
        {
            var views = client != null ? client.RecentSignals(currentOnly: true) : new Dictionary<uint, Dictionary<SignalId, WireSignal>>();
            Dictionary<SignalId, WireSignal> local = [];
            if (client != null && views.TryGetValue(client.Pid, out var mine))
            {
                local = mine;
                views.Remove(client.Pid);
            }

            var shared = new Dictionary<uint, HashSet<SignalId>>();
            var differences = new Dictionary<(uint Pid, SignalId Key), (string Name, string Details)>();

            foreach (var (pid, remote) in views)
            {
                var (count, diff) = SignalDifference(local, remote);
                if (count == 0) continue;

                var commonSet = new HashSet<SignalId>(local.Keys);
                commonSet.IntersectWith(remote.Keys);
                shared[pid] = commonSet;

                var diffSet = new HashSet<SignalId>(diff);
                var oldShared = _shared.GetValueOrDefault(pid) ?? [];
                var oldChanged = new HashSet<SignalId>(oldShared.Where(k => _differences.ContainsKey((pid, k))));
                if (!commonSet.SetEquals(oldShared) || !diffSet.SetEquals(oldChanged))
                    say($"signals: pid={pid} shared={count} different={diff.Count}");

                foreach (var key in diff)
                {
                    var here = local[key];
                    var there = remote[key];
                    var fields = new List<string>(4);
                    if (here.Aspect != there.Aspect) fields.Add($"aspect={here.Aspect}/{there.Aspect}");
                    if (here.Route != there.Route) fields.Add($"route={here.Route}/{there.Route}");
                    if (here.Occupation != there.Occupation) fields.Add($"occupation={here.Occupation}/{there.Occupation}");
                    if (here.Count != there.Count) fields.Add($"count={here.Count}/{there.Count}");
                    string details = string.Join(' ', fields);
                    string label = labels.GetValueOrDefault(key, "-");
                    string name = $"{label} [{GuidWire.ToHexUpper(key.Id)[..8]}]";
                    differences[(pid, key)] = (name, details);
                    if (!_differences.TryGetValue((pid, key), out var prev) || prev != (name, details))
                        say($"signals: pid={pid} signal {name} local/remote {details}");
                }
            }

            foreach (uint gonePid in _shared.Keys)
            {
                if (!shared.ContainsKey(gonePid))
                    say($"signals: pid={gonePid} unknown (no fresh shared signals)");
            }

            foreach (var ((pid, key), (name, _)) in _differences)
            {
                if (shared.TryGetValue(pid, out var pidShared) && !differences.ContainsKey((pid, key)))
                {
                    string status = pidShared.Contains(key) ? "matched again" : "unknown (no longer shared)";
                    say($"signals: pid={pid} signal {name} {status}");
                }
            }

            _shared = shared;
            _differences = differences;
        }
    }

    public static string BuildSigSetCommand(string session, IReadOnlyDictionary<SignalId, ServerSignalAspect> directives)
    {
        var items = directives
            .OrderBy(kv => kv.Key.Ribbon)
            .ThenBy(kv => kv.Key.Id)
            .Select(kv => $"{GuidWire.ToHexUpper(kv.Key.Ribbon)}/{GuidWire.ToHexUpper(kv.Key.Id)}/{kv.Value.ToUeAspectClass()}");
        return $"sigset {session} {string.Join(' ', items)}";
    }

    /// <summary>Display label rendered on the 3D Metrostroi-style nameplate above each loaded signal.</summary>
    public static string SignalPlateText(SignalId key, string? rawLabel) =>
        !string.IsNullOrWhiteSpace(rawLabel) && rawLabel != "-"
            ? rawLabel.Trim()
            : GuidWire.ToHexUpper(key.Id)[..8];

    public static List<string> FormatLabelLines(
        IReadOnlyDictionary<SignalId, string> labels,
        Func<string, string> plateKey)
    {
        var lines = new List<string>(labels.Count);
        foreach (var (key, rawLabel) in labels.OrderBy(kv => kv.Key.Ribbon).ThenBy(kv => kv.Key.Id))
        {
            string display = SignalPlateText(key, rawLabel);
            string tag = plateKey(display);
            if (tag != "-")
                lines.Add($"{GuidWire.ToHexUpper(key.Ribbon)}{GuidWire.ToHexUpper(key.Id)} {tag}\n");
        }
        return lines;
    }

    public static async Task RunAsync(ConnectionLink link, IModMailbox mod, WorldSync world,
        Action<string> say, CancellationToken ct,
        string? runFolder = null, string? painterExe = null, bool showLabels = true)
    {
        using var plates = showLabels && !string.IsNullOrWhiteSpace(runFolder)
            ? new PeopleSync.NamePlates(Path.Combine(runFolder, "names"), say, painterExe)
            : null;
        string? labelsFile = plates != null ? Path.Combine(runFolder!, "signal-labels.txt") : null;

        var comparison = new SignalComparison();
        (UdpClientPeer Client, string Session)? active = null;
        var previous = new Dictionary<SignalId, WireSignal>();
        var labels = new Dictionary<SignalId, string>();
        bool warned = false;
        uint appliedRev = 0;
        double lastAppliedAt = double.NegativeInfinity;

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(650, ct);
            var client = link.Client;
            string? current = world.Session;

            if (client == null || string.IsNullOrEmpty(current) || !world.Ready ||
                active == null || !ReferenceEquals(active.Value.Client, client) || active.Value.Session != current)
            {
                comparison.Update(null, labels, say);
                active = null;
                previous.Clear();
                labels.Clear();
                appliedRev = 0;
                lastAppliedAt = double.NegativeInfinity;
                if (client == null || string.IsNullOrEmpty(current) || !world.Ready)
                    continue;
            }

            if (active != null)
                comparison.Update(client, labels, say);

            try
            {
                // Apply server-owned signal directives (client never decides signal colors).
                uint srvRev;
                Dictionary<SignalId, ServerSignalAspect>? srvDirs = null;
                lock (client.SyncRoot)
                {
                    srvRev = client.ServerSignalsRevision;
                    if (srvRev != 0 && client.ServerSignals.Count > 0 &&
                        (srvRev != appliedRev || GameClock.MonotonicSeconds() - lastAppliedAt >= 1.0))
                    {
                        srvDirs = new Dictionary<SignalId, ServerSignalAspect>(client.ServerSignals);
                    }
                }
                if (srvDirs != null)
                {
                    // Chunk to keep cmd.txt lines well under Lua line limits (max 16 per command)
                    var batch = new Dictionary<SignalId, ServerSignalAspect>(16);
                    int appliedTotal = 0;
                    foreach (var kv in srvDirs)
                    {
                        batch[kv.Key] = kv.Value;
                        if (batch.Count == 16)
                        {
                            string? rep = await mod.AskAsync(BuildSigSetCommand(current, batch), "sigset: ", 1.2, ct: ct);
                            if (rep != null && rep.Contains("sigset: ", StringComparison.Ordinal)) appliedTotal += batch.Count;
                            batch.Clear();
                        }
                    }
                    if (batch.Count > 0)
                    {
                        string? rep = await mod.AskAsync(BuildSigSetCommand(current, batch), "sigset: ", 1.2, ct: ct);
                        if (rep != null && rep.Contains("sigset: ", StringComparison.Ordinal)) appliedTotal += batch.Count;
                    }
                    if (srvRev != appliedRev)
                        say($"signals: applied server directives rev={srvRev} ({appliedTotal}/{srvDirs.Count} signals)");
                    appliedRev = srvRev;
                    lastAppliedAt = GameClock.MonotonicSeconds();
                }

                string? line = await mod.AskAsync($"signals {current}", "signals: ", 2.0, ct: ct);
                if (!ReferenceEquals(client, link.Client) || current != world.Session || !world.Ready)
                    continue;
                var (rows, names) = ParseSignals(line);
                client.SendSignals(rows);
                active = (client, current);
                labels = names;

                // Publish 3D Metrostroi-style signal nameplate tags to run/signal-labels.txt
                if (plates != null && labelsFile != null)
                {
                    long beat = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 100;
                    var sb = new StringBuilder();
                    sb.Append(beat.ToString(CultureInfo.InvariantCulture)).Append('\n');
                    foreach (string l in FormatLabelLines(labels, plates.Key)) sb.Append(l);
                    sb.Append("end\n");
                    try { File.WriteAllText(labelsFile, sb.ToString(), Encoding.ASCII); }
                    catch (IOException) { }
                }

                var nowMap = new Dictionary<SignalId, WireSignal>(rows.Count);
                foreach (var r in rows) nowMap[r.Key] = r;

                if (previous.Count == 0 && nowMap.Count > 0)
                    say($"signals: reporting {rows.Count} loaded signals in {world.Room}");

                foreach (var (key, row) in nowMap)
                {
                    if (previous.TryGetValue(key, out var old) && old != row)
                        say($"signal {labels[key]} [{GuidWire.ToHexUpper(row.Guid)[..8]}]: {row.Aspect} route={row.Route} occupation={row.Occupation} count={row.Count}");
                }
                previous = nowMap;
                warned = false;
            }
            catch (Exception ex) when (ex is IOException or FormatException && !ct.IsCancellationRequested)
            {
                comparison.Update(null, labels, say);
                active = null;
                previous.Clear();
                labels.Clear();
                if (!warned)
                    say($"signals: {ex.Message}, waiting for a new sample");
                warned = true;
            }
        }
    }
}
