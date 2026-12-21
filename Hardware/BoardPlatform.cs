using System.Numerics;
using System.Reflection;

namespace CSConfig.Hardware;

public sealed class PlatformTransformContext
{
    private readonly Dictionary<IDeviceNode, IDeviceNode> originalToBound;

    internal PlatformTransformContext(
        IChip chip,
        IClockPlan? clock,
        Aliases aliases,
        Chosen chosen,
        string boardName,
        bool isDerived,
        string sourceFile,
        string? sourceRootDirectory,
        Dictionary<IDeviceNode, IDeviceNode> originalToBound)
    {
        Chip = chip;
        Clock = clock;
        Aliases = aliases;
        Chosen = chosen;
        BoardName = boardName;
        IsDerived = isDerived;
        SourceFile = sourceFile;
        SourceRootDirectory = sourceRootDirectory;
        this.originalToBound = originalToBound;
    }

    public IChip Chip { get; }
    public IClockPlan? Clock { get; }
    public Aliases Aliases { get; }
    public Chosen Chosen { get; }
    public string BoardName { get; }
    public bool IsDerived { get; }
    public string SourceFile { get; }
    public string? SourceRootDirectory { get; }

    public IReadOnlyList<IDeviceNode> Remap(
        IReadOnlyList<IDeviceNode> devices,
        IReadOnlyDictionary<IDeviceNode, IDeviceNode> replacements,
        ValidationContext ctx)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(replacements);
        ArgumentNullException.ThrowIfNull(ctx);

        IReadOnlyList<IDeviceNode> remapped = PlatformGraphBinder.RemapOnly(
            devices,
            replacements,
            Chip,
            Clock,
            ctx,
            out IReadOnlyDictionary<IDeviceNode, IDeviceNode> appliedRemap);

        if (appliedRemap.Count > 0)
            ComposeRemap(originalToBound, appliedRemap);

        return remapped;
    }

    internal static void ComposeRemap(
        Dictionary<IDeviceNode, IDeviceNode> map,
        IReadOnlyDictionary<IDeviceNode, IDeviceNode> delta)
    {
        if (delta.Count == 0)
            return;

        var existingKeys = map.Keys.ToArray();
        foreach (var key in existingKeys)
        {
            IDeviceNode current = map[key];
            if (delta.TryGetValue(current, out var next))
                map[key] = next;
        }

        foreach (var (oldNode, newNode) in delta)
            map.TryAdd(oldNode, newNode);
    }
}

public delegate IReadOnlyList<IDeviceNode> PlatformDeviceTransform(
    IReadOnlyList<IDeviceNode> devices,
    PlatformTransformContext transformCtx,
    ValidationContext ctx);

public sealed class BoardPlatform : IPlatform
{
    private readonly IReadOnlyList<DriverRef> usedDrivers;
    private readonly IReadOnlyList<IDeviceNode> cyclicDevices;
    private readonly string? sourceRootDirectory;
    private readonly Dictionary<string, IProviderNode> chipProvidersBySymbol;
    private readonly List<string> chipProviderErrors = [];
    private readonly List<string> externalMemoryWindowErrors = [];
    private readonly IReadOnlyList<MemoryWindow> onChipMemoryWindows;
    private readonly IReadOnlyDictionary<IDeviceNode, IDeviceNode> originalToBoundMap;

    public string BoardName { get; }
    public bool IsDerived { get; }
    public bool IsCompiled { get; private set; }
    public bool HasAliasErrors { get; private set; }
    public string SourceFile { get; }
    public string? SourceRootDirectory => sourceRootDirectory;
    public SourceRef? Source => new(SourceFile, nameof(BoardDefinition));
    public IChip Chip { get; }
    public IClockPlan Clock { get; }
    public FirmwareDecl Firmware { get; }
    public IReadOnlyList<IDeviceNode> Devices { get; }
    public IReadOnlyList<IProviderNode> Providers { get; }
    public IReadOnlyList<MemoryWindow> MemoryWindows { get; }
    public IReadOnlyList<MemoryWindow> OnChipMemoryWindows => onChipMemoryWindows;
    public Aliases Aliases { get; }
    public Chosen Chosen { get; }
    public IReadOnlyList<DriverRef> IncludedDrivers { get; }
    public IReadOnlyList<FamilyRef> IncludedFamilies { get; }
    public IReadOnlyList<DriverRef> UsedDrivers => usedDrivers;
    public IReadOnlyList<IDeviceNode> CyclicDevices => cyclicDevices;
    public IReadOnlyDictionary<string, IProviderNode> ChipProvidersBySymbol => chipProvidersBySymbol;
    public IReadOnlyDictionary<IDeviceNode, IDeviceNode> OriginalToBoundMap => originalToBoundMap;

