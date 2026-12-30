using System.Text;
using TswMp.Client;

Console.OutputEncoding = Encoding.UTF8;

if (args.Length > 0 && args[0] == "compare")
{
    try { return DriveComparator.RunCli(args[1..], Console.Out); }
    catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 2; }
}

if (args.Length > 0 && args[0] == "replay")
{
    using var replayCts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; replayCts.Cancel(); };
    return await ReplayBot.RunCliAsync(args[1..], replayCts.Token);
}

ClientOptions options;
try
{
    options = ClientOptions.ParseArgs(args);
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine(ClientOptions.UsageText);
    return 2;
}

Directory.CreateDirectory(options.RunDirectory);
string logPath = Path.Combine(options.RunDirectory, "bridge.log");
object logLock = new();

void Say(string text)
{
    string line = $"{DateTime.Now:HH:mm:ss} {text}";
    lock (logLock)
    {
        Console.WriteLine(line);
        try { File.AppendAllText(logPath, line + Environment.NewLine, Encoding.UTF8); }
        catch { }
    }
}

if (!options.Serve && string.IsNullOrWhiteSpace(options.Server))
{
    Console.Write("IP address of your friend's PC (empty if this PC hosts): ");
    string answer = (Console.ReadLine() ?? "").Trim();
    if (string.IsNullOrEmpty(answer))
    {
        options.Serve = true;
        options.Server = null;
    }
    else
    {
        options.Serve = false;
        options.Server = answer;
    }
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

try
{
    await BridgeSession.RunBridgeAsync(options, Say, ct: cts.Token);
    return 0;
}
catch (OperationCanceledException)
{
    return 0;
}
catch (Exception ex)
{
    Say(ex.ToString());
    return 1;
}
