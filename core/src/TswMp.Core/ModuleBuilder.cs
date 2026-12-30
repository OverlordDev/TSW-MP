using TswMp.Api;

namespace TswMp.Core;

internal sealed record Handler(string Module, Action<IServer, object> Invoke, string? Permission = null);

internal sealed record ChatFilterEntry(string Module, Func<IServer, ChatFilterContext, ChatFilterAction> Filter);

internal sealed record RegisteredCommand(string CanonicalName, Handler Handler, CommandInfo Info);

/// <summary>Staged until configuration succeeds and all command/service names are available.</summary>
internal sealed class ModuleBuilder(string module) : IModuleBuilder
{
    internal readonly List<(Type Type, Handler Handler)> Events = [];
    internal readonly Dictionary<string, RegisteredCommand> Commands = new(StringComparer.OrdinalIgnoreCase);
    internal readonly List<CommandInfo> CommandInfos = [];
    internal readonly List<ChatFilterEntry> ChatFilters = [];
    internal readonly Dictionary<Type, object> Services = [];
    internal bool Sealed;

    public void On<T>(Action<IServer, T> handler) where T : IServerEvent
    {
        ObjectDisposedException.ThrowIf(Sealed, this);
        ArgumentNullException.ThrowIfNull(handler);
        if (!typeof(T).IsSealed)
            throw new ArgumentException("Register a concrete event type.");
        Events.Add((typeof(T), new Handler(module, (server, value) => handler(server, (T)value))));
    }

    public void Command(string name, Action<IServer, CommandContext> handler, string? permission = null) =>
        Command(name, handler, permission, "", "");

    public void Command(string name, Action<IServer, CommandContext> handler, string? permission,
        string description, string usage = "", params string[] aliases)
    {
        ObjectDisposedException.ThrowIf(Sealed, this);
        ArgumentNullException.ThrowIfNull(handler);
        if (!Validation.Identifier(name) || (permission != null && !Validation.Identifier(permission)))
            throw new ArgumentException("Invalid command or permission name.");
        if ((description.Length > 0 && !Validation.Text(description, 160, 480)) ||
            (usage.Length > 0 && !Validation.Text(usage, 120, 360)))
            throw new ArgumentException("Invalid command description or usage.");
        var cleanAliases = new List<string>();
        foreach (string alias in aliases)
        {
            if (!Validation.Identifier(alias))
                throw new ArgumentException($"Invalid alias '{alias}'.");
            if (alias.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                cleanAliases.Any(a => a.Equals(alias, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Duplicate alias /{alias}.");
            cleanAliases.Add(alias);
        }

        var h = new Handler(module, (server, value) => handler(server, (CommandContext)value), permission);
        var info = new CommandInfo(name, module, permission, description, usage, cleanAliases.AsReadOnly());
        var entry = new RegisteredCommand(name, h, info);

        var allNames = new List<string>(1 + cleanAliases.Count) { name };
        allNames.AddRange(cleanAliases);
        foreach (string n in allNames)
            if (Commands.ContainsKey(n))
                throw new InvalidOperationException($"Duplicate command /{n}.");

        foreach (string n in allNames)
            Commands.Add(n, entry);
        CommandInfos.Add(info);
    }

    public void OnChatFilter(Func<IServer, ChatFilterContext, ChatFilterAction> filter)
    {
        ObjectDisposedException.ThrowIf(Sealed, this);
        ArgumentNullException.ThrowIfNull(filter);
        ChatFilters.Add(new ChatFilterEntry(module, filter));
    }

    public void RegisterService<TService>(TService service) where TService : class
    {
        ObjectDisposedException.ThrowIf(Sealed, this);
        ArgumentNullException.ThrowIfNull(service);
        if (!Services.TryAdd(typeof(TService), service))
            throw new InvalidOperationException($"Duplicate service {typeof(TService).Name}.");
    }
}
