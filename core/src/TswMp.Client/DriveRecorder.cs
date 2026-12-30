using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace TswMp.Client;

/// <summary>Opt-in JSONL drive recorder.</summary>
public sealed class DriveRecorder : IDisposable
{
    private readonly object _gate = new();
    private StreamWriter? _writer;

    public string? ActivePath { get; private set; }

    public string? Start(string folder, Action<string> say, string role, string name, string route, string room, long probeLogSize)
    {
        lock (_gate)
        {
            Stop();
            try
            {
                Directory.CreateDirectory(folder);
                string file = Path.Combine(folder, $"drive-{DateTime.Now:yyyyMMdd-HHmmss}-{role}.jsonl");
                _writer = new StreamWriter(new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read),
                    new UTF8Encoding(false)) { AutoFlush = true };
                ActivePath = file;
                var head = new Dictionary<string, object?>
                {
                    ["format"] = 1,
                    ["wall"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                    ["local"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    ["role"] = role,
                    ["name"] = name,
                    ["route"] = route,
                    ["room"] = room,
                    ["probe_log"] = probeLogSize,
                    ["client"] = "TswMp.Client-csharp",
                };
                Note("head", [head]);
                return file;
            }
            catch (Exception ex)
            {
                Stop();
                say($"drive recording is off: {ex.Message}");
                return null;
            }
        }
    }

    public void Note(string kind, object?[] values, double? atMs = null)
    {
        lock (_gate)
        {
            if (_writer == null) return;
            try
            {
                var row = new object?[2 + values.Length];
                row[0] = kind;
                row[1] = Math.Round(atMs ?? GameClock.NowMs(), 2);
                Array.Copy(values, 0, row, 2, values.Length);
                _writer.WriteLine(JsonSerializer.Serialize(row));
            }
            catch
            {
                Stop();
            }
        }
    }

    public static byte[] BuildPingPayload()
    {
        var buf = new byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(buf, GameClock.NowMs());
        return buf;
    }

    public void RecordPong(ReadOnlySpan<byte> payload, double arrivedMs)
    {
        if (payload.Length != 8) return;
        double sent = BinaryPrimitives.ReadDoubleLittleEndian(payload);
        double rtt = arrivedMs - sent;
        if (double.IsFinite(rtt) && rtt is >= 0 and < 60000)
            Note("rtt", [Math.Round(rtt, 3)], arrivedMs);
    }

    public void Stop()
    {
        lock (_gate)
        {
            try { _writer?.Dispose(); } catch { }
            _writer = null;
            ActivePath = null;
        }
    }

    public void Dispose() => Stop();
}
