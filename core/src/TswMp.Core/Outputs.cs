using TswMp.Api;

namespace TswMp.Core;

public abstract record HostOutput(string Module);

public sealed record Message(string Module, PlayerId? Recipient, string Text,
    ChatChannel Channel = ChatChannel.System) : HostOutput(Module);

public sealed record ModuleLogEntry(string Module, ModuleLogLevel Level, string Text) : HostOutput(Module);

public sealed record ModuleFault(string Module, string Operation, string Error, string Detail) : HostOutput(Module);

public sealed record PendingRequest(string Module, long Id, WorldRequest Request, long DeadlineTick,
    PlayerId? CommandSender) : HostOutput(Module);

public sealed partial class ServerRoom
{
    private const int MaxPending = 128;
    private const int MaxScheduled = 256;
    private long _requestId;
    private long _scheduleId;
    private readonly List<HostOutput> _output = [];
    private readonly Dictionary<long, PendingRequest> _pending = [];
    private readonly Dictionary<long, ScheduledWork> _scheduled = [];

    private sealed record ScheduledWork(long Id, string Module, long RunAtTick, Action<IServer> Callback);

    /// <summary>Consume after each host step. Expired or cancelled requests cannot leave the room.</summary>
    public HostOutput[] DrainOutput()
    {
        if (_inCallback) throw new InvalidOperationException("Host only.");
        var result = _output.Where(o => o is not PendingRequest item || _pending.ContainsKey(item.Id)).ToArray();
        _output.Clear();
        return result;
    }

    public bool CompleteRequest(long id, bool accepted, string reason = "")
    {
        Require();
        return Finish(id, accepted, reason);
    }

    private bool Finish(long id, bool accepted, string reason)
    {
        if (!_pending.Remove(id, out var item)) return false;
        Publish(new RequestCompleted(id, item.Module, item.Request, accepted, reason));
        return true;
    }

    private void ExpireRequests()
    {
        foreach (var item in _pending.Values.Where(r => r.DeadlineTick <= Tick).ToArray())
            Finish(item.Id, false, "timeout");
    }

    private void CancelCommands(PlayerId leaving)
    {
        foreach (var item in _pending.Values.Where(r => r.CommandSender == leaving).ToArray())
            Finish(item.Id, false, "sender left");
    }

    private void RunScheduled()
    {
        if (_scheduled.Count == 0) return;
        var due = _scheduled.Values.Where(w => w.RunAtTick <= Tick).OrderBy(w => w.Id).ToArray();
        foreach (var item in due)
        {
            if (!_scheduled.Remove(item.Id)) continue;
            var handler = new Handler(item.Module, (server, _) => item.Callback(server));
            Invoke(handler, item, $"schedule#{item.Id}");
        }
    }

    private void ValidateRequest(WorldRequest request)
    {
        bool valid = request switch
        {
            SpawnTrain r => Validation.Formation(r.Formation) && Validation.Rail(r.Position),
            RemoveTrain r => _trains.TryGetValue(r.TrainId, out var train) && train.Driver == null &&
                !_players.Values.Any(p => p.Person?.TrainId == r.TrainId),
            SetSwitch r => r.Id != Guid.Empty && r.Position < 4 &&
                (_switches.GetValueOrDefault(r.Id)?.Revision ?? 0) == r.ExpectedRevision,
            SetSignal r => r.Id != Guid.Empty && Validation.Text(r.Aspect, 32, 32),
            SetPassengerDoors r => _trains.ContainsKey(r.TrainId) && r.CarIndex < 64 && Enum.IsDefined(r.Side),
            SetCabControl r => _trains.TryGetValue(r.TrainId, out var t) &&
                Validation.KnownField(_profiles, t.Formation, r.Field, r.Value, shared: true),
            SetDestination r => _trains.ContainsKey(r.TrainId) &&
                (r.CarIndex == null || r.CarIndex < 64) && r.DestinationId <= Br422.MaxDestinationId,
            SetExteriorLights r => _trains.ContainsKey(r.TrainId) && r.CarIndex < 64 && r.Value <= 10000,
            SetCabDoor r => _trains.ContainsKey(r.TrainId) && r.CarIndex < 64 && r.Slot < 8,
            SetEnvironment r => (r.Time != null || r.Weather != null) &&
                (r.Time == null || Validation.Time(r.Time)) &&
                (r.Weather == null || Validation.Weather(r.Weather)),
            SetRouteReservation r => r.EntrySignal.Ribbon != Guid.Empty && r.EntrySignal.Id != Guid.Empty &&
                r.RouteIndex >= 0 && (r.ReservedFor == null || _trains.ContainsKey(r.ReservedFor.Value)),
            TriggerHorn r => _trains.ContainsKey(r.TrainId) && r.CarIndex < 64 && r.DurationMs is >= 50 and <= 10000,
            KickPlayer r => _players.ContainsKey(r.PlayerId) && Validation.Text(r.Reason, 120, 360),
            _ => false
        };
        if (!valid) throw new ArgumentException("Invalid or stale world request.", nameof(request));
    }

