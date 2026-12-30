using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using TswMp.Api;
using TswMp.Core;
using TswMp.Protocol;

namespace TswMp.Server;

public interface IUdpTransport
{
    void Send(byte[] data, IPEndPoint destination);
}

public sealed class SocketUdpTransport(UdpClient udp) : IUdpTransport
{
    public void Send(byte[] data, IPEndPoint destination) => udp.Send(data, data.Length, destination);
}

/// <summary>
/// Authoritative-relay UDP v2 server backed by TswMp.Core ServerRoom &amp; IServerModule plugins.
/// Speaks UDP protocol version 2, see docs/protocol.md.
/// </summary>
public sealed partial class UdpServerHost
{
    private static readonly Regex NetTagRegex = new(@"\Anet:([0-9]{1,10})\z", RegexOptions.Compiled);

    private sealed class PeerSession
    {
        public required uint Pid;
        public required uint Token;
        public required IPEndPoint Endpoint;
        public required string Name;
        public required string Formation;
        public required RoomState Room;
        public TrainStatePacket State = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, TrainMotionFlags.None);
        public double LastSeen;
        public bool Dirty;
        public double RateWindow;
        public int RateCount;
        public long LastSeq = -1;
        public double RosterAt;
        public long SignalSeq = -1;
        public double SignalAt;
        public byte[]? SignalData;
        public readonly Dictionary<PType, (long Seq, double At)> CabReports = [];
        public readonly Dictionary<uint, uint> Touched = [];
        public double PersonAt = double.NegativeInfinity;
        public ulong? SwitchPeer;
        public bool ReplayStarted;
        public ulong ReplayPermit;
        public double StateAt;
        public RailFixPacket? RailFix;
        public double FixAt;
        public bool HasMoved;
        public double MotionAt = double.NegativeInfinity;
        public readonly WireChatRoom.ReaderState Chat = new();
        public DriverLease? Lease;
        public StopTracker? StopTracker;
        public StationObservation? LatestStation;
    }

    private sealed class RoomState(string code, string route, string password, int maxPlayers, ServerRoom coreRoom)
    {
        public string Code { get; } = code;
        public string Route { get; } = route;
        public string Password { get; } = password;
        public int MaxPlayers { get; } = maxPlayers;
        public ServerRoom Core { get; } = coreRoom;
        public Dictionary<uint, PeerSession> Players { get; } = [];
        public WireChatRoom Chat { get; } = new();
        public AuthorityShadow? Shadow { get; init; }
    }

    private sealed class SharedCabRecord
    {
        public uint Revision;
        public readonly ushort[] Values;

        public SharedCabRecord()
        {
            Values = new ushort[Br146.SharedControlCount];
            Array.Fill(Values, ProtocolConstants.CabMissing);
        }
    }

    private readonly ServerConfig _config;
    private readonly IUdpTransport _transport;
    private readonly RoomManager _rooms;
    private readonly TrainSwitchStore _store;
    private readonly StationIndex? _stations;
    private readonly SignalCatalogue? _signalCatalogue;
    private readonly TrackSectionIndex? _trackSections;
    private readonly PassengerGeometry? _passengerGeometry;
    private readonly Action<string> _log;
    private readonly Func<double> _clock;

    private readonly Dictionary<string, RoomState> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<IPEndPoint, PeerSession> _byEndpoint = [];
    private readonly Dictionary<uint, PeerSession> _byId = [];
    private readonly Dictionary<string, Dictionary<uint, WireTrain>> _trains;
    private readonly Dictionary<string, Dictionary<Guid, WireSwitchEntry>> _switches;
    private readonly Dictionary<string, SwitchBoard> _boards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<uint, SharedCabRecord>> _sharedCabs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AuthorityBoard> _authorities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (Dictionary<Guid, byte> States, Dictionary<Guid, uint> Revisions, Dictionary<string, uint?> OccupiedBlocks, double SnapshotAt)> _authoritySnapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<(byte[] Layout, Dictionary<Guid, byte> States)?>?> _stationHosts = new(StringComparer.Ordinal);
    private (byte[] Layout, Dictionary<(string Node, Guid InRibbon), Guid> Route)? _stationCache;
    private readonly Dictionary<ulong, uint> _personNumbers = [];
    private uint _nextPid = 1;

    public RoomManager RoomManager => _rooms;
    public StationIndex? Stations => _stations;
    public SignalCatalogue? SignalCatalogue => _signalCatalogue;
    public TrackSectionIndex? TrackSections => _trackSections;
    public PassengerGeometry? PassengerGeometry => _passengerGeometry;
    public IReadOnlyDictionary<string, AuthorityBoard> Authorities => _authorities;

    public void BindSwitchHost(
        string room,
        ulong node,
        Func<IReadOnlyList<Guid>?> readIds,
        Func<(byte[] Layout, Dictionary<Guid, byte> States)?>? readLayout = null)
    {
        Board(room).BindHost(node, readIds);
        _stationHosts[room] = readLayout;
    }

    public AuthorityBoard EnableAuthority(string room)
    {
        if (string.IsNullOrEmpty(room)) throw new ArgumentException("empty room", nameof(room));
        if (!_authorities.TryGetValue(room, out var board))
            _authorities[room] = board = new AuthorityBoard();
        return board;
    }

    public void PublishAuthoritySnapshot(
        string room,
        IReadOnlyDictionary<Guid, byte> switchStates,
        IReadOnlyDictionary<Guid, uint> switchRevisions,
        IReadOnlyDictionary<string, uint?> occupiedBlocks,
        double? at = null)
    {
        if (!_authorities.ContainsKey(room))
            throw new InvalidOperationException("movement authority is not enabled for this room");
        double now = at ?? _clock();
        if (!double.IsFinite(now))
            throw new ArgumentException("invalid authority snapshot time", nameof(at));
        _authoritySnapshots[room] = (
            new Dictionary<Guid, byte>(switchStates),
            new Dictionary<Guid, uint>(switchRevisions),
            new Dictionary<string, uint?>(occupiedBlocks, StringComparer.Ordinal),
            now);
    }

    public AuthorityResult GrantAuthority(
        string room,
        uint net,
        SignalId signalKey,
        int routeIndex,
        RailPosition startPoint,
        double startM,
        double speedMps,
        int travelSign,
        double lease = 2.0,
        bool enabled = true)
    {
        if (!_authorities.TryGetValue(room, out var board) ||
            !_authoritySnapshots.TryGetValue(room, out var snapshot) ||
            _signalCatalogue == null || _stations == null)
            return new AuthorityResult(AuthorityDecision.Hold, "dispatcher snapshot unavailable");

        if (!_stations.IsValid(startPoint) || !double.IsFinite(startM) || !double.IsFinite(speedMps) ||
            Math.Abs(speedMps) > 120.0 || travelSign is not (-1 or 1))
            return new AuthorityResult(AuthorityDecision.Hold, "invalid movement origin");

        var signal = _signalCatalogue.GetSignal(signalKey);
        if (signal == null || !_signalCatalogue.RoutesFrom(signal).TryGetValue(routeIndex, out var route) || !route.Enabled)
            return new AuthorityResult(AuthorityDecision.Hold, "signal route is not catalogued or enabled");

        var turnoutPath = _stations.RouteFor(snapshot.States);
        var ahead = _signalCatalogue.NextSignal(startPoint, turnoutPath, 10000.0);
        if (ahead == null || ahead.Signal.Key != signal.Key)
            return new AuthorityResult(AuthorityDecision.Hold, "requested signal is not the next confirmed signal");

        var matches = _signalCatalogue.CompatibleRoutes(signal, snapshot.States);
        int matchIdx = matches.FindIndex(m => m.Route.Index == routeIndex);
        if (matchIdx < 0)
            return new AuthorityResult(AuthorityDecision.Hold, "route does not match confirmed turnout path");

        double brakingMargin = AuthorityBoard.BrakingMargin(speedMps);
        double stopDistance = ahead.DistanceM - brakingMargin;
        if (stopDistance <= 0)
            return new AuthorityResult(AuthorityDecision.Hold, "too close to signal for safe grant");

        double stopM = startM + travelSign * stopDistance;
        return board.Grant(
            net, signal.Key, routeIndex, startM, stopM, travelSign,
            route.Sections, matches[matchIdx].RequiredSwitches,
            snapshot.States, snapshot.Revisions, snapshot.OccupiedBlocks,
            snapshot.SnapshotAt, _clock(), lease, enabled);
    }

    public StationObservation? StationStatus(string room, uint net)
    {
        var p = FindStationDriver(room, net);
        if (p?.LatestStation is not { } obs || _stations == null) return null;
        double now = _clock();
        if (now - obs.TimeSeconds is < 0 or >= ProtocolConstants.LiveTtlSeconds ||
            now - p.FixAt is < 0 or >= ProtocolConstants.FixTtlSeconds)
            return null;
        if (obs.Ahead == null)
        {
            var route = StationRoute(room);
            if (route != null)
            {
                bool reverse = p.State.Speed < -StopTracker.StopMps;
                return obs with { Ahead = _stations.NextPlatform(obs.Point, reverse, route: route) };
            }
        }
        return obs;
    }

    public CarPlatformPosition[]? PassengerStatus(string room, uint net)
    {
        if (_passengerGeometry == null || _stations == null) return null;
        if (!_trains.TryGetValue(room, out var map) || !map.TryGetValue(net, out var train) || train.Formation != Br422.Formation)
            return null;
        var obs = StationStatus(room, net);
        return obs != null ? _passengerGeometry.Positions(_stations, obs.Point) : null;
    }

    private PeerSession? FindStationDriver(string room, uint net)
    {
        if (!_sessions.TryGetValue(room, out var rs) || rs.Route != "Osten" ||
            !_trains.TryGetValue(room, out var map) || !map.TryGetValue(net, out var train) ||
            train.Formation is ProtocolConstants.GoneFormation or ProtocolConstants.ClearFormation)
            return null;
        string tag = $"net:{net}";
        var owners = rs.Players.Values.Where(pl => pl.Formation.Split('|', 2)[0] == tag).ToList();
        if (owners.Count != 1) return null;
        var driver = owners[0];
        if (driver.SwitchPeer == 0 || driver.RailFix == null || driver.RailFix.Train.Net != net ||
            driver.RailFix.Train.Formation != train.Formation)
            return null;
        return driver;
    }

    private Dictionary<(string Node, Guid InRibbon), Guid>? StationRoute(string room)
    {
        if (!_stationHosts.TryGetValue(room, out var readLayout) || readLayout == null || _stations == null)
            return null;
        var peers = _sessions.TryGetValue(room, out var rs) ? PeerSnapshots(rs) : Array.Empty<SwitchBoard.PeerSnapshot>();
        var board = Board(room);
        if (!board.Status(_clock(), peers).Ready) return null;
        var sample = readLayout();
        if (sample == null || board.HostLayout == null || !board.HostLayout.AsSpan().SequenceEqual(sample.Value.Layout))
            return null;
        if (_stationCache == null || !_stationCache.Value.Layout.AsSpan().SequenceEqual(sample.Value.Layout))
            _stationCache = (sample.Value.Layout, _stations.RouteFor(sample.Value.States));
        return _stationCache.Value.Route;
    }

    public int KeptTrainCount(string room) =>
        _trains.TryGetValue(room, out var map)
            ? map.Values.Count(t => t.Formation is not (ProtocolConstants.GoneFormation or ProtocolConstants.ClearFormation))
            : 0;

    public UdpServerHost(
        ServerConfig config,
        IUdpTransport transport,
        RoomManager? rooms = null,
        StationIndex? stations = null,
        Action<string>? log = null,
        Func<double>? clock = null,
        SignalCatalogue? signalCatalogue = null,
        PassengerGeometry? passengerGeometry = null,
        TrackSectionIndex? trackSectionIndex = null)
    {
        _config = config;
        _transport = transport;
        _log = log ?? (_ => { });
        _clock = clock ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        _stations = stations;
        _signalCatalogue = signalCatalogue;
        _trackSections = trackSectionIndex;
        _passengerGeometry = passengerGeometry;
        _store = new TrainSwitchStore(config.TrainsStorePath);
        _trains = _store.LoadTrains(w => _log("WARN: " + w));
        _switches = _store.LoadSwitches(w => _log("WARN: " + w));

        IModuleStorageFactory storage = !string.IsNullOrWhiteSpace(config.StorageDirectory)
            ? new FileModuleStorageFactory(config.StorageDirectory)
            : new InMemoryModuleStorageFactory();
        _rooms = rooms ?? new RoomManager(storage);
        if (config.AuthorityShadow)
        {
            // A saved spawn carries no proof of the last position before shutdown.
            foreach (var (room, trains) in _trains)
                foreach (var train in trains.Values)
                    if (IsPresent(train)) _unlocated.Add((room, train.Net));
            if (config.EnableBuiltInHelp)
                _rooms.AddModuleFactory(() => new ShadowRouteModule(_signalCatalogue));
        }
        if (config.EnableBuiltInHelp && _signalCatalogue != null)
            _rooms.AddModuleFactory(() => new SignalDispatchModule(_signalCatalogue, config.SignalDispatchPermission));
    }

    public void HandleDatagram(ReadOnlyMemory<byte> data, IPEndPoint remote)
    {
        WirePacket pkt;
        try { pkt = PacketCodec.Parse(data); }
        catch (FormatException) { return; }

        if (pkt.Version != ProtocolConstants.Version)
        {
            _transport.Send(PacketCodec.PackError(ErrCode.BadVersion, $"server v{ProtocolConstants.Version}"), remote);
            return;
        }

        try
        {
            if (pkt.Type == PType.Hello) { OnHello(pkt, remote); return; }
            if (pkt.Type is PType.TrainPut or PType.TrainList) { OnTrains(pkt, remote); return; }
            if (pkt.Type is PType.SwitchPut or PType.SwitchList or PType.SwitchWatch or PType.SwitchCompare)
            {
                OnSwitches(pkt, remote);
                return;
            }

            var player = Authenticate(pkt, remote);
            if (player == null)
            {
                _transport.Send(PacketCodec.PackError(ErrCode.NotJoined), remote);
                return;
            }
            player.LastSeen = _clock();

            switch (pkt.Type)
            {
                case PType.State: OnState(player, pkt); break;
                case PType.SignalReport: OnSignals(player, pkt); break;
                case PType.CabReport:
                case PType.PassengerReport:
                case PType.LightReport:
                case PType.DestinationReport:
                case PType.CabDoorReport:
                case PType.CabVisualReport:
                    OnCabOrEquipment(player, pkt); break;
                case PType.CabTouch: OnTouch(player, pkt); break;
                case PType.Person: OnPerson(player, pkt); break;
                case PType.ChatSync: OnChat(player, pkt); break;
                case PType.SwitchGate: OnGate(player, pkt); break;
                case PType.RailFix: OnFix(player, pkt); break;
                case PType.LiveQuery: OnLive(player, pkt); break;
                case PType.Ping: OnPing(player, pkt); break;
                case PType.Bye: RemovePeer(player, "bye", LeaveReason.Bye); break;
            }
        }
        catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            _transport.Send(PacketCodec.PackError(ErrCode.BadPacket), remote);
        }
    }

    public void Tick()
    {
        BroadcastSnapshots();
        ReapTimedOut();
        foreach (var roomState in _sessions.Values.ToArray())
        {
            SyncGateToRoom(roomState);
            roomState.Core.Advance();
            ProcessRoomOutput(roomState);
            if (roomState.Shadow != null) UpdateShadow(roomState, roomState.Shadow);
            UpdateInterlocking(roomState);
        }
    }

    public void Stop()
    {
        foreach (var roomState in _sessions.Values.ToArray())
        {
            roomState.Core.Stop();
            ProcessRoomOutput(roomState);
        }
        _store.SaveTrains(_trains, w => _log("WARN: " + w));
        _store.SaveSwitches(_switches, w => _log("WARN: " + w));
    }

    public (object All, Dictionary<string, object> ByRoom) BuildStatusCache()
    {
        var all = new List<object>(_sessions.Count);
        var byRoom = new Dictionary<string, object>(_sessions.Count, StringComparer.Ordinal);
        foreach (var r in _sessions.Values)
        {
            var entry = BuildRoomSnapshot(r);
            all.Add(entry);
            byRoom[r.Code] = entry;
        }
        return (all.ToArray(), byRoom);
    }

    public object BuildStatusSnapshot(string? roomName = null)
    {
        var (all, byRoom) = BuildStatusCache();
        if (roomName == null) return all;
        return byRoom.TryGetValue(roomName, out var one) ? new[] { one } : Array.Empty<object>();
    }

    private object BuildRoomSnapshot(RoomState r) => new
    {
        name = r.Code,
        route = r.Route,
        tick = r.Core.Tick,
        maxPlayers = r.MaxPlayers,
        gate = r.Core.GateStatus,
        environment = r.Core.Environment,
        players = r.Core.Players.Values.Select(p => new
        {
            id = p.Id.Value,
            name = p.Name,
            peerId = p.PeerId?.Value,
            isSpectator = p.IsSpectator,
            formationTag = p.FormationTag,
            person = p.Person,
        }).ToArray(),
        trains = r.Core.Trains.Values.Select(t => new
        {
            id = t.Id.Value,
            formation = t.Formation,
            spawn = t.Spawn,
            driverId = t.Driver?.Value,
            motion = t.Motion,
            station = t.Station,
            passengerDoorsOpen = t.PassengerDoors?.Doors.Count(d => d.IsOpen) ?? 0,
            destinations = t.Destinations?.Cars,
        }).ToArray(),
        switchesCount = r.Core.Switches.Count,
        signalsCount = r.Core.Signals.Count,
        authorityShadow = r.Shadow?.Latest,
        serverSignals = _interlockings.TryGetValue(r.Code, out var il)
            ? il.Engine.Directives.ToDictionary(kv => $"{GuidWire.ToHexUpper(kv.Key.Ribbon)}/{GuidWire.ToHexUpper(kv.Key.Id)}", kv => kv.Value.ToUeAspectClass())
            : null,
        activeRoutes = _interlockings.TryGetValue(r.Code, out var il2)
            ? il2.Engine.ActiveRoutes.Values.Select(rt => new
            {
                net = rt.Net,
                hops = rt.Hops.Select(h => new
                {
                    entry = h.EntrySignalName,
                    exit = h.ExitSignalName,
                    routeIndex = h.RouteIndex,
                    aspect = h.ClearedAspect.ToUeAspectClass(),
                    passed = h.SignalPassed,
                    cleared = h.IsFullyCleared,
                }).ToArray(),
            }).ToArray()
            : null,
        violations = _interlockings.TryGetValue(r.Code, out var il3)
            ? il3.Engine.Violations.Select(v => new
            {
                at = v.AtSeconds,
                net = v.Net,
                driver = v.DriverName,
                signal = v.SignalName,
                speedKmh = Math.Round(Math.Abs(v.SpeedMps) * 3.6, 1),
                overshootM = Math.Round(v.OvershootM, 2),
                reason = v.Reason,
            }).ToArray()
            : null,
    };

    // ---------- auth & helpers ----------

    private PeerSession? Authenticate(WirePacket pkt, IPEndPoint remote)
    {
        if (!pkt.PlayerId.HasValue || !_byId.TryGetValue(pkt.PlayerId.Value, out var p)) return null;
        if (p.Token != pkt.Token || !p.Endpoint.Equals(remote)) return null;
        return p;
    }

    private SwitchBoard Board(string room)
    {
        if (!_boards.TryGetValue(room, out var b))
            _boards[room] = b = new SwitchBoard(_config.MaxPlayers, _config.MinSwitchPeers);
        return b;
    }

    private SwitchBoard.PeerSnapshot[] PeerSnapshots(RoomState room) =>
        room.Players.Values.Select(p => new SwitchBoard.PeerSnapshot(
            p.SwitchPeer, p.Formation, p.ReplayStarted, p.LastSeq, p.StateAt, p.MotionAt, p.State.Speed)).ToArray();

    private RoomState GetOrCreateRoom(string code, string route, string password)
    {
        if (_sessions.TryGetValue(code, out var existing)) return existing;
        var info = new RoomInfo(code, route, _config.MaxPlayers, _config.MaxTrains, _config.TickRate);
        var core = _rooms.GetOrCreate(info);

        // Hydrate persisted trains & switches into the new ServerRoom.
        if (_trains.TryGetValue(code, out var persistedTrains))
        {
            foreach (var t in persistedTrains.Values)
                if (t.Formation is not (ProtocolConstants.GoneFormation or ProtocolConstants.ClearFormation))
                    core.RegisterTrain(new TrainId(t.Net), t.Formation, t.ToRailPosition());
        }
        if (_switches.TryGetValue(code, out var persistedSwitches))
        {
            foreach (var (guid, entry) in persistedSwitches)
                core.ObserveSwitch(new SwitchState(guid, entry.Position, entry.Revision));
        }

        var state = new RoomState(code, route, password, _config.MaxPlayers, core)
        {
            Shadow = _config.AuthorityShadow && route == "Osten" ? new AuthorityShadow() : null,
        };
        _sessions[code] = state;
        ProcessRoomOutput(state);
        _log($"session {code} created (route={route})");
        return state;
    }

    private static uint? ParseNetTag(string formation)
    {
        string tag = formation.Split('|', 2)[0];
        var m = NetTagRegex.Match(tag);
        return m.Success && uint.TryParse(m.Groups[1].Value, out uint net) ? net : null;
    }

    private void SyncGateToRoom(RoomState room)
    {
        var wire = Board(room.Code).Status(_clock(), PeerSnapshots(room));
        room.Core.SetGateStatus(wire.ToApiStatus());
    }

    // ---------- packet handlers ----------

    private void OnHello(WirePacket pkt, IPEndPoint remote)
    {
        var h = PacketCodec.UnpackHello(pkt.Payload.Span);
        if (_byEndpoint.TryGetValue(remote, out var existing))
        {
            SendWelcome(existing);
            return;
        }
        string name = h.Name.Trim();
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(h.Session))
        {
            _transport.Send(PacketCodec.PackError(ErrCode.BadName, "name/session required"), remote);
            return;
        }
        string expectedPassword = _config.RoomPassword;
        if (_sessions.TryGetValue(h.Session, out var existingRoom))
        {
            if (existingRoom.Route != h.Route)
            {
                _transport.Send(PacketCodec.PackError(ErrCode.RouteMismatch, $"session route: {existingRoom.Route}"), remote);
                return;
            }
            if (!string.IsNullOrEmpty(existingRoom.Password) && existingRoom.Password != h.Password)
            {
                _transport.Send(PacketCodec.PackError(ErrCode.BadPacket, "wrong password"), remote);
                return;
            }
            if (existingRoom.Players.Count >= existingRoom.MaxPlayers)
            {
                _transport.Send(PacketCodec.PackError(ErrCode.SessionFull), remote);
                return;
            }
        }
        else if (!string.IsNullOrEmpty(expectedPassword) && expectedPassword != h.Password)
        {
            _transport.Send(PacketCodec.PackError(ErrCode.BadPacket, "wrong password"), remote);
            return;
        }

        var room = GetOrCreateRoom(h.Session, h.Route, string.IsNullOrEmpty(expectedPassword) ? h.Password : expectedPassword);
        EnsureConfiguredInterlocking(room);
        uint pid = _nextPid++;
        uint token = NextToken();
        double now = _clock();

        var peer = new PeerSession
        {
            Pid = pid,
            Token = token,
            Endpoint = remote,
            Name = name,
            Formation = h.Formation,
            Room = room,
            LastSeen = now,
            SwitchPeer = h.SwitchPeer,
        };
        if (h.SwitchPeer is > 0) Board(h.Session).Require(h.SwitchPeer.Value);

        room.Players[pid] = peer;
        room.Chat.Join(pid, name, peer.Chat);
        _byEndpoint[remote] = peer;
        _byId[pid] = peer;

        bool isSpectator = h.Formation == "spectator|none";
        var perms = _config.ResolvePermissions(name, h.SwitchPeer);
        room.Core.Join(new PlayerId(pid), name, h.SwitchPeer is > 0 ? new PeerId(h.SwitchPeer.Value) : null,
            isSpectator, h.Formation, perms);

        // Claim driver lease in ServerRoom if player joined already seated in a known net train.
        if (ParseNetTag(h.Formation) is { } netId && room.Core.Trains.ContainsKey(new TrainId(netId)))
            peer.Lease = room.Core.ClaimDriver(new PlayerId(pid), new TrainId(netId));

        ProcessRoomOutput(room);
        _log($"join: {name} (#{pid}) {remote} session={room.Code}");
        SendWelcome(peer);
        SendCurrentDirectivesToPeer(room, peer);

        foreach (var o in room.Players.Values)
        {
            if (o == peer) continue;
            _transport.Send(PacketCodec.Build(PType.PlayerInfo,
                PacketCodec.PackPlayerInfo(o.Pid, o.Name, o.Formation, true), peer.Pid, peer.Token), peer.Endpoint);
            _transport.Send(PacketCodec.Build(PType.PlayerInfo,
                PacketCodec.PackPlayerInfo(peer.Pid, peer.Name, peer.Formation, true), o.Pid, o.Token), o.Endpoint);
        }
    }

    private void SendWelcome(PeerSession p) =>
        _transport.Send(PacketCodec.PackWelcome(p.Pid, p.Token, (byte)_config.TickRate,
            (byte)p.Room.Players.Count, p.Room.Code), p.Endpoint);

    private void OnChat(PeerSession p, WirePacket pkt)
    {
        var ask = PacketCodec.UnpackChatAsk(pkt.Payload.Span);
        var page = p.Room.Chat.HandleSync(
            p.Pid, p.Name, p.Chat, (byte)p.Room.Players.Count, (byte)p.Room.MaxPlayers, ask, _clock(),
            cleaned =>
            {
                if (cleaned.StartsWith('/'))
                {
                    var result = p.Room.Core.Execute(new PlayerId(p.Pid), cleaned);
                    ProcessRoomOutput(p.Room);
                    if (result == CommandResult.UnknownCommand)
                        p.Room.Chat.AddPrivate(p.Pid, "Server", "Неизвестная команда. Введите /help.");
                    else if (result == CommandResult.Denied)
                        p.Room.Chat.AddPrivate(p.Pid, "Server", "Недостаточно прав для этой команды.");
                    else if (result == CommandResult.Invalid)
                        p.Room.Chat.AddPrivate(p.Pid, "Server", "Неверный формат команды.");
                    return false; // slash commands are never echoed to public chat
                }
                bool allowed = p.Room.Core.ReceiveChat(new PlayerId(p.Pid), cleaned);
                ProcessRoomOutput(p.Room);
                return allowed;
            });
        if (page != null)
            _transport.Send(PacketCodec.Build(PType.ChatPage, PacketCodec.PackChatPage(page), p.Pid, p.Token), p.Endpoint);
    }

    private void OnState(PeerSession p, WirePacket pkt)
    {
        double now = _clock();
        if (now - p.RateWindow >= 1.0) { p.RateWindow = now; p.RateCount = 0; }
        if (++p.RateCount > _config.MaxStateRatePerSecond) return;

        var st = PacketCodec.UnpackTrainState(pkt.Payload.Span);
        if (p.LastSeq >= 0 && !Newer(st.Seq, (uint)p.LastSeq)) return;
        if (!(MathF.Abs(st.Speed) <= 120f) ||
            !double.IsFinite(st.Pos0) || !double.IsFinite(st.Pos1) || !double.IsFinite(st.Pos2))
            return;

        // Fail-closed movement authority enforcement
        bool moving = MathF.Abs(st.Speed) >= 0.02f || (p.LastSeq >= 0 && Math.Abs(st.Pos0 - p.State.Pos0) > 0.01);
        if (_authorities.TryGetValue(p.Room.Code, out var authBoard) && moving)
        {
            var fParts = p.Formation.Split('|', 2);
            string driverTag = fParts[0];
            string driverModel = fParts.Length > 1 ? fParts[1] : "";
            uint? authNet = ParseNetTag(p.Formation);
            WireTrain? authTrain = authNet.HasValue && _trains.TryGetValue(p.Room.Code, out var roomTrainsMap) &&
                roomTrainsMap.TryGetValue(authNet.Value, out var foundTrain)
                ? foundTrain
                : null;
            int ownerCount = p.Room.Players.Values.Count(q => q.Formation.Split('|', 2)[0] == driverTag);
            bool modelMatches = authTrain != null && (
                driverModel == authTrain.Formation ||
                (authTrain.Formation == Br146.Formation && driverModel == Br146.ModelClass) ||
                (authTrain.Formation == Br422.Formation && driverModel == Br422.ModelClass));

            AuthorityResult verdict;
            if (authTrain == null || authTrain.Formation is ProtocolConstants.GoneFormation or ProtocolConstants.ClearFormation ||
                !modelMatches || ownerCount != 1)
            {
                verdict = new AuthorityResult(AuthorityDecision.Hold, "train ownership is unknown or conflicting");
            }
            else if (!_authoritySnapshots.TryGetValue(p.Room.Code, out var snap))
            {
                verdict = new AuthorityResult(AuthorityDecision.Hold, "dispatcher snapshot unavailable");
            }
            else
            {
                verdict = authBoard.Check(authNet!.Value, st.Pos0, now, snap.States, snap.Revisions, snap.OccupiedBlocks, snap.SnapshotAt);
            }

            if (verdict.Decision != AuthorityDecision.Allow)
            {
                _transport.Send(PacketCodec.PackError(ErrCode.AuthorityHold, verdict.Reason), p.Endpoint);
                if (verdict.Decision == AuthorityDecision.Violation)
                    _log($"WARN: movement rejected past stop boundary room={p.Room.Code} player={p.Pid} net={(authNet?.ToString() ?? "?")} pos={st.Pos0:F3}");
                return;
            }
        }

        // Replay departure gate check
        if (p.Room.Route == "Osten" && p.SwitchPeer == 0 && !p.ReplayStarted &&
            (st.Speed != 0 || (p.LastSeq >= 0 && st.Pos0 != p.State.Pos0)))
        {
            bool permitMatch = p.ReplayPermit != 0 &&
                pkt.Payload.Length == ProtocolConstants.StateSize + 8 &&
                BinaryPrimitives.ReadUInt64LittleEndian(pkt.Payload.Span.Slice(ProtocolConstants.StateSize, 8)) == p.ReplayPermit;
            if (!permitMatch || !Board(p.Room.Code).Status(now, PeerSnapshots(p.Room)).Ready)
            {
                p.ReplayPermit = 0;
                _transport.Send(PacketCodec.PackError(ErrCode.SwitchHold, "switches not confirmed"), p.Endpoint);
                return;
            }
            p.ReplayStarted = true;
        }

        if (p.SwitchPeer == 0 && p.LastSeq < 0 && st.Speed == 0 && ParseNetTag(p.Formation) is { } rNet)
        {
            if (_trains.TryGetValue(p.Room.Code, out var roomTrains) &&
                roomTrains.TryGetValue(rNet, out var t) &&
                t.Formation is not (ProtocolConstants.GoneFormation or ProtocolConstants.ClearFormation))
            {
                p.RailFix = new RailFixPacket(t, st.Seq, st.Pos0);
                p.FixAt = now;
            }
        }

        bool displaced = p.LastSeq >= 0 && Math.Abs(st.Pos0 - p.State.Pos0) > 0.01;
        if (MathF.Abs(st.Speed) >= 0.02f || displaced) p.MotionAt = now;
        if (MathF.Abs(st.Speed) >= 0.05f || displaced) p.HasMoved = true;
        p.StateAt = now;
        p.LastSeq = st.Seq;
        p.State = st;
        p.Dirty = true;

        // Ensure lease if train was registered after HELLO
        if (p.Lease == null && ParseNetTag(p.Formation) is { } net && p.Room.Core.Trains.ContainsKey(new TrainId(net)))
            p.Lease = p.Room.Core.ClaimDriver(new PlayerId(p.Pid), new TrainId(net));

        if (p.Lease is { } lease)
        {
            GeoPosition? geo = st.Pos1 is >= -90 and <= 90 && st.Pos2 is >= -180 and <= 180 && (st.Pos1 != 0 || st.Pos2 != 0)
                ? new GeoPosition(st.Pos1, st.Pos2)
                : null;
            RailPosition? rail = p.RailFix?.Train.ToRailPosition();
            p.Room.Core.ReportMotion(lease, new TrainMotion(
                st.Seq, st.Pos0, st.Speed, rail, geo, st.TimeMs, st.Flags, st.Throttle, st.Brake, st.Reverser));
            ObserveStation(p, now);
            ProcessRoomOutput(p.Room);
        }
    }

    private void ObserveStation(PeerSession p, double now)
    {
        if (_stations == null || p.RailFix == null || p.SwitchPeer == 0 || p.Room.Route != "Osten") return;
        var fix = p.RailFix;
        var trainId = new TrainId(fix.Train.Net);
        if (p.Lease?.TrainId != trainId) return;

        p.StopTracker ??= new StopTracker();
        double fixAge = now - p.FixAt;
        if (fixAge is >= 0 and < ProtocolConstants.FixTtlSeconds &&
            _stations.IsValid(fix.Train.ToRailPosition()) &&
            Math.Abs(p.State.Pos0 - fix.Distance) <= 400)
        {
            var point = _stations.Advance(fix.Train.ToRailPosition(), p.State.Pos0 - fix.Distance);
            if (point is { } pt)
            {
                var here = _stations.At(pt);
                var ahead = _stations.NextPlatform(pt, reverse: p.State.Speed < -StopTracker.StopMps);
                p.LatestStation = new StationObservation(now, pt, here, ahead);
                var ev = p.StopTracker.Update(now, p.State.Speed, here?.Platform.Marker);
                p.Room.Core.ReportStationState(trainId, new TrainStationState(pt, here, ahead, p.StopTracker.ArrivedMarker != null));
                if (ev is { } stopEv && _stations.PlatformsByMarker.TryGetValue(stopEv.PlatformMarker, out var plat))
                {
                    if (stopEv.IsArrival)
                        p.Room.Core.NotifyPlatformArrival(trainId, plat, here?.Side ?? PlatformSide.Right);
                    else
                        p.Room.Core.NotifyPlatformDeparture(trainId, plat);
                }
                return;
            }
        }
        p.LatestStation = null;
        p.StopTracker.Update(now, p.State.Speed, null, valid: false);
    }

    private void OnCabOrEquipment(PeerSession p, WirePacket pkt)
    {
        double now = _clock();
        if (p.SwitchPeer is null or 0 || p.LastSeq < 0 || now - p.StateAt >= ProtocolConstants.LiveTtlSeconds) return;
        if (p.CabReports.TryGetValue(pkt.Type, out var prev) && now - prev.At < 0.12) return;

        if (pkt.Type != PType.CabReport && (p.Room.Route != "Osten" || (p.State.Flags & TrainMotionFlags.OnFoot) != 0))
            return;

        uint seq, net;
        string expectedModel, expectedForm;
        PType replyType;
        Action<DriverLease>? applyCore = null;
        bool blockPassenger = false;

        switch (pkt.Type)
        {
            case PType.CabReport:
                var (cSeq, cNet, cVals) = PacketCodec.UnpackBr146Cab(pkt.Payload.Span);
                seq = cSeq; net = cNet; expectedModel = Br146.Formation;
                expectedForm = $"net:{net}|{Br146.ModelClass}"; replyType = PType.CabState;
                applyCore = lease => p.Room.Core.ReportDriverCab(lease, PacketCodec.ToBr146CabState(cSeq, cVals, shared: false));
                break;
            case PType.PassengerReport:
                var (pSeq, pNet, pSnap, allSecured) = PacketCodec.UnpackBr422PassengerDoors(pkt.Payload.Span);
                seq = pSeq; net = pNet; expectedModel = Br422.Formation;
                expectedForm = $"net:{net}|{Br422.ModelClass}"; replyType = PType.PassengerState;
                blockPassenger = now - p.MotionAt < 0.5 && !allSecured;
                applyCore = lease => p.Room.Core.ReportPassengerDoors(lease, pSnap);
                break;
            case PType.LightReport:
                var (lSeq, lNet, lState) = PacketCodec.UnpackBr422Lights(pkt.Payload.Span);
                seq = lSeq; net = lNet; expectedModel = Br422.Formation;
                expectedForm = $"net:{net}|{Br422.ModelClass}"; replyType = PType.LightState;
                applyCore = lease => p.Room.Core.ReportExteriorLights(lease, lState);
                break;
            case PType.DestinationReport:
                var (dSeq, dNet, dState) = PacketCodec.UnpackBr422Destinations(pkt.Payload.Span);
                seq = dSeq; net = dNet; expectedModel = Br422.Formation;
                expectedForm = $"net:{net}|{Br422.ModelClass}"; replyType = PType.DestinationState;
                applyCore = lease => p.Room.Core.ReportDestinations(lease, dState);
                break;
            case PType.CabDoorReport:
                var (cdSeq, cdNet, cdSnap) = PacketCodec.UnpackBr422CabDoors(pkt.Payload.Span);
                seq = cdSeq; net = cdNet; expectedModel = Br422.Formation;
                expectedForm = $"net:{net}|{Br422.ModelClass}"; replyType = PType.CabDoorState;
                applyCore = lease => p.Room.Core.ReportCabDoors(lease, cdSnap);
                break;
            case PType.CabVisualReport:
                var (vSeq, vNet, vState) = PacketCodec.UnpackBr422Visuals(pkt.Payload.Span);
                seq = vSeq; net = vNet; expectedModel = Br422.Formation;
                expectedForm = $"net:{net}|{Br422.ModelClass}"; replyType = PType.CabVisualState;
                applyCore = lease => p.Room.Core.ReportDriverCab(lease, vState);
                break;
            default:
                return;
        }

        if (!_trains.TryGetValue(p.Room.Code, out var roomTrains) ||
            !roomTrains.TryGetValue(net, out var train) ||
            train.Formation != expectedModel || p.Formation != expectedForm ||
            unchecked((uint)p.LastSeq - seq) > 10 ||
            (p.CabReports.TryGetValue(pkt.Type, out var last) && last.Seq >= 0 && !Newer(seq, (uint)last.Seq)))
            return;

        string tag = $"net:{net}";
        if (p.Room.Players.Values.Any(q => q != p && q.Formation.Split('|', 2)[0] == tag))
            return;

        p.CabReports[pkt.Type] = (seq, now);
        if (blockPassenger) return;

        if (p.Lease is { } lease && lease.TrainId.Value == net)
        {
            applyCore?.Invoke(lease);
            ProcessRoomOutput(p.Room);
        }

        var data = PacketCodec.PrependSource(p.Pid, pkt.Payload.Span);
        foreach (var other in p.Room.Players.Values)
            if (other != p && other.SwitchPeer is > 0)
                _transport.Send(PacketCodec.Build(replyType, data, other.Pid, other.Token), other.Endpoint);
    }

    private void OnTouch(PeerSession p, WirePacket pkt)
    {
        var touch = PacketCodec.UnpackCabTouch(pkt.Payload.Span);
        string room = p.Room.Code;
        if (p.SwitchPeer is null or 0 || !_trains.TryGetValue(room, out var rt) ||
            !rt.TryGetValue(touch.Net, out var train) || train.Formation != Br146.Formation)
            return;

        var roomCabs = _sharedCabs.TryGetValue(room, out var map) ? map : _sharedCabs[room] = [];
        if (!roomCabs.TryGetValue(touch.Net, out var shared))
            roomCabs[touch.Net] = shared = new SharedCabRecord();

        uint prevNum = p.Touched.GetValueOrDefault(touch.Net);
        bool fresh = touch.Number != 0 && touch.Changes.Count > 0 && Newer(touch.Number, prevNum);
        if (fresh) p.Touched[touch.Net] = touch.Number;

        Dictionary<byte, ushort> apply = touch.Changes;
        if (touch.Changes.Count > 0 && touch.Number == 0)
            apply = touch.Changes.Where(kv => shared.Values[kv.Key] == ProtocolConstants.CabMissing)
                .ToDictionary(kv => kv.Key, kv => kv.Value);

        bool changed = false;
        if (apply.Count > 0 && (fresh || touch.Number == 0))
        {
            foreach (var (idx, val) in apply)
            {
                if (val != ProtocolConstants.CabMissing && shared.Values[idx] != val)
                {
                    shared.Values[idx] = val;
                    changed = true;
                }
            }
            if (changed)
            {
                shared.Revision++;
                p.Room.Core.ObserveSharedCab(new TrainId(touch.Net),
                    PacketCodec.ToBr146CabState(shared.Revision, shared.Values, shared: true));
                ProcessRoomOutput(p.Room);
            }
        }

        foreach (var q in p.Room.Players.Values)
        {
            if (q == p || (changed && q.SwitchPeer is > 0))
            {
                var body = PacketCodec.PackCabShared(touch.Net, shared.Revision, q.Touched.GetValueOrDefault(touch.Net), shared.Values);
                _transport.Send(PacketCodec.Build(PType.CabShared, body, q.Pid, q.Token), q.Endpoint);
            }
        }
    }

    private void OnPerson(PeerSession p, WirePacket pkt)
    {
        double now = _clock();
        var person = PacketCodec.UnpackPerson(pkt.Payload.Span);
        if (p.SwitchPeer is null or 0 || now - p.PersonAt < 0.04) return;
        if (person.Net != 0 && (!_trains.TryGetValue(p.Room.Code, out var rt) || !rt.ContainsKey(person.Net)))
            return;
        p.PersonAt = now;

        p.Room.Core.ReportPerson(new PlayerId(p.Pid), person.ToApiState());
        ProcessRoomOutput(p.Room);

        ulong peerKey = p.SwitchPeer.Value;
        if (!_personNumbers.TryGetValue(peerKey, out uint who))
            _personNumbers[peerKey] = who = (uint)(_personNumbers.Count + 1);

        var data = PacketCodec.PackToldPerson(who, WireChatRoom.DisplayName(p.Name), pkt.Payload.Span);
        foreach (var other in p.Room.Players.Values)
            if (other != p && other.SwitchPeer is > 0 && other.SwitchPeer != p.SwitchPeer)
                _transport.Send(PacketCodec.Build(PType.PersonAt, data, other.Pid, other.Token), other.Endpoint);
    }

    private void OnSignals(PeerSession p, WirePacket pkt)
    {
        double now = _clock();
        if (p.SignalSeq >= 0 && now - p.SignalAt < 0.15) return;
        var (seq, rows) = PacketCodec.UnpackSignals(pkt.Payload.Span);
        if (p.SignalSeq >= 0 && !Newer(seq, (uint)p.SignalSeq)) return;

        p.SignalSeq = seq;
        p.SignalAt = now;
        p.SignalData = pkt.Payload.ToArray();

        foreach (var row in rows.Values)
        {
            p.Room.Core.ObserveSignal(
                new SignalKey(new PlayerId(p.Pid), row.Ribbon, row.Guid),
                row.Aspect, seq, ageTicks: 0, row.Route, (SignalOccupation)row.Occupation, row.Count);
        }
        ProcessRoomOutput(p.Room);

        Span<byte> hdr = stackalloc byte[ProtocolConstants.SignalSourceSize];
        foreach (var other in p.Room.Players.Values)
        {
            double age = now - other.SignalAt;
            if (other.SignalData != null && age is >= 0 and < ProtocolConstants.SignalTtlSeconds)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(0, 4), seq);
                BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(4, 4), other.Pid);
                BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(8, 2), (ushort)(age * 1000.0));
                var body = new byte[hdr.Length + other.SignalData.Length];
                hdr.CopyTo(body);
                other.SignalData.CopyTo(body, hdr.Length);
                _transport.Send(PacketCodec.Build(PType.Signals, body, p.Pid, p.Token), p.Endpoint);
            }
        }
    }

    // The v2 world frames have no token field. Only accept writes on the
    // endpoint that completed HELLO for this room (and this switch node).
    private bool AllowWorldWrite(IPEndPoint remote, string room, ulong? node = null)
    {
        if (!_config.StrictAuth && string.IsNullOrEmpty(_config.RoomPassword)) return true;
        if (_byEndpoint.TryGetValue(remote, out var peer) && peer.Room.Code == room &&
            (node == null || (node > 0 && peer.SwitchPeer == node))) return true;
        _transport.Send(PacketCodec.PackError(ErrCode.NotJoined, "join this room before updating the world"), remote);
        return false;
    }

    private void OnTrains(WirePacket pkt, IPEndPoint remote)
    {
        var span = pkt.Payload.Span;
        var (room, off) = PacketCodec.UnpackString(span, 0);
        if (pkt.Type == PType.TrainPut)
        {
            if (!AllowWorldWrite(remote, room)) return;
            var (train, _) = PacketCodec.UnpackTrain(span, off);
            if (!_trains.TryGetValue(room, out var map)) _trains[room] = map = [];
            map.TryGetValue(train.Net, out var old);
            bool fits;
            if (train.Formation == ProtocolConstants.GoneFormation)
                fits = old != null;
            else if (old != null)
                fits = old.Formation == train.Formation;
            else
                fits = map.Values.Count(t => t.Formation != ProtocolConstants.GoneFormation) < _config.MaxTrains;

            if (train.IsValid() && fits && train != old)
            {
                map[train.Net] = train;
                if (!IsPresent(train)) { ForgetShadowTrain(room, train.Net); ForgetInterlockingTrain(room, train.Net); }
                var removed = map.Where(kv => kv.Value.Formation == ProtocolConstants.GoneFormation).Select(kv => kv.Key).ToList();
                for (int i = 0; i < removed.Count - _config.MaxTrains; i++) map.Remove(removed[i]);
                _store.SaveTrains(_trains, w => _log("WARN: " + w));
                _log($"train {train.Net:X8}: {train.Formation} ribbon={GuidWire.ToHexUpper(train.Ribbon)} pos={train.Pos:F6} room={room}");

                if (_sessions.TryGetValue(room, out var roomState))
                {
                    var tid = new TrainId(train.Net);
                    if (train.Formation is ProtocolConstants.GoneFormation or ProtocolConstants.ClearFormation)
                        roomState.Core.UnregisterTrain(tid);
                    else if (roomState.Core.Trains.ContainsKey(tid))
                        roomState.Core.RelocateTrain(tid, train.ToRailPosition());
                    else
                        roomState.Core.RegisterTrain(tid, train.Formation, train.ToRailPosition());
                    ProcessRoomOutput(roomState);
                }
            }
        }

        var list = _trains.TryGetValue(room, out var existing) ? existing.Values.ToList() : [];
        foreach (var packet in PacketCodec.PackTrains(list))
            _transport.Send(packet, remote);
    }

    private void OnSwitches(WirePacket pkt, IPEndPoint remote)
    {
        bool watching = pkt.Type is PType.SwitchWatch or PType.SwitchCompare;
        string room;
        ulong query;
        Dictionary<Guid, WireSwitchEntry> changes;
        SwitchWatchPacket? watch = null;
        SwitchComparePacket? compare = null;
        double now = _clock();

        if (watching)
        {
            if (pkt.Type == PType.SwitchCompare)
            {
                compare = PacketCodec.UnpackCompare(pkt.Payload.Span);
                watch = compare.Watch;
            }
            else
            {
                watch = PacketCodec.UnpackWatch(pkt.Payload.Span);
            }
            room = watch.Room;
            query = watch.Query;
            changes = watch.Changes;
        }
        else
        {
            (room, query, changes) = PacketCodec.UnpackSwitchRequest(pkt);
        }

        if ((watching || changes.Count > 0) && !AllowWorldWrite(remote, room, watch?.Node)) return;
        if (watch != null && !Board(room).Begin(watch.Node, remote, query, now)) return;

        if (!_switches.TryGetValue(room, out var rows)) _switches[room] = rows = [];
        var lockedSwitches = _authorities.TryGetValue(room, out var roomAuth) ? roomAuth.LockedSwitches(now) : null;
        bool dirty = false;
        foreach (var (guid, ch) in changes)
        {
            if ((lockedSwitches != null && lockedSwitches.TryGetValue(guid, out byte lockedPos) && ch.Position != lockedPos) ||
                IsSwitchLockedByInterlocking(room, guid, ch.Position))
            {
                _log($"WARN: switch held by route authority room={room} junction={GuidWire.ToHexUpper(guid)}");
                continue;
            }
            bool exists = rows.TryGetValue(guid, out var old);
            uint rev = exists ? old.Revision : 0;
            if (rev != ch.Revision || (exists && old.Position == ch.Position)) continue;
            if (rev == 0 && rows.Count >= ProtocolConstants.MaxSwitches) continue;
            uint nextRev = unchecked(rev + 1);
            if (nextRev == 0) nextRev = 1;
            rows[guid] = new WireSwitchEntry(ch.Position, nextRev);
            dirty = true;
            if (_sessions.TryGetValue(room, out var rs))
                rs.Core.ObserveSwitch(new SwitchState(guid, ch.Position, nextRev));
        }

        if (dirty)
        {
            _store.SaveSwitches(_switches, w => _log("WARN: " + w));
            if (_sessions.TryGetValue(room, out var rs))
                foreach (var pl in rs.Players.Values) pl.ReplayPermit = 0;
            if (_boards.TryGetValue(room, out var b)) b.Changed();
        }

        if (watching && watch != null)
        {
            var board = Board(room);
            (bool, byte[])? compTuple = compare != null ? (compare.Joining, compare.States) : null;
            ulong ticket = board.Observe(watch.Node, remote, now, rows,
                watch.Challenge, watch.Result, watch.Proof, watch.Layout, watch.Issue, compTuple);

            var peerSnaps = _sessions.TryGetValue(room, out var rs) ? PeerSnapshots(rs) : Array.Empty<SwitchBoard.PeerSnapshot>();
            var status = board.Status(now, peerSnaps);
            if (rs != null)
            {
                rs.Core.SetGateStatus(status.ToApiStatus());
                ProcessRoomOutput(rs);
            }

            Dictionary<Guid, byte> plan = [];
            if (compare != null && status.Result == SwitchGateReason.Mismatch)
                plan = board.Alignment(watch.Node, now, rows, peerSnaps);

            if (plan.Count > 0)
            {
                board.Changed(recipient: watch.Node);
                if (rs != null) foreach (var pl in rs.Players.Values) pl.ReplayPermit = 0;
                _transport.Send(PacketCodec.PackSwitchPlan(status, query, ticket, plan), remote);
            }
            else
            {
                _transport.Send(PacketCodec.Build(PType.SwitchStatus,
                    PacketCodec.PackSwitchStatusBody(status, query, ticket)), remote);
            }
        }
        else if (dirty && _sessions.TryGetValue(room, out var rs))
        {
            ProcessRoomOutput(rs);
        }

        foreach (var packet in PacketCodec.PackSwitches(query, rows))
            _transport.Send(packet, remote);
    }

    private void OnGate(PeerSession p, WirePacket pkt)
    {
        if (pkt.Payload.Length != 8) throw new FormatException("bad gate query");
        ulong query = BinaryPrimitives.ReadUInt64LittleEndian(pkt.Payload.Span);
        var verdict = Board(p.Room.Code).Status(_clock(), PeerSnapshots(p.Room));
        if (!verdict.Ready) p.ReplayPermit = 0;
        else if (p.ReplayPermit == 0) p.ReplayPermit = SwitchBoard.NextChallenge();
        _transport.Send(PacketCodec.Build(PType.SwitchVerdict,
            PacketCodec.PackSwitchStatusBody(verdict, query, p.ReplayPermit), p.Pid, p.Token), p.Endpoint);
    }

    private void OnFix(PeerSession p, WirePacket pkt)
    {
        var fix = PacketCodec.UnpackRailFix(pkt.Payload.Span);
        double now = _clock();
        if (!_trains.TryGetValue(p.Room.Code, out var rt) ||
            !rt.TryGetValue(fix.Train.Net, out var train) ||
            train.Formation != fix.Train.Formation || p.SwitchPeer == 0 ||
            p.Formation.Split('|', 2)[0] != $"net:{train.Net}" ||
            p.LastSeq < 0 || now - p.StateAt > ProtocolConstants.LiveTtlSeconds ||
            unchecked((uint)p.LastSeq - fix.Seq) > 5 ||
            Math.Abs(fix.Distance - p.State.Pos0) > 35)
            return;
        if (p.RailFix != null && !Newer(fix.Seq, p.RailFix.Seq)) return;
        p.RailFix = fix;
        p.FixAt = now;
    }

    private void OnLive(PeerSession p, WirePacket pkt)
    {
        if (pkt.Payload.Length != 12) throw new FormatException("bad live query");
        ulong query = BinaryPrimitives.ReadUInt64LittleEndian(pkt.Payload.Span.Slice(0, 8));
        uint net = BinaryPrimitives.ReadUInt32LittleEndian(pkt.Payload.Span.Slice(8, 4));
        var answer = QueryLiveTrain(p.Room.Code, net, _clock());
        _transport.Send(PacketCodec.Build(PType.LiveReply, PacketCodec.PackLiveTrain(answer, query), p.Pid, p.Token), p.Endpoint);
    }

    private LiveTrainPacket QueryLiveTrain(string room, uint net, double now)
    {
        if (!_trains.TryGetValue(room, out var rt) || !rt.TryGetValue(net, out var train) ||
            train.Formation is ProtocolConstants.GoneFormation or ProtocolConstants.ClearFormation)
            return new LiveTrainPacket(net, 0, 0, LiveStatus.Missing);

        string tag = $"net:{net}";
        var owners = _sessions.TryGetValue(room, out var rs)
            ? rs.Players.Values.Where(p => p.Formation.Split('|', 2)[0] == tag).ToList()
            : [];
        if (owners.Count == 0) return new LiveTrainPacket(net, 0, 0, LiveStatus.Parked);
        if (owners.Count != 1) return new LiveTrainPacket(net, 0, 0, LiveStatus.Conflict);
        var driver = owners[0];
        uint seq = driver.LastSeq >= 0 ? (uint)driver.LastSeq : 0;
        if (driver.LastSeq < 0 || now - driver.StateAt >= ProtocolConstants.LiveTtlSeconds)
            return new LiveTrainPacket(net, driver.Pid, seq, LiveStatus.Wait);
        if (!driver.HasMoved && MathF.Abs(driver.State.Speed) < 0.05f)
            return new LiveTrainPacket(net, driver.Pid, seq, LiveStatus.Parked);
        if (driver.RailFix == null || (driver.SwitchPeer != 0 && now - driver.FixAt >= ProtocolConstants.FixTtlSeconds))
            return new LiveTrainPacket(net, driver.Pid, seq, LiveStatus.Wait);
        if (rs!.Route == "Osten" && !Board(room).Status(now, PeerSnapshots(rs)).Ready)
            return new LiveTrainPacket(net, driver.Pid, seq, LiveStatus.Hold);
        return new LiveTrainPacket(net, driver.Pid, seq, LiveStatus.Moving, driver.RailFix);
    }

    private long _pings;
    public long PingCount => Interlocked.Read(ref _pings);

    private void OnPing(PeerSession p, WirePacket pkt)
    {
        Interlocked.Increment(ref _pings);
        int len = Math.Min(pkt.Payload.Length, 8);
        _transport.Send(PacketCodec.Build(PType.Pong, pkt.Payload.Span[..len], p.Pid, p.Token), p.Endpoint);

        double now = _clock();
        if (now >= p.RosterAt)
        {
            p.RosterAt = now + 3.0;
            var others = p.Room.Players.Keys.Where(id => id != p.Pid).ToArray();
            var rosterBody = PacketCodec.PackRoster(_nextPid - 1, others);
            _transport.Send(PacketCodec.Build(PType.Roster, rosterBody, p.Pid, p.Token), p.Endpoint);
            foreach (var o in p.Room.Players.Values)
            {
                if (o == p) continue;
                _transport.Send(PacketCodec.Build(PType.PlayerInfo,
                    PacketCodec.PackPlayerInfo(o.Pid, o.Name, o.Formation, true), p.Pid, p.Token), p.Endpoint);
            }
        }
    }

    private void RemovePeer(PeerSession p, string why, LeaveReason reason)
    {
        var room = p.Room;
        if (room.Shadow != null && ParseNetTag(p.Formation) is { } net)
        {
            room.Shadow.Cancel(net);
            if (_trains.TryGetValue(room.Code, out var trains) && trains.TryGetValue(net, out var train) && IsPresent(train))
                _unlocated.Add((room.Code, net));
        }
        room.Players.Remove(p.Pid);
        room.Chat.Leave(p.Pid, p.Name);
        _byEndpoint.Remove(p.Endpoint);
        _byId.Remove(p.Pid);
        if (p.SwitchPeer is > 0 && _boards.TryGetValue(room.Code, out var board))
            board.Disconnect(p.SwitchPeer.Value, p.Endpoint);

        room.Core.Leave(new PlayerId(p.Pid), reason);
        ProcessRoomOutput(room);
        _log($"leave: {p.Name} (#{p.Pid}) {why}");

        foreach (var o in room.Players.Values)
        {
            _transport.Send(PacketCodec.Build(PType.PlayerInfo,
                PacketCodec.PackPlayerInfo(p.Pid, p.Name, p.Formation, false), o.Pid, o.Token), o.Endpoint);
        }

        if (room.Players.Count == 0)
        {
            _sessions.Remove(room.Code);
            _rooms.CloseRoom(room.Code);
            _log($"session {room.Code} closed");
        }
    }

    // ---------- room output & world requests ----------

    private void ProcessRoomOutput(RoomState room)
    {
        // Loop because CompleteRequest can trigger RequestCompleted handlers that emit further output.
        for (int pass = 0; pass < 8; pass++)
        {
            var outputs = room.Core.DrainOutput();
            if (outputs.Length == 0) break;
            foreach (var item in outputs)
            {
                switch (item)
                {
                    case Message m:
                        if (m.Recipient is { } rec)
                            room.Chat.AddPrivate(rec.Value, m.Module, m.Text);
                        else
                            room.Chat.AddBroadcast(WireChatRoom.SystemSenderId, m.Module, m.Text);
                        break;
                    case ModuleLogEntry log:
                        if (log.Level >= ModuleLogLevel.Info || _config.Verbose)
                            _log($"[{room.Code}/{log.Module}] {log.Level}: {log.Text}");
                        break;
                    case ModuleFault fault:
                        _log($"FAULT [{room.Code}/{fault.Module}] {fault.Operation}: {fault.Error}: {fault.Detail}");
                        break;
                    case PendingRequest req:
                        ExecuteWorldRequest(room, req);
                        break;
                }
            }
        }
    }

    private void ExecuteWorldRequest(RoomState room, PendingRequest pending)
    {
        switch (pending.Request)
        {
            case SpawnTrain spawn:
                {
                    if (!_trains.TryGetValue(room.Code, out var map)) _trains[room.Code] = map = [];
                    if (map.Values.Count(t => t.Formation != ProtocolConstants.GoneFormation) >= _config.MaxTrains)
                    {
                        room.Core.CompleteRequest(pending.Id, false, "train limit reached");
                        return;
                    }
                    uint net = NextToken();
                    while (net == 0 || map.ContainsKey(net)) net = NextToken();
                    var wire = new WireTrain(net, spawn.Formation, spawn.Position.Ribbon, spawn.Position.Fraction, spawn.Position.Direction);
                    map[net] = wire;
                    _store.SaveTrains(_trains, w => _log("WARN: " + w));
                    room.Core.RegisterTrain(new TrainId(net), spawn.Formation, spawn.Position);
                    room.Core.CompleteRequest(pending.Id, true, $"net:{net}");
                    break;
                }
            case RemoveTrain remove:
                {
                    if (!_trains.TryGetValue(room.Code, out var map) || !map.TryGetValue(remove.TrainId.Value, out var existing))
                    {
                        room.Core.CompleteRequest(pending.Id, false, "train not found");
                        return;
                    }
                    if (!room.Core.UnregisterTrain(remove.TrainId))
                    {
                        room.Core.CompleteRequest(pending.Id, false, "train occupied");
                        return;
                    }
                    map[remove.TrainId.Value] = existing with { Formation = ProtocolConstants.GoneFormation };
                    ForgetShadowTrain(room.Code, remove.TrainId.Value);
                    _store.SaveTrains(_trains, w => _log("WARN: " + w));
                    room.Core.CompleteRequest(pending.Id, true, "removed");
                    break;
                }
            case SetRouteReservation request:
                {
                    var result = RequestShadowRoute(room, request, pending.CommandSender);
                    room.Core.CompleteRequest(pending.Id, result.Accepted, result.Reason);
                    break;
                }
            case SetSignal sigReq:
                {
                    var result = HandleSetSignalRequest(room, sigReq);
                    room.Core.CompleteRequest(pending.Id, result.Accepted, result.Reason);
                    break;
                }
            case SetSwitch sw:
                {
                    if (!_switches.TryGetValue(room.Code, out var rows)) _switches[room.Code] = rows = [];
                    uint currentRev = rows.TryGetValue(sw.Id, out var cur) ? cur.Revision : 0;
                    if (currentRev != sw.ExpectedRevision)
                    {
                        room.Core.CompleteRequest(pending.Id, false, "stale revision");
                        return;
                    }
                    uint nextRev = unchecked(currentRev + 1);
                    if (nextRev == 0) nextRev = 1;
                    rows[sw.Id] = new WireSwitchEntry(sw.Position, nextRev);
                    _store.SaveSwitches(_switches, w => _log("WARN: " + w));
                    foreach (var pl in room.Players.Values) pl.ReplayPermit = 0;
                    if (_boards.TryGetValue(room.Code, out var b)) b.Changed();
                    room.Core.ObserveSwitch(new SwitchState(sw.Id, sw.Position, nextRev));
                    room.Core.CompleteRequest(pending.Id, true, $"rev:{nextRev}");
                    break;
                }
            case SetCabControl cab:
                {
                    if (!room.Core.Trains.TryGetValue(cab.TrainId, out var tr) || tr.Formation != Br146.Formation)
                    {
                        room.Core.CompleteRequest(pending.Id, false, "shared cab control supported for br146 only");
                        return;
                    }
                    var roomCabs = _sharedCabs.TryGetValue(room.Code, out var cm) ? cm : _sharedCabs[room.Code] = [];
                    if (!roomCabs.TryGetValue(cab.TrainId.Value, out var shared))
                        roomCabs[cab.TrainId.Value] = shared = new SharedCabRecord();
                    shared.Values[cab.Field.Index] = cab.Value;
                    shared.Revision++;
                    room.Core.ObserveSharedCab(cab.TrainId, PacketCodec.ToBr146CabState(shared.Revision, shared.Values, shared: true));
                    foreach (var q in room.Players.Values)
                    {
                        if (q.SwitchPeer is > 0)
                        {
                            var body = PacketCodec.PackCabShared(cab.TrainId.Value, shared.Revision,
                                q.Touched.GetValueOrDefault(cab.TrainId.Value), shared.Values);
                            _transport.Send(PacketCodec.Build(PType.CabShared, body, q.Pid, q.Token), q.Endpoint);
                        }
                    }
                    room.Core.CompleteRequest(pending.Id, true, $"rev:{shared.Revision}");
                    break;
                }
            case KickPlayer kick:
                {
                    if (!room.Players.TryGetValue(kick.PlayerId.Value, out var target))
                    {
                        room.Core.CompleteRequest(pending.Id, false, "player not in room");
                        return;
                    }
                    room.Core.CompleteRequest(pending.Id, true, "kicked");
                    _transport.Send(PacketCodec.PackError(ErrCode.NotJoined, kick.Reason), target.Endpoint);
                    RemovePeer(target, "kicked: " + kick.Reason, LeaveReason.Kicked);
                    break;
                }
            case SetEnvironment env:
                {
                    var current = room.Core.Environment ?? new WorldEnvironment(new WorldTime(1, 43200), new WeatherState());
                    var updated = new WorldEnvironment(env.Time ?? current.Time, env.Weather ?? current.Weather);
                    bool ok = room.Core.SetEnvironment(updated);
                    room.Core.CompleteRequest(pending.Id, ok, ok ? "applied" : "invalid environment");
                    break;
                }
            default:
                room.Core.CompleteRequest(pending.Id, false, "reserved: game-side relay not wired yet");
                break;
        }
    }

    // ---------- periodic tick ----------

    private void BroadcastSnapshots()
    {
        foreach (var room in _sessions.Values)
        {
            if (room.Players.Count < 2) continue;
            foreach (var p in room.Players.Values)
            {
                var others = new List<(uint Pid, TrainStatePacket State)>();
                foreach (var o in room.Players.Values)
                {
                    if (o != p && (o.Dirty || o.LastSeq >= 0))
                        others.Add((o.Pid, o.State));
                }
                if (others.Count == 0) continue;
                foreach (var packet in PacketCodec.PackSnapshots(others, p.Pid, p.Token))
                    _transport.Send(packet, p.Endpoint);
            }
            foreach (var p in room.Players.Values) p.Dirty = false;
        }
    }

    private void ReapTimedOut()
    {
        double now = _clock();
        foreach (var p in _byId.Values.Where(x => now - x.LastSeen > _config.ClientTimeoutSeconds).ToArray())
            RemovePeer(p, "timeout", LeaveReason.Timeout);
    }

    private static bool Newer(uint current, uint previous) =>
        unchecked(current - previous) is > 0 and < 0x80000000u;

    private static uint NextToken()
    {
        Span<byte> buf = stackalloc byte[4];
        RandomNumberGenerator.Fill(buf);
        uint v = BitConverter.ToUInt32(buf);
        return v == 0 ? 1u : v;
    }
}
