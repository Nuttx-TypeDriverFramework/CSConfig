using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;

namespace CSConfig.Hardware;

public static class SdkAssemblyNaming
{
    public static string SanitizeModuleId(string? rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId))
            return "module";

        var sb = new StringBuilder(rawId.Length);
        foreach (char c in rawId.Trim())
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
                sb.Append(c);
            else
                sb.Append('_');
        }

        string sanitized = sb.ToString().Trim('.');
        return sanitized.Length > 0 ? sanitized : "module";
    }

    public static string SocAssemblyName(string socId) => $"{SanitizeModuleId(socId)}.soc";
    public static string DeviceAssemblyName(string deviceId) => $"{SanitizeModuleId(deviceId)}.device";
    public static string BoardAssemblyName(string boardId) => $"{SanitizeModuleId(boardId)}.board";
    public static string DerivedAssemblyName(string boardId) => $"{SanitizeModuleId(boardId)}.derived";

    public static string SocDllFileName(string socId) => $"{SocAssemblyName(socId)}.dll";
    public static string DeviceDllFileName(string deviceId) => $"{DeviceAssemblyName(deviceId)}.dll";
    public static string BoardDllFileName(string boardId) => $"{BoardAssemblyName(boardId)}.dll";
}

public sealed class SdkAssemblyLoadContext : AssemblyLoadContext
{
    private readonly record struct CacheKey(AssemblyLoadContext ParentHostAlc, string Kind, string ContentHash)
    {
        public bool Equals(CacheKey other) =>
            ReferenceEquals(ParentHostAlc, other.ParentHostAlc) &&
            string.Equals(Kind, other.Kind, StringComparison.Ordinal) &&
            string.Equals(ContentHash, other.ContentHash, StringComparison.Ordinal);

        public override int GetHashCode() =>
            HashCode.Combine(
                RuntimeHelpers.GetHashCode(ParentHostAlc),
                StringComparer.Ordinal.GetHashCode(Kind),
                StringComparer.Ordinal.GetHashCode(ContentHash));
    }

    private static readonly ConcurrentDictionary<CacheKey, (SdkAssemblyLoadContext Alc, Assembly Assembly)> CachedSingle = new();
    private readonly AssemblyLoadContext parentHostAlc;
    private readonly AssemblyDependencyResolver? dependencyResolver;
    private readonly string? probeDirectory;
    private readonly ConcurrentDictionary<string, Assembly> pinnedBySimpleName = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Assembly> loadedExtraByHash = new(StringComparer.Ordinal);

    private SdkAssemblyLoadContext(
        string name,
        AssemblyLoadContext parentHostAlc,
        IEnumerable<Assembly>? pinnedAssemblies = null,
        string? componentAssemblyPath = null)
        : base(name, isCollectible: false)
    {
        this.parentHostAlc = parentHostAlc ?? Default;
        if (!string.IsNullOrWhiteSpace(componentAssemblyPath))
        {
            string fullComponentPath = Path.GetFullPath(componentAssemblyPath);
            dependencyResolver = new AssemblyDependencyResolver(fullComponentPath);
            probeDirectory = Path.GetDirectoryName(fullComponentPath);
        }
        if (pinnedAssemblies is not null)
        {
            foreach (var asm in pinnedAssemblies)
                PinAssembly(asm);
        }
    }

