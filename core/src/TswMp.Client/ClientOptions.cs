using System.Globalization;

namespace TswMp.Client;

/// <summary>CLI &amp; runtime configuration of the bridge and its built-in server.</summary>
public sealed class ClientOptions
{
    public const int DefaultPort = 27777;
    public const int MaxPlayersLimit = 8;

    public string? Server { get; set; }
    public bool Serve { get; set; }
    public int Port { get; set; } = DefaultPort;
    public string Bind { get; set; } = "0.0.0.0";
    public int MaxPlayers { get; set; } = MaxPlayersLimit;
    public int MinSwitchPeers { get; set; } = 1;
    public bool Spectate { get; set; }
    public string Drive { get; set; } = "me";
    public string? Name { get; set; }
    public bool NoChat { get; set; }
    public bool NoCab { get; set; }
    public bool PassengerDoors { get; set; }
    public bool NoPeople { get; set; }
    public bool NoSignalLabels { get; set; }
    public bool Record { get; set; }
    public string Route { get; set; } = "TrainingCentre";
    /// <summary>null = automatic (kinematic for net:* trains), true = force kinematic, false = effort only.</summary>
    public bool? Kinematic { get; set; }
    public double Gain { get; set; } = 2.9;
    public double MaxSpeed { get; set; } = 41.0;
    public double MaxDistance { get; set; } = 100000.0;
    public string RunDirectory { get; set; } = DefaultRunDirectory();

    // C# server / overlay integration options
    public string? HudExePath { get; set; }
    public string? StationsIndexPath { get; set; }
    public string? TrackSectionsIndexPath { get; set; }
    public bool AuthorityShadow { get; set; }
    public string? ShadowConfigPath { get; set; }
    public bool ServerSignals { get; set; }
    public int AutoRouteHops { get; set; } = 3;
    public string? ModulesDirectory { get; set; }
    public string? StorageDirectory { get; set; }
    public string RoomPassword { get; set; } = "";
    public bool StrictAuth { get; set; }
    public int HttpStatusPort { get; set; }
    public string HttpStatusHost { get; set; } = "127.0.0.1";
    public int? ApiPort { get; set; }
    public string? ApiKey { get; set; }
    public bool Verbose { get; set; }

