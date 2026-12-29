using SpeedWatch;
using TswMp.Api;
using TswMp.Core;

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.WriteLine("TSW MP • локальный пример с вымышленными данными");
var room = new ServerRoom(new RoomInfo("demo", "Osten"))
    .AddModule(new SpeedWatchModule());

var driver = new PlayerId(1);
var dispatcher = new PlayerId(2);
var train = new TrainId(146);
var track = new RailPosition(Guid.Parse("1234567890ABCDEF1234567890ABCDEF"), 0.25, 1);
room.Start();
room.Join(driver, "Маша");
room.Join(dispatcher, "Саша", "dispatch.limit");
room.RegisterTrain(train, "br146", track);
var lease = room.ClaimDriver(driver, train) ?? throw new InvalidOperationException();

Console.WriteLine($"Маша /limit 100 → {room.Execute(driver, "/limit 100")}");
room.Execute(dispatcher, "/limit 100");
PrintMessages();
room.ReportMotion(lease, new TrainMotion(1, 0, 25));
room.Execute(driver, "/speed");
PrintMessages();

room.Advance();
room.ReportMotion(lease, new TrainMotion(2, 1.5, 30));
room.ReportMotion(lease, new TrainMotion(3, 3, 30));
PrintMessages();

room.Leave(driver);
var replacement = room.ClaimDriver(dispatcher, train) ?? throw new InvalidOperationException();
bool stale = room.ReportMotion(lease, new TrainMotion(4, 4.5, 30));
Console.WriteLine($"Принят кадр прежнего машиниста → {(stale ? "да" : "нет")}");
room.ReportMotion(replacement, new TrainMotion(1, 5, 20));
room.Execute(dispatcher, "/speed");
PrintMessages();
room.Stop();
PrintMessages();

void PrintMessages()
{
    foreach (var item in room.DrainOutput())
    {
        if (item is not Message m) throw new InvalidOperationException(item.ToString());
        var target = m.Recipient is { } id ? room.Players[id].Name : "Все";
        Console.WriteLine($"[{target}] {m.Text}");
    }
}
