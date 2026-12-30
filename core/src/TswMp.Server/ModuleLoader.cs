using System.Reflection;
using System.Runtime.Loader;
using TswMp.Api;

namespace TswMp.Server;

/// <summary>Loads trusted IServerModule implementations from DLLs in a directory.</summary>
public static class ModuleLoader
{
    public sealed record LoadedModuleType(string AssemblyPath, Type ModuleType, Func<IServerModule> Factory);

    public static List<LoadedModuleType> LoadFromDirectory(string directory, Action<string>? log = null)
    {
        var results = new List<LoadedModuleType>();
        if (!Directory.Exists(directory))
            return results;

        foreach (string dll in Directory.GetFiles(directory, "*.dll", SearchOption.TopDirectoryOnly).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            string fileName = Path.GetFileName(dll);
            if (fileName.Equals("TswMp.Api.dll", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("TswMp.Core.dll", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("TswMp.Protocol.dll", StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                string fullPath = Path.GetFullPath(dll);
                var alc = new ModuleLoadContext(fullPath);
                var asm = alc.LoadFromAssemblyPath(fullPath);
                foreach (var type in asm.GetExportedTypes())
                {
                    if (type.IsAbstract || type.IsInterface || !typeof(IServerModule).IsAssignableFrom(type))
                        continue;
                    var ctor = type.GetConstructor(Type.EmptyTypes);
                    if (ctor == null)
                    {
                        log?.Invoke($"module skipped ({type.FullName}): missing public parameterless constructor");
                        continue;
                    }
                    results.Add(new LoadedModuleType(fullPath, type, () => (IServerModule)ctor.Invoke(null)));
                    log?.Invoke($"module discovered: {type.FullName} from {fileName}");
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"module load error ({fileName}): {ex.GetType().Name}: {ex.Message}");
            }
        }
        return results;
    }

    private sealed class ModuleLoadContext(string pluginPath) : AssemblyLoadContext(isCollectible: false)
    {
        private readonly AssemblyDependencyResolver _resolver = new(pluginPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // Always share TswMp.Api from the host's default context so IServerModule types match.
            if (string.Equals(assemblyName.Name, "TswMp.Api", StringComparison.OrdinalIgnoreCase))
                return null;
            string? resolved = _resolver.ResolveAssemblyToPath(assemblyName);
            return resolved != null ? LoadFromAssemblyPath(resolved) : null;
        }
    }
}
