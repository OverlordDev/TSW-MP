using System.Globalization;
using System.Net;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TswMp.Protocol;

namespace TswMp.Client;

/// <summary>Server-managed train placement and tracking on the local game.</summary>
public sealed class WorldSync
{
    public const double SameTrainM = 16.0;
    public const double ClearM = 30.0;
    public const double RetryS = 30.0;
    public const double CheckS = 10.0;
    public const double FollowS = 5.0;
    public const double MovedM = 2.0;
    public const double StoodM = 0.05;
    public const double ReachM = 50.0;

    public static readonly Dictionary<string, (string Level, string Room)> Routes = new(StringComparer.Ordinal)
    {
        ["TrainingCentre"] = ("TrainingCentreMap", "coop"),
        ["Osten"] = ("WuppertalMap", "coop-osten"),
    };

    private static readonly Regex SpawnIdRegex = new(@"spawned: id=([0-9A-F]{32})", RegexOptions.Compiled);
    private static readonly Regex CarsRegex = new(@" cars=(\S+)", RegexOptions.Compiled);
    private static readonly Regex NearestRegex = new(@"nearest=([\d.]+)m (\S+)", RegexOptions.Compiled);
    private static readonly Regex AlongRegex = new(@"along=(-?[\d.]+)", RegexOptions.Compiled);
    private static readonly Regex ShiftRegex = new(@"ribbon=([0-9A-F]{32}) pos=([\d.]+) flip=([01])", RegexOptions.Compiled);
    private static readonly Regex LocateRegex = new(@"ribbon=([0-9A-F]{32}) pos=([\d.]+) dir=([01])", RegexOptions.Compiled);
    private static readonly Regex CountRegex = new(@"count: vehicles=(\d+) session=(\S+)", RegexOptions.Compiled);
    private static readonly Regex NearRegex = new(@"ribbon=([0-9A-F]{32}) pos=([\d.]+) dir=([01]) .*nearest=([\d.]+)m", RegexOptions.Compiled);
    private static readonly Regex FromPlayerRegex = new(@"from_player=([\d.]+)m", RegexOptions.Compiled);
    private static readonly Regex Hex32Regex = new(@"\A[0-9A-F]{32}\z", RegexOptions.Compiled);
    private static readonly Regex TicketHexRegex = new(@"\A[0-9a-f]{24}\z", RegexOptions.Compiled);

    public sealed record TicketRecord(string Ticket, string Formation, Guid Ribbon, double Pos, byte Direction);

    private readonly IPEndPoint _address;
    private readonly IModMailbox _mod;
    private readonly Action<string> _say;
    private readonly string _tablePath;
    private readonly ConcurrentDictionary<object, double> _retry = [];
    private readonly ConcurrentDictionary<uint, double> _seen = [];
    private readonly ConcurrentDictionary<object, string> _said = [];
    private readonly Dictionary<uint, int> _missed = [];
    private readonly Dictionary<uint, string> _was = [];
    private readonly Dictionary<uint, double> _looked = [];

    // The world loop, receive loop and follower tasks can run concurrently.
    // Lock compound updates and persistence, never hold the lock over an await.
    private readonly object _state = new();
    private volatile ConnectionLink? _link;
    private volatile SwitchSync _switches;
    private volatile string? _mine;
    private volatile string? _session;
    private volatile bool _ready;
    private (string Vehicle, ushort[] Values, double At)? _ownCab;
    private volatile Dictionary<string, ushort[]> _near = new(StringComparer.Ordinal);
    private string? _cleared;
    private int? _counted;
    private double _movedAt;
    private bool _lost;
    private string _written = "";

    public string Route { get; }
    public string ExpectedLevel { get; }
    public string Room { get; }
    public IModMailbox Mod => _mod;
    public SwitchSync Switches => _switches;
    public ConnectionLink? Link
    {
        get => _link;
        set
        {
            lock (_state)
            {
                if (value != null)
                {
                    if (value.Hello.Session != Room || value.Hello.Route != Route || !_address.Equals(value.Address))
                        throw new ArgumentException("Link must join this world", nameof(value));
                    value.World = this;
                }
                _link = value;
            }
        }
    }
    public Func<double>? ClockMs { get; set; }

