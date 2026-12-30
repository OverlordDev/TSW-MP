using System.Security.Cryptography;
using TswMp.Api;

namespace TswMp.Protocol;

public enum AuthorityDecision
{
    Allow,
    Hold,
    Violation,
}

public readonly record struct AuthorityResult(AuthorityDecision Decision, string Reason);

public sealed record AuthorityGrant(
    uint Net,
    SignalId Signal,
    int RouteIndex,
    double StartM,
    double StopM,
    int Direction,
    IReadOnlySet<string> Blocks,
    IReadOnlyDictionary<Guid, byte> Switches,
    IReadOnlyDictionary<Guid, uint> SwitchRevisions,
    double IssuedAt,
    double ExpiresAt,
    ulong Token);

/// <summary>
/// Server-owned atomic route/block reservations and train stop-line enforcement.
/// Never uses a client's reported signal colour as permission to move.
/// </summary>
public sealed class AuthorityBoard
{
    public const double MaxLeaseSeconds = 5.0;
    public const double MaxRangeM = 100_000.0;
    public const int MaxSwitches = 64;

    // Trial reaction and braking allowance. This is not a calibrated braking curve.
    public static double BrakingMargin(double speedMps) =>
        Math.Max(50.0, Math.Abs(speedMps) + speedMps * speedMps / 0.8 + 25.0);

    private readonly Dictionary<uint, AuthorityGrant> _grants = [];

    public IReadOnlyDictionary<uint, AuthorityGrant> Grants => _grants;
    public uint Revision { get; private set; }

    private Dictionary<uint, AuthorityGrant> Active(double now) =>
        _grants.Where(kv => now < kv.Value.ExpiresAt).ToDictionary(kv => kv.Key, kv => kv.Value);

    public AuthorityResult Grant(
        uint net,
        SignalId signal,
        int routeIndex,
        double startM,
        double stopM,
        int direction,
        IEnumerable<string> blocks,
        IReadOnlyDictionary<Guid, byte> requiredSwitches,
        IReadOnlyDictionary<Guid, byte> switchStates,
        IReadOnlyDictionary<Guid, uint> switchRevisions,
        IReadOnlyDictionary<string, uint?> occupiedBlocks,
        double snapshotAt,
        double now,
        double lease = 2.0,
        bool enabled = true)
    {
        var hold = new AuthorityResult(AuthorityDecision.Hold, "unknown");
        if (net == 0 || !enabled || signal.Ribbon == Guid.Empty || signal.Id == Guid.Empty ||
            routeIndex < 0 || direction is not (-1 or 1) ||
            !double.IsFinite(startM) || !double.IsFinite(stopM) ||
            direction * (stopM - startM) <= 0 || Math.Abs(stopM - startM) > MaxRangeM ||
            !double.IsFinite(now) || !double.IsFinite(snapshotAt) ||
            now - snapshotAt is < 0 or > 1.0 ||
            !double.IsFinite(lease) || lease is <= 0 or > MaxLeaseSeconds)
            return hold;

        var blockSet = new HashSet<string>(blocks, StringComparer.Ordinal);
        if (blockSet.Count == 0 || blockSet.Count > 256 ||
            blockSet.Any(b => string.IsNullOrEmpty(b) || b.Length > 64))
            return new AuthorityResult(AuthorityDecision.Hold, "unknown blocks");

        if (requiredSwitches.Count > MaxSwitches)
            return new AuthorityResult(AuthorityDecision.Hold, "unknown switches");

        var expected = new Dictionary<Guid, byte>(requiredSwitches.Count);
        var revisions = new Dictionary<Guid, uint>(requiredSwitches.Count);
        foreach (var (guid, state) in requiredSwitches)
        {
            if (guid == Guid.Empty || state > 3 ||
                !switchStates.TryGetValue(guid, out byte actual) || actual != state ||
                !switchRevisions.TryGetValue(guid, out uint rev))
                return new AuthorityResult(AuthorityDecision.Hold, "switch state unknown or mismatched");
            expected[guid] = state;
            revisions[guid] = rev;
        }

        foreach (string block in blockSet)
        {
            if (!occupiedBlocks.TryGetValue(block, out uint? owner))
                return new AuthorityResult(AuthorityDecision.Hold, "block occupancy unknown");
            if (owner.HasValue && owner.Value == 0)
                return new AuthorityResult(AuthorityDecision.Hold, "block occupancy invalid");
            if (owner.HasValue && owner.Value != net)
                return new AuthorityResult(AuthorityDecision.Hold, "block occupied");
        }

        foreach (var (otherNet, other) in Active(now))
        {
            if (otherNet == net) continue;
            if (blockSet.Any(b => other.Blocks.Contains(b)))
                return new AuthorityResult(AuthorityDecision.Hold, "block reserved");
            if (expected.Keys.Any(g => other.Switches.ContainsKey(g)))
                return new AuthorityResult(AuthorityDecision.Hold, "switch locked by another route");
        }

        ulong token = NextToken();
        Revision = unchecked(Revision + 1);
        if (Revision == 0) Revision = 1;
        _grants[net] = new AuthorityGrant(
            net, signal, routeIndex, startM, stopM, direction,
            blockSet, expected, revisions, now, now + lease, token);
        return new AuthorityResult(AuthorityDecision.Allow, "route reserved");
    }

