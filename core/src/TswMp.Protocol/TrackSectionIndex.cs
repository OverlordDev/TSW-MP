using System.Text.Json;
using TswMp.Api;

namespace TswMp.Protocol;

public sealed record TrackSectionBoundary(double Fraction, Guid Section);

/// <summary>
/// Static package track-section geometry. It maps a rail-relative point to one or
/// two adjacent section IDs when the point is numerically on a split boundary.
/// This is geometry only. It does not claim that a train occupies only its head section.
/// </summary>
public sealed class TrackSectionIndex
{
    private readonly Dictionary<Guid, TrackSectionBoundary[]> _rails;
    private readonly HashSet<Guid> _sections = [];

    public string Package { get; }
    public int RailCount => _rails.Count;

    public TrackSectionIndex(string package, Dictionary<Guid, TrackSectionBoundary[]> rails)
    {
        if (string.IsNullOrWhiteSpace(package) || rails.Count == 0)
            throw new ArgumentException("Track-section index is empty.");
        Package = package;
        _rails = rails;
        foreach (var (ribbon, boundaries) in _rails)
        {
            if (ribbon == Guid.Empty || boundaries.Length == 0 || boundaries[0].Fraction != 0.0)
                throw new FormatException("Each rail needs a section beginning at fraction zero.");
            double previous = -1.0;
            foreach (var boundary in boundaries)
            {
                if (!double.IsFinite(boundary.Fraction) || boundary.Fraction is < 0 or >= 1 ||
                    boundary.Fraction <= previous || boundary.Section == Guid.Empty)
                    throw new FormatException("Invalid or unordered track-section boundary.");
                previous = boundary.Fraction;
                _sections.Add(boundary.Section);
            }
        }
    }

    public static TrackSectionIndex Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        if (root.GetProperty("version").GetInt32() != 1)
            throw new FormatException("Unsupported track-section index version.");
        string package = root.GetProperty("package").GetString() ?? "";
        var rails = new Dictionary<Guid, TrackSectionBoundary[]>();
        foreach (var prop in root.GetProperty("rails").EnumerateObject())
        {
            if (!GuidWire.TryParseHex32(prop.Name, out var ribbon) || ribbon == Guid.Empty)
                throw new FormatException("Invalid track-section ribbon GUID.");
            var boundaries = new List<TrackSectionBoundary>();
            foreach (var row in prop.Value.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 2 ||
                    !GuidWire.TryParseHex32(row[1].GetString(), out var section) || section == Guid.Empty)
                    throw new FormatException("Invalid track-section row.");
                boundaries.Add(new TrackSectionBoundary(row[0].GetDouble(), section));
            }
            if (!rails.TryAdd(ribbon, [.. boundaries]))
                throw new FormatException("Duplicate track-section ribbon.");
        }
        return new TrackSectionIndex(package, rails);
    }

    /// <summary>
    /// Return the section containing this point. Both adjacent sections are returned
    /// when the point is within boundaryTolerance of a split. Tolerance is in normalized
    /// ribbon fraction and defaults to numeric rounding protection only.
    /// </summary>
    public IReadOnlySet<Guid>? SectionsAt(RailPosition point, double boundaryTolerance = 1e-8)
    {
        if (point.Ribbon == Guid.Empty || point.Fraction is < 0 or > 1 || point.Direction > 1 ||
            !double.IsFinite(point.Fraction) || !double.IsFinite(boundaryTolerance) ||
            boundaryTolerance is < 0 or > 0.01 || !_rails.TryGetValue(point.Ribbon, out var rows))
            return null;

        int lo = 0, hi = rows.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (rows[mid].Fraction <= point.Fraction) lo = mid + 1;
            else hi = mid;
        }

        int current = Math.Max(0, lo - 1);
        var result = new HashSet<Guid> { rows[current].Section };
        if (current > 0 && point.Fraction - rows[current].Fraction <= boundaryTolerance)
            result.Add(rows[current - 1].Section);
        if (current + 1 < rows.Length && rows[current + 1].Fraction - point.Fraction <= boundaryTolerance)
            result.Add(rows[current + 1].Section);
        return result;
    }

    /// <summary>
    /// Enumerate sections covered by a train of known length ending at <paramref name="head"/>.
    /// The route must contain every required turnout choice. Unknown geometry, insufficient
    /// route coverage, or a loop that cannot be proven to cover the requested length returns null.
    /// The caller remains responsible for obtaining a trustworthy length and head position.
    /// </summary>
    public IReadOnlySet<Guid>? SectionsUnderTrain(
        StationIndex stations,
        RailPosition head,
        double lengthM,
        IReadOnlyDictionary<(string Node, Guid InRibbon), Guid>? route = null,
        double boundaryTolerance = 1e-8)
    {
        ArgumentNullException.ThrowIfNull(stations);
        if (!stations.IsValid(head) || !double.IsFinite(lengthM) || lengthM is <= 0 or > 10_000 ||
            !double.IsFinite(boundaryTolerance) || boundaryTolerance is < 0 or > 0.01)
            return null;

        // Advance with a negative distance walks opposite the train direction, returning a
        // tail point whose Direction still points along the train's forward route.
        var tail = stations.Advance(head, -lengthM, route);
        if (tail is not { } start)
            return null;

        var occupied = new HashSet<Guid>();
        bool covered = false;
        foreach (var (ribbon, pos, dir, total, span) in stations.Walk(start, lengthM, route))
        {
            if (!_rails.TryGetValue(ribbon, out var rows) || !double.IsFinite(span) || span < 0)
                return null;
            double remaining = lengthM - total;
            if (remaining <= 0)
            {
                covered = true;
                break;
            }
            double along = Math.Min(span, remaining);
            double end = pos + (dir == 0 ? 1 : -1) * along / stations.RailLength(ribbon);
            double low = Math.Min(pos, end);
            double high = Math.Max(pos, end);
            AddIntervalSections(rows, low, high, boundaryTolerance, occupied);
            if (along >= remaining - 1e-8)
            {
                covered = true;
                break;
            }
        }
        return covered && occupied.Count > 0 ? occupied : null;
    }

    private static void AddIntervalSections(
        TrackSectionBoundary[] rows,
        double low,
        double high,
        double tolerance,
        HashSet<Guid> output)
    {
        int lo = 0, hi = rows.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (rows[mid].Fraction <= low) lo = mid + 1;
            else hi = mid;
        }
        int first = Math.Max(0, lo - 1);
        int last = first;
        while (last + 1 < rows.Length && rows[last + 1].Fraction <= high + tolerance) last++;
        for (int i = first; i <= last; i++) output.Add(rows[i].Section);
        if (first > 0 && low - rows[first].Fraction <= tolerance)
            output.Add(rows[first - 1].Section);
        if (last + 1 < rows.Length && rows[last + 1].Fraction - high <= tolerance)
            output.Add(rows[last + 1].Section);
    }

    public bool ContainsSection(Guid section) =>
        _sections.Contains(section);
}
