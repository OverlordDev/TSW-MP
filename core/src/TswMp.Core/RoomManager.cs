using TswMp.Api;

namespace TswMp.Core;

/// <summary>Serial multi-room registry. Creates one fresh module instance per room.</summary>
public sealed class RoomManager
{
    private readonly Dictionary<string, ServerRoom> _rooms = new(StringComparer.Ordinal);
    private readonly List<Func<IServerModule>> _moduleFactories = [];
    private readonly List<ITrainProfile> _profiles = [];
    private readonly IModuleStorageFactory _storageFactory;

    public IReadOnlyDictionary<string, ServerRoom> Rooms { get; }

    public RoomManager(IModuleStorageFactory? storageFactory = null)
    {
        _storageFactory = storageFactory ?? new InMemoryModuleStorageFactory();
        Rooms = _rooms.AsReadOnly();
    }

    public RoomManager AddModuleFactory(Func<IServerModule> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _moduleFactories.Add(factory);
        return this;
    }

    public RoomManager AddProfile(ITrainProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        _profiles.Add(profile);
        return this;
    }

    public ServerRoom GetOrCreate(RoomInfo info)
    {
        if (_rooms.TryGetValue(info.Name, out var existing))
            return existing;
        var room = new ServerRoom(info, _storageFactory);
        foreach (var profile in _profiles) room.RegisterProfile(profile);
        foreach (var factory in _moduleFactories) room.AddModule(factory());
        room.Start();
        _rooms.Add(info.Name, room);
        return room;
    }

    public ServerRoom? Find(string name) => _rooms.GetValueOrDefault(name);

    public bool CloseRoom(string name)
    {
        if (!_rooms.Remove(name, out var room)) return false;
        room.Stop();
        return true;
    }

    public void AdvanceAll(Action<ServerRoom, HostOutput[]>? onOutput = null)
    {
        foreach (var room in _rooms.Values.ToArray())
        {
            room.Advance();
            if (onOutput != null)
            {
                var output = room.DrainOutput();
                if (output.Length > 0) onOutput(room, output);
            }
        }
    }

    public void StopAll(Action<ServerRoom, HostOutput[]>? onOutput = null)
    {
        foreach (var name in _rooms.Keys.ToArray())
        {
            var room = _rooms[name];
            _rooms.Remove(name);
            room.Stop();
            if (onOutput != null)
            {
                var output = room.DrainOutput();
                if (output.Length > 0) onOutput(room, output);
            }
        }
    }
}
