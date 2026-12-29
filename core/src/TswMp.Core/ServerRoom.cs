using TswMp.Api;

namespace TswMp.Core;

public enum CommandResult { Executed, UnknownCommand, Denied, Invalid, HandlerFailed }

/// <summary>A single room, driven serially by a trusted host. No implicit timers or I/O.</summary>
public sealed partial class ServerRoom
{
    private enum Phase { Setup, Running, Stopping, Stopped }
    private Phase _phase;
    private bool _inCallback;
    private readonly HashSet<string> _modules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Type, List<Handler>> _handlers = [];
    private readonly Dictionary<string, Handler> _commands = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<PlayerId, HashSet<string>> _permissions = [];
    private readonly Dictionary<PlayerId, Player> _players = [];
    private readonly Dictionary<TrainId, Train> _trains = [];
    private readonly Dictionary<Guid, SwitchState> _switches = [];
    private readonly Dictionary<SignalKey, SignalState> _signals = [];

    public RoomInfo Room { get; }
    public long Tick { get; private set; }
    public SwitchGate Gate { get; private set; }
    public IReadOnlyDictionary<PlayerId, Player> Players { get; }
    public IReadOnlyDictionary<TrainId, Train> Trains { get; }
    public IReadOnlyDictionary<Guid, SwitchState> Switches { get; }
    public IReadOnlyDictionary<SignalKey, SignalState> Signals { get; }

    public ServerRoom(RoomInfo room)
    {
        ArgumentNullException.ThrowIfNull(room);
        if (!Validation.Text(room.Name, 64, 64) || !Validation.Text(room.Route, 64, 64) ||
            room.MaxPlayers is < 1 or > 255 || room.MaxTrains <= 0 || room.TickRate is < 1 or > 1000)
            throw new ArgumentException("Invalid room settings.", nameof(room));
        Room = room;
        Players = _players.AsReadOnly();
        Trains = _trains.AsReadOnly();
        Switches = _switches.AsReadOnly();
        Signals = _signals.AsReadOnly();
    }

    public ServerRoom AddModule(IServerModule module)
    {
        Require(Phase.Setup);
        ArgumentNullException.ThrowIfNull(module);
        string name = module.Name;
        if (!Validation.Identifier(name) || _modules.Contains(name))
            throw new ArgumentException($"Invalid or duplicate module name '{name}'.");
        var builder = new ModuleBuilder(name);
        _inCallback = true;
        try { module.Configure(builder); }
        finally { builder.Sealed = true; _inCallback = false; }

        foreach (string command in builder.Commands.Keys)
            if (_commands.ContainsKey(command))
                throw new InvalidOperationException($"Another module already owns /{command}.");
        _modules.Add(name);
        foreach (var (command, handler) in builder.Commands) _commands.Add(command, handler);
        foreach (var (type, handler) in builder.Events)
        {
            if (!_handlers.TryGetValue(type, out var list)) _handlers.Add(type, list = []);
            list.Add(handler);
        }
        return this;
    }

    public void Start()
    {
        Require(Phase.Setup);
        _phase = Phase.Running;
        Publish(new ServerStarted());
    }

    public void Advance()
    {
        Require();
        Tick++;
        ExpireMotion();
        ExpireSignals();
        ExpireRequests();
        Publish(new ServerTick(Tick));
    }

    public void Stop()
    {
        Require();
        _phase = Phase.Stopping;
        foreach (long id in _pending.Keys.ToArray()) Finish(id, false, "server stopped");
        Publish(new ServerStopping());
        _phase = Phase.Stopped;
    }

    private void Require(Phase phase = Phase.Running)
    {
        if (_phase != phase || _inCallback)
            throw new InvalidOperationException("Invalid room phase or reentrant host call.");
    }

    private void Publish<T>(T value) where T : IServerEvent
    {
        if (!_handlers.TryGetValue(typeof(T), out var list)) return;
        foreach (var handler in list) Invoke(handler, value, typeof(T).Name);
    }

    private bool Invoke(Handler handler, object value, string operation)
    {
        var context = new Context(this, handler.Module, (value as CommandContext)?.Sender.Id);
        _inCallback = true;
        try
        {
            handler.Invoke(context, value);
            context.Commit();
            return true;
        }
        catch (Exception error)
        {
            _output.Add(new ModuleFault(handler.Module, operation, error.GetType().Name, error.Message));
            return false;
        }
        finally
        {
            context.Close();
            _inCallback = false;
        }
    }

    public bool Join(PlayerId id, string name, params string[] permissions)
    {
        Require();
        if (id.Value == 0 || _players.Count >= Room.MaxPlayers || _players.ContainsKey(id) ||
            !Validation.Text(name, 24, 64) || permissions.Any(p => !Validation.Identifier(p))) return false;
        var player = new Player(id, name.Trim());
        _permissions.Add(id, new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase));
        _players.Add(id, player);
        Publish(new PlayerJoined(player));
        return true;
    }

    public bool Leave(PlayerId id)
    {
        Require();
        if (!_players.TryGetValue(id, out var player)) return false;
        var train = _trains.Values.FirstOrDefault(t => t.Driver == id);
        if (train?.Lease is { } lease) ReleaseDriver(lease);
        _players.Remove(id);
        _permissions.Remove(id);
        CancelCommands(id);
        ExpireSignals(id);
        Publish(new PlayerLeft(player));
        return true;
    }

    public bool HasPermission(PlayerId id, string permission) =>
        _permissions.TryGetValue(id, out var granted) && granted.Contains(permission);

    public CommandResult Execute(PlayerId id, string input)
    {
        Require();
        if (!_players.TryGetValue(id, out var player) || !Validation.Text(input) || input[0] != '/')
            return CommandResult.Invalid;
        string[] parts = input[1..].Split(' ', 2, StringSplitOptions.TrimEntries);
        if (!_commands.TryGetValue(parts[0], out var handler)) return CommandResult.UnknownCommand;
        if (handler.Permission is { } permission && !HasPermission(id, permission))
            return CommandResult.Denied;
        var context = new CommandContext(player, parts.Length == 1 ? "" : parts[1]);
        return Invoke(handler, context, "/" + parts[0]) ? CommandResult.Executed : CommandResult.HandlerFailed;
    }

    public bool ReceiveChat(PlayerId id, string text)
    {
        Require();
        if (!_players.TryGetValue(id, out var player) || !Validation.Text(text)) return false;
        Publish(new ChatReceived(player, text.Trim()));
        return true;
    }
}
