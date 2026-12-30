using System.Text;
using TswMp.Api;

namespace TswMp.Server;

/// <summary>Built-in utility module providing /help, /online, and /trains.</summary>
public sealed class CoreUtilityModule : IServerModule
{
    public string Name => "Core";

    public void Configure(IModuleBuilder builder)
    {
        builder.Command("help", ShowHelp, permission: null,
            description: "Список доступных команд", usage: "/help", "h");
        builder.Command("online", ShowOnline, permission: null,
            description: "Кто сейчас в комнате", usage: "/online", "who");
        builder.Command("trains", ShowTrains, permission: null,
            description: "Список поездов в комнате", usage: "/trains");
    }

    private static void ShowHelp(IServer s, CommandContext ctx)
    {
        var all = s.Commands
            .Where(c => c.Permission == null || s.HasPermission(ctx.Sender.Id, c.Permission))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (all.Count == 0)
        {
            s.SendMessage(ctx.Sender.Id, "Доступных команд нет.");
            return;
        }
        string query = ctx.Arguments.Trim().TrimStart('/');
        if (!string.IsNullOrEmpty(query))
        {
            var found = all.FirstOrDefault(c => c.Name.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                c.Aliases.Any(a => a.Equals(query, StringComparison.OrdinalIgnoreCase)));
            if (found == null)
            {
                s.SendMessage(ctx.Sender.Id, $"Команда /{query} не найдена.");
                return;
            }
            string detail = $"/{found.Name}" +
                (string.IsNullOrEmpty(found.Description) ? "" : $" — {found.Description}") +
                (string.IsNullOrEmpty(found.Usage) ? "" : $" ({found.Usage})");
            if (detail.Length > 175) detail = detail[..172] + "...";
            s.SendMessage(ctx.Sender.Id, detail);
            return;
        }
        string full = "Команды: " + string.Join("; ", all.Select(c =>
            string.IsNullOrEmpty(c.Description) ? $"/{c.Name}" : $"/{c.Name} — {c.Description}"));
        if (full.Length <= 175)
        {
            s.SendMessage(ctx.Sender.Id, full);
            return;
        }
        string compact = "Команды: " + string.Join(", ", all.Select(c => $"/{c.Name}"));
        if (compact.Length > 175) compact = compact[..172] + "...";
        s.SendMessage(ctx.Sender.Id, compact);
    }

    private static void ShowOnline(IServer s, CommandContext ctx)
    {
        var names = s.Players.Values.Select(p => p.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase);
        string line = $"В сети ({s.Players.Count}/{s.Room.MaxPlayers}): " + string.Join(", ", names);
        if (line.Length > 175) line = line[..172] + "...";
        s.SendMessage(ctx.Sender.Id, line);
    }

    private static void ShowTrains(IServer s, CommandContext ctx)
    {
        if (s.Trains.Count == 0)
        {
            s.SendMessage(ctx.Sender.Id, "Поездов в комнате пока нет.");
            return;
        }
        var sb = new StringBuilder($"Поезда ({s.Trains.Count}): ");
        bool first = true;
        foreach (var t in s.Trains.Values)
        {
            string driver = t.Driver is { } d && s.Players.TryGetValue(d, out var p) ? p.Name : "свободен";
            string part = $"{t.Formation}#{t.Id.Value:X8} ({driver})";
            if (!first) sb.Append(", ");
            if (sb.Length + part.Length > 172) { sb.Append("..."); break; }
            sb.Append(part);
            first = false;
        }
        s.SendMessage(ctx.Sender.Id, sb.ToString());
    }
}
