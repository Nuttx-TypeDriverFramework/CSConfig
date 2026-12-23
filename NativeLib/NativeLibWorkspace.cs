using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSConfig.Codegen;
using CSConfig.Config;
using CSConfig.Hosting;
using CSConfig.Runtime;

namespace CSConfig.NativeLib;

public sealed partial class NativeLibWorkspace : IWorkspaceSession
{
    internal const string DescriptorName = "csconfig-workspace.json";
    private const int CurrentFormatVersion = 1;

    private static readonly ConditionalWeakTable<ConvertedConfig, NativeLibWorkspace> ModelWorkspaces = new();

    internal sealed record Inputs(
        int SchemaVersion,
        string? HostKind,
        ProjectInputs Project,
        ModuleInput[]? Modules = null);

    internal sealed record ProjectInputs(
        string Name,
        string? ProjectFile,
        string ProjectDir,
        string? DefaultConfig = null,
        string? BoardSupportPackage = null);

    internal sealed record ModuleInput(
        string Id,
        string? Kind = null,
        string? Version = null,
        string? Root = null,
        string? NativeDir = null,
        string? IncludeDir = null,
        string? Csconfig = null);

    internal sealed record Descriptor(
        int FormatVersion,
        Inputs Selection,
        string? Catalog = null,
        string? CatalogDefinition = null,
        string? CatalogCachePath = null,
        string? CatalogSha256 = null,
        string[]? MountedSidecarModuleIds = null);

    [JsonSourceGenerationOptions(
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(Descriptor))]
    [JsonSerializable(typeof(Inputs))]
    internal partial class WorkspaceJsonContext : JsonSerializerContext { }

