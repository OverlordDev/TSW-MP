using System.Globalization;
using TswMp.Api;
using TswMp.Protocol;

namespace TswMp.Server;

/// <summary>Dispatcher trial only. The route request never sets a signal or moves a turnout.</summary>
internal sealed class ShadowRouteModule(SignalCatalogue? catalogue) : IServerModule
{
    internal const string Permission = "dispatch.shadow";
    private const string Usage = "/shadowroute <signal name or GUID> <route index> <net number or clear>";
    private readonly Dictionary<long, PlayerId> _pending = [];
    public string Name => "ShadowDispatch";

    public void Configure(IModuleBuilder builder)
    {
        builder.Command("shadowroute", Execute, Permission, "Test a route in shadow mode", Usage);
        builder.On<RequestCompleted>((server, result) =>
        {
            if (_pending.Remove(result.RequestId, out var sender) && server.Players.ContainsKey(sender))
                server.SendMessage(sender, result.Reason);
        });
        builder.On<PlayerLeft>((_, ev) =>
        {
            foreach (var id in _pending.Where(kv => kv.Value == ev.Player.Id).Select(kv => kv.Key).ToArray())
                _pending.Remove(id);
        });
    }

    private void Execute(IServer server, CommandContext ctx)
    {
        void Reply(string text) => server.SendMessage(ctx.Sender.Id, text);
        var args = ctx.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (server.Room.Route != "Osten" || catalogue == null) { Reply("Osten signals unavailable"); return; }
        if (args.Length != 3 || !short.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var index))
        { Reply(Usage); return; }
        bool byId = Guid.TryParse(args[0], out var guid);
        var candidates = catalogue.Signals.Values.Where(s => byId ? s.Guid == guid :
            s.SignalIdText.Equals(args[0], StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (candidates.Length != 1) { Reply("Unknown or ambiguous signal. Use its GUID."); return; }
        TrainId? train = null;
        if (!args[2].Equals("clear", StringComparison.OrdinalIgnoreCase))
        {
            if (!uint.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out uint net) ||
                !server.Trains.ContainsKey(new TrainId(net)))
            { Reply("Unknown train. Use its decimal net number."); return; }
            train = new TrainId(net);
        }
        long request = server.Request(new SetRouteReservation(candidates[0].Key, index, train));
        _pending[request] = ctx.Sender.Id;
    }
}
