using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using CSConfig.Runtime;

namespace CSConfig.Hardware;

public static class StandaloneDtbCompiler
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static DtbCompileResult CompileFromBoardAssembly(
        string boardDllPath,
        string outputDtbPath,
        IDtbCompilePolicy? policy = null)
    {
        if (string.IsNullOrWhiteSpace(boardDllPath))
            throw new ArgumentException("BoardDllPath must not be empty.", nameof(boardDllPath));
        if (string.IsNullOrWhiteSpace(outputDtbPath))
            throw new ArgumentException("OutputDtbPath must not be empty.", nameof(outputDtbPath));

        string fullBoardDll = Path.GetFullPath(boardDllPath);
        if (!File.Exists(fullBoardDll))
            throw new FileNotFoundException($"Board assembly not found: {fullBoardDll}", fullBoardDll);

        string boardDir = Path.GetDirectoryName(fullBoardDll) ?? Directory.GetCurrentDirectory();
        string boardFileName = Path.GetFileName(fullBoardDll);
        string outputFullPath = Path.GetFullPath(outputDtbPath);

        AssemblyLoadContext parentHostAlc = policy?.HostLoadContext ?? AssemblyLoadContext.Default;
        var (boardAssembly, _) = SdkAssemblyLoadContext.LoadBoardProjectAssembly(parentHostAlc, fullBoardDll);

        return EmitEarlyBootBoardDtb(
            boardAssembly,
            boardFileName,
            boardDir,
            outputFullPath,
            emitBoardFullPath: null,
            boardPeBytes: null,
            policy);
    }

    public static DtbCompileResult Compile(DtbCompileRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.SourcePath))
            throw new ArgumentException("SourcePath must not be empty.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.OutputDtbPath))
            throw new ArgumentException("OutputDtbPath must not be empty.", nameof(request));

        bool isOverlay = !string.IsNullOrWhiteSpace(request.BaseBoardDllPath);
        if (isOverlay && !string.IsNullOrWhiteSpace(request.EmitBoardDllPath))
        {
            throw new ArgumentException(
                "Options '--base-board' and '--emit-board-dll' cannot be combined; overlay compilation compiles an OverlayDefinition, not a base BoardDefinition.");
        }

        string sourceFullPath = Path.GetFullPath(request.SourcePath);
        if (!File.Exists(sourceFullPath))
            throw new FileNotFoundException($"Source file not found: {sourceFullPath}", sourceFullPath);
        string sourceDir = Path.GetDirectoryName(sourceFullPath) ?? Directory.GetCurrentDirectory();
        string sourceFileName = Path.GetFileName(sourceFullPath);

        string outputFullPath = Path.GetFullPath(request.OutputDtbPath);
        string? emitBoardFullPath = string.IsNullOrWhiteSpace(request.EmitBoardDllPath)
            ? null
            : Path.GetFullPath(request.EmitBoardDllPath);

        string? baseBoardFullPath = isOverlay ? Path.GetFullPath(request.BaseBoardDllPath!) : null;
        byte[]? baseBoardBytes = null;
        string? baseSimpleName = null;
        IReadOnlyList<string> baseReferencedNames = [];
        if (baseBoardFullPath is not null)
        {
            if (!File.Exists(baseBoardFullPath))
                throw new FileNotFoundException($"Base board SDK assembly not found: {baseBoardFullPath}", baseBoardFullPath);

            baseBoardBytes = File.ReadAllBytes(baseBoardFullPath);
            if (!TryReadAssemblyMetadata(baseBoardBytes, out baseSimpleName, out baseReferencedNames) ||
                string.IsNullOrWhiteSpace(baseSimpleName))
            {
                throw new InvalidDataException(
                    $"Base board SDK assembly '{baseBoardFullPath}' is not a valid .NET assembly.");
            }
        }

        string? sdkDir = !string.IsNullOrWhiteSpace(request.SdkDirectory)
            ? Path.GetFullPath(request.SdkDirectory)
            : (baseBoardFullPath is not null ? Path.GetDirectoryName(baseBoardFullPath) : null);

        if (!string.IsNullOrWhiteSpace(request.SdkDirectory) && !Directory.Exists(sdkDir))
            throw new DirectoryNotFoundException($"SDK directory not found: {sdkDir}");

        AssemblyLoadContext parentHostAlc = request.Policy?.HostLoadContext ?? AssemblyLoadContext.Default;

        var compilerRefPaths = new List<string>();
        var addedRefSimpleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hostRefPathBySimpleName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void AddCompilerRef(string path, string? knownSimpleName = null, bool isHostRef = false)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            string fullPath = Path.GetFullPath(path);
            string? simpleName = knownSimpleName ?? TryReadAssemblySimpleNameFromFile(fullPath);
            if (isHostRef && simpleName is not null)
            {
                if (hostRefPathBySimpleName.TryGetValue(simpleName, out string? existingHostPath) &&
                    !PathComparer.Equals(existingHostPath, fullPath))
                {
                    throw new InvalidDataException(
                        $"Duplicate host policy reference simple name '{simpleName}': '{existingHostPath}' and '{fullPath}'.");
                }
                hostRefPathBySimpleName[simpleName] = fullPath;
            }
            if (simpleName is not null && !addedRefSimpleNames.Add(simpleName))
                return;
            compilerRefPaths.Add(fullPath);
        }

        AddCompilerRef(typeof(IChip).Assembly.Location, typeof(IChip).Assembly.GetName().Name, isHostRef: true);
        if (request.Policy?.AdditionalReferencePaths is { Count: > 0 } policyRefs)
        {
            foreach (string policyRef in policyRefs)
                AddCompilerRef(policyRef, isHostRef: true);
        }

        bool explicitSdkDir = !string.IsNullOrWhiteSpace(request.SdkDirectory);
        bool baseReferencesSoc = baseReferencedNames.Any(
            static r => r.EndsWith(".soc", StringComparison.OrdinalIgnoreCase));
        bool requireSingleSoc = explicitSdkDir || baseReferencesSoc;

        var discoveredSdk = DiscoverAndLoadSdkAssemblies(
            parentHostAlc,
            sdkDir,
            baseBoardFullPath,
            baseSimpleName,
            request.ExtraReferenceDlls,
            hostRefPathBySimpleName,
            requireSingleSoc: requireSingleSoc);

        for (int i = 0; i < discoveredSdk.AllPaths.Count; i++)
            AddCompilerRef(discoveredSdk.AllPaths[i], discoveredSdk.AllSimpleNames[i]);

        string sourceText = File.ReadAllText(sourceFullPath);

        if (!isOverlay)
        {
            return CompileEarlyBootBoard(
                sourceFullPath,
                sourceDir,
                sourceFileName,
                sourceText,
                outputFullPath,
                emitBoardFullPath,
                parentHostAlc,
                discoveredSdk,
                compilerRefPaths,
                addedRefSimpleNames,
                request.Policy);
        }

        if (!addedRefSimpleNames.Add(baseSimpleName!) ||
            IsLoadedOrSystemAssembly(parentHostAlc, baseSimpleName!))
        {
            throw new InvalidDataException(
                $"Base board assembly simple name '{baseSimpleName}' collides with a core/host/SDK/runtime assembly.");
        }
        compilerRefPaths.Add(baseBoardFullPath!);
        return CompileRuntimeOverlay(
            sourceFullPath,
            sourceDir,
            sourceFileName,
            sourceText,
            baseBoardFullPath!,
            baseBoardBytes!,
            outputFullPath,
            parentHostAlc,
            discoveredSdk,
            compilerRefPaths,
            addedRefSimpleNames,
            request.Policy);
    }

    private enum SdkAssemblyKind
    {
        Soc,
        Device,
        Ref
    }

    private sealed record SdkEntry(
        SdkAssemblyKind Kind,
        string FullPath,
        byte[] Bytes,
        string ContentHash,
        string SimpleName,
        IReadOnlyList<string> ReferencedNames)
    {
        public string KindTag => Kind switch
        {
            SdkAssemblyKind.Soc => "soc",
            SdkAssemblyKind.Device => "device",
            _ => "ref"
        };
    }

    private sealed record LoadedSdkSet(
        IReadOnlyList<string> AllPaths,
        IReadOnlyList<string> AllSimpleNames,
        IReadOnlyList<Assembly> AllAssemblies,
        IReadOnlyList<string> AllEffectiveHashes);

    private static LoadedSdkSet DiscoverAndLoadSdkAssemblies(
        AssemblyLoadContext parentHostAlc,
        string? sdkDir,
        string? baseBoardFullPath,
        string? baseBoardSimpleName,
        IReadOnlyList<string>? extraRefDlls,
        IReadOnlyDictionary<string, string> hostRefPathBySimpleName,
        bool requireSingleSoc)
    {
        var rawEntries = new List<(SdkAssemblyKind Kind, string FullPath)>();
        var socPaths = new List<string>();
        var seen = new HashSet<string>(PathComparer);

        if (baseBoardFullPath is not null)
            seen.Add(baseBoardFullPath);

        void ClassifyAndAdd(string rawPath, bool isExplicitRef)
        {
            string full = Path.GetFullPath(rawPath);
            if (!File.Exists(full))
                throw new FileNotFoundException($"Reference assembly not found: {full}", full);
            if (!seen.Add(full))
                return;

            string fileName = Path.GetFileName(full);
            if (fileName.EndsWith(".soc.dll", StringComparison.OrdinalIgnoreCase))
            {
                socPaths.Add(full);
                rawEntries.Add((SdkAssemblyKind.Soc, full));
            }
            else if (fileName.EndsWith(".device.dll", StringComparison.OrdinalIgnoreCase))
            {
                rawEntries.Add((SdkAssemblyKind.Device, full));
            }
            else if (isExplicitRef)
            {
                rawEntries.Add((SdkAssemblyKind.Ref, full));
            }
        }

        if (sdkDir is not null && Directory.Exists(sdkDir))
        {
            foreach (string dll in Directory.GetFiles(sdkDir, "*.soc.dll", SearchOption.TopDirectoryOnly)
                         .OrderBy(Path.GetFileName, StringComparer.Ordinal))
                ClassifyAndAdd(dll, isExplicitRef: false);

            foreach (string dll in Directory.GetFiles(sdkDir, "*.device.dll", SearchOption.TopDirectoryOnly)
                         .OrderBy(Path.GetFileName, StringComparer.Ordinal))
                ClassifyAndAdd(dll, isExplicitRef: false);
        }

        if (extraRefDlls is not null)
        {
            foreach (string rawRef in extraRefDlls)
            {
                if (!string.IsNullOrWhiteSpace(rawRef))
                    ClassifyAndAdd(rawRef, isExplicitRef: true);
            }
        }

        socPaths.Sort(StringComparer.Ordinal);
        if (socPaths.Count > 1)
        {
            throw new InvalidDataException(
                $"Multiple SoC SDK assemblies (*.soc.dll) found: {string.Join(", ", socPaths)}. Provide a single SoC SDK assembly.");
        }

        if (requireSingleSoc && socPaths.Count == 0)
        {
            string locationHint = sdkDir ?? "<unspecified>";
            throw new InvalidDataException(
                $"No SoC SDK assembly (*.soc.dll) found in '{locationHint}'. Pass --sdk <dir> or --ref <soc>.soc.dll.");
        }

        if (rawEntries.Count == 0)
            return new LoadedSdkSet([], [], [], []);

        var entries = new List<SdkEntry>(rawEntries.Count);
        foreach (var (kind, fullPath) in rawEntries)
        {
            byte[] bytes = File.ReadAllBytes(fullPath);
            string contentHash = SdkAssemblyLoadContext.ComputeBytesHash(bytes);
            if (!TryReadAssemblyMetadata(bytes, out string? simpleName, out IReadOnlyList<string> referencedNames) ||
                string.IsNullOrWhiteSpace(simpleName))
            {
                throw new InvalidDataException(
                    $"Invalid SDK/reference assembly '{fullPath}': file does not contain valid .NET assembly metadata.");
            }
            entries.Add(new SdkEntry(kind, fullPath, bytes, contentHash, simpleName, referencedNames));
        }

        entries.Sort(static (a, b) =>
        {
            int cmp = StringComparer.Ordinal.Compare(a.SimpleName, b.SimpleName);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.FullPath, b.FullPath);
        });

        int count = entries.Count;
        var bySimpleName = new Dictionary<string, int>(count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            string simpleName = entries[i].SimpleName;
            if (baseBoardSimpleName is not null &&
                string.Equals(simpleName, baseBoardSimpleName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Duplicate SDK/reference assembly simple name '{simpleName}': '{baseBoardFullPath}' (base-board) and '{entries[i].FullPath}' ({entries[i].KindTag}).");
            }
            if (!bySimpleName.TryAdd(simpleName, i))
            {
                int prevIdx = bySimpleName[simpleName];
                throw new InvalidDataException(
                    $"Duplicate SDK/reference assembly simple name '{simpleName}': '{entries[prevIdx].FullPath}' ({entries[prevIdx].KindTag}) and '{entries[i].FullPath}' ({entries[i].KindTag}).");
            }
        }

        var directDeps = new List<int>[count];
        var dependents = new List<int>[count];
        var inDegree = new int[count];
        for (int i = 0; i < count; i++)
        {
            directDeps[i] = [];
            dependents[i] = [];
        }

        var seenDeps = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            seenDeps.Clear();
            foreach (string refName in entries[i].ReferencedNames)
            {
                if (bySimpleName.TryGetValue(refName, out int depIdx) && depIdx != i && seenDeps.Add(depIdx))
                {
                    directDeps[i].Add(depIdx);
                    dependents[depIdx].Add(i);
                    inDegree[i]++;
                }
            }
        }

        var ready = new SortedSet<int>();
        for (int i = 0; i < count; i++)
        {
            if (inDegree[i] == 0)
                ready.Add(i);
        }

        var sortedIndices = new List<int>(count);
        var topoRank = new int[count];
        while (ready.Count > 0)
        {
            int cur = ready.Min;
            ready.Remove(cur);
            topoRank[cur] = sortedIndices.Count;
            sortedIndices.Add(cur);

            foreach (int dependent in dependents[cur])
            {
                if (--inDegree[dependent] == 0)
                    ready.Add(dependent);
            }
        }

        if (sortedIndices.Count < count)
        {
            var cycleNames = new List<string>(count - sortedIndices.Count);
            for (int i = 0; i < count; i++)
            {
                if (inDegree[i] > 0)
                    cycleNames.Add($"{entries[i].SimpleName} ({entries[i].KindTag})");
            }
            cycleNames.Sort(StringComparer.Ordinal);
            throw new InvalidDataException(
                $"Cyclic assembly reference detected among SDK/reference assemblies: {string.Join(", ", cycleNames)}.");
        }

        var transitiveDeps = new HashSet<int>[count];
        var loadedByEntry = new Assembly[count];
        var effectiveHashByEntry = new string[count];
        var orderedPaths = new List<string>(count);
        var orderedSimpleNames = new List<string>(count);
        var orderedAssemblies = new List<Assembly>(count);
        var orderedEffectiveHashes = new List<string>(count);

        foreach (int idx in sortedIndices)
        {
            var entry = entries[idx];
            var trans = new HashSet<int>();
            foreach (int depIdx in directDeps[idx])
            {
                trans.Add(depIdx);
                trans.UnionWith(transitiveDeps[depIdx]);
            }
            transitiveDeps[idx] = trans;

            Assembly loadedAsm;
            string effectiveHash;
            if (TryFindLoadedAssembly(parentHostAlc, entry.SimpleName) is { } alreadyLoaded)
            {
                if (entry.Kind != SdkAssemblyKind.Ref ||
                    !hostRefPathBySimpleName.TryGetValue(entry.SimpleName, out string? allowedPath) ||
                    !PathComparer.Equals(allowedPath, entry.FullPath))
                {
                    throw new InvalidDataException(
                        $"SDK/reference assembly '{entry.FullPath}' ({entry.KindTag}) simple name '{entry.SimpleName}' collides with already-loaded core/host/runtime assembly '{alreadyLoaded.GetName().Name}'.");
                }
                loadedAsm = alreadyLoaded;
                effectiveHash = $"host:{alreadyLoaded.ManifestModule.ModuleVersionId:N}";
            }
            else if (RoslynCompiler.TrustedPlatformAssemblySimpleNames.Contains(entry.SimpleName) ||
                     RoslynCompiler.SystemReferenceSimpleNames.Contains(entry.SimpleName))
            {
                if (entry.Kind != SdkAssemblyKind.Ref ||
                    !hostRefPathBySimpleName.TryGetValue(entry.SimpleName, out string? allowedPath) ||
                    !PathComparer.Equals(allowedPath, entry.FullPath))
                {
                    throw new InvalidDataException(
                        $"SDK/reference assembly '{entry.FullPath}' ({entry.KindTag}) simple name '{entry.SimpleName}' collides with a core/host/runtime assembly.");
                }
                loadedAsm = parentHostAlc.LoadFromAssemblyName(new AssemblyName(entry.SimpleName));
                effectiveHash = $"host:{loadedAsm.ManifestModule.ModuleVersionId:N}";
            }
            else if (hostRefPathBySimpleName.TryGetValue(entry.SimpleName, out string? policyHostPath))
            {
                if (entry.Kind != SdkAssemblyKind.Ref || !PathComparer.Equals(policyHostPath, entry.FullPath))
                {
                    throw new InvalidDataException(
                        $"SDK/reference assembly '{entry.FullPath}' ({entry.KindTag}) simple name '{entry.SimpleName}' collides with host policy reference '{policyHostPath}'.");
                }
                loadedAsm = TryFindLoadedAssembly(parentHostAlc, entry.SimpleName)
                    ?? parentHostAlc.LoadFromAssemblyPath(policyHostPath);
                effectiveHash = $"host:{loadedAsm.ManifestModule.ModuleVersionId:N}";
            }
            else
            {
                int[] sortedTrans = [.. trans];
                Array.Sort(sortedTrans, (a, b) => topoRank[a].CompareTo(topoRank[b]));

                var pinnedDeps = new List<Assembly>(sortedTrans.Length);
                var hashParts = new List<string>(sortedTrans.Length + 1) { entry.ContentHash };
                foreach (int depIdx in sortedTrans)
                {
                    pinnedDeps.Add(loadedByEntry[depIdx]);
                    hashParts.Add(effectiveHashByEntry[depIdx]);
                }

                string compositeHash = SdkAssemblyLoadContext.ComputeCompositeHash(entry.KindTag, hashParts);
                loadedAsm = SdkAssemblyLoadContext.GetOrLoadSdkFromBytes(
                    parentHostAlc,
                    entry.KindTag,
                    entry.Bytes,
                    compositeHash,
                    pinnedDeps);
                effectiveHash = compositeHash;
            }

            loadedByEntry[idx] = loadedAsm;
            effectiveHashByEntry[idx] = effectiveHash;
            orderedPaths.Add(entry.FullPath);
            orderedSimpleNames.Add(entry.SimpleName);
            orderedAssemblies.Add(loadedAsm);
            orderedEffectiveHashes.Add(effectiveHash);
        }

        return new LoadedSdkSet(orderedPaths, orderedSimpleNames, orderedAssemblies, orderedEffectiveHashes);
    }

    private static DtbCompileResult CompileEarlyBootBoard(
        string sourceFullPath,
        string sourceDir,
        string sourceFileName,
        string sourceText,
        string outputFullPath,
        string? emitBoardFullPath,
        AssemblyLoadContext parentHostAlc,
        LoadedSdkSet sdk,
        IReadOnlyList<string> compilerRefPaths,
        IReadOnlySet<string> reservedSimpleNames,
        IDtbCompilePolicy? policy)
    {
        string rawStem = emitBoardFullPath is not null
            ? Path.GetFileNameWithoutExtension(emitBoardFullPath)
            : SdkAssemblyNaming.BoardAssemblyName(Path.GetFileNameWithoutExtension(sourceFullPath));
        string asmName = SdkAssemblyNaming.SanitizeModuleId(rawStem);
        if (reservedSimpleNames.Contains(asmName) || IsLoadedOrSystemAssembly(parentHostAlc, asmName))
        {
            throw new InvalidDataException(
                $"Emitted board assembly name '{asmName}' collides with a referenced/SDK/core/runtime assembly simple name. Choose a distinct --emit-board-dll name or source file name.");
        }

        byte[] boardPeBytes;
        using (var ms = new MemoryStream())
        {
            RoslynCompiler.EmitAssemblyFromFiles(
                asmName,
                [(sourceFullPath, sourceText)],
                compilerRefPaths,
                ms,
                mapDiagnosticPath: p => NormalizePathForDiagnostic(p, sourceDir),
                systemReferencesOnly: true);
            boardPeBytes = ms.ToArray();
        }

        string boardBytesHash = SdkAssemblyLoadContext.ComputeBytesHash(boardPeBytes);
        string compositeBoardHash = SdkAssemblyLoadContext.ComputeCompositeHash(
            "standalone-board",
            [boardBytesHash, .. sdk.AllEffectiveHashes]);

        var (boardAssembly, _) = SdkAssemblyLoadContext.GetOrLoadBoardFromBytes(
            parentHostAlc,
            boardPeBytes,
            compositeBoardHash,
            sdk.AllAssemblies);

        return EmitEarlyBootBoardDtb(
            boardAssembly,
            sourceFileName,
            sourceDir,
            outputFullPath,
            emitBoardFullPath,
            boardPeBytes,
            policy);
    }

    private static DtbCompileResult EmitEarlyBootBoardDtb(
        Assembly boardAssembly,
        string sourceFileName,
        string sourceDir,
        string outputFullPath,
        string? emitBoardFullPath,
        byte[]? boardPeBytes,
        IDtbCompilePolicy? policy)
    {
        Type mainBoardType = DiscoverSingleMainBoardType(boardAssembly, sourceFileName);
        BoardDefinition board = InstantiateType<BoardDefinition>(mainBoardType, "board definition", sourceFileName, sourceDir);

        IPlatform platform = CreateAndValidateBasePlatform(
            board,
            sourceFileName,
            sourceDir,
            policy,
            out ValidationContext ctx,
            out _);

        var boardSrc = new SourceRef(sourceFileName, nameof(BoardDefinition)).Normalize(sourceDir);
        byte[]? fingerprint = null;
        if (policy is not null)
        {
            try
            {
                fingerprint = policy.ComputeEarlyBootFingerprint(board, platform, sourceFileName, sourceDir, ctx);
            }
            catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException)
            {
                HardwareDiagnostics.NormalizeDiagnosticException(ex, boardSrc, sourceDir, ctx);
            }
        }
        HardwareDiagnostics.ThrowNormalizedIfErrors(ctx, sourceDir);

        byte[] dtbBytes;
        using (EnterPolicyValidationScope(policy, platform, isOverlay: false, boardSrc, sourceDir, ctx))
        {
            byte[] clockHash = ClockHash.Compute(platform);
            dtbBytes = PlatformDtbWriter.Write(
                platform,
                fingerprint is null ? ReadOnlySpan<byte>.Empty : fingerprint,
                clockHash);
        }

        WriteFileAtomically(outputFullPath, dtbBytes);
        if (emitBoardFullPath is not null && boardPeBytes is not null)
            WriteFileAtomically(emitBoardFullPath, boardPeBytes);

        return new DtbCompileResult(outputFullPath, dtbBytes, IsOverlay: false, emitBoardFullPath);
    }

    private static DtbCompileResult CompileRuntimeOverlay(
        string sourceFullPath,
        string sourceDir,
        string sourceFileName,
        string sourceText,
        string baseBoardFullPath,
        byte[] baseBoardBytes,
        string outputFullPath,
        AssemblyLoadContext parentHostAlc,
        LoadedSdkSet sdk,
        IReadOnlyList<string> compilerRefPaths,
        IReadOnlySet<string> reservedSimpleNames,
        IDtbCompilePolicy? policy)
    {
        string overlayAsmName = SdkAssemblyNaming.SanitizeModuleId(Path.GetFileNameWithoutExtension(sourceFullPath)) + ".overlay";
        if (reservedSimpleNames.Contains(overlayAsmName) || IsLoadedOrSystemAssembly(parentHostAlc, overlayAsmName))
        {
            throw new InvalidDataException(
                $"Emitted overlay assembly name '{overlayAsmName}' collides with a referenced/SDK/base-board/runtime assembly simple name. Choose a distinct overlay source file name.");
        }

        string baseBoardBytesHash = SdkAssemblyLoadContext.ComputeBytesHash(baseBoardBytes);
        string compositeBaseHash = SdkAssemblyLoadContext.ComputeCompositeHash(
            "base-board",
            [baseBoardBytesHash, .. sdk.AllEffectiveHashes]);

        var (baseBoardAssembly, _) = SdkAssemblyLoadContext.GetOrLoadBoardFromBytes(
            parentHostAlc,
            baseBoardBytes,
            compositeBaseHash,
            sdk.AllAssemblies);

        string baseBoardLabel = Path.GetFileName(baseBoardFullPath);
        Type baseBoardType = DiscoverSingleMainBoardType(baseBoardAssembly, baseBoardLabel);
        BoardDefinition baseBoard = InstantiateType<BoardDefinition>(baseBoardType, "board definition", baseBoardLabel, null);

        // Step 1: Build and validate base platform ONCE (sole owner of Chip.CompileBoardDevices).
        IPlatform basePlatform = CreateAndValidateBasePlatform(
            baseBoard,
            baseBoardLabel,
            sourceRootDirectory: null,
            policy,
            out ValidationContext baseCtx,
            out IReadOnlyDictionary<IDeviceNode, IDeviceNode> origToBound);

        // Compile customer overlay source into memory.
        byte[] overlayPeBytes;
        using (var ms = new MemoryStream())
        {
            RoslynCompiler.EmitAssemblyFromFiles(
                overlayAsmName,
                [(sourceFullPath, sourceText)],
                compilerRefPaths,
                ms,
                mapDiagnosticPath: p => NormalizePathForDiagnostic(p, sourceDir),
                systemReferencesOnly: true);
            overlayPeBytes = ms.ToArray();
        }

        string overlayBytesHash = SdkAssemblyLoadContext.ComputeBytesHash(overlayPeBytes);
        string compositeOverlayHash = SdkAssemblyLoadContext.ComputeCompositeHash(
            "overlay",
            [overlayBytesHash, compositeBaseHash]);

        Assembly overlayAssembly = SdkAssemblyLoadContext.LoadOverlayFromBytes(
            parentHostAlc,
            overlayPeBytes,
            compositeOverlayHash,
            baseBoardAssembly,
            sdk.AllAssemblies);

        Type overlayType = DiscoverSingleOverlayType(overlayAssembly, sourceFileName);
        OverlayDefinition overlay = InstantiateType<OverlayDefinition>(overlayType, "overlay definition", sourceFileName, sourceDir);

        byte[] dtbBytes = CompileOverlayObject(
            basePlatform,
            baseBoard,
            origToBound,
            baseCtx,
            overlay,
            sourceFileName,
            sourceDir,
            policy);

        WriteFileAtomically(outputFullPath, dtbBytes);
        return new DtbCompileResult(outputFullPath, dtbBytes, IsOverlay: true, EmittedBoardDllPath: null);
    }

    public static byte[] CompileOverlayInProcess(
        BoardDefinition baseBoard,
        OverlayDefinition overlay,
        IDtbCompilePolicy? policy = null,
        string baseSourceFile = "board.cs",
        string overlaySourceFile = "overlay.cs",
        string? sourceRootDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(baseBoard);
        ArgumentNullException.ThrowIfNull(overlay);

        IPlatform basePlatform = CreateAndValidateBasePlatform(
            baseBoard,
            baseSourceFile,
            sourceRootDirectory,
            policy,
            out ValidationContext baseCtx,
            out IReadOnlyDictionary<IDeviceNode, IDeviceNode> origToBound);

        return CompileOverlayObject(
            basePlatform,
            baseBoard,
            origToBound,
            baseCtx,
            overlay,
            overlaySourceFile,
            sourceRootDirectory,
            policy);
    }

    private static IDisposable? EnterPolicyValidationScope(
        IDtbCompilePolicy? policy,
        IPlatform platform,
        bool isOverlay,
        SourceRef fallbackSrc,
        string? sourceDir,
        ValidationContext ctx)
    {
        if (policy is null)
            return null;
        try
        {
            return policy.EnterValidationScope(platform, isOverlay);
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException)
        {
            HardwareDiagnostics.NormalizeDiagnosticException(ex, fallbackSrc, sourceDir, ctx);
            HardwareDiagnostics.ThrowNormalizedIfErrors(ctx, sourceDir);
            return null;
        }
    }

    private static IPlatform CreateAndValidateBasePlatform(
        BoardDefinition board,
        string sourceFile,
        string? sourceRootDirectory,
        IDtbCompilePolicy? policy,
        out ValidationContext validationContext,
        out IReadOnlyDictionary<IDeviceNode, IDeviceNode> originalToBoundMap)
    {
        validationContext = new ValidationContext();
        var boardSrc = new SourceRef(sourceFile, nameof(BoardDefinition)).Normalize(sourceRootDirectory);
        IPlatform? platform = null;
        originalToBoundMap = new Dictionary<IDeviceNode, IDeviceNode>(ReferenceEqualityComparer.Instance);
        if (policy is not null)
        {
            try
            {
                platform = policy.CreateBasePlatform(
                    board,
                    sourceFile,
                    sourceRootDirectory,
                    validationContext,
                    out IReadOnlyDictionary<IDeviceNode, IDeviceNode>? policyRemap);
                if (policyRemap is not null)
                    originalToBoundMap = policyRemap;
            }
            catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException)
            {
                HardwareDiagnostics.NormalizeDiagnosticException(ex, boardSrc, sourceRootDirectory, validationContext);
            }
        }
        else
        {
            var bp = BoardPlatform.TryCreate(
                board,
                isDerived: false,
                sourceFile,
                sourceRootDirectory,
                validationContext);
            platform = bp;
            if (bp?.OriginalToBoundMap is { } bpRemap)
                originalToBoundMap = bpRemap;
        }

        if (platform is null)
        {
            HardwareDiagnostics.ThrowNormalizedIfErrors(validationContext, sourceRootDirectory);
            throw new InvalidDataException($"{sourceFile}:BoardDefinition OSCFG_TOPOLOGY: Failed to construct base board platform.");
        }

        using (EnterPolicyValidationScope(policy, platform, isOverlay: false, boardSrc, sourceRootDirectory, validationContext))
        {
            try
            {
                if (policy is not null)
                    policy.ValidateBasePlatformInto(platform, validationContext);
                else if (platform is BoardPlatform bp)
                    bp.ValidateInto(validationContext);
                else
                    platform.Validate(validationContext);
            }
            catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException)
            {
                HardwareDiagnostics.NormalizeDiagnosticException(ex, boardSrc, sourceRootDirectory, validationContext);
            }
        }

        HardwareDiagnostics.ThrowNormalizedIfErrors(validationContext, sourceRootDirectory);
        return platform;
    }

    private static byte[] CompileOverlayObject(
        IPlatform basePlatform,
        BoardDefinition baseBoard,
        IReadOnlyDictionary<IDeviceNode, IDeviceNode> origToBound,
        ValidationContext baseCtx,
        OverlayDefinition overlay,
        string overlaySourceFile,
        string? sourceDir,
        IDtbCompilePolicy? policy)
    {
        var ovCtx = new ValidationContext();
        ovCtx.ImportClaimsFrom(baseCtx);

        string overlayName = overlay.GetType().Name;
        var nameSrc = new SourceRef(overlaySourceFile, nameof(OverlayDefinition.Name)).Normalize(sourceDir);
        try
        {
            string? rawName = overlay.Name;
            if (!string.IsNullOrWhiteSpace(rawName))
                overlayName = rawName;
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
        {
            HardwareDiagnostics.NormalizeDiagnosticException(ex, nameSrc, sourceDir, ovCtx);
        }
        var devicesSrc = new SourceRef(overlaySourceFile, nameof(OverlayDefinition.GetDevices)).Normalize(sourceDir);
        var aliasesSrc = new SourceRef(overlaySourceFile, nameof(OverlayDefinition.GetAliases)).Normalize(sourceDir);

        // Step 2: Evaluate overlay GetDevices & GetAliases and reject forbidden constructs.
        IDeviceNode[]? rawOverlayDevices = null;
        try
        {
            var raw = overlay.GetDevices(baseBoard);
            if (raw is null)
                ovCtx.Error(devicesSrc, "OSCFG_TOPOLOGY", $"Overlay '{overlayName}' GetDevices() must not return null.");
            else
                rawOverlayDevices = raw.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
        {
            HardwareDiagnostics.NormalizeDiagnosticException(ex, devicesSrc, sourceDir, ovCtx);
        }

        Aliases? overlayAliases = null;
        try
        {
            overlayAliases = overlay.GetAliases(baseBoard);
            if (overlayAliases is null)
                ovCtx.Error(aliasesSrc, "OSCFG_TOPOLOGY", $"Overlay '{overlayName}' GetAliases() must not return null.");
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
        {
            HardwareDiagnostics.NormalizeDiagnosticException(ex, aliasesSrc, sourceDir, ovCtx);
        }

        if (rawOverlayDevices is not null && rawOverlayDevices.Length == 0)
            ovCtx.Error(devicesSrc, "OSCFG_TOPOLOGY", $"Overlay '{overlayName}' must declare at least one device.");

        var baseKnownNodes = new HashSet<IDeviceNode>(ReferenceEqualityComparer.Instance);
        foreach (var bd in basePlatform.Devices)
            baseKnownNodes.Add(bd);
        foreach (var (origNode, boundNode) in origToBound)
        {
            baseKnownNodes.Add(origNode);
            baseKnownNodes.Add(boundNode);
        }

        if (rawOverlayDevices is not null)
        {
            var seenWalk = new HashSet<IDeviceNode>(ReferenceEqualityComparer.Instance);
            void CheckRawNode(IDeviceNode? node)
            {
                if (node is null || !seenWalk.Add(node))
                    return;
                SourceRef nodeSrc = devicesSrc;
                try
                {
                    nodeSrc = (node.Source ?? devicesSrc).Normalize(sourceDir);
                    if (baseKnownNodes.Contains(node))
                    {
                        ovCtx.Error(nodeSrc, "OSCFG_TOPOLOGY",
                            $"Overlay '{overlayName}' cannot re-declare base board device '{node.Name}'.");
                    }
                    if (node is IMemoryWindowContributor)
                    {
                        ovCtx.Error(nodeSrc, "OSCFG_TOPOLOGY",
                            $"Overlay device '{node.Name}' implements IMemoryWindowContributor; runtime overlays cannot modify memory windows.");
                    }
                    if (!Enum.IsDefined(node.Level))
                    {
                        ovCtx.Error(nodeSrc, "OSCFG_TOPOLOGY",
                            $"Overlay device '{node.Name}' declares undefined InitLevel value '{(int)node.Level}'.");
                    }
                    else if (node.Level <= InitLevel.SocCore)
                    {
                        ovCtx.Error(nodeSrc, "OSCFG_TOPOLOGY",
                            $"Overlay device '{node.Name}' declares InitLevel.{node.Level}; runtime overlay devices must have InitLevel >= SocInfra (20).");
                    }
                    if (node is IHasChildDevices container && container.ChildDevices is { } children)
                    {
                        foreach (var child in children)
                            CheckRawNode(child);
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
                {
                    HardwareDiagnostics.NormalizeDiagnosticException(ex, nodeSrc, sourceDir, ovCtx);
                }
            }

            foreach (var rawNode in rawOverlayDevices)
                CheckRawNode(rawNode);
        }

        HardwareDiagnostics.ThrowNormalizedIfErrors(ovCtx, sourceDir);

        // Step 3: Bind overlay devices with prebound base-board remap.
        IReadOnlyList<IDeviceNode>? boundOverlay = PlatformGraphBinder.Bind(
            rawOverlayDevices!,
            basePlatform.Chip,
            basePlatform.Clock,
            overlaySourceFile,
            sourceDir,
            ovCtx,
            out _,
            preboundRemap: origToBound);

        if (boundOverlay is null || ovCtx.HasErrors)
        {
            HardwareDiagnostics.ThrowNormalizedIfErrors(ovCtx, sourceDir);
            throw new InvalidDataException($"{overlaySourceFile}:GetDevices OSCFG_TOPOLOGY: Failed to bind overlay devices.");
        }

        var overlayDevices = boundOverlay.ToArray();

        // Steps 4..6: Host policy/chip overlay compilation, post-compile Phase B4 checks,
        // full validation, and pure serialization all run under EnterValidationScope(isOverlay: true).
        using (EnterPolicyValidationScope(policy, basePlatform, isOverlay: true, devicesSrc, sourceDir, ovCtx))
        {
            // Step 4: Host policy overlay compile + Chip.CompileOverlayDevices.
            if (policy is not null)
            {
                IReadOnlyList<IDeviceNode>? policyCompiled = null;
                try
                {
                    policyCompiled = policy.CompileOverlayDevices(
                        basePlatform,
                        overlayDevices,
                        overlayAliases!,
                        overlayName,
                        overlaySourceFile,
                        sourceDir,
                        ovCtx);
                }
                catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException)
                {
                    HardwareDiagnostics.NormalizeDiagnosticException(ex, devicesSrc, sourceDir, ovCtx);
                }
                if (policyCompiled is null)
                {
                    if (!ovCtx.HasErrors)
                        ovCtx.Error(devicesSrc, "OSCFG_TOPOLOGY", $"Host policy CompileOverlayDevices returned null for overlay '{overlayName}'.");
                }
                else if (!ReferenceEquals(policyCompiled, overlayDevices))
                {
                    overlayDevices = policyCompiled.ToArray();
                }
                HardwareDiagnostics.ThrowNormalizedIfErrors(ovCtx, sourceDir);
            }

            try
            {
                basePlatform.Chip.CompileOverlayDevices(basePlatform, overlayDevices, ovCtx);
            }
            catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException)
            {
                HardwareDiagnostics.NormalizeDiagnosticException(ex, devicesSrc, sourceDir, ovCtx);
            }
            HardwareDiagnostics.ThrowNormalizedIfErrors(ovCtx, sourceDir);

            // Phase B4: validate compiled overlay devices (mirrors BoardPlatform.TryCreate B2 -> B3 -> B4).
            bool hasFatalPhaseB4Error = false;
            foreach (var dev in overlayDevices)
            {
                if (dev is null)
                {
                    ovCtx.Error(devicesSrc, "OSCFG_TOPOLOGY",
                        $"Overlay '{overlayName}' compiled devices must not contain null entries.");
                    hasFatalPhaseB4Error = true;
                    continue;
                }

                if (!BoardPlatform.ValidateCompiledDeviceMembers(dev, devicesSrc, sourceDir, ovCtx, out SourceRef devSrc, "Overlay device"))
                    hasFatalPhaseB4Error = true;

                try
                {
                    if (dev is IMemoryWindowContributor)
                    {
                        ovCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                            $"Overlay device '{dev.Name}' implements IMemoryWindowContributor; runtime overlays cannot modify memory windows.");
                        hasFatalPhaseB4Error = true;
                    }
                    if (!Enum.IsDefined(dev.Level))
                    {
                        ovCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                            $"Overlay device '{dev.Name}' declares undefined InitLevel value '{(int)dev.Level}'.");
                        hasFatalPhaseB4Error = true;
                    }
                    else if (dev.Level <= InitLevel.SocCore)
                    {
                        ovCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                            $"Overlay device '{dev.Name}' declares InitLevel.{dev.Level}; runtime overlay devices must have InitLevel >= SocInfra (20).");
                        hasFatalPhaseB4Error = true;
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
                {
                    HardwareDiagnostics.NormalizeDiagnosticException(ex, devSrc, sourceDir, ovCtx);
                    hasFatalPhaseB4Error = true;
                }
            }

            if (hasFatalPhaseB4Error)
                HardwareDiagnostics.ThrowNormalizedIfErrors(ovCtx, sourceDir);

            // Step 5: Validate overlay devices, aliases, chip constraints, and host policy.
            IReadOnlyList<IDeviceNode> orderedOverlayDevices = PlatformDtbWriter.OrderDevices(overlayDevices, out IReadOnlyList<IDeviceNode> cyclicDevices);
            if (cyclicDevices.Count > 0)
            {
                SourceRef cycleSrc = (cyclicDevices[0].Source ?? devicesSrc).Normalize(sourceDir);
                string cycleNames = string.Join(", ", cyclicDevices.Select(d => d.Name).OrderBy(n => n, StringComparer.Ordinal));
                ovCtx.Error(cycleSrc, "OSCFG_TOPOLOGY",
                    $"Cyclic overlay device dependency detected involving: {cycleNames}.");
            }

            var baseNames = new HashSet<string>(basePlatform.Devices.Select(d => d.Name), StringComparer.Ordinal);
            var baseDeviceSet = new HashSet<IDeviceNode>(basePlatform.Devices, ReferenceEqualityComparer.Instance);
            var overlaySet = new HashSet<IDeviceNode>(orderedOverlayDevices, ReferenceEqualityComparer.Instance);
            var overlayByName = new Dictionary<string, IDeviceNode>(StringComparer.Ordinal);
            var chipProvidersBySymbol = new Dictionary<string, IProviderNode>(StringComparer.Ordinal);
            foreach (var p in basePlatform.Providers)
                chipProvidersBySymbol.TryAdd(p.Symbol, p);

            foreach (var d in orderedOverlayDevices)
            {
                SourceRef devSrc = (d.Source ?? devicesSrc).Normalize(sourceDir);
                if (!CValueValidation.IsValidIdentifier(d.Name))
                {
                    ovCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                        $"Overlay device name '{d.Name}' must be a valid C identifier fragment.");
                }
                else if (baseNames.Contains(d.Name))
                {
                    ovCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                        $"Overlay device name '{d.Name}' collides with existing base board device on '{basePlatform.BoardName}'.");
                }
                else if (!overlayByName.TryAdd(d.Name, d))
                {
                    ovCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                        $"Duplicate overlay device name '{d.Name}' in overlay '{overlayName}'.");
                }
            }

            foreach (var d in orderedOverlayDevices)
            {
                SourceRef devSrc = (d.Source ?? devicesSrc).Normalize(sourceDir);
                if (d.Driver.Family != d.Family)
                {
                    ovCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                        $"Overlay device '{d.Name}' driver '{d.Driver.Symbol}' belongs to family '{d.Driver.Family.Name}', expected '{d.Family.Name}'.");
                }

                if (d.Parent is { } parent)
                {
                    if (!baseDeviceSet.Contains(parent) && !overlaySet.Contains(parent))
                    {
                        ovCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                            $"Overlay device '{d.Name}' references parent '{parent.Name}' which is not present in base board or overlay.");
                    }
                    else if ((int)d.Level < (int)parent.Level)
                    {
                        ovCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                            $"Overlay device '{d.Name}' InitLevel '{d.Level}' cannot precede parent '{parent.Name}' InitLevel '{parent.Level}'.");
                    }
                }

                foreach (var refDev in PlatformDtbWriter.CollectReferencedDevices(d))
                {
                    if (!baseDeviceSet.Contains(refDev) && !overlaySet.Contains(refDev))
                    {
                        ovCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                            $"Overlay device '{d.Name}' CRefNode references unknown device '{refDev.Name}'.");
                    }
                    else if ((int)d.Level < (int)refDev.Level)
                    {
                        ovCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                            $"Overlay device '{d.Name}' InitLevel '{d.Level}' cannot precede referenced device '{refDev.Name}' InitLevel '{refDev.Level}'.");
                    }
                }

                BoardPlatform.ClaimDeviceResources(d, devSrc, chipProvidersBySymbol, basePlatform.Chip.Name, ovCtx);

                try
                {
                    d.Validate(ovCtx);
                }
                catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException)
                {
                    HardwareDiagnostics.NormalizeDiagnosticException(ex, devSrc, sourceDir, ovCtx);
                }

                try
                {
                    BoardPlatform.ValidateDeviceValues(d, devSrc, chipProvidersBySymbol, basePlatform.MemoryWindows, ovCtx);
                }
                catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException)
                {
                    HardwareDiagnostics.NormalizeDiagnosticException(ex, devSrc, sourceDir, ovCtx);
                }
            }

            List<AliasEntry> validatedAliases = PlatformDtbWriter.ValidateAndSortOverlayAliases(
                basePlatform,
                overlayAliases!,
                overlayByName,
                overlayName,
                aliasesSrc,
                sourceDir,
                ovCtx);

            try
            {
                basePlatform.Chip.ValidateOverlayDevices(basePlatform, orderedOverlayDevices, ovCtx);
            }
            catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException)
            {
                HardwareDiagnostics.NormalizeDiagnosticException(ex, devicesSrc, sourceDir, ovCtx, "OSCFG_CLOCK_CONFLICT");
            }

            if (policy is not null)
            {
                try
                {
                    policy.ValidateOverlay(
                        basePlatform,
                        baseBoard,
                        orderedOverlayDevices,
                        overlayAliases!,
                        overlayName,
                        overlaySourceFile,
                        sourceDir,
                        ovCtx);
                }
                catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException)
                {
                    HardwareDiagnostics.NormalizeDiagnosticException(ex, devicesSrc, sourceDir, ovCtx);
                }
            }

            HardwareDiagnostics.ThrowNormalizedIfErrors(ovCtx, sourceDir);

            // Step 6: Pure serialization (never re-invokes CompileOverlayDevices or re-validates aliases).
            byte[] clockHash = ClockHash.Compute(basePlatform);
            return PlatformDtbWriter.WriteOverlayValidated(basePlatform, orderedOverlayDevices, validatedAliases, clockHash);
        }
    }

    public static Type[] GetAssemblyTypesOrThrow(Assembly assembly, string sourceLabel, string memberName)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            string details = string.Join("; ",
                (ex.LoaderExceptions ?? [])
                .Where(static le => le is not null)
                .Select(static le => string.IsNullOrWhiteSpace(le!.Message) ? le.GetType().Name : le.Message)
                .Distinct(StringComparer.Ordinal));
            if (string.IsNullOrWhiteSpace(details))
                details = ex.Message;
            throw new InvalidDataException(
                $"{sourceLabel}:{memberName} OSCFG_TOPOLOGY: Failed to inspect types in assembly '{assembly.GetName().Name}': {details}",
                ex);
        }
    }

    private static Type DiscoverSingleMainBoardType(Assembly assembly, string sourceLabel)
    {
        var mainTypes = GetAssemblyTypesOrThrow(assembly, sourceLabel, nameof(BoardDefinition))
            .Where(t => !t.IsAbstract && !t.IsInterface && !t.ContainsGenericParameters && typeof(BoardDefinition).IsAssignableFrom(t) && !BoardDefinition.IsDerivedBoardType(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToArray();

        if (mainTypes.Length != 1)
        {
            throw new InvalidDataException(
                $"{sourceLabel}:BoardDefinition OSCFG_TOPOLOGY: Expected exactly one main BoardDefinition in '{assembly.GetName().Name}', found {mainTypes.Length}.");
        }
        return mainTypes[0];
    }

    private static Type DiscoverSingleOverlayType(Assembly assembly, string sourceLabel)
    {
        var overlayTypes = GetAssemblyTypesOrThrow(assembly, sourceLabel, nameof(OverlayDefinition))
            .Where(t => !t.IsAbstract && !t.IsInterface && !t.ContainsGenericParameters && typeof(OverlayDefinition).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToArray();

        if (overlayTypes.Length != 1)
        {
            throw new InvalidDataException(
                $"{sourceLabel}:OverlayDefinition OSCFG_TOPOLOGY: Expected exactly one OverlayDefinition in '{sourceLabel}', found {overlayTypes.Length}.");
        }
        return overlayTypes[0];
    }

    private static T InstantiateType<T>(Type type, string kindLabel, string sourceLabel, string? sourceDir)
        where T : class
    {
        try
        {
            return Activator.CreateInstance(type) as T
                ?? throw new InvalidDataException(
                    $"{sourceLabel}:{type.Name} OSCFG_TOPOLOGY: Could not instantiate {kindLabel} '{type.FullName}'.");
        }
        catch (MemberAccessException ex)
        {
            throw new InvalidDataException(
                $"{sourceLabel}:{type.Name} OSCFG_TOPOLOGY: {kindLabel} '{type.FullName}' must declare a public parameterless constructor.",
                ex);
        }
        catch (Exception ex) when (ex is TargetInvocationException or TypeInitializationException or InvalidDataException or KeyNotFoundException or ArgumentException)
        {
            var ctx = new ValidationContext();
            HardwareDiagnostics.NormalizeDiagnosticException(ex, new SourceRef(sourceLabel, type.Name), sourceDir, ctx);
            HardwareDiagnostics.ThrowNormalizedIfErrors(ctx, sourceDir);
            throw;
        }
    }

    private static bool TryReadAssemblyMetadata(
        PEReader pe,
        bool readReferences,
        out string? simpleName,
        out IReadOnlyList<string> referencedNames)
    {
        simpleName = null;
        referencedNames = [];
        if (!pe.HasMetadata)
            return false;
        var mr = pe.GetMetadataReader();
        if (!mr.IsAssembly)
            return false;
        string name = mr.GetString(mr.GetAssemblyDefinition().Name);
        if (string.IsNullOrWhiteSpace(name))
            return false;
        simpleName = name;
        if (readReferences && mr.AssemblyReferences.Count > 0)
        {
            var refs = new List<string>(mr.AssemblyReferences.Count);
            foreach (var handle in mr.AssemblyReferences)
                refs.Add(mr.GetString(mr.GetAssemblyReference(handle).Name));
            referencedNames = refs;
        }
        return true;
    }

    internal static bool TryReadAssemblyMetadata(
        byte[] peBytes,
        out string? simpleName,
        out IReadOnlyList<string> referencedNames)
    {
        simpleName = null;
        referencedNames = [];
        try
        {
            using var ms = new MemoryStream(peBytes, writable: false);
            using var pe = new PEReader(ms);
            return TryReadAssemblyMetadata(pe, readReferences: true, out simpleName, out referencedNames);
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string? TryReadAssemblySimpleNameFromFile(string assemblyPath)
    {
        try
        {
            using var fs = new FileStream(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var pe = new PEReader(fs);
            return TryReadAssemblyMetadata(pe, readReferences: false, out string? name, out _) ? name : null;
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsLoadedOrSystemAssembly(AssemblyLoadContext parentHostAlc, string simpleName) =>
        RoslynCompiler.TrustedPlatformAssemblySimpleNames.Contains(simpleName) ||
        RoslynCompiler.SystemReferenceSimpleNames.Contains(simpleName) ||
        TryFindLoadedAssembly(parentHostAlc, simpleName) is not null;

    private static Assembly? TryFindLoadedAssembly(AssemblyLoadContext parentHostAlc, string simpleName)
    {
        foreach (var asm in parentHostAlc.Assemblies)
        {
            if (string.Equals(asm.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                return asm;
        }
        if (!ReferenceEquals(parentHostAlc, AssemblyLoadContext.Default))
        {
            foreach (var asm in AssemblyLoadContext.Default.Assemblies)
            {
                if (string.Equals(asm.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                    return asm;
            }
        }
        return null;
    }

    private static string NormalizePathForDiagnostic(string path, string sourceDir)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;
        try
        {
            if (Path.IsPathRooted(path))
                return Path.GetRelativePath(sourceDir, path).Replace('\\', '/');
        }
        catch
        {
        }
        return path.Replace('\\', '/');
    }

    private static void WriteFileAtomically(string targetPath, byte[] bytes)
    {
        if (Path.GetDirectoryName(targetPath) is { Length: > 0 } dir)
            Directory.CreateDirectory(dir);
        string tmp = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                fs.Write(bytes);
            File.Move(tmp, targetPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tmp))
                    File.Delete(tmp);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