    public static BoardPlatform? TryCreate(
        BoardDefinition board,
        bool isDerived,
        string sourceFile,
        string? sourceRootDirectory,
        ValidationContext ctx,
        PlatformDeviceTransform? phaseB3Transform = null)
    {
        ArgumentNullException.ThrowIfNull(board);
        ArgumentNullException.ThrowIfNull(ctx);

        bool hasFatalError = false;
        string effectiveSourceFile = string.IsNullOrWhiteSpace(sourceFile) ? "board.cs" : sourceFile;

        string boardName = string.Empty;
        try
        {
            boardName = board.Name ?? string.Empty;
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
        {
            HardwareDiagnostics.NormalizeDiagnosticException(ex, new SourceRef(effectiveSourceFile, nameof(BoardDefinition.Name)), sourceRootDirectory, ctx);
            hasFatalError = true;
        }

        IChip? chip = null;
        var chipSrc = new SourceRef(effectiveSourceFile, nameof(BoardDefinition.Chip));
        try
        {
            chip = board.Chip;
            if (chip is null)
            {
                ctx.Error(chipSrc, "OSCFG_TOPOLOGY", "BoardDefinition.Chip must not be null.");
                hasFatalError = true;
            }
            else
            {
                if (!CValueValidation.TryValidateSingleLineStrictUtf8(chip.Name, out string? chipNameErr))
                {
                    ctx.Error(chipSrc, "OSCFG_TOPOLOGY", $"Chip.Name {chipNameErr}");
                    hasFatalError = true;
                }
                else if (string.IsNullOrWhiteSpace(chip.Name))
                {
                    ctx.Error(chipSrc, "OSCFG_TOPOLOGY", "Chip.Name must not be null or empty.");
                    hasFatalError = true;
                }
                if (!CValueValidation.TryValidateSingleLineStrictUtf8(chip.Architecture, out string? chipArchErr))
                {
                    ctx.Error(chipSrc, "OSCFG_TOPOLOGY",
                        $"Chip '{chip.Name ?? "<null>"}' Architecture {chipArchErr}");
                    hasFatalError = true;
                }
                else if (string.IsNullOrWhiteSpace(chip.Architecture))
                {
                    ctx.Error(chipSrc, "OSCFG_TOPOLOGY",
                        $"Chip '{chip.Name ?? "<null>"}' Architecture must not be null or empty.");
                    hasFatalError = true;
                }
                if (chip.Identity is null || chip.MemoryWindows is null || chip.Providers is null || chip.SocCompileDefinitions is null)
                {
                    ctx.Error(chipSrc, "OSCFG_TOPOLOGY",
                        $"Chip '{chip.Name ?? "<null>"}' must not have null Identity, MemoryWindows, Providers, or SocCompileDefinitions.");
                    hasFatalError = true;
                }
                else if (chip.MemoryWindows.Any(static w => w is null))
                {
                    ctx.Error(chipSrc, "OSCFG_DMA_DOMAIN",
                        $"Chip '{chip.Name ?? "<null>"}' MemoryWindows must not contain null entries.");
                    hasFatalError = true;
                }
                if (chip.AddressBits is not (32 or 64))
                {
                    ctx.Error(chipSrc, "OSCFG_TOPOLOGY",
                        $"Chip '{chip.Name ?? "<null>"}' AddressBits must be 32 or 64, got {chip.AddressBits}.");
                    hasFatalError = true;
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
        {
            HardwareDiagnostics.NormalizeDiagnosticException(ex, chipSrc, sourceRootDirectory, ctx);
            hasFatalError = true;
        }

        IClockPlan? clock = null;
        var clockSrc = new SourceRef(effectiveSourceFile, nameof(BoardDefinition.Clock));
        try
        {
            clock = board.Clock;
            if (clock is null)
            {
                ctx.Error(clockSrc, "OSCFG_TOPOLOGY", "BoardDefinition.Clock must not be null.");
                hasFatalError = true;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
        {
            HardwareDiagnostics.NormalizeDiagnosticException(ex, clockSrc, sourceRootDirectory, ctx);
            hasFatalError = true;
        }

        FirmwareDecl? firmware = null;
        var firmwareSrc = new SourceRef(effectiveSourceFile, nameof(BoardDefinition.Firmware));
        try
        {
            firmware = board.Firmware;
            if (firmware is null)
            {
                ctx.Error(firmwareSrc, "OSCFG_TOPOLOGY", "BoardDefinition.Firmware must not be null.");
                hasFatalError = true;
            }
            else
            {
                if (firmware.Dtb is null)
                {
                    ctx.Error(firmwareSrc, "OSCFG_CONFIG_MISSING", "Firmware.Dtb must not be null.");
                    hasFatalError = true;
                }
                if (firmware.AlsoSupport is null)
                {
                    ctx.Error(firmwareSrc, "OSCFG_TOPOLOGY", "Firmware.AlsoSupport must not be null.");
                    hasFatalError = true;
                }
                else
                {
                    foreach (var sup in firmware.AlsoSupport)
                    {
                        if (sup is null || sup.Driver is null || sup.Driver.Family is null)
                        {
                            ctx.Error(firmwareSrc, "OSCFG_TOPOLOGY",
                                "Firmware.AlsoSupport entries and their Driver/Family must not be null.");
                            hasFatalError = true;
                            break;
                        }
                    }
                }
                if (firmware.OptionalAliases is null)
                {
                    ctx.Error(firmwareSrc, "OSCFG_TOPOLOGY", "Firmware.OptionalAliases must not be null.");
                    hasFatalError = true;
                }
                if (firmware.ManualHeapWindows is null)
                {
                    ctx.Error(new SourceRef(effectiveSourceFile, nameof(FirmwareDecl.ManualHeapWindows)), "OSCFG_DMA_DOMAIN",
                        "Firmware.ManualHeapWindows must not be null.");
                    hasFatalError = true;
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
        {
            HardwareDiagnostics.NormalizeDiagnosticException(ex, firmwareSrc, sourceRootDirectory, ctx);
            hasFatalError = true;
        }

        Aliases? aliases = null;
        var aliasesSrc = new SourceRef(effectiveSourceFile, nameof(BoardDefinition.Aliases));
        try
        {
            var rawAliases = board.Aliases;
            if (rawAliases is null)
            {
                ctx.Error(aliasesSrc, "OSCFG_TOPOLOGY", "BoardDefinition.Aliases must not be null.");
                hasFatalError = true;
            }
            else
            {
                aliases = rawAliases;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
        {
            HardwareDiagnostics.NormalizeDiagnosticException(ex, aliasesSrc, sourceRootDirectory, ctx);
            hasFatalError = true;
        }

        Chosen? chosen = null;
        var chosenSrc = new SourceRef(effectiveSourceFile, nameof(BoardDefinition.Chosen));
        try
        {
            chosen = board.Chosen;
            if (chosen is null)
            {
                ctx.Error(chosenSrc, "OSCFG_TOPOLOGY", "BoardDefinition.Chosen must not be null.");
                hasFatalError = true;
            }
            else if (chosen.Policies is null)
            {
                ctx.Error(chosenSrc, "OSCFG_TOPOLOGY", "BoardDefinition.Chosen.Policies must not be null.");
                hasFatalError = true;
            }
            else if (chosen.Policies.Any(static p => p is null))
            {
                ctx.Error(chosenSrc, "OSCFG_TOPOLOGY", "BoardDefinition.Chosen.Policies must not contain null entries.");
                hasFatalError = true;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
        {
            HardwareDiagnostics.NormalizeDiagnosticException(ex, chosenSrc, sourceRootDirectory, ctx);
            hasFatalError = true;
        }

        MemoryWindow[]? externalMemoryWindows = null;
        var extMemSrc = new SourceRef(effectiveSourceFile, nameof(BoardDefinition.ExternalMemoryWindows));
        try
        {
            var rawExtMem = board.ExternalMemoryWindows;
            if (rawExtMem is null)
            {
                ctx.Error(extMemSrc, "OSCFG_DMA_DOMAIN", "BoardDefinition.ExternalMemoryWindows must not be null.");
                hasFatalError = true;
            }
            else
            {
                externalMemoryWindows = rawExtMem.ToArray();
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
        {
            HardwareDiagnostics.NormalizeDiagnosticException(ex, extMemSrc, sourceRootDirectory, ctx, "OSCFG_DMA_DOMAIN");
            hasFatalError = true;
        }

        IReadOnlyList<IDeviceNode>? declaredDevices = null;
        IDeviceNode[]? devices = null;
        var origToBound = new Dictionary<IDeviceNode, IDeviceNode>(ReferenceEqualityComparer.Instance);
        var devicesSrc = new SourceRef(effectiveSourceFile, nameof(BoardDefinition.Devices));

        try
        {
            var rawDevices = board.GetDeclaredDevices();
            if (rawDevices is null)
            {
                ctx.Error(devicesSrc, "OSCFG_TOPOLOGY", "BoardDefinition.Devices must not be null.");
                hasFatalError = true;
            }
            else
            {
                declaredDevices = rawDevices;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
        {
            HardwareDiagnostics.NormalizeDiagnosticException(ex, devicesSrc, sourceRootDirectory, ctx);
            hasFatalError = true;
        }

        if (!ValidateDeclaredModules(board, boardName, chip, declaredDevices, effectiveSourceFile, sourceRootDirectory, ctx))
            hasFatalError = true;

        if (declaredDevices is not null && chip is not null)
        {
            // Phase B2: flatten nested children, validate metadata, and bind immutable per-board clones in Kahn order.
            int errorsBeforeBind = ctx.Errors.Count;
            IReadOnlyList<IDeviceNode>? boundDevices = PlatformGraphBinder.Bind(
                declaredDevices,
                chip,
                clock,
                effectiveSourceFile,
                sourceRootDirectory,
                ctx,
                out IReadOnlyDictionary<IDeviceNode, IDeviceNode> bindRemap,
                preboundRemap: null);
            if (boundDevices is null || ctx.Errors.Count > errorsBeforeBind)
            {
                hasFatalError = true;
            }
            else
            {
                devices = boundDevices.ToArray();
                foreach (var (orig, bound) in bindRemap)
                    origToBound[orig] = bound;
            }

            // Phase B3: optional host/family-level immutable compilation transform.
            if (!hasFatalError && devices is not null && aliases is not null && chosen is not null)
            {
                if (phaseB3Transform is not null)
                {
                    int errorsBeforeB3 = ctx.Errors.Count;
                    var transformCtx = new PlatformTransformContext(
                        chip,
                        clock,
                        aliases,
                        chosen,
                        boardName,
                        isDerived,
                        effectiveSourceFile,
                        sourceRootDirectory,
                        origToBound);
                    IReadOnlyList<IDeviceNode>? transformed = null;
                    try
                    {
                        transformed = phaseB3Transform(devices, transformCtx, ctx);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException)
                    {
                        HardwareDiagnostics.NormalizeDiagnosticException(ex, devicesSrc, sourceRootDirectory, ctx);
                        hasFatalError = true;
                    }
                    if (!hasFatalError)
                    {
                        if (transformed is null)
                        {
                            if (ctx.Errors.Count == errorsBeforeB3)
                                ctx.Error(devicesSrc, "OSCFG_TOPOLOGY", $"Platform device transform returned null for board '{boardName}'.");
                            hasFatalError = true;
                        }
                        else if (!ReferenceEquals(transformed, devices))
                        {
                            devices = transformed.ToArray();
                        }
                    }
                    if (ctx.Errors.Count > errorsBeforeB3)
                        hasFatalError = true;
                }
                else if (chosen.Policies is { Count: > 0 })
                {
                    foreach (var policy in chosen.Policies)
                    {
                        if (policy is null)
                            continue;
                        SourceRef polSrc = policy.Source is { File.Length: > 0 }
                            ? policy.Source.Normalize(sourceRootDirectory)
                            : chosenSrc;
                        ctx.Error(polSrc, "OSCFG_TOPOLOGY",
                            $"Unrecognized Chosen policy of type '{policy.GetType().Name}'.");
                        hasFatalError = true;
                    }
                }
            }

            // Phase B4: validate compiled Resources, Storage, HwConfig, FamilyConfig, and IMemoryWindowContributor.
            if (!hasFatalError && devices is not null)
            {
                var contributedWindows = new List<MemoryWindow>();
                foreach (var dev in devices)
                {
                    if (dev is null)
                    {
                        ctx.Error(devicesSrc, "OSCFG_TOPOLOGY", "Compiled board devices must not contain null entries.");
                        hasFatalError = true;
                        continue;
                    }

                    if (!ValidateCompiledDeviceMembers(dev, devicesSrc, sourceRootDirectory, ctx, out SourceRef devErrSrc))
                        hasFatalError = true;

                    if (dev is IMemoryWindowContributor memContributor)
                    {
                        try
                        {
                            string label = string.IsNullOrWhiteSpace(dev.Name) ? "<unnamed>" : dev.Name;
                            var rawContributed = memContributor.MemoryWindows;
                            if (rawContributed is null)
                            {
                                ctx.Error(devErrSrc, "OSCFG_DMA_DOMAIN", $"Device '{label}' MemoryWindows must not be null.");
                                hasFatalError = true;
                            }
                            else
                            {
                                contributedWindows.AddRange(rawContributed);
                            }
                        }
                        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
                        {
                            HardwareDiagnostics.NormalizeDiagnosticException(ex, devErrSrc, sourceRootDirectory, ctx);
                            hasFatalError = true;
                        }
                    }
                }

                if (!hasFatalError && externalMemoryWindows is not null && contributedWindows.Count > 0)
                {
                    externalMemoryWindows = [.. externalMemoryWindows, .. contributedWindows];
                }
            }
        }

        if (hasFatalError || chip is null || clock is null || firmware is null || aliases is null || chosen is null || externalMemoryWindows is null || devices is null)
            return null;

        return new BoardPlatform(
            boardName,
            isDerived,
            effectiveSourceFile,
            sourceRootDirectory,
            chip,
            clock,
            firmware,
            aliases,
            chosen,
            externalMemoryWindows,
            devices,
            origToBound);
    }

    private BoardPlatform(
        string boardName,
        bool isDerived,
        string sourceFile,
        string? sourceRootDirectory,
        IChip chip,
        IClockPlan clock,
        FirmwareDecl firmware,
        Aliases aliases,
        Chosen chosen,
        MemoryWindow[] externalMemoryWindows,
        IDeviceNode[] rawDevices,
        Dictionary<IDeviceNode, IDeviceNode> originalToBoundMap)
    {
        BoardName = boardName;
        IsDerived = isDerived;
        SourceFile = sourceFile;
        this.sourceRootDirectory = sourceRootDirectory;
        Chip = chip;
        Clock = clock;
        Firmware = firmware;
        Aliases = aliases;
        Chosen = chosen;
        this.originalToBoundMap = originalToBoundMap;
        MemoryWindows = BuildMergedMemoryWindows(chip, externalMemoryWindows, externalMemoryWindowErrors, out int onChipCount);
        onChipMemoryWindows = onChipCount == MemoryWindows.Count
            ? MemoryWindows
            : MemoryWindows.Take(onChipCount).ToArray();

        Devices = PlatformDtbWriter.OrderDevices(rawDevices, out cyclicDevices).ToArray();

        chipProvidersBySymbol = new Dictionary<string, IProviderNode>(StringComparer.Ordinal);
        foreach (var p in Chip.Providers)
        {
            if (p is null)
            {
                chipProviderErrors.Add($"Chip '{Chip.Name}' declares a null provider in Chip.Providers.");
                continue;
            }
            if (string.IsNullOrEmpty(p.Symbol) ||
                p.Symbol.Contains('/') ||
                !CValueValidation.TryValidateSingleLineStrictUtf8(p.Symbol, out _))
            {
                chipProviderErrors.Add($"Chip '{Chip.Name}' provider symbol '{p.Symbol}' is invalid for FDT node naming.");
                continue;
            }
            if (!Enum.IsDefined(p.Kind))
            {
                chipProviderErrors.Add($"Chip '{Chip.Name}' provider '{p.Symbol}' has undefined ResourceKind '{(int)p.Kind}'.");
                continue;
            }
            if (!chipProvidersBySymbol.TryAdd(p.Symbol, p))
            {
                chipProviderErrors.Add($"Chip '{Chip.Name}' declares duplicate provider symbol '{p.Symbol}'.");
            }
        }
        Providers = chipProvidersBySymbol.Values.OrderBy(p => p.Symbol, StringComparer.Ordinal).ToArray();

        usedDrivers = Devices
            .Select(d => d.Driver)
            .Distinct()
            .OrderBy(d => d.Compatible, StringComparer.Ordinal)
            .ToArray();

        IncludedDrivers = usedDrivers
            .Concat(Firmware.AlsoSupport.Select(s => s.Driver))
            .Distinct()
            .OrderBy(d => d.Compatible, StringComparer.Ordinal)
            .ToArray();

        IncludedFamilies = IncludedDrivers
            .Select(d => d.Family)
            .Distinct()
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .ToArray();
    }

    public SourceRef NormalizeSource(SourceRef src) =>
        src.Normalize(sourceRootDirectory);

    public SourceRef NormalizeDeviceSource(IDeviceNode device) =>
        device.Source is null
            ? new SourceRef(SourceFile, nameof(BoardDefinition.Devices))
            : NormalizeSource(device.Source);

    public bool IsOwnedByBoardFile(SourceRef? src)
    {
        if (src is null)
            return true;
        string normSrcFile = NormalizeSource(src).File;
        string normBoardFile = NormalizeSource(new SourceRef(SourceFile, nameof(BoardDefinition))).File;
        var pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(normSrcFile, normBoardFile, pathCmp);
    }

    public IReadOnlyList<IDeviceNode> GetDevicesInValidationOrder()
    {
        if (!IsDerived || Devices.Count <= 1)
            return Devices;

        var inherited = new List<IDeviceNode>(Devices.Count);
        var owned = new List<IDeviceNode>(Devices.Count);
        foreach (var d in Devices)
        {
            if (IsOwnedByBoardFile(d.Source))
                owned.Add(d);
            else
                inherited.Add(d);
        }

        if (inherited.Count == 0 || owned.Count == 0)
            return Devices;

        inherited.AddRange(owned);
        return inherited;
    }

    public void Validate(ValidationContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var isolated = new ValidationContext();
        ValidateInto(isolated);
        ForwardDiagnostics(isolated, ctx);
    }

    public void ValidateInto(ValidationContext ctx, bool checkAliasTargetSupport = true)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        HasAliasErrors = false;

        var boardSource = new SourceRef(SourceFile, nameof(BoardDefinition));
        if (!CValueValidation.TryValidateSingleLineStrictUtf8(BoardName, out string? boardNameErr))
            ctx.Error(boardSource, "OSCFG_TOPOLOGY", $"BoardDefinition.Name {boardNameErr}");
        else if (string.IsNullOrWhiteSpace(BoardName))
            ctx.Error(boardSource, "OSCFG_TOPOLOGY", "BoardDefinition.Name must not be empty.");

        var chipSource = new SourceRef(SourceFile, nameof(BoardDefinition.Chip));
        if (!CValueValidation.TryValidateSingleLineStrictUtf8(Chip.Name, out string? runtimeChipNameErr))
            ctx.Error(chipSource, "OSCFG_TOPOLOGY", $"Chip.Name {runtimeChipNameErr}");
        else if (string.IsNullOrWhiteSpace(Chip.Name))
            ctx.Error(chipSource, "OSCFG_TOPOLOGY", "Chip.Name must not be empty.");
        if (!CValueValidation.TryValidateSingleLineStrictUtf8(Chip.Architecture, out string? runtimeChipArchErr))
            ctx.Error(chipSource, "OSCFG_TOPOLOGY", $"Chip '{Chip.Name ?? "<null>"}' Architecture {runtimeChipArchErr}");
        else if (string.IsNullOrWhiteSpace(Chip.Architecture))
            ctx.Error(chipSource, "OSCFG_TOPOLOGY", $"Chip '{Chip.Name ?? "<null>"}' Architecture must not be empty.");
        foreach (string err in chipProviderErrors)
            ctx.Error(chipSource, "OSCFG_TOPOLOGY", err);

        var extMemSource = new SourceRef(SourceFile, nameof(BoardDefinition.ExternalMemoryWindows));
        foreach (string err in externalMemoryWindowErrors)
            ctx.Error(extMemSource, "OSCFG_DMA_DOMAIN", err);

        var localCtx = new ValidationContext();
        localCtx.ImportClaimsFrom(ctx);

        SourceRef clockSource = NormalizeSource(Clock.Source ?? new SourceRef(SourceFile, nameof(BoardDefinition.Clock)));
        try
        {
            Clock.Validate(localCtx, Chip);
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException)
        {
            HardwareDiagnostics.NormalizeDiagnosticException(ex, clockSource, sourceRootDirectory, localCtx, "OSCFG_CLOCK_CONFLICT");
        }

        var validationDevices = GetDevicesInValidationOrder();
        var byName = new Dictionary<string, IDeviceNode>(StringComparer.Ordinal);
        var validSet = new HashSet<IDeviceNode>(Devices, ReferenceEqualityComparer.Instance);
        foreach (var d in validationDevices)
        {
            SourceRef devSrc = NormalizeDeviceSource(d);
            if (!CValueValidation.IsValidIdentifier(d.Name))
            {
                localCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                    $"Device name '{d.Name}' must be a valid C identifier fragment.");
            }
            else if (!byName.TryAdd(d.Name, d))
            {
                localCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                    $"Duplicate device name '{d.Name}' on board '{BoardName}'.");
            }
        }

        foreach (var d in validationDevices)
        {
            SourceRef devSrc = NormalizeDeviceSource(d);
            if (!Enum.IsDefined(d.Level))
            {
                localCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                    $"Device '{d.Name}' declares undefined InitLevel value '{(int)d.Level}'.");
            }
            if (d.Driver.Family != d.Family)
            {
                localCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                    $"Device '{d.Name}' driver '{d.Driver.Symbol}' belongs to family '{d.Driver.Family.Name}', expected '{d.Family.Name}'.");
            }

            if (d.Parent is { } parent)
            {
                if (!validSet.Contains(parent))
                {
                    localCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                        $"Device '{d.Name}' references parent '{parent.Name}' which is not present on board '{BoardName}'.");
                }
                else if ((int)d.Level < (int)parent.Level)
                {
                    localCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                        $"Device '{d.Name}' InitLevel '{d.Level}' cannot precede parent '{parent.Name}' InitLevel '{parent.Level}'.");
                }
            }

            foreach (var refDev in PlatformDtbWriter.CollectReferencedDevices(d))
            {
                if (!validSet.Contains(refDev))
                {
                    localCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                        $"Device '{d.Name}' CRefNode references unknown device '{refDev.Name}' on board '{BoardName}'.");
                }
                else if ((int)d.Level < (int)refDev.Level)
                {
                    localCtx.Error(devSrc, "OSCFG_TOPOLOGY",
                        $"Device '{d.Name}' InitLevel '{d.Level}' cannot precede referenced device '{refDev.Name}' InitLevel '{refDev.Level}'.");
                }
            }

            ClaimDeviceResources(d, devSrc, chipProvidersBySymbol, Chip.Name ?? "<null>", localCtx);

            try
            {
                d.Validate(localCtx);
            }
            catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException)
            {
                HardwareDiagnostics.NormalizeDiagnosticException(ex, devSrc, sourceRootDirectory, localCtx);
            }
        }

        if (cyclicDevices.Count > 0)
        {
            SourceRef cycleSrc = NormalizeDeviceSource(cyclicDevices[0]);
            string cycleNames = string.Join(", ", cyclicDevices.Select(d => d.Name).OrderBy(n => n, StringComparer.Ordinal));
            localCtx.Error(cycleSrc, "OSCFG_TOPOLOGY",
                $"Cyclic device dependency detected involving: {cycleNames}.");
        }

        int errorsBeforeCompile = localCtx.Errors.Count;
        IsCompiled = false;
        try
        {
            Chip.CompileBoardDevices(this, localCtx);
            IsCompiled = localCtx.Errors.Count == errorsBeforeCompile;
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException)
        {
            HardwareDiagnostics.NormalizeDiagnosticException(ex, boardSource, sourceRootDirectory, localCtx);
        }

        try
        {
            CValueValidation.ValidateCValue(
                Clock.Config,
                clockSource,
                "Clock.Config",
                localCtx,
                validDevices: validSet,
                validProviders: chipProvidersBySymbol,
                checkNullNodeRef: true);
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException)
        {
            HardwareDiagnostics.NormalizeDiagnosticException(ex, clockSource, sourceRootDirectory, localCtx, "OSCFG_CONFIG_MISSING");
        }

        foreach (var d in validationDevices)
        {
            SourceRef devSrc = NormalizeDeviceSource(d);
            try
            {
                ValidateDeviceValues(d, devSrc, chipProvidersBySymbol, MemoryWindows, localCtx, onChipMemoryWindows);
            }
            catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException)
            {
                HardwareDiagnostics.NormalizeDiagnosticException(ex, devSrc, sourceRootDirectory, localCtx);
            }
        }

        HardwareDiagnostics.ForwardNormalizedDiagnostics(localCtx, ctx, sourceRootDirectory);
        ctx.ImportClaimsFrom(localCtx);

        int aliasErrorsBefore = ctx.Errors.Count;
        ValidateGenericAliases(byName, checkAliasTargetSupport, ctx);
        HasAliasErrors = ctx.Errors.Count > aliasErrorsBefore;
        ValidateGenericChosen(byName, ctx);
    }

    internal static bool ValidateCompiledDeviceMembers(
        IDeviceNode dev,
        SourceRef fallbackSrc,
        string? sourceRootDirectory,
        ValidationContext ctx,
        out SourceRef resolvedDevSrc,
        string deviceLabelPrefix = "Device")
    {
        ArgumentNullException.ThrowIfNull(dev);
        ArgumentNullException.ThrowIfNull(fallbackSrc);
        ArgumentNullException.ThrowIfNull(ctx);

        resolvedDevSrc = fallbackSrc;
        bool ok = true;
        try
        {
            resolvedDevSrc = (dev.Source ?? fallbackSrc).Normalize(sourceRootDirectory);
            string label = string.IsNullOrWhiteSpace(dev.Name) ? "<unnamed>" : dev.Name;

            if (dev.Family is null || string.IsNullOrWhiteSpace(dev.Family.Name))
            {
                ctx.Error(resolvedDevSrc, "OSCFG_TOPOLOGY", $"{deviceLabelPrefix} '{label}' must declare a non-null Family with a non-empty Name.");
                ok = false;
            }

            if (dev.Driver is null)
            {
                ctx.Error(resolvedDevSrc, "OSCFG_TOPOLOGY", $"{deviceLabelPrefix} '{label}' must declare a non-null Driver.");
                ok = false;
            }
            else
            {
                if (dev.Driver.Family is null)
                {
                    ctx.Error(resolvedDevSrc, "OSCFG_TOPOLOGY", $"{deviceLabelPrefix} '{label}' Driver.Family must not be null.");
                    ok = false;
                }
                if (string.IsNullOrWhiteSpace(dev.Driver.Compatible))
                {
                    ctx.Error(resolvedDevSrc, "OSCFG_TOPOLOGY", $"{deviceLabelPrefix} '{label}' Driver.Compatible must not be empty.");
                    ok = false;
                }
                if (string.IsNullOrWhiteSpace(dev.Driver.Symbol))
                {
                    ctx.Error(resolvedDevSrc, "OSCFG_TOPOLOGY", $"{deviceLabelPrefix} '{label}' Driver.Symbol must not be empty.");
                    ok = false;
                }
            }

            if (dev.Resources is null)
            {
                ctx.Error(resolvedDevSrc, "OSCFG_TOPOLOGY", $"{deviceLabelPrefix} '{label}' Resources must not be null.");
                ok = false;
            }
            else if (dev.Resources.ToArray().Any(static r => r is null))
            {
                ctx.Error(resolvedDevSrc, "OSCFG_TOPOLOGY", $"{deviceLabelPrefix} '{label}' Resources must not contain null entries.");
                ok = false;
            }

            if (dev.Storage is null)
            {
                ctx.Error(resolvedDevSrc, "OSCFG_TOPOLOGY", $"{deviceLabelPrefix} '{label}' Storage must not be null.");
                ok = false;
            }
            else if (dev.Storage.ToArray().Any(static s => s is null))
            {
                ctx.Error(resolvedDevSrc, "OSCFG_TOPOLOGY", $"{deviceLabelPrefix} '{label}' Storage must not contain null entries.");
                ok = false;
            }

            if (dev.HwConfig is null)
            {
                ctx.Error(resolvedDevSrc, "OSCFG_CONFIG_MISSING", $"{deviceLabelPrefix} '{label}' HwConfig must not be null.");
                ok = false;
            }

            if (dev.FamilyConfig is null)
            {
                ctx.Error(resolvedDevSrc, "OSCFG_CONFIG_MISSING", $"{deviceLabelPrefix} '{label}' FamilyConfig must not be null.");
                ok = false;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
        {
            HardwareDiagnostics.NormalizeDiagnosticException(ex, resolvedDevSrc, sourceRootDirectory, ctx);
            ok = false;
        }

        return ok;
    }

    internal static void ValidateDeviceValues(
        IDeviceNode dev,
        SourceRef devSrc,
        IReadOnlyDictionary<string, IProviderNode> chipProvidersBySymbol,
        IReadOnlyList<MemoryWindow> memoryWindows,
        ValidationContext ctx,
        IReadOnlyList<MemoryWindow>? onChipWindows = null)
    {
        ArgumentNullException.ThrowIfNull(dev);
        ArgumentNullException.ThrowIfNull(devSrc);
        ArgumentNullException.ThrowIfNull(chipProvidersBySymbol);
        ArgumentNullException.ThrowIfNull(memoryWindows);
        ArgumentNullException.ThrowIfNull(ctx);

        var validStorage = new HashSet<StorageRequest>(ReferenceEqualityComparer.Instance);
        if (dev.Storage is not null)
        {
            foreach (var st in dev.Storage)
            {
                if (st is not null)
                    validStorage.Add(st);
            }
        }

        var validatedRequests = new HashSet<StorageRequest>(ReferenceEqualityComparer.Instance);
        var reportedInvalidDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ValidateRef(CRefStorage rs)
        {
            if (rs.Storage is null)
            {
                ctx.Error(devSrc, "OSCFG_TOPOLOGY",
                    $"Device '{dev.Name}' CRefStorage references a null StorageRequest.");
                return;
            }

            StorageRequest st = rs.Storage;
            if (!validatedRequests.Add(st))
                return;

            if (!validStorage.Contains(st))
            {
                ctx.Error(devSrc, "OSCFG_TOPOLOGY",
                    $"Device '{dev.Name}' CRefStorage references undeclared storage '{st.Name ?? "<empty>"}' not present in Device.Storage.");
            }

            if (st.Name is not null &&
                !CValueValidation.TryValidateSingleLineStrictUtf8(st.Name, out string? storageNameErr))
            {
                ctx.Error(devSrc, "OSCFG_CONFIG_MISSING",
                    $"Device '{dev.Name}' CRefStorage name {storageNameErr}");
                if (st.Bytes == 0u)
                {
                    ctx.Error(devSrc, "OSCFG_CONFIG_MISSING",
                        $"Device '{dev.Name}' CRefStorage must specify a non-zero byte length.");
                }
            }
            else if (string.IsNullOrWhiteSpace(st.Name) || st.Bytes == 0u)
            {
                ctx.Error(devSrc, "OSCFG_CONFIG_MISSING",
                    $"Device '{dev.Name}' CRefStorage '{st.Name ?? "<empty>"}' must specify a non-empty name and non-zero byte length.");
            }

            uint align = st.Align == 0u ? 1u : st.Align;
            if (!BitOperations.IsPow2(align))
            {
                ctx.Error(devSrc, "OSCFG_DMA_DOMAIN",
                    $"Device '{dev.Name}' storage '{st.Name}' alignment ({st.Align}) must be a power of two.");
            }

            if (!CValueValidation.TryNormalizeOptionalSingleLineStrictUtf8(st.MemoryDomain, out string? reqDomain, out string? storageDomainErr))
            {
                ctx.Error(devSrc, "OSCFG_CONFIG_MISSING",
                    $"Device '{dev.Name}' CRefStorage '{st.Name}' memory domain {storageDomainErr}");
            }
            else if (reqDomain is not null)
            {
                MemoryWindow? win = FindMemoryWindowByName(memoryWindows, reqDomain);
                if (win is null)
                {
                    if (reportedInvalidDomains.Add(reqDomain))
                    {
                        ctx.Error(devSrc, "OSCFG_DMA_DOMAIN",
                            $"Device '{dev.Name}' storage '{st.Name}' memory domain '{reqDomain}' was not found in chip/board memory windows.");
                    }
                }
                else if (onChipWindows is not null && FindMemoryWindowByName(onChipWindows, reqDomain) is null)
                {
                    if (reportedInvalidDomains.Add(win.Name.Trim()))
                    {
                        ctx.Error(devSrc, "OSCFG_DMA_DOMAIN",
                            $"Device '{dev.Name}' storage '{st.Name}' memory domain '{win.Name}' references an external memory window which is not available during base/derived board initialization.");
                    }
                }
                else if ((win.Access & MemoryAccess.ReadWrite) != MemoryAccess.ReadWrite)
                {
                    if (reportedInvalidDomains.Add(win.Name.Trim()))
                    {
                        ctx.Error(devSrc, "OSCFG_DMA_DOMAIN",
                            $"Device '{dev.Name}' storage '{st.Name}' memory domain '{win.Name}' is not read-write ({win.Access}).");
                    }
                }
                else if (st.Bytes > win.Size)
                {
                    ctx.Error(devSrc, "OSCFG_DMA_DOMAIN",
                        $"Device '{dev.Name}' storage '{st.Name}' ({st.Bytes} bytes) exceeds memory domain '{win.Name}' size ({win.Size} bytes).");
                }
            }
        }

        void ValidateValue(CValue? value, string path) =>
            CValueValidation.ValidateCValue(
                value,
                devSrc,
                path,
                ctx,
                validDevices: null,
                validProviders: chipProvidersBySymbol,
                validStorage: null,
                numericIdents: null,
                checkNullNodeRef: true,
                checkUnknownDevices: false,
                onStorageRef: (rs, _) => ValidateRef(rs));

        if (dev.Resources is not null)
        {
            int resIdx = 0;
            foreach (var res in dev.Resources)
            {
                if (res is not null)
                    ValidateValue(res.Config, $"{dev.Name}.Resources[{resIdx}]");
                resIdx++;
            }
        }

        ValidateValue(dev.FamilyConfig, $"{dev.Name}.FamilyConfig");
        ValidateValue(dev.HwConfig, $"{dev.Name}.HwConfig");
    }

    internal static void ClaimDeviceResources(
        IDeviceNode device,
        SourceRef devSrc,
        IReadOnlyDictionary<string, IProviderNode> chipProvidersBySymbol,
        string chipName,
        ValidationContext ctx)
    {
        if (device.Resources is null)
            return;

        foreach (var r in device.Resources)
        {
            if (r is null || r.Provider is null ||
                string.IsNullOrWhiteSpace(r.Provider.Symbol) ||
                !chipProvidersBySymbol.TryGetValue(r.Provider.Symbol, out var registered) ||
                !ReferenceEquals(registered, r.Provider))
            {
                ctx.Error(devSrc, "OSCFG_TOPOLOGY",
                    $"Device '{device.Name}' resource references unknown or unregistered provider '{r?.Provider?.Symbol ?? "<null>"}' on chip '{chipName}'.");
                continue;
            }

            if (r.Claims is null)
            {
                ctx.Error(devSrc, "OSCFG_TOPOLOGY",
                    $"Device '{device.Name}' resource '{r.Provider.Symbol}' has null Claims.");
                continue;
            }

            foreach (var key in r.Claims)
            {
                if (key is null || string.IsNullOrWhiteSpace(key.Domain) || string.IsNullOrWhiteSpace(key.Key))
                {
                    ctx.Error(devSrc, "OSCFG_TOPOLOGY",
                        $"Device '{device.Name}' resource '{r.Provider.Symbol}' contains a null or empty ResourceKey.");
                    continue;
                }

                if (key.Domain.Equals("clock-gate", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.CheckConsistentValue(key, "enabled", devSrc, device.Name, "OSCFG_CLOCK_CONFLICT");
                    continue;
                }

                string claimCat = r.Provider.Kind switch
                {
                    ResourceKind.Pin => "OSCFG_PIN_CONFLICT",
                    ResourceKind.Clock or ResourceKind.Irq => "OSCFG_CLOCK_CONFLICT",
                    ResourceKind.Dma => key.Domain.Equals("irq", StringComparison.OrdinalIgnoreCase)
                        ? "OSCFG_CLOCK_CONFLICT"
                        : "OSCFG_DMA_EXHAUSTED",
                    _ => "OSCFG_TOPOLOGY"
                };
                ctx.Claim(key, devSrc, device.Name, claimCat);
            }
        }
    }

    private void ValidateGenericAliases(
        Dictionary<string, IDeviceNode> byName,
        bool checkAliasTargetSupport,
        ValidationContext ctx)
    {
        var aliasSource = new SourceRef(SourceFile, nameof(BoardDefinition.Aliases));
        var seenRawAliases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in Aliases)
        {
            if (entry is null)
            {
                ctx.Error(aliasSource, "OSCFG_TOPOLOGY", $"Alias entry on board '{BoardName}' must not be null.");
                continue;
            }

            SourceRef entrySrc = entry.Source is { File.Length: > 0 } ? NormalizeSource(entry.Source) : aliasSource;
            string alias = entry.Name;
            string target = entry.Target;

            if (IsDerived && entry.Optionality != AliasOptionality.Unspecified)
            {
                ctx.Error(entrySrc, "OSCFG_TOPOLOGY",
                    $"Derived board '{BoardName}' must not alter optionality of alias '{alias}'; use Alias.Bind.");
            }
            else if (!IsDerived && entry.Optionality is not (AliasOptionality.Required or AliasOptionality.Optional))
            {
                ctx.Error(entrySrc, "OSCFG_TOPOLOGY",
                    $"Main board alias '{alias}' must use Alias.Required or Alias.Optional.");
            }

            if (string.IsNullOrWhiteSpace(alias))
            {
                ctx.Error(entrySrc, "OSCFG_TOPOLOGY", "Alias name must not be empty.");
                continue;
            }

            if (!seenRawAliases.Add(alias))
            {
                ctx.Error(entrySrc, "OSCFG_TOPOLOGY",
                    $"Duplicate alias '{alias}' on board '{BoardName}'.");
                continue;
            }

            if (!HardwareDiagnostics.IsValidAliasName(alias))
            {
                ctx.Error(entrySrc, "OSCFG_TOPOLOGY",
                    $"Alias name '{alias}' must be non-empty printable ASCII without whitespace or '/'.");
            }

            if (string.IsNullOrWhiteSpace(target) || !byName.TryGetValue(target, out var aliasTargetDev))
            {
                ctx.Error(entrySrc, "OSCFG_TOPOLOGY",
                    $"Alias '{alias}' points to missing device '{target}' on board '{BoardName}'.");
            }
            else if (checkAliasTargetSupport && !aliasTargetDev.SupportsAlias)
            {
                ctx.Error(entrySrc, "OSCFG_ALIAS",
                    $"Alias '{alias}' cannot bind to device '{target}' with family '{aliasTargetDev.Family.Name}' (SupportsAlias=false).");
            }
        }
    }

    private void ValidateGenericChosen(Dictionary<string, IDeviceNode> byName, ValidationContext ctx)
    {
        var chosenSource = NormalizeSource(Chosen.Source ?? new SourceRef(SourceFile, nameof(BoardDefinition.Chosen)));
        if (!string.IsNullOrWhiteSpace(Chosen.Console) && !byName.ContainsKey(Chosen.Console))
        {
            ctx.Error(chosenSource, "OSCFG_TOPOLOGY",
                $"Chosen console device '{Chosen.Console}' was not found on board '{BoardName}'.");
        }
    }

    private static void ForwardDiagnostics(ValidationContext source, ValidationContext target)
    {
        foreach (var diag in source.Diagnostics)
        {
            if (diag.Severity == DiagnosticSeverity.Error)
                target.Error(diag.Source, diag.Category, diag.Description);
            else
                target.Warning(diag.Source, diag.Category, diag.Description);
        }
    }

    private static MemoryWindow? FindMemoryWindowByName(IReadOnlyList<MemoryWindow> windows, string reqDomain)
    {
        for (int i = 0; i < windows.Count; i++)
        {
            if (string.Equals(windows[i].Name.Trim(), reqDomain, StringComparison.OrdinalIgnoreCase))
                return windows[i];
        }

        return null;
    }

    public static IReadOnlyList<MemoryWindow> BuildMergedMemoryWindows(
        IChip chip,
        MemoryWindow[] externalMemoryWindows,
        List<string> errors) =>
        BuildMergedMemoryWindows(chip, externalMemoryWindows, errors, out _);

    internal static IReadOnlyList<MemoryWindow> BuildMergedMemoryWindows(
        IChip chip,
        MemoryWindow[] externalMemoryWindows,
        List<string> errors,
        out int onChipCount)
    {
        ArgumentNullException.ThrowIfNull(chip);
        ArgumentNullException.ThrowIfNull(externalMemoryWindows);
        ArgumentNullException.ThrowIfNull(errors);

        if (chip.AddressBits is not (32 or 64))
        {
            errors.Add($"Chip AddressBits must be 32 or 64, got {chip.AddressBits}.");
            onChipCount = 0;
            return [];
        }

        var merged = new List<MemoryWindow>((chip.MemoryWindows?.Count ?? 0) + externalMemoryWindows.Length);
        if (chip.MemoryWindows is not null)
            ValidateMemoryWindows(chip.MemoryWindows, chip.AddressBits, "Memory window", errors, merged);
        onChipCount = merged.Count;
        if (externalMemoryWindows.Length > 0)
            ValidateMemoryWindows(externalMemoryWindows, chip.AddressBits, "External memory window", errors, merged);

        if (merged.Count > 256)
            errors.Add($"Total merged memory windows ({merged.Count}) exceed sanity limit (256).");

        return merged.ToArray();
    }

    internal static IReadOnlyList<MemoryWindow> ValidateMemoryWindows(
        IEnumerable<MemoryWindow> windows,
        int addressBits,
        string labelPrefix,
        List<string> errors,
        List<MemoryWindow>? existing = null)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(errors);

        if (addressBits is not (32 or 64))
        {
            errors.Add($"Chip AddressBits must be 32 or 64, got {addressBits}.");
            return existing ?? [];
        }

        bool is32Bit = addressBits == 32;
        ulong maxAddr = is32Bit ? uint.MaxValue : ulong.MaxValue;
        const uint validAccessMask = (uint)MemoryAccess.ReadWriteExecute;
        var validated = existing ?? new List<MemoryWindow>();

        foreach (var w in windows)
        {
            if (w is null)
            {
                errors.Add($"{labelPrefix}s must not contain null entries.");
                continue;
            }
            if (!CValueValidation.TryValidateSingleLineStrictUtf8(w.Name, out _) ||
                string.IsNullOrWhiteSpace(w.Name) ||
                !string.Equals(w.Name, w.Name.Trim(), StringComparison.Ordinal))
            {
                errors.Add($"{labelPrefix} Name must be a non-empty valid UTF-8 string without leading/trailing whitespace or control characters.");
                continue;
            }
            if (w.Size == 0UL)
            {
                errors.Add($"{labelPrefix} '{w.Name}' Size must be greater than 0.");
                continue;
            }
            if (w.Size > maxAddr ||
                w.CpuBase > maxAddr || (w.Size - 1UL) > maxAddr - w.CpuBase ||
                w.DmaBase > maxAddr || (w.Size - 1UL) > maxAddr - w.DmaBase)
            {
                errors.Add($"{labelPrefix} '{w.Name}' (CpuBase=0x{w.CpuBase:X}, Size=0x{w.Size:X}) exceeds addressable space.");
                continue;
            }
            if (w.Access == MemoryAccess.None || ((uint)w.Access & ~validAccessMask) != 0u)
            {
                errors.Add($"{labelPrefix} '{w.Name}' must declare valid non-zero MemoryAccess (got 0x{(uint)w.Access:X}).");
                continue;
            }
            if (!Enum.IsDefined(w.CachePolicy) || w.CacheLineBytes > ushort.MaxValue)
            {
                errors.Add($"{labelPrefix} '{w.Name}' has invalid CachePolicy or CacheLineBytes.");
                continue;
            }
            if (w.CachePolicy != CachePolicy.None)
            {
                if (w.CacheLineBytes == 0u || !BitOperations.IsPow2(w.CacheLineBytes))
                {
                    errors.Add($"{labelPrefix} '{w.Name}' with CachePolicy.{w.CachePolicy} requires power-of-two CacheLineBytes.");
                    continue;
                }
                ulong cacheMask = (ulong)w.CacheLineBytes - 1UL;
                if (w.Size > maxAddr - w.CpuBase ||
                    (w.CpuBase + w.Size) > maxAddr - cacheMask)
                {
                    errors.Add($"{labelPrefix} '{w.Name}' cached span overflows {(is32Bit ? "32-bit" : "64-bit")} cache-line alignment.");
                    continue;
                }
            }
            else if (w.CacheLineBytes != 0u && !BitOperations.IsPow2(w.CacheLineBytes))
            {
                errors.Add($"{labelPrefix} '{w.Name}' CacheLineBytes ({w.CacheLineBytes}) must be 0 or a power of two.");
                continue;
            }

            ulong curEnd = w.CpuBase + (w.Size - 1UL);
            bool hasConflict = false;
            foreach (var prev in validated)
            {
                if (string.Equals(prev.Name.Trim(), w.Name.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"{labelPrefix} '{w.Name}' duplicates existing memory window '{prev.Name}'.");
                    hasConflict = true;
                    break;
                }
                if (prev.Size > 0UL)
                {
                    ulong prevEnd = prev.CpuBase + (prev.Size - 1UL);
                    if (prev.CpuBase <= curEnd && w.CpuBase <= prevEnd)
                    {
                        errors.Add(
                            $"{labelPrefix} '{w.Name}' [0x{w.CpuBase:X8}, 0x{curEnd:X8}] overlaps memory window '{prev.Name}' [0x{prev.CpuBase:X8}, 0x{prevEnd:X8}].");
                        hasConflict = true;
                        break;
                    }
                }
            }

            if (!hasConflict)
                validated.Add(w);
        }

        if (existing is null && validated.Count > 256)
            errors.Add($"Total memory windows ({validated.Count}) exceed sanity limit (256).");

        return validated;
    }

    private static bool ValidateDeclaredModules(
        BoardDefinition board,
        string boardName,
        IChip? boardChip,
        IReadOnlyList<IDeviceNode>? declaredDevices,
        string effectiveSourceFile,
        string? sourceRootDirectory,
        ValidationContext ctx)
    {
        int errorsBefore = ctx.Errors.Count;
        string displayBoardName = string.IsNullOrWhiteSpace(boardName) ? board.GetType().Name : boardName;
        var modulesSrc = new SourceRef(effectiveSourceFile, nameof(BoardDefinition.Modules));
        IReadOnlyList<IModuleNode>? modules;
        try
        {
            var rawModules = board.GetDeclaredModules();
            if (rawModules is null)
            {
                ctx.Error(modulesSrc, "OSCFG_TOPOLOGY", "BoardDefinition.Modules must not be null.");
                return false;
            }
            modules = rawModules;
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
        {
            HardwareDiagnostics.NormalizeDiagnosticException(ex, modulesSrc, sourceRootDirectory, ctx);
            return false;
        }

        if (modules.Count == 0)
            return true;

        HashSet<IDeviceNode>? boardDeviceSet = null;
        if (declaredDevices is not null)
        {
            boardDeviceSet = new HashSet<IDeviceNode>(ReferenceEqualityComparer.Instance);
            void CollectBoardDevice(IDeviceNode? node)
            {
                if (node is null || !boardDeviceSet.Add(node))
                    return;
                if (node is IHasChildDevices container)
                {
                    try
                    {
                        if (container.ChildDevices is { } children)
                        {
                            foreach (var child in children)
                                CollectBoardDevice(child);
                        }
                    }
                    catch
                    {
                        // Malformed ChildDevices will be diagnosed by PlatformGraphBinder.
                    }
                }
            }
            foreach (var dev in declaredDevices)
                CollectBoardDevice(dev);
        }

        var distinctKernels = new HashSet<IKernelModuleNode>(ReferenceEqualityComparer.Instance);
        var distinctChips = new HashSet<IChip>(ReferenceEqualityComparer.Instance);
        if (boardChip is not null)
            distinctChips.Add(boardChip);
        bool reportedChipMismatch = false;

        foreach (var mod in modules)
        {
            if (mod is null)
            {
                ctx.Error(modulesSrc, "OSCFG_TOPOLOGY", "BoardDefinition.Modules must not contain null entries.");
                continue;
            }

            SourceRef modSrc = mod.Source is { File.Length: > 0 }
                ? mod.Source.Normalize(sourceRootDirectory)
                : modulesSrc;

            if (string.IsNullOrWhiteSpace(mod.ModuleId))
            {
                ctx.Error(modSrc, "OSCFG_TOPOLOGY",
                    $"Module node of type '{mod.GetType().Name}' must declare a non-empty ModuleId.");
            }
            else if (mod.ModuleId.IndexOfAny([';', '\r', '\n']) >= 0)
            {
                ctx.Error(modSrc, "OSCFG_TOPOLOGY",
                    $"Module node '{mod.ModuleId}' ModuleId must not contain ';', '\\r', or '\\n'.");
            }

            if (mod is IKernelModuleNode kernelNode)
            {
                distinctKernels.Add(kernelNode);
                if (ValidateKernelChip(kernelNode, boardChip, distinctChips, modSrc, ctx))
                    reportedChipMismatch = true;
            }
            else if (mod is IServiceModuleNode svcNode)
            {
                if (svcNode.Kernel is null)
                {
                    ctx.Error(modSrc, "OSCFG_TOPOLOGY",
                        $"Service module '{svcNode.ModuleId}' must bind to a non-null kernel module node.");
                }
                else
                {
                    distinctKernels.Add(svcNode.Kernel);
                    if (ValidateKernelChip(svcNode.Kernel, boardChip, distinctChips, modSrc, ctx))
                        reportedChipMismatch = true;
                }

                if (boardDeviceSet is not null)
                {
                    try
                    {
                        var refDevices = svcNode.ReferencedDevices;
                        if (refDevices is null)
                        {
                            ctx.Error(modSrc, "OSCFG_TOPOLOGY",
                                $"Service module '{svcNode.ModuleId}' ReferencedDevices must not be null.");
                        }
                        else
                        {
                            foreach (var refDev in refDevices)
                            {
                                if (refDev is null)
                                {
                                    ctx.Error(modSrc, "OSCFG_TOPOLOGY",
                                        $"Service module '{svcNode.ModuleId}' ReferencedDevices must not contain null entries.");
                                }
                                else if (!boardDeviceSet.Contains(refDev))
                                {
                                    ctx.Error(modSrc, "OSCFG_TOPOLOGY",
                                        $"Service module '{svcNode.ModuleId}' references device '{refDev.Name ?? "<unnamed>"}' which is not declared in board '{displayBoardName}'.Devices.");
                                }
                            }
                        }
                    }
                    catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or ArgumentException or TargetInvocationException or TypeInitializationException)
                    {
                        HardwareDiagnostics.NormalizeDiagnosticException(ex, modSrc, sourceRootDirectory, ctx);
                    }
                }
            }
        }

        if (distinctKernels.Count > 1)
        {
            ctx.Error(modulesSrc, "OSCFG_TOPOLOGY",
                $"Board '{displayBoardName}' must declare at most one kernel module instance, found {distinctKernels.Count}.");
        }

        if (distinctChips.Count > 1 && !reportedChipMismatch)
        {
            string chipNames = string.Join(", ", distinctChips.Select(static c => c.Name).Distinct(StringComparer.Ordinal));
            ctx.Error(modulesSrc, "OSCFG_TOPOLOGY",
                $"Board '{displayBoardName}' must bind all system/service modules to the single board chip instance (found multiple chip instances: {chipNames}).");
        }

        return ctx.Errors.Count == errorsBefore;
    }

    private static bool ValidateKernelChip(
        IKernelModuleNode kernelNode,
        IChip? boardChip,
        HashSet<IChip> distinctChips,
        SourceRef source,
        ValidationContext ctx)
    {
        if (kernelNode.Chip is null)
        {
            ctx.Error(source, "OSCFG_TOPOLOGY",
                $"Kernel module '{kernelNode.ModuleId}' must bind to a non-null chip instance.");
            return false;
        }

        if (boardChip is not null &&
            !ReferenceEquals(kernelNode.Chip, boardChip) &&
            !string.Equals(kernelNode.Chip.Name, boardChip.Name, StringComparison.Ordinal))
        {
            ctx.Error(source, "OSCFG_TOPOLOGY",
                $"Kernel module '{kernelNode.ModuleId}' chip '{kernelNode.Chip.Name}' does not match board chip '{boardChip.Name}'.");
            return true;
        }

        distinctChips.Add(kernelNode.Chip);
        return false;
    }
}
