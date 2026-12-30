using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using TswMp.Api;
using TswMp.Protocol;

namespace TswMp.Client;

/// <summary>Async UDP v2 client.</summary>
public sealed class UdpClientPeer : IDisposable
{
    public sealed record EquipmentFrame<T>(double ReceivedAt, uint Seq, uint Net, T Values);

    private readonly UdpClient _udp;
    private readonly IPEndPoint _server;
    private readonly DriveRecorder? _recorder;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _rxLoop;
    private readonly object _stateLock = new();
    private readonly object _sendLock = new();
    internal event Action<UdpClientPeer, WirePacket>? WorldPacket;

    private readonly TaskCompletionSource<(byte TickHz, byte PlayerCount)> _welcomeTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<uint, Queue<double>> _clockOffsets = [];
    private readonly Dictionary<uint, uint> _seenSeq = [];
    private readonly Queue<(double AtSeconds, double DistanceM)> _samples = new();
    private readonly ConcurrentDictionary<(ulong Query, uint Net), TaskCompletionSource<LiveTrainPacket>> _liveQueries = new();

    private (ulong Query, TaskCompletionSource<(WireSwitchStatus Status, ulong Permit)> Tcs)? _gateQuery;
    private (ulong Query, ulong Cursor, uint Number, TaskCompletionSource<ChatPagePacket> Tcs)? _chatQuery;
    private uint _rosterHigh;
    private HashSet<uint> _rosterActive = [];
    private uint _signalQuery;
    private double _signalSent;
    private uint _pendingDirectiveRev;
    private byte _pendingDirectiveTotal;
    private Dictionary<byte, SignalDirectiveEntry[]> _pendingDirectiveParts = [];

    public uint Pid { get; private set; }
    public uint Token { get; private set; }
    public uint Seq { get; private set; }
    public ulong SwitchPermit { get; private set; }
    public double HeardAt { get; private set; } = GameClock.MonotonicSeconds();
    public double StartedAt { get; } = GameClock.MonotonicSeconds();

    public Dictionary<uint, TrainStatePacket> Others { get; } = [];
    public Dictionary<uint, (string Name, string Formation)> Roster { get; } = [];
    public Dictionary<uint, double> Changed { get; } = [];
    public Dictionary<uint, double> Stamps { get; } = [];
    public List<(ErrCode Code, string Message)> Errors { get; } = [];

    public Dictionary<uint, (uint Request, double SampleAt, Dictionary<SignalId, WireSignal> Rows)> SignalViews { get; } = [];
    public Dictionary<SignalId, ServerSignalAspect> ServerSignals { get; } = [];
    public uint ServerSignalsRevision { get; private set; }
    public Dictionary<uint, EquipmentFrame<ushort[]>> Cabs { get; } = [];
    public Dictionary<uint, (uint Revision, uint Taken, ushort[] Values)> Loose { get; } = [];
    public Dictionary<uint, (double ReceivedAt, WirePerson Person)> People { get; } = [];
    public Dictionary<uint, EquipmentFrame<byte[]>> Passengers { get; } = [];
    public Dictionary<uint, EquipmentFrame<ushort[]>> Lights { get; } = [];
    public Dictionary<uint, EquipmentFrame<byte[]>> Destinations { get; } = [];
    public Dictionary<uint, EquipmentFrame<byte[]>> CabDoors { get; } = [];
    public Dictionary<uint, EquipmentFrame<ushort[]>> CabVisuals { get; } = [];

    public object SyncRoot => _stateLock;

    public UdpClientPeer(IPEndPoint server, DriveRecorder? recorder = null)
    {
        _server = server;
        _recorder = recorder;
        _udp = new UdpClient();
        _udp.Connect(server);
        _rxLoop = Task.Run(ReceiveLoopAsync);
    }

    public List<(double AtSeconds, double DistanceM)> SnapshotSamples()
    {
        lock (_stateLock) return [.. _samples];
    }

