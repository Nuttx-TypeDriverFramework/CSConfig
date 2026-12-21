using System.Text;

namespace CSConfig.Hardware;

[Flags]
public enum MemoryAccess
{
    None = 0,
    Read = 1 << 0,
    Write = 1 << 1,
    Execute = 1 << 2,
    ReadWrite = Read | Write,
    ReadExecute = Read | Execute,
    ReadWriteExecute = Read | Write | Execute
}

public readonly record struct DmaRegionBudget(uint MasterId, uint Bytes, uint AlignBytes, string Purpose);

public interface IDmaRegionConsumer
{
    IReadOnlyList<DmaRegionBudget> DmaRegionBudgets { get; }
}

public enum CachePolicy
{
    None = 0,
    WriteThrough = 1,
    WriteBack = 2
}

public sealed record MemoryWindow(
    string Name,
    ulong CpuBase,
    ulong DmaBase,
    ulong Size,
    ulong MasterMask,
    MemoryAccess Access,
    CachePolicy CachePolicy,
    uint CacheLineBytes = 0);

public interface IMemoryWindowContributor
{
    IEnumerable<MemoryWindow> MemoryWindows { get; }
}

public interface IExternalRamBandwidthProvider
{
    uint RamBusWidthBits { get; }
    ulong RamClockHz { get; }
}

public interface IChip
{
    string Name { get; }
    string Architecture { get; }
    string ArchConfigSymbol => DeriveArchConfigSymbol(Architecture);
    int AddressBits => 32;
    IReadOnlyList<string> SocCompileDefinitions => [];
    string? LinkerEntrySymbol => null;
    string? LinkerFlashEndSymbol => null;
    IReadOnlyDictionary<string, string> Identity { get; }
    IReadOnlyList<MemoryWindow> MemoryWindows { get; }
    IReadOnlyList<IProviderNode> Providers { get; }
    IReadOnlyList<DmaRegionBudget> PlatformDmaBudgets => [];
    void CompileBoardDevices(IPlatform platform, ValidationContext ctx) { }
    void CompileOverlayDevices(
        IPlatform basePlatform,
        IReadOnlyList<IDeviceNode> overlayDevices,
        ValidationContext ctx) { }
    void ValidateDerivedDevices(
        IPlatform mainPlatform,
        IReadOnlyList<IDeviceNode> derivedDevices,
        ValidationContext ctx) { }
    void ValidateOverlayDevices(
        IPlatform basePlatform,
        IReadOnlyList<IDeviceNode> overlayDevices,
        ValidationContext ctx) => ValidateDerivedDevices(basePlatform, overlayDevices, ctx);
    IReadOnlyList<CObjectDecl> BuildFirmwareObjects(IPlatform mainPlatform, IReadOnlyList<IDeviceNode> firmwareDevices)
    {
        if (mainPlatform.Clock.BuildFirmwareObject(firmwareDevices, mainPlatform.Firmware.AlsoSupport) is { } clkObj)
            return [clkObj];
        return [];
    }

    static string DeriveArchConfigSymbol(string architecture)
    {
        if (string.IsNullOrWhiteSpace(architecture))
            return "ARCH_UNKNOWN";
        var sb = new StringBuilder("ARCH_", architecture.Length + 5);
        foreach (char c in architecture.Trim())
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '_')
                sb.Append(char.ToUpperInvariant(c));
        }
        return sb.Length > 5 ? sb.ToString() : "ARCH_UNKNOWN";
    }
}

public interface IClockPlan
{
    ulong SystemClockHz { get; }
    CValue Config { get; }
    SourceRef? Source => null;
    CObjectDecl? BuildFirmwareObject(IReadOnlyList<IDeviceNode> firmwareDevices) => null;
    CObjectDecl? BuildFirmwareObject(
        IReadOnlyList<IDeviceNode> firmwareDevices,
        IReadOnlyList<DriverSupport>? alsoSupport) =>
        BuildFirmwareObject(firmwareDevices);
    void Validate(ValidationContext ctx, IChip chip);
}

public interface IPlatform
{
    string BoardName { get; }
    bool IsDerived { get; }
    bool IsCompiled => false;
    SourceRef? Source => null;
    IChip Chip { get; }
    IClockPlan Clock { get; }
    FirmwareDecl Firmware { get; }
    IReadOnlyList<IDeviceNode> Devices { get; }
    IReadOnlyList<IProviderNode> Providers { get; }
    IReadOnlyList<MemoryWindow> MemoryWindows { get; }
    Aliases Aliases { get; }
    Chosen Chosen { get; }
    IReadOnlyList<DriverRef> IncludedDrivers { get; }
    IReadOnlyList<FamilyRef> IncludedFamilies { get; }
    void Validate(ValidationContext ctx);
}

public static class ChipCacheGeometry
{
    public const uint MinDmaAlignBytes = 4u;

    public static uint ResolveDcacheLineBytes(IChip? chip) =>
        ResolveDcacheLineBytes(chip?.MemoryWindows);

    public static uint ResolveDcacheLineBytes(IReadOnlyList<MemoryWindow>? windows)
    {
        uint maxLine = 0u;
        if (windows is not null)
        {
            for (int i = 0; i < windows.Count; i++)
            {
                uint line = windows[i].CacheLineBytes;
                if (line > maxLine)
                    maxLine = line;
            }
        }
        return Math.Max(MinDmaAlignBytes, maxLine);
    }

    public static uint ResolveDcacheLineBytes(IChip? chip, IReadOnlyList<MemoryWindow>? extraWindows)
    {
        uint maxLine = 0u;
        if (chip?.MemoryWindows is { Count: > 0 } chipWins)
        {
            for (int i = 0; i < chipWins.Count; i++)
            {
                if (chipWins[i].CacheLineBytes > maxLine)
                    maxLine = chipWins[i].CacheLineBytes;
            }
        }
        if (extraWindows is { Count: > 0 })
        {
            for (int i = 0; i < extraWindows.Count; i++)
            {
                if (extraWindows[i].CacheLineBytes > maxLine)
                    maxLine = extraWindows[i].CacheLineBytes;
            }
        }
        return Math.Max(MinDmaAlignBytes, maxLine);
    }
}
