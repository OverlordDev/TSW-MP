using System.Text;
using TswMp.Api;

namespace TswMp.Core;

public interface IModuleStorageFactory
{
    IModuleStorage Open(string roomName, string moduleName);
}

public sealed class InMemoryModuleStorageFactory : IModuleStorageFactory
{
    private readonly Dictionary<(string Room, string Module), InMemoryModuleStorage> _stores = [];

    public IModuleStorage Open(string roomName, string moduleName)
    {
        var key = (roomName, moduleName);
        if (!_stores.TryGetValue(key, out var store))
            _stores[key] = store = new InMemoryModuleStorage();
        return store;
    }
}

public sealed class InMemoryModuleStorage : IModuleStorage
{
    public const int MaxKeys = 256;
    public const int MaxKeyLength = 128;
    public const int MaxValueBytes = 16 * 1024;

    private readonly Dictionary<string, string> _data = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> Keys => _data.Keys;

    public string? Get(string key)
    {
        ValidateKey(key);
        return _data.GetValueOrDefault(key);
    }

    public void Set(string key, string value)
    {
        ValidateKey(key);
        ArgumentNullException.ThrowIfNull(value);
        if (Encoding.UTF8.GetByteCount(value) > MaxValueBytes)
            throw new ArgumentException($"Storage value exceeds {MaxValueBytes} bytes.", nameof(value));
        if (!_data.ContainsKey(key) && _data.Count >= MaxKeys)
            throw new InvalidOperationException($"Module storage limit ({MaxKeys} keys) reached.");
        _data[key] = value;
    }

    public bool Remove(string key)
    {
        ValidateKey(key);
        return _data.Remove(key);
    }

    public static void ValidateKey(string key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > MaxKeyLength ||
            !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':'))
            throw new ArgumentException($"Invalid storage key '{key}'.", nameof(key));
    }
}