    public async Task<(byte TickHz, byte PlayerCount)> JoinAsync(HelloPacket hello, double timeoutSeconds = 2.0, CancellationToken ct = default)
    {
        SendRaw(PacketCodec.Build(PType.Hello, PacketCodec.PackHello(hello)));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            return await _welcomeTcs.Task.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Join timed out.");
        }
    }

    public void SendState(TrainStatePacket st, double? atSeconds = null)
    {
        uint nextSeq;
        lock (_stateLock)
        {
            Seq = unchecked(Seq + 1);
            nextSeq = Seq;
            if (atSeconds.HasValue)
            {
                if (_samples.Count >= 32) _samples.Dequeue();
                _samples.Enqueue((atSeconds.Value, st.Pos0));
            }
        }
        double stampSeconds = atSeconds ?? GameClock.MonotonicSeconds();
        uint tMs = unchecked((uint)(long)(stampSeconds * 1000.0));
        var stamped = st with { Seq = nextSeq, TimeMs = tMs };
        TransmitState(stamped);
        if (atSeconds.HasValue)
            _recorder?.Note("tx", [stamped.Seq, stamped.TimeMs, stamped.Pos0, stamped.Pos1, stamped.Pos2, stamped.Speed], atSeconds.Value * 1000.0);
    }

    public void TransmitState(TrainStatePacket st)
    {
        var body = PacketCodec.PackTrainState(st);
        if (SwitchPermit != 0)
        {
            var full = new byte[body.Length + 8];
            body.CopyTo(full, 0);
            BinaryPrimitives.WriteUInt64LittleEndian(full.AsSpan(body.Length, 8), SwitchPermit);
            body = full;
        }
        SendRaw(PacketCodec.Build(PType.State, body, Pid, Token));
    }

    public void SendPing(byte[] payload) => SendRaw(PacketCodec.Build(PType.Ping, payload, Pid, Token));
    public void SendFix(RailFixPacket fix) => SendRaw(PacketCodec.Build(PType.RailFix, PacketCodec.PackRailFix(fix), Pid, Token));
    public void SendCab(uint net, ReadOnlySpan<ushort> values) => SendRaw(PacketCodec.Build(PType.CabReport, ClientCodec.PackBr146Cab(Seq, net, values), Pid, Token));
    public void SendTouch(uint net, uint number, IReadOnlyDictionary<byte, ushort> changes) =>
        SendRaw(PacketCodec.Build(PType.CabTouch, ClientCodec.PackCabTouch(net, number, changes), Pid, Token));
    public void SendPerson(WirePerson person) => SendRaw(PacketCodec.Build(PType.Person, PacketCodec.PackPerson(person), Pid, Token));
    public void SendPassenger(uint net, ReadOnlySpan<byte> values72) => SendRaw(PacketCodec.Build(PType.PassengerReport, ClientCodec.PackBr422PassengerDoors(Seq, net, values72), Pid, Token));
    public void SendLights(uint net, ushort front, ushort rear) => SendRaw(PacketCodec.Build(PType.LightReport, ClientCodec.PackBr422Lights(Seq, net, front, rear), Pid, Token));
    public void SendDestinations(uint net, ReadOnlySpan<byte> values12) => SendRaw(PacketCodec.Build(PType.DestinationReport, ClientCodec.PackBr422Destinations(Seq, net, values12), Pid, Token));
    public void SendCabDoors(uint net, ReadOnlySpan<byte> values18) => SendRaw(PacketCodec.Build(PType.CabDoorReport, ClientCodec.PackBr422CabDoors(Seq, net, values18), Pid, Token));
    public void SendCabVisuals(uint net, ReadOnlySpan<ushort> values24) => SendRaw(PacketCodec.Build(PType.CabVisualReport, ClientCodec.PackBr422Visuals(Seq, net, values24), Pid, Token));

    public void SendSignals(IReadOnlyList<WireSignal> rows)
    {
        uint q;
        lock (_stateLock)
        {
            _signalQuery = unchecked(_signalQuery + 1);
            q = _signalQuery;
            _signalSent = GameClock.MonotonicSeconds();
        }
        SendRaw(PacketCodec.Build(PType.SignalReport, PacketCodec.PackSignals(q, rows), Pid, Token));
    }

    public Dictionary<uint, Dictionary<SignalId, WireSignal>> RecentSignals(bool currentOnly = false)
    {
        double now = GameClock.MonotonicSeconds();
        lock (_stateLock)
        {
            var outMap = new Dictionary<uint, Dictionary<SignalId, WireSignal>>();
            foreach (var (pid, (query, when, rows)) in SignalViews)
            {
                if (now - when < ProtocolConstants.SignalTtlSeconds && (!currentOnly || query == _signalQuery))
                    outMap[pid] = rows;
            }
            return outMap;
        }
    }

    public async Task<LiveTrainPacket?> LiveTrainAsync(uint net, double timeoutSeconds = 0.35, CancellationToken ct = default)
    {
        ulong q = RandomU64();
        var key = (q, net);
        var tcs = new TaskCompletionSource<LiveTrainPacket>(TaskCreationOptions.RunContinuationsAsynchronously);
        _liveQueries[key] = tcs;
        try
        {
            SendRaw(PacketCodec.Build(PType.LiveQuery, ClientCodec.PackLiveQuery(q, net), Pid, Token));
            using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            return await tcs.Task.WaitAsync(tCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            _liveQueries.TryRemove(key, out _);
        }
    }

    public async Task<WireSwitchStatus> CheckSwitchesAsync(double timeoutSeconds = 0.45, CancellationToken ct = default)
    {
        ulong q = RandomU64();
        var tcs = new TaskCompletionSource<(WireSwitchStatus, ulong)>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateLock)
        {
            if (_gateQuery != null) throw new InvalidOperationException("switch check already pending");
            _gateQuery = (q, tcs);
            SwitchPermit = 0;
        }
        double sent = GameClock.MonotonicSeconds();
        try
        {
            var payload = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(payload, q);
            SendRaw(PacketCodec.Build(PType.SwitchGate, payload, Pid, Token));
            using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            var (status, permit) = await tcs.Task.WaitAsync(tCts.Token);
            if (status.Ready && GameClock.MonotonicSeconds() - sent >= status.LeaseMs / 1000.0)
                return new WireSwitchStatus(SwitchGateReason.Stale, 0, status.Required);
            SwitchPermit = permit;
            return status;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new WireSwitchStatus(SwitchGateReason.Unknown, 0, 0);
        }
        finally
        {
            lock (_stateLock) _gateQuery = null;
        }
    }

    public async Task<ChatPagePacket> ChatSyncAsync(ulong cursor, uint number = 0, string text = "", double timeoutSeconds = 0.65, CancellationToken ct = default)
    {
        ulong q = RandomU64();
        var tcs = new TaskCompletionSource<ChatPagePacket>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateLock)
        {
            if (_chatQuery != null) throw new InvalidOperationException("one outstanding chat poll per client");
            _chatQuery = (q, cursor, number, tcs);
        }
        try
        {
            SendRaw(PacketCodec.Build(PType.ChatSync, ClientCodec.PackChatAsk(q, cursor, number, text), Pid, Token));
            using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            return await tcs.Task.WaitAsync(tCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Chat sync timed out.");
        }
        finally
        {
            lock (_stateLock) _chatQuery = null;
        }
    }

    public void Bye()
    {
        if (Pid != 0)
            try { SendRaw(PacketCodec.Build(PType.Bye, ReadOnlySpan<byte>.Empty, Pid, Token)); } catch { }
    }

    internal void SendRaw(byte[] data)
    {
        try { lock (_sendLock) _udp.Send(data, data.Length); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task ReceiveLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var res = await _udp.ReceiveAsync(_cts.Token);
                OnDatagram(res.Buffer);
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { if (_cts.IsCancellationRequested) break; }
            catch (ObjectDisposedException) { break; }
        }
    }

    private bool Departed(uint pid) => pid <= _rosterHigh && !_rosterActive.Contains(pid);

    private void Forget(uint pid)
    {
        _rosterActive.Remove(pid);
        Roster.Remove(pid);
        Others.Remove(pid);
        SignalViews.Remove(pid);
        Cabs.Remove(pid);
        Passengers.Remove(pid);
        Lights.Remove(pid);
        Destinations.Remove(pid);
        CabDoors.Remove(pid);
        CabVisuals.Remove(pid);
        _seenSeq.Remove(pid);
        _clockOffsets.Remove(pid);
        Stamps.Remove(pid);
        Changed.Remove(pid);
    }

    private void OnDatagram(byte[] data)
    {
        double arrivedMs = GameClock.NowMs();
        double now = GameClock.MonotonicSeconds();
        WirePacket pkt;
        try { pkt = PacketCodec.Parse(data); }
        catch (FormatException) { return; }

        if (pkt.Version != ProtocolConstants.Version) return;
        HeardAt = now;
        if (pkt.Type is PType.Trains or PType.Switches or PType.SwitchStatus or PType.SwitchPlan)
        {
            try { WorldPacket?.Invoke(this, pkt); }
            catch (FormatException) { }
            return;
        }
        if (pkt.Type == PType.Pong)
        {
            _recorder?.RecordPong(pkt.Payload.Span, arrivedMs);
            return;
        }

        lock (_stateLock)
        {
            try
            {
                switch (pkt.Type)
                {
                    case PType.Welcome:
                        if (!_welcomeTcs.Task.IsCompleted)
                        {
                            var (pid, tok, hz, count, _) = ClientCodec.UnpackWelcome(pkt.Payload.Span);
                            Pid = pid; Token = tok;
                            _welcomeTcs.TrySetResult((hz, count));
                        }
                        break;
                    case PType.Error:
                        Errors.Add(ClientCodec.UnpackError(pkt.Payload.Span));
                        break;
                    case PType.ChatPage:
                        if (_chatQuery is { } cq && pkt.Version == ProtocolConstants.Version &&
                            pkt.PlayerId == Pid && pkt.Token == Token)
                        {
                            var page = ClientCodec.UnpackChatPage(pkt.Payload.Span);
                            if (page.Query == cq.Query && page.Number == cq.Number && page.EventId >= cq.Cursor &&
                                (page.Kind == ChatEventKind.None || page.EventId > cq.Cursor))
                                cq.Tcs.TrySetResult(page);
                        }
                        break;
                    case PType.LiveReply:
                        if (pkt.Version == ProtocolConstants.Version && pkt.PlayerId == Pid && pkt.Token == Token)
                        {
                            var (q, rep) = PacketCodec.UnpackLiveTrain(pkt.Payload.Span);
                            if (_liveQueries.TryGetValue((q, rep.Net), out var tcs))
                                tcs.TrySetResult(rep);
                        }
                        break;
                    case PType.SwitchVerdict:
                        if (_gateQuery is { } gq && pkt.Version == ProtocolConstants.Version &&
                            pkt.PlayerId == Pid && pkt.Token == Token)
                        {
                            var (q, chal, st) = PacketCodec.UnpackSwitchStatusBody(pkt.Payload.Span);
                            if (q == gq.Query && (chal != 0) == st.Ready)
                                gq.Tcs.TrySetResult((st, chal));
                        }
                        break;
                    case PType.Snapshot:
                        foreach (var (pid, st) in ClientCodec.UnpackSnapshots(pkt.Payload.Span))
                        {
                            if (Departed(pid)) continue;
                            if (!Others.TryGetValue(pid, out var old) || Newer(st.Seq, old.Seq))
                                Others[pid] = st;
                        }
                        foreach (uint gone in _seenSeq.Keys.Where(k => !Others.ContainsKey(k)).ToArray())
                        {
                            _seenSeq.Remove(gone); _clockOffsets.Remove(gone); Stamps.Remove(gone); Changed.Remove(gone);
                        }
                        foreach (var (pid, st) in Others)
                        {
                            if (_seenSeq.TryGetValue(pid, out uint seen) && seen == st.Seq) continue;
                            if (_seenSeq.ContainsKey(pid)) Changed[pid] = now;
                            _seenSeq[pid] = st.Seq;
                            if (!_clockOffsets.TryGetValue(pid, out var offsets))
                                _clockOffsets[pid] = offsets = new Queue<double>(100);
                            double rawOff = arrivedMs - st.TimeMs;
                            if (offsets.Count > 0 && Math.Abs(rawOff - offsets.Last()) > 60000) offsets.Clear();
                            if (offsets.Count >= 100) offsets.Dequeue();
                            offsets.Enqueue(rawOff);
                            Stamps[pid] = st.TimeMs + offsets.Min();
                            _recorder?.Note("rx", [pid, st.Seq, st.TimeMs, st.Pos0, st.Pos1, st.Pos2, st.Speed], arrivedMs);
                        }
                        break;
                    case PType.Roster:
                        if (pkt.Version == ProtocolConstants.Version && pkt.PlayerId == Pid && pkt.Token == Token)
                        {
                            var (high, active) = PacketCodec.UnpackRoster(pkt.Payload.Span);
                            if (high < Pid || high < _rosterHigh || active.Contains(Pid)) break;
                            active.RemoveWhere(Departed);
                            _rosterHigh = high;
                            _rosterActive = active;
                            foreach (uint pid in Roster.Keys.Union(Others.Keys).ToArray())
                                if (Departed(pid)) Forget(pid);
                        }
                        break;
                    case PType.PlayerInfo:
                        if (pkt.Version == ProtocolConstants.Version && pkt.PlayerId == Pid && pkt.Token == Token)
                        {
                            var (pid, joined, name, form) = PacketCodec.UnpackPlayerInfo(pkt.Payload.Span);
                            if (joined) { if (!Departed(pid)) Roster[pid] = (name, form); }
                            else Forget(pid);
                        }
                        break;
                    case PType.PersonAt:
                        if (pkt.Version == ProtocolConstants.Version && pkt.PlayerId == Pid && pkt.Token == Token)
                        {
                            var (who, person) = ClientCodec.UnpackToldPerson(pkt.Payload.Span);
                            if (!People.TryGetValue(who, out var old) || now - old.ReceivedAt > 1.0 || Newer(person.Seq, old.Person.Seq))
                                People[who] = (now, person);
                        }
                        break;
                    case PType.CabShared:
                        if (pkt.Version == ProtocolConstants.Version && pkt.PlayerId == Pid && pkt.Token == Token)
                        {
                            var (net, rev, taken, vals) = ClientCodec.UnpackCabShared(pkt.Payload.Span);
                            if (!Loose.TryGetValue(net, out var old) || rev >= old.Revision)
                                Loose[net] = (rev, Math.Max(taken, old.Taken), vals);
                        }
                        break;
                    case PType.Signals:
                        if (pkt.Version == ProtocolConstants.Version && pkt.PlayerId == Pid && pkt.Token == Token && _signalSent > 0)
                        {
                            var (req, src, ageMs, seq, rows) = ClientCodec.UnpackSignalsResponse(pkt.Payload.Span);
                            double when = _signalSent - ageMs / 1000.0;
                            if (req != _signalQuery || now - when >= ProtocolConstants.SignalTtlSeconds ||
                                (src != Pid && !Roster.ContainsKey(src))) break;
                            if (src == Pid && (seq != req || ageMs != 0)) break;
                            SignalViews[src] = (req, when, rows);
                        }
                        break;
                    case PType.SignalDirective:
                        if (pkt.Version == ProtocolConstants.Version && pkt.PlayerId == Pid && pkt.Token == Token)
                        {
                            var (rev, partIdx, partTotal, entries) = PacketCodec.UnpackSignalDirectives(pkt.Payload.Span);
                            if (rev == 0) break;
                            if (ServerSignalsRevision != 0 && rev != ServerSignalsRevision && !Newer(rev, ServerSignalsRevision))
                                break;
                            if (rev != _pendingDirectiveRev || partTotal != _pendingDirectiveTotal)
                            {
                                _pendingDirectiveRev = rev;
                                _pendingDirectiveTotal = partTotal;
                                _pendingDirectiveParts = [];
                            }
                            _pendingDirectiveParts[partIdx] = entries;
                            if (_pendingDirectiveParts.Count == partTotal)
                            {
                                ServerSignals.Clear();
                                for (byte pi = 0; pi < partTotal; pi++)
                                    foreach (var e in _pendingDirectiveParts[pi])
                                        ServerSignals[e.Signal] = e.Aspect;
                                ServerSignalsRevision = rev;
                                _pendingDirectiveParts = [];
                            }
                        }
                        break;
                    case PType.CabState:
                    case PType.PassengerState:
                    case PType.LightState:
                    case PType.DestinationState:
                    case PType.CabDoorState:
                    case PType.CabVisualState:
                        HandleEquipment(pkt, now);
                        break;
                }
            }
            catch (FormatException) { }
        }
    }

    private void HandleEquipment(WirePacket pkt, double now)
    {
        if (pkt.Version != ProtocolConstants.Version || pkt.PlayerId != Pid || pkt.Token != Token) return;
        var (src, frame) = ClientCodec.UnpackSourceFrame(pkt.Payload);
        if (src == Pid || !Roster.TryGetValue(src, out var info)) return;

        switch (pkt.Type)
        {
            case PType.CabState:
                {
                    var (seq, net, vals) = PacketCodec.UnpackBr146Cab(frame.Span);
                    if (info.Formation != $"net:{net}|{Br146.ModelClass}") return;
                    if (!Cabs.TryGetValue(src, out var old) || Newer(seq, old.Seq))
                        Cabs[src] = new(now, seq, net, vals);
                    break;
                }
            case PType.PassengerState:
                {
                    var (seq, net, _, _) = PacketCodec.UnpackBr422PassengerDoors(frame.Span);
                    if (info.Formation != $"net:{net}|{Br422.ModelClass}") return;
                    if (!Passengers.TryGetValue(src, out var old) || Newer(seq, old.Seq))
                        Passengers[src] = new(now, seq, net, frame.Span[9..].ToArray());
                    break;
                }
            case PType.LightState:
                {
                    var (seq, net, lights) = PacketCodec.UnpackBr422Lights(frame.Span);
                    if (info.Formation != $"net:{net}|{Br422.ModelClass}") return;
                    if (!Lights.TryGetValue(src, out var old) || Newer(seq, old.Seq))
                        Lights[src] = new(now, seq, net, [.. lights.Values]);
                    break;
                }
            case PType.DestinationState:
                {
                    var (seq, net, _) = PacketCodec.UnpackBr422Destinations(frame.Span);
                    if (info.Formation != $"net:{net}|{Br422.ModelClass}") return;
                    if (!Destinations.TryGetValue(src, out var old) || Newer(seq, old.Seq))
                        Destinations[src] = new(now, seq, net, frame.Span[9..].ToArray());
                    break;
                }
            case PType.CabDoorState:
                {
                    var (seq, net, _) = PacketCodec.UnpackBr422CabDoors(frame.Span);
                    if (info.Formation != $"net:{net}|{Br422.ModelClass}") return;
                    if (!CabDoors.TryGetValue(src, out var old) || Newer(seq, old.Seq))
                        CabDoors[src] = new(now, seq, net, frame.Span[9..].ToArray());
                    break;
                }
            case PType.CabVisualState:
                {
                    var (seq, net, _) = PacketCodec.UnpackBr422Visuals(frame.Span);
                    if (info.Formation != $"net:{net}|{Br422.ModelClass}") return;
                    var raw24 = new ushort[Br422.VisualSlotCount];
                    for (int i = 0; i < raw24.Length; i++)
                        raw24[i] = BinaryPrimitives.ReadUInt16LittleEndian(frame.Span.Slice(9 + i * 2, 2));
                    if (!CabVisuals.TryGetValue(src, out var old) || Newer(seq, old.Seq))
                        CabVisuals[src] = new(now, seq, net, raw24);
                    break;
                }
        }
    }

    private static bool Newer(uint current, uint previous) =>
        unchecked(current - previous) is > 0 and < 0x80000000u;

    private static ulong RandomU64()
    {
        Span<byte> buf = stackalloc byte[8];
        RandomNumberGenerator.Fill(buf);
        return BitConverter.ToUInt64(buf);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _udp.Close(); } catch { }
        _udp.Dispose();
        _cts.Dispose();
    }
}

