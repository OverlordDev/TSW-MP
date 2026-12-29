using TswMp.Api;

namespace SpeedWatch;

/// <summary>One instance per room. This assembly references only TswMp.Api.</summary>
public sealed class SpeedWatchModule : IServerModule
{
    public string Name => "SpeedWatch";
    private int _limitKmh = 120;
    private readonly HashSet<TrainId> _warned = [];

    public void Configure(IModuleBuilder builder)
    {
        builder.Command("speed", ShowSpeed);
        builder.Command("limit", ChangeLimit, "dispatch.limit");
        builder.On<TrainMoved>(Watch);
        builder.On<DriverChanged>((_, e) => _warned.Remove(e.TrainId));
        builder.On<TrainRemoved>((_, e) => _warned.Remove(e.TrainId));
    }

    private void ShowSpeed(IServer server, CommandContext command)
    {
        var driver = command.Sender.Id;
        var train = server.Trains.Values.FirstOrDefault(t => t.Driver == driver);
        string text = train?.Motion is { } motion
            ? $"Скорость {Math.Abs(motion.SpeedMps) * 3.6:0.#} км/ч. Лимит {_limitKmh} км/ч."
            : "Нет данных о скорости вашего поезда.";
        server.SendMessage(driver, text);
    }

    private void ChangeLimit(IServer server, CommandContext command)
    {
        if (!int.TryParse(command.Arguments, out int limit) || limit is < 10 or > 400)
        {
            server.SendMessage(command.Sender.Id, "Укажите лимит от 10 до 400 км/ч. Например, /limit 100");
            return;
        }
        if (_limitKmh != limit) _warned.Clear();
        _limitKmh = limit;
        server.Broadcast($"Диспетчер установил лимит {limit} км/ч.");
    }

    private void Watch(IServer server, TrainMoved e)
    {
        if (e.Train.Driver is not { } driver) return;
        double speed = Math.Abs(e.Motion.SpeedMps) * 3.6;
        if (speed <= _limitKmh - 3) _warned.Remove(e.Train.Id);
        if (speed > _limitKmh && _warned.Add(e.Train.Id))
            server.SendMessage(driver, $"Превышение скорости! {speed:0.#} км/ч при лимите {_limitKmh} км/ч.");
    }
}