    /// <summary>The mod folder, the one with lua/tswmp.lua: above the program or above the current folder.</summary>
    public static string? FindModRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            var dir = new DirectoryInfo(start);
            for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
                foreach (string candidate in new[] { dir.FullName, Path.Combine(dir.FullName, "mod") })
                    if (File.Exists(Path.Combine(candidate, "lua", "tswmp.lua")))
                        return candidate;
        }
        return null;
    }

    public static string DefaultRunDirectory()
    {
        string? mod = FindModRoot();
        return mod != null ? Path.Combine(mod, "run") : Path.Combine(Environment.CurrentDirectory, "run");
    }

    public string ResolveHudExePath()
    {
        if (!string.IsNullOrWhiteSpace(HudExePath)) return HudExePath;
        string? mod = FindModRoot();
        return mod != null
            ? Path.Combine(mod, "native", "TSWChat.exe")
            : Path.Combine(RunDirectory, "..", "native", "TSWChat.exe");
    }

    public string? ResolveStationsIndexPath()
    {
        if (!string.IsNullOrWhiteSpace(StationsIndexPath)) return StationsIndexPath;
        if (Route != "Osten") return null;
        // Data taken out of the game is not part of the repository; without it stations stay off.
        string? mod = FindModRoot();
        if (mod == null) return null;
        string path = Path.Combine(mod, "data", "wuppertal-stations.json");
        return File.Exists(path) ? path : null;
    }

    public string ResolveNickname()
    {
        if (!string.IsNullOrWhiteSpace(Name)) return Name;
        string? mod = FindModRoot();
        if (mod != null)
            return ChatHudBridge.ReadNickname(Path.Combine(mod, "nickname.txt"));
        return ChatHudBridge.ReadNickname(Path.Combine(RunDirectory, "..", "nickname.txt"));
    }

    public (string Host, int Port) ResolveServerEndpoint()
    {
        string raw = string.IsNullOrWhiteSpace(Server) ? "127.0.0.1" : Server.Trim();
        int colon = raw.LastIndexOf(':');
        if (colon > 0 && !raw.Contains(']') && int.TryParse(raw[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int explicitPort))
            return (raw[..colon], explicitPort);
        return (raw, Port);
    }

    public static ClientOptions ParseArgs(string[] args)
    {
        var opts = new ClientOptions();
        bool kinematicSet = false;
        bool effortSet = false;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {a}");
            switch (a)
            {
                case "--server": opts.Server = Next(); break;
                case "--serve": opts.Serve = true; break;
                case "--port": opts.Port = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--bind": opts.Bind = Next(); break;
                case "--max-players":
                    opts.MaxPlayers = int.Parse(Next(), CultureInfo.InvariantCulture);
                    if (opts.MaxPlayers < 2 || opts.MaxPlayers > MaxPlayersLimit)
                        throw new ArgumentException($"--max-players must be between 2 and {MaxPlayersLimit}");
                    break;
                case "--min-switch-peers":
                    opts.MinSwitchPeers = int.Parse(Next(), CultureInfo.InvariantCulture);
                    if (opts.MinSwitchPeers < 1 || opts.MinSwitchPeers > MaxPlayersLimit)
                        throw new ArgumentException($"--min-switch-peers must be between 1 and {MaxPlayersLimit}");
                    break;
                case "--spectate": opts.Spectate = true; break;
                case "--drive": opts.Drive = Next(); break;
                case "--name": opts.Name = Next(); break;
                case "--no-chat": opts.NoChat = true; break;
                case "--no-cab": opts.NoCab = true; break;
                case "--passenger-doors": opts.PassengerDoors = true; break;
                case "--no-people": opts.NoPeople = true; break;
                case "--no-signal-labels": opts.NoSignalLabels = true; break;
                case "--record": opts.Record = true; break;
                case "--route":
                    opts.Route = Next();
                    if (!WorldSync.Routes.ContainsKey(opts.Route))
                        throw new ArgumentException($"Unsupported route '{opts.Route}'. Choose: {string.Join(", ", WorldSync.Routes.Keys)}");
                    break;
                case "--kinematic":
                    if (effortSet) throw new ArgumentException("Cannot combine --kinematic and --effort");
                    kinematicSet = true;
                    opts.Kinematic = true;
                    break;
                case "--effort":
                    if (kinematicSet) throw new ArgumentException("Cannot combine --kinematic and --effort");
                    effortSet = true;
                    opts.Kinematic = false;
                    break;
                case "--gain": opts.Gain = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--max-speed": opts.MaxSpeed = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--max-distance": opts.MaxDistance = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--run": opts.RunDirectory = Next(); break;
                case "--hud-exe": opts.HudExePath = Next(); break;
                case "--stations": opts.StationsIndexPath = Next(); break;
                case "--track-sections": opts.TrackSectionsIndexPath = Next(); break;
                case "--authority-shadow": opts.AuthorityShadow = true; break;
                case "--shadow-config": opts.ShadowConfigPath = Next(); break;
                case "--server-signals": opts.ServerSignals = true; break;
                case "--auto-route-hops":
                    opts.AutoRouteHops = Math.Clamp(int.Parse(Next(), CultureInfo.InvariantCulture), 1, 8);
                    break;
                case "--modules": opts.ModulesDirectory = Next(); break;
                case "--storage": opts.StorageDirectory = Next(); break;
                case "--password": opts.RoomPassword = Next(); break;
                case "--strict-auth": opts.StrictAuth = true; break;
                case "--http-port": opts.HttpStatusPort = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--http-host": opts.HttpStatusHost = Next(); break;
                case "--api-port": opts.ApiPort = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--api-key": opts.ApiKey = Next(); break;
                case "-v":
                case "--verbose": opts.Verbose = true; break;
                default:
                    throw new ArgumentException($"Unknown option: {a}");
            }
        }
        return opts;
    }

    public static string UsageText =>
        "Usage: TswMp.Client [--serve | --server HOST[:PORT]] [--port 27777] [--route TrainingCentre|Osten] " +
        "[--name NICK] [--password PASSWORD] [--strict-auth] [--drive me|ID] [--spectate] [--kinematic|--effort] [--no-chat] [--no-cab] " +
        "[--passenger-doors] [--no-people] [--no-signal-labels] [--record] [--run DIR] [--modules DIR] [--track-sections FILE] [--authority-shadow] [--shadow-config FILE] [--server-signals] [--auto-route-hops N] [--http-port PORT]";
}