    // Callback-scoped outbox. A handler that throws cannot leak half its messages, logs, requests or timers.
    private sealed class Context(ServerRoom room, string module, PlayerId? commandSender) : IServer
    {
        private List<HostOutput>? _staged;
        private List<ScheduledWork>? _stagedSchedules;
        private List<long>? _stagedCancels;
        private int _requests;
        private bool _closed;
        private IModuleLogger? _logger;

        public RoomInfo Room => room.Room;
        public long Tick => room.Tick;
        public SwitchGate Gate => room.Gate;
        public SwitchGateStatus GateStatus => room.GateStatus;
        public WorldEnvironment? Environment => room.Environment;
        public IReadOnlyDictionary<PlayerId, Player> Players => room.Players;
        public IReadOnlyDictionary<TrainId, Train> Trains => room.Trains;
        public IReadOnlyDictionary<Guid, SwitchState> Switches => room.Switches;
        public IReadOnlyDictionary<SignalKey, SignalState> Signals => room.Signals;
        public IReadOnlyList<CommandInfo> Commands => room.Commands;
        public IReadOnlyDictionary<string, ITrainProfile> Profiles => room.Profiles;
        public IModuleLogger Log => _logger ??= new ScopedLogger(this);
        public IModuleStorage Storage => room._storages[module];

        public bool HasPermission(PlayerId player, string permission) => room.HasPermission(player, permission);
        public TService? GetService<TService>() where TService : class => room.GetService<TService>();

        public void Broadcast(string text) => Write(null, text, ChatChannel.System);
        public void Broadcast(string text, ChatChannel channel) => Write(null, text, channel);
        public void SendMessage(PlayerId recipient, string text) => Write(recipient, text, ChatChannel.Direct);
        public void SendMessage(PlayerId recipient, string text, ChatChannel channel) => Write(recipient, text, channel);

        private void Write(PlayerId? recipient, string text, ChatChannel channel)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (!Enum.IsDefined(channel) || (recipient.HasValue && !Players.ContainsKey(recipient.Value)) ||
                !Validation.Text(text))
                throw new ArgumentException("Invalid recipient, channel or message.");
            (_staged ??= []).Add(new Message(module, recipient, text.Trim(), channel));
        }

        private void WriteLog(ModuleLogLevel level, string message)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (!Validation.Text(message, 400, 1200))
                throw new ArgumentException("Invalid log message.", nameof(message));
            (_staged ??= []).Add(new ModuleLogEntry(module, level, message.Trim()));
        }

        public long Request(WorldRequest request)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (room._phase != Phase.Running || room._pending.Count + _requests >= MaxPending)
                throw new InvalidOperationException("Room stopping or pending limit reached.");
            room.ValidateRequest(request);
            long id = ++room._requestId;
            (_staged ??= []).Add(new PendingRequest(module, id, request, Tick + Room.TickRate * 5, commandSender));
            _requests++;
            return id;
        }

        public long Schedule(int delayTicks, Action<IServer> callback)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            ArgumentNullException.ThrowIfNull(callback);
            if (room._phase != Phase.Running)
                throw new InvalidOperationException("Room is not running.");
            if (delayTicks < 1 || delayTicks > Room.TickRate * 3600)
                throw new ArgumentOutOfRangeException(nameof(delayTicks), "Delay must be between 1 tick and 1 hour.");
            int activeCount = room._scheduled.Count + (_stagedSchedules?.Count ?? 0) - (_stagedCancels?.Count ?? 0);
            if (activeCount >= MaxScheduled)
                throw new InvalidOperationException("Scheduled callback limit reached.");
            long id = ++room._scheduleId;
            (_stagedSchedules ??= []).Add(new ScheduledWork(id, module, Tick + delayTicks, callback));
            return id;
        }

        public bool CancelSchedule(long scheduleId)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_stagedSchedules != null)
            {
                int idx = _stagedSchedules.FindIndex(s => s.Id == scheduleId && s.Module == module);
                if (idx >= 0) { _stagedSchedules.RemoveAt(idx); return true; }
            }
            if (room._scheduled.TryGetValue(scheduleId, out var existing) && existing.Module == module &&
                (_stagedCancels == null || !_stagedCancels.Contains(scheduleId)))
            {
                (_stagedCancels ??= []).Add(scheduleId);
                return true;
            }
            return false;
        }

        internal void Commit()
        {
            if (_stagedCancels != null)
                foreach (long id in _stagedCancels) room._scheduled.Remove(id);
            if (_stagedSchedules != null)
                foreach (var work in _stagedSchedules) room._scheduled.Add(work.Id, work);
            if (_staged != null)
            {
                foreach (var item in _staged)
                {
                    if (item is PendingRequest request) room._pending.Add(request.Id, request);
                    room._output.Add(item);
                }
            }
        }

        internal void Close() => _closed = true;

        private sealed class ScopedLogger(Context ctx) : IModuleLogger
        {
            public void Debug(string message) => ctx.WriteLog(ModuleLogLevel.Debug, message);
            public void Info(string message) => ctx.WriteLog(ModuleLogLevel.Info, message);
            public void Warn(string message) => ctx.WriteLog(ModuleLogLevel.Warning, message);
            public void Error(string message) => ctx.WriteLog(ModuleLogLevel.Error, message);
        }
    }
}
