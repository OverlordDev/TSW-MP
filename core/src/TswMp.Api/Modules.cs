namespace TswMp.Api;

/// <summary>One module instance per room. Configure registers callbacks before the first tick.</summary>
public interface IServerModule
{
    string Name { get; }
    void Configure(IModuleBuilder builder);
}

public interface IModuleBuilder
{
    void On<T>(Action<IServer, T> handler) where T : IServerEvent;
    void Command(string name, Action<IServer, CommandContext> handler, string? permission = null);
}

public sealed record CommandContext(Player Sender, string Arguments);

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
    bool HasPermission(PlayerId player, string permission);
    void SendMessage(PlayerId recipient, string text);
    void Broadcast(string text);

    /// <summary>Returns a room-local request number. Acceptance and observation are separate events.</summary>
    long Request(WorldRequest request);
}
