using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace TswMp.Client;

public interface IGameTelemetryApi
{
    bool HasApiKey();
    Task<((double Lat, double Lon)? Pos, double? Velocity, double PositionAtSeconds)> ReadAsync(string vehicle, CancellationToken ct = default);
    Task<(double Lat, double Lon)?> PositionAsync(string vehicle, CancellationToken ct = default);
    Task<double?> VelocityAsync(string vehicle, CancellationToken ct = default);
}

/// <summary>Local TSW7 HTTP Comm API client (127.0.0.1:31270).</summary>
public sealed class GameHttpApi : IGameTelemetryApi, IDisposable
{
    private readonly int _port;
    private readonly HttpClient _http;
    private string? _key;

    public GameHttpApi(int? port = null, string? apiKey = null)
    {
        _port = port ?? (int.TryParse(Environment.GetEnvironmentVariable("TSWMP_API_PORT"), out int envPort) ? envPort : 31270);
        _key = apiKey ?? Environment.GetEnvironmentVariable("TSWMP_API_KEY");
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
    }

    public static string FindKeyPath()
    {
        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrEmpty(docs))
            docs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents");
        return Path.Combine(docs, "My Games", "TrainSimWorld7", "Saved", "Config", "CommAPIKey.txt");
    }

    public string GetKey()
    {
        if (string.IsNullOrEmpty(_key))
            _key = File.ReadAllText(FindKeyPath(), Encoding.UTF8).TrimStart('\uFEFF').Trim();
        return _key;
    }

    public bool HasApiKey()
    {
        try { return !string.IsNullOrEmpty(GetKey()); }
        catch { return false; }
    }

    public async Task<JsonDocument?> CallAsync(HttpMethod method, string path, int tries = 4, CancellationToken ct = default)
    {
        string key = GetKey();
        string url = $"http://127.0.0.1:{_port}/{path}";
        for (int attempt = 0; attempt < tries; attempt++)
        {
            using var req = new HttpRequestMessage(method, url);
            req.Headers.TryAddWithoutValidation("DTGCommKey", key);
            try
            {
                using var resp = await _http.SendAsync(req, ct);
                if ((int)resp.StatusCode == 200)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                    return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                }
                return null;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException && !ct.IsCancellationRequested)
            {
                if (attempt + 1 < tries) await Task.Delay(50, ct);
            }
        }
        return null;
    }

    public async Task<(double Lat, double Lon)?> PositionAsync(string vehicle, CancellationToken ct = default)
    {
        using var doc = await CallAsync(HttpMethod.Get, $"get/Timetable/{vehicle}.LatLon", tries: 2, ct);
        if (doc == null || !doc.RootElement.TryGetProperty("Values", out var vals)) return null;
        if (vals.TryGetProperty("Lat", out var lat) && vals.TryGetProperty("Lon", out var lon))
            return (lat.GetDouble(), lon.GetDouble());
        return null;
    }

    public async Task<double?> VelocityAsync(string vehicle, CancellationToken ct = default)
    {
        using var doc = await CallAsync(HttpMethod.Get,
            $"get/Timetable/{vehicle}/RailVehiclePhysicsComponent0.Function.GetForwardsVelocity", tries: 4, ct);
        if (doc == null || !doc.RootElement.TryGetProperty("Values", out var vals)) return null;
        if (vals.TryGetProperty("ReturnValue", out var rv) && rv.ValueKind == JsonValueKind.Number)
            return rv.GetDouble();
        return null;
    }

    public async Task<((double Lat, double Lon)? Pos, double? Velocity, double PositionAtSeconds)> ReadAsync(string vehicle, CancellationToken ct = default)
    {
        async Task<((double Lat, double Lon)?, double)> TimedPos()
        {
            var pos = await PositionAsync(vehicle, ct);
            return (pos, GameClock.MonotonicSeconds());
        }

        var posTask = TimedPos();
        var velTask = VelocityAsync(vehicle, ct);
        await Task.WhenAll(posTask, velTask);
        var (pos, at) = posTask.Result;
        return (pos, velTask.Result, at);
    }

    public async Task<bool> SetLeverAsync(string vehicle, string lever, double value, CancellationToken ct = default)
    {
        string v = value.ToString(CultureInfo.InvariantCulture);
        using var doc = await CallAsync(HttpMethod.Patch,
            $"set/Timetable/{Uri.EscapeDataString(vehicle)}/{Uri.EscapeDataString(lever)}.InputValue?Value={v}", tries: 4, ct);
        return doc != null && doc.RootElement.TryGetProperty("Result", out var r) && r.GetString() == "Success";
    }

    public void Dispose() => _http.Dispose();
}
