using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace CSConfig.Hardware;

internal static class Crc32Ieee
{
    private const uint Polynomial = 0xEDB88320u;
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1u) != 0 ? (crc >> 1) ^ Polynomial : (crc >> 1);
            table[i] = crc;
        }
        return table;
    }

    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        uint c = crc;
        foreach (byte b in data)
            c = (c >> 8) ^ Table[(c ^ b) & 0xFFu];
        return c;
    }

    public static uint ComputeWithZeroedSlot(ReadOnlySpan<byte> image, int slotOffset)
    {
        ReadOnlySpan<byte> zeros = [0, 0, 0, 0];
        uint crc = 0xFFFFFFFFu;
        crc = Update(crc, image[..slotOffset]);
        crc = Update(crc, zeros);
        crc = Update(crc, image[(slotOffset + 4)..]);
        return crc ^ 0xFFFFFFFFu;
    }
}

public static class PlatformDtbWriter
{
    public const uint FdtMagic = 0xd00dfeed;
    public const uint FormatVersion = 2u;
    public const int FingerprintSize = 32;

    private const uint FdtBeginNode = 1u;
    private const uint FdtEndNode = 2u;
    private const uint FdtProp = 3u;
    private const uint FdtNop = 4u;
    private const uint FdtEnd = 9u;

    public static byte[] Write(
        IPlatform platform,
        ReadOnlySpan<byte> firmwareFingerprint = default,
        ReadOnlySpan<byte> clockHash = default)
    {
        ArgumentNullException.ThrowIfNull(platform);
        if (!firmwareFingerprint.IsEmpty && firmwareFingerprint.Length != FingerprintSize)
            throw new ArgumentException($"Firmware fingerprint must be exactly {FingerprintSize} bytes.", nameof(firmwareFingerprint));
        if (!clockHash.IsEmpty && clockHash.Length != ClockHash.HashSize)
            throw new ArgumentException($"Clock hash must be exactly {ClockHash.HashSize} bytes.", nameof(clockHash));

        string boardLabel = string.IsNullOrWhiteSpace(platform.BoardName) ? "<unnamed>" : platform.BoardName;
        SourceRef boardSrc = platform.Source ?? new SourceRef(boardLabel, "BoardDefinition");
        ValidateRootMetadata(platform, boardSrc);
        if (platform.Providers is null)
            throw new InvalidDataException($"{boardSrc.File}:{nameof(IPlatform.Providers)} OSCFG_TOPOLOGY: Platform Providers must not be null.");
        if (platform.Devices is null)
            throw new InvalidDataException($"{boardSrc.File}:{nameof(IPlatform.Devices)} OSCFG_TOPOLOGY: Platform Devices must not be null.");
        if (platform.Aliases is null)
            throw new InvalidDataException($"{boardSrc.File}:{nameof(IPlatform.Aliases)} OSCFG_TOPOLOGY: Platform Aliases must not be null.");
        if (platform.Chosen is null)
            throw new InvalidDataException($"{boardSrc.File}:{nameof(IPlatform.Chosen)} OSCFG_TOPOLOGY: Platform Chosen must not be null.");
        if (platform.MemoryWindows is null)
            throw new InvalidDataException($"{boardSrc.File}:{nameof(IPlatform.MemoryWindows)} OSCFG_DMA_DOMAIN: Platform MemoryWindows must not be null.");
        if (platform.Chip.MemoryWindows is null)
            throw new InvalidDataException($"{boardSrc.File}:{nameof(IChip.MemoryWindows)} OSCFG_DMA_DOMAIN: Chip MemoryWindows must not be null.");

        var onChipWindowNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in platform.Chip.MemoryWindows)
        {
            if (w is null)
                throw new InvalidDataException($"{boardSrc.File}:{nameof(IChip.MemoryWindows)} OSCFG_DMA_DOMAIN: Chip MemoryWindows must not contain null entries.");
            if (CValueValidation.TryNormalizeOptionalSingleLineStrictUtf8(w.Name, out string? onChipName, out _) && onChipName is not null)
                onChipWindowNames.Add(onChipName);
        }

        if (!platform.IsCompiled)
        {
            var compileCtx = new ValidationContext();
            platform.Chip.CompileBoardDevices(platform, compileCtx);
            compileCtx.ThrowIfErrors();
        }

        ReadOnlySpan<byte> effectiveClockHash = clockHash.IsEmpty
            ? ClockHash.Compute(platform)
            : clockHash;

        SourceRef aliasSrc = new(boardSrc.File, nameof(BoardDefinition.Aliases));
        SourceRef chosenSrc = platform.Chosen.Source ?? new SourceRef(boardSrc.File, nameof(BoardDefinition.Chosen));

        IReadOnlyList<IProviderNode> sortedProviders = SortAndValidateProviders(platform.Providers, boardSrc);
        IReadOnlyList<IDeviceNode> sortedDevices = SortAndValidateDevices(platform.Devices, platform.BoardName, boardSrc);

        var devicesByName = new Dictionary<string, IDeviceNode>(StringComparer.Ordinal);
        foreach (var d in sortedDevices)
            devicesByName.Add(d.Name, d);

        List<AliasEntry> validatedAliases = ValidateAndSortAliases(
            platform.Aliases,
            devicesByName,
            platform.BoardName,
            aliasSrc);

        IDeviceNode? consoleDevice = null;
        if (!string.IsNullOrWhiteSpace(platform.Chosen.Console))
        {
            if (!devicesByName.TryGetValue(platform.Chosen.Console, out consoleDevice))
                throw new InvalidDataException($"{chosenSrc.File}:{chosenSrc.Member} OSCFG_TOPOLOGY: Chosen console device '{platform.Chosen.Console}' was not found on board '{platform.BoardName}'.");
        }

        var providerPhandles = new Dictionary<IProviderNode, uint>(ReferenceEqualityComparer.Instance);
        uint nextPhandle = 1u;
        foreach (var provider in sortedProviders)
            providerPhandles.Add(provider, nextPhandle++);

        var devicePhandles = new Dictionary<IDeviceNode, uint>(ReferenceEqualityComparer.Instance);
        foreach (var device in sortedDevices)
            devicePhandles.Add(device, nextPhandle++);

        var dtb = new DtbWriter();
        dtb.BeginNode("");
        dtb.PropertyU32("format-version", FormatVersion);
        dtb.PropertyU32("crc32", 0u);
        if (!firmwareFingerprint.IsEmpty)
            dtb.Property("firmware-fingerprint", firmwareFingerprint);
        dtb.Property("clock-hash", effectiveClockHash);
        dtb.PropertyString("compatible", $"{platform.Chip.Architecture},{platform.Chip.Name}");
        dtb.PropertyString("board", platform.BoardName);
        dtb.PropertyString("part", platform.Chip.Name);
        dtb.PropertyString("architecture", platform.Chip.Architecture);
        dtb.PropertyU32("is-derived", platform.IsDerived ? 1u : 0u);

        var memoryWindowMap = BuildValidatedMemoryWindowMap(
            platform.MemoryWindows,
            platform.Chip.AddressBits,
            boardSrc,
            out IReadOnlyList<MemoryWindow> validatedWindows);

        if (validatedWindows.Count > 0)
        {
            var sortedWindows = validatedWindows
                .OrderBy(w => w.CpuBase)
                .ThenBy(w => w.DmaBase)
                .ThenBy(w => w.Size)
                .ThenBy(w => w.Name, StringComparer.Ordinal)
                .ToArray();
            dtb.BeginNode("memory-windows");
            dtb.PropertyU32("count", checked((uint)sortedWindows.Length));
            for (int i = 0; i < sortedWindows.Length; i++)
            {
                var w = sortedWindows[i];
                dtb.BeginNode("item-" + i.ToString(CultureInfo.InvariantCulture));
                dtb.PropertyString("name", w.Name);
                dtb.PropertyU64("cpu-base", w.CpuBase);
                dtb.PropertyU64("dma-base", w.DmaBase);
                dtb.PropertyU64("size", w.Size);
                dtb.PropertyU64("master-mask", w.MasterMask);
                dtb.PropertyU32("access", (uint)w.Access);
                dtb.PropertyU32("cache-policy", (uint)w.CachePolicy);
                dtb.PropertyU32("cache-line-bytes", w.CacheLineBytes);
                dtb.EndNode();
            }
            dtb.EndNode();
        }