    public ConcurrentDictionary<uint, WireTrain> Trains { get; } = [];
    public ConcurrentDictionary<uint, string> Local { get; } = [];
    public ConcurrentDictionary<uint, string[]> Members { get; } = [];
    public ConcurrentDictionary<uint, double> Base { get; } = [];
    public ConcurrentDictionary<uint, WireTrain> Unsent { get; } = [];
    public ConcurrentDictionary<uint, TicketRecord> Tickets { get; } = [];
    public ConcurrentDictionary<uint, int> Relocated { get; } = [];
    private HashSet<uint> Preparing { get; } = [];
    private HashSet<uint> Arrivals { get; } = [];
    public Dictionary<string, CabDoorsTracker> Doors { get; } = new(StringComparer.Ordinal);
    public (string Vehicle, ushort[] Values, double At)? OwnCab { get { lock (_state) return _ownCab; } set { lock (_state) _ownCab = value; } }
    public Dictionary<uint, (double At, WirePerson Person)> People { get; } = [];
    public IReadOnlyDictionary<string, ushort[]> Near { get => _near; set => _near = new(value, StringComparer.Ordinal); }

    public string? Session => _session;
    public string? Mine { get => _mine; set => _mine = value; }
    public bool Ready => _ready;

    public static string StorageDir(string runDir, string route) =>
        route == "Osten" ? Path.Combine(runDir, "osten") : runDir;

    public static string RoomFor(string route) => Routes[route].Room;

    public WorldSync(IPEndPoint address, IModMailbox mod, Action<string> say, string? room = null, string route = "TrainingCentre")
    {
        if (!Routes.TryGetValue(route, out var routeInfo))
            throw new ArgumentException("unsupported route: " + route, nameof(route));
        Route = route;
        ExpectedLevel = routeInfo.Level;
        Room = room ?? routeInfo.Room;
        _address = address;
        _mod = mod;
        _say = say;
        _switches = new SwitchSync(Room, mod, say);
        _tablePath = Path.Combine(StorageDir(mod.RunDirectory, route), "trains.json");
        LoadSavedTable();
        foreach (uint net in Local.Keys) _seen[net] = double.NegativeInfinity;
        _written = SerializeState();
    }

