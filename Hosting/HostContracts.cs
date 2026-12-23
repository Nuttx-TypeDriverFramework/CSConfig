using CSConfig.Config;
using CSConfig.Hardware;
using CSConfig.Runtime;

namespace CSConfig.Hosting;

[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class HostAdapterAttribute(Type adapterType) : Attribute
{
    public Type AdapterType { get; } = adapterType;
}

public sealed record HostMetadata(
    string Id,
    string DisplayName,
    string CliDescription,
    string BannerTitle,
    string DefaultUserConfigFileName,
    string DefaultHeaderFileName,
    string? DefaultResolvedConfigName,
    string SourceRootDialogTitle,
    string RestoreInstructions,
    string BaselineDialogTitle,
    string BaselineDialogFilter,
    string HeaderDialogFilter);

public interface IWorkspaceSession
{
    string WorkspaceDirectory { get; }
    string SourceRoot { get; }
    string Profile { get; }
    string UserConfigFile { get; }
    string? SnapshotFile { get; }
    string? BaselineFile { get; }
    string HeaderFile { get; }
    string? ResolvedConfigFile { get; }
    string? HardwareMetadataFile { get; }
    string GeneratedOutputDirectory { get; }
    string SourceSummary { get; }
    bool HasHardware { get; }
    ProjectIdentity? Project { get; }

    string? ResolveSource(string key);
    void RequireRegisteredProject();
    IDisposable LockPublication();
    void VerifyFreshLocked(ConvertedConfig? model = null) { }
    ConvertedConfig LoadModel(
        out IReadOnlyList<string> warnings,
        string? userFile = null,
        bool loadDefaultUserFile = true);
    void SaveUserConfig(ConvertedConfig model, string? path = null);
    void SaveBaseline(ConvertedConfig model, string? path = null);
}

public interface IWorkspaceService
{
    IWorkspaceSession Open(string workspaceDirectory);
    IWorkspaceSession ConfigureSelected(string workspaceDirectory, string inputsJsonPath, bool resetOnProfileChange = false, string? boardDllPath = null);
    IWorkspaceSession OpenForUserFile(string userConfigPath);
    ConvertedConfig LoadCatalog(string? sourceRoot = null, string? baselinePath = null);
    IDisposable LockPublication(string workspaceDirectory);
    string FormatMissingProjectMessage(ProjectIdentity project, string issue);
}

public interface ILoadedHardware
{
    string ProfileName { get; }
    string Fingerprint { get; }
    IHardwareFacts Facts { get; }
    void Validate();
}

public sealed record HardwareLoadRequest(
    string BoardManifestPath,
    string SocManifestPath,
    string ConfigName,
    ProjectIdentity? Project = null,
    IReadOnlyList<string>? ExtraModuleManifestPaths = null);

public interface IHardwareLoader
{
    ILoadedHardware Load(HardwareLoadRequest request);
    ILoadedHardware? LoadFromWorkspace(IWorkspaceSession session);
}

public sealed record ConfigExportOptions(
    string HeaderPath,
    string? ResolvedConfigPath = null);

public interface IConfigExporter
{
    ISymbolFormat SymbolFormat { get; }
    IReadOnlySet<string> BaselineExcludedSymbols { get; }
    void Export(ConvertedConfig model, ConfigExportOptions options);
    LoadedBaseline ReadBaseline(string baselinePath);
}

public sealed record FirmwareGenerationRequest(
    IWorkspaceSession Workspace,
    ConvertedConfig Model,
    ILoadedHardware Hardware,
    string? DtbOutputDirectory = null);

public sealed record FirmwareGenerationResult(
    string OutputDirectory,
    string ModeLabel,
    IReadOnlyList<string> GeneratedFiles);

public interface IFirmwareGenerator
{
    FirmwareGenerationResult Generate(FirmwareGenerationRequest request);
    void Invalidate(IWorkspaceSession workspace);
    string ComputeInputsDigest(IWorkspaceSession workspace);
    string DecodeDtbToJson(byte[] dtbBytes);
    IDtbCompilePolicy? CreateDtbCompilePolicy() => null;
}

public sealed record ElfMetadataRequest(
    IWorkspaceSession Workspace,
    ConvertedConfig Model,
    ILoadedHardware? Hardware = null);

public interface IElfMetadataProvider
{
    IcsElfMetadata? BuildMetadata(ElfMetadataRequest request);
}

public interface ISourceOriginMapper : ISourceOriginResolver
{
    bool MatchesSource(string logicalSource, Func<string, string?> resolvePath);
    string? FindDefaultSourceRoot(string startDirectory);
    IReadOnlyDictionary<string, string> GetDirectoryMenuTitles();
    string? DirectoryMenuSource { get; }
}

public interface IHostAdapter
{
    HostMetadata Metadata { get; }
    IWorkspaceService Workspace { get; }
    IHardwareLoader Hardware { get; }
    IConfigExporter ConfigExporter { get; }
    IFirmwareGenerator FirmwareGenerator { get; }
    ISourceOriginMapper SourceOrigins { get; }
}
