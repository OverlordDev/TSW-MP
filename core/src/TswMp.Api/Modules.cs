namespace TswMp.Api;

/// <summary>One module instance per room. Configure registers callbacks before the first tick.</summary>
public interface IServerModule
{
    string Name { get; }
    void Configure(IModuleBuilder builder);
}

public enum ChatFilterAction : byte { Allow = 0, Suppress = 1 }

public sealed record ChatFilterContext(Player Sender, string Text, ChatChannel Channel);

public sealed record CommandContext(Player Sender, string Arguments);

public sealed record CommandInfo(
    string Name,
    string Module,
    string? Permission,
    string Description,
    string Usage,
    IReadOnlyList<string> Aliases);

public enum ModuleLogLevel : byte { Debug = 0, Info = 1, Warning = 2, Error = 3 }

public interface IModuleLogger
{
    void Debug(string message);
    void Info(string message);
    void Warn(string message);
    void Error(string message);
}

/// <summary>Per-module, per-room key/value storage. Backed by memory in tests and disk in TswMp.Server.</summary>
public interface IModuleStorage
{
    string? Get(string key);
    void Set(string key, string value);
    bool Remove(string key);
    IReadOnlyCollection<string> Keys { get; }
}

public interface IModuleBuilder
{
    void On<T>(Action<IServer, T> handler) where T : IServerEvent;
    void Command(string name, Action<IServer, CommandContext> handler, string? permission = null);
    void Command(string name, Action<IServer, CommandContext> handler, string? permission,
        string description, string usage = "", params string[] aliases);
    void OnChatFilter(Func<IServer, ChatFilterContext, ChatFilterAction> filter);
    void RegisterService<TService>(TService service) where TService : class;
}

/// <summary>Room-local view for synchronous callbacks. Only the host can change confirmed state.</summary>
public interface IServer
{
    RoomInfo Room { get; }
    long Tick { get; }
    IReadOnlyDictionary<PlayerId, Player> Players { get; }
    IReadOnlyDictionary<TrainId, Train> Trains { get; }
    IReadOnlyDictionary<Guid, SwitchState> Switches { get; }
    IReadOnlyDictionary<SignalKey, SignalState> Signals { get; }
    SwitchGate Gate { get; }
    SwitchGateStatus GateStatus { get; }
    WorldEnvironment? Environment { get; }
    IReadOnlyList<CommandInfo> Commands { get; }
    IReadOnlyDictionary<string, ITrainProfile> Profiles { get; }
    IModuleLogger Log { get; }
    IModuleStorage Storage { get; }

    bool HasPermission(PlayerId player, string permission);
    void SendMessage(PlayerId recipient, string text);
    void SendMessage(PlayerId recipient, string text, ChatChannel channel);
    void Broadcast(string text);
    void Broadcast(string text, ChatChannel channel);

    /// <summary>Returns a room-local request number. Acceptance and observation are separate events.</summary>
    long Request(WorldRequest request);

    /// <summary>Schedules a one-shot callback on the room's serial tick loop after delayTicks (&gt;= 1).</summary>
    long Schedule(int delayTicks, Action<IServer> callback);
    bool CancelSchedule(long scheduleId);

    /// <summary>Looks up a service registered by another module in this room.</summary>
    TService? GetService<TService>() where TService : class;
}
