using System.Runtime.Loader;

namespace CSConfig.Hardware;

public abstract class OverlayDefinition
{
    public virtual string Name => GetType().Name;
    public abstract IEnumerable<IDeviceNode> GetDevices(BoardDefinition baseBoard);
    public virtual Aliases GetAliases(BoardDefinition baseBoard) => Aliases.Empty;
}

public sealed record SdkAssemblyArtifact(string FileName, string SourcePath);

public interface IDtbCompilePolicy
{
    AssemblyLoadContext HostLoadContext => AssemblyLoadContext.Default;
    IReadOnlyList<string> AdditionalReferencePaths => [];

    IDisposable? EnterValidationScope(IPlatform platform, bool isOverlay) => null;

    IPlatform? CreateBasePlatform(
        BoardDefinition baseBoard,
        string sourceFile,
        string? sourceRootDirectory,
        ValidationContext ctx,
        out IReadOnlyDictionary<IDeviceNode, IDeviceNode> originalToBoundMap)
    {
        var plat = BoardPlatform.TryCreate(
            baseBoard,
            isDerived: false,
            sourceFile,
            sourceRootDirectory,
            ctx);
        originalToBoundMap = plat?.OriginalToBoundMap
            ?? new Dictionary<IDeviceNode, IDeviceNode>(ReferenceEqualityComparer.Instance);
        return plat;
    }

    void ValidateBasePlatformInto(IPlatform basePlatform, ValidationContext ctx)
    {
        if (basePlatform is BoardPlatform bp)
            bp.ValidateInto(ctx);
        else
            basePlatform.Validate(ctx);
    }

    IReadOnlyList<IDeviceNode> CompileOverlayDevices(
        IPlatform basePlatform,
        IReadOnlyList<IDeviceNode> overlayDevices,
        Aliases overlayAliases,
        string overlayName,
        string sourceFile,
        string? sourceRootDirectory,
        ValidationContext ctx) =>
        overlayDevices;

    void ValidateOverlay(
        IPlatform basePlatform,
        BoardDefinition baseBoard,
        IReadOnlyList<IDeviceNode> overlayDevices,
        Aliases overlayAliases,
        string overlayName,
        string sourceFile,
        string? sourceRootDirectory,
        ValidationContext ctx) { }

    byte[]? ComputeEarlyBootFingerprint(
        BoardDefinition board,
        IPlatform platform,
        string sourceFile,
        string? sourceRootDirectory,
        ValidationContext ctx) =>
        null;
}

public sealed record DtbCompileRequest(
    string SourcePath,
    string OutputDtbPath,
    string? BaseBoardDllPath = null,
    string? SdkDirectory = null,
    IReadOnlyList<string>? ExtraReferenceDlls = null,
    string? EmitBoardDllPath = null,
    IDtbCompilePolicy? Policy = null);

public sealed record DtbCompileResult(
    string OutputDtbPath,
    byte[] DtbBytes,
    bool IsOverlay,
    string? EmittedBoardDllPath = null);
