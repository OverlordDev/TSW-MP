using TswMp.Api;

namespace TswMp.Core;

public abstract record HostOutput(string Module);
public sealed record Message(string Module, PlayerId? Recipient, string Text) : HostOutput(Module);
public sealed record ModuleFault(string Module, string Operation, string Error, string Detail) : HostOutput(Module);
public sealed record PendingRequest(string Module, long Id, WorldRequest Request, long DeadlineTick, PlayerId? CommandSender) : HostOutput(Module);

public sealed partial class ServerRoom
{
    private const int MaxPending = 128;
    private long _requestId;
    private readonly List<HostOutput> _output = [];
    private readonly Dictionary<long, PendingRequest> _pending = [];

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
                Validation.KnownField(t.Formation, r.Field, shared: true) && r.Value <= 10000,
            _ => false
        };
        if (!valid) throw new ArgumentException("Invalid or stale world request.", nameof(request));
    }

    // Callback-scoped outbox. A handler that throws cannot leak half its messages or requests.
    private sealed class Context(ServerRoom room, string module, PlayerId? commandSender) : IServer
    {
        private List<HostOutput>? _staged;
        private int _requests;
        private bool _closed;
        public RoomInfo Room => room.Room;
        public long Tick => room.Tick;
        public SwitchGate Gate => room.Gate;
        public IReadOnlyDictionary<PlayerId, Player> Players => room.Players;
        public IReadOnlyDictionary<TrainId, Train> Trains => room.Trains;
        public IReadOnlyDictionary<Guid, SwitchState> Switches => room.Switches;
        public IReadOnlyDictionary<SignalKey, SignalState> Signals => room.Signals;
        public bool HasPermission(PlayerId player, string permission) => room.HasPermission(player, permission);

        public void Broadcast(string text) => Write(null, text);
        public void SendMessage(PlayerId recipient, string text) => Write(recipient, text);

        private void Write(PlayerId? recipient, string text)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if ((recipient.HasValue && !Players.ContainsKey(recipient.Value)) || !Validation.Text(text))
                throw new ArgumentException("Invalid recipient or message.");
            (_staged ??= []).Add(new Message(module, recipient, text.Trim()));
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

        internal void Commit()
        {
            if (_staged == null) return;
            foreach (var item in _staged)
            {
                if (item is PendingRequest request) room._pending.Add(request.Id, request);
                room._output.Add(item);
            }
        }

        internal void Close() => _closed = true;
    }
}
