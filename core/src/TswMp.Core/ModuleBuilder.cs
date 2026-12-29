using TswMp.Api;

namespace TswMp.Core;

internal sealed record Handler(string Module, Action<IServer, object> Invoke, string? Permission = null);

/// <summary>Staged until configuration succeeds and all command names are available.</summary>
internal sealed class ModuleBuilder(string module) : IModuleBuilder
{
    internal readonly List<(Type Type, Handler Handler)> Events = [];
    internal readonly Dictionary<string, Handler> Commands = new(StringComparer.OrdinalIgnoreCase);
    internal bool Sealed;

    public void On<T>(Action<IServer, T> handler) where T : IServerEvent
    {
        ObjectDisposedException.ThrowIf(Sealed, this);
        ArgumentNullException.ThrowIfNull(handler);
        if (!typeof(T).IsSealed)
            throw new ArgumentException("Register a concrete event type.");
        Events.Add((typeof(T), new Handler(module, (server, value) => handler(server, (T)value))));
    }

    public void Command(string name, Action<IServer, CommandContext> handler, string? permission = null)
    {
        ObjectDisposedException.ThrowIf(Sealed, this);
        ArgumentNullException.ThrowIfNull(handler);
        if (!Validation.Identifier(name) || (permission != null && !Validation.Identifier(permission)))
            throw new ArgumentException("Invalid command or permission name.");
        if (!Commands.TryAdd(name, new Handler(module, (server, value) => handler(server, (CommandContext)value), permission)))
            throw new InvalidOperationException($"Duplicate command /{name}.");
    }
}
