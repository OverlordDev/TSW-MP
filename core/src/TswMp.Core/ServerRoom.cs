using TswMp.Api;

namespace TswMp.Core;

public enum CommandResult { Executed, UnknownCommand, Denied, Invalid, HandlerFailed }

/// <summary>A single room, driven serially by a trusted host. No implicit timers or I/O.</summary>
public sealed partial class ServerRoom
{
    private enum Phase { Setup, Running, Stopping, Stopped }
    private Phase _phase;
    private bool _inCallback;
    private readonly IModuleStorageFactory _storageFactory;
    private readonly HashSet<string> _modules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IModuleStorage> _storages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Type, List<Handler>> _handlers = [];
    private readonly Dictionary<string, RegisteredCommand> _commands = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<CommandInfo> _commandInfos = [];
    private readonly List<ChatFilterEntry> _chatFilters = [];
    private readonly Dictionary<Type, object> _services = [];
    private readonly Dictionary<string, ITrainProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<PlayerId, HashSet<string>> _permissions = [];
    private readonly Dictionary<PlayerId, Player> _players = [];
    private readonly Dictionary<TrainId, Train> _trains = [];
    private readonly Dictionary<Guid, SwitchState> _switches = [];
    private readonly Dictionary<SignalKey, SignalState> _signals = [];

    public RoomInfo Room { get; }
    public long Tick { get; private set; }
    public SwitchGate Gate { get; private set; }
    public SwitchGateStatus GateStatus { get; private set; } =
        new(SwitchGate.Unknown, SwitchGateReason.Missing, 0, 0);
    public WorldEnvironment? Environment { get; private set; }
    public IReadOnlyDictionary<PlayerId, Player> Players { get; }
    public IReadOnlyDictionary<TrainId, Train> Trains { get; }
    public IReadOnlyDictionary<Guid, SwitchState> Switches { get; }
    public IReadOnlyDictionary<SignalKey, SignalState> Signals { get; }
    public IReadOnlyList<CommandInfo> Commands { get; }
    public IReadOnlyDictionary<string, ITrainProfile> Profiles { get; }

    public ServerRoom(RoomInfo room, IModuleStorageFactory? storageFactory = null)
    {
        ArgumentNullException.ThrowIfNull(room);
        if (!Validation.Text(room.Name, 64, 64) || !Validation.Text(room.Route, 64, 64) ||
            room.MaxPlayers is < 1 or > 255 || room.MaxTrains <= 0 || room.TickRate is < 1 or > 1000)
            throw new ArgumentException("Invalid room settings.", nameof(room));
        Room = room;
        _storageFactory = storageFactory ?? new InMemoryModuleStorageFactory();
        Players = _players.AsReadOnly();
        Trains = _trains.AsReadOnly();
        Switches = _switches.AsReadOnly();
        Signals = _signals.AsReadOnly();
        Commands = _commandInfos.AsReadOnly();
        Profiles = _profiles.AsReadOnly();

        RegisterDefaultProfiles();
    }

    private void RegisterDefaultProfiles()
    {
        _profiles[Br146.Formation] = Br146.TrainProfile;
        _profiles[Br422.Formation] = Br422.TrainProfile;
        _profiles["br185"] = new BasicTrainProfile("br185", "RVM_WPH_MRCE_BR185-5_C", 11);
        _profiles["sd40"] = new BasicTrainProfile("sd40", "RVM_TTC_SD40_2_C", 1);
        _profiles["class323"] = new BasicTrainProfile("class323", "RVM_TTC_Class323_C", 3);
    }

    public ServerRoom RegisterProfile(ITrainProfile profile)
    {
        Require(Phase.Setup);
        ArgumentNullException.ThrowIfNull(profile);
        if (!Validation.Formation(profile.Formation) || profile.CarCount == 0)
            throw new ArgumentException("Invalid train profile.", nameof(profile));
        _profiles[profile.Formation] = profile;
        return this;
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
        foreach (var serviceType in builder.Services.Keys)
            if (_services.ContainsKey(serviceType))
                throw new InvalidOperationException($"Another module already registered service {serviceType.Name}.");

        _modules.Add(name);
        _storages[name] = _storageFactory.Open(Room.Name, name);
        foreach (var (command, entry) in builder.Commands) _commands.Add(command, entry);
        _commandInfos.AddRange(builder.CommandInfos);
        _chatFilters.AddRange(builder.ChatFilters);
        foreach (var (serviceType, svc) in builder.Services) _services.Add(serviceType, svc);
        foreach (var (type, handler) in builder.Events)
        {
            if (!_handlers.TryGetValue(type, out var list)) _handlers.Add(type, list = []);
            list.Add(handler);
        }
        return this;
    }

