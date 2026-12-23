using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using CSConfig.Hardware;
using CSConfig.Hosting;

namespace CSConfig.NativeLib;

public sealed class NativeLibHardwareLoader : IHardwareLoader
{
    public static NativeLibHardwareLoader Instance { get; } = new();

    public ILoadedHardware Load(HardwareLoadRequest request) =>
        throw new NotSupportedException("CSConfig.NativeLib does not compile board DeviceTree hardware descriptions.");

    public ILoadedHardware? LoadFromWorkspace(IWorkspaceSession session) => null;
}

public sealed class NativeLibFirmwareGenerator : IFirmwareGenerator
{
    public static NativeLibFirmwareGenerator Instance { get; } = new();

    public FirmwareGenerationResult Generate(FirmwareGenerationRequest request) =>
        throw new NotSupportedException("CSConfig.NativeLib does not generate DeviceTree firmware artifacts.");

    public void Invalidate(IWorkspaceSession workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        WorkspacePublication.TryDeleteFile(Path.Combine(workspace.WorkspaceDirectory, "csconfig.cmake"));
        WorkspacePublication.TryDeleteFile(Path.Combine(workspace.WorkspaceDirectory, "include", "nuttx", "config.h"));
    }

    public string ComputeInputsDigest(IWorkspaceSession workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        static void AppendInt32LE(IncrementalHash h, int value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(buf, value);
            h.AppendData(buf);
        }

        void AppendFile(string label, string? filePath)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(label + "\0"));
            if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
            {
                byte[] bytes = File.ReadAllBytes(filePath);
                AppendInt32LE(hash, bytes.Length);
                hash.AppendData(bytes);
            }
            else
            {
                AppendInt32LE(hash, -1);
            }
        }

        AppendFile("csconfig-workspace.json", Path.Combine(workspace.WorkspaceDirectory, NativeLibWorkspace.DescriptorName));
        AppendFile("user-config", workspace.UserConfigFile);
        AppendFile("ics_lib_config.h", workspace.HeaderFile);
        AppendFile(".config", workspace.ResolvedConfigFile ?? Path.Combine(workspace.WorkspaceDirectory, ".config"));
        AppendFile("csconfig.cmake", Path.Combine(workspace.WorkspaceDirectory, "csconfig.cmake"));
        AppendFile("nuttx/config.h", Path.Combine(workspace.WorkspaceDirectory, "include", "nuttx", "config.h"));

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public string DecodeDtbToJson(byte[] dtbBytes)
    {
        ArgumentNullException.ThrowIfNull(dtbBytes);
        return FdtDecoder.DecodeToJson(dtbBytes);
    }
}

public sealed class NativeLibSourceOriginMapper : ISourceOriginMapper
{
    public static NativeLibSourceOriginMapper Instance { get; } = new();

    private static readonly IReadOnlyDictionary<string, string> EmptyTitles =
        new Dictionary<string, string>(StringComparer.Ordinal);

    public string? DirectoryMenuSource => null;
    public string? OriginalSource(string logicalSource) => null;
    public int OriginalLine(string logicalSource, int generatedLine) => 0;
    public bool MatchesSource(string logicalSource, string sourceRoot) => false;
    public bool MatchesSource(string logicalSource, Func<string, string?> resolvePath) => false;
    public string? FindDefaultSourceRoot(string startDirectory) => null;
    public IReadOnlyDictionary<string, string> GetDirectoryMenuTitles() => EmptyTitles;
}
