using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CSConfig.Hosting;

public sealed record IcsElfChipInfo(
    string Part,
    string Family,
    string? TargetName = null);

public sealed record IcsElfTargetInfo(
    string Arch,
    string Isa,
    string Cpu,
    string Fpu,
    string FloatAbi);

public sealed record IcsElfMemoryRegion(
    string Base,
    string Size);

public sealed record IcsElfMemoryInfo(
    IcsElfMemoryRegion? Flash,
    IcsElfMemoryRegion? Ram);

public sealed record IcsElfBuildInfo(
    string Configuration,
    string Optimization,
    bool DebugInfo);

public sealed record IcsElfDtbInfo(
    string Address,
    string Size);

public sealed record IcsElfMetadata
{
    public const int CurrentVersion = 1;
    public const string StagingFileName = "elf-metadata.staging.json";

    public const string RoleApp = "app";
    public const string RoleRuntime = "runtime";

    public const string FpuNone = "none";
    public const string FpuSingle = "sp";
    public const string FpuDouble = "dp";

    public const string FloatAbiSoft = "soft";
    public const string FloatAbiSoftFp = "softfp";
    public const string FloatAbiHard = "hard";

    public const string RtosNone = "none";
    public const string RtosNuttX = "nuttx";
    public const string RtosFreeRtos = "freertos";

