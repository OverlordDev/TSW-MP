using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using TswMp.Protocol;
using TswMp.Server;

namespace TswMp.Client;

/// <summary>
/// Chat bridge over the active game connection, talking tab-delimited base64 lines to TSWChat.exe.
/// </summary>
public static class ChatHudBridge
{
    public static readonly Dictionary<string, string> RouteDisplayNames = new(StringComparer.Ordinal)
    {
        ["Osten"] = "Rhein-Ruhr Osten",
        ["TrainingCentre"] = "Training Centre",
    };

    private static readonly Regex TrainLabelRegex =
        new(@"(?:^|_)(BR|Class|SD)[ _-]?(\d{2,3})(?:[-.](\d))?(?:_|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string Encode(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    public static string ReadNickname(string path)
    {
        try
        {
            if (!File.Exists(path)) return "player";
            string raw = File.ReadAllText(path, Encoding.UTF8).TrimStart('\uFEFF').Trim();
            string cleaned = WireChatRoom.DisplayName(raw);
            return string.IsNullOrWhiteSpace(cleaned) ? "player" : cleaned;
        }
        catch
        {
            return "player";
        }
    }

    public static string TrainLabel(string formation)
    {
        var parts = formation.Split('|', 2);
        if (parts[0] == "spectator" || parts.Length < 2) return "";
        var m = TrainLabelRegex.Match(parts[1]);
        if (!m.Success) return "";
        string prefix = m.Groups[1].Value.ToLowerInvariant();
        string digits = m.Groups[2].Value;
        string version = m.Groups[3].Value;
        string label = prefix switch
        {
            "br" => "BR " + digits,
            "class" => "Class " + digits,
            _ => "SD" + digits,
        };
        if (!string.IsNullOrEmpty(version))
            label += (prefix == "sd" ? "-" : ".") + version;
        return label;
    }

    public static async Task RunAsync(WorldSync world, string name, Action<string> say,
        string hudExePath, CancellationToken ct)
    {
        if (!File.Exists(hudExePath))
        {
            say($"chat overlay unavailable: {hudExePath} not found");
            return;
        }

        Process? proc = null;
        try
        {
            proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = hudExePath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                },
            };
            proc.Start();

            object writeLock = new();
            void WriteLine(params object[] parts)
            {
                string line = string.Join('\t', parts.Select(p => Convert.ToString(p, CultureInfo.InvariantCulture))) + "\n";
                byte[] bytes = Encoding.ASCII.GetBytes(line);
                lock (writeLock)
                {
                    proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                    proc.StandardInput.BaseStream.Flush();
                }
            }

            var conversation = new ChatConversation(world, WriteLine, name);

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var readTask = Task.Run(async () =>
            {
                while (!linkedCts.IsCancellationRequested)
                {
                    string? raw = await proc.StandardOutput.ReadLineAsync(linkedCts.Token);
                    if (raw == null) break;
                    if (raw.StartsWith("send\t", StringComparison.Ordinal))
                    {
                        try
                        {
                            byte[] decoded = Convert.FromBase64String(raw[5..].Trim());
                            string text = Encoding.UTF8.GetString(decoded);
                            conversation.Submit(text);
                        }
                        catch (FormatException)
                        {
                            conversation.Notice("Could not read chat input", "warn");
                        }
                    }
                    else if (raw.StartsWith("hud ", StringComparison.Ordinal))
                    {
                        string msg = raw[4..Math.Min(raw.Length, 120)].Trim();
                        say("chat: " + msg);
                    }
                }
            }, linkedCts.Token);

            var pumpTask = conversation.RunAsync(linkedCts.Token);
            var completed = await Task.WhenAny(readTask, pumpTask);
            linkedCts.Cancel();
            try { await completed; } catch (OperationCanceledException) { }
            try { await Task.WhenAll(readTask, pumpTask); } catch (OperationCanceledException) { }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            say($"chat overlay unavailable: {ex.Message}");
        }
        finally
        {
            if (proc != null)
            {
                try { proc.StandardInput.Close(); } catch { }
                try
                {
                    using var exitCts = new CancellationTokenSource(1500);
                    await proc.WaitForExitAsync(exitCts.Token);
                }
                catch
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                }
                proc.Dispose();
            }
        }
    }
}

