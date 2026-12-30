using System.Text;
using System.Text.Json;
using TswMp.Api;
using TswMp.Core;
using TswMp.Protocol;

namespace TswMp.Server;

/// <summary>JSON persistence of the trains and switches kept between restarts.</summary>
public sealed class TrainSwitchStore
{
    public string? TrainsPath { get; }
    public string? SwitchesPath { get; }

    public TrainSwitchStore(string? trainsPath)
    {
        TrainsPath = trainsPath;
        if (!string.IsNullOrWhiteSpace(trainsPath))
        {
            string dir = Path.GetDirectoryName(trainsPath) ?? ".";
            string stem = Path.GetFileNameWithoutExtension(trainsPath);
            string prefix = stem.EndsWith("trains", StringComparison.Ordinal)
                ? stem[..^"trains".Length]
                : stem + "-";
            SwitchesPath = Path.Combine(dir, prefix + "switches.json");
        }
    }

    public Dictionary<string, Dictionary<uint, WireTrain>> LoadTrains(Action<string>? warn = null)
    {
        var result = new Dictionary<string, Dictionary<uint, WireTrain>>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(TrainsPath) || !File.Exists(TrainsPath)) return result;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(TrainsPath, Encoding.UTF8));
            foreach (var roomProp in doc.RootElement.EnumerateObject())
            {
                var roomTrains = new Dictionary<uint, WireTrain>();
                foreach (var row in roomProp.Value.EnumerateArray())
                {
                    if (row.GetArrayLength() != 5) continue;
                    uint net = row[0].GetUInt32();
                    string form = row[1].GetString() ?? "";
                    string ribHex = row[2].GetString() ?? "";
                    double pos = row[3].GetDouble();
                    byte dir = (byte)row[4].GetInt32();
                    if (!GuidWire.TryParseHex32(ribHex, out var ribbon)) continue;
                    var train = new WireTrain(net, form, ribbon, pos, dir);
                    if (train.IsValid()) roomTrains[net] = train;
                }
                if (roomTrains.Count > 0) result[roomProp.Name] = roomTrains;
            }
        }
        catch (Exception ex)
        {
            warn?.Invoke($"cannot read {TrainsPath}, starting with no trains: {ex.Message}");
        }
        return result;
    }

    public void SaveTrains(IReadOnlyDictionary<string, Dictionary<uint, WireTrain>> trains, Action<string>? warn = null)
    {
        if (string.IsNullOrWhiteSpace(TrainsPath)) return;
        try
        {
            var payload = new Dictionary<string, List<object[]>>(StringComparer.Ordinal);
            foreach (var (room, map) in trains)
            {
                var list = new List<object[]>(map.Count);
                foreach (var t in map.Values)
                    list.Add([t.Net, t.Formation, GuidWire.ToHexUpper(t.Ribbon), t.Pos, t.Direction]);
                payload[room] = list;
            }
            AtomicWrite(TrainsPath, JsonSerializer.Serialize(payload));
        }
        catch (Exception ex)
        {
            warn?.Invoke($"cannot save {TrainsPath}: {ex.Message}");
        }
    }

    public Dictionary<string, Dictionary<Guid, WireSwitchEntry>> LoadSwitches(Action<string>? warn = null)
    {
        var result = new Dictionary<string, Dictionary<Guid, WireSwitchEntry>>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(SwitchesPath) || !File.Exists(SwitchesPath)) return result;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(SwitchesPath, Encoding.UTF8));
            foreach (var roomProp in doc.RootElement.EnumerateObject())
            {
                if (string.IsNullOrEmpty(roomProp.Name) || roomProp.Value.ValueKind != JsonValueKind.Object) continue;
                var rows = new Dictionary<Guid, WireSwitchEntry>();
                foreach (var kv in roomProp.Value.EnumerateObject())
                {
                    if (rows.Count >= ProtocolConstants.MaxSwitches) break;
                    if (!GuidWire.TryParseHex32(kv.Name, out var guid)) continue;
                    if (kv.Value.ValueKind != JsonValueKind.Array || kv.Value.GetArrayLength() != 2) continue;
                    int pos = kv.Value[0].GetInt32();
                    long rev = kv.Value[1].GetInt64();
                    if (pos is >= 0 and <= 3 && rev is > 0 and <= uint.MaxValue)
                        rows[guid] = new WireSwitchEntry((byte)pos, (uint)rev);
                }
                if (rows.Count > 0) result[roomProp.Name] = rows;
            }
        }
        catch (Exception ex)
        {
            warn?.Invoke($"cannot read {SwitchesPath}: {ex.Message}");
        }
        return result;
    }

    public void SaveSwitches(IReadOnlyDictionary<string, Dictionary<Guid, WireSwitchEntry>> switches, Action<string>? warn = null)
    {
        if (string.IsNullOrWhiteSpace(SwitchesPath)) return;
        try
        {
            var payload = new Dictionary<string, Dictionary<string, uint[]>>(StringComparer.Ordinal);
            foreach (var (room, map) in switches)
            {
                var roomMap = new Dictionary<string, uint[]>(map.Count, StringComparer.Ordinal);
                foreach (var (guid, entry) in map)
                    roomMap[GuidWire.ToHexUpper(guid)] = [entry.Position, entry.Revision];
                payload[room] = roomMap;
            }
            AtomicWrite(SwitchesPath, JsonSerializer.Serialize(payload));
        }
        catch (Exception ex)
        {
            warn?.Invoke($"cannot save {SwitchesPath}: {ex.Message}");
        }
    }

    internal static void AtomicWrite(string path, string content)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string temp = path + ".tmp";
        File.WriteAllText(temp, content, Encoding.UTF8);
        File.Move(temp, path, overwrite: true);
    }
}