    public AuthorityResult Check(
        uint net,
        double positionM,
        double now,
        IReadOnlyDictionary<Guid, byte> switchStates,
        IReadOnlyDictionary<Guid, uint> switchRevisions,
        IReadOnlyDictionary<string, uint?> occupiedBlocks,
        double snapshotAt)
    {
        if (!_grants.TryGetValue(net, out var grant))
            return new AuthorityResult(AuthorityDecision.Hold, "no route authority");
        if (!double.IsFinite(positionM) || !double.IsFinite(now) ||
            !double.IsFinite(snapshotAt) || now - snapshotAt is < 0 or > 1.0)
            return new AuthorityResult(AuthorityDecision.Hold, "stale or invalid world snapshot");
        if (now >= grant.ExpiresAt)
            return new AuthorityResult(AuthorityDecision.Hold, "route authority expired");

        foreach (var (guid, state) in grant.Switches)
        {
            if (!switchStates.TryGetValue(guid, out byte actual) || actual != state ||
                !switchRevisions.TryGetValue(guid, out uint rev) || rev != grant.SwitchRevisions[guid])
                return new AuthorityResult(AuthorityDecision.Hold, "route switch changed");
        }

        foreach (string block in grant.Blocks)
        {
            if (!occupiedBlocks.TryGetValue(block, out uint? owner))
                return new AuthorityResult(AuthorityDecision.Hold, "block occupancy unknown");
            if (owner.HasValue && owner.Value == 0)
                return new AuthorityResult(AuthorityDecision.Hold, "block occupancy invalid");
            if (owner.HasValue && owner.Value != net)
                return new AuthorityResult(AuthorityDecision.Hold, "block became occupied");
        }

        double progress = grant.Direction * (positionM - grant.StartM);
        double distance = grant.Direction * (grant.StopM - grant.StartM);
        if (progress < -1.0)
            return new AuthorityResult(AuthorityDecision.Hold, "movement outside granted route");
        if (progress > distance + 1e-6)
            return new AuthorityResult(AuthorityDecision.Violation, "passed server stop boundary");
        return new AuthorityResult(AuthorityDecision.Allow, "inside granted route");
    }

    public string Aspect(
        SignalId signal,
        double now,
        IReadOnlyDictionary<Guid, byte>? switchStates = null,
        IReadOnlyDictionary<Guid, uint>? switchRevisions = null,
        IReadOnlyDictionary<string, uint?>? occupiedBlocks = null,
        double? snapshotAt = null)
    {
        if (!double.IsFinite(now) || switchStates == null || switchRevisions == null ||
            occupiedBlocks == null || !snapshotAt.HasValue)
            return "Asp_Hp0_C";

        foreach (var grant in _grants.Values)
        {
            if (grant.Signal != signal) continue;
            var res = Check(grant.Net, grant.StartM, now, switchStates, switchRevisions, occupiedBlocks, snapshotAt.Value);
            if (res.Decision == AuthorityDecision.Allow)
                return "Asp_Hp1_C";
        }
        return "Asp_Hp0_C";
    }

    public void Revoke(uint net) => _grants.Remove(net);

    public Dictionary<Guid, byte> LockedSwitches(double now)
    {
        var locked = new Dictionary<Guid, byte>();
        foreach (var grant in Active(now).Values)
            foreach (var (guid, state) in grant.Switches)
                locked[guid] = state;
        return locked;
    }

    private static ulong NextToken()
    {
        Span<byte> buf = stackalloc byte[8];
        RandomNumberGenerator.Fill(buf);
        ulong v = BitConverter.ToUInt64(buf);
        return v == 0 ? 1UL : v;
    }
}