/// <summary>Chat state machine surviving cab changes while preventing cross-login draft submission.</summary>
public sealed class ChatConversation
{
    private readonly WorldSync _world;
    private readonly Action<object[]> _write;
    private readonly Channel<(UdpClientPeer Peer, string Text)> _queue =
        Channel.CreateBounded<(UdpClientPeer, string)>(new BoundedChannelOptions(5) { FullMode = BoundedChannelFullMode.Wait });

    private (int Online, int Capacity, uint Pid)? _state;
    private Dictionary<Guid, byte>? _lastSwitches;
    private volatile UdpClientPeer? _onlineClient;

    public string Name { get; }

    public ChatConversation(WorldSync world, Action<object[]> write, string name)
    {
        _world = world;
        _write = write;
        Name = WireChatRoom.DisplayName(name);
    }

    private UdpClientPeer? CurrentPeer() => _world.Link?.Client;

    public void Notice(string msg, string style = "info") =>
        _write(["N", style, ChatHudBridge.Encode(msg)]);

    public void Status(int online = 0, int capacity = 0, uint pid = 0)
    {
        var next = (online, capacity, pid);
        if (_state == next) return;
        _state = next;
        string route = ChatHudBridge.RouteDisplayNames.GetValueOrDefault(_world.Route, _world.Route);
        _write(["S", online, capacity, pid, ChatHudBridge.Encode(route), ChatHudBridge.Encode(Name)]);
    }

    public void CheckSwitchNotices()
    {
        var sync = _world.Switches;
        if (!sync.Ready || !(sync.Display ?? "").StartsWith("READY ", StringComparison.Ordinal))
            return;
        var current = sync.Server.ToDictionary(kv => kv.Key, kv => kv.Value.Position);
        if (_lastSwitches != null &&
            _lastSwitches.Count == current.Count &&
            _lastSwitches.All(kv => current.TryGetValue(kv.Key, out byte p) && p == kv.Value))
            return;

        var previous = _lastSwitches;
        _lastSwitches = current;
        if (previous == null) return;

        var updates = current.Where(kv => !previous.TryGetValue(kv.Key, out byte old) || old != kv.Value).ToList();
        if (updates.Count == 1)
        {
            var (guid, position) = updates[0];
            Notice($"Switch #{GuidWire.ToHexUpper(guid)[..6]} \u2192 {position} ({sync.Display})");
        }
        else if (updates.Count > 1)
        {
            Notice($"{updates.Count} switches changed ({sync.Display})");
        }
    }

    public void Submit(string raw)
    {
        string text;
        try
        {
            text = WireChatRoom.CleanText(raw);
        }
        catch (FormatException)
        {
            Notice("Use one line of up to 180 characters", "warn");
            return;
        }
        if (text is "/r" or "/me")
        {
            Notice("Type a message after " + text, "warn");
            return;
        }
        var peer = CurrentPeer();
        if (peer == null || !ReferenceEquals(peer, _onlineClient))
        {
            Notice("Chat disconnected. Message not sent.", "warn");
            return;
        }
        if (!_queue.Writer.TryWrite((peer, text)))
            Notice("Chat queue full. Try again.", "warn");
    }

