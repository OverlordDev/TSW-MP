using System.Security.Cryptography;
using System.Text.RegularExpressions;
using TswMp.Api;
using TswMp.Protocol;

namespace TswMp.Client;

/// <summary>Room junction sync.</summary>
public sealed class SwitchSync
{
    private static readonly Regex JStatesRegex = new(@"\A[0-3x]+\z", RegexOptions.Compiled);

    private readonly string _room;
    private readonly IModMailbox _mod;
    private readonly Action<string> _say;
    private readonly object _rxLock = new();

    private ulong _challenge;
    private readonly object _statusLock = new();
    private double _until;
    private CancellationTokenSource? _staleCts;
    private (byte[] Layout, Dictionary<Guid, byte> States)? _confirmed;
    private readonly Dictionary<Guid, byte> _seen = [];
    private readonly Dictionary<Guid, (byte Pos, uint Rev)> _pending = [];
    private readonly Dictionary<Guid, byte> _applying = [];
    private readonly HashSet<Guid> _blocked = [];

    private ulong? _query;
    private Dictionary<ushort, Dictionary<Guid, WireSwitchEntry>> _parts = [];
    private ushort? _totalParts;
    private (ulong Challenge, WireSwitchStatus Status, Dictionary<Guid, byte> Plan)? _verdict;
    private TaskCompletionSource<bool>? _arrived;

    private double _retryIdsAt;
    private bool _joining = true;
    private bool _compare;
    private bool _quiet;
    private Dictionary<Guid, byte> _plan = [];
    private string? _lastRefusal;

    public ulong Node { get; set; }
    private volatile List<Guid>? _ids;
    public List<Guid>? Ids => _ids;
    public Dictionary<Guid, WireSwitchEntry> Server { get; private set; } = [];
    private volatile string? _display;
    public string? Display => _display;

    public bool Ready { get { lock (_statusLock) return GameClock.MonotonicSeconds() < _until; } }

    public (byte[] Layout, Dictionary<Guid, byte> States)? ConfirmedLayout
    {
        get
        {
            // The embedded server only reads the last complete immutable sample.
            lock (_statusLock) return Ready && Ids != null ? _confirmed : null;
        }
    }

    public SwitchSync(string room, IModMailbox mod, Action<string> say, ulong? node = null)
    {
        _room = room;
        _mod = mod;
        _say = say;
        Node = node is > 0 ? node.Value : SwitchBoard.NextChallenge();
    }

    public void ReceiveSwitches(ReadOnlySpan<byte> payload)
    {
        var (query, index, total, rows) = ClientCodec.UnpackSwitchesPart(payload);
        lock (_rxLock)
        {
            if (_query != query || _arrived == null || _arrived.Task.IsCompleted) return;
            if (_totalParts.HasValue && _totalParts.Value != total) return;
            _totalParts = total;
            _parts[index] = rows;
            if (_parts.Count == total && _verdict != null)
                _arrived.TrySetResult(true);
        }
    }

    public void ReceiveStatus(ReadOnlySpan<byte> payload, bool alignment)
    {
        ulong query, challenge;
        WireSwitchStatus status;
        Dictionary<Guid, byte> plan;
        if (alignment)
        {
            (query, challenge, status, plan) = ClientCodec.UnpackSwitchPlan(payload);
        }
        else
        {
            (query, challenge, status) = PacketCodec.UnpackSwitchStatusBody(payload);
            plan = [];
        }
        lock (_rxLock)
        {
            if (_query != query || _verdict != null) return;
            _verdict = (challenge, status, plan);
            if (_totalParts.HasValue && _parts.Count == _totalParts.Value)
                _arrived?.TrySetResult(true);
        }
    }

    public void Show(string text) => PublishStatus(text, 0, null);

    private void PublishStatus(string text, double until, (byte[] Layout, Dictionary<Guid, byte> States)? sample)
    {
        lock (_statusLock)
        {
            _confirmed = sample;
            _until = until;
            _staleCts?.Cancel();
            _staleCts?.Dispose();
            _staleCts = null;
            if (until > 0)
            {
                _staleCts = new CancellationTokenSource();
                _ = ExpireAsync(until, _staleCts.Token);
            }
            if (text != _display)
            {
                _display = text;
                _say("switches: " + text);
            }
        }
    }

