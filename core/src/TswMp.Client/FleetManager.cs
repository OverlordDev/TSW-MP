namespace TswMp.Client;

/// <summary>
/// Manages one Follower worker per remote vehicle. Commands are serialized via IModMailbox,
/// while continuous target-*.txt streams run independently.
/// </summary>
public sealed class FleetManager
{
    private readonly object _workersLock = new();
    private readonly Dictionary<string, (uint Pid, CancellationTokenSource Cts, Task Task)> _workers = new(StringComparer.Ordinal);

    public ConnectionLink Link { get; }
    public IModMailbox Mod { get; }
    public IGameTelemetryApi Telemetry { get; }
    public string? Mine { get; }
    public ClientOptions Options { get; }
    public WorldSync World { get; }
    public Action<string> Say { get; }
    public DriveRecorder? Recorder { get; }

    public FleetManager(
        ConnectionLink link,
        IModMailbox mod,
        IGameTelemetryApi telemetry,
        string? mine,
        ClientOptions options,
        WorldSync world,
        Action<string> say,
        DriveRecorder? recorder = null)
    {
        Link = link;
        Mod = mod;
        Telemetry = telemetry;
        Mine = mine;
        Options = options;
        World = world;
        Say = say;
        Recorder = recorder;
    }

    public bool TryGetWorker(string vehicle, out uint pid, out Task task)
    {
        lock (_workersLock)
        {
            if (_workers.TryGetValue(vehicle, out var entry))
            {
                pid = entry.Pid;
                task = entry.Task;
                return true;
            }
        }
        pid = 0;
        task = Task.CompletedTask;
        return false;
    }

    public int ActiveWorkerCount
    {
        get { lock (_workersLock) return _workers.Count; }
    }

    public Dictionary<string, uint> Choose(UdpClientPeer client, double now)
    {
        var moving = new Dictionary<string, uint>(StringComparer.Ordinal);
        var legacy = new Dictionary<string, uint>(StringComparer.Ordinal);

        List<(uint Pid, string Formation, double ChangedAt)> candidates = [];
        lock (client.SyncRoot)
        {
            foreach (uint pid in client.Changed.Keys.OrderBy(k => k))
            {
                if (!client.Roster.TryGetValue(pid, out var rInfo) || !client.Others.ContainsKey(pid))
                    continue;
                candidates.Add((pid, rInfo.Formation, client.Changed[pid]));
            }
        }

        Dictionary<string, uint> currentMap;
        lock (_workersLock)
            currentMap = _workers.ToDictionary(kv => kv.Key, kv => kv.Value.Pid, StringComparer.Ordinal);

        Dictionary<uint, double> changedLookup = candidates.ToDictionary(c => c.Pid, c => c.ChangedAt);

        foreach (var (pid, formation, changedAt) in candidates)
        {
            string tag = formation.Split('|', 2)[0];
            string? vehicle = World.VehicleOf(tag);
            if (string.IsNullOrEmpty(vehicle) || vehicle == Mine) continue;

            uint? current = currentMap.TryGetValue(vehicle, out uint curPid) ? curPid : null;
            double stale = now - changedAt;
            if (stale >= 1.0 && (current != pid || stale >= 5.0)) continue;

            bool multi = Options.Kinematic ?? tag.StartsWith("net:", StringComparison.Ordinal);
            var choices = multi ? moving : legacy;
            if (!choices.TryGetValue(vehicle, out uint oldPid) ||
                (stale < 1.0 && (current == pid || now - changedLookup[oldPid] >= 1.0)))
            {
                choices[vehicle] = pid;
            }
        }

        if (moving.Count > 0)
        {
            int limit = Math.Max(1, ClientOptions.MaxPlayersLimit - 1);
            return moving.Take(limit).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        }

        foreach (string v in currentMap.Keys)
            if (legacy.TryGetValue(v, out uint lPid))
                return new Dictionary<string, uint>(StringComparer.Ordinal) { [v] = lPid };
        foreach (var kv in legacy)
            return new Dictionary<string, uint>(StringComparer.Ordinal) { [kv.Key] = kv.Value };

        return new Dictionary<string, uint>(StringComparer.Ordinal);
    }

    public async Task ReconcileAsync(UdpClientPeer? client, Dictionary<string, uint> wanted, CancellationToken ct)
    {
        var retired = new List<(CancellationTokenSource Cts, Task Task)>();
        lock (_workersLock)
        {
            foreach (var (vehicle, entry) in _workers.ToArray())
            {
                if (!wanted.TryGetValue(vehicle, out uint wantPid) || wantPid != entry.Pid || entry.Task.IsCompleted)
                {
                    _workers.Remove(vehicle);
                    entry.Cts.Cancel();
                    retired.Add((entry.Cts, entry.Task));
                }
            }
        }

        foreach (var (cts, task) in retired)
        {
            try { await task; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Say($"copy failed: {ex.Message}"); }
            finally { cts.Dispose(); }
        }

        if (client == null) return;

        foreach (var (vehicle, pid) in wanted)
        {
            lock (_workersLock)
            {
                if (_workers.ContainsKey(vehicle)) continue;
                var workerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var follower = new Follower(Link, Mod, Telemetry, Mine, Options, World, Say, Recorder);
                var task = Task.Run(() => follower.RunAsync(client, pid, vehicle, workerCts.Token), workerCts.Token);
                _workers[vehicle] = (pid, workerCts, task);
            }
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        UdpClientPeer? previous = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = Link.Client;
                if (!ReferenceEquals(client, previous))
                {
                    await ReconcileAsync(null, new Dictionary<string, uint>(StringComparer.Ordinal), ct);
                    previous = client;
                }
                if (client != null)
                {
                    var wanted = Choose(client, GameClock.MonotonicSeconds());
                    await ReconcileAsync(client, wanted, ct);
                }
                await Task.Delay(50, ct);
            }
        }
        finally
        {
            await ReconcileAsync(null, new Dictionary<string, uint>(StringComparer.Ordinal), CancellationToken.None);
        }
    }
}
