namespace CSConfig.Config;

public enum ConfigValueType
{
    Bool,
    Tristate,
    Int,
    Hex,
    String
}

public sealed record HardwareSymbolFact(
    string Name,
    ConfigValueType Type,
    string Value,
    string Source = "");

public sealed record HardwareRequirementFact(
    string Symbol,
    bool DefaultValue,
    bool Required,
    IReadOnlyList<string> Sources)
{
    public string? Reason => Sources.Count == 0 ? null : string.Join(", ", Sources);
}

public sealed record HardwareDeviceSummary(
    string Name,
    string Compatible,
    string Family,
    string Summary,
    string Source);

public sealed record HardwareAliasSummary(
    string Alias,
    string Family,
    string? TargetDevice,
    bool IsOptional);

public sealed record HardwareDerivedBoardSummary(
    string Name,
    string Source,
    IReadOnlyList<HardwareDeviceSummary> Devices,
    IReadOnlyList<HardwareAliasSummary> Aliases,
    string? ConsoleDevice = null);

public sealed record HardwareViewSummary(
    string MainBoardName,
    string ChipName,
    string Architecture,
    string? ConsoleDevice,
    IReadOnlyList<HardwareDeviceSummary> Devices,
    IReadOnlyList<HardwareAliasSummary> Aliases,
    IReadOnlyList<HardwareDerivedBoardSummary> DerivedBoards,
    IReadOnlyList<string> AlsoSupportedDrivers);

public interface IHardwareFacts
{
    string Identity { get; }
    string Fingerprint { get; }
    string SourceLabel { get; }

    IReadOnlyDictionary<string, HardwareSymbolFact> Symbols { get; }
    IReadOnlyDictionary<string, HardwareRequirementFact> Requirements { get; }
    IReadOnlyList<string> SupersededChoicePrefixes { get; }
    HardwareViewSummary? ViewSummary { get; }

    bool ShouldIncludeModule(string logicalSource);
    IReadOnlyList<string> GetRequirementSources(string symbol);
}