    public TService? GetService<TService>() where TService : class =>
        _services.TryGetValue(typeof(TService), out var svc) ? (TService)svc : null;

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
        RunScheduled();
        Publish(new ServerTick(Tick));
    }

    public void Stop()
    {
        Require();
        _phase = Phase.Stopping;
        _scheduled.Clear();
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

    public bool Join(PlayerId id, string name, params string[] permissions) =>
        Join(id, name, peerId: null, isSpectator: false, formationTag: null, permissions);

    public bool Join(PlayerId id, string name, PeerId? peerId, bool isSpectator, string? formationTag,
        params string[] permissions)
    {
        Require();
        if (id.Value == 0 || _players.Count >= Room.MaxPlayers || _players.ContainsKey(id) ||
            !Validation.Text(name, 24, 64) ||
            (formationTag != null && !Validation.Text(formationTag, 64, 64)) ||
            permissions.Any(p => !Validation.Identifier(p))) return false;
        var player = new Player(id, name.Trim(), Person: null, PeerId: peerId,
            IsSpectator: isSpectator, FormationTag: formationTag);
        _permissions.Add(id, new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase));
        _players.Add(id, player);
        Publish(new PlayerJoined(player));
        return true;
    }

    public bool Leave(PlayerId id, LeaveReason reason = LeaveReason.Bye)
    {
        Require();
        if (!Enum.IsDefined(reason) || !_players.TryGetValue(id, out var player)) return false;
        var train = _trains.Values.FirstOrDefault(t => t.Driver == id);
        if (train?.Lease is { } lease) ReleaseDriver(lease);
        _players.Remove(id);
        _permissions.Remove(id);
        CancelCommands(id);
        ExpireSignals(id);
        Publish(new PlayerLeft(player, reason));
        return true;
    }

    public bool HasPermission(PlayerId id, string permission) =>
        _permissions.TryGetValue(id, out var granted) && granted.Contains(permission);

    public bool GrantPermission(PlayerId id, string permission)
    {
        Require();
        if (!_players.TryGetValue(id, out var player) || !Validation.Identifier(permission)) return false;
        var set = _permissions[id];
        if (!set.Add(permission)) return false;
        Publish(new PlayerPermissionsChanged(player, new HashSet<string>(set, StringComparer.OrdinalIgnoreCase)));
        return true;
    }

    public bool RevokePermission(PlayerId id, string permission)
    {
        Require();
        if (!_players.TryGetValue(id, out var player) || !Validation.Identifier(permission)) return false;
        var set = _permissions[id];
        if (!set.Remove(permission)) return false;
        Publish(new PlayerPermissionsChanged(player, new HashSet<string>(set, StringComparer.OrdinalIgnoreCase)));
        return true;
    }

    public CommandResult Execute(PlayerId id, string input)
    {
        Require();
        if (!_players.TryGetValue(id, out var player) || !Validation.Text(input) || input[0] != '/')
            return CommandResult.Invalid;
        string[] parts = input[1..].Split(' ', 2, StringSplitOptions.TrimEntries);
        if (!_commands.TryGetValue(parts[0], out var entry)) return CommandResult.UnknownCommand;
        if (entry.Handler.Permission is { } permission && !HasPermission(id, permission))
            return CommandResult.Denied;
        string args = parts.Length == 1 ? "" : parts[1];
        var context = new CommandContext(player, args);
        bool ok = Invoke(entry.Handler, context, "/" + entry.CanonicalName);
        Publish(new CommandInvoked(player, entry.CanonicalName, args, ok));
        return ok ? CommandResult.Executed : CommandResult.HandlerFailed;
    }

    public bool ReceiveChat(PlayerId id, string text, ChatChannel channel = ChatChannel.Global)
    {
        Require();
        if (!Enum.IsDefined(channel) || !_players.TryGetValue(id, out var player) || !Validation.Text(text))
            return false;
        string trimmed = text.Trim();
        if (_chatFilters.Count > 0)
        {
            var filterCtx = new ChatFilterContext(player, trimmed, channel);
            foreach (var entry in _chatFilters)
            {
                var ctx = new Context(this, entry.Module, player.Id);
                _inCallback = true;
                ChatFilterAction action = ChatFilterAction.Allow;
                try
                {
                    action = entry.Filter(ctx, filterCtx);
                    ctx.Commit();
                }
                catch (Exception error)
                {
                    _output.Add(new ModuleFault(entry.Module, "ChatFilter", error.GetType().Name, error.Message));
                }
                finally
                {
                    ctx.Close();
                    _inCallback = false;
                }
                if (action == ChatFilterAction.Suppress) return false;
            }
        }
        Publish(new ChatReceived(player, trimmed, channel));
        return true;
    }
}