    private async Task ExpireAsync(double until, CancellationToken token)
    {
        try
        {
            var delay = TimeSpan.FromSeconds(Math.Max(0.001, until - GameClock.MonotonicSeconds()));
            await Task.Delay(delay, token);
            lock (_statusLock)
                if (!token.IsCancellationRequested) Show("HOLD STALE");
        }
        catch (OperationCanceledException) { }
    }

    private (SwitchGateReason Result, byte[] Proof, byte[] Layout, byte[] Issue) BuildProof(Dictionary<Guid, byte>? stable)
    {
        static (SwitchGateReason, byte[], byte[], byte[]) Problem(SwitchGateReason r, Guid? g = null) =>
            (r, ProtocolConstants.EmptyDigest, ProtocolConstants.EmptyDigest,
             g.HasValue ? GuidWire.ToBigEndianBytes(g.Value) : ProtocolConstants.EmptyDigest);

        if (stable == null || Ids == null) return Problem(SwitchGateReason.Unknown);
        foreach (var (guid, entry) in Server)
        {
            if (!stable.TryGetValue(guid, out byte actual)) return Problem(SwitchGateReason.Unknown, guid);
            if (actual != entry.Position)
                return Problem(_blocked.Contains(guid) ? SwitchGateReason.Blocked : SwitchGateReason.Wait, guid);
        }
        if (stable.Count != Ids.Count)
            return Problem(SwitchGateReason.Unknown, Ids.First(g => !stable.ContainsKey(g)));
        if (_pending.Count > 0 || _challenge == 0)
            return Problem(SwitchGateReason.Wait);

        var actualOverrides = Server.ToDictionary(kv => kv.Key, kv => new WireSwitchEntry(stable[kv.Key], kv.Value.Revision));
        var layoutRows = stable.ToDictionary(kv => kv.Key, kv => new WireSwitchEntry(kv.Value, 0));
        return (SwitchGateReason.Applied, PacketCodec.SwitchDigest(actualOverrides), PacketCodec.SwitchDigest(layoutRows), ProtocolConstants.EmptyDigest);
    }

    private async Task<bool> ExchangeAsync(UdpClientPeer peer, Dictionary<Guid, byte>? stable, bool stopped, CancellationToken ct)
    {
        var batch = new Dictionary<Guid, WireSwitchEntry>();
        if (stable != null)
        {
            foreach (var (g, pair) in _pending)
            {
                if (stable.TryGetValue(g, out byte cur) && cur == pair.Pos)
                {
                    batch[g] = new WireSwitchEntry(pair.Pos, pair.Rev);
                    if (batch.Count >= ProtocolConstants.WatchBatch) break;
                }
            }
        }

        ulong query = SwitchBoard.NextChallenge();
        var arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_rxLock)
        {
            _parts = [];
            _totalParts = null;
            _verdict = null;
            _arrived = arrived;
            _query = query;
        }
        _plan = [];

        var (result, proof, layout, issue) = BuildProof(stable);
        ulong challenge = _challenge;
        _challenge = 0;
        if (result != SwitchGateReason.Applied && Ready)
            Show("HOLD " + result.ToString().ToUpperInvariant());

        bool comparing = stopped && result == SwitchGateReason.Applied && Ids != null && stable != null;
        byte[] request = comparing
            ? ClientCodec.PackSwitchCompare(_room, Node, query, challenge, proof, layout, _joining,
                Ids!.Select(g => stable![g]).ToArray())
            : ClientCodec.PackSwitchWatch(_room, Node, query, challenge, result, proof, layout, issue, batch);