/// <summary>Keeps one connection to the server alive with automatic reconnect.</summary>
public sealed class ConnectionLink(IPEndPoint address, HelloPacket hello, Action<string> say, DriveRecorder? recorder = null)
{
    internal WorldSync? World { get; set; }
    public IPEndPoint Address { get; } = address;
    public HelloPacket Hello { get; } = hello;
    public volatile UdpClientPeer? Client;
    private volatile bool _restartRequested;

    public void Restart()
    {
        Client = null;
        _restartRequested = true;
    }

    public async Task KeepAsync(CancellationToken ct)
    {
        string? complaint = null;
        while (!ct.IsCancellationRequested)
        {
            using var client = new UdpClientPeer(Address, recorder);
            if (World is { } world) client.WorldPacket += world.OnWorldPacket;
            try
            {
                await client.JoinAsync(Hello, 2.0, ct);
            }
            catch (Exception ex) when (ex is TimeoutException or SocketException && !ct.IsCancellationRequested)
            {
                string why;
                lock (client.SyncRoot)
                {
                    why = client.Errors.Count > 0
                        ? $"server refused: {(string.IsNullOrEmpty(client.Errors[^1].Message) ? client.Errors[^1].Code.ToString() : client.Errors[^1].Message)}"
                        : $"no answer from {Address.Address}:{Address.Port}, trying again";
                }
                if (why != complaint) { say(why); complaint = why; }
                await Task.Delay(1000, ct);
                continue;
            }

            say("connected to the server");
            Client = client;
            _restartRequested = false;
            complaint = null;
            try
            {
                while (!ct.IsCancellationRequested && !_restartRequested &&
                       GameClock.MonotonicSeconds() - client.HeardAt < 3.0)
                {
                    bool notJoined;
                    lock (client.SyncRoot)
                        notJoined = client.Errors.Any(e => e.Code == ErrCode.NotJoined);
                    if (notJoined) break;
                    client.SendPing(DriveRecorder.BuildPingPayload());
                    await Task.Delay(500, ct);
                }
            }
            finally
            {
                Client = null;
                if (World?.Switches is { Ready: true } switches) switches.Show("HOLD disconnected");
                client.Bye();
            }
            if (!ct.IsCancellationRequested) say("reconnecting");
        }
    }
}
