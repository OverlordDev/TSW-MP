using System.Net;
using System.Security.Cryptography;
using TswMp.Api;

namespace TswMp.Protocol;

/// <summary>Per-room switch confirmation board.</summary>
public sealed class SwitchBoard
{
    public sealed record PeerSnapshot(ulong? SwitchPeer, string Formation, bool ReplayStarted,
        long LastSeq, double StateAt, double MotionAt, float Speed);

    private sealed class Reading
    {
        public IPEndPoint? Address;
        public ulong Challenge;
        public double Issued;
        public double ConflictUntil;
        public readonly Queue<(IPEndPoint Address, ulong Query)> Recent = new();
        public SwitchGateReason Result = SwitchGateReason.Wait;
        public double Until;
        public byte[] Layout = ProtocolConstants.EmptyDigest;
        public byte[] Issue = ProtocolConstants.EmptyDigest;
        public (bool Joining, byte[] States)? Comparison;
        public double PairUntil;
    }

    private readonly int _capacity;
    private readonly int _minimum;
    private readonly Dictionary<ulong, Reading> _nodes = [];
    private byte[]? _fingerprint;
    private bool _overflow;
    private ulong? _hostNode;
    private Func<IReadOnlyList<Guid>?>? _hostIds;

    public SwitchBoard(int capacity, int minimum = 1)
    {
        _capacity = capacity;
        _minimum = minimum;
    }

    public void BindHost(ulong node, Func<IReadOnlyList<Guid>?> readIds)
    {
        _hostNode = node;
        _hostIds = readIds;
        Require(node);
    }

    public byte[]? HostLayout => _hostNode is { } h && _nodes.TryGetValue(h, out var row) ? row.Layout : null;

    public bool Require(ulong node)
    {
        if (_nodes.ContainsKey(node)) return true;
        if (_nodes.Count >= _capacity)
        {
            _overflow = true;
            return false;
        }
        _nodes[node] = new Reading();
        return true;
    }

    public void Changed(ulong? recipient = null)
    {
        _fingerprint = null;
        foreach (var (node, row) in _nodes)
        {
            if (node != recipient) row.Challenge = 0;
            row.Result = SwitchGateReason.Wait;
            row.Issue = ProtocolConstants.EmptyDigest;
            row.Comparison = null;
            row.PairUntil = 0;
        }
    }

    // Keep this installation required, but discard the old socket's proof.
    // The next HELLO (including a seat change) must start a new challenge.
    public void Disconnect(ulong node, IPEndPoint address)
    {
        if (_nodes.TryGetValue(node, out var row) && address.Equals(row.Address))
            _nodes[node] = new Reading();
    }

    public bool Begin(ulong node, IPEndPoint address, ulong query, double now)
    {
        if (!Require(node)) return false;
        var row = _nodes[node];
        foreach (var r in row.Recent)
            if (r.Query == query && r.Address.Equals(address)) return false;
        if (row.Recent.Count >= 16) row.Recent.Dequeue();
        row.Recent.Enqueue((address, query));

        if (row.Address != null && !row.Address.Equals(address))
        {
            if (now - row.Issued < ProtocolConstants.SwitchTtlSeconds)
            {
                row.ConflictUntil = now + ProtocolConstants.SwitchTtlSeconds;
                row.Challenge = 0;
                row.Result = SwitchGateReason.Duplicate;
                return false;
            }
            row.ConflictUntil = 0;
        }
        return true;
    }

    public ulong Observe(ulong node, IPEndPoint address, double now,
        IReadOnlyDictionary<Guid, WireSwitchEntry> switches,
        ulong challenge, SwitchGateReason result, byte[] proof, byte[] layout, byte[] issue,
        (bool Joining, byte[] States)? comparison = null)
    {
        var row = _nodes[node];
        _fingerprint ??= PacketCodec.SwitchDigest(switches);
        bool valid = row.Address != null && row.Address.Equals(address) &&
            challenge != 0 && challenge == row.Challenge &&
            now - row.Issued is >= 0 and < ProtocolConstants.SwitchTtlSeconds;
        row.Result = valid ? result : SwitchGateReason.Wait;
        row.Issue = valid ? issue : ProtocolConstants.EmptyDigest;
        if (row.Result == SwitchGateReason.Applied &&
            (!proof.AsSpan().SequenceEqual(_fingerprint) || layout.AsSpan().SequenceEqual(ProtocolConstants.EmptyDigest)))
            row.Result = SwitchGateReason.Mismatch;
        if (row.Result != SwitchGateReason.Applied || row.ConflictUntil > now)
            comparison = null;

        bool sameComp = comparison != null && row.Comparison != null &&
            comparison.Value.Joining == row.Comparison.Value.Joining &&
            comparison.Value.States.AsSpan().SequenceEqual(row.Comparison.Value.States) &&
            layout.AsSpan().SequenceEqual(row.Layout);
        row.PairUntil = sameComp ? row.Until : 0;
        row.Comparison = comparison;
        row.Until = row.Issued + ProtocolConstants.SwitchTtlSeconds;
        row.Layout = layout;
        row.Challenge = NextChallenge();
        row.Issued = now;
        row.Address = address;
        return row.Challenge;
    }

