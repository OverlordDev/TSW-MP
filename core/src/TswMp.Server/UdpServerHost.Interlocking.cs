using TswMp.Api;
using TswMp.Protocol;

namespace TswMp.Server;

public sealed partial class UdpServerHost
{
    private readonly Dictionary<string, (InterlockingEngine Engine, bool AutoRoute, int AutoMaxHops)> _interlockings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<Guid, byte>> _explicitSwitchLayouts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (uint Revision, double SentAt)> _lastDirectivePush = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (uint Revision, Dictionary<SignalId, ServerSignalAspect> Map)> _manualSignalMaps = new(StringComparer.Ordinal);

    public InterlockingEngine EnableInterlocking(string room, bool autoRoute = true, int autoMaxHops = 3)
    {
        if (string.IsNullOrEmpty(room)) throw new ArgumentException("empty room", nameof(room));
        if (_stations == null || _signalCatalogue == null || _trackSections == null)
            throw new InvalidOperationException("Osten station, signal and track-section indices are required for interlocking.");
        if (!_interlockings.TryGetValue(room, out var entry))
        {
            entry = (new InterlockingEngine(_stations, _signalCatalogue, _trackSections), autoRoute, autoMaxHops);
            _interlockings[room] = entry;
        }
        else
        {
            entry = (entry.Engine, autoRoute, autoMaxHops);
            _interlockings[room] = entry;
        }
        return entry.Engine;
    }

    public InterlockingEngine? InterlockingOf(string room) =>
        _interlockings.TryGetValue(room, out var e) ? e.Engine : null;

    public IReadOnlyDictionary<SignalId, ServerSignalAspect>? SignalDirectivesOf(string room) =>
        _interlockings.TryGetValue(room, out var e)
            ? e.Engine.Directives
            : _manualSignalMaps.TryGetValue(room, out var m) ? m.Map : null;

    public static bool TryParseServerAspect(string raw, out ServerSignalAspect aspect, out bool clearToAuto)
    {
        clearToAuto = false;
        aspect = ServerSignalAspect.Hp0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        switch (raw.Trim().ToLowerInvariant())
        {
            case "auto":
            case "clear-override":
            case "release":
                clearToAuto = true;
                return true;
            case "hp0":
            case "asp_hp0_c":
            case "red":
            case "stop":
                aspect = ServerSignalAspect.Hp0; return true;
            case "hp1":
            case "asp_hp1_c":
            case "green":
            case "clear":
                aspect = ServerSignalAspect.Hp1; return true;
            case "hp2":
            case "asp_hp2_c":
            case "yellow":
            case "caution":
                aspect = ServerSignalAspect.Hp2; return true;
            case "vr0":
            case "asp_vr0_c":
                aspect = ServerSignalAspect.Vr0; return true;
            case "vr1":
            case "asp_vr1_c":
                aspect = ServerSignalAspect.Vr1; return true;
            case "vr2":
            case "asp_vr2_c":
                aspect = ServerSignalAspect.Vr2; return true;
            case "sh1":
            case "asp_sh1_c":
            case "shunt":
                aspect = ServerSignalAspect.Sh1; return true;
            default:
                return false;
        }
    }