    internal void PinAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        if (assembly.GetName().Name is { Length: > 0 } simpleName)
        {
            if (pinnedBySimpleName.TryGetValue(simpleName, out var existing) &&
                !ReferenceEquals(existing, assembly))
            {
                throw new InvalidDataException(
                    $"Assembly '{simpleName}' collides on simple name with pinned assembly '{existing.FullName}'.");
            }
            pinnedBySimpleName[simpleName] = assembly;
        }
    }

    private static void ValidatePinnedDependencies(
        IReadOnlyList<Assembly> pinnedDeps,
        Assembly? baseBoardAssembly = null)
    {
        ArgumentNullException.ThrowIfNull(pinnedDeps);
        string? baseSimpleName = baseBoardAssembly?.GetName().Name;
        var seenByName = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
        foreach (var dep in pinnedDeps)
        {
            ArgumentNullException.ThrowIfNull(dep);
            string? depName = dep.GetName().Name;
            if (!string.IsNullOrWhiteSpace(depName))
            {
                if (baseBoardAssembly is not null &&
                    !string.IsNullOrWhiteSpace(baseSimpleName) &&
                    string.Equals(depName, baseSimpleName, StringComparison.OrdinalIgnoreCase) &&
                    !ReferenceEquals(dep, baseBoardAssembly))
                {
                    throw new InvalidDataException(
                        $"Pinned dependency assembly '{depName}' collides on simple name with base board assembly '{baseSimpleName}'.");
                }
                if (seenByName.TryGetValue(depName, out var existing) && !ReferenceEquals(existing, dep))
                {
                    throw new InvalidDataException(
                        $"Duplicate pinned dependency assembly simple name '{depName}' with distinct assembly instances.");
                }
                seenByName[depName] = dep;
            }
        }
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        string? simpleName = assemblyName.Name;
        if (string.IsNullOrWhiteSpace(simpleName))
            return null;

        if (pinnedBySimpleName.TryGetValue(simpleName, out var pinned))
            return pinned;

        if (dependencyResolver is not null)
        {
            if (IsRuntimeCoreAssembly(simpleName))
                return null;

            // Unify already-loaded host/shared contract assemblies (e.g. CSConfig.Hardware, CSConfig.NuttX)
            // with the parent ALC so BoardDefinition / IChip / IDeviceNode type identities match.
            if (TryResolveFromParentHost(assemblyName, simpleName, includeDefaultLoadedScan: true) is { } hostAsm)
                return hostAsm;

            if (dependencyResolver.ResolveAssemblyToPath(assemblyName) is { Length: > 0 } resolvedPath &&
                File.Exists(resolvedPath))
            {
                return LoadFromPathWithoutLock(resolvedPath);
            }

            if (!string.IsNullOrWhiteSpace(probeDirectory))
            {
                string siblingPath = Path.Combine(probeDirectory, simpleName + ".dll");
                if (File.Exists(siblingPath))
                    return LoadFromPathWithoutLock(siblingPath);
            }

            return null;
        }

        if (!ReferenceEquals(parentHostAlc, Default))
        {
            return TryResolveFromParentHost(assemblyName, simpleName, includeDefaultLoadedScan: false);
        }

        return null;
    }

    private Assembly? TryResolveFromParentHost(
        AssemblyName assemblyName,
        string simpleName,
        bool includeDefaultLoadedScan)
    {
        if (includeDefaultLoadedScan || !ReferenceEquals(parentHostAlc, Default))
        {
            foreach (var loaded in parentHostAlc.Assemblies)
            {
                if (string.Equals(loaded.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                    return loaded;
            }
        }

        if (!ReferenceEquals(parentHostAlc, Default) && !IsRuntimeCoreAssembly(simpleName))
        {
            try
            {
                return parentHostAlc.LoadFromAssemblyName(assemblyName);
            }
            catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException or IOException)
            {
                // Fall through to component dependency resolver / Default ALC.
            }
        }

        return null;
    }

    private Assembly LoadFromPathWithoutLock(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        using var ms = new MemoryStream(bytes, writable: false);
        return LoadFromStream(ms);
    }

    private static bool IsRuntimeCoreAssembly(string simpleName) =>
        string.Equals(simpleName, "System", StringComparison.OrdinalIgnoreCase) ||
        simpleName.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(simpleName, "mscorlib", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(simpleName, "netstandard", StringComparison.OrdinalIgnoreCase);

    public static bool IsHostOrCoreAssemblyName(string simpleName) =>
        IsRuntimeCoreAssembly(simpleName) ||
        simpleName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
        simpleName.StartsWith("CSConfig.", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(simpleName, "CSConfig", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> CollectDependencyDllHashes(string fullBoardDllPath, byte[] boardBytes)
    {
        var pathCmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        string? boardDir = Path.GetDirectoryName(fullBoardDllPath);
        var resolver = new AssemblyDependencyResolver(fullBoardDllPath);
        var seen = new HashSet<string>(pathCmp) { fullBoardDllPath };
        var queue = new Queue<string>();
        var hashes = new List<(string Path, string Hash)>();

        void TryEnqueuePath(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate))
                return;
            string full = Path.GetFullPath(candidate);
            string simple = Path.GetFileNameWithoutExtension(full);
            if (IsHostOrCoreAssemblyName(simple))
                return;
            if (seen.Add(full))
                queue.Enqueue(full);
        }

        void ScanPeReferences(byte[] peBytes)
        {
            try
            {
                using var ms = new MemoryStream(peBytes, writable: false);
                using var pe = new PEReader(ms);
                if (!pe.HasMetadata)
                    return;
                var reader = pe.GetMetadataReader();
                foreach (var handle in reader.AssemblyReferences)
                {
                    var asmRef = reader.GetAssemblyReference(handle);
                    string refName = reader.GetString(asmRef.Name);
                    if (string.IsNullOrWhiteSpace(refName) || IsHostOrCoreAssemblyName(refName))
                        continue;

                    string? resolved = resolver.ResolveAssemblyToPath(new AssemblyName(refName));
                    if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
                    {
                        TryEnqueuePath(resolved);
                    }
                    else if (!string.IsNullOrWhiteSpace(boardDir))
                    {
                        TryEnqueuePath(Path.Combine(boardDir, refName + ".dll"));
                    }
                }
            }
            catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or IOException)
            {
                // Ignore non-managed or unreadable PE binaries.
            }
        }

        ScanPeReferences(boardBytes);

        if (!string.IsNullOrWhiteSpace(boardDir) && Directory.Exists(boardDir))
        {
            foreach (string sibling in Directory.EnumerateFiles(boardDir, "*.dll", SearchOption.TopDirectoryOnly))
                TryEnqueuePath(sibling);
        }

        while (queue.Count > 0)
        {
            string depPath = queue.Dequeue();
            byte[] depBytes = File.ReadAllBytes(depPath);
            hashes.Add((depPath, ComputeBytesHash(depBytes)));
            ScanPeReferences(depBytes);
        }

        hashes.Sort((a, b) => pathCmp.Compare(a.Path, b.Path));
        var parts = new string[hashes.Count];
        for (int i = 0; i < hashes.Count; i++)
            parts[i] = $"{hashes[i].Path}={hashes[i].Hash}";
        return parts;
    }

    public static string ComputeBytesHash(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string ComputeCompositeHash(string tag, params IEnumerable<string> parts)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        static void Append(IncrementalHash h, string text)
        {
            h.AppendData(Encoding.UTF8.GetBytes(text));
            h.AppendData([0]);
        }

        Append(sha, tag);
        foreach (var part in parts)
            Append(sha, part);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    public static Assembly GetOrLoadSocFromPath(
        AssemblyLoadContext parentHostAlc,
        string dllPath,
        string contentHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dllPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        string fullPath = Path.GetFullPath(dllPath);
        var key = new CacheKey(parentHostAlc ?? Default, "soc-path", contentHash);
        return CachedSingle.GetOrAdd(key, k =>
        {
            var alc = new SdkAssemblyLoadContext($"SocAlc-{contentHash[..Math.Min(12, contentHash.Length)]}", k.ParentHostAlc);
            var asm = alc.LoadFromAssemblyPath(fullPath);
            alc.PinAssembly(asm);
            return (alc, asm);
        }).Assembly;
    }

    public static Assembly GetOrLoadDeviceFromPath(
        AssemblyLoadContext parentHostAlc,
        string dllPath,
        string contentHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dllPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        string fullPath = Path.GetFullPath(dllPath);
        var key = new CacheKey(parentHostAlc ?? Default, "dev-path", contentHash);
        return CachedSingle.GetOrAdd(key, k =>
        {
            var alc = new SdkAssemblyLoadContext($"DeviceAlc-{contentHash[..Math.Min(12, contentHash.Length)]}", k.ParentHostAlc);
            var asm = alc.LoadFromAssemblyPath(fullPath);
            alc.PinAssembly(asm);
            return (alc, asm);
        }).Assembly;
    }

    public static (Assembly BoardAssembly, SdkAssemblyLoadContext BoardAlc) GetOrLoadBoardFromPath(
        AssemblyLoadContext parentHostAlc,
        string boardDllPath,
        string boardHash,
        Assembly socAssembly,
        IReadOnlyList<Assembly> deviceAssemblies)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(boardDllPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(boardHash);
        ArgumentNullException.ThrowIfNull(socAssembly);
        ArgumentNullException.ThrowIfNull(deviceAssemblies);

        var pinned = new List<Assembly>(1 + deviceAssemblies.Count) { socAssembly };
        pinned.AddRange(deviceAssemblies);
        ValidatePinnedDependencies(pinned);

        string fullPath = Path.GetFullPath(boardDllPath);
        var key = new CacheKey(parentHostAlc ?? Default, "board-path", boardHash);
        var entry = CachedSingle.GetOrAdd(key, k =>
        {
            var alc = new SdkAssemblyLoadContext($"BoardAlc-{boardHash[..Math.Min(12, boardHash.Length)]}", k.ParentHostAlc, pinned);
            var asm = alc.LoadFromAssemblyPath(fullPath);
            alc.PinAssembly(asm);
            return (alc, asm);
        });
        return (entry.Assembly, entry.Alc);
    }

    public static (Assembly BoardAssembly, SdkAssemblyLoadContext BoardAlc) LoadBoardProjectAssembly(
        AssemblyLoadContext parentHostAlc,
        string boardDllPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(boardDllPath);
        string fullPath = Path.GetFullPath(boardDllPath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Board assembly not found: {fullPath}", fullPath);

        byte[] boardBytes = File.ReadAllBytes(fullPath);
        string dllHash = ComputeBytesHash(boardBytes);
        string depsPath = Path.ChangeExtension(fullPath, ".deps.json");
        string depsHash = File.Exists(depsPath) ? ComputeBytesHash(File.ReadAllBytes(depsPath)) : string.Empty;
        IReadOnlyList<string> depHashes = CollectDependencyDllHashes(fullPath, boardBytes);
        var hashParts = new List<string>(3 + depHashes.Count) { fullPath, dllHash, depsHash };
        hashParts.AddRange(depHashes);
        string compositeHash = ComputeCompositeHash("board-project-dll", hashParts);

        var key = new CacheKey(parentHostAlc ?? Default, "board-project", compositeHash);
        var entry = CachedSingle.GetOrAdd(key, k =>
        {
            var alc = new SdkAssemblyLoadContext(
                $"BoardProjAlc-{compositeHash[..Math.Min(12, compositeHash.Length)]}",
                k.ParentHostAlc,
                pinnedAssemblies: null,
                componentAssemblyPath: fullPath);
            using var ms = new MemoryStream(boardBytes, writable: false);
            var asm = alc.LoadFromStream(ms);
            alc.PinAssembly(asm);
            return (alc, asm);
        });
        return (entry.Assembly, entry.Alc);
    }

    public static Assembly LoadDerivedIntoBoardAlc(
        SdkAssemblyLoadContext boardAlc,
        string derivedDllPath,
        string derivedHash)
    {
        ArgumentNullException.ThrowIfNull(boardAlc);
        ArgumentException.ThrowIfNullOrWhiteSpace(derivedDllPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(derivedHash);

        string fullPath = Path.GetFullPath(derivedDllPath);
        return boardAlc.loadedExtraByHash.GetOrAdd(derivedHash, _ =>
        {
            var derivedAlc = new SdkAssemblyLoadContext(
                $"DerivedAlc-{derivedHash[..Math.Min(12, derivedHash.Length)]}",
                boardAlc.parentHostAlc,
                boardAlc.pinnedBySimpleName.Values);
            var asm = derivedAlc.LoadFromAssemblyPath(fullPath);
            derivedAlc.PinAssembly(asm);
            return asm;
        });
    }

    private static (SdkAssemblyLoadContext Alc, Assembly Assembly) GetOrLoadFromBytesCore(
        AssemblyLoadContext parentHostAlc,
        string cacheKind,
        string alcPrefix,
        byte[] dllBytes,
        string compositeHash,
        IReadOnlyList<Assembly> pinnedDeps)
    {
        ValidatePinnedDependencies(pinnedDeps);

        if (StandaloneDtbCompiler.TryReadAssemblyMetadata(dllBytes, out string? incomingName, out _) &&
            !string.IsNullOrEmpty(incomingName))
        {
            foreach (var dep in pinnedDeps)
            {
                if (string.Equals(dep.GetName().Name, incomingName, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Loaded assembly '{incomingName}' collides with pinned dependency '{dep.FullName}'.");
                }
            }
        }

        var key = new CacheKey(parentHostAlc ?? Default, cacheKind, compositeHash);
        return CachedSingle.GetOrAdd(key, k =>
        {
            var alc = new SdkAssemblyLoadContext(
                $"{alcPrefix}-{compositeHash[..Math.Min(12, compositeHash.Length)]}",
                k.ParentHostAlc,
                pinnedDeps);
            using var ms = new MemoryStream(dllBytes, writable: false);
            var asm = alc.LoadFromStream(ms);
            string? loadedName = asm.GetName().Name;
            if (!string.IsNullOrEmpty(loadedName) &&
                alc.pinnedBySimpleName.TryGetValue(loadedName, out var existing) &&
                !ReferenceEquals(existing, asm))
            {
                throw new InvalidDataException(
                    $"Loaded assembly '{loadedName}' collides with pinned dependency '{existing.FullName}'.");
            }
            alc.PinAssembly(asm);
            return (alc, asm);
        });
    }

    public static Assembly GetOrLoadSdkFromBytes(
        AssemblyLoadContext parentHostAlc,
        string kind,
        byte[] dllBytes,
        string compositeHash,
        IReadOnlyList<Assembly> pinnedDeps)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(dllBytes);
        ArgumentException.ThrowIfNullOrWhiteSpace(compositeHash);
        ArgumentNullException.ThrowIfNull(pinnedDeps);

        return GetOrLoadFromBytesCore(
            parentHostAlc,
            $"{kind}-bytes",
            $"SdkAlc({kind})",
            dllBytes,
            compositeHash,
            pinnedDeps).Assembly;
    }

    public static (Assembly BoardAssembly, SdkAssemblyLoadContext BoardAlc) GetOrLoadBoardFromBytes(
        AssemblyLoadContext parentHostAlc,
        byte[] peBytes,
        string contentHash,
        IReadOnlyList<Assembly> pinnedDeps)
    {
        ArgumentNullException.ThrowIfNull(peBytes);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        ArgumentNullException.ThrowIfNull(pinnedDeps);

        var entry = GetOrLoadFromBytesCore(
            parentHostAlc,
            "board-bytes",
            "BoardAlc",
            peBytes,
            contentHash,
            pinnedDeps);
        return (entry.Assembly, entry.Alc);
    }

    public static Assembly LoadOverlayFromBytes(
        AssemblyLoadContext parentHostAlc,
        byte[] peBytes,
        string contentHash,
        Assembly baseBoardAssembly,
        IReadOnlyList<Assembly> pinnedDeps)
    {
        ArgumentNullException.ThrowIfNull(peBytes);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        ArgumentNullException.ThrowIfNull(baseBoardAssembly);
        ArgumentNullException.ThrowIfNull(pinnedDeps);

        ValidatePinnedDependencies(pinnedDeps, baseBoardAssembly);
        var allPinned = new List<Assembly>(pinnedDeps.Count + 1);
        allPinned.AddRange(pinnedDeps);
        // Pin baseBoardAssembly last so it can never be silently shadowed in OverlayAlc.
        allPinned.Add(baseBoardAssembly);
        return GetOrLoadFromBytesCore(
            parentHostAlc,
            "overlay-bytes",
            "OverlayAlc",
            peBytes,
            contentHash,
            allPinned).Assembly;
    }
}
