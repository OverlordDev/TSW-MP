using System.Globalization;
using TswMp.Api;
using TswMp.Protocol;

namespace TswMp.Server;

/// <summary>
/// Metrostroi-style server dispatcher module:
///   /open &lt;id&gt; [hp1|hp2|sh1|vr1|vr2]  — open a signal (server decides &amp; pushes to all clients)
///   /close &lt;id&gt;                        — close a signal to Hp0 (RED)
///   /sigauto &lt;id&gt;                      — hand signal back to automatic interlocking
///   /signals [filter]                  — list nearby/matching signal IDs
/// Also broadcasts SPAD violations into chat.
/// </summary>
public sealed class SignalDispatchModule : IServerModule
{
    private readonly SignalCatalogue? _catalogue;
    private readonly string? _permission;
    private readonly Dictionary<long, (PlayerId Sender, string Label, string ActionText, bool Broadcast)> _pending = [];

    public string Name => "SignalDispatch";

    public SignalDispatchModule(SignalCatalogue? catalogue, string? permission = null)
    {
        _catalogue = catalogue;
        _permission = permission;
    }

    public void Configure(IModuleBuilder builder)
    {
        builder.Command("open", OnOpen, _permission,
            "Открыть светофор со стороны сервера", "/open <id> [hp1|hp2|sh1]", "sigopen");
        builder.Command("close", OnClose, _permission,
            "Закрыть светофор на красный (Hp0)", "/close <id>", "sigclose");
        builder.Command("sigauto", OnAuto, _permission,
            "Вернуть светофор в авторежим централизации", "/sigauto <id>");
        builder.Command("signals", OnSignals, null,
            "Показать ID светофоров рядом или по фильтру", "/signals [фильтр]", "sigs");

        builder.On<RequestCompleted>((server, ev) =>
        {
            if (!_pending.Remove(ev.RequestId, out var info)) return;
            if (ev.Accepted)
            {
                string msg = $"[Диспетчер] Светофор {info.Label}: {info.ActionText}";
                if (info.Broadcast) server.Broadcast(msg);
                else if (server.Players.ContainsKey(info.Sender)) server.SendMessage(info.Sender, msg);
            }
            else if (server.Players.ContainsKey(info.Sender))
            {
                server.SendMessage(info.Sender, $"Не удалось изменить {info.Label}: {ev.Reason}");
            }
        });

        builder.On<PlayerLeft>((_, ev) =>
        {
            foreach (long id in _pending.Where(kv => kv.Value.Sender == ev.Player.Id).Select(kv => kv.Key).ToArray())
                _pending.Remove(id);
        });

        builder.On<SignalViolationDetected>((server, ev) =>
        {
            double kmh = Math.Abs(ev.SpeedMps) * 3.6;
            server.Broadcast(string.Create(CultureInfo.InvariantCulture,
                $"[SPAD] Поезд net:{ev.Train.Id.Value} проехал красный {ev.SignalName} на {kmh:F0} км/ч (+{ev.OvershootM:F1} м)"));
        });
    }

