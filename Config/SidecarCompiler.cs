using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using CSConfig.AuthorCompiler;
using CSConfig.Runtime;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace CSConfig.Config;

public sealed record CatalogBuildResult(
    string CachedDllPath,
    string RulesId,
    string[] SoftwareInputPaths,
    ConfigModule[] Modules);

public sealed record ExtraRuleInput(string Label, string FilePath);

public static class SidecarCompiler
{
    private sealed record DiscoveredSidecar(
        string LogicalSource,
        string FullPath,
        string RawText,
        long PreReadLength,
        long PreReadLastWriteTimeUtcTicks,
        SyntaxTree Tree,
        string DeclaredType,
        bool HasMenuCtor);

    internal sealed record FastStatSnapshot(
        FileStatSnapshot ExternalSymbols,
        IReadOnlyList<FileStatSnapshot> ExtraRuleInputs,
        IReadOnlyList<string> AbsentRoots,
        IReadOnlyList<string> MarkerFiles,
        IReadOnlyList<DirStatSnapshot> VisitedDirs,
        IReadOnlyList<FileStatSnapshot> SidecarFiles);

    private sealed class SidecarLoadContext() : AssemblyLoadContext(null, isCollectible: false)
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (string.Equals(assemblyName.Name, typeof(IMenu).Assembly.GetName().Name, StringComparison.Ordinal))
                return typeof(IMenu).Assembly;
            return null;
        }
    }

    private const string SidecarCacheCategory = "sidecars";
    private const bool SidecarEnableReadyToRun = true;

    private static readonly ConcurrentDictionary<string, ConfigModule[]> LoadedByHash = new(StringComparer.Ordinal);

    public static ConfigModule[] CompileOrLoad(
        IReadOnlyList<SidecarRootSpec> roots,
        string? externalSymbolsPath = null)
    {
        ArgumentNullException.ThrowIfNull(roots);
        if (TryLoadViaFastStat(roots, externalSymbolsPath, extraRuleInputs: null,
                out string fastDll, out string fastHash, out _, out _))
        {
            return LoadedByHash.GetOrAdd(fastHash, _ => LoadModulesFromImmutablePath(fastDll));
        }

        var externalSnap = CaptureOptionalFile(externalSymbolsPath, out string externalRaw);
        var sidecars = DiscoverAll(roots, out var visitedDirs, out var absentRoots, out var markerFiles);
        var (_, hash, mods) = GetOrCompileCatalog(sidecars, externalRaw, roots);
        var snapshot = BuildSnapshot(externalSnap, [], absentRoots, markerFiles, visitedDirs, sidecars);
        WriteFastStat(roots, externalSymbolsPath, extraRuleInputs: null, rulesId: null, snapshot, hash);
        return mods;
    }

    public static CatalogBuildResult BuildCatalog(
        IReadOnlyList<SidecarRootSpec> roots,
        string? externalSymbolsPath = null,
        IReadOnlyList<ExtraRuleInput>? extraRuleInputs = null)
    {
        ArgumentNullException.ThrowIfNull(roots);
        if (TryLoadViaFastStat(roots, externalSymbolsPath, extraRuleInputs,
                out string fastDll, out string fastHash, out string? fastRulesId, out string[] fastInputs) &&
            fastRulesId != null)
        {
            var fastMods = LoadedByHash.GetOrAdd(fastHash, _ => LoadModulesFromImmutablePath(fastDll));
            return new CatalogBuildResult(fastDll, fastRulesId, fastInputs, fastMods);
        }

        var externalSnap = CaptureOptionalFile(externalSymbolsPath, out string externalRaw);
        var sidecars = DiscoverAll(roots, out var visitedDirs, out var absentRoots, out var markerFiles);

        using var rulesSha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void RecordRuleInput(string name, string text)
        {
            rulesSha.AppendData(Encoding.UTF8.GetBytes(name));
            rulesSha.AppendData([0]);
            rulesSha.AppendData(Encoding.UTF8.GetBytes(SidecarDiscovery.NormalizeNewlines(text)));
            rulesSha.AppendData([0]);
        }

        rulesSha.AppendData("CSConfig catalog rules v1\0"u8);
        var extraSnapshots = new List<FileStatSnapshot>();
        if (extraRuleInputs != null)
        {
            foreach (var extra in extraRuleInputs)
            {
                var extraSnap = CaptureRequiredFile(extra.FilePath, out string text);
                extraSnapshots.Add(extraSnap);
                RecordRuleInput(extra.Label, text);
            }
        }
        foreach (var item in sidecars)
            RecordRuleInput(item.LogicalSource, item.RawText);
        string rulesId = Convert.ToHexStringLower(rulesSha.GetHashAndReset());

        var (dllPath, hash, modules) = GetOrCompileCatalog(sidecars, externalRaw, roots);
        string[] softwareInputs = sidecars.Select(s => s.FullPath).ToArray();
        var snapshot = BuildSnapshot(externalSnap, extraSnapshots, absentRoots, markerFiles, visitedDirs, sidecars);
        WriteFastStat(roots, externalSymbolsPath, extraRuleInputs, rulesId, snapshot, hash);
        return new CatalogBuildResult(dllPath, rulesId, softwareInputs, modules);
    }

    public static ConfigModule CompileSingleFile(string filePath, string? logicalSource = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string fullPath = Path.GetFullPath(filePath);
        string rawText = File.ReadAllText(fullPath, Encoding.UTF8);
        var fileTree = CSharpSyntaxTree.ParseText(
            SourceText.From(rawText, Encoding.UTF8),
            RoslynCompiler.ParseOptions,
            path: fullPath);
        var entry = SidecarDiscovery.ResolveSingleEntryPoint(fileTree, fullPath);
        string logicalKey = string.IsNullOrWhiteSpace(logicalSource)
            ? Path.GetFileName(fullPath)
            : logicalSource;
        string catalogSource = SidecarDiscovery.BuildCatalogSource(
            "WorkspaceDescriptions",
            [(logicalKey, entry.DeclaredType, entry.HasMenuConstructor)]);

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        SidecarDiscovery.AppendHashString(sha, "CSConfig.SingleFile.v2");
        SidecarDiscovery.AppendHashString(sha, typeof(IMenu).Assembly.ManifestModule.ModuleVersionId.ToString("N"));
        SidecarDiscovery.AppendHashString(sha, logicalKey);
        SidecarDiscovery.AppendHashString(sha, SidecarDiscovery.NormalizeNewlines(rawText));
        string hash = Convert.ToHexStringLower(sha.GetHashAndReset());

        string dllPath = CSConfigCache.GetOrBuildDll(SidecarCacheCategory, "single-" + hash, peStream =>
        {
            var catalogTree = CSharpSyntaxTree.ParseText(
                SourceText.From(catalogSource, Encoding.UTF8),
                RoslynCompiler.ParseOptions,
                path: "__Catalog.g.cs");
            var stage1 = RoslynCompiler.CreateCompilation("SingleStage1_" + hash[..12], [fileTree, catalogTree], optimizationLevel: OptimizationLevel.Debug);
            var lowered = LowerTree(stage1, fileTree);
            RoslynCompiler.EmitAssembly("CSConfigSingle_" + hash[..12], [lowered, catalogTree], null, null, peStream);
        });

        return LoadModulesFromDllPath(dllPath).Single();
    }

    public static string ComputeFileSha256Hex(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    public static ConfigModule[] LoadModulesFromDllPath(
        string dllPath,
        string? immutableCacheDllPath = null,
        string? expectedSha256 = null)
    {
        string? normalizedExpected = string.IsNullOrWhiteSpace(expectedSha256)
            ? null
            : expectedSha256.Trim().ToLowerInvariant();
        byte[]? workspaceBytes = null;
        string? workspaceSha256 = null;

        if (!string.IsNullOrWhiteSpace(immutableCacheDllPath) && File.Exists(immutableCacheDllPath))
        {
            string fullCachePath = Path.GetFullPath(immutableCacheDllPath);
            string? requiredSha = normalizedExpected;
            if (requiredSha == null && File.Exists(dllPath))
            {
                workspaceBytes = File.ReadAllBytes(dllPath);
                workspaceSha256 = Convert.ToHexStringLower(SHA256.HashData(workspaceBytes));
                requiredSha = workspaceSha256;
            }

            if (requiredSha != null)
            {
                try
                {
                    string cacheSha = ComputeFileSha256Hex(fullCachePath);
                    if (string.Equals(cacheSha, requiredSha, StringComparison.Ordinal))
                    {
                        return LoadedByHash.GetOrAdd(cacheSha, _ => LoadModulesFromImmutablePath(fullCachePath));
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        workspaceBytes ??= File.ReadAllBytes(dllPath);
        workspaceSha256 ??= Convert.ToHexStringLower(SHA256.HashData(workspaceBytes));
        if (normalizedExpected != null &&
            !string.Equals(workspaceSha256, normalizedExpected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Catalog assembly '{Path.GetFullPath(dllPath)}' SHA-256 '{workspaceSha256}' does not match expected '{normalizedExpected}'. Reconfigure this workspace.");
        }
        return LoadedByHash.GetOrAdd(workspaceSha256, _ => LoadModulesBytes(workspaceBytes));
    }

    private static (string DllPath, string Hash, ConfigModule[] Modules) GetOrCompileCatalog(
        IReadOnlyList<DiscoveredSidecar> sidecars,
        string externalRaw,
        IReadOnlyList<SidecarRootSpec> roots)
    {
        ValidateNames(sidecars);

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        SidecarDiscovery.AppendHashString(sha, "CSConfig.Sidecars.v4");
        SidecarDiscovery.AppendHashString(sha, typeof(IMenu).Assembly.ManifestModule.ModuleVersionId.ToString("N"));
        SidecarDiscovery.AppendHashString(sha, SidecarDiscovery.NormalizeNewlines(externalRaw));
        foreach (var item in sidecars)
        {
            SidecarDiscovery.AppendHashString(sha, item.LogicalSource);
            SidecarDiscovery.AppendHashString(sha, SidecarDiscovery.NormalizeNewlines(item.RawText));
        }
        string hash = Convert.ToHexStringLower(sha.GetHashAndReset());

        string dllPath = CSConfigCache.GetOrBuildDll(SidecarCacheCategory, hash, peStream =>
        {
            var kinds = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string ext in SidecarDiscovery.NormalizeNewlines(externalRaw).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                kinds[ext] = "string";

            var enumBlocks = new List<string>();
            foreach (var item in sidecars)
                SidecarDiscovery.CollectDeclaredSymbolsAndChoiceEnums(item.Tree.GetRoot(), kinds, enumBlocks);

            string symbolsCode = SidecarDiscovery.BuildSymbolCatalogSource(kinds, enumBlocks);
            string catalogCode = SidecarDiscovery.BuildCatalogSource(
                "WorkspaceDescriptions",
                sidecars.Select(s => (s.LogicalSource, s.DeclaredType, s.HasMenuCtor)));

            var sidecarTrees = new SyntaxTree[sidecars.Count];
            for (int i = 0; i < sidecars.Count; i++)
                sidecarTrees[i] = sidecars[i].Tree;

            var symbolsTree = CSharpSyntaxTree.ParseText(
                SourceText.From(symbolsCode, Encoding.UTF8),
                RoslynCompiler.ParseOptions,
                path: "__Symbols.g.cs");
            var catalogTree = CSharpSyntaxTree.ParseText(
                SourceText.From(catalogCode, Encoding.UTF8),
                RoslynCompiler.ParseOptions,
                path: "__WorkspaceDescriptions.g.cs");

            var stage1Trees = new SyntaxTree[sidecarTrees.Length + 2];
            Array.Copy(sidecarTrees, stage1Trees, sidecarTrees.Length);
            stage1Trees[^2] = symbolsTree;
            stage1Trees[^1] = catalogTree;

            var stage1 = RoslynCompiler.CreateCompilation("SidecarStage1_" + hash[..12], stage1Trees, optimizationLevel: OptimizationLevel.Debug);

            var loweredTrees = new SyntaxTree[sidecarTrees.Length + 2];
            Exception? firstLoweringError = null;
            Parallel.For(0, sidecarTrees.Length, (i, loopState) =>
            {
                try
                {
                    loweredTrees[i] = LowerTree(stage1, sidecarTrees[i]);
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref firstLoweringError, ex, null);
                    loopState.Stop();
                }
            });
            if (firstLoweringError != null)
                throw new InvalidDataException(firstLoweringError.Message, firstLoweringError);

            loweredTrees[^2] = symbolsTree;
            loweredTrees[^1] = catalogTree;

            string MapLogicalPath(string path)
            {
                foreach (var spec in roots)
                {
                    string slashPrefix = spec.Prefix + "/";
                    if (path.StartsWith(slashPrefix, StringComparison.Ordinal))
                        return Path.Combine(spec.RootDir, path[slashPrefix.Length..]);
                }
                return path;
            }

            RoslynCompiler.EmitAssembly("WorkspaceDescriptions_" + hash[..12], loweredTrees, null, null, peStream, MapLogicalPath);
        }, enableReadyToRun: SidecarEnableReadyToRun);

        var modules = LoadedByHash.GetOrAdd(hash, _ => LoadModulesFromImmutablePath(dllPath));
        return (dllPath, hash, modules);
    }

    private static ConfigModule[] LoadModulesFromImmutablePath(string fullDllPath)
    {
        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(fullDllPath));
        var entry = assembly.GetType("WorkspaceDescriptions", throwOnError: true)!;
        var getter = entry.GetMethod("Modules", BindingFlags.Public | BindingFlags.Static)!
            .CreateDelegate<Func<ConfigModule[]>>();
        return getter();
    }

    private static ConfigModule[] LoadModulesBytes(byte[] dllBytes)
    {
        using var ms = new MemoryStream(dllBytes, writable: false);
        var alc = new SidecarLoadContext();
        var assembly = alc.LoadFromStream(ms);
        var entry = assembly.GetType("WorkspaceDescriptions", throwOnError: true)!;
        var getter = entry.GetMethod("Modules", BindingFlags.Public | BindingFlags.Static)!
            .CreateDelegate<Func<ConfigModule[]>>();
        return getter();
    }

    internal static SyntaxTree LowerTree(CSharpCompilation stage1, SyntaxTree tree)
    {
        var root = tree.GetRoot();
        var syntaxError = tree.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
        if (syntaxError != null)
            throw new InvalidDataException(syntaxError.ToString());

        var directive = root.DescendantTrivia(descendIntoTrivia: true)
            .FirstOrDefault(t => t.IsKind(SyntaxKind.IfDirectiveTrivia));
        if (directive.RawKind != 0)
            throw BranchBinder.Error(directive.GetLocation(), "conditional compilation in an author module is unsupported; use a C# condition.");

        var changes = new List<TextChange>();
        var binder = new BranchBinder(stage1, tree);
        foreach (var statement in root.DescendantNodes().OfType<StatementSyntax>())
            binder.Lower(statement, changes);

        if (changes.Count == 0)
            return tree;

        var updatedText = tree.GetText().WithChanges(changes.OrderBy(c => c.Span.Start).ThenBy(c => c.Span.Length));
        return CSharpSyntaxTree.ParseText(updatedText, RoslynCompiler.ParseOptions, path: tree.FilePath);
    }

    private static FileStatSnapshot CaptureOptionalFile(string? filePath, out string rawText)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            rawText = "";
            return new FileStatSnapshot("", Exists: false, Length: -1L, LastWriteTimeUtcTicks: 0L);
        }

        string full = Path.GetFullPath(filePath);
        var fi = new FileInfo(full);
        if (!fi.Exists)
        {
            rawText = "";
            return new FileStatSnapshot(full, Exists: false, Length: -1L, LastWriteTimeUtcTicks: 0L);
        }

        long preLen = fi.Length;
        long preTicks = fi.LastWriteTimeUtc.Ticks;
        rawText = File.ReadAllText(full, Encoding.UTF8);
        return new FileStatSnapshot(full, Exists: true, Length: preLen, LastWriteTimeUtcTicks: preTicks);
    }

    private static FileStatSnapshot CaptureRequiredFile(string filePath, out string rawText)
    {
        string full = Path.GetFullPath(filePath);
        var fi = new FileInfo(full);
        long preLen = fi.Length;
        long preTicks = fi.LastWriteTimeUtc.Ticks;
        rawText = File.ReadAllText(full, Encoding.UTF8);
        return new FileStatSnapshot(full, Exists: true, Length: preLen, LastWriteTimeUtcTicks: preTicks);
    }

    private static FastStatSnapshot BuildSnapshot(
        FileStatSnapshot externalSymbols,
        IReadOnlyList<FileStatSnapshot> extraRuleInputs,
        IReadOnlyList<string> absentRoots,
        IReadOnlyList<string> markerFiles,
        IReadOnlyList<DirStatSnapshot> visitedDirs,
        IReadOnlyList<DiscoveredSidecar> sidecars)
    {
        var sidecarStats = new FileStatSnapshot[sidecars.Count];
        for (int i = 0; i < sidecars.Count; i++)
        {
            var sc = sidecars[i];
            sidecarStats[i] = new FileStatSnapshot(sc.FullPath, Exists: true, sc.PreReadLength, sc.PreReadLastWriteTimeUtcTicks);
        }
        return new FastStatSnapshot(externalSymbols, extraRuleInputs, absentRoots, markerFiles, visitedDirs, sidecarStats);
    }

    private static List<DiscoveredSidecar> DiscoverAll(
        IReadOnlyList<SidecarRootSpec> roots,
        out List<DirStatSnapshot> visitedDirs,
        out List<string> absentRoots,
        out List<string> markerFiles)
    {
        var dirs = new List<DirStatSnapshot>();
        var absent = new List<string>();
        var markers = new List<string>();
        var files = SidecarDiscovery.DiscoverFiles(roots, dirs, absentRoots: absent, markerFiles: markers);
        var parsed = new DiscoveredSidecar[files.Count];
        Exception? firstError = null;

        Parallel.For(0, files.Count, (i, loopState) =>
        {
            try
            {
                var file = files[i];
                var tree = CSharpSyntaxTree.ParseText(
                    SourceText.From(file.RawText, Encoding.UTF8),
                    RoslynCompiler.ParseOptions,
                    path: file.LogicalSource);
                var entry = SidecarDiscovery.ResolveSingleEntryPoint(tree, file.FullPath);
                parsed[i] = new DiscoveredSidecar(
                    file.LogicalSource,
                    file.FullPath,
                    file.RawText,
                    file.PreReadLength,
                    file.PreReadLastWriteTimeUtcTicks,
                    tree,
                    entry.DeclaredType,
                    entry.HasMenuConstructor);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref firstError, ex, null);
                loopState.Stop();
            }
        });

        if (firstError != null)
            ExceptionDispatchInfo.Capture(firstError).Throw();

        visitedDirs = dirs;
        absentRoots = absent;
        markerFiles = markers;
        return [.. parsed];
    }

    private static string ComputeFastStatPath(
        IReadOnlyList<SidecarRootSpec> roots,
        string? externalSymbolsPath,
        IReadOnlyList<ExtraRuleInput>? extraRuleInputs)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        SidecarDiscovery.AppendHashString(sha, "CSConfig.FastStat.v6");
        SidecarDiscovery.AppendHashString(sha, typeof(IMenu).Assembly.ManifestModule.ModuleVersionId.ToString("N"));
        SidecarDiscovery.AppendHashString(sha, CSConfigCache.GetReadyToRunHostIdentity());
        SidecarDiscovery.AppendHashString(sha, string.IsNullOrWhiteSpace(externalSymbolsPath) ? "" : Path.GetFullPath(externalSymbolsPath));
        if (extraRuleInputs != null)
        {
            foreach (var extra in extraRuleInputs)
                SidecarDiscovery.AppendHashString(sha, $"{extra.Label}={Path.GetFullPath(extra.FilePath)}");
        }
        foreach (var spec in roots)
        {
            string excluded = spec.ExcludedRelativeSubpaths == null
                ? ""
                : string.Join(",", spec.ExcludedRelativeSubpaths);
            SidecarDiscovery.AppendHashString(sha, $"{spec.Prefix}={Path.GetFullPath(spec.RootDir)}:{spec.StopAtMarkerFile}:{spec.MarkerFileName ?? ""}:{excluded}");
        }
        string key = Convert.ToHexStringLower(sha.GetHashAndReset());
        return Path.Combine(CSConfigCache.Root, SidecarCacheCategory, "stat-" + key + ".txt");
    }

    private static bool IsDirStatCurrent(DirStatSnapshot expected) =>
        Directory.Exists(expected.FullPath) &&
        Directory.GetLastWriteTimeUtc(expected.FullPath).Ticks == expected.LastWriteTimeUtcTicks;

    private static bool IsFileStatCurrent(FileStatSnapshot expected)
    {
        if (!expected.Exists)
            return string.IsNullOrEmpty(expected.FullPath) || !File.Exists(expected.FullPath);

        if (string.IsNullOrEmpty(expected.FullPath))
            return false;

        var fi = new FileInfo(expected.FullPath);
        return fi.Exists &&
            fi.Length == expected.Length &&
            fi.LastWriteTimeUtc.Ticks == expected.LastWriteTimeUtcTicks;
    }

    internal static bool IsSnapshotStillCurrent(FastStatSnapshot snapshot)
    {
        if (!IsFileStatCurrent(snapshot.ExternalSymbols))
            return false;
        foreach (var extra in snapshot.ExtraRuleInputs)
        {
            if (!IsFileStatCurrent(extra))
                return false;
        }
        foreach (string absentDir in snapshot.AbsentRoots)
        {
            if (Directory.Exists(absentDir))
                return false;
        }
        foreach (string markerPath in snapshot.MarkerFiles)
        {
            if (string.IsNullOrEmpty(markerPath) || !File.Exists(markerPath))
                return false;
        }
        foreach (var dir in snapshot.VisitedDirs)
        {
            if (!IsDirStatCurrent(dir))
                return false;
        }
        foreach (var file in snapshot.SidecarFiles)
        {
            if (!IsFileStatCurrent(file))
                return false;
        }
        return true;
    }

    private static bool TryLoadViaFastStat(
        IReadOnlyList<SidecarRootSpec> roots,
        string? externalSymbolsPath,
        IReadOnlyList<ExtraRuleInput>? extraRuleInputs,
        out string dllPath,
        out string sidecarHash,
        out string? rulesId,
        out string[] softwareInputs)
    {
        dllPath = "";
        sidecarHash = "";
        rulesId = null;
        softwareInputs = [];
        try
        {
            string statPath = ComputeFastStatPath(roots, externalSymbolsPath, extraRuleInputs);
            if (!File.Exists(statPath)) return false;
            string[] lines = File.ReadAllLines(statPath, Encoding.UTF8);
            if (lines.Length < 2) return false;
            string[] header = lines[0].Split('|');
            if (header.Length != 2 || header[0].Length == 0) return false;
            sidecarHash = header[0];
            rulesId = header[1].Length == 0 ? null : header[1];
            dllPath = CSConfigCache.GetDllPath(SidecarCacheCategory, sidecarHash, SidecarEnableReadyToRun);
            if (!File.Exists(dllPath)) return false;

            var inputs = new List<string>();
            for (int i = 1; i < lines.Length; i++)
            {
                string[] parts = lines[i].Split('|');
                switch (parts[0])
                {
                    case "ABSENT" when parts.Length == 2:
                        if (Directory.Exists(parts[1])) return false;
                        break;
                    case "MARKER" when parts.Length == 2:
                        if (string.IsNullOrEmpty(parts[1]) || !File.Exists(parts[1])) return false;
                        break;
                    case "DIR" when parts.Length == 3:
                        if (!IsDirStatCurrent(new DirStatSnapshot(parts[1], long.Parse(parts[2], CultureInfo.InvariantCulture))))
                            return false;
                        break;
                    case "EXT" when parts.Length == 4:
                    case "EXTRA" when parts.Length == 4:
                    case "FILE" when parts.Length == 4:
                    {
                        long len = long.Parse(parts[2], CultureInfo.InvariantCulture);
                        long ticks = long.Parse(parts[3], CultureInfo.InvariantCulture);
                        bool expectedExists = !(parts[0] == "EXT" && len == -1L);
                        if (!IsFileStatCurrent(new FileStatSnapshot(parts[1], expectedExists, len, ticks)))
                            return false;
                        if (parts[0] == "FILE")
                            inputs.Add(parts[1]);
                        break;
                    }
                    default:
                        return false;
                }
            }
            softwareInputs = inputs.ToArray();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteFastStat(
        IReadOnlyList<SidecarRootSpec> roots,
        string? externalSymbolsPath,
        IReadOnlyList<ExtraRuleInput>? extraRuleInputs,
        string? rulesId,
        FastStatSnapshot snapshot,
        string sidecarHash)
    {
        try
        {
            if (!IsSnapshotStillCurrent(snapshot))
                return;

            string statPath = ComputeFastStatPath(roots, externalSymbolsPath, extraRuleInputs);
            Directory.CreateDirectory(Path.GetDirectoryName(statPath)!);
            var sb = new StringBuilder();
            sb.Append(sidecarHash).Append('|').Append(rulesId ?? "").Append('\n');
            var ext = snapshot.ExternalSymbols;
            sb.Append("EXT|").Append(ext.FullPath).Append('|')
              .Append(ext.Exists ? ext.Length : -1L).Append('|')
              .Append(ext.Exists ? ext.LastWriteTimeUtcTicks : 0L).Append('\n');
            foreach (var extra in snapshot.ExtraRuleInputs)
            {
                sb.Append("EXTRA|").Append(extra.FullPath).Append('|')
                  .Append(extra.Length).Append('|')
                  .Append(extra.LastWriteTimeUtcTicks).Append('\n');
            }
            foreach (string absentDir in snapshot.AbsentRoots)
                sb.Append("ABSENT|").Append(absentDir).Append('\n');
            foreach (string markerPath in snapshot.MarkerFiles)
                sb.Append("MARKER|").Append(markerPath).Append('\n');
            foreach (var dir in snapshot.VisitedDirs)
                sb.Append("DIR|").Append(dir.FullPath).Append('|').Append(dir.LastWriteTimeUtcTicks).Append('\n');
            foreach (var sc in snapshot.SidecarFiles)
            {
                sb.Append("FILE|").Append(sc.FullPath).Append('|')
                  .Append(sc.Length).Append('|')
                  .Append(sc.LastWriteTimeUtcTicks).Append('\n');
            }
            string tmp = statPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                File.Move(tmp, statPath, overwrite: true);
            }
            finally
            {
                TryDeleteTemp(tmp);
            }
        }
        catch
        {
            // Stat index is a pure acceleration hint; ignore write races.
        }
    }

    private static void TryDeleteTemp(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void ValidateNames(IReadOnlyList<DiscoveredSidecar> entries)
    {
        var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var namespaces = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in entries)
        {
            string key = item.DeclaredType.Replace("@", "");
            if (types.TryGetValue(key, out string? otherType))
                throw new InvalidDataException($"Conflicting C# description name {item.DeclaredType}: {otherType} and {item.LogicalSource}");
            if (namespaces.TryGetValue(key, out string? otherNs))
                throw new InvalidDataException($"Conflicting C# description name {item.DeclaredType}: {otherNs} and {item.LogicalSource}");
            string[] parts = key.Split('.');
            for (int i = 1; i < parts.Length; i++)
            {
                string parent = string.Join('.', parts[..i]);
                if (types.TryGetValue(parent, out string? collided))
                    throw new InvalidDataException($"C# namespace/type collision: {item.LogicalSource} and {collided}");
                namespaces[parent] = item.LogicalSource;
            }
            types[key] = item.LogicalSource;
        }
    }
}