    internal static readonly WorkspaceJsonContext FormattedJson = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    });

    internal Inputs Selection { get; }
    private string? catalog;
    private string? catalogDefinition;
    private string? catalogCachePath;
    private string? catalogSha256;
    private string[] mountedSidecarModuleIds;

    public string WorkspaceDirectory { get; }
    public string SourceRoot => Selection.Project.ProjectDir;
    public string Profile { get; }
    public string UserConfigFile { get; }
    public string? SnapshotFile => Path.Combine(WorkspaceDirectory, ConvertedConfig.DiagnosticSnapshotFileName);
    public string? BaselineFile => null;
    public string HeaderFile => Path.Combine(WorkspaceDirectory, "include", "ics_lib_config.h");
    public string? ResolvedConfigFile => Path.Combine(WorkspaceDirectory, ".config");
    public string? HardwareMetadataFile => Path.Combine(WorkspaceDirectory, "csconfig.cmake");
    public string GeneratedOutputDirectory => WorkspaceDirectory;
    public bool HasHardware => false;
    public ProjectIdentity? Project => null;

    public string SourceSummary
    {
        get
        {
            var lines = new List<string> { $"{Selection.Project.Name}  {Selection.Project.ProjectDir}" };
            if (!string.IsNullOrWhiteSpace(Selection.Project.BoardSupportPackage))
                lines.Add($"board  {Selection.Project.BoardSupportPackage}");
            foreach (var mod in Selection.Modules ?? [])
                lines.Add($"{mod.Id}  {mod.Root ?? mod.IncludeDir ?? mod.Csconfig ?? ""}".TrimEnd());
            return string.Join(Environment.NewLine, lines);
        }
    }

    internal static bool TryGetForModel(ConvertedConfig model, out NativeLibWorkspace? workspace) =>
        ModelWorkspaces.TryGetValue(model, out workspace);

    internal bool HasKernelModule =>
        (Selection.Modules ?? []).Any(IsKernelModule);

    internal static bool IsKernelModule(ModuleInput module) =>
        string.Equals(module.Kind, "kernel", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(module.Id, "NuttX.kernel", StringComparison.OrdinalIgnoreCase);

    internal RuntimeBoardManifest? LoadBoardManifest() =>
        RuntimeBoardManifest.TryLoad(Selection.Project.BoardSupportPackage);

    internal IReadOnlyList<string> CollectIncludeDirectories()
    {
        var result = new List<string>();
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);

        void AddIfExists(string? dir, bool requireExists = true)
        {
            if (string.IsNullOrWhiteSpace(dir))
                return;
            string full = Path.GetFullPath(dir);
            if (requireExists && !Directory.Exists(full))
                return;
            if (seen.Add(full))
                result.Add(full);
        }

        // Always include workspace include directory (contains ics_lib_config.h and optional nuttx/config.h).
        AddIfExists(Path.Combine(WorkspaceDirectory, "include"), requireExists: false);

        if (!string.IsNullOrWhiteSpace(Selection.Project.BoardSupportPackage))
            AddIfExists(Path.Combine(Selection.Project.BoardSupportPackage, "include"));

        foreach (var mod in Selection.Modules ?? [])
        {
            AddIfExists(mod.IncludeDir);
            if (IsKernelModule(mod) && !string.IsNullOrWhiteSpace(mod.Root))
                AddIfExists(Path.Combine(mod.Root, "include"));
        }

        return result;
    }

    public static IDisposable LockPublication(string directory)
    {
        Directory.CreateDirectory(directory);
        return ArtifactStaging.AcquireLock(Path.Combine(directory, ".csconfig-publish.lock"));
    }

    IDisposable IWorkspaceSession.LockPublication() => LockPublication(WorkspaceDirectory);

    private NativeLibWorkspace(
        string directory,
        Inputs selection,
        string? catalog,
        string? catalogDefinition,
        string? catalogCachePath,
        string? catalogSha256,
        string[]? mountedSidecarModuleIds)
    {
        WorkspaceDirectory = Path.GetFullPath(directory);
        Selection = selection;
        this.catalog = catalog;
        this.catalogDefinition = catalogDefinition;
        this.catalogCachePath = catalogCachePath;
        this.catalogSha256 = catalogSha256;
        this.mountedSidecarModuleIds = mountedSidecarModuleIds ?? [];

        UserConfigFile = !string.IsNullOrWhiteSpace(selection.Project.DefaultConfig)
            ? Path.GetFullPath(selection.Project.DefaultConfig)
            : Path.Combine(selection.Project.ProjectDir, "default.csconfig");

        var board = RuntimeBoardManifest.TryLoad(selection.Project.BoardSupportPackage);
        Profile = board != null
            ? $"{selection.Project.Name} ({board.BoardName})"
            : selection.Project.Name;

        CSConfigCache.ActiveWorkspaceCacheDir = Path.Combine(WorkspaceDirectory, ".cache");
    }

    public string? ResolveSource(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key[0] == '@')
            return null;
        if (Path.IsPathFullyQualified(key))
            return key;
        if (key.StartsWith("project/", StringComparison.Ordinal))
        {
            string path = Path.Combine(Selection.Project.ProjectDir, key["project/".Length..]);
            return File.Exists(path) ? path : null;
        }
        foreach (var mod in Selection.Modules ?? [])
        {
            string prefix = "modules/" + mod.Id + "/";
            if (!key.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            string rel = key[prefix.Length..];
            if (!string.IsNullOrWhiteSpace(mod.Csconfig))
            {
                string? csDir = Path.GetDirectoryName(Path.GetFullPath(mod.Csconfig));
                if (!string.IsNullOrEmpty(csDir))
                {
                    string candidate = Path.Combine(csDir, rel);
                    if (File.Exists(candidate))
                        return candidate;
                }
            }
            if (!string.IsNullOrWhiteSpace(mod.Root))
            {
                string candidate = Path.Combine(mod.Root, rel);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        string direct = Path.Combine(SourceRoot, key);
        return File.Exists(direct) ? direct : null;
    }

    public void RequireRegisteredProject()
    {
        // Static library workspaces are self-contained and do not require a NuttX ProjectIdentity.
    }

    public static NativeLibWorkspace Open(string directory)
    {
        string fullDir = Path.GetFullPath(directory);
        string descriptorPath = Path.Combine(fullDir, DescriptorName);
        if (!File.Exists(descriptorPath))
            throw new FileNotFoundException($"CSConfig workspace descriptor not found: {descriptorPath}", descriptorPath);

        var data = JsonSerializer.Deserialize(File.ReadAllBytes(descriptorPath), FormattedJson.Descriptor);
        if (data is not { FormatVersion: CurrentFormatVersion, Selection: { Project: { } project } selected } ||
            string.IsNullOrWhiteSpace(project.Name) ||
            string.IsNullOrWhiteSpace(project.ProjectDir))
        {
            throw new InvalidDataException($"Invalid CSConfig.NativeLib workspace descriptor: {descriptorPath}");
        }

        if (!string.IsNullOrWhiteSpace(data.Catalog) && !File.Exists(Path.Combine(fullDir, data.Catalog)))
            throw new FileNotFoundException("The compiled module configuration catalog is missing. Reconfigure this project.");

        return new NativeLibWorkspace(
            fullDir,
            selected,
            data.Catalog,
            data.CatalogDefinition,
            data.CatalogCachePath,
            data.CatalogSha256,
            data.MountedSidecarModuleIds);
    }

    public static NativeLibWorkspace ConfigureSelected(
        string directory,
        string inputsJsonPath,
        bool resetOnProfileChange = false)
    {
        if (string.IsNullOrWhiteSpace(inputsJsonPath) || !File.Exists(inputsJsonPath))
            throw new FileNotFoundException($"CSConfig inputs file not found: {inputsJsonPath}", inputsJsonPath);

        var rawInputs = JsonSerializer.Deserialize(File.ReadAllBytes(inputsJsonPath), FormattedJson.Inputs)
            ?? throw new InvalidDataException($"Failed to parse CSConfig inputs: {inputsJsonPath}");

        var normalized = ValidateAndNormalizeInputs(rawInputs, inputsJsonPath);

        string fullDir = Path.GetFullPath(directory);
        Directory.CreateDirectory(fullDir);
        using var publication = LockPublication(fullDir);
        CSConfigCache.ActiveWorkspaceCacheDir = Path.Combine(fullDir, ".cache");

        string descriptorPath = Path.Combine(fullDir, DescriptorName);
        var previous = File.Exists(descriptorPath)
            ? JsonSerializer.Deserialize(File.ReadAllBytes(descriptorPath), FormattedJson.Descriptor)
            : null;

        bool shouldReset = false;
        if (previous?.Selection?.Project is { } prevProj)
        {
            bool differentProject =
                !string.Equals(prevProj.Name, normalized.Project.Name, StringComparison.OrdinalIgnoreCase) ||
                !SamePath(prevProj.ProjectDir, normalized.Project.ProjectDir);

            if (differentProject)
            {
                if (!resetOnProfileChange)
                    throw new InvalidOperationException(
                        $"This build directory belongs to '{prevProj.Name}' at '{prevProj.ProjectDir}'. " +
                        "Pass --reset-on-profile-change or use a new build directory.");
                shouldReset = true;
            }
        }

        var (builtCatalog, mountedIds, standaloneModules, warnings) = CompileSidecarModules(normalized);
        foreach (string warning in warnings)
            Console.Error.WriteLine("Warning: " + warning);

        string? dllRel = null;
        string? rulesId = null;
        string? cachePath = null;
        string? catalogSha = null;

        if (builtCatalog != null)
        {
            dllRel = Path.Combine("catalog", builtCatalog.RulesId[..16] + ".dll");
            string destination = Path.Combine(fullDir, dllRel);
            rulesId = builtCatalog.RulesId;
            cachePath = Path.GetFullPath(builtCatalog.CachedDllPath);
            catalogSha = SidecarCompiler.ComputeFileSha256Hex(cachePath);
            PublishCatalogFiles(fullDir, builtCatalog, destination, catalogSha);
        }

        var workspace = new NativeLibWorkspace(
            fullDir,
            normalized,
            dllRel,
            rulesId,
            cachePath,
            catalogSha,
            mountedIds);

        var preloaded = CombineCompiledModules(builtCatalog?.Modules, standaloneModules);
        var model = workspace.LoadModelInternal(out var modelWarnings, userFile: null, loadDefaultUserFile: false, preloaded);
        foreach (string warning in modelWarnings)
            Console.Error.WriteLine("Warning: " + warning);

        if (shouldReset)
        {
            WorkspacePublication.InvalidateHeaderOutputs(workspace);
            NativeLibFirmwareGenerator.Instance.Invalidate(workspace);
            WorkspacePublication.TryDeleteFile(descriptorPath);
        }

        // Ensure <projectDir>/default.csconfig exists so CSConfig.Wpf can edit it directly on Save.
        if (!File.Exists(workspace.UserConfigFile))
            model.SaveUserConfig(workspace.UserConfigFile);

        var descriptor = new Descriptor(
            CurrentFormatVersion,
            normalized,
            dllRel,
            rulesId,
            cachePath,
            catalogSha,
            mountedIds);

        ArtifactStaging.WriteIfChanged(
            descriptorPath,
            JsonSerializer.Serialize(descriptor, FormattedJson.Descriptor) + "\n");

        if (previous?.Catalog != null && !string.Equals(previous.Catalog, dllRel, StringComparison.Ordinal))
            WorkspacePublication.TryDeleteFile(Path.Combine(fullDir, previous.Catalog));

        return workspace;
    }

    public static NativeLibWorkspace OpenForUserFile(string userConfigPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userConfigPath);
        string fullUser = Path.GetFullPath(userConfigPath);
        string? dir = Path.GetDirectoryName(fullUser);
        if (!string.IsNullOrEmpty(dir))
        {
            string directDescriptor = Path.Combine(dir, DescriptorName);
            if (File.Exists(directDescriptor))
                return Open(dir);
        }
        throw new InvalidOperationException(
            $"Cannot locate a configured CSConfig.NativeLib workspace for '{fullUser}'. " +
            "Run 'configure-selected' and open the workspace directory via '--workspace <ws>'.");
    }

    public void VerifyFreshLocked(ConvertedConfig? model = null)
    {
        var current = Open(WorkspaceDirectory);
        if (!string.Equals(current.catalog, catalog, StringComparison.Ordinal) ||
            !string.Equals(current.catalogDefinition, catalogDefinition, StringComparison.Ordinal) ||
            !string.Equals(current.catalogSha256, catalogSha256, StringComparison.Ordinal) ||
            !SelectionMatches(current.Selection, Selection))
        {
            throw new InvalidOperationException("The build directory was reconfigured. Reopen it before saving.");
        }
    }

    public ConvertedConfig LoadModel(
        out IReadOnlyList<string> warnings,
        string? userFile = null,
        bool loadDefaultUserFile = true) =>
        LoadModelInternal(out warnings, userFile, loadDefaultUserFile, preloadedModules: null);

    private ConvertedConfig LoadModelInternal(
        out IReadOnlyList<string> warnings,
        string? userFile,
        bool loadDefaultUserFile,
        ConfigModule[]? preloadedModules)
    {
        var boardManifest = LoadBoardManifest();
        ConfigModule[] sidecars = preloadedModules ?? LoadWorkspaceSidecarModules();
        var rootModule = NativeLibConfigCatalog.CreateRootModule(
            hasRuntimeBoardManifest: boardManifest != null,
            boardDisplayName: boardManifest?.DisplayName);

        var allModules = new List<ConfigModule>(sidecars.Length + 1) { rootModule };
        allModules.AddRange(sidecars);

        var model = ConvertedConfig.Load(new SidecarLoadOptions
        {
            EntrySource = NativeLibConfigCatalog.RootSource,
            PrecompiledModules = allModules,
            AdditionalRootPrefixes = ["project/", "modules/"],
            SymbolFormat = NativeLibSymbolFormat.Instance,
            CaptureDefaultsAsBaselineIfEmpty = true
        });

        ModelWorkspaces.AddOrUpdate(model, this);

        string? effectiveUserFile = userFile ?? (loadDefaultUserFile && File.Exists(UserConfigFile) ? UserConfigFile : null);
        warnings = effectiveUserFile != null
            ? model.LoadUserConfig(effectiveUserFile)
            : [];
        return model;
    }

    private ConvertedConfig LoadModelWithBaseline(
        IReadOnlyDictionary<string, JsonElement>? baselineJsonValues,
        IReadOnlyDictionary<string, string>? baselineChoices)
    {
        var boardManifest = LoadBoardManifest();
        ConfigModule[] sidecars = LoadWorkspaceSidecarModules();
        var rootModule = NativeLibConfigCatalog.CreateRootModule(
            hasRuntimeBoardManifest: boardManifest != null,
            boardDisplayName: boardManifest?.DisplayName);

        var allModules = new List<ConfigModule>(sidecars.Length + 1) { rootModule };
        allModules.AddRange(sidecars);

        return ConvertedConfig.Load(new SidecarLoadOptions
        {
            EntrySource = NativeLibConfigCatalog.RootSource,
            PrecompiledModules = allModules,
            AdditionalRootPrefixes = ["project/", "modules/"],
            SymbolFormat = NativeLibSymbolFormat.Instance,
            BaselineJsonValues = baselineJsonValues,
            BaselineChoices = baselineChoices,
            BaselineValuesAreDecoded = true,
            CaptureDefaultsAsBaselineIfEmpty = true
        });
    }

    public void SaveUserConfig(ConvertedConfig model, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        using var publication = LockPublication(WorkspaceDirectory);
        VerifyFreshLocked(model);

        string target = string.IsNullOrWhiteSpace(path) ? UserConfigFile : Path.GetFullPath(path);
        bool savingDefaultUserFile = SamePath(target, UserConfigFile);
        model.SaveUserConfig(target);
        if (savingDefaultUserFile && SnapshotFile != null)
        {
            try
            {
                model.SaveDiagnosticSnapshot(SnapshotFile);
            }
            catch
            {
                WorkspacePublication.TryDeleteFile(SnapshotFile);
                throw;
            }
        }
    }

    public void SaveBaseline(ConvertedConfig model, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Specify an output path when saving a baseline for a static library workspace.", nameof(path));

        using var publication = LockPublication(WorkspaceDirectory);
        VerifyFreshLocked(model);
        model.SaveBaseline(Path.GetFullPath(path), LoadModelWithBaseline);
    }

    private ConfigModule[] LoadWorkspaceSidecarModules()
    {
        var modules = new List<ConfigModule>();
        if (!string.IsNullOrWhiteSpace(catalog))
        {
            string dllPath = Path.Combine(WorkspaceDirectory, catalog);
            if (!File.Exists(dllPath))
                throw new FileNotFoundException("The compiled configuration catalog is missing. Reconfigure this project.", dllPath);
            modules.AddRange(SidecarCompiler.LoadModulesFromDllPath(dllPath, catalogCachePath, catalogSha256));
        }

        // Also compile any custom-named single-file module CSConfig files that weren't discovered by directory scan.
        var mountedSet = new HashSet<string>(mountedSidecarModuleIds, StringComparer.Ordinal);
        foreach (var mod in Selection.Modules ?? [])
        {
            if (IsKernelModule(mod) || string.IsNullOrWhiteSpace(mod.Csconfig) || !File.Exists(mod.Csconfig))
                continue;
            if (!mountedSet.Contains(mod.Id))
                continue;
            string logical = "modules/" + mod.Id + "/CSConfig.cs";
            if (modules.Any(m => string.Equals(m.Source, logical, StringComparison.Ordinal)))
                continue;
            modules.Add(SidecarCompiler.CompileSingleFile(mod.Csconfig, logical));
        }

        return [.. modules];
    }

    private static (CatalogBuildResult? Catalog, string[] MountedIds, ConfigModule[] StandaloneModules, List<string> Warnings)
        CompileSidecarModules(Inputs selection)
    {
        var warnings = new List<string>();
        var candidateSpecs = new List<(string? ModuleId, SidecarRootSpec Spec)>();
        var customSingleFiles = new List<(string ModuleId, string FilePath)>();

        string projectCsConfig = Path.Combine(selection.Project.ProjectDir, "CSConfig.cs");
        bool hasProjectCsConfig = File.Exists(projectCsConfig);
        if (hasProjectCsConfig)
        {
            candidateSpecs.Add((null, new SidecarRootSpec(
                "project",
                selection.Project.ProjectDir,
                StopAtMarkerFile: true,
                MarkerFileName: "module.icsmod")));
        }

        foreach (var mod in selection.Modules ?? [])
        {
            if (IsKernelModule(mod))
                continue;

            string? csconfigPath = ResolveModuleCsconfigPath(mod);
            if (csconfigPath == null)
                continue;

            string fileName = Path.GetFileName(csconfigPath);
            if (string.Equals(fileName, "CSConfig.cs", StringComparison.Ordinal))
            {
                string csDir = Path.GetDirectoryName(csconfigPath)!;
                candidateSpecs.Add((mod.Id, new SidecarRootSpec(
                    "modules/" + mod.Id,
                    csDir,
                    StopAtMarkerFile: true,
                    MarkerFileName: "module.icsmod")));
            }
            else
            {
                customSingleFiles.Add((mod.Id, csconfigPath));
            }
        }

        CatalogBuildResult? builtCatalog = null;
        var mountedIds = new List<string>();
        var standaloneModules = new List<ConfigModule>();

        if (candidateSpecs.Count > 0)
        {
            try
            {
                builtCatalog = SidecarCompiler.BuildCatalog(candidateSpecs.Select(c => c.Spec).ToArray());
                foreach (var (modId, _) in candidateSpecs)
                {
                    if (modId != null)
                        mountedIds.Add(modId);
                }
            }
            catch (Exception combinedEx)
            {
                // Project-owned CSConfig.cs errors must always fail loudly.
                if (hasProjectCsConfig)
                    _ = SidecarCompiler.BuildCatalog([candidateSpecs[0].Spec]);

                var compatibleSpecs = new List<SidecarRootSpec>();
                if (hasProjectCsConfig)
                    compatibleSpecs.Add(candidateSpecs[0].Spec);

                foreach (var (modId, spec) in candidateSpecs)
                {
                    if (modId == null)
                        continue;
                    try
                    {
                        _ = SidecarCompiler.BuildCatalog([spec]);
                        compatibleSpecs.Add(spec);
                        mountedIds.Add(modId);
                    }
                    catch (Exception modEx)
                    {
                        warnings.Add($"Skipping CSConfig.cs for module '{modId}' (not standalone-compatible: {modEx.Message})");
                    }
                }

                if (compatibleSpecs.Count > 0)
                {
                    builtCatalog = SidecarCompiler.BuildCatalog(compatibleSpecs);
                }
                else if (candidateSpecs.All(c => c.ModuleId == null))
                {
                    throw new InvalidDataException(combinedEx.Message, combinedEx);
                }
            }
        }

        foreach (var (modId, filePath) in customSingleFiles)
        {
            try
            {
                standaloneModules.Add(SidecarCompiler.CompileSingleFile(filePath, "modules/" + modId + "/CSConfig.cs"));
                mountedIds.Add(modId);
            }
            catch (Exception ex)
            {
                warnings.Add($"Skipping CSConfig file '{filePath}' for module '{modId}' (not standalone-compatible: {ex.Message})");
            }
        }

        return (builtCatalog, mountedIds.Distinct(StringComparer.Ordinal).ToArray(), [.. standaloneModules], warnings);
    }

    private static ConfigModule[] CombineCompiledModules(ConfigModule[]? catalogModules, ConfigModule[] standaloneModules)
    {
        if (catalogModules == null || catalogModules.Length == 0)
            return standaloneModules;
        if (standaloneModules.Length == 0)
            return catalogModules;
        var combined = new ConfigModule[catalogModules.Length + standaloneModules.Length];
        Array.Copy(catalogModules, combined, catalogModules.Length);
        Array.Copy(standaloneModules, 0, combined, catalogModules.Length, standaloneModules.Length);
        return combined;
    }

    private static string? ResolveModuleCsconfigPath(ModuleInput mod)
    {
        if (!string.IsNullOrWhiteSpace(mod.Csconfig))
        {
            string full = Path.GetFullPath(mod.Csconfig);
            if (File.Exists(full))
                return full;
        }
        return null;
    }

    private static Inputs ValidateAndNormalizeInputs(Inputs raw, string inputsJsonPath)
    {
        if (raw.SchemaVersion != 0 && raw.SchemaVersion != 1)
            throw new InvalidDataException($"Unsupported csconfig-inputs.json schemaVersion {raw.SchemaVersion} in '{inputsJsonPath}'. Expected 1.");
        if (!string.IsNullOrWhiteSpace(raw.HostKind) &&
            !string.Equals(raw.HostKind, "nativelib", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Incompatible hostKind '{raw.HostKind}' in '{inputsJsonPath}'. Expected 'nativelib'.");
        }
        if (raw.Project == null ||
            string.IsNullOrWhiteSpace(raw.Project.Name) ||
            string.IsNullOrWhiteSpace(raw.Project.ProjectDir))
        {
            throw new InvalidDataException($"Incomplete csconfig-inputs.json '{inputsJsonPath}': missing project.name or project.projectDir.");
        }

        string projectDir = Path.GetFullPath(raw.Project.ProjectDir);
        string? projectFile = string.IsNullOrWhiteSpace(raw.Project.ProjectFile) ? null : Path.GetFullPath(raw.Project.ProjectFile);
        string defaultConfig = string.IsNullOrWhiteSpace(raw.Project.DefaultConfig)
            ? Path.Combine(projectDir, "default.csconfig")
            : Path.GetFullPath(raw.Project.DefaultConfig);
        ConvertedConfig.ValidateUserFilePath(defaultConfig);

        string? bsp = string.IsNullOrWhiteSpace(raw.Project.BoardSupportPackage)
            ? null
            : Path.GetFullPath(raw.Project.BoardSupportPackage);

        var normalizedModules = new List<ModuleInput>();
        var seenModuleIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mod in raw.Modules ?? [])
        {
            if (mod == null || string.IsNullOrWhiteSpace(mod.Id))
                throw new InvalidDataException($"Invalid module entry in '{inputsJsonPath}': missing module id.");
            if (!seenModuleIds.Add(mod.Id))
                throw new InvalidDataException($"Duplicate module id '{mod.Id}' in '{inputsJsonPath}'.");

            normalizedModules.Add(new ModuleInput(
                Id: mod.Id.Trim(),
                Kind: string.IsNullOrWhiteSpace(mod.Kind) ? null : mod.Kind.Trim(),
                Version: string.IsNullOrWhiteSpace(mod.Version) ? null : mod.Version.Trim(),
                Root: string.IsNullOrWhiteSpace(mod.Root) ? null : Path.GetFullPath(mod.Root),
                NativeDir: string.IsNullOrWhiteSpace(mod.NativeDir) ? null : Path.GetFullPath(mod.NativeDir),
                IncludeDir: string.IsNullOrWhiteSpace(mod.IncludeDir) ? null : Path.GetFullPath(mod.IncludeDir),
                Csconfig: string.IsNullOrWhiteSpace(mod.Csconfig) ? null : Path.GetFullPath(mod.Csconfig)));
        }

        return new Inputs(
            SchemaVersion: 1,
            HostKind: "nativelib",
            Project: new ProjectInputs(
                Name: raw.Project.Name.Trim(),
                ProjectFile: projectFile,
                ProjectDir: projectDir,
                DefaultConfig: defaultConfig,
                BoardSupportPackage: bsp),
            Modules: [.. normalizedModules]);
    }

    private static bool FileMatchesSha256(string path, string expectedSha256)
    {
        if (!File.Exists(path))
            return false;
        try
        {
            return string.Equals(SidecarCompiler.ComputeFileSha256Hex(path), expectedSha256, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void PublishCatalogFiles(
        string workspaceDirectory,
        CatalogBuildResult builtCatalog,
        string destination,
        string expectedCatalogSha256)
    {
        string catalogDir = Path.Combine(workspaceDirectory, "catalog");
        Directory.CreateDirectory(catalogDir);
        if (!FileMatchesSha256(destination, expectedCatalogSha256))
        {
            string tmpDll = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(builtCatalog.CachedDllPath, tmpDll, overwrite: true);
                File.Move(tmpDll, destination, overwrite: true);
            }
            finally
            {
                WorkspacePublication.TryDeleteFile(tmpDll);
            }
        }

        ArtifactStaging.WriteIfChanged(
            Path.Combine(catalogDir, "software-inputs.txt"),
            string.Join("\n", builtCatalog.SoftwareInputPaths) + (builtCatalog.SoftwareInputPaths.Length > 0 ? "\n" : ""));
        ArtifactStaging.WriteIfChanged(
            Path.Combine(catalogDir, "definition-id.txt"),
            builtCatalog.RulesId);
    }

    internal static bool SamePath(string a, string b) => string.Equals(
        Path.GetFullPath(a),
        Path.GetFullPath(b),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool SameOptionalPath(string? a, string? b) =>
        (string.IsNullOrWhiteSpace(a) && string.IsNullOrWhiteSpace(b)) ||
        (!string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && SamePath(a, b));

    private static bool SelectionMatches(Inputs a, Inputs b)
    {
        if (!string.Equals(a.Project.Name, b.Project.Name, StringComparison.Ordinal) ||
            !SamePath(a.Project.ProjectDir, b.Project.ProjectDir) ||
            !SameOptionalPath(a.Project.ProjectFile, b.Project.ProjectFile) ||
            !SameOptionalPath(a.Project.DefaultConfig, b.Project.DefaultConfig) ||
            !SameOptionalPath(a.Project.BoardSupportPackage, b.Project.BoardSupportPackage))
        {
            return false;
        }

        var modsA = a.Modules ?? [];
        var modsB = b.Modules ?? [];
        if (modsA.Length != modsB.Length)
            return false;

        for (int i = 0; i < modsA.Length; i++)
        {
            var ma = modsA[i];
            var mb = modsB[i];
            if (!string.Equals(ma.Id, mb.Id, StringComparison.Ordinal) ||
                !string.Equals(ma.Kind, mb.Kind, StringComparison.Ordinal) ||
                !string.Equals(ma.Version, mb.Version, StringComparison.Ordinal) ||
                !SameOptionalPath(ma.Root, mb.Root) ||
                !SameOptionalPath(ma.NativeDir, mb.NativeDir) ||
                !SameOptionalPath(ma.IncludeDir, mb.IncludeDir) ||
                !SameOptionalPath(ma.Csconfig, mb.Csconfig))
            {
                return false;
            }
        }

        return true;
    }
}

public sealed class NativeLibWorkspaceService : IWorkspaceService
{
    public static NativeLibWorkspaceService Instance { get; } = new();

    public IWorkspaceSession Open(string workspaceDirectory) =>
        NativeLibWorkspace.Open(workspaceDirectory);

    public IWorkspaceSession ConfigureSelected(
        string workspaceDirectory,
        string inputsJsonPath,
        bool resetOnProfileChange = false,
        string? boardDllPath = null) =>
        NativeLibWorkspace.ConfigureSelected(workspaceDirectory, inputsJsonPath, resetOnProfileChange);

    public IWorkspaceSession OpenForUserFile(string userConfigPath) =>
        NativeLibWorkspace.OpenForUserFile(userConfigPath);

    public ConvertedConfig LoadCatalog(string? sourceRoot = null, string? baselinePath = null)
    {
        var modules = new List<ConfigModule>
        {
            NativeLibConfigCatalog.CreateRootModule(hasRuntimeBoardManifest: false)
        };

        if (!string.IsNullOrWhiteSpace(sourceRoot))
        {
            string fullRoot = Path.GetFullPath(sourceRoot);
            if (File.Exists(Path.Combine(fullRoot, "CSConfig.cs")))
            {
                var compiled = SidecarCompiler.CompileOrLoad([new SidecarRootSpec("project", fullRoot, StopAtMarkerFile: true, MarkerFileName: "module.icsmod")]);
                modules.AddRange(compiled);
            }
        }

        LoadedBaseline? baseline = !string.IsNullOrWhiteSpace(baselinePath)
            ? NativeLibConfigExporter.Instance.ReadBaseline(baselinePath)
            : null;

        return ConvertedConfig.Load(new SidecarLoadOptions
        {
            EntrySource = NativeLibConfigCatalog.RootSource,
            PrecompiledModules = modules,
            AdditionalRootPrefixes = ["project/"],
            SymbolFormat = NativeLibSymbolFormat.Instance,
            BaselineSettings = baseline?.Values,
            BaselineRawSettings = baseline?.RawSettings,
            BaselineJsonValues = baseline?.JsonValues,
            BaselineChoices = baseline?.Choices,
            BaselineValuesAreDecoded = baseline?.ValuesAreDecoded ?? false,
            CaptureDefaultsAsBaselineIfEmpty = true
        });
    }

    public IDisposable LockPublication(string workspaceDirectory) =>
        NativeLibWorkspace.LockPublication(workspaceDirectory);

    public string FormatMissingProjectMessage(ProjectIdentity project, string issue) => issue;
}
