using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;

namespace CSConfig.Hosting;

public static class HostPluginLoader
{
    public const string PluginEnvironmentVariable = "CSCONFIG_HOST_PLUGIN";

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly HashSet<string> CoreExcludedAssemblies = new(StringComparer.OrdinalIgnoreCase)
    {
        "CSConfig.Config.dll",
        "CSConfig.Hardware.dll",
        "CSConfig.Codegen.dll",
        "CSConfig.Hosting.dll",
        "CSConfig.Cli.dll",
        "CSConfig.Wpf.dll",
        "CSConfig.AuthorCompiler.dll"
    };

    private static readonly HashSet<string> SharedContractSimpleNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CSConfig.Hosting",
        "CSConfig.Config",
        "CSConfig.Hardware",
        "CSConfig.Codegen"
    };

    private static readonly ConcurrentDictionary<string, IHostAdapter> LoadedByPath = new(PathComparer);

    public static IHostAdapter? TryDiscover(string? hostIdOrPluginPath = null)
    {
        string? explicitArg = string.IsNullOrWhiteSpace(hostIdOrPluginPath) ? null : hostIdOrPluginPath.Trim();
        string? envValue = Environment.GetEnvironmentVariable(PluginEnvironmentVariable);
        string? envPlugin = string.IsNullOrWhiteSpace(envValue) ? null : envValue.Trim();

        string? selector = explicitArg ?? envPlugin;
        if (selector != null)
        {
            if (HasPathSyntax(selector))
            {
                if (Directory.Exists(selector))
                    return DiscoverFromCandidates(EnumerateDirectoryDlls(selector), requestedId: null);

                return LoadFromAssemblyPath(selector);
            }

            if (Directory.Exists(selector))
            {
                var dirAdapter = DiscoverFromCandidates(EnumerateDirectoryDlls(selector), requestedId: null);
                if (dirAdapter != null)
                    return dirAdapter;
            }
        }

        return DiscoverFromCandidates(EnumerateCandidatePaths(), requestedId: selector);
    }

    private static IHostAdapter? DiscoverFromCandidates(IEnumerable<string> candidates, string? requestedId)
    {
        var adapters = new List<(string Path, IHostAdapter Adapter)>();
        var seenModules = new HashSet<Guid>();
        var seenIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (string path in candidates)
        {
            if (!TryHasHostAdapterMetadata(path))
                continue;

            var adapter = LoadFromAssemblyPath(path);
            Guid mvid = adapter.GetType().Assembly.ManifestModule.ModuleVersionId;
            if (!seenModules.Add(mvid))
                continue;

            string id = adapter.Metadata.Id;
            if (!seenIds.TryAdd(id, path))
                throw new InvalidOperationException(
                    $"Duplicate host plugin id '{id}' found in '{seenIds[id]}' and '{path}'.");

            adapters.Add((path, adapter));
        }

        if (requestedId != null)
        {
            foreach (var (_, adapter) in adapters)
            {
                if (string.Equals(adapter.Metadata.Id, requestedId, StringComparison.OrdinalIgnoreCase))
                    return adapter;
            }
            return null;
        }

        if (adapters.Count == 0)
            return null;

        if (adapters.Count > 1)
        {
            string available = string.Join(", ", adapters.Select(a => $"'{a.Adapter.Metadata.Id}' ({a.Path})"));
            throw new InvalidOperationException(
                $"Multiple host plugins were discovered ({available}). Specify a host id or plugin path, or set {PluginEnvironmentVariable}.");
        }

        return adapters[0].Adapter;
    }

    public static IHostAdapter DiscoverRequired(string? hostIdOrPluginPath = null)
    {
        if (TryDiscover(hostIdOrPluginPath) is { } adapter)
            return adapter;

        string? effectiveSelector = !string.IsNullOrWhiteSpace(hostIdOrPluginPath)
            ? hostIdOrPluginPath.Trim()
            : Environment.GetEnvironmentVariable(PluginEnvironmentVariable)?.Trim();

        if (!string.IsNullOrWhiteSpace(effectiveSelector))
            throw new InvalidOperationException(
                $"Host plugin '{effectiveSelector}' was not found. Check hosts/*/*.dll, CSConfig.*.dll, or {PluginEnvironmentVariable}.");

        throw new InvalidOperationException(
            $"No host plugin was found. Provide a plugin under hosts/*/*.dll or CSConfig.*.dll, or set {PluginEnvironmentVariable}.");
    }

    public static IHostAdapter LoadFromAssemblyPath(string assemblyPath)
    {
        if (string.IsNullOrWhiteSpace(assemblyPath))
            throw new ArgumentException("Plugin assembly path cannot be empty.", nameof(assemblyPath));

        string fullPath = Path.GetFullPath(assemblyPath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Host plugin assembly not found: {fullPath}", fullPath);

        return LoadedByPath.GetOrAdd(fullPath, static path =>
        {
            if (!TryHasHostAdapterMetadata(path, throwOnInvalidPe: true))
                throw new InvalidDataException($"Assembly '{path}' does not declare [assembly: {nameof(HostAdapterAttribute)}].");

            Assembly assembly;
            try
            {
                var context = new PluginLoadContext(path);
                assembly = context.LoadFromAssemblyPath(path);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to load host plugin '{path}': {ex.Message}", ex);
            }

            var attr = assembly.GetCustomAttribute<HostAdapterAttribute>()
                ?? throw new InvalidDataException(
                    $"Assembly '{path}' declares {nameof(HostAdapterAttribute)} from an incompatible contract assembly.");

            Type adapterType = attr.AdapterType
                ?? throw new InvalidDataException($"[HostAdapter] in '{path}' has a null AdapterType.");

            if (adapterType.IsAbstract || adapterType.IsInterface || adapterType.ContainsGenericParameters || !typeof(IHostAdapter).IsAssignableFrom(adapterType))
                throw new InvalidDataException(
                    $"Host adapter type '{adapterType.FullName}' in '{path}' must be a concrete implementation of {nameof(IHostAdapter)}.");

            IHostAdapter instance;
            try
            {
                instance = (IHostAdapter)(Activator.CreateInstance(adapterType)
                    ?? throw new InvalidOperationException($"Activator.CreateInstance returned null for '{adapterType.FullName}'."));
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Failed to instantiate host adapter '{adapterType.FullName}' from '{path}': {ex.Message}", ex);
            }

            if (instance.Metadata == null || string.IsNullOrWhiteSpace(instance.Metadata.Id))
                throw new InvalidDataException($"Host adapter '{adapterType.FullName}' in '{path}' returned empty Metadata.Id.");

            return instance;
        });
    }

    private static bool HasPathSyntax(string candidate) =>
        candidate.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
        candidate.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0 ||
        Path.IsPathRooted(candidate) ||
        candidate is "." or "..";

    private static IEnumerable<string> EnumerateDirectoryDlls(string directory)
    {
        foreach (string dll in Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly)
                     .OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            string full = Path.GetFullPath(dll);
            if (!Path.GetFileName(full).EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase))
                yield return full;
        }
    }

    private static IReadOnlyList<string> EnumerateCandidatePaths()
    {
        var ordered = new List<string>();
        var seen = new HashSet<string>(PathComparer);

        void AddFile(string file)
        {
            string full = Path.GetFullPath(file);
            string fileName = Path.GetFileName(full);
            if (fileName.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase))
                return;
            if (seen.Add(full))
                ordered.Add(full);
        }

        string baseDir = AppContext.BaseDirectory;
        string hostsDir = Path.Combine(baseDir, "hosts");
        if (Directory.Exists(hostsDir))
        {
            foreach (string subDir in Directory.EnumerateDirectories(hostsDir)
                         .OrderBy(Path.GetFileName, StringComparer.Ordinal))
            {
                foreach (string dll in Directory.EnumerateFiles(subDir, "*.dll", SearchOption.TopDirectoryOnly)
                             .OrderBy(Path.GetFileName, StringComparer.Ordinal))
                    AddFile(dll);
            }
        }

        if (Directory.Exists(baseDir))
        {
            foreach (string dll in Directory.EnumerateFiles(baseDir, "CSConfig.*.dll", SearchOption.TopDirectoryOnly)
                         .OrderBy(Path.GetFileName, StringComparer.Ordinal))
            {
                string fileName = Path.GetFileName(dll);
                if (!CoreExcludedAssemblies.Contains(fileName))
                    AddFile(dll);
            }
        }

        return ordered;
    }

    private static bool TryHasHostAdapterMetadata(string dllPath, bool throwOnInvalidPe = false)
    {
        try
        {
            using var stream = File.OpenRead(dllPath);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
                return false;

            var metadata = peReader.GetMetadataReader();
            if (!metadata.IsAssembly)
                return false;

            string expectedNs = typeof(HostAdapterAttribute).Namespace!;
            const string expectedName = nameof(HostAdapterAttribute);

            foreach (var attrHandle in metadata.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attr = metadata.GetCustomAttribute(attrHandle);
                switch (attr.Constructor.Kind)
                {
                    case HandleKind.MemberReference:
                    {
                        var mr = metadata.GetMemberReference((MemberReferenceHandle)attr.Constructor);
                        if (mr.Parent.Kind != HandleKind.TypeReference)
                            continue;
                        var tr = metadata.GetTypeReference((TypeReferenceHandle)mr.Parent);
                        if (metadata.StringComparer.Equals(tr.Namespace, expectedNs) &&
                            metadata.StringComparer.Equals(tr.Name, expectedName))
                            return true;
                        break;
                    }
                    case HandleKind.MethodDefinition:
                    {
                        var md = metadata.GetMethodDefinition((MethodDefinitionHandle)attr.Constructor);
                        var td = metadata.GetTypeDefinition(md.GetDeclaringType());
                        if (metadata.StringComparer.Equals(td.Namespace, expectedNs) &&
                            metadata.StringComparer.Equals(td.Name, expectedName))
                            return true;
                        break;
                    }
                }
            }
            return false;
        }
        catch (BadImageFormatException ex) when (throwOnInvalidPe)
        {
            throw new InvalidDataException($"File '{dllPath}' is not a valid .NET assembly.", ex);
        }
        catch (BadImageFormatException) when (!throwOnInvalidPe)
        {
            return false;
        }
        catch (IOException) when (!throwOnInvalidPe)
        {
            return false;
        }
    }

    private sealed class PluginLoadContext(string pluginPath)
        : AssemblyLoadContext(name: Path.GetFileNameWithoutExtension(pluginPath), isCollectible: false)
    {
        private readonly AssemblyDependencyResolver resolver = new(pluginPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string? simpleName = assemblyName.Name;
            if (simpleName != null && SharedContractSimpleNames.Contains(simpleName))
            {
                foreach (var loaded in Default.Assemblies)
                {
                    if (string.Equals(loaded.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                        return loaded;
                }
                return Default.LoadFromAssemblyName(assemblyName);
            }

            if (simpleName != null && simpleName.StartsWith("Microsoft.CodeAnalysis", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var loaded in Default.Assemblies)
                {
                    if (string.Equals(loaded.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                        return loaded;
                }
                try
                {
                    return Default.LoadFromAssemblyName(assemblyName);
                }
                catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException or IOException)
                {
                    // Fall through to plugin resolver if the default ALC cannot locate Roslyn.
                }
            }

            string? resolvedPath = resolver.ResolveAssemblyToPath(assemblyName);
            if (resolvedPath != null)
                return LoadFromAssemblyPath(resolvedPath);

            return null;
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            string? path = resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path != null ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;
        }
    }
}