    private (bool Accepted, string Reason) HandleSetSignalRequest(RoomState room, SetSignal req)
    {
        if (!TryParseServerAspect(req.Aspect, out var aspect, out bool clearToAuto))
            return (false, $"unsupported aspect '{req.Aspect}'");

        SignalId key = req.Signal;
        if (key.Ribbon == Guid.Empty && _signalCatalogue != null)
        {
            var match = _signalCatalogue.Signals.Values.FirstOrDefault(s => s.Guid == req.Id);
            if (match != null) key = match.Key;
        }
        if (key.Ribbon == Guid.Empty || key.Id == Guid.Empty)
            return (false, "unknown signal ribbon/guid");

        // On Osten with full indices, always drive through InterlockingEngine (auto-creating in manual-only mode if needed)
        if (_stations != null && _signalCatalogue != null && _trackSections != null && room.Route == "Osten")
        {
            if (!_interlockings.TryGetValue(room.Code, out var entry))
            {
                var eng = EnableInterlocking(room.Code, autoRoute: _config.ServerSignals, autoMaxHops: _config.AutoRouteHops);
                entry = (eng, _config.ServerSignals, _config.AutoRouteHops);
            }
            if (clearToAuto)
            {
                bool had = entry.Engine.ClearManualAspect(key);
                BroadcastDirectives(room, entry.Engine, force: true);
                return (true, had ? "returned to automatic interlocking" : "already automatic");
            }
            entry.Engine.SetManualAspect(key, aspect);
            _log($"[signal {room.Code}] manual {GuidWire.ToHexUpper(key.Id)[..8]} -> {aspect.ToUeAspectClass()}");
            BroadcastDirectives(room, entry.Engine, force: true);
            return (true, aspect.ToUeAspectClass());
        }

        // Fallback for non-Osten routes or server without static Osten data
        if (!_manualSignalMaps.TryGetValue(room.Code, out var manual))
            manual = (0u, new Dictionary<SignalId, ServerSignalAspect>());
        if (clearToAuto)
            manual.Map.Remove(key);
        else
            manual.Map[key] = aspect;
        uint nextRev = unchecked(manual.Revision + 1);
        if (nextRev == 0) nextRev = 1;
        _manualSignalMaps[room.Code] = (nextRev, manual.Map);
        var entries = manual.Map
            .OrderBy(kv => kv.Key.Ribbon).ThenBy(kv => kv.Key.Id)
            .Select(kv => new SignalDirectiveEntry(kv.Key, kv.Value))
            .ToArray();
        if (entries.Length > 0)
            foreach (var peer in room.Players.Values)
                SendDirectivesToPeer(peer, nextRev, entries);
        return (true, clearToAuto ? "auto" : aspect.ToUeAspectClass());
    }

    public IReadOnlyList<SignalViolationRecord> SignalViolationsOf(string room) =>
        _interlockings.TryGetValue(room, out var e) ? e.Engine.Violations : Array.Empty<SignalViolationRecord>();

    /// <summary>Optional switch layout provider when running a dedicated server without BindSwitchHost.</summary>
    public void PublishInterlockingSwitchLayout(string room, IReadOnlyDictionary<Guid, byte> states)
    {
        _explicitSwitchLayouts[room] = new Dictionary<Guid, byte>(states);
    }

    public bool TryReserveInterlockingRoute(
        string room,
        uint net,
        int maxHops,
        out ActiveTrainRoute? route,
        out string reason,
        IReadOnlyList<int>? explicitRouteIndices = null)
    {
        route = null;
        if (!_interlockings.TryGetValue(room, out var entry))
        {
            reason = "interlocking disabled";
            return false;
        }
        var states = ResolveConfirmedSwitchLayout(room, _clock());
        if (states == null)
        {
            reason = "confirmed switch layout unavailable";
            return false;
        }
        var lead = ResolveTrainLeadPosition(room, net, states, _clock());
        if (lead == null)
        {
            reason = "train position unavailable";
            return false;
        }
        bool ok = entry.Engine.TrySetMultiSignalRoute(net, lead.Value, maxHops, states, _clock(),
            out route, out reason, explicitRouteIndices);
        if (ok && _sessions.TryGetValue(room, out var rs))
            BroadcastDirectives(rs, entry.Engine, force: true);
        return ok;
    }

    private void EnsureConfiguredInterlocking(RoomState room)
    {
        if (_config.ServerSignals && room.Route == "Osten" &&
            _stations != null && _signalCatalogue != null && _trackSections != null &&
            !_interlockings.ContainsKey(room.Code))
        {
            EnableInterlocking(room.Code, autoRoute: true, autoMaxHops: _config.AutoRouteHops);
        }
    }