    private void OnOpen(IServer server, CommandContext ctx)
    {
        var parts = ctx.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 2)
        {
            server.SendMessage(ctx.Sender.Id, "Использование: /open <id> [hp1|hp2|sh1]");
            return;
        }
        string aspectToken = parts.Length == 2 ? parts[1] : "Hp1";
        if (!TryNormalizeOpenAspect(aspectToken, out string aspect, out string human))
        {
            server.SendMessage(ctx.Sender.Id, "Доступные показания: hp1 (зелёный), hp2 (зелёный+жёлтый), sh1 (маневровый), vr1, vr2");
            return;
        }
        Submit(server, ctx.Sender.Id, parts[0], aspect, $"открыт ({human})", broadcast: true);
    }

    private void OnClose(IServer server, CommandContext ctx)
    {
        var parts = ctx.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 1)
        {
            server.SendMessage(ctx.Sender.Id, "Использование: /close <id>");
            return;
        }
        Submit(server, ctx.Sender.Id, parts[0], "Hp0", "закрыт (Hp0 красный)", broadcast: true);
    }

    private void OnAuto(IServer server, CommandContext ctx)
    {
        var parts = ctx.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 1)
        {
            server.SendMessage(ctx.Sender.Id, "Использование: /sigauto <id>");
            return;
        }
        Submit(server, ctx.Sender.Id, parts[0], "auto", "авторежим", broadcast: true);
    }

    private static string ShortAspect(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "?";
        string s = raw;
        if (s.StartsWith("Asp_", StringComparison.Ordinal)) s = s[4..];
        if (s.EndsWith("_C", StringComparison.Ordinal)) s = s[..^2];
        return s;
    }

    private static string JoinCapped(string prefix, IEnumerable<string> parts, int maxLen = 175)
    {
        var sb = new System.Text.StringBuilder(prefix);
        bool first = true;
        foreach (string p in parts)
        {
            string sep = first ? "" : ", ";
            if (sb.Length + sep.Length + p.Length > maxLen - 3)
            {
                if (!first) sb.Append("...");
                break;
            }
            sb.Append(sep).Append(p);
            first = false;
        }
        return sb.ToString();
    }

    private void OnSignals(IServer server, CommandContext ctx)
    {
        string filter = ctx.Arguments.Trim();
        var items = new List<string>();

        if (!string.IsNullOrEmpty(filter) && _catalogue != null)
        {
            foreach (var sig in _catalogue.Signals.Values)
            {
                string shortGuid = GuidWire.ToHexUpper(sig.Guid)[..8];
                if (sig.SignalIdText.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    shortGuid.StartsWith(filter, StringComparison.OrdinalIgnoreCase))
                {
                    string name = string.IsNullOrEmpty(sig.SignalIdText) ? shortGuid : $"{sig.SignalIdText}[{shortGuid}]";
                    items.Add(name);
                    if (items.Count >= 16) break;
                }
            }
            if (items.Count == 0)
            {
                server.SendMessage(ctx.Sender.Id, $"Светофоры по запросу «{filter}» не найдены.");
                return;
            }
            server.SendMessage(ctx.Sender.Id, JoinCapped($"Светофоры ({items.Count}): ", items));
            return;
        }

        // Default: show signals currently observed around this player (or everyone if spectator)
        var observed = server.Signals.Values
            .Where(s => s.Key.Observer == ctx.Sender.Id)
            .Take(16)
            .ToArray();
        if (observed.Length == 0)
            observed = server.Signals.Values.DistinctBy(s => s.Key.Signal).Take(16).ToArray();

        if (observed.Length == 0)
        {
            server.SendMessage(ctx.Sender.Id, "Рядом нет загруженных светофоров. Попробуйте /signals 86_ZU");
            return;
        }

        foreach (var obs in observed)
        {
            string shortGuid = GuidWire.ToHexUpper(obs.Key.Id)[..8];
            string? catName = _catalogue?.GetSignal(obs.Key.Signal)?.SignalIdText;
            string label = !string.IsNullOrEmpty(catName) ? catName : shortGuid;
            items.Add($"{label}({ShortAspect(obs.Aspect)})");
        }
        server.SendMessage(ctx.Sender.Id, JoinCapped("Рядом: ", items));
    }

    private void Submit(IServer server, PlayerId sender, string query, string aspect, string actionText, bool broadcast)
    {
        if (!TryResolveSignal(server, query, out var signalId, out string label, out string? error))
        {
            server.SendMessage(sender, error ?? "Светофор не найден.");
            return;
        }
        long reqId = server.Request(new SetSignal(signalId.Id, aspect, signalId.Ribbon));
        _pending[reqId] = (sender, label, actionText, broadcast);
    }

    private bool TryResolveSignal(IServer server, string rawQuery, out SignalId signalId, out string label, out string? error)
    {
        signalId = default;
        label = rawQuery;
        error = null;
        string q = rawQuery.Trim();
        if (string.IsNullOrEmpty(q))
        {
            error = "Укажите ID светофора (например: /open 86_ZU3).";
            return false;
        }

        // 1. Exact GUID or 8+ hex prefix against catalogue
        bool isHex = q.Length >= 6 && q.All(Uri.IsHexDigit);
        if (_catalogue != null)
        {
            if (GuidWire.TryParseHex32(q, out var exactGuid) || Guid.TryParse(q, out exactGuid))
            {
                var byGuid = _catalogue.Signals.Values.Where(s => s.Guid == exactGuid).Take(2).ToArray();
                if (byGuid.Length == 1)
                {
                    signalId = byGuid[0].Key;
                    label = string.IsNullOrEmpty(byGuid[0].SignalIdText) ? GuidWire.ToHexUpper(byGuid[0].Guid)[..8] : byGuid[0].SignalIdText;
                    return true;
                }
            }

            // 2. Exact case-insensitive SignalIdText (e.g. "86_ZU3", "F_354", "84_P15")
            var exact = _catalogue.Signals.Values
                .Where(s => !string.IsNullOrEmpty(s.SignalIdText) &&
                    s.SignalIdText.Equals(q, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (exact.Length == 1)
            {
                signalId = exact[0].Key;
                label = exact[0].SignalIdText;
                return true;
            }
            if (exact.Length > 1)
            {
                string choices = string.Join(", ", exact.Take(4).Select(s => GuidWire.ToHexUpper(s.Guid)[..8]));
                error = $"Найдено {exact.Length} светофора с именем {q}. Укажите короткий ID: {choices}";
                return false;
            }

            // 3. Short hex GUID prefix (for unnamed signals whose 3D nameplate displays 8-char hex)
            if (isHex)
            {
                string upper = q.ToUpperInvariant();
                var byPrefix = _catalogue.Signals.Values
                    .Where(s => GuidWire.ToHexUpper(s.Guid).StartsWith(upper, StringComparison.Ordinal))
                    .Take(5)
                    .ToArray();
                if (byPrefix.Length == 1)
                {
                    signalId = byPrefix[0].Key;
                    label = string.IsNullOrEmpty(byPrefix[0].SignalIdText)
                        ? GuidWire.ToHexUpper(byPrefix[0].Guid)[..8]
                        : byPrefix[0].SignalIdText;
                    return true;
                }
                if (byPrefix.Length > 1)
                {
                    error = $"Префикс {upper} неоднозначен ({byPrefix.Length} совпадений), введите больше символов.";
                    return false;
                }
            }
        }

        // 4. Fallback: match against live observed signals on any route (even outside Osten catalogue)
        if (isHex || Guid.TryParse(q, out _))
        {
            string upper = q.Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
            var live = server.Signals.Values
                .Select(s => s.Key.Signal)
                .Distinct()
                .Where(s => GuidWire.ToHexUpper(s.Id).StartsWith(upper, StringComparison.Ordinal))
                .Take(2)
                .ToArray();
            if (live.Length == 1)
            {
                signalId = live[0];
                label = GuidWire.ToHexUpper(live[0].Id)[..8];
                return true;
            }
        }

        error = $"Светофор «{q}» не найден. Список рядом: /signals";
        return false;
    }

    private static bool TryNormalizeOpenAspect(string raw, out string aspect, out string human)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "hp1":
            case "asp_hp1_c":
            case "green":
            case "clear":
            case "1":
                aspect = "Hp1"; human = "Hp1 зелёный"; return true;
            case "hp2":
            case "asp_hp2_c":
            case "yellow":
            case "caution":
            case "2":
                aspect = "Hp2"; human = "Hp2 зелёный+жёлтый"; return true;
            case "sh1":
            case "asp_sh1_c":
            case "shunt":
                aspect = "Sh1"; human = "Sh1 маневровый"; return true;
            case "vr0":
            case "asp_vr0_c":
                aspect = "Vr0"; human = "Vr0"; return true;
            case "vr1":
            case "asp_vr1_c":
                aspect = "Vr1"; human = "Vr1"; return true;
            case "vr2":
            case "asp_vr2_c":
                aspect = "Vr2"; human = "Vr2"; return true;
            default:
                aspect = ""; human = ""; return false;
        }
    }
}