    public void Display(UdpClientPeer peer, ChatPagePacket page)
    {
        Status(page.Online, page.Capacity, peer.Pid);
        if (page.Kind == ChatEventKind.Text)
        {
            if (page.Sender == WireChatRoom.SystemSenderId)
            {
                bool warn = page.Text.StartsWith("[SPAD]", StringComparison.Ordinal) ||
                    page.Text.StartsWith("Не удалось", StringComparison.Ordinal) ||
                    page.Text.StartsWith("Неизвестная", StringComparison.Ordinal) ||
                    page.Text.StartsWith("Недостаточно", StringComparison.Ordinal) ||
                    page.Text.StartsWith("Неверный", StringComparison.Ordinal);
                Notice(page.Text, warn ? "warn" : "info");
            }
            else
            {
                string nameEnc = ChatHudBridge.Encode(page.Name);
                if (page.Text.StartsWith("/me ", StringComparison.Ordinal))
                {
                    _write(["A", page.Sender, nameEnc, ChatHudBridge.Encode(page.Text[4..].TrimStart())]);
                }
                else if (page.Text.StartsWith("/r ", StringComparison.Ordinal))
                {
                    string formation = "";
                    if (page.Sender == peer.Pid)
                        formation = _world.Link?.Hello.Formation ?? "";
                    else
                        lock (peer.SyncRoot)
                            if (peer.Roster.TryGetValue(page.Sender, out var rInfo)) formation = rInfo.Formation;
                    _write(["R", page.Sender, nameEnc, ChatHudBridge.Encode(page.Text[3..].TrimStart()),
                        ChatHudBridge.Encode(ChatHudBridge.TrainLabel(formation))]);
                }
                else
                {
                    _write(["M", page.Sender, nameEnc, ChatHudBridge.Encode(page.Text)]);
                }
            }
        }
        else if (page.Kind != ChatEventKind.None && page.Sender != peer.Pid)
        {
            _write(["J", page.Sender, ChatHudBridge.Encode(page.Name), page.Kind == ChatEventKind.Join ? 1 : 0]);
        }
        CheckSwitchNotices();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        UdpClientPeer? peer = null;
        (uint Number, string Text)? pending = null;
        ulong last = 0;
        uint number = 0;
        int failed = 0;

        while (!ct.IsCancellationRequested)
        {
            var current = CurrentPeer();
            if (!ReferenceEquals(peer, current))
            {
                bool hadQueued = pending != null || _queue.Reader.Count > 0;
                if (hadQueued) Notice("Connection changed. Check whether your message arrived.", "warn");
                while (_queue.Reader.TryRead(out _)) { }
                peer = current;
                pending = null;
                last = 0;
                number = 0;
                failed = 0;
                _onlineClient = null;
            }
            if (peer == null)
            {
                Status();
                await Task.Delay(300, ct);
                continue;
            }
            if (pending == null && _queue.Reader.TryRead(out var item))
            {
                if (ReferenceEquals(item.Peer, peer))
                {
                    number++;
                    pending = (number, item.Text);
                }
            }

            ChatPagePacket page;
            try
            {
                page = pending != null
                    ? await peer.ChatSyncAsync(last, pending.Value.Number, pending.Value.Text, ct: ct)
                    : await peer.ChatSyncAsync(last, ct: ct);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException && !ct.IsCancellationRequested)
            {
                failed++;
                if (failed >= 4)
                {
                    _onlineClient = null;
                    Status();
                    if (pending != null)
                    {
                        Notice("Delivery not confirmed", "warn");
                        pending = null;
                    }
                    if (failed == 4) Notice("Chat server is not responding", "warn");
                    await Task.Delay(1000, ct);
                }
                continue;
            }

            if (!ReferenceEquals(peer, CurrentPeer())) continue;
            failed = 0;
            _onlineClient = peer;
            if (last != 0 && page.EventId > last + 1)
                Notice("Some earlier messages are unavailable", "warn");
            if (page.Limited)
                Notice("Slow down. Message not sent.", "warn");
            last = page.EventId;
            pending = null;
            Display(peer, page);
            await Task.Delay(page.Kind != ChatEventKind.None ? 40 : 320, ct);
        }
    }
}