    public void RememberPeer()
    {
        string folder = StorageDir(_mod.RunDirectory, Route);
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "switch-peer.txt");
        if (!File.Exists(path))
            File.WriteAllText(path, Switches.Node.ToString(CultureInfo.InvariantCulture), Encoding.ASCII);
        ulong id = ulong.Parse(File.ReadAllText(path, Encoding.ASCII).Trim(), CultureInfo.InvariantCulture);
        if (id == 0) throw new InvalidDataException("invalid switch peer ID");
        Switches.Node = id;
    }

    private void LoadSavedTable()
    {
        if (!File.Exists(_tablePath)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_tablePath, Encoding.UTF8));
            var root = doc.RootElement;
            if (root.TryGetProperty("local", out var loc))
                foreach (var p in loc.EnumerateObject())
                    if (uint.TryParse(p.Name, out uint net) && p.Value.GetString() is { } v) Local[net] = v;
            if (root.TryGetProperty("base", out var b))
                foreach (var p in b.EnumerateObject())
                    if (uint.TryParse(p.Name, out uint net)) Base[net] = p.Value.GetDouble();
            if (root.TryGetProperty("session", out var sess) && sess.ValueKind == JsonValueKind.String)
                _session = sess.GetString();
            if (root.TryGetProperty("cleared", out var clr) && clr.ValueKind == JsonValueKind.String)
                _cleared = clr.GetString();
            if (root.TryGetProperty("tickets", out var tks))
            {
                foreach (var p in tks.EnumerateObject())
                {
                    if (!uint.TryParse(p.Name, out uint net) || p.Value.GetArrayLength() != 5) continue;
                    string tk = p.Value[0].GetString() ?? "";
                    string form = p.Value[1].GetString() ?? "";
                    string ribHex = p.Value[2].GetString() ?? "";
                    double pos = p.Value[3].GetDouble();
                    byte dir = (byte)p.Value[4].GetInt32();
                    if (TicketHexRegex.IsMatch(tk) && GuidWire.TryParseHex32(ribHex, out var rib) &&
                        LateJoin.Models.Contains(form) && new WireTrain(net, form, rib, pos, dir).IsValid())
                    {
                        Tickets[net] = new TicketRecord(tk, form, rib, pos, dir);
                        Arrivals.Add(net);
                    }
                }
            }
            if (root.TryGetProperty("members", out var mem))
            {
                foreach (var p in mem.EnumerateObject())
                {
                    if (!uint.TryParse(p.Name, out uint net) || p.Value.ValueKind != JsonValueKind.Array) continue;
                    var ids = p.Value.EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
                    if (ids.Length > 1 && Local.GetValueOrDefault(net) == ids[0] &&
                        ids.Distinct().Count() == ids.Length && ids.All(x => Hex32Regex.IsMatch(x)))
                        Members[net] = ids;
                }
            }
        }
        catch { }
    }

    public string SerializeState()
    {
        lock (_state) return SerializeStateLocked();
    }

    private string SerializeStateLocked()
    {
        var obj = new Dictionary<string, object?>
        {
            ["local"] = Local.ToDictionary(kv => kv.Key.ToString(CultureInfo.InvariantCulture), kv => kv.Value),
            ["base"] = Base.ToDictionary(kv => kv.Key.ToString(CultureInfo.InvariantCulture), kv => kv.Value),
            ["session"] = Session,
            ["cleared"] = _cleared,
        };
        if (Tickets.Count > 0)
            obj["tickets"] = Tickets.ToDictionary(kv => kv.Key.ToString(CultureInfo.InvariantCulture),
                kv => new object[] { kv.Value.Ticket, kv.Value.Formation, GuidWire.ToHexUpper(kv.Value.Ribbon), kv.Value.Pos, kv.Value.Direction });
        if (Members.Count > 0)
            obj["members"] = Members.ToDictionary(kv => kv.Key.ToString(CultureInfo.InvariantCulture), kv => kv.Value);
        return JsonSerializer.Serialize(obj);
    }

    public void Save()
    {
        lock (_state) SaveLocked();
    }

    private bool SaveLocked()
    {
        string content = SerializeStateLocked();
        if (content == _written) return true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_tablePath)!);
            string tmp = _tablePath + ".tmp";
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            File.Move(tmp, _tablePath, overwrite: true);
            _written = content;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Note("save", $"cannot save local train table: {ex.Message}");
            return false;
        }
    }

    public void Forget()
    {
        lock (_state)
        {
            if (Switches.Ready) Switches.Show("HOLD map changed");
            _switches = new SwitchSync(Room, _mod, _say, Switches.Node);
            Preparing.Clear(); Arrivals.Clear(); Tickets.Clear(); Relocated.Clear();
            Local.Clear(); Members.Clear(); Base.Clear(); _retry.Clear(); _was.Clear(); _looked.Clear();
            _counted = null;
            _ready = false;
        }
    }

    public void Note(object key, string text)
    {
        if (_said.GetValueOrDefault(key) != text)
        {
            _said[key] = text;
            _say(text);
        }
    }

    public void ClearNote(object key) => _said.TryRemove(key, out _);

    // ----- IDs -----

    public string Reference(string vehicle)
    {
        lock (_state)
        {
            foreach (var (net, ids) in Members)
                if (ids.Contains(vehicle) && Local.GetValueOrDefault(net) == ids[0]) return ids[0];
            return vehicle;
        }
    }

    public string Tag(string vehicle)
    {
        lock (_state)
        {
            string anchor = Reference(vehicle);
            foreach (var (net, mine) in Local)
                if (mine == anchor) return $"net:{net}";
            return vehicle;
        }
    }

    public string? VehicleOf(string tag)
    {
        lock (_state)
        {
            if (!tag.StartsWith("net:", StringComparison.Ordinal)) return tag;
            if (!uint.TryParse(tag.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out uint net)) return null;
            if (!Trains.TryGetValue(net, out var train) || train.Formation is ProtocolConstants.ClearFormation or ProtocolConstants.GoneFormation)
                return null;
            if (Preparing.Contains(net) || (Tickets.ContainsKey(net) && !Base.ContainsKey(net))) return null;
            return Local.GetValueOrDefault(net);
        }
    }

    // ----- mod helpers -----

    public async Task<string?> LevelAsync(CancellationToken ct = default)
    {
        string req = Route == "Osten" ? "level osten" : "level";
        string? line = await _mod.AskAsync(req, "level: ", ct: ct);
        if (string.IsNullOrEmpty(line) || line.Contains("error: ", StringComparison.Ordinal) || !line.Contains("level: ", StringComparison.Ordinal))
            return null;
        string val = line[(line.IndexOf("level: ", StringComparison.Ordinal) + 7)..].Trim();
        return val.Length > 0 ? val : null;
    }

    public async Task<bool> StandingAsync(string vehicle, CancellationToken ct) =>
        await _mod.AskAsync($"trains {vehicle}", $"trains: {vehicle}", 2.0, ct: ct) != null;

    public string[]? ParseSpawnIds(string formation, string? line)
    {
        var m = SpawnIdRegex.Match(line ?? "");
        if (!m.Success)
        {
            string why = line != null
                ? line.Split(" error: ")[^1].Split("spawned: ")[^1]
                : "no new vehicle seen";
            Note("spawn", $"could not place {formation}: {why}");
            return null;
        }
        var cm = CarsRegex.Match(line!);
        string[] ids = cm.Success ? cm.Groups[1].Value.Split(',') : [m.Groups[1].Value];
        int? wanted = formation switch { "br422" => 4, "br185x10" => 11, "br146" or "class66" => 1, _ => null };
        if (ids[0] != m.Groups[1].Value || ids.Distinct().Count() != ids.Length ||
            (wanted.HasValue && ids.Length != wanted.Value) ||
            !ids.All(uid => Hex32Regex.IsMatch(uid) && GuidWire.TryParseHex32(uid, out var g) && g != Guid.Empty))
        {
            Note("spawn", "incomplete train, check mod version and active vehicles");
            return null;
        }
        return ids;
    }

    public async Task<string[]?> SpawnAsync(string formation, Guid ribbon, double pos, byte direction, CancellationToken ct)
    {
        string cmd = FormattableString.Invariant($"spawn {formation} {GuidWire.ToHexUpper(ribbon)} {pos:F6} {direction}");
        string? line = await _mod.AskAsync(cmd, "spawned:", 12.0, ct: ct);
        return ParseSpawnIds(formation, line);
    }

    public void Bind(uint net, string[] ids)
    {
        lock (_state)
        {
            Local[net] = ids[0];
            _seen[net] = GameClock.MonotonicSeconds();
            Members.TryRemove(net, out _);
            if (ids.Length > 1) Members[net] = ids;
        }
    }

    private void Unbind(uint net)
    {
        Local.TryRemove(net, out _);
        Members.TryRemove(net, out _);
        Base.TryRemove(net, out _);
        Tickets.TryRemove(net, out _);
        _retry.TryRemove(net, out _);
        _seen.TryRemove(net, out _);
        Arrivals.Remove(net);
    }

    public bool IsArriving(uint net) { lock (_state) return Arrivals.Contains(net); }
    public void FinishArrival(uint net) { lock (_state) Arrivals.Remove(net); }

    public void ClaimVehicle(string vehicle)
    {
        lock (_state)
        {
            foreach (var (net, anchor) in Local)
            {
                if (anchor != vehicle || !Tickets.TryRemove(net, out _)) continue;
                Arrivals.Remove(net);
                SaveLocked();
            }
        }
    }

    public async Task<double?> AlongAsync(string vehicle, WireTrain train, CancellationToken ct)
    {
        string cmd = FormattableString.Invariant($"where {vehicle} {GuidWire.ToHexUpper(train.Ribbon)} {train.Pos:F6}");
        string? line = await _mod.AskAsync(cmd, "where: ", ct: ct);
        var m = AlongRegex.Match(line ?? "");
        return m.Success ? double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }

    public async Task MeasureAsync(uint net, WireTrain train, CancellationToken ct)
    {
        if (!Local.TryGetValue(net, out var veh)) return;
        double? metres = await AlongAsync(veh, train, ct);
        lock (_state)
            if (metres.HasValue && Local.GetValueOrDefault(net) == veh)
                Base[net] = train.Direction != 0 ? -metres.Value : metres.Value;
    }

    public async Task MovingCopyAsync(uint net, WireTrain train, CancellationToken ct)
    {
        WireTrain target;
        string command;
        if (Tickets.TryGetValue(net, out var existing))
        {
            if (existing.Formation != train.Formation) return;
            target = new WireTrain(net, existing.Formation, existing.Ribbon, existing.Pos, existing.Direction);
            command = $"receipt {existing.Ticket}";
        }
        else
        {
            target = train;
            string ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
            lock (_state)
            {
                Tickets[net] = new TicketRecord(ticket, train.Formation, train.Ribbon, train.Pos, train.Direction);
                if (!SaveLocked())
                {
                    Tickets.TryRemove(net, out _);
                    return;
                }
            }
            command = FormattableString.Invariant($"spawn {train.Formation} {GuidWire.ToHexUpper(train.Ribbon)} {train.Pos:F9} {train.Direction} moving {ticket}");
        }

        string? line = await _mod.AskAsync(command, "spawned:", 8.0, ct: ct);
        if (line != null && line.Contains("spawned: refused ", StringComparison.Ordinal))
        {
            lock (_state)
            {
                Tickets.TryRemove(net, out _);
                SaveLocked();
            }
            Note(net, line);
            return;
        }
        var ids = ParseSpawnIds(train.Formation, line);
        if (ids == null) { Note(net, $"net:{net} awaiting placement receipt, no second spawn"); return; }
        if (ids.Any(uid => Tag(uid).StartsWith("net:", StringComparison.Ordinal))) { Note(net, $"net:{net} vehicle already bound"); return; }

        lock (_state)
        {
            Preparing.Add(net);
            Arrivals.Add(net);
            Bind(net, ids);
            Base.TryRemove(net, out _);
            SaveLocked();
        }
        try
        {
            await MeasureAsync(net, target, ct);
            Save();
        }
        finally
        {
            lock (_state) Preparing.Remove(net);
        }
    }

    public async Task ReplaceDistantAsync(uint net, string vehicle, CancellationToken ct)
    {
        var rkey = ("retire", net);
        if (!Tickets.TryGetValue(net, out var tk) || Local.GetValueOrDefault(net) != vehicle || Mine != null ||
            Relocated.GetValueOrDefault(net) >= 2 || !Switches.Ready ||
            GameClock.MonotonicSeconds() < _retry.GetValueOrDefault(rkey))
            return;

        string[] ids = Members.GetValueOrDefault(net) ?? [vehicle];
        _retry[rkey] = GameClock.MonotonicSeconds() + 3.0;
        string? line = await _mod.AskAsync($"retire {tk.Ticket} {string.Join(',', ids)}", "retired:", 6.0, ct: ct);
        if (string.IsNullOrEmpty(line) || !line.EndsWith($"retired: {tk.Ticket} gone", StringComparison.Ordinal) ||
            Local.GetValueOrDefault(net) != vehicle)
        {
            Note(rkey, $"net:{net} distant copy retained, waiting for safe alignment");
            return;
        }
        lock (_state)
        {
            if (Local.GetValueOrDefault(net) != vehicle || Tickets.GetValueOrDefault(net) != tk) return;
            Relocated[net] = Relocated.GetValueOrDefault(net) + 1;
            Unbind(net);
            SaveLocked();
        }
        _say($"net:{net} empty distant copy retired, requesting a fresh live position");
    }

    private async Task PlaceAsync(uint net, WireTrain train, CancellationToken ct)
    {
        if (Local.ContainsKey(net) || GameClock.MonotonicSeconds() < _retry.GetValueOrDefault(net)) return;
        if (Tickets.ContainsKey(net)) { await MovingCopyAsync(net, train, ct); return; }
        if (ClockMs != null)
        {
            var choice = await LateJoin.SpawnPointAsync(this, train, ct);
            if (choice == null || Trains.GetValueOrDefault(net, train).Formation != train.Formation) return;
            var (chosen, moving) = choice.Value;
            if (moving) { await MovingCopyAsync(net, chosen, ct); return; }
            train = chosen;
        }
        _retry[net] = GameClock.MonotonicSeconds() + RetryS;
        string? line = await _mod.AskAsync(FormattableString.Invariant($"at {GuidWire.ToHexUpper(train.Ribbon)} {train.Pos:F6}"), "at: ", ct: ct);
        var m = NearestRegex.Match(line ?? "");
        if (!m.Success) { Note(net, $"cannot look at the place of {train.Formation}"); return; }
        double gap = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        string there = m.Groups[2].Value;
        string[]? ids;
        if (gap <= SameTrainM && there == _was.GetValueOrDefault(net))
        {
            ids = Members.GetValueOrDefault(net) ?? [there];
            _say($"{train.Formation} from the server is already standing there");
        }
        else if (gap < ClearM)
        {
            Note(net, $"{train.Formation}: its place is taken by something {gap:F0} m away");
            return;
        }
        else
        {
            ids = await SpawnAsync(train.Formation, train.Ribbon, train.Pos, train.Direction, ct);
            if (ids == null) return;
            _say($"{train.Formation} from the server is on the track");
        }
        Bind(net, ids);
        await MeasureAsync(net, train, ct);
    }

    private void Sure(bool known)
    {
        if (known == _lost)
        {
            _say(known
                ? "the place of your train is saved again"
                : "cannot tell which track your train is on here (a switch?): the server keeps the last sure place, drive on");
            _lost = !known;
        }
    }

    private async Task FollowOwnAddressAsync(CancellationToken ct)
    {
        if (GameClock.MonotonicSeconds() < _movedAt) return;
        _movedAt = GameClock.MonotonicSeconds() + FollowS;
        foreach (var (net, vehicle) in Local.ToArray())
        {
            if (vehicle != Mine || !Base.TryGetValue(net, out double ahead) ||
                !Trains.TryGetValue(net, out var train) || train.Formation == ProtocolConstants.GoneFormation)
                continue;
            double? metres = await AlongAsync(vehicle, train, ct);
            Guid newRib = Guid.Empty;
            double newPos = 0;
            byte newDir = 0;
            bool ok = false;

            if (metres.HasValue)
            {
                double sign = train.Direction != 0 ? -1.0 : 1.0;
                double gone = metres.Value - sign * ahead;
                bool stood = _looked.TryGetValue(net, out double prev) && Math.Abs(metres.Value - prev) < StoodM;
                _looked[net] = metres.Value;
                if (Math.Abs(gone) <= (stood ? StoodM : MovedM)) { Sure(true); continue; }

                string? sl = await _mod.AskAsync(
                    FormattableString.Invariant($"shift {GuidWire.ToHexUpper(train.Ribbon)} {train.Pos:F6} {gone:F2}"), "shift: ", ct: ct);
                var sm = ShiftRegex.Match(sl ?? "");
                if (sm.Success && GuidWire.TryParseHex32(sm.Groups[1].Value, out newRib))
                {
                    newPos = double.Parse(sm.Groups[2].Value, CultureInfo.InvariantCulture);
                    newDir = (byte)(train.Direction ^ int.Parse(sm.Groups[3].Value, CultureInfo.InvariantCulture));
                    ok = true;
                }
            }
            if (!ok)
            {
                string? ll = await _mod.AskAsync(
                    FormattableString.Invariant($"locate {vehicle} {GuidWire.ToHexUpper(train.Ribbon)} {train.Pos:F6} {train.Direction} {ahead:F2}"),
                    "locate: ", ct: ct);
                var lm = LocateRegex.Match(ll ?? "");
                if (!lm.Success || !GuidWire.TryParseHex32(lm.Groups[1].Value, out newRib)) { Sure(false); continue; }
                newPos = double.Parse(lm.Groups[2].Value, CultureInfo.InvariantCulture);
                newDir = (byte)int.Parse(lm.Groups[3].Value, CultureInfo.InvariantCulture);
            }
            Sure(true);
            var moved = new WireTrain(net, train.Formation, newRib, newPos, newDir);
            if (moved.IsValid() && Link?.Client is { } peer && Mine == vehicle && Trains.GetValueOrDefault(net) == train)
            {
                var payload = PacketCodec.PackString(Room).Concat(PacketCodec.PackTrain(moved)).ToArray();
                peer.SendRaw(PacketCodec.Build(PType.TrainPut, payload));
            }
        }
    }

    private async Task<bool> SettledAsync(CancellationToken ct)
    {
        string? line = await _mod.AskAsync("count", "count: ", ct: ct);
        var m = CountRegex.Match(line ?? "");
        if (!m.Success) return false;
        int count = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        string session = m.Groups[2].Value;
        if (session != Session) { Forget(); _session = session; }
        if (!Ready) { _ready = _counted == count; _counted = count; }
        return Ready;
    }

    private async Task ClearDefaultStockAsync(CancellationToken ct)
    {
        var keepIds = Local.SelectMany(kv => Members.GetValueOrDefault(kv.Key) ?? [kv.Value]).ToArray();
        string keep = keepIds.Length > 0 ? string.Join(',', keepIds) : "-";
        string? line = await _mod.AskAsync($"clear {keep}", "cleared:", 180.0, ct: ct);
        if (line != null && line.Contains("cleared:", StringComparison.Ordinal))
        {
            _cleared = Session;
            _say(line[(line.IndexOf(' ') + 1)..]);
        }
        else
        {
            string why = line != null && line.Contains(" error: ", StringComparison.Ordinal) ? line.Split(" error: ")[1] : "no answer";
            Note("clear", $"could not take the old trains away: {why}");
        }
    }

    public async Task AddAsync(string formation, CancellationToken ct)
    {
        if (formation == ProtocolConstants.GoneFormation || !new WireTrain(1, formation, Guid.NewGuid(), 0, 0).IsValid())
        {
            _say($"not a train name: {formation}");
            return;
        }
        if (formation == ProtocolConstants.ClearFormation)
        {
            if (!Trains.Values.Any(t => t.Formation == ProtocolConstants.ClearFormation))
            {
                uint net = RandomU32();
                QueueTrain(new WireTrain(net, ProtocolConstants.ClearFormation, Guid.Empty, 0, 0));
            }
            _say("from now on only trains from the server stand in this room");
            return;
        }
        string? line = await _mod.AskAsync("near 25", "near: ", ct: ct);
        var m = NearRegex.Match(line ?? "");
        if (!m.Success || !GuidWire.TryParseHex32(m.Groups[1].Value, out var ribbon))
        {
            _say("no track found beside you: stand next to a free track");
            return;
        }
        double pos = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        byte dir = (byte)int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        double nearest = double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
        if (nearest < ClearM) { _say("the track beside you is taken: walk to an empty one"); return; }
        var ids = await SpawnAsync(formation, ribbon, pos, dir, ct);
        if (ids == null) return;
        uint newNet = RandomU32();
        var tr = new WireTrain(newNet, formation, ribbon, pos, dir);
        QueueTrain(tr);
        Bind(newNet, ids);
        await MeasureAsync(newNet, tr, ct);
        _say($"{formation} added: your friend will get it too");
    }

    private void QueueTrain(WireTrain train)
    {
        lock (_state) Trains[train.Net] = Unsent[train.Net] = train;
    }

    public void Drop(uint net) =>
        QueueTrain(new WireTrain(net, ProtocolConstants.GoneFormation, Guid.Empty, 0, 0));

    private async Task RemoveAsync(bool everything, CancellationToken ct)
    {
        var live = Trains.Where(kv => kv.Value.Formation != ProtocolConstants.GoneFormation).Select(kv => kv.Key).ToHashSet();
        if (everything)
        {
            foreach (uint net in live) Drop(net);
            _say("the server is empty now: the level trains come back after a level restart");
            return;
        }
        (double Dist, uint Net)? nearest = null;
        foreach (var (net, vehicle) in Local.ToArray())
        {
            if (!live.Contains(net)) continue;
            foreach (string uid in Members.GetValueOrDefault(net) ?? [vehicle])
            {
                string? line = await _mod.AskAsync($"trains {uid}", $"trains: {uid}", 2.0, ct: ct);
                var m = FromPlayerRegex.Match(line ?? "");
                if (m.Success)
                {
                    double d = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                    if (nearest == null || d < nearest.Value.Dist) nearest = (d, net);
                }
            }
        }
        if (nearest == null || nearest.Value.Dist > ReachM)
        {
            _say($"no train from the server within {ReachM:F0} m of you: walk up to it");
            return;
        }
        string form = Trains[nearest.Value.Net].Formation;
        Drop(nearest.Value.Net);
        _say($"{form} removed from the server: it goes for your friend too");
    }

    private async Task TakeAsync(uint net, string vehicle, CancellationToken ct)
    {
        var rkey = ("take", net);
        if (GameClock.MonotonicSeconds() < _retry.GetValueOrDefault(rkey)) return;
        string? line = await _mod.AskAsync($"remove {vehicle}", "removed:", 8.0, ct: ct);
        if (line != null && (line.Contains("is gone", StringComparison.Ordinal) || line.Contains("no vehicle with id", StringComparison.Ordinal)))
        {
            lock (_state)
                if (Local.GetValueOrDefault(net) == vehicle) Unbind(net);
            _say("a train removed from the server is off the track");
            return;
        }
        _retry[rkey] = GameClock.MonotonicSeconds() + 5.0;
        string why = line != null && line.Contains(" error: ", StringComparison.Ordinal) ? line.Split(" error: ")[1] : "it is still there";
        Note(rkey, $"could not take a removed train away yet: {why}");
    }

    private string? ReadAddRequest()
    {
        string path = Path.Combine(StorageDir(_mod.RunDirectory, Route), "add.txt");
        try
        {
            if (!File.Exists(path)) return null;
            var words = File.ReadAllText(path, Encoding.UTF8).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            File.Delete(path);
            return words.Length == 0 ? null : string.Join(' ', words.Take(2));
        }
        catch { return null; }
    }

    private async Task PollSwitchesAsync(CancellationToken ct)
    {
        if (Link?.Client is { } peer && Ready && Session != null)
        {
            try { await Switches.PollAsync(peer, Session, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Switches.Show("HOLD switch poll failed");
                Note("switches", $"cannot sync switches: {ex.Message}");
            }
        }
    }

    private async Task StepAsync(CancellationToken ct)
    {
        string? wanted = ReadAddRequest();
        if (wanted == "remove all") { await RemoveAsync(true, ct); wanted = null; }
        string? lvl = await LevelAsync(ct);
        if (lvl == null) return;
        if (lvl != ExpectedLevel)
        {
            Forget();
            if (wanted != null) _say($"load {ExpectedLevel} in Free Roam first, then ask again");
            return;
        }
        if (!await SettledAsync(ct))
        {
            if (wanted != null)
                File.WriteAllText(Path.Combine(StorageDir(_mod.RunDirectory, Route), "add.txt"), wanted, new UTF8Encoding(false));
            return;
        }
        await PollSwitchesAsync(ct);
        if (wanted != null)
        {
            var parts = wanted.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts[0] != "remove") await AddAsync(parts[0], ct);
            else if (parts.Length == 1 || (parts.Length == 2 && parts[1] == "all")) await RemoveAsync(parts.Length == 2, ct);
            else _say("train.cmd remove takes nothing or \"all\"");
        }
        if (Route == "Osten") _cleared = Session;
        if (_cleared != Session && Trains.Values.Any(t => t.Formation != ProtocolConstants.GoneFormation))
        {
            await ClearDefaultStockAsync(ct);
            if (_cleared != Session) return;
        }
        await FollowOwnAddressAsync(ct);
        foreach (var (net, train) in Trains.ToArray())
        {
            if (train.Formation == ProtocolConstants.ClearFormation) continue;
            if (train.Formation == ProtocolConstants.GoneFormation)
            {
                if (Local.TryGetValue(net, out var vGone)) await TakeAsync(net, vGone, ct);
                continue;
            }
            if (Local.TryGetValue(net, out var vehicle))
            {
                if (Tickets.TryGetValue(net, out var tk) && !Base.ContainsKey(net))
                {
                    await MeasureAsync(net, new WireTrain(net, tk.Formation, tk.Ribbon, tk.Pos, tk.Direction), ct);
                    continue;
                }
                if (GameClock.MonotonicSeconds() - _seen.GetValueOrDefault(net) < CheckS) continue;
                if (await StandingAsync(vehicle, ct)) { _seen[net] = GameClock.MonotonicSeconds(); _missed[net] = 0; continue; }
                if (Tickets.ContainsKey(net)) continue;
                _missed[net] = _missed.GetValueOrDefault(net) + 1;
                if (_missed[net] < 2) continue;
                if (ClockMs != null)
                {
                    bool missing = true;
                    foreach (string uid in Members.GetValueOrDefault(net) ?? [vehicle])
                    {
                        string? reply = await _mod.AskAsync($"kinfo {uid}", "kinfo: ", ct: ct);
                        if (string.IsNullOrEmpty(reply) || !reply.Contains($"no vehicle with id {uid}", StringComparison.Ordinal))
                        { missing = false; break; }
                    }
                    if (!missing) continue;
                }
                _was[net] = vehicle;
                Local.TryRemove(net, out _);
                _retry.TryRemove(net, out _);
            }
            await PlaceAsync(net, train, ct);
        }
    }

    private void AskServer(UdpClientPeer peer)
    {
        var roomBytes = PacketCodec.PackString(Room);
        foreach (var t in Unsent.Values)
        {
            var body = roomBytes.Concat(PacketCodec.PackTrain(t)).ToArray();
            peer.SendRaw(PacketCodec.Build(PType.TrainPut, body));
        }
        peer.SendRaw(PacketCodec.Build(PType.TrainList, roomBytes));
    }

    internal void OnWorldPacket(UdpClientPeer sender, WirePacket pkt)
    {
        lock (_state)
        {
            if (!ReferenceEquals(sender, Link?.Client)) return;
            if (pkt.Type is PType.SwitchStatus or PType.SwitchPlan)
            {
                Switches.ReceiveStatus(pkt.Payload.Span, pkt.Type == PType.SwitchPlan);
                return;
            }
            if (pkt.Type == PType.Switches) { Switches.ReceiveSwitches(pkt.Payload.Span); return; }
            if (pkt.Type != PType.Trains) return;
            foreach (var tr in PacketCodec.UnpackTrains(pkt.Payload.Span))
            {
                if (!tr.IsValid()) continue;
                if (Unsent.TryGetValue(tr.Net, out var pending) && pending.Formation != tr.Formation)
                    continue;
                Trains[tr.Net] = tr;
                Unsent.TryRemove(tr.Net, out _);
            }
        }
    }

    public async Task RunAsync(CancellationToken ct, double periodSeconds = 2.0)
    {
        while (!ct.IsCancellationRequested)
        {
            // Keep add/remove requests queued while waiting for HELLO or changing seats.
            if (Link?.Client is not { } peer)
            {
                if (Switches.Ready) Switches.Show("HOLD disconnected");
                await Task.Delay(100, ct);
                continue;
            }
            AskServer(peer);
            double deadline = GameClock.MonotonicSeconds() + periodSeconds;
            while (Ready && Switches.Ids != null && deadline - GameClock.MonotonicSeconds() > 0.6)
            {
                await Task.Delay(400, ct);
                await PollSwitchesAsync(ct);
            }
            double rem = deadline - GameClock.MonotonicSeconds();
            if (rem > 0) await Task.Delay(TimeSpan.FromSeconds(rem), ct);
            if (!ReferenceEquals(peer, Link?.Client)) continue;
            try
            {
                await StepAsync(ct);
                Save();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Note("step", $"trains from the server: {ex.Message}");
            }
        }
    }

    private static uint RandomU32()
    {
        Span<byte> b = stackalloc byte[4];
        RandomNumberGenerator.Fill(b);
        uint v = BitConverter.ToUInt32(b);
        return v == 0 ? 1u : v;
    }
}
