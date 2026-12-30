using System.Net;
using System.Text.Json;
using TswMp.Client;
using TswMp.Protocol;

internal static partial class ClientTests
{
    private static async Task UntilAsync(Func<bool> ready, string message, CancellationToken ct)
    {
        double end = GameClock.MonotonicSeconds() + 5;
        while (!ready())
        {
            if (GameClock.MonotonicSeconds() >= end) throw new TimeoutException(message);
            await Task.Delay(20, ct);
        }
    }

    private static async Task CheckWorldAsync(Action<bool, string?> check)
    {
        string tmp = Directory.CreateTempSubdirectory("tswmp-world-").FullName;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = cts.Token;
            var options = new ClientOptions { Bind = "127.0.0.1", Port = 0, StrictAuth = true, Route = "Osten", RunDirectory = tmp };
            await using var server = EmbeddedServerRunner.Start(options, tmp, _ => { });
            var address = new IPEndPoint(IPAddress.Loopback, server.BoundPort);
            var junction = Guid.NewGuid();
            var vehicle = Guid.NewGuid().ToString("N").ToUpperInvariant();
            var ribbon = Guid.NewGuid().ToString("N").ToUpperInvariant();
            int position = 0;
            var mod = new MockModMailbox(tmp);
            mod.OnCommand = command => command.Split(' ')[0] switch
            {
                "level" => "level: WuppertalMap",
                "count" => "count: vehicles=1 session=abc",
                "jids" => "jids: " + GuidWire.ToHexUpper(junction),
                "jstates" => $"jstates: {Volatile.Read(ref position)}",
                "near" => $"near: ribbon={ribbon} pos=0.25 dir=0 nearest=100m",
                "spawn" => $"spawned: id={vehicle}",
                "where" => "where: along=0",
                "remove" => "removed: is gone",
                _ => null,
            };
            var world = new WorldSync(address, mod, _ => { }, route: options.Route);
            world.RememberPeer();
            var link = new ConnectionLink(address,
                new HelloPacket("tester", world.Room, world.Route, "spectator|none", "", world.Switches.Node), _ => { });
            world.Link = link;
            string path = Path.Combine(WorldSync.StorageDir(tmp, options.Route), "add.txt");
            File.WriteAllText(path, "br146");
            var sync = world.RunAsync(ct, 0.08);
            var join = link.KeepAsync(ct);
            try
            {
                await UntilAsync(() => world.Switches.Ready && world.Trains.Count == 1 && world.Unsent.IsEmpty,
                    "world changes not acknowledged", ct);
                uint net = world.Trains.Keys.Single();
                check(server.Host.KeptTrainCount(world.Room) == 1 && world.VehicleOf($"net:{net}") == vehicle,
                    "spawned train is bound and registered");
                Volatile.Write(ref position, 1);
                await UntilAsync(() => world.Switches.ConfirmedLayout?.States.GetValueOrDefault(junction) == 1 &&
                    world.Switches.Server.GetValueOrDefault(junction).Revision == 1, "switch did not converge", ct);

                var first = link.Client;
                link.Restart();
                await UntilAsync(() => link.Client != null && link.Client != first && world.Switches.Ready,
                    "new seat connection did not confirm switches", ct);
                File.WriteAllText(path, "remove all");
                await UntilAsync(() => world.Trains[net].Formation == ProtocolConstants.GoneFormation &&
                    world.Unsent.IsEmpty && world.Local.IsEmpty, "removal not acknowledged", ct);
                check(server.Host.KeptTrainCount(world.Room) == 0, "train removed after reconnect");
            }
            finally
            {
                cts.Cancel();
                try { await Task.WhenAll(join, sync); } catch (OperationCanceledException) { }
            }
        }
        finally { Directory.Delete(tmp, true); }
    }

    private static async Task CheckReplayAsync(Action<bool, string?> check)
    {
        string tmp = Directory.CreateTempSubdirectory("tswmp-replay-auth-").FullName;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var options = new ClientOptions { Bind = "127.0.0.1", Port = 0, RoomPassword = "test", RunDirectory = tmp };
            await using var server = EmbeddedServerRunner.Start(options, tmp, _ => { });
            var replay = ReplayBot.ReplayOptions.ParseArgs(["play", "local", "--server",
                $"127.0.0.1:{server.BoundPort}", "--password", "test"]);
            var train = new WireTrain(17, "br146", Guid.NewGuid(), .25, 0);
            await ReplayBot.TellServerTrainAsync(replay, train, cts.Token);
            check(server.Host.KeptTrainCount("coop") == 1, "bot registered train");
            await ReplayBot.TellServerTrainAsync(replay, new(17, ProtocolConstants.GoneFormation, Guid.Empty, 0, 0), cts.Token);
            check(server.Host.KeptTrainCount("coop") == 0, "bot removed train");
        }
        finally { Directory.Delete(tmp, true); }
    }

    private static void CheckConcurrentWorld(Action<bool, string?> check)
    {
        string tmp = Directory.CreateTempSubdirectory("tswmp-bind-").FullName;
        try
        {
            var world = new WorldSync(new IPEndPoint(IPAddress.Loopback, 1), new MockModMailbox(tmp), _ => { });
            world.Trains[1] = new(1, "br422", Guid.NewGuid(), .5, 0);
            string first = new('A', 32), second = new('B', 32);
            Parallel.Invoke(
                () => { for (int i = 0; i < 500; i++) { world.Bind(1, [first, second]); world.Forget(); } },
                () => { for (int i = 0; i < 120; i++) world.Save(); },
                () =>
                {
                    for (int i = 0; i < 500; i++)
                    {
                        string tag = world.Tag(second);
                        check(tag == "net:1" || tag == second, "only a complete binding can change the tag");
                        using var doc = JsonDocument.Parse(world.SerializeState());
                        var state = doc.RootElement;
                        bool bound = state.GetProperty("local").TryGetProperty("1", out var anchor);
                        check(bound == state.TryGetProperty("members", out var members), "atomic binding");
                        if (bound) check(anchor.GetString() == members.GetProperty("1")[0].GetString(), "consistent anchor");
                    }
                });
            world.Bind(1, [first, second]);
            world.Save();
            var restored = new WorldSync(new IPEndPoint(IPAddress.Loopback, 1), new MockModMailbox(tmp), _ => { });
            check(restored.Tag(second) == "net:1", "saved binding is readable");
        }
        finally { Directory.Delete(tmp, true); }
    }
}