    private static readonly IcsElfMetadataJsonContext SerializerContext = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    });

    public int Version { get; init; } = CurrentVersion;
    public required string Producer { get; init; }
    public string Role { get; init; } = RoleApp;
    public string? Board { get; init; }
    public required IcsElfChipInfo Chip { get; init; }
    public IReadOnlyList<string>? Modules { get; init; }
    public required IcsElfTargetInfo Target { get; init; }
    public required IcsElfMemoryInfo Memory { get; init; }
    public required IcsElfBuildInfo Build { get; init; }
    public required string Rtos { get; init; }
    public IcsElfDtbInfo? Dtb { get; init; }

    public static string GetStagingFilePath(string workspaceDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceDirectory);
        return Path.Combine(Path.GetFullPath(workspaceDirectory), StagingFileName);
    }

    public static string FormatHex(ulong value) =>
        value > uint.MaxValue
            ? string.Create(CultureInfo.InvariantCulture, $"0x{value:X16}")
            : string.Create(CultureInfo.InvariantCulture, $"0x{value:X8}");

    public IcsElfMetadata Normalize()
    {
        string role = string.IsNullOrWhiteSpace(Role) ? RoleApp : Role.Trim();
        string? board = string.IsNullOrWhiteSpace(Board) ? null : Board.Trim();
        IcsElfChipInfo chip = Chip is null
            ? null!
            : new IcsElfChipInfo(
                Part: Chip.Part?.Trim() ?? string.Empty,
                Family: Chip.Family?.Trim() ?? string.Empty,
                TargetName: string.IsNullOrWhiteSpace(Chip.TargetName) ? null : Chip.TargetName.Trim());

        string[]? modules = null;
        if (Modules is { Count: > 0 })
        {
            var list = new List<string>(Modules.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string raw in Modules)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                string trimmed = raw.Trim();
                if (seen.Add(trimmed))
                    list.Add(trimmed);
            }
            if (list.Count > 0)
                modules = list.ToArray();
        }

        IcsElfTargetInfo target = Target is null
            ? null!
            : new IcsElfTargetInfo(
                Arch: Target.Arch?.Trim() ?? string.Empty,
                Isa: Target.Isa?.Trim() ?? string.Empty,
                Cpu: Target.Cpu?.Trim() ?? string.Empty,
                Fpu: Target.Fpu?.Trim() ?? string.Empty,
                FloatAbi: Target.FloatAbi?.Trim() ?? string.Empty);

        IcsElfMemoryInfo memory = Memory is null
            ? null!
            : new IcsElfMemoryInfo(
                Flash: Memory.Flash is null ? null : new IcsElfMemoryRegion(Memory.Flash.Base?.Trim() ?? string.Empty, Memory.Flash.Size?.Trim() ?? string.Empty),
                Ram: Memory.Ram is null ? null : new IcsElfMemoryRegion(Memory.Ram.Base?.Trim() ?? string.Empty, Memory.Ram.Size?.Trim() ?? string.Empty));

        IcsElfBuildInfo build = Build is null
            ? null!
            : new IcsElfBuildInfo(
                Configuration: Build.Configuration?.Trim() ?? string.Empty,
                Optimization: Build.Optimization?.Trim() ?? string.Empty,
                DebugInfo: Build.DebugInfo);

        IcsElfDtbInfo? dtb = Dtb is null
            ? null
            : new IcsElfDtbInfo(Dtb.Address?.Trim() ?? string.Empty, Dtb.Size?.Trim() ?? string.Empty);

        return new IcsElfMetadata
        {
            Version = Version,
            Producer = Producer?.Trim() ?? string.Empty,
            Role = role,
            Board = board,
            Chip = chip,
            Modules = modules,
            Target = target,
            Memory = memory,
            Build = build,
            Rtos = Rtos?.Trim() ?? string.Empty,
            Dtb = dtb
        };
    }

    public void Validate()
    {
        if (Version != CurrentVersion)
            throw new InvalidDataException($"Unsupported IcsElfMetadata version {Version}; expected {CurrentVersion}.");

        RequirePortableToken(Producer, nameof(Producer));
        if (Role is not (RoleApp or RoleRuntime))
            throw new InvalidDataException($"Invalid IcsElfMetadata role '{Role}'; expected '{RoleApp}' or '{RoleRuntime}'.");

        if (Board is not null)
            ValidateNoPath(Board, nameof(Board));

        if (Chip is null)
            throw new InvalidDataException("IcsElfMetadata.Chip is required.");
        RequirePortableToken(Chip.Part, "Chip.Part");
        RequirePortableToken(Chip.Family, "Chip.Family");
        if (Chip.TargetName is not null)
            ValidateNoPath(Chip.TargetName, "Chip.TargetName");

        if (Modules is not null)
        {
            if (Modules.Count == 0)
                throw new InvalidDataException("IcsElfMetadata.Modules must be omitted (null) when empty.");
            for (int i = 0; i < Modules.Count; i++)
                ValidateModuleId(Modules[i], $"Modules[{i}]");
        }

        if (Target is null)
            throw new InvalidDataException("IcsElfMetadata.Target is required.");
        RequirePortableToken(Target.Arch, "Target.Arch");
        RequirePortableToken(Target.Isa, "Target.Isa");
        RequirePortableToken(Target.Cpu, "Target.Cpu");
        if (Target.Fpu is not (FpuNone or FpuSingle or FpuDouble))
            throw new InvalidDataException($"Invalid IcsElfMetadata Target.Fpu '{Target.Fpu}'; expected '{FpuNone}', '{FpuSingle}', or '{FpuDouble}'.");
        if (Target.FloatAbi is not (FloatAbiSoft or FloatAbiSoftFp or FloatAbiHard))
            throw new InvalidDataException($"Invalid IcsElfMetadata Target.FloatAbi '{Target.FloatAbi}'; expected '{FloatAbiSoft}', '{FloatAbiSoftFp}', or '{FloatAbiHard}'.");
        if (Target.Fpu == FpuNone && Target.FloatAbi != FloatAbiSoft)
            throw new InvalidDataException($"Invalid IcsElfMetadata Target ABI: fpu='{Target.Fpu}' requires floatAbi='{FloatAbiSoft}', got '{Target.FloatAbi}'.");

        if (Memory is null)
            throw new InvalidDataException("IcsElfMetadata.Memory is required.");
        if (Memory.Flash is not null)
            ValidateRange(Memory.Flash.Base, "Memory.Flash.Base", Memory.Flash.Size, "Memory.Flash.Size", "Memory.Flash");
        if (Memory.Ram is not null)
            ValidateRange(Memory.Ram.Base, "Memory.Ram.Base", Memory.Ram.Size, "Memory.Ram.Size", "Memory.Ram");

        if (Build is null)
            throw new InvalidDataException("IcsElfMetadata.Build is required.");
        RequirePortableToken(Build.Configuration, "Build.Configuration");
        RequirePortableToken(Build.Optimization, "Build.Optimization");

        if (Rtos is not (RtosNuttX or RtosFreeRtos or RtosNone))
            throw new InvalidDataException($"Invalid IcsElfMetadata Rtos '{Rtos}'; expected '{RtosNuttX}', '{RtosFreeRtos}', or '{RtosNone}'.");

        if (Dtb is not null)
            ValidateRange(Dtb.Address, "Dtb.Address", Dtb.Size, "Dtb.Size", "Dtb");
    }

    public static string Serialize(IcsElfMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        IcsElfMetadata normalized = metadata.Normalize();
        normalized.Validate();
        return JsonSerializer.Serialize(normalized, SerializerContext.IcsElfMetadata) + "\n";
    }

    public static IcsElfMetadata Deserialize(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        IcsElfMetadata parsed = JsonSerializer.Deserialize(json, SerializerContext.IcsElfMetadata)
            ?? throw new InvalidDataException("Failed to deserialize IcsElfMetadata JSON.");
        IcsElfMetadata normalized = parsed.Normalize();
        normalized.Validate();
        return normalized;
    }

    public static IcsElfMetadata Deserialize(ReadOnlySpan<byte> utf8Json)
    {
        IcsElfMetadata parsed = JsonSerializer.Deserialize(utf8Json, SerializerContext.IcsElfMetadata)
            ?? throw new InvalidDataException("Failed to deserialize IcsElfMetadata JSON.");
        IcsElfMetadata normalized = parsed.Normalize();
        normalized.Validate();
        return normalized;
    }

    private static void RequirePortableToken(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException($"IcsElfMetadata field '{fieldName}' must not be empty.");
        ValidateNoPath(value, fieldName);
    }

    private static void ValidateNoPath(string value, string fieldName)
    {
        if (value.Contains('/') || value.Contains('\\') || value.Contains(':') || value.Contains("..", StringComparison.Ordinal))
            throw new InvalidDataException($"IcsElfMetadata field '{fieldName}' must not contain file paths or path separators: '{value}'.");
    }

    private static void ValidateModuleId(string? value, string fieldName)
    {
        if (string.IsNullOrEmpty(value) ||
            !char.IsAsciiLetter(value[0]) ||
            value.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"IcsElfMetadata field '{fieldName}' must match ^[A-Za-z][A-Za-z0-9_.-]*$ without '..', got '{value ?? "<null>"}'.");
        }

        for (int i = 1; i < value.Length; i++)
        {
            char c = value[i];
            if (!char.IsAsciiLetter(c) && !char.IsAsciiDigit(c) && c is not ('_' or '.' or '-'))
                throw new InvalidDataException($"IcsElfMetadata field '{fieldName}' must match ^[A-Za-z][A-Za-z0-9_.-]*$ without '..', got '{value}'.");
        }
    }

    private static void ValidateRange(string? baseHex, string baseFieldName, string? sizeHex, string sizeFieldName, string regionName)
    {
        ulong baseAddr = ValidateHex(baseHex, baseFieldName);
        ulong size = ValidateHex(sizeHex, sizeFieldName);
        if (size == 0UL)
            throw new InvalidDataException($"IcsElfMetadata field '{sizeFieldName}' must be greater than zero.");
        if (baseAddr > ulong.MaxValue - size)
            throw new InvalidDataException($"IcsElfMetadata range '{regionName}' overflows 64-bit address space (base='{baseHex}', size='{sizeHex}').");
    }

    private static ulong ValidateHex(string? value, string fieldName)
    {
        if (string.IsNullOrEmpty(value) ||
            !value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
            value.Length <= 2 ||
            !ulong.TryParse(value.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong parsed))
        {
            throw new InvalidDataException($"IcsElfMetadata field '{fieldName}' must be a 0x-prefixed hexadecimal value, got '{value ?? "<null>"}'.");
        }

        return parsed;
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(IcsElfMetadata))]
internal sealed partial class IcsElfMetadataJsonContext : JsonSerializerContext
{
}