        double sent = GameClock.MonotonicSeconds();
        try
        {
            ct.ThrowIfCancellationRequested();
            peer.SendRaw(request);
            using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tCts.CancelAfter(450);
            await arrived.Task.WaitAsync(tCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Show("HOLD missing or incomplete server reply");
            return false;
        }
        finally
        {
            lock (_rxLock) _query = null;
        }

        Dictionary<Guid, WireSwitchEntry> received = [];
        int totalRows = 0;
        (ulong Challenge, WireSwitchStatus Status, Dictionary<Guid, byte> Plan) verdict;
        lock (_rxLock)
        {
            verdict = _verdict!.Value;
            foreach (var part in _parts.Values)
            {
                totalRows += part.Count;
                foreach (var (g, entry) in part) received[g] = entry;
            }
        }
        if (received.Count > ProtocolConstants.MaxSwitches || received.Count != totalRows)
        {
            Show("HOLD invalid switch snapshot");
            return false;
        }

        _challenge = verdict.Challenge;
        var status = verdict.Status;
        foreach (var g in batch.Keys) _pending.Remove(g);
        Server = received;
        _compare = _room == "coop-osten" && status.Result == SwitchGateReason.Mismatch;
        var receivedDigest = PacketCodec.SwitchDigest(received);

        if (verdict.Plan.Count > 0 && comparing && _joining && _compare &&
            receivedDigest.AsSpan().SequenceEqual(proof) &&
            GameClock.MonotonicSeconds() - sent < 0.45 &&
            verdict.Plan.All(kv => stable!.TryGetValue(kv.Key, out byte cur) && cur != kv.Value && !received.ContainsKey(kv.Key)))
        {
            _plan = verdict.Plan;
        }

        string desc = Describe(status);
        if (!status.Ready)
        {
            Show(desc);
        }
        else if (_challenge == 0 || result != SwitchGateReason.Applied ||
                 !receivedDigest.AsSpan().SequenceEqual(proof) ||
                 sent + status.LeaseMs / 1000.0 <= GameClock.MonotonicSeconds())
        {
            Show("HOLD unconfirmed switch snapshot");
        }
        else
        {
            _joining = _quiet = false;
            PublishStatus(desc, sent + status.LeaseMs / 1000.0, (layout, stable!));
        }
        return true;
    }

    private static string Describe(WireSwitchStatus s)
    {
        string text = s.Ready ? "READY" : "HOLD " + s.Result.ToString().ToUpperInvariant();
        string issue = !s.IssueBytes.AsSpan().SequenceEqual(ProtocolConstants.EmptyDigest)
            ? " switch=" + Convert.ToHexString(s.IssueBytes)
            : "";
        return $"{text} {s.Confirmed}/{s.Required}{issue}";
    }

    private async Task<string?> ReadModAsync(string verb, string args, CancellationToken ct)
    {
        string prefix = verb + ": ";
        string? line = await _mod.AskAsync($"{verb} {args}", prefix, ct: ct);
        if (string.IsNullOrEmpty(line) || line.Contains("error: ", StringComparison.Ordinal) ||
            !line.Contains(prefix, StringComparison.Ordinal))
        {
            if (line != null && line.Contains("refresh jids", StringComparison.Ordinal))
                _ids = null;
            return null;
        }
        return line[(line.IndexOf(prefix, StringComparison.Ordinal) + prefix.Length)..].Trim();
    }

