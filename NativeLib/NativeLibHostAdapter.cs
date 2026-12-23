using CSConfig.Hosting;

[assembly: HostAdapter(typeof(CSConfig.NativeLib.NativeLibHostAdapter))]

namespace CSConfig.NativeLib;

public sealed class NativeLibHostAdapter : IHostAdapter
{
    public HostMetadata Metadata { get; } = new(
        Id: "nativelib",
        DisplayName: "ICS C Static Library",
        CliDescription: "CSConfig host adapter for general-purpose embedded C static libraries.",
        BannerTitle: "CSConfig / C Static Library",
        DefaultUserConfigFileName: "default.csconfig",
        DefaultHeaderFileName: "ics_lib_config.h",
        DefaultResolvedConfigName: ".config",
        SourceRootDialogTitle: "Select C Static Library Project Directory",
        RestoreInstructions: "Reconfigure the C static library project to regenerate the CSConfig workspace.",
        BaselineDialogTitle: "Select Baseline .csconfig File",
        BaselineDialogFilter: "CSConfig Files (*.csconfig)|*.csconfig|All Files|*.*",
        HeaderDialogFilter: "C Header Files|*.h");

    public IWorkspaceService Workspace => NativeLibWorkspaceService.Instance;
    public IHardwareLoader Hardware => NativeLibHardwareLoader.Instance;
    public IConfigExporter ConfigExporter => NativeLibConfigExporter.Instance;
    public IFirmwareGenerator FirmwareGenerator => NativeLibFirmwareGenerator.Instance;
    public ISourceOriginMapper SourceOrigins => NativeLibSourceOriginMapper.Instance;
}