        dtb.BeginNode("chosen");
        if (consoleDevice != null)
        {
            dtb.PropertyString("console", consoleDevice.Name);
            dtb.PropertyU32("console-phandle", devicePhandles[consoleDevice]);
        }
        dtb.EndNode();

        dtb.BeginNode("aliases");
        foreach (var entry in validatedAliases)
            dtb.PropertyString(entry.Name, entry.Target);
        dtb.EndNode();

        EmitProvidersNode(dtb, sortedProviders, providerPhandles, boardSrc);
        EmitDevicesNode(dtb, sortedDevices, devicePhandles, providerPhandles, memoryWindowMap, onChipWindowNames, boardSrc);

        dtb.EndNode();

        byte[] fdtBytes = dtb.Finish();
        StampRootCrc32(fdtBytes);
        return fdtBytes;
    }

    public static byte[] WriteOverlay(
        IPlatform basePlatform,
        IReadOnlyList<IDeviceNode> overlayDevices,
        Aliases overlayAliases,
        ReadOnlySpan<byte> clockHash = default)
    {
        ArgumentNullException.ThrowIfNull(overlayAliases);
        return WriteOverlayCore(basePlatform, overlayDevices, overlayAliases, prevalidatedAliases: null, clockHash);
    }

    internal static byte[] WriteOverlayValidated(
        IPlatform basePlatform,
        IReadOnlyList<IDeviceNode> overlayDevices,
        IReadOnlyList<AliasEntry> validatedAliases,
        ReadOnlySpan<byte> clockHash = default)
    {
        ArgumentNullException.ThrowIfNull(validatedAliases);
        return WriteOverlayCore(basePlatform, overlayDevices, overlayAliases: null, prevalidatedAliases: validatedAliases, clockHash);
    }

    private static byte[] WriteOverlayCore(
        IPlatform basePlatform,
        IReadOnlyList<IDeviceNode> overlayDevices,
        Aliases? overlayAliases,
        IReadOnlyList<AliasEntry>? prevalidatedAliases,
        ReadOnlySpan<byte> clockHash)
    {
        ArgumentNullException.ThrowIfNull(basePlatform);
        ArgumentNullException.ThrowIfNull(overlayDevices);
        if (!clockHash.IsEmpty && clockHash.Length != ClockHash.HashSize)
            throw new ArgumentException($"Clock hash must be exactly {ClockHash.HashSize} bytes.", nameof(clockHash));

        string boardLabel = string.IsNullOrWhiteSpace(basePlatform.BoardName) ? "<unnamed>" : basePlatform.BoardName;
        SourceRef boardSrc = basePlatform.Source ?? new SourceRef(boardLabel, nameof(OverlayDefinition));
        ValidateRootMetadata(basePlatform, boardSrc);
        if (basePlatform.Providers is null)
            throw new InvalidDataException($"{boardSrc.File}:{nameof(IPlatform.Providers)} OSCFG_TOPOLOGY: Base platform Providers must not be null.");
        if (basePlatform.Devices is null)
            throw new InvalidDataException($"{boardSrc.File}:{nameof(IPlatform.Devices)} OSCFG_TOPOLOGY: Base platform Devices must not be null.");
        if (basePlatform.MemoryWindows is null)
            throw new InvalidDataException($"{boardSrc.File}:{nameof(IPlatform.MemoryWindows)} OSCFG_DMA_DOMAIN: Base platform MemoryWindows must not be null.");
        var memoryWindowMap = BuildValidatedMemoryWindowMap(
            basePlatform.MemoryWindows,
            basePlatform.Chip.AddressBits,
            boardSrc,
            out _);
        SourceRef aliasSrc = new(boardSrc.File, nameof(BoardDefinition.Aliases));

        if (overlayDevices.Count == 0)
            throw new InvalidDataException($"{boardSrc.File}:Devices OSCFG_TOPOLOGY: Overlay must declare at least one device.");

        ReadOnlySpan<byte> effectiveClockHash = clockHash.IsEmpty
            ? ClockHash.Compute(basePlatform)
            : clockHash;

        var baseDeviceSet = new HashSet<IDeviceNode>(ReferenceEqualityComparer.Instance);
        var baseNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in basePlatform.Devices)
        {
            if (d is null)
                throw new InvalidDataException($"{boardSrc.File}:Devices OSCFG_TOPOLOGY: Base platform devices must not contain null entries.");
            baseDeviceSet.Add(d);
            if (!string.IsNullOrEmpty(d.Name))
                baseNames.Add(d.Name);
        }
        var baseProvidersBySymbol = new Dictionary<string, IProviderNode>(StringComparer.Ordinal);
        foreach (var p in SortAndValidateProviders(basePlatform.Providers, boardSrc))
            baseProvidersBySymbol.Add(p.Symbol, p);

        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var overlaySet = new HashSet<IDeviceNode>(ReferenceEqualityComparer.Instance);
        foreach (var d in overlayDevices)
        {
            if (d is null)
                throw new InvalidDataException($"{boardSrc.File}:Devices OSCFG_TOPOLOGY: Overlay devices must not contain null entries.");
            SourceRef devSrc = d.Source ?? boardSrc;
            ValidateDeviceIdentity(d, devSrc, "Overlay device", requireOverlayLevel: true);
            if (baseNames.Contains(d.Name))
                throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Overlay device name '{d.Name}' collides with base board device.");
            if (!seenNames.Add(d.Name))
                throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Duplicate overlay device name '{d.Name}'.");
            if (!overlaySet.Add(d))
                throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Duplicate overlay device node reference '{d.Name}'.");
            if (d is IMemoryWindowContributor)
                throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Overlay device '{d.Name}' implements IMemoryWindowContributor, which is forbidden in runtime overlays.");
        }

        var referencedBaseSet = new HashSet<IDeviceNode>(ReferenceEqualityComparer.Instance);
        var referencedProvidersBySymbol = new Dictionary<string, IProviderNode>(StringComparer.Ordinal);

        foreach (var d in overlayDevices)
        {
            SourceRef devSrc = d.Source ?? boardSrc;
            if (d.Parent is { } parent)
            {
                if (ReferenceEquals(parent, d))
                    throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Overlay device '{d.Name}' cannot be its own parent.");
                if (baseDeviceSet.Contains(parent))
                {
                    if (referencedBaseSet.Add(parent))
                        ValidateDeviceIdentity(parent, parent.Source ?? boardSrc, "Referenced base device");
                }
                else if (!overlaySet.Contains(parent))
                {
                    throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Overlay device '{d.Name}' references unknown parent '{parent.Name}'.");
                }
                if ((int)d.Level < (int)parent.Level)
                    throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Overlay device '{d.Name}' InitLevel '{d.Level}' cannot precede parent '{parent.Name}' InitLevel '{parent.Level}'.");
            }

            foreach (var refDev in CollectReferencedDevices(d))
            {
                if (ReferenceEquals(refDev, d))
                    throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Overlay device '{d.Name}' cannot reference itself via CRefNode.");
                if (baseDeviceSet.Contains(refDev))
                {
                    if (referencedBaseSet.Add(refDev))
                        ValidateDeviceIdentity(refDev, refDev.Source ?? boardSrc, "Referenced base device");
                }
                else if (!overlaySet.Contains(refDev))
                {
                    throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Overlay device '{d.Name}' CRefNode references unknown device '{refDev.Name}'.");
                }
                if ((int)d.Level < (int)refDev.Level)
                    throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Overlay device '{d.Name}' InitLevel '{d.Level}' cannot precede referenced device '{refDev.Name}' InitLevel '{refDev.Level}'.");
            }

            foreach (var prov in CollectReferencedProviders(d))
            {
                if (string.IsNullOrEmpty(prov.Symbol) ||
                    !baseProvidersBySymbol.TryGetValue(prov.Symbol, out var registered) ||
                    !ReferenceEquals(registered, prov))
                {
                    throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Overlay device '{d.Name}' references unknown provider '{prov.Symbol ?? "<null>"}'.");
                }
                referencedProvidersBySymbol.TryAdd(prov.Symbol, prov);
            }
        }

        IReadOnlyList<IDeviceNode> sortedOverlayDevices = OrderDevices(overlayDevices, out IReadOnlyList<IDeviceNode> cycleDevices);
        if (cycleDevices.Count > 0)
        {
            var cycleSrc = cycleDevices[0].Source ?? boardSrc;
            var cycleNames = cycleDevices.Select(d => d.Name).OrderBy(n => n, StringComparer.Ordinal);
            throw new InvalidDataException(
                $"{cycleSrc.File}:{cycleSrc.Member} OSCFG_TOPOLOGY: Cyclic overlay device dependency detected involving: {string.Join(", ", cycleNames)}.");
        }

        IReadOnlyList<AliasEntry> validatedAliases;
        if (prevalidatedAliases is not null)
        {
            validatedAliases = prevalidatedAliases;
        }
        else
        {
            var overlayDevicesByName = new Dictionary<string, IDeviceNode>(StringComparer.Ordinal);
            foreach (var d in sortedOverlayDevices)
                overlayDevicesByName.Add(d.Name, d);

            var aliasCtx = new ValidationContext();
            validatedAliases = ValidateAndSortOverlayAliases(
                basePlatform,
                overlayAliases!,
                overlayDevicesByName,
                basePlatform.BoardName,
                aliasSrc,
                sourceDir: null,
                aliasCtx);
            HardwareDiagnostics.ThrowNormalizedIfErrors(aliasCtx, sourceRootDirectory: null);
        }

        IProviderNode[] sortedProviders = referencedProvidersBySymbol.Values
            .OrderBy(p => p.Symbol, StringComparer.Ordinal)
            .ToArray();
        IDeviceNode[] sortedBaseDevices = referencedBaseSet
            .OrderBy(d => d.Name, StringComparer.Ordinal)
            .ToArray();

        var providerPhandles = new Dictionary<IProviderNode, uint>(ReferenceEqualityComparer.Instance);
        uint nextPhandle = 1u;
        foreach (var provider in sortedProviders)
            providerPhandles.Add(provider, nextPhandle++);

        var devicePhandles = new Dictionary<IDeviceNode, uint>(ReferenceEqualityComparer.Instance);
        foreach (var baseDev in sortedBaseDevices)
            devicePhandles.Add(baseDev, nextPhandle++);
        foreach (var ovDev in sortedOverlayDevices)
            devicePhandles.Add(ovDev, nextPhandle++);

        var dtb = new DtbWriter();
        dtb.BeginNode("");
        dtb.PropertyU32("format-version", FormatVersion);
        dtb.PropertyU32("crc32", 0u);
        dtb.PropertyU32("is-overlay", 1u);
        dtb.Property("clock-hash", effectiveClockHash);
        dtb.PropertyString("compatible", $"{basePlatform.Chip.Architecture},{basePlatform.Chip.Name}");
        dtb.PropertyString("board", basePlatform.BoardName);
        dtb.PropertyString("part", basePlatform.Chip.Name);
        dtb.PropertyString("architecture", basePlatform.Chip.Architecture);

        EmitProvidersNode(dtb, sortedProviders, providerPhandles, boardSrc);

        if (sortedBaseDevices.Length > 0)
        {
            dtb.BeginNode("base-devices");
            dtb.PropertyU32("count", checked((uint)sortedBaseDevices.Length));
            foreach (var baseDev in sortedBaseDevices)
            {
                dtb.BeginNode(baseDev.Name);
                dtb.PropertyU32("phandle", devicePhandles[baseDev]);
                dtb.PropertyString("family", baseDev.Family.Name);
                dtb.PropertyString("compatible", baseDev.Driver.Compatible);
                dtb.EndNode();
            }
            dtb.EndNode();
        }

        EmitDevicesNode(dtb, sortedOverlayDevices, devicePhandles, providerPhandles, memoryWindowMap, onChipWindowNames: null, boardSrc);

        if (validatedAliases.Count > 0)
        {
            dtb.BeginNode("aliases");
            foreach (var entry in validatedAliases)
                dtb.PropertyString(entry.Name, entry.Target);
            dtb.EndNode();
        }

        dtb.EndNode();

        byte[] fdtBytes = dtb.Finish();
        StampRootCrc32(fdtBytes);
        return fdtBytes;
    }

    private static void ValidateRootMetadata(IPlatform platform, SourceRef boardSrc)
    {
        if (!CValueValidation.TryValidateSingleLineStrictUtf8(platform.BoardName, out _) || string.IsNullOrWhiteSpace(platform.BoardName))
            throw new InvalidDataException($"{boardSrc.File}:Name OSCFG_TOPOLOGY: Board name must be a non-empty valid UTF-8 string without control characters.");
        if (platform.Chip is null)
            throw new InvalidDataException($"{boardSrc.File}:Chip OSCFG_TOPOLOGY: Platform Chip must not be null.");
        if (!CValueValidation.TryValidateSingleLineStrictUtf8(platform.Chip.Name, out _) || string.IsNullOrWhiteSpace(platform.Chip.Name))
            throw new InvalidDataException($"{boardSrc.File}:Chip OSCFG_TOPOLOGY: Chip.Name must be a non-empty valid UTF-8 string without control characters.");
        if (!CValueValidation.TryValidateSingleLineStrictUtf8(platform.Chip.Architecture, out _) || string.IsNullOrWhiteSpace(platform.Chip.Architecture))
            throw new InvalidDataException($"{boardSrc.File}:Chip OSCFG_TOPOLOGY: Chip.Architecture must be a non-empty valid UTF-8 string without control characters.");
        if (platform.Chip.AddressBits is not (32 or 64))
            throw new InvalidDataException($"{boardSrc.File}:Chip OSCFG_TOPOLOGY: Chip.AddressBits must be 32 or 64, got {platform.Chip.AddressBits}.");
        if (platform.Clock is null)
            throw new InvalidDataException($"{boardSrc.File}:Clock OSCFG_TOPOLOGY: Platform Clock must not be null.");
    }

    private static void ValidateDeviceIdentity(
        IDeviceNode device,
        SourceRef devSrc,
        string labelPrefix,
        bool requireOverlayLevel = false)
    {
        if (!CValueValidation.IsValidIdentifier(device.Name))
            throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: {labelPrefix} name '{device.Name}' must be a valid C identifier.");
        if (device.Family is null ||
            !CValueValidation.TryValidateSingleLineStrictUtf8(device.Family.Name, out _) ||
            string.IsNullOrWhiteSpace(device.Family.Name))
        {
            throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: {labelPrefix} '{device.Name}' must declare a non-empty valid Family.");
        }
        if (device.Driver is null)
            throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: {labelPrefix} '{device.Name}' must declare a non-null Driver.");
        if (!CValueValidation.TryValidateSingleLineStrictUtf8(device.Driver.Compatible, out _) ||
            string.IsNullOrWhiteSpace(device.Driver.Compatible))
        {
            throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: {labelPrefix} '{device.Name}' Driver.Compatible must be a non-empty valid string.");
        }
        if (!CValueValidation.TryValidateSingleLineStrictUtf8(device.Driver.Symbol, out _) ||
            string.IsNullOrWhiteSpace(device.Driver.Symbol))
        {
            throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: {labelPrefix} '{device.Name}' Driver.Symbol must be a non-empty valid string.");
        }
        if (device.Driver.Family != device.Family)
        {
            throw new InvalidDataException(
                $"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: {labelPrefix} '{device.Name}' driver '{device.Driver.Symbol}' belongs to family '{device.Driver.Family?.Name ?? "<null>"}', expected '{device.Family.Name}'.");
        }
        if (!Enum.IsDefined(device.Level))
        {
            throw new InvalidDataException(
                $"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: {labelPrefix} '{device.Name}' declares undefined InitLevel value '{(int)device.Level}'.");
        }
        if (requireOverlayLevel && device.Level < InitLevel.SocInfra)
        {
            throw new InvalidDataException(
                $"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: {labelPrefix} '{device.Name}' InitLevel '{device.Level}' must be >= InitLevel.SocInfra (20).");
        }
    }

    internal static List<AliasEntry> ValidateAndSortOverlayAliases(
        IPlatform basePlatform,
        Aliases overlayAliases,
        IReadOnlyDictionary<string, IDeviceNode> overlayByName,
        string overlayName,
        SourceRef aliasesSrc,
        string? sourceDir,
        ValidationContext ctx)
    {
        var boundBaseAliases = new HashSet<string>(StringComparer.Ordinal);
        if (basePlatform.Aliases is not null)
        {
            foreach (var entry in basePlatform.Aliases)
            {
                if (entry is not null && !string.IsNullOrWhiteSpace(entry.Name))
                    boundBaseAliases.Add(entry.Name);
            }
        }

        var unboundOptionalBaseAliases = new Dictionary<string, FamilyRef>(StringComparer.Ordinal);
        if (basePlatform.Firmware?.OptionalAliases is { } optionalAliases)
        {
            foreach (var opt in optionalAliases)
            {
                if (!string.IsNullOrWhiteSpace(opt.Alias) && !boundBaseAliases.Contains(opt.Alias))
                    unboundOptionalBaseAliases.TryAdd(opt.Alias, opt.Family);
            }
        }

        var baseDeviceNames = new HashSet<string>(StringComparer.Ordinal);
        if (basePlatform.Devices is not null)
        {
            foreach (var baseDev in basePlatform.Devices)
            {
                if (baseDev is not null && !string.IsNullOrWhiteSpace(baseDev.Name))
                    baseDeviceNames.Add(baseDev.Name);
            }
        }

        var seenRawAliases = new HashSet<string>(StringComparer.Ordinal);
        var selfBoundOptionalAliases = new HashSet<string>(StringComparer.Ordinal);
        var validatedAliases = new List<AliasEntry>(overlayAliases.Count);
        foreach (var entry in overlayAliases)
        {
            if (entry is null)
            {
                ctx.Error(aliasesSrc, "OSCFG_TOPOLOGY", $"Overlay '{overlayName}' alias entry must not be null.");
                continue;
            }

            SourceRef entrySrc = entry.Source is { File.Length: > 0 }
                ? entry.Source.Normalize(sourceDir)
                : aliasesSrc;

            if (entry.Optionality != AliasOptionality.Unspecified)
            {
                ctx.Error(entrySrc, "OSCFG_TOPOLOGY",
                    $"Overlay alias '{entry.Name}' must use Alias.Bind or Alias.BindSelf; Alias.Required and Alias.Optional are forbidden in runtime overlays.");
            }

            if (string.IsNullOrWhiteSpace(entry.Name))
            {
                ctx.Error(entrySrc, "OSCFG_TOPOLOGY", "Overlay alias name must not be empty.");
                continue;
            }

            if (!seenRawAliases.Add(entry.Name))
            {
                ctx.Error(entrySrc, "OSCFG_TOPOLOGY", $"Duplicate overlay alias '{entry.Name}' in overlay '{overlayName}'.");
                continue;
            }

            if (!HardwareDiagnostics.IsValidAliasName(entry.Name))
            {
                ctx.Error(entrySrc, "OSCFG_TOPOLOGY",
                    $"Overlay alias name '{entry.Name}' must be non-empty printable ASCII without whitespace or '/'.");
            }

            if (boundBaseAliases.Contains(entry.Name))
            {
                ctx.Error(entrySrc, "OSCFG_TOPOLOGY",
                    $"Overlay alias '{entry.Name}' collides with already-bound base board alias on '{basePlatform.BoardName}'.");
            }
            else if (baseDeviceNames.Contains(entry.Name))
            {
                ctx.Error(entrySrc, "OSCFG_CONFLICT",
                    $"Overlay alias '{entry.Name}' collides with existing base device name on '{basePlatform.BoardName}'.");
            }
            else if (!unboundOptionalBaseAliases.ContainsKey(entry.Name) &&
                     overlayByName.TryGetValue(entry.Name, out var namedOverlayDev) &&
                     !string.Equals(entry.Name, entry.Target, StringComparison.Ordinal))
            {
                ctx.Error(entrySrc, "OSCFG_CONFLICT",
                    $"Overlay alias '{entry.Name}' collides with another overlay device name '{namedOverlayDev.Name}' in overlay '{overlayName}'.");
            }

            if (unboundOptionalBaseAliases.ContainsKey(entry.Name) &&
                string.Equals(entry.Name, entry.Target, StringComparison.Ordinal))
            {
                selfBoundOptionalAliases.Add(entry.Name);
            }

            if (string.IsNullOrWhiteSpace(entry.Target) || !overlayByName.TryGetValue(entry.Target, out var targetDev))
            {
                ctx.Error(entrySrc, "OSCFG_TOPOLOGY",
                    $"Overlay alias '{entry.Name}' must target a device declared in overlay '{overlayName}' (target '{entry.Target}' not found in overlay devices).");
            }
            else if (!targetDev.SupportsAlias)
            {
                ctx.Error(entrySrc, "OSCFG_ALIAS",
                    $"Overlay alias '{entry.Name}' cannot bind to device '{entry.Target}' with family '{targetDev.Family?.Name ?? "<null>"}' (SupportsAlias=false).");
            }
            else if (unboundOptionalBaseAliases.TryGetValue(entry.Name, out var expectedFamily) &&
                     expectedFamily is not null &&
                     targetDev.Family != expectedFamily)
            {
                ctx.Error(entrySrc, "OSCFG_CONFIG_MISSING",
                    $"Overlay '{overlayName}' optional alias '{entry.Name}' maps to '{entry.Target}' ({targetDev.Family?.Name ?? "<null>"}), expected family '{expectedFamily.Name}'.");
            }

            validatedAliases.Add(entry);
        }

        foreach (var (ovDevName, ovDev) in overlayByName)
        {
            SourceRef ovDevSrc = (ovDev.Source ?? aliasesSrc).Normalize(sourceDir);
            if (boundBaseAliases.Contains(ovDevName))
            {
                ctx.Error(ovDevSrc, "OSCFG_CONFLICT",
                    $"Overlay device '{ovDevName}' collides with already-bound base board alias on '{basePlatform.BoardName}'.");
            }
            else if (unboundOptionalBaseAliases.ContainsKey(ovDevName) &&
                     !selfBoundOptionalAliases.Contains(ovDevName))
            {
                ctx.Error(ovDevSrc, "OSCFG_CONFLICT",
                    $"Overlay device '{ovDevName}' collides with unbound optional base alias on '{basePlatform.BoardName}'; bind it via Alias.BindSelf(\"{ovDevName}\") or use a distinct device name.");
            }
        }

        validatedAliases.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        return validatedAliases;
    }

    private static List<AliasEntry> ValidateAndSortAliases(
        Aliases aliases,
        Dictionary<string, IDeviceNode> devicesByName,
        string boardName,
        SourceRef aliasSrc)
    {
        var seenRawAliases = new HashSet<string>(StringComparer.Ordinal);
        var validatedAliases = new List<AliasEntry>(aliases.Count);
        foreach (var entry in aliases)
        {
            if (entry is null)
            {
                throw new InvalidDataException(
                    $"{aliasSrc.File}:{aliasSrc.Member} OSCFG_TOPOLOGY: Alias entry on board '{boardName}' must not be null.");
            }

            string alias = entry.Name;
            string target = entry.Target;

            if (!HardwareDiagnostics.IsValidAliasName(alias))
            {
                throw new InvalidDataException(
                    $"{aliasSrc.File}:{aliasSrc.Member} OSCFG_TOPOLOGY: Alias name '{alias}' on board '{boardName}' must be non-empty printable ASCII without whitespace or '/'.");
            }

            if (!seenRawAliases.Add(alias))
            {
                throw new InvalidDataException(
                    $"{aliasSrc.File}:{aliasSrc.Member} OSCFG_TOPOLOGY: Duplicate alias '{alias}' on board '{boardName}'.");
            }

            if (!Enum.IsDefined(entry.Optionality))
            {
                throw new InvalidDataException(
                    $"{aliasSrc.File}:{aliasSrc.Member} OSCFG_TOPOLOGY: Alias '{alias}' on board '{boardName}' has undefined AliasOptionality '{(int)entry.Optionality}'.");
            }

            if (string.IsNullOrWhiteSpace(target))
                throw new InvalidDataException($"{aliasSrc.File}:{aliasSrc.Member} OSCFG_TOPOLOGY: Alias '{alias}' on board '{boardName}' must target a non-empty device name.");

            if (!devicesByName.TryGetValue(target, out var targetDev))
                throw new InvalidDataException($"{aliasSrc.File}:{aliasSrc.Member} OSCFG_TOPOLOGY: Alias '{alias}' points to missing device '{target}' on board '{boardName}'.");

            if (!targetDev.SupportsAlias)
            {
                throw new InvalidDataException(
                    $"{aliasSrc.File}:{aliasSrc.Member} OSCFG_ALIAS: Alias '{alias}' cannot bind to device '{target}' with family '{targetDev.Family.Name}' (SupportsAlias=false).");
            }

            validatedAliases.Add(entry);
        }

        validatedAliases.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        return validatedAliases;
    }

    private static void EmitProvidersNode(
        DtbWriter dtb,
        IReadOnlyList<IProviderNode> sortedProviders,
        Dictionary<IProviderNode, uint> providerPhandles,
        SourceRef boardSrc)
    {
        dtb.BeginNode("providers");
        dtb.PropertyU32("count", checked((uint)sortedProviders.Count));
        foreach (var provider in sortedProviders)
        {
            dtb.BeginNode(provider.Symbol);
            dtb.PropertyU32("phandle", providerPhandles[provider]);
            dtb.PropertyString("symbol", provider.Symbol);
            dtb.PropertyString("resource-kind", FormatResourceKind(provider.Kind, boardSrc));
            dtb.PropertyU32("kind", (uint)provider.Kind);
            dtb.EndNode();
        }
        dtb.EndNode();
    }

    private static Dictionary<string, MemoryWindow> BuildValidatedMemoryWindowMap(
        IReadOnlyList<MemoryWindow> windows,
        int addressBits,
        SourceRef boardSrc,
        out IReadOnlyList<MemoryWindow> validatedWindows)
    {
        var map = new Dictionary<string, MemoryWindow>(StringComparer.OrdinalIgnoreCase);
        if (windows.Count == 0)
        {
            validatedWindows = [];
            return map;
        }

        var winErrors = new List<string>();
        validatedWindows = BoardPlatform.ValidateMemoryWindows(
            windows,
            addressBits,
            "Memory window",
            winErrors);
        if (winErrors.Count > 0)
        {
            throw new InvalidDataException(
                $"{boardSrc.File}:{nameof(IPlatform.MemoryWindows)} OSCFG_DMA_DOMAIN: {winErrors[0]}");
        }

        foreach (var w in validatedWindows)
            map.TryAdd(w.Name.Trim(), w);
        return map;
    }

    private static void EmitDevicesNode(
        DtbWriter dtb,
        IReadOnlyList<IDeviceNode> sortedDevices,
        Dictionary<IDeviceNode, uint> devicePhandles,
        Dictionary<IProviderNode, uint> providerPhandles,
        IReadOnlyDictionary<string, MemoryWindow> memoryWindowMap,
        IReadOnlySet<string>? onChipWindowNames,
        SourceRef boardSrc)
    {
        dtb.BeginNode("devices");
        dtb.PropertyU32("count", checked((uint)sortedDevices.Count));
        foreach (var device in sortedDevices)
        {
            SourceRef devSrc = device.Source ?? boardSrc;
            dtb.BeginNode(device.Name);
            dtb.PropertyU32("phandle", devicePhandles[device]);
            dtb.PropertyString("compatible", device.Driver.Compatible);
            dtb.PropertyString("family", device.Family.Name);
            dtb.PropertyString("driver-symbol", device.Driver.Symbol);
            dtb.PropertyU32("init-level", (uint)device.Level);
            if (device.Parent is { } parent)
                dtb.PropertyU32("parent", devicePhandles[parent]);

            var resources = device.Resources?.ToArray() ?? [];
            dtb.BeginNode("resources");
            dtb.PropertyU32("count", checked((uint)resources.Length));
            for (int i = 0; i < resources.Length; i++)
            {
                var res = resources[i];
                if (res is null || res.Provider is null ||
                    !providerPhandles.TryGetValue(res.Provider, out uint provPhandle))
                {
                    throw new InvalidDataException(
                        $"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Device '{device.Name}' resource[{i}] references unknown provider '{res?.Provider?.Symbol ?? "<null>"}'.");
                }

                dtb.BeginNode("item-" + i.ToString(CultureInfo.InvariantCulture));
                dtb.PropertyU32("provider", provPhandle);
                dtb.PropertyU32("kind", (uint)res.Provider.Kind);
                EmitNamedCValue(dtb, "config", res.Config, devicePhandles, providerPhandles, memoryWindowMap, onChipWindowNames, devSrc);
                dtb.EndNode();
            }
            dtb.EndNode();

            EmitNamedCValue(dtb, "family-config", device.FamilyConfig, devicePhandles, providerPhandles, memoryWindowMap, onChipWindowNames, devSrc);
            EmitNamedCValue(dtb, "hw-config", device.HwConfig, devicePhandles, providerPhandles, memoryWindowMap, onChipWindowNames, devSrc);
            dtb.EndNode();
        }
        dtb.EndNode();
    }

    private static IReadOnlyList<IProviderNode> CollectReferencedProviders(IDeviceNode device)
    {
        var providers = new List<IProviderNode>();
        var seen = new HashSet<IProviderNode>(ReferenceEqualityComparer.Instance);

        void AddProvider(IProviderNode? p)
        {
            if (p is not null && seen.Add(p))
                providers.Add(p);
        }

        void Walk(CValue? value)
        {
            switch (value)
            {
                case null:
                    return;
                case CRefProvider rp:
                    AddProvider(rp.Provider);
                    return;
                case CStruct st:
                    if (st.Fields is not null)
                    {
                        foreach (var field in st.Fields)
                        {
                            if (field is not null)
                                Walk(field.Value);
                        }
                    }
                    return;
                case CArray arr:
                    if (arr.Items is not null)
                    {
                        foreach (var item in arr.Items)
                            Walk(item);
                    }
                    return;
            }
        }

        if (device.Resources is not null)
        {
            foreach (var res in device.Resources)
            {
                if (res is null)
                    continue;
                AddProvider(res.Provider);
                Walk(res.Config);
            }
        }

        Walk(device.FamilyConfig);
        Walk(device.HwConfig);
        return providers;
    }

    public static void StampRootCrc32(Span<byte> fdtBytes)
    {
        if (!TryFindRootPropertyValueOffset(fdtBytes, "crc32", out int crcOffset, out int crcLen) || crcLen != 4)
            throw new InvalidDataException("dtb:StampRootCrc32 OSCFG_CONFIG_MISSING: Standard FDT root node is missing 4-byte 'crc32' property.");

        uint crc = Crc32Ieee.ComputeWithZeroedSlot(fdtBytes, crcOffset);
        BinaryPrimitives.WriteUInt32BigEndian(fdtBytes.Slice(crcOffset, 4), crc);
    }

    public static uint ComputeFdtCrc32(ReadOnlySpan<byte> fdtBytes, int crcValueOffset) =>
        Crc32Ieee.ComputeWithZeroedSlot(fdtBytes, crcValueOffset);

    internal static bool TryFindRootPropertyValueOffset(
        ReadOnlySpan<byte> fdtBytes,
        string propertyName,
        out int valueOffset,
        out int valueLength)
    {
        valueOffset = -1;
        valueLength = 0;

        if (fdtBytes.Length < 40 || BinaryPrimitives.ReadUInt32BigEndian(fdtBytes[0..4]) != FdtMagic)
            return false;

        uint totalSize = BinaryPrimitives.ReadUInt32BigEndian(fdtBytes[4..8]);
        uint offDtStruct = BinaryPrimitives.ReadUInt32BigEndian(fdtBytes[8..12]);
        uint offDtStrings = BinaryPrimitives.ReadUInt32BigEndian(fdtBytes[12..16]);
        uint sizeDtStrings = BinaryPrimitives.ReadUInt32BigEndian(fdtBytes[32..36]);
        uint sizeDtStruct = BinaryPrimitives.ReadUInt32BigEndian(fdtBytes[36..40]);

        if (totalSize < 40 || totalSize > (uint)fdtBytes.Length ||
            offDtStruct < 40 || (offDtStruct & 3u) != 0u || (sizeDtStruct & 3u) != 0u ||
            (ulong)offDtStruct + sizeDtStruct > totalSize ||
            offDtStrings < 40 || (ulong)offDtStrings + sizeDtStrings > totalSize)
        {
            return false;
        }

        ReadOnlySpan<byte> structBlk = fdtBytes.Slice((int)offDtStruct, (int)sizeDtStruct);
        ReadOnlySpan<byte> stringsBlk = fdtBytes.Slice((int)offDtStrings, (int)sizeDtStrings);
        byte[] targetAscii = Encoding.ASCII.GetBytes(propertyName);

        int pos = 0;
        int depth = 0;
        while (pos + 4 <= structBlk.Length)
        {
            uint token = BinaryPrimitives.ReadUInt32BigEndian(structBlk.Slice(pos, 4));
            pos += 4;
            switch (token)
            {
                case FdtBeginNode:
                {
                    int nul = structBlk[pos..].IndexOf((byte)0);
                    if (nul < 0)
                        return false;
                    long next = ((long)pos + nul + 1L + 3L) & ~3L;
                    if (next > structBlk.Length)
                        return false;
                    pos = (int)next;
                    depth++;
                    break;
                }

                case FdtEndNode:
                    if (depth <= 0)
                        return false;
                    depth--;
                    if (depth == 0)
                        return false;
                    break;

                case FdtProp:
                {
                    if (depth <= 0 || pos + 8 > structBlk.Length)
                        return false;
                    uint len = BinaryPrimitives.ReadUInt32BigEndian(structBlk.Slice(pos, 4));
                    uint nameOff = BinaryPrimitives.ReadUInt32BigEndian(structBlk.Slice(pos + 4, 4));
                    pos += 8;
                    if ((ulong)pos + len > (ulong)structBlk.Length || nameOff >= (uint)stringsBlk.Length)
                        return false;

                    if (depth == 1)
                    {
                        ReadOnlySpan<byte> s = stringsBlk[(int)nameOff..];
                        int sNul = s.IndexOf((byte)0);
                        if (sNul == targetAscii.Length && s[..sNul].SequenceEqual(targetAscii))
                        {
                            valueOffset = (int)offDtStruct + pos;
                            valueLength = (int)len;
                            return true;
                        }
                    }

                    long next = ((long)pos + len + 3L) & ~3L;
                    if (next > structBlk.Length)
                        return false;
                    pos = (int)next;
                    break;
                }

                case FdtNop:
                    break;

                case FdtEnd:
                    return false;

                default:
                    return false;
            }
        }

        return false;
    }

    private static IReadOnlyList<IProviderNode> SortAndValidateProviders(IReadOnlyList<IProviderNode> providers, SourceRef boardSrc)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<IProviderNode>(providers.Count);
        foreach (var provider in providers)
        {
            if (provider is null)
                throw new InvalidDataException($"{boardSrc.File}:{nameof(IChip.Providers)} OSCFG_TOPOLOGY: Provider list must not contain null entries.");
            if (string.IsNullOrEmpty(provider.Symbol) ||
                provider.Symbol.Contains('/') ||
                !CValueValidation.TryValidateSingleLineStrictUtf8(provider.Symbol, out _))
            {
                throw new InvalidDataException($"{boardSrc.File}:{nameof(IChip.Providers)} OSCFG_TOPOLOGY: Provider symbol '{provider.Symbol}' is invalid for FDT node naming.");
            }
            if (!Enum.IsDefined(provider.Kind))
            {
                throw new InvalidDataException($"{boardSrc.File}:{nameof(IChip.Providers)} OSCFG_TOPOLOGY: Provider '{provider.Symbol}' has undefined ResourceKind '{(int)provider.Kind}'.");
            }
            if (!seen.Add(provider.Symbol))
                throw new InvalidDataException($"{boardSrc.File}:{nameof(IChip.Providers)} OSCFG_TOPOLOGY: Duplicate provider symbol '{provider.Symbol}'.");
            list.Add(provider);
        }

        list.Sort((a, b) => StringComparer.Ordinal.Compare(a.Symbol, b.Symbol));
        return list;
    }

    public static IReadOnlyList<IDeviceNode> CollectReferencedDevices(IDeviceNode device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var refs = new List<IDeviceNode>();
        var seen = new HashSet<IDeviceNode>(ReferenceEqualityComparer.Instance);

        void Walk(CValue? value)
        {
            switch (value)
            {
                case null:
                    return;
                case CRefNode rn:
                    if (rn.Node is not null && seen.Add(rn.Node))
                        refs.Add(rn.Node);
                    return;
                case CStruct st:
                    if (st.Fields is not null)
                    {
                        foreach (var field in st.Fields)
                        {
                            if (field is not null)
                                Walk(field.Value);
                        }
                    }
                    return;
                case CArray arr:
                    if (arr.Items is not null)
                    {
                        foreach (var item in arr.Items)
                            Walk(item);
                    }
                    return;
            }
        }

        if (device.Resources is not null)
        {
            foreach (var res in device.Resources)
            {
                if (res is not null)
                    Walk(res.Config);
            }
        }

        Walk(device.FamilyConfig);
        Walk(device.HwConfig);
        return refs;
    }

    public static IReadOnlyList<IDeviceNode> OrderDevices(
        IEnumerable<IDeviceNode> rawDevices,
        out IReadOnlyList<IDeviceNode> cyclicDevices)
    {
        ArgumentNullException.ThrowIfNull(rawDevices);
        IReadOnlyList<IDeviceNode> devices = rawDevices as IReadOnlyList<IDeviceNode> ?? rawDevices.ToArray();
        int count = devices.Count;
        if (count == 0)
        {
            cyclicDevices = [];
            return devices;
        }

        var firstIndexByNode = new Dictionary<IDeviceNode, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < count; i++)
            firstIndexByNode.TryAdd(devices[i], i);

        var dependents = new List<int>[count];
        var inDegree = new int[count];
        for (int i = 0; i < count; i++)
            dependents[i] = [];

        var addedPrereqs = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            addedPrereqs.Clear();
            var d = devices[i];

            void AddPrereq(IDeviceNode? dep)
            {
                if (dep is null)
                    return;
                if (firstIndexByNode.TryGetValue(dep, out int depIdx) && addedPrereqs.Add(depIdx))
                {
                    dependents[depIdx].Add(i);
                    inDegree[i]++;
                }
            }

            AddPrereq(d.Parent);
            foreach (var refDev in CollectReferencedDevices(d))
                AddPrereq(refDev);
        }

        var ready = new SortedSet<(int Level, string Name, int Index)>(DeviceOrderComparer.Instance);
        var visited = new bool[count];
        for (int i = 0; i < count; i++)
        {
            if (inDegree[i] == 0)
                ready.Add(((int)devices[i].Level, devices[i].Name ?? string.Empty, i));
        }

        var ordered = new List<IDeviceNode>(count);
        while (ready.Count > 0)
        {
            var min = ready.Min;
            ready.Remove(min);
            visited[min.Index] = true;
            ordered.Add(devices[min.Index]);

            foreach (int depConsumer in dependents[min.Index])
            {
                int next = --inDegree[depConsumer];
                if (next == 0)
                    ready.Add(((int)devices[depConsumer].Level, devices[depConsumer].Name ?? string.Empty, depConsumer));
            }
        }

        if (ordered.Count < count)
        {
            var rem = new List<(int Level, string Name, int Index)>(count - ordered.Count);
            for (int i = 0; i < count; i++)
            {
                if (!visited[i])
                    rem.Add(((int)devices[i].Level, devices[i].Name ?? string.Empty, i));
            }
            rem.Sort(DeviceOrderComparer.Instance);
            var cycles = new List<IDeviceNode>(rem.Count);
            foreach (var item in rem)
            {
                var node = devices[item.Index];
                cycles.Add(node);
                ordered.Add(node);
            }
            cyclicDevices = cycles;
            return ordered;
        }

        cyclicDevices = [];
        return ordered;
    }

    private static IReadOnlyList<IDeviceNode> SortAndValidateDevices(IReadOnlyList<IDeviceNode> devices, string boardName, SourceRef boardSrc)
    {
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var nodeSet = new HashSet<IDeviceNode>(ReferenceEqualityComparer.Instance);

        foreach (var d in devices)
        {
            if (d is null)
                throw new InvalidDataException($"{boardSrc.File}:Devices OSCFG_TOPOLOGY: Devices on board '{boardName}' must not contain null entries.");
            SourceRef devSrc = d.Source ?? boardSrc;
            ValidateDeviceIdentity(d, devSrc, $"Device on board '{boardName}'");
            if (!seenNames.Add(d.Name))
                throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Duplicate device name '{d.Name}' on board '{boardName}'.");
            if (!nodeSet.Add(d))
                throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Duplicate device node reference '{d.Name}' on board '{boardName}'.");
        }

        foreach (var d in devices)
        {
            SourceRef devSrc = d.Source ?? boardSrc;
            if (d.Parent is { } parent)
            {
                if (ReferenceEquals(parent, d))
                    throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Device '{d.Name}' cannot be its own parent.");
                if (!nodeSet.Contains(parent))
                    throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Device '{d.Name}' references missing parent '{parent.Name}' on board '{boardName}'.");
                if ((int)d.Level < (int)parent.Level)
                    throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Device '{d.Name}' InitLevel '{d.Level}' cannot precede parent '{parent.Name}' InitLevel '{parent.Level}'.");
            }

            foreach (var refDev in CollectReferencedDevices(d))
            {
                if (ReferenceEquals(refDev, d))
                    throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Device '{d.Name}' cannot reference itself via CRefNode.");
                if (!nodeSet.Contains(refDev))
                    throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Device '{d.Name}' CRefNode references unknown device '{refDev.Name}' on board '{boardName}'.");
                if ((int)d.Level < (int)refDev.Level)
                    throw new InvalidDataException($"{devSrc.File}:{devSrc.Member} OSCFG_TOPOLOGY: Device '{d.Name}' InitLevel '{d.Level}' cannot precede referenced device '{refDev.Name}' InitLevel '{refDev.Level}'.");
            }
        }

        IReadOnlyList<IDeviceNode> ordered = OrderDevices(devices, out IReadOnlyList<IDeviceNode> cycleDevices);
        if (cycleDevices.Count > 0)
        {
            var cycleSrc = cycleDevices[0].Source ?? boardSrc;
            var cycleNames = cycleDevices
                .Select(d => d.Name)
                .OrderBy(n => n, StringComparer.Ordinal);
            throw new InvalidDataException(
                $"{cycleSrc.File}:{cycleSrc.Member} OSCFG_TOPOLOGY: Cyclic device dependency detected involving: {string.Join(", ", cycleNames)}.");
        }

        return ordered;
    }

    private sealed class DeviceOrderComparer : IComparer<(int Level, string Name, int Index)>
    {
        public static DeviceOrderComparer Instance { get; } = new();

        public int Compare((int Level, string Name, int Index) x, (int Level, string Name, int Index) y)
        {
            int cmp = x.Level.CompareTo(y.Level);
            if (cmp != 0)
                return cmp;
            cmp = StringComparer.Ordinal.Compare(x.Name, y.Name);
            if (cmp != 0)
                return cmp;
            return x.Index.CompareTo(y.Index);
        }
    }

    private static void EmitNamedCValue(
        DtbWriter dtb,
        string name,
        CValue value,
        IReadOnlyDictionary<IDeviceNode, uint> devicePhandles,
        IReadOnlyDictionary<IProviderNode, uint> providerPhandles,
        IReadOnlyDictionary<string, MemoryWindow> memoryWindowMap,
        IReadOnlySet<string>? onChipWindowNames,
        SourceRef ownerSource)
    {
        if (value is null)
        {
            throw new InvalidDataException(
                $"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: Property '{name}' must not be null.");
        }

        string propName = SanitizePropertyName(name);
        switch (value)
        {
            case CInt i:
                ValidateCIntRange(i.Value, i.Kind, ownerSource);
                if (Is64Bit(i.Kind))
                    dtb.PropertyU64(propName, i.Value);
                else
                    dtb.PropertyU32(propName, unchecked((uint)i.Value));
                break;

            case CBool b:
                dtb.PropertyU32(propName, b.Value ? 1u : 0u);
                break;

            case CStr s:
                if (!CValueValidation.TryValidateStrictUtf8String(s.Value, out string? strErr))
                {
                    throw new InvalidDataException(
                        $"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: Property '{name}' {strErr}");
                }
                dtb.PropertyString(propName, s.Value);
                break;

            case CBytes bytes:
                if (!bytes.TryValidateBounds(out string? bytesErr))
                {
                    throw new InvalidDataException(
                        $"{ownerSource.File}:{ownerSource.Member} OSCFG_VALUE_RANGE: Property '{name}' {bytesErr}");
                }
                dtb.Property(propName, bytes.Data);
                break;

            case CIdent id:
                if (!CValueValidation.IsValidIdentifier(id.Name))
                    throw new InvalidDataException($"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: Invalid C identifier '{id.Name ?? "<null>"}' for property '{name}'.");
                if (id.NumericValue is ulong num)
                {
                    ValidateCIntRange(num, id.NumericKind, ownerSource);
                    if (Is64Bit(id.NumericKind))
                        dtb.PropertyU64(propName, num);
                    else
                        dtb.PropertyU32(propName, unchecked((uint)num));
                }
                else
                {
                    dtb.PropertyString(propName, id.Name);
                }
                break;

            case CNull:
                dtb.PropertyEmpty(propName);
                break;

            case CRefNode rn:
                if (rn.Node is null || !devicePhandles.TryGetValue(rn.Node, out uint nodePhandle))
                {
                    throw new InvalidDataException(
                        $"{ownerSource.File}:{ownerSource.Member} OSCFG_TOPOLOGY: CRefNode references unknown device '{rn.Node?.Name ?? "<null>"}'.");
                }
                dtb.PropertyU32(propName, nodePhandle);
                break;

            case CRefProvider rp:
                if (rp.Provider is null ||
                    !providerPhandles.TryGetValue(rp.Provider, out uint provPhandle))
                {
                    throw new InvalidDataException(
                        $"{ownerSource.File}:{ownerSource.Member} OSCFG_TOPOLOGY: CRefProvider references unknown provider '{rp.Provider?.Symbol ?? "<null>"}'.");
                }
                dtb.PropertyU32(propName, provPhandle);
                break;

            case CRefStorage rs:
                if (rs.Storage is null)
                {
                    throw new InvalidDataException(
                        $"{ownerSource.File}:{ownerSource.Member} OSCFG_TOPOLOGY: CRefStorage property '{name}' references a null StorageRequest.");
                }
                if (rs.Storage.Name is not null &&
                    !CValueValidation.TryValidateSingleLineStrictUtf8(rs.Storage.Name, out string? storageNameErr))
                {
                    throw new InvalidDataException(
                        $"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: CRefStorage name for property '{name}' {storageNameErr}");
                }
                if (string.IsNullOrWhiteSpace(rs.Storage.Name) || rs.Storage.Bytes == 0u)
                {
                    throw new InvalidDataException(
                        $"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: CRefStorage '{rs.Storage.Name ?? "<empty>"}' for property '{name}' must specify a non-empty name and non-zero byte length.");
                }
                if (!CValueValidation.TryNormalizeOptionalSingleLineStrictUtf8(rs.Storage.MemoryDomain, out string? trimmedDomain, out string? storageDomainErr))
                {
                    throw new InvalidDataException(
                        $"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: CRefStorage '{rs.Storage.Name}' memory domain for property '{name}' {storageDomainErr}");
                }
                uint storageAlign = rs.Storage.Align == 0u ? 1u : rs.Storage.Align;
                if (!BitOperations.IsPow2(storageAlign))
                {
                    throw new InvalidDataException(
                        $"{ownerSource.File}:{ownerSource.Member} OSCFG_DMA_DOMAIN: CRefStorage '{rs.Storage.Name}' for property '{name}' alignment ({rs.Storage.Align}) must be a power of two.");
                }
                string? canonicalDomain = null;
                if (trimmedDomain is not null)
                {
                    if (!memoryWindowMap.TryGetValue(trimmedDomain, out var win))
                    {
                        throw new InvalidDataException(
                            $"{ownerSource.File}:{ownerSource.Member} OSCFG_DMA_DOMAIN: CRefStorage '{rs.Storage.Name}' memory domain '{trimmedDomain}' for property '{name}' was not found in chip/board memory windows.");
                    }
                    if (onChipWindowNames is not null && !onChipWindowNames.Contains(win.Name.Trim()))
                    {
                        throw new InvalidDataException(
                            $"{ownerSource.File}:{ownerSource.Member} OSCFG_DMA_DOMAIN: CRefStorage '{rs.Storage.Name}' memory domain '{win.Name}' for property '{name}' references an external memory window which is not available during base/derived board initialization.");
                    }
                    if ((win.Access & MemoryAccess.ReadWrite) != MemoryAccess.ReadWrite)
                    {
                        throw new InvalidDataException(
                            $"{ownerSource.File}:{ownerSource.Member} OSCFG_DMA_DOMAIN: CRefStorage '{rs.Storage.Name}' memory domain '{win.Name}' for property '{name}' is not read-write ({win.Access}).");
                    }
                    if (rs.Storage.Bytes > win.Size)
                    {
                        throw new InvalidDataException(
                            $"{ownerSource.File}:{ownerSource.Member} OSCFG_DMA_DOMAIN: CRefStorage '{rs.Storage.Name}' ({rs.Storage.Bytes} bytes) for property '{name}' exceeds memory domain '{win.Name}' size ({win.Size} bytes).");
                    }
                    canonicalDomain = win.Name;
                }
                dtb.BeginNode(propName);
                dtb.PropertyString("storage-name", rs.Storage.Name);
                dtb.PropertyU32("bytes", rs.Storage.Bytes);
                dtb.PropertyU32("align", rs.Storage.Align);
                if (canonicalDomain is not null)
                    dtb.PropertyString("memory-domain", canonicalDomain);
                dtb.EndNode();
                break;

            case CStruct st:
                if (!CValueValidation.IsValidStructType(st.Type))
                {
                    throw new InvalidDataException(
                        $"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: Property '{name}' has invalid C struct type name '{st.Type?.Name ?? "<null>"}'.");
                }
                if (st.Fields is null)
                {
                    throw new InvalidDataException(
                        $"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: Property '{name}' struct '{st.Type.Name}' Fields must not be null.");
                }
                dtb.BeginNode(propName);
                var seenFields = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < st.Fields.Count; i++)
                {
                    var field = st.Fields[i];
                    if (field is null)
                    {
                        throw new InvalidDataException(
                            $"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: Property '{name}' struct '{st.Type.Name}' field[{i}] must not be null.");
                    }
                    if (!CValueValidation.IsValidIdentifier(field.Name))
                        throw new InvalidDataException($"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: Invalid C field identifier '{field.Name ?? "<null>"}' in struct '{st.Type.Name}'.");
                    string fieldProp = SanitizePropertyName(field.Name);
                    if (!seenFields.Add(fieldProp))
                        throw new InvalidDataException($"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: Duplicate field '{fieldProp}' in struct '{st.Type.Name}'.");
                    EmitNamedCValue(dtb, field.Name, field.Value, devicePhandles, providerPhandles, memoryWindowMap, onChipWindowNames, ownerSource);
                }
                dtb.EndNode();
                break;

            case CArray arr:
                if (!CValueValidation.IsValidArrayElementType(arr.Element))
                {
                    throw new InvalidDataException(
                        $"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: Property '{name}' has null or unnamed CArray element type.");
                }
                if (arr.Items is null)
                {
                    throw new InvalidDataException(
                        $"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: Property '{name}' CArray Items must not be null.");
                }
                if (arr.Items.Count == 0)
                {
                    if (CValueValidation.IsScalarArrayElementTypeName(arr.Element.Name))
                    {
                        dtb.PropertyEmpty(propName);
                        break;
                    }
                    throw new InvalidDataException($"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: Empty CArray for property '{name}' is forbidden in ISO C11.");
                }
                if (TryEmitScalarCellArray(dtb, propName, name, arr, ownerSource))
                {
                    break;
                }
                dtb.BeginNode(propName);
                dtb.PropertyU32("count", checked((uint)arr.Items.Count));
                for (int i = 0; i < arr.Items.Count; i++)
                {
                    string itemName = "item-" + i.ToString(CultureInfo.InvariantCulture);
                    var item = arr.Items[i];
                    if (item is CStruct or CArray or CRefStorage)
                    {
                        EmitNamedCValue(dtb, itemName, item, devicePhandles, providerPhandles, memoryWindowMap, onChipWindowNames, ownerSource);
                    }
                    else
                    {
                        dtb.BeginNode(itemName);
                        EmitNamedCValue(dtb, "value", item, devicePhandles, providerPhandles, memoryWindowMap, onChipWindowNames, ownerSource);
                        dtb.EndNode();
                    }
                }
                dtb.EndNode();
                break;

            default:
                throw new InvalidDataException($"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: Unsupported CValue subtype '{value.GetType().Name}'.");
        }
    }

    private static string FormatResourceKind(ResourceKind kind, SourceRef ownerSource) => kind switch
    {
        ResourceKind.Clock => "clock",
        ResourceKind.Pin => "pin",
        ResourceKind.Irq => "irq",
        ResourceKind.Dma => "dma",
        _ => throw new InvalidDataException($"{ownerSource.File}:{ownerSource.Member} OSCFG_TOPOLOGY: Unsupported ResourceKind '{kind}'.")
    };

    private static bool Is64Bit(CIntKind kind) =>
        kind is CIntKind.U64 or CIntKind.I64 or CIntKind.Hex64 or CIntKind.Size or CIntKind.UIntPtr;

    private static bool TryExtractScalarItem(
        CValue item,
        string propName,
        SourceRef ownerSource,
        out ulong value,
        out bool is64Bit)
    {
        switch (item)
        {
            case CInt ci:
                ValidateCIntRange(ci.Value, ci.Kind, ownerSource);
                value = ci.Value;
                is64Bit = Is64Bit(ci.Kind);
                return true;

            case CBool cb:
                value = cb.Value ? 1UL : 0UL;
                is64Bit = false;
                return true;

            case CIdent id when id.NumericValue is ulong num:
                if (!CValueValidation.IsValidIdentifier(id.Name))
                    throw new InvalidDataException($"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: Invalid C identifier '{id.Name}' for property '{propName}'.");
                ValidateCIntRange(num, id.NumericKind, ownerSource);
                value = num;
                is64Bit = Is64Bit(id.NumericKind);
                return true;

            default:
                value = 0UL;
                is64Bit = false;
                return false;
        }
    }

    private static bool TryEmitScalarCellArray(
        DtbWriter dtb,
        string propName,
        string originalName,
        CArray arr,
        SourceRef ownerSource)
    {
        if (!TryExtractScalarItem(arr.Items[0], originalName, ownerSource, out ulong firstVal, out bool firstIs64))
            return false;

        int count = arr.Items.Count;
        if (firstIs64)
        {
            byte[] buf = new byte[checked(count * 8)];
            BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(0, 8), firstVal);
            for (int i = 1; i < count; i++)
            {
                if (!TryExtractScalarItem(arr.Items[i], originalName, ownerSource, out ulong val, out bool is64))
                {
                    throw new InvalidDataException(
                        $"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: CArray '{originalName}' mixes scalar and non-scalar elements.");
                }
                if (!is64)
                {
                    throw new InvalidDataException(
                        $"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: CArray '{originalName}' mixes 64-bit and 32-bit scalar elements.");
                }
                BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(i * 8, 8), val);
            }
            dtb.Property(propName, buf);
            return true;
        }
        else
        {
            uint[] cells = new uint[count];
            cells[0] = unchecked((uint)firstVal);
            for (int i = 1; i < count; i++)
            {
                if (!TryExtractScalarItem(arr.Items[i], originalName, ownerSource, out ulong val, out bool is64))
                {
                    throw new InvalidDataException(
                        $"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: CArray '{originalName}' mixes scalar and non-scalar elements.");
                }
                if (is64)
                {
                    throw new InvalidDataException(
                        $"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: CArray '{originalName}' mixes 32-bit and 64-bit scalar elements.");
                }
                cells[i] = unchecked((uint)val);
            }
            dtb.PropertyCells(propName, cells);
            return true;
        }
    }

    private static void ValidateCIntRange(ulong val, CIntKind kind, SourceRef ownerSource)
    {
        if (!CValueValidation.TryValidateIntRange(val, kind, out string? error))
            throw new InvalidDataException($"{ownerSource.File}:{ownerSource.Member} OSCFG_CONFIG_MISSING: {error}");
    }

    private static string SanitizePropertyName(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (c is >= '!' and <= '~' && c != '/')
                sb.Append(c);
            else
                sb.Append('-');
        }
        return sb.Length > 0 ? sb.ToString() : "prop";
    }
}
