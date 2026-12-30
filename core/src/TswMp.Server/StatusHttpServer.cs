using System.Net;
using System.Text;
using System.Text.Json;

namespace TswMp.Server;

/// <summary>Publish one complete tick without reading live dictionaries from the HTTP thread.</summary>
public sealed class StatusCache
{
    private sealed record Snapshot(object All, Dictionary<string, object> ByRoom);
    private volatile Snapshot _current = new(Array.Empty<object>(), new(StringComparer.Ordinal));

    public void Publish(UdpServerHost host)
    {
        var (all, byRoom) = host.BuildStatusCache();
        _current = new Snapshot(all, byRoom);
    }

    public object Read(string? room)
    {
        var snapshot = _current;
        if (room == null) return snapshot.All;
        return snapshot.ByRoom.TryGetValue(room, out var one) ? new[] { one } : Array.Empty<object>();
    }
}

/// <summary>Optional read-only JSON status endpoint for future web map / dispatcher UI.</summary>
public sealed class StatusHttpServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Func<string?, object> _snapshot;
    private readonly Action<string> _log;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public StatusHttpServer(string host, int port, Func<string?, object> snapshot, Action<string> log)
    {
        _snapshot = snapshot;
        _log = log;
        _listener.Prefixes.Add($"http://{host}:{port}/");
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _listener.Start();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync().WaitAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (HttpListenerException) { break; }
            catch (Exception ex)
            {
                _log($"HTTP status error: {ex.Message}");
                continue;
            }

            try
            {
                string path = ctx.Request.Url?.AbsolutePath ?? "/";
                int code = 200;
                string body;
                if (ctx.Request.HttpMethod != "GET")
                {
                    code = 405;
                    body = "{\"error\":\"method not allowed\"}";
                }
                else if (path == "/api/health")
                {
                    body = "{\"ok\":true,\"server\":\"TswMp.Server\"}";
                }
                else if (path == "/api/rooms")
                {
                    body = JsonSerializer.Serialize(_snapshot(null), JsonOptions);
                }
                else if (path.StartsWith("/api/rooms/", StringComparison.Ordinal))
                {
                    string room = Uri.UnescapeDataString(path["/api/rooms/".Length..]);
                    body = JsonSerializer.Serialize(_snapshot(room), JsonOptions);
                }
                else
                {
                    code = 404;
                    body = "{\"error\":\"not found\"}";
                }

                byte[] bytes = Encoding.UTF8.GetBytes(body);
                ctx.Response.StatusCode = code;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes, ct);
                ctx.Response.Close();
            }
            catch { try { ctx.Response.Abort(); } catch { } }
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
        _cts?.Dispose();
    }
}