    public async Task PollAsync(UdpClientPeer peer, string session, CancellationToken ct)
    {
        if (Ids == null)
        {
            if (GameClock.MonotonicSeconds() < _retryIdsAt) return;
            string? response = await ReadModAsync("jids", session, ct);
            if (string.IsNullOrEmpty(response) || response == "-")
            {
                _retryIdsAt = GameClock.MonotonicSeconds() + 5.0;
                if (_room == "coop-osten" || _challenge != 0)
                    await ExchangeAsync(peer, null, false, ct);
                return;
            }
            var parts = response.Split(',');
            var parsed = new List<Guid>(parts.Length);
            bool valid = parts.Length <= ProtocolConstants.MaxSwitches;
            for (int i = 0; valid && i < parts.Length; i++)
            {
                if (!GuidWire.TryParseHex32(parts[i], out var g)) { valid = false; break; }
                if (i > 0 && GuidWire.CompareCanonical(parsed[i - 1], g) >= 0) { valid = false; break; }
                parsed.Add(g);
            }
            if (!valid)
            {
                await ExchangeAsync(peer, null, false, ct);
                return;
            }
            _ids = parsed;
            _say($"switches: tracking {parsed.Count} junctions in {_room}");
        }

        string? token = _compare ? RandomHex16() : null;
        string? sample = await ReadModAsync("jstates", token != null ? $"{session} {token}" : session, ct);
        bool stopped = false;
        if (token != null && sample != null && (sample.EndsWith(" stopped", StringComparison.Ordinal) || sample.EndsWith(" busy", StringComparison.Ordinal)))
        {
            int sp = sample.IndexOf(' ');
            string motion = sample[(sp + 1)..];
            sample = sample[..sp];
            stopped = motion == "stopped";
            if (_joining) _quiet = true;
        }
        var ids = Ids;
        if (sample == null || ids == null || sample.Length != ids.Count || !JStatesRegex.IsMatch(sample))
        {
            if (sample != null) _ids = null;
            await ExchangeAsync(peer, null, false, ct);
            return;
        }

        var stable = new Dictionary<Guid, byte>(ids.Count);
        for (int i = 0; i < ids.Count; i++)
        {
            char ch = sample[i];
            if (ch == 'x') continue;
            byte actual = (byte)(ch - '0');
            var guid = ids[i];
            stable[guid] = actual;
            bool hadPrev = _seen.TryGetValue(guid, out byte previous);
            _seen[guid] = actual;
            if (!_quiet && hadPrev && actual != previous && !_applying.ContainsKey(guid))
            {
                uint rev = Server.TryGetValue(guid, out var srv) ? srv.Revision : 0;
                _pending[guid] = (actual, rev);
            }
        }

        var before = Server;
        if (!await ExchangeAsync(peer, stable, stopped, ct)) return;

        if (_plan.Count > 0 && token != null)
        {
            string args = string.Join(' ', _plan.Select(kv => $"{GuidWire.ToHexUpper(kv.Key)} {kv.Value}"));
            string? line = await _mod.AskAsync($"jalign {session} {token} {args}", "jalign: ", ct: ct);
            if (line != null && line.Contains("jalign: ", StringComparison.Ordinal) && !line.Contains("error: ", StringComparison.Ordinal))
            {
                _say($"switches: baseline requested {args}, waiting for readback");
                _lastRefusal = null;
            }
            else
            {
                string refusal = line != null ? line.Split("error: ")[^1] : "no reply";
                if (refusal != _lastRefusal)
                {
                    _say($"switches: baseline deferred ({refusal})");
                    _lastRefusal = refusal;
                }
            }
            return;
        }

        foreach (var guid in _applying.Keys.ToArray())
        {
            if (!Server.TryGetValue(guid, out var srv) || (stable.TryGetValue(guid, out byte cur) && cur == srv.Position))
            {
                _applying.Remove(guid);
                _blocked.Remove(guid);
            }
        }
        foreach (var (guid, entry) in Server)
        {
            if (!stable.ContainsKey(guid) && before.TryGetValue(guid, out var prevSrv) && prevSrv == entry)
                continue;
            if (!_pending.ContainsKey(guid) && (!stable.TryGetValue(guid, out byte cur) || cur != entry.Position))
                _applying[guid] = entry.Position;
        }

        int attempts = 0;
        foreach (var (guid, wanted) in _applying.ToArray())
        {
            if (!stable.ContainsKey(guid)) continue;
            _applying.Remove(guid);
            _applying[guid] = wanted;
            string? line = await _mod.AskAsync($"jset {session} {GuidWire.ToHexUpper(guid)} {wanted}", "jset: ", ct: ct);
            if (string.IsNullOrEmpty(line) || line.Contains("error: ", StringComparison.Ordinal) ||
                !line.Contains("jset: ", StringComparison.Ordinal))
            {
                if (_blocked.Add(guid))
                    _say($"switch {GuidWire.ToHexUpper(guid)} -> {wanted} deferred, will retry ({line ?? "no reply"})");
            }
            else
            {
                _blocked.Remove(guid);
            }
            if (++attempts >= 3 || string.IsNullOrEmpty(line)) break;
        }
    }

    private static string RandomHex16()
    {
        Span<byte> b = stackalloc byte[8];
        RandomNumberGenerator.Fill(b);
        return Convert.ToHexString(b);
    }
}