    private IReadOnlyDictionary<Guid, byte>? ResolveConfirmedSwitchLayout(string room, double now)
    {
        if (_stationHosts.TryGetValue(room, out var readLayout) && readLayout != null)
        {
            var board = Board(room);
            var peers = _sessions.TryGetValue(room, out var rs) ? PeerSnapshots(rs) : Array.Empty<SwitchBoard.PeerSnapshot>();
            if (board.Status(now, peers).Ready)
            {
                var sample = readLayout();
                if (sample != null && board.HostLayout != null &&
                    board.HostLayout.AsSpan().SequenceEqual(sample.Value.Layout))
                {
                    return MergeServerSwitchOverrides(room, sample.Value.States);
                }
            }
        }
        if (_explicitSwitchLayouts.TryGetValue(room, out var explicitStates))
            return MergeServerSwitchOverrides(room, explicitStates);
        return null;
    }

    private Dictionary<Guid, byte> MergeServerSwitchOverrides(string room, IReadOnlyDictionary<Guid, byte> baseStates)
    {
        var merged = new Dictionary<Guid, byte>(baseStates);
        if (_switches.TryGetValue(room, out var overrides))
            foreach (var (guid, entry) in overrides)
                merged[guid] = entry.Position;
        return merged;
    }

    private RailPosition? ResolveTrainLeadPosition(string room, uint net, IReadOnlyDictionary<Guid, byte> states, double now)
    {
        if (_stations == null || !_trains.TryGetValue(room, out var reg) || !reg.TryGetValue(net, out var train) || !IsPresent(train))
            return null;
        var path = _stations.RouteFor(states);
        double? length = InterlockingEngine.ResolveLengthM(train.Formation, _config.ShadowTrainLengthsM);
        if (length == null) return null;

        if (_sessions.TryGetValue(room, out var rs))
        {
            var owners = rs.Players.Values.Where(p => ParseNetTag(p.Formation) == net).ToArray();
            if (owners.Length == 1 && owners[0].RailFix is { } fix &&
                now - owners[0].FixAt is >= 0 and < ProtocolConstants.FixTtlSeconds &&
                now - owners[0].StateAt is >= 0 and < ProtocolConstants.LiveTtlSeconds)
            {
                var p = owners[0];
                var head = _stations.Advance(fix.Train.ToRailPosition(), p.State.Pos0 - fix.Distance, path);
                if (head == null) return null;
                bool rev = p.State.Speed < -StopTracker.StopMps ||
                    (Math.Abs(p.State.Speed) <= StopTracker.StopMps && p.State.Reverser < 0);
                if (!rev) return head.Value;
                var tail = _stations.Advance(head.Value, -length.Value, path);
                return tail is { } t ? t with { Direction = (byte)(t.Direction ^ 1) } : null;
            }
        }
        return train.ToRailPosition();
    }