public sealed class FileModuleStorageFactory(string rootDirectory) : IModuleStorageFactory
{
    private readonly Dictionary<(string Room, string Module), FileModuleStorage> _open = [];

    public IModuleStorage Open(string roomName, string moduleName)
    {
        var key = (roomName, moduleName);
        if (!_open.TryGetValue(key, out var store))
        {
            string safeRoom = SanitizeFileName(roomName);
            string safeMod = SanitizeFileName(moduleName);
            string path = Path.Combine(rootDirectory, safeRoom, safeMod + ".json");
            _open[key] = store = new FileModuleStorage(path);
        }
        return store;
    }

    private static string SanitizeFileName(string value) =>
        new(value.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray());
}

internal sealed class FileModuleStorage : IModuleStorage
{
    private readonly string _path;
    private readonly Dictionary<string, string> _data = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> Keys => _data.Keys;

    public FileModuleStorage(string path)
    {
        _path = path;
        if (!File.Exists(path)) return;
        try
        {
            var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path, Encoding.UTF8));
            if (loaded != null)
                foreach (var (k, v) in loaded) _data[k] = v;
        }
        catch { /* start clean on corrupt store */ }
    }

    public string? Get(string key)
    {
        InMemoryModuleStorage.ValidateKey(key);
        return _data.GetValueOrDefault(key);
    }

    public void Set(string key, string value)
    {
        InMemoryModuleStorage.ValidateKey(key);
        ArgumentNullException.ThrowIfNull(value);
        if (Encoding.UTF8.GetByteCount(value) > InMemoryModuleStorage.MaxValueBytes)
            throw new ArgumentException($"Storage value exceeds {InMemoryModuleStorage.MaxValueBytes} bytes.", nameof(value));
        if (!_data.ContainsKey(key) && _data.Count >= InMemoryModuleStorage.MaxKeys)
            throw new InvalidOperationException($"Module storage limit ({InMemoryModuleStorage.MaxKeys} keys) reached.");
        _data[key] = value;
        Save();
    }

    public bool Remove(string key)
    {
        InMemoryModuleStorage.ValidateKey(key);
        if (!_data.Remove(key)) return false;
        Save();
        return true;
    }

    private void Save() => TrainSwitchStore.AtomicWrite(_path, JsonSerializer.Serialize(_data));
}
