using System.Text.Json;
using TswMp.Api;

namespace TswMp.Server;

public sealed class ServerConfig
{
    public string Host { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 27777;
    public int MaxPlayers { get; set; } = 8;
    public int MaxTrains { get; set; } = 64;
    public int TickRate { get; set; } = 20;
    public int MinSwitchPeers { get; set; } = 1;
    public double ClientTimeoutSeconds { get; set; } = 10.0;
    public int MaxStateRatePerSecond { get; set; } = 60;
    public bool StrictAuth { get; set; } = false;
    public string RoomPassword { get; set; } = "";
    public string? TrainsStorePath { get; set; }
    public string? StationsIndexPath { get; set; }
    public string? SignalsCataloguePath { get; set; }
    public string? TrackSectionsIndexPath { get; set; }
    public bool AuthorityShadow { get; set; }
    public bool ServerSignals { get; set; }
    public int AutoRouteHops { get; set; } = 3;
    public string? SignalDispatchPermission { get; set; }
    // Approximate coverage behind the front RailFix for observation only.
    // A JSON map replaces these defaults. Missing formations have unknown occupancy.
    public Dictionary<string, double> ShadowTrainLengthsM { get; set; } = new(StringComparer.Ordinal)
    {
        [Br422.Formation] = 70.0,
    };
    public string? ModulesDirectory { get; set; }
    public string? StorageDirectory { get; set; }
    public int HttpStatusPort { get; set; } = 0;
    public string HttpStatusHost { get; set; } = "127.0.0.1";
    public bool EnableBuiltInHelp { get; set; } = true;
    public bool Verbose { get; set; } = false;
    public List<string> DefaultPermissions { get; set; } = [];
    public Dictionary<string, List<string>> PermissionsByName { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<ulong, List<string>> PermissionsByPeer { get; set; } = [];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    public static ServerConfig LoadJson(string path)
    {
        var config = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(path), JsonOptions) ?? new ServerConfig();
        config.ShadowTrainLengthsM ??= [];
        return config;
    }

    // --serve only imports trial lengths and explicit shadow dispatcher permissions.
    public void ImportShadowSettings(string path)
    {
        var cfg = LoadJson(path);
        ShadowTrainLengthsM = cfg.ShadowTrainLengthsM;
        foreach (var (peer, rights) in cfg.PermissionsByPeer)
            if (rights.Contains(ShadowRouteModule.Permission, StringComparer.OrdinalIgnoreCase))
                PermissionsByPeer[peer] = [ShadowRouteModule.Permission];
    }

    public string[] ResolvePermissions(string playerName, ulong? peerId)
    {
        var set = new HashSet<string>(DefaultPermissions, StringComparer.OrdinalIgnoreCase);
        if (PermissionsByName.TryGetValue(playerName.Trim(), out var byName))
            foreach (var p in byName) set.Add(p);
        if (peerId.HasValue && PermissionsByPeer.TryGetValue(peerId.Value, out var byPeer))
            foreach (var p in byPeer) set.Add(p);
        return [.. set];
    }

    public static ServerConfig ParseArgs(string[] args)
    {
        var cfg = new ServerConfig();
        // First pass: check --config
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--config")
            {
                cfg = LoadJson(args[i + 1]);
                break;
            }
        }
        // Second pass: CLI overrides
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {a}");
            switch (a)
            {
                case "--config": Next(); break;
                case "--host": cfg.Host = Next(); break;
                case "--port": cfg.Port = int.Parse(Next()); break;
                case "--max-players": cfg.MaxPlayers = int.Parse(Next()); break;
                case "--max-trains": cfg.MaxTrains = int.Parse(Next()); break;
                case "--tick-rate": cfg.TickRate = int.Parse(Next()); break;
                case "--min-switch-peers": cfg.MinSwitchPeers = int.Parse(Next()); break;
                case "--trains": cfg.TrainsStorePath = Next(); break;
                case "--stations": cfg.StationsIndexPath = Next(); break;
                case "--signals": cfg.SignalsCataloguePath = Next(); break;
                case "--track-sections": cfg.TrackSectionsIndexPath = Next(); break;
                case "--authority-shadow": cfg.AuthorityShadow = true; break;
                case "--server-signals": cfg.ServerSignals = true; break;
                case "--auto-route-hops": cfg.AutoRouteHops = int.Parse(Next()); break;
                case "--modules": cfg.ModulesDirectory = Next(); break;
                case "--storage": cfg.StorageDirectory = Next(); break;
                case "--password": cfg.RoomPassword = Next(); break;
                case "--http-port": cfg.HttpStatusPort = int.Parse(Next()); break;
                case "--http-host": cfg.HttpStatusHost = Next(); break;
                case "--strict-auth": cfg.StrictAuth = true; break;
                case "--no-builtin-help": cfg.EnableBuiltInHelp = false; break;
                case "-v":
                case "--verbose": cfg.Verbose = true; break;
                default: throw new ArgumentException($"Unknown option: {a}");
            }
        }
        return cfg;
    }
}
