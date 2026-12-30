using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TswMp.Client;

/// <summary>
/// Drive accuracy analyzer for JSONL recordings written by DriveRecorder.
/// </summary>
public static class DriveComparator
{
    public sealed record SpeedBand(double LowKmh, double HighKmh, double AllowedP95M, double AllowedMaxM);
    public sealed record SampleRow(uint Pid, double AtMs, double SpeedMs, double AlongM, double SideM, double HalfPingMs);

    public static readonly SpeedBand[] Bands =
    [
        new(0, 0.2, 0.10, 0.50),
        new(0.2, 25, 1.0, 2.0),
        new(25, 60, 1.5, 3.0),
        new(60, 105, 2.5, 4.5),
        new(105, 200, 3.5, 6.0),
    ];

    private static readonly Regex EventRegex = new(
        @"STOPPED|HOLD|READY|reconnect|connected|joined|joining|following|at rest|correcting|WARNING|" +
        @"driving seat|changed|controller lost|jumped|copy failed|let go",
        RegexOptions.Compiled);

    public sealed class Recording
    {
        public required JsonElement Head { get; init; }
        public Dictionary<string, List<JsonElement[]>> Rows { get; } = new(StringComparer.Ordinal);
    }

    public static Recording Load(string path)
    {
        JsonElement? head = null;
        var rows = new Dictionary<string, List<JsonElement[]>>(StringComparer.Ordinal);

        foreach (string line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;
                int len = doc.RootElement.GetArrayLength();
                if (len < 2) continue;
                string kind = doc.RootElement[0].GetString() ?? "";
                if (kind == "head" && len >= 3)
                {
                    head = doc.RootElement[2].Clone();
                    continue;
                }
                var items = new JsonElement[len - 1];
                for (int i = 1; i < len; i++) items[i - 1] = doc.RootElement[i].Clone();
                if (!rows.TryGetValue(kind, out var list)) rows[kind] = list = [];
                list.Add(items);
            }
            catch (JsonException) { }
        }