    private void UpdateInterlocking(RoomState room)
    {
        if (!_interlockings.TryGetValue(room.Code, out var entry)) return;
        if (_stations == null || _trackSections == null) return;
        double now = _clock();
        var states = ResolveConfirmedSwitchLayout(room.Code, now);
        if (states == null) return;

        var path = _stations.RouteFor(states);
        var inputs = new List<InterlockingTrainInput>();
        if (_trains.TryGetValue(room.Code, out var registry))
        {
            foreach (var train in registry.Values)
            {
                if (!IsPresent(train)) continue;
                double? length = InterlockingEngine.ResolveLengthM(train.Formation, _config.ShadowTrainLengthsM);
                if (length == null) continue;

                var owners = room.Players.Values.Where(p => ParseNetTag(p.Formation) == train.Net).ToArray();
                if (owners.Length == 1 && owners[0].RailFix is { } fix &&
                    now - owners[0].FixAt is >= 0 and < ProtocolConstants.FixTtlSeconds &&
                    now - owners[0].StateAt is >= 0 and < ProtocolConstants.LiveTtlSeconds)
                {
                    var p = owners[0];
                    var head = _stations.Advance(fix.Train.ToRailPosition(), p.State.Pos0 - fix.Distance, path);
                    if (head is { } h)
                    {
                        bool rev = p.State.Speed < -StopTracker.StopMps ||
                            (Math.Abs(p.State.Speed) <= StopTracker.StopMps && p.State.Reverser < 0);
                        inputs.Add(new InterlockingTrainInput(
                            train.Net, p.Name, train.Formation, h, length.Value, p.State.Speed, rev, ActiveDriver: true));
                    }
                }
                else if (owners.Length == 0 && !_unlocated.Contains((room.Code, train.Net)))
                {
                    var spawn = train.ToRailPosition();
                    if (_stations.IsValid(spawn))
                    {
                        inputs.Add(new InterlockingTrainInput(
                            train.Net, "", train.Formation, spawn, length.Value, 0.0, Reverse: false, ActiveDriver: false));
                    }
                }
            }
        }

        var violations = entry.Engine.Tick(now, inputs, states, room.Code, entry.AutoRoute, entry.AutoMaxHops);
        foreach (var v in violations)
        {
            _log($"[SPAD {room.Code}] net:{v.Net} driver={v.DriverName} passed RED signal {v.SignalName} " +
                 $"[{GuidWire.ToHexUpper(v.Signal.Id)[..8]}] at {Math.Abs(v.SpeedMps) * 3.6:F1} km/h (+{v.OvershootM:F1} m) — logged only");
            room.Core.NotifySignalViolation(new TrainId(v.Net), v.Signal, v.SignalName, v.SpeedMps, v.OvershootM, v.Reason);
            ProcessRoomOutput(room);
        }

        BroadcastDirectives(room, entry.Engine, force: false);
    }

    private void BroadcastDirectives(RoomState room, InterlockingEngine engine, bool force)
    {
        if (room.Players.Count == 0 || engine.Directives.Count == 0) return;
        double now = _clock();
        _lastDirectivePush.TryGetValue(room.Code, out var last);
        if (!force && last.Revision == engine.DirectivesRevision && now - last.SentAt < 1.0)
            return;

        _lastDirectivePush[room.Code] = (engine.DirectivesRevision, now);
        var entries = engine.BuildDirectiveSnapshot();
        foreach (var peer in room.Players.Values)
            SendDirectivesToPeer(peer, engine.DirectivesRevision, entries);
    }

    private void SendCurrentDirectivesToPeer(RoomState room, PeerSession peer)
    {
        if (_interlockings.TryGetValue(room.Code, out var entry) && entry.Engine.Directives.Count > 0)
        {
            var entries = entry.Engine.BuildDirectiveSnapshot();
            SendDirectivesToPeer(peer, entry.Engine.DirectivesRevision, entries);
            return;
        }
        if (_manualSignalMaps.TryGetValue(room.Code, out var manual) && manual.Map.Count > 0)
        {
            var entries = manual.Map
                .OrderBy(kv => kv.Key.Ribbon).ThenBy(kv => kv.Key.Id)
                .Select(kv => new SignalDirectiveEntry(kv.Key, kv.Value))
                .ToArray();
            SendDirectivesToPeer(peer, manual.Revision, entries);
        }
    }

    private void SendDirectivesToPeer(PeerSession peer, uint revision, SignalDirectiveEntry[] entries)
    {
        foreach (var pkt in PacketCodec.PackSignalDirectives(revision, entries, peer.Pid, peer.Token))
            _transport.Send(pkt, peer.Endpoint);
    }

    private bool IsSwitchLockedByInterlocking(string room, Guid guid, byte wantedPosition)
    {
        if (!_interlockings.TryGetValue(room, out var entry)) return false;
        var locked = entry.Engine.LockedSwitches();
        return locked.TryGetValue(guid, out byte lockedPos) && lockedPos != wantedPosition;
    }

    private void ForgetInterlockingTrain(string room, uint net)
    {
        if (_interlockings.TryGetValue(room, out var entry))
            entry.Engine.ForgetTrain(net);
    }
}