    public Dictionary<Guid, byte> Alignment(ulong node, double now,
        IReadOnlyDictionary<Guid, WireSwitchEntry> switches, IReadOnlyList<PeerSnapshot> players)
    {
        var empty = new Dictionary<Guid, byte>();
        if (_hostNode is not { } hostId || !_nodes.TryGetValue(hostId, out var host) ||
            !_nodes.TryGetValue(node, out var peer) || ReferenceEquals(host, peer) ||
            host.Address == null || !IPAddress.IsLoopback(host.Address.Address) ||
            peer.Comparison == null || !peer.Comparison.Value.Joining || _overflow ||
            _nodes.Count < _minimum || host.Layout.AsSpan().SequenceEqual(peer.Layout))
            return empty;

        foreach (var p in players)
        {
            if (p.SwitchPeer == null) return empty;
            if (p.Formation == "spectator|none" || (p.SwitchPeer == 0 && !p.ReplayStarted)) continue;
            if (p.LastSeq < 0 || now - p.StateAt is < 0 or >= ProtocolConstants.LiveTtlSeconds ||
                MathF.Abs(p.Speed) >= 0.02f || now - p.MotionAt < ProtocolConstants.SwitchTtlSeconds)
                return empty;
        }

        var ids = _hostIds?.Invoke();
        if (ids == null || ids.Count == 0) return empty;
        for (int i = 1; i < ids.Count; i++)
            if (GuidWire.CompareCanonical(ids[i - 1], ids[i]) >= 0) return empty;

        foreach (var row in _nodes.Values)
        {
            if (row.Result != SwitchGateReason.Applied || row.ConflictUntil > now ||
                row.Comparison == null || now + 0.8 >= row.PairUntil ||
                row.Comparison.Value.States.Length != ids.Count)
                return empty;
            var (joining, states) = row.Comparison.Value;
            if (!joining && !row.Layout.AsSpan().SequenceEqual(host.Layout)) return empty;
            var actual = new Dictionary<Guid, WireSwitchEntry>(ids.Count);
            for (int i = 0; i < ids.Count; i++)
                actual[ids[i]] = new WireSwitchEntry(states[i], 0);
            if (!PacketCodec.SwitchDigest(actual).AsSpan().SequenceEqual(row.Layout)) return empty;
            foreach (var (g, sw) in switches)
                if (!actual.TryGetValue(g, out var cur) || cur.Position != sw.Position) return empty;
        }

        var plan = new Dictionary<Guid, byte>();
        var hostStates = host.Comparison!.Value.States;
        var peerStates = peer.Comparison.Value.States;
        for (int i = 0; i < ids.Count; i++)
        {
            if (hostStates[i] != peerStates[i])
            {
                plan[ids[i]] = hostStates[i];
                if (plan.Count == ProtocolConstants.MaxAlign) break;
            }
        }
        return plan;
    }

    public WireSwitchStatus Status(double now, IReadOnlyList<PeerSnapshot>? players = null)
    {
        int legacy = players == null ? 0 : players.Count(p => p.SwitchPeer == null);
        int required = Math.Max(_minimum, _nodes.Count + legacy);
        int ready = 0;
        var layouts = new HashSet<string>(StringComparer.Ordinal);
        double expiry = now + ProtocolConstants.SwitchTtlSeconds;
        var reason = SwitchGateReason.Missing;
        var issue = ProtocolConstants.EmptyDigest;

        foreach (var row in _nodes.Values)
        {
            if (row.Address == null || now - row.Issued >= ProtocolConstants.SwitchTtlSeconds)
            {
                reason = SwitchGateReason.Stale;
                issue = ProtocolConstants.EmptyDigest;
            }
            else if (row.ConflictUntil > now)
            {
                reason = SwitchGateReason.Duplicate;
                issue = ProtocolConstants.EmptyDigest;
            }
            else if (row.Result != SwitchGateReason.Applied)
            {
                reason = row.Result;
                issue = row.Issue;
            }
            else if (row.Until <= now)
            {
                reason = SwitchGateReason.Stale;
                issue = ProtocolConstants.EmptyDigest;
            }
            else
            {
                ready++;
                layouts.Add(Convert.ToHexString(row.Layout));
                expiry = Math.Min(expiry, row.Until);
            }
        }
        if (legacy > 0) reason = SwitchGateReason.Legacy;
        if (_overflow) reason = SwitchGateReason.Duplicate;
        if (layouts.Count > 1) return new WireSwitchStatus(SwitchGateReason.Mismatch, 0, (byte)required);
        if (ready < required || _overflow) return new WireSwitchStatus(reason, (byte)ready, (byte)required, 0, issue);
        int leaseMs = (int)((expiry - now) * 1000.0);
        if (leaseMs <= 0) return new WireSwitchStatus(SwitchGateReason.Stale, (byte)ready, (byte)required);
        return new WireSwitchStatus(SwitchGateReason.Applied, (byte)ready, (byte)required, (ushort)leaseMs);
    }

    public static ulong NextChallenge()
    {
        Span<byte> buf = stackalloc byte[8];
        RandomNumberGenerator.Fill(buf);
        ulong v = BitConverter.ToUInt64(buf);
        return v == 0 ? 1UL : v;
    }
}