        if (!head.HasValue)
            throw new FormatException($"{path}: not a drive recording");
        var rec = new Recording { Head = head.Value };
        foreach (var (k, v) in rows) rec.Rows[k] = v;
        return rec;
    }

    public static Func<double, double?> RollingMin(IReadOnlyList<(double Time, double Value)> points, double window = 15000.0)
    {
        var sorted = points.OrderBy(p => p.Time).ToArray();
        var times = sorted.Select(p => p.Time).ToArray();
        var values = sorted.Select(p => p.Value).ToArray();

        return t =>
        {
            int lo = LowerBound(times, t - window);
            int hi = UpperBound(times, t + window);
            if (lo >= hi) return null;
            double best = values[lo];
            for (int i = lo + 1; i < hi; i++)
                if (values[i] < best) best = values[i];
            return best;
        };
    }

    public static List<SampleRow> Compare(Recording recording)
    {
        var rttPoints = recording.Rows.GetValueOrDefault("rtt", [])
            .Where(r => r.Length >= 2)
            .Select(r => (r[0].GetDouble(), r[1].GetDouble()))
            .ToList();
        var ping = RollingMin(rttPoints, 30000.0);

        var byPid = new Dictionary<uint, List<(double Sent, double At, double Lat, double Lon, double V)>>();
        foreach (var r in recording.Rows.GetValueOrDefault("rx", []))
        {
            if (r.Length < 8) continue;
            double at = r[0].GetDouble();
            uint pid = r[1].GetUInt32();
            double sent = r[3].GetDouble();
            double lat = r[5].GetDouble();
            double lon = r[6].GetDouble();
            double v = r[7].GetDouble();
            if (!byPid.TryGetValue(pid, out var list)) byPid[pid] = list = [];
            list.Add((sent, at, lat, lon, v));
        }

        var offsets = new Dictionary<uint, Func<double, double?>>();
        var sentTimes = new Dictionary<uint, double[]>();
        foreach (var (pid, states) in byPid)
        {
            offsets[pid] = RollingMin(states.Select(s => (s.At, s.At - s.Sent)).ToList());
            states.Sort((a, b) => a.Sent.CompareTo(b.Sent));
            sentTimes[pid] = states.Select(s => s.Sent).ToArray();
        }

        var heading = new Dictionary<uint, (double Hx, double Hy)>();
        var result = new List<SampleRow>();

        foreach (var r in recording.Rows.GetValueOrDefault("copy", []))
        {
            if (r.Length < 7 || r[1].ValueKind != JsonValueKind.Number) continue;
            double at = r[0].GetDouble();
            uint pid = r[1].GetUInt32();
            double lat = r[4].GetDouble();
            double lon = r[5].GetDouble();
            if (!byPid.TryGetValue(pid, out var states)) continue;
            double? offset = offsets[pid](at);
            if (!offset.HasValue) continue;

            double half = (ping(at) ?? 0.0) / 2.0;
            double when = at - (offset.Value - half);
            int i = UpperBound(sentTimes[pid], when);
            if (i <= 0 || i >= states.Count) continue;

            var prev = states[i - 1];
            var next = states[i];
            double dt = next.Sent - prev.Sent;
            if (dt <= 0 || dt > 600.0) continue;

            double part = (when - prev.Sent) / dt;
            var there = (prev.Lat + (next.Lat - prev.Lat) * part, prev.Lon + (next.Lon - prev.Lon) * part);
            double speed = prev.V + (next.V - prev.V) * part;

            int j = Math.Max(0, i - 5);
            var (he, hn) = GeoProjection.Flat((states[j].Lat, states[j].Lon), (next.Lat, next.Lon));
            double hLen = double.Hypot(he, hn);
            if (hLen > 0.5)
                heading[pid] = (he / hLen, hn / hLen);

            var (east, north) = GeoProjection.Flat(there, (lat, lon));
            double along, side;
            if (heading.TryGetValue(pid, out var h))
            {
                along = east * h.Hx + north * h.Hy;
                side = Math.Abs(east * h.Hy - north * h.Hx);
            }
            else
            {
                along = double.Hypot(east, north);
                side = 0.0;
            }
            result.Add(new SampleRow(pid, at, speed, along, side, half));
        }

        return result;
    }

    public static double Quantile(IReadOnlyList<double> values, double q)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        int idx = Math.Min(sorted.Length - 1, Math.Max(0, (int)Math.Ceiling(q * sorted.Length) - 1));
        return sorted[idx];
    }

    public static double Median(IReadOnlyList<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        int n = sorted.Length;
        return n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) * 0.5;
    }

    public static (List<string> Lines, bool Good) FormatTable(IReadOnlyList<SampleRow> samples)
    {
        var lines = new List<string>();
        bool good = true;
        foreach (var band in Bands)
        {
            var part = samples.Where(s =>
            {
                double kmh = Math.Abs(s.SpeedMs) * 3.6;
                return kmh >= band.LowKmh && kmh < band.HighKmh;
            }).ToList();
            if (part.Count == 0) continue;

            var gaps = part.Select(s => Math.Abs(s.AlongM)).ToList();
            double p95 = Quantile(gaps, 0.95);
            double worst = gaps.Max();
            bool ok = p95 <= band.AllowedP95M && worst <= band.AllowedMaxM;
            good &= ok;
            double unsure = part.Max(s => Math.Abs(s.SpeedMs) * s.HalfPingMs / 1000.0);
            string name = band.HighKmh < 1 ? "standing" : FormattableString.Invariant($"{band.LowKmh:G}-{band.HighKmh:G} km/h");
            string verdict = ok ? "ok" : FormattableString.Invariant($"OVER ({band.AllowedP95M:G}/{band.AllowedMaxM:G})");
            lines.Add(FormattableString.Invariant(
                $"{name,12} {part.Count,6} {Median(gaps),8:F3} {p95,8:F3} {worst,8:F3} {Median(part.Select(s => s.AlongM).ToList()),+8:F3} {Quantile(part.Select(s => s.SideM).ToList(), 0.95),8:F3} {unsure,7:F3}  {verdict}"));
        }
        return (lines, good);
    }

    public static int RunCli(string[] args, TextWriter output)
    {
        if (args.Length is < 1 or > 2)
        {
            output.WriteLine("Usage: TswMp.Client compare <guest.jsonl> [host.jsonl]");
            return 2;
        }
        var guest = Load(args[0]);
        string GetStr(JsonElement el, string prop) =>
            el.TryGetProperty(prop, out var v) ? v.ToString() : "?";

        output.WriteLine($"watched on: {GetStr(guest.Head, "name")} ({GetStr(guest.Head, "role")}), {GetStr(guest.Head, "local")}, {GetStr(guest.Head, "room")}");
        if (args.Length == 2)
        {
            var host = Load(args[1]);
            output.WriteLine($"driven on:  {GetStr(host.Head, "name")} ({GetStr(host.Head, "role")}), {GetStr(host.Head, "local")}");
        }

        var pings = guest.Rows.GetValueOrDefault("rtt", []).Where(r => r.Length >= 2).Select(r => r[1].GetDouble()).ToList();
        if (pings.Count > 0)
            output.WriteLine(FormattableString.Invariant(
                $"ping: fastest {pings.Min():F1} ms, median {Median(pings):F1}, 95% {Quantile(pings, 0.95):F1}"));

        var samples = Compare(guest);
        if (samples.Count == 0)
            output.WriteLine("no reading of a followed copy in this recording");

        bool good = samples.Count > 0;
        foreach (uint pid in samples.Select(s => s.Pid).Distinct().OrderBy(p => p))
        {
            var mine = samples.Where(s => s.Pid == pid).ToList();
            double topKmh = mine.Max(s => Math.Abs(s.SpeedMs)) * 3.6;
            output.WriteLine(FormattableString.Invariant($"\nplayer {pid}: {mine.Count} readings, top speed {topKmh:F0} km/h"));
            output.WriteLine($"{"",12} {"count",6} {"median",8} {"95%",8} {"max",8} {"ahead",8} {"side95",8} {"clock+-",7}  metres");
            var (lines, ok) = FormatTable(mine);
            good &= ok;
            foreach (string l in lines) output.WriteLine(l);
            var worst = mine.MaxBy(s => Math.Abs(s.AlongM))!;
            output.WriteLine(FormattableString.Invariant(
                $"  worst {worst.AlongM:+0.00;-0.00;+0.00} m at {Math.Abs(worst.SpeedMs) * 3.6:F0} km/h, {(worst.AtMs - mine[0].AtMs) / 1000.0:F1} s after the first"));
        }

        output.WriteLine("\nevents on the watching PC");
        foreach (var row in guest.Rows.GetValueOrDefault("say", []))
        {
            if (row.Length >= 2)
            {
                string text = row[1].GetString() ?? "";
                if (EventRegex.IsMatch(text)) output.WriteLine("  " + text);
            }
        }
        output.WriteLine("\nRESULT: " + (good ? "within the limits" : "NOT within the limits, see OVER or missing readings above"));
        return good ? 0 : 1;
    }

    private static int LowerBound(double[] arr, double value)
    {
        int lo = 0, hi = arr.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (arr[mid] < value) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private static int UpperBound(double[] arr, double value)
    {
        int lo = 0, hi = arr.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (arr[mid] <= value) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
}
